module ToolUp.NotificationChannels.Tests.WebPushNotificationSinkTests

open System
open System.IO
open System.Net
open System.Security.Cryptography
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.NotificationChannels.Push.WebPush
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Testing

/// Bind `INotificationSinkContract` to the WebPush sink. The factory
/// uses test-only VAPID key material — the sink will fail to dispatch
/// because there are no registered tokens (the contract's sample
/// envelope carries `user-x` whose `ResolvePushTokens` returns `[]` on
/// the no-op address book), so `Send` returns
/// `SinkResult.Skipped "no_addressable_recipients"`. That's still a
/// valid contract outcome.
let private contractTests =
    let factory () =
        let addressBook =
            NotificationAddressBook.NoOpNotificationAddressBook() :> INotificationAddressBook

        let secretStore =
            let root = (TempDir.forRun "tests-webpush").Path
            FileSecretStore.FileSecretStore(root) :> ISecretStore

        // VAPID public + private keys are base64url-encoded byte
        // arrays (P-256). The values here are valid in shape; without
        // a registered subscription Send won't reach the crypto path.
        let settings: WebPushSettings = {
            VapidPublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U"
            VapidSubject = "mailto:noreply@example.com"
        }

        WebPushNotificationSink.create addressBook secretStore settings None

    let sampleEnvelope (scopeId: string) : NotificationEnvelope =
        let payload: PushEnvelope = {
            Recipients = [ RecipientId.User(UserId "user-x") ]
            Title = "Test push"
            Body = "Body"
            DeepLink = None
            CorrelationId = None
        }

        NotificationEnvelope.create scopeId (MobilePush payload)

    INotificationSinkContract.tests "WebPushNotificationSink" factory sampleEnvelope

// ─── The endpoint a subscription names is judged before the send ──────
//
// A subscription's endpoint is whatever the browser, or whoever stored the
// subscription, said it was. These probes register real, well-formed key
// material, so a send that is NOT refused would go on to encrypt and POST:
// a listener counting the connections made to it is what shows a refused
// endpoint was never reached.

/// Accepts and closes every connection to a loopback port, counting them.
type private CountingListener() =
    let listener = new Sockets.TcpListener(IPAddress.Loopback, 0)
    do listener.Start()
    let accepted = ref 0
    let stop = new Threading.CancellationTokenSource()

    let accept = task {
        try
            while not stop.IsCancellationRequested do
                let! client = listener.AcceptTcpClientAsync(stop.Token)
                Threading.Interlocked.Increment(&accepted.contents) |> ignore
                client.Dispose()
        with _ ->
            ()
    }

    member _.Port = (listener.LocalEndpoint :?> IPEndPoint).Port
    member _.Accepted = accepted.Value

    interface IDisposable with
        member _.Dispose() =
            stop.Cancel()
            listener.Stop()

let private base64Url (bytes: byte[]) =
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

/// A browser-shaped subscription JSON for `endpoint`, with a real P-256
/// public key and auth secret, so encryption succeeds.
let private subscriptionFor (endpoint: string) =
    use ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256)
    let point = ecdh.ExportParameters(false).Q
    let publicKey = Array.concat [ [| 0x04uy |]; point.X; point.Y ]
    let auth = RandomNumberGenerator.GetBytes 16

    sprintf """{"endpoint":"%s","keys":{"p256dh":"%s","auth":"%s"}}""" endpoint (base64Url publicKey) (base64Url auth)

type private OneTokenBook(token: string) =
    interface INotificationAddressBook with
        member _.ResolveEmail(_, _) = async { return None }
        member _.ResolvePhone(_, _) = async { return None }
        member _.ResolvePushTokens(_, _) = async { return [ { Token = token; Platform = "WebPush" } ] }
        member _.ResolveWhatsApp(_, _) = async { return None }

type private VapidStore(privateKey: string) =
    interface ISecretStore with
        member _.GetSecret(scopeId, key) = async {
            return
                if scopeId = "_platform" && key = "WEBPUSH_VAPID_PRIVATE" then
                    Some privateKey
                else
                    None
        }

        member _.SetSecret(_, _, _) = async { return Error "read-only" }
        member _.DeleteSecret(_, _) = async { return Error "read-only" }
        member _.ListKeys _ = async { return [] }

let private sendTo (endpoint: string) : Async<SinkResult> =
    let vapid = WebPush.VapidHelper.GenerateVapidKeys()

    let sink =
        WebPushNotificationSink.create
            (OneTokenBook(subscriptionFor endpoint))
            (VapidStore vapid.PrivateKey)
            {
                VapidPublicKey = vapid.PublicKey
                VapidSubject = "mailto:noreply@example.com"
            }
            None

    let push: PushEnvelope = {
        Recipients = [ RecipientId.User(UserId "user-x") ]
        Title = "t"
        Body = "b"
        DeepLink = None
        CorrelationId = None
    }

    sink.Send("scope-a", NotificationEnvelope.create "scope-a" (MobilePush push))

let private refusedSaying (fragment: string) (result: SinkResult) =
    match result with
    | SinkResult.PermanentFailure reason -> Expect.stringContains reason fragment "the refusal names why"
    | other -> failtestf "expected a permanent refusal, got %A" other

let private endpointTests =
    testSequenced
    <| testList "WebPushNotificationSink — the endpoint is a public https push service" [
        testCaseAsync "a plain-http endpoint is refused and never reached"
        <| async {
            use listener = new CountingListener()
            let! result = sendTo (sprintf "http://127.0.0.1:%d/push" listener.Port)
            refusedSaying "https" result
            Expect.equal listener.Accepted 0 "no connection was made"
        }

        testCaseAsync "an https endpoint on loopback is refused at send and never reached"
        <| async {
            use listener = new CountingListener()
            let! result = sendTo (sprintf "https://127.0.0.1:%d/push" listener.Port)
            refusedSaying "loopback" result
            Expect.equal listener.Accepted 0 "no connection was made"
        }

        testCaseAsync "a name that resolves to loopback is refused by class, not by address"
        <| async {
            use listener = new CountingListener()
            let! result = sendTo (sprintf "https://localhost:%d/push" listener.Port)
            refusedSaying "loopback" result

            match result with
            | SinkResult.PermanentFailure reason -> Expect.isFalse (reason.Contains "127.0.0.1") "no resolved address"
            | _ -> ()

            Expect.equal listener.Accepted 0 "no connection was made"
        }

        testCaseAsync "private, link-local, metadata and IPv6 local endpoints are refused"
        <| async {
            for endpoint, fragment in
                [
                    "https://10.1.2.3/push", "private-network"
                    "https://192.168.0.10/push", "private-network"
                    "https://169.254.169.254/latest", "metadata"
                    "https://[::1]/push", "loopback"
                    "https://[fd00::1]/push", "unique-local"
                    "https://[::ffff:127.0.0.1]/push", "loopback"
                ] do
                let! result = sendTo endpoint
                refusedSaying fragment result
        }

        testCaseAsync "a public endpoint is sent through the platform client, so the egress policy judges it"
        <| async {
            ToolUp.Platform.Compose.EgressEnforcement.install (EgressPolicy.bind true None)

            try
                // A public address literal: it passes the classifier, and the
                // deny-all policy refuses it before any socket opens.
                let! result = sendTo "https://93.184.215.14/push"

                match result with
                | SinkResult.TransientFailure reason ->
                    Expect.stringContains reason "EgressDeniedException" "the egress policy refused the send"
                | other -> failtestf "expected the egress refusal, got %A" other
            finally
                ToolUp.Platform.Compose.EgressEnforcement.reset ()
        }

        testCaseAsync "an endpoint that is not an absolute URL is refused"
        <| async {
            let! result = sendTo "/relative/push"
            refusedSaying "https" result
        }
    ]

let tests = testList "WebPushNotificationSink" [ contractTests; endpointTests ]