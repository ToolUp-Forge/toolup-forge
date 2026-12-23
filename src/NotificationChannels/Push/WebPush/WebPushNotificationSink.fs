module ToolUp.Platform.NotificationChannels.Push.WebPush

open System
open System.Net
open WebPush
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.ProviderExceptions
open ToolUp.Platform.Jobs
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── Public surface ──────────────────────────────────────────────
//
// The Web Push sink. Implements `INotificationSink` over the
// `WebPush` NuGet package (MIT-licensed; wraps RFC 8030 Web Push
// protocol with VAPID auth). Composed with
// `ServerApp.withTransactionalSink` after construction via
// `WebPushNotificationSink.create`.
//
// **VAPID identity.** Web Push requires a VAPID key pair (subject +
// public + private key). Public key is shipped to the browser at
// subscription time; private key signs JWTs for each push send.
// The SDK reads:
//   * `WEBPUSH_VAPID_PUBLIC` — base64url public key (cleared for
//     non-secret use; leaked = no compromise)
//   * `WEBPUSH_VAPID_PRIVATE` — base64url private key (secret;
//     rotation-aware via ISecretStore)
//   * `WEBPUSH_VAPID_SUBJECT` — `mailto:` URI per RFC 8292; deployments
//     use the operator's contact email
//
// **Per-token send.** Web Push has one endpoint per registered
// browser tab (the W3C Push API endpoint). The sink iterates the
// resolved `PushToken list`, sending one HTTP POST per token.
// Failures don't short-circuit — a `410 Gone` for one stale token
// shouldn't drop deliveries for the user's other devices.
//
// **iOS / Android native push.** Out of scope. Native APNs / FCM
// pipelines need device-token management (registration, expiry, badge
// counts) that this sink doesn't ship. WebPush works in PWA-context
// browsers including iOS Safari 16.4+; deployments needing strict
// mobile-app delivery write their own `INotificationSink` against
// FCM / APNs and register it instead.
//
// **The endpoint is someone else's choice.** A subscription's endpoint is
// whatever the browser, or whoever stored the subscription, said it was,
// so the sink would otherwise POST wherever a user pointed it. Before a
// send, the endpoint must be an absolute https URL whose host resolves
// only to public addresses (the shared `AddressClass` classifier); a
// refusal names the class, never the address. The send itself runs on the
// platform client, so the deployment's egress policy (its allow-list of
// push services, when it declares one) judges it, over the webhook
// delivery transport, whose connect step re-classifies every address it
// connects to and follows no redirect, so a name that resolves public at
// the check and private at the connection is refused at the socket.

[<Literal>]
let private ProviderName = "WebPush"

[<Literal>]
let private SecretScope = ScopeKey.PlatformContainer

[<Literal>]
let private VapidPrivateKeyName = "WEBPUSH_VAPID_PRIVATE"

/// Web Push platform discriminator. Tokens with `Platform != WebPush`
/// are silently skipped — a deployment that mixes WebPush + future
/// FCM / APNs sinks routes by token-platform without misdelivering.
[<Literal>]
let private WebPushPlatform = "WebPush"

/// Settings independent of the rotation-aware private key. Public key
/// + subject are deployment-stable; published by the deployment to the
/// service worker via a static config endpoint.
type WebPushSettings = {
    VapidPublicKey: string
    VapidSubject: string
}

module WebPushSettings =
    /// Read settings from `WEBPUSH_VAPID_*` env vars:
    ///   WEBPUSH_VAPID_PUBLIC   — base64url-encoded VAPID public key
    ///   WEBPUSH_VAPID_SUBJECT  — `mailto:` URI per RFC 8292
    let fromEnv () : WebPushSettings =
        let read name =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> None
            | v -> Some v

        let readRequired name =
            match read name with
            | Some v -> v
            | None -> failwithf "WebPush: env var %s is required" name

        {
            VapidPublicKey = readRequired "WEBPUSH_VAPID_PUBLIC"
            VapidSubject = readRequired "WEBPUSH_VAPID_SUBJECT"
        }

let private buildPayload (envelope: PushEnvelope) : string =
    // Service worker reads `title` / `body` / `url` from the JSON
    // payload. The shape is part of the contract between the SDK and
    // the deployment-shipped service worker — see deploy/sw.js example.
    let escape (s: string) =
        System.Text.Json.JsonEncodedText.Encode(s).ToString()

    let parts = [
        sprintf "\"title\":\"%s\"" (escape envelope.Title)
        sprintf "\"body\":\"%s\"" (escape envelope.Body)
        match envelope.DeepLink with
        | Some url -> sprintf "\"url\":\"%s\"" (escape url)
        | None -> ()
        match envelope.CorrelationId with
        | Some corr -> sprintf "\"correlation_id\":\"%s\"" (escape corr)
        | None -> ()
    ]

    sprintf "{%s}" (String.concat "," parts)

// Vendor exceptions can surface at the sink's `with` handler wrapped
// in `AggregateException` — `SendNotificationAsync` is a non-generic
// `Task` await, the highest-risk shape for the class the first armed
// cloud-parity run (2026-08-27) proved live in the AWS companions. A
// wrapped `WebPushException` would lose the 404/410
// subscription-expiry classification. Match through the wrapper:
// flatten and take the single inner exception a one-Task await
// carries; a bare exception passes through unchanged.
//
// The match is the shared `ToolUp.Platform.ProviderExceptions`
// (`ProviderException` / `Unwrapped`).

/// What the sink does with a subscription's endpoint: send to it, refuse it
/// for good, or leave it for a later attempt because its name did not
/// resolve now.
type private EndpointVerdict =
    | Sendable
    | Refused of reason: string
    | Unresolved of reason: string

/// Judge an endpoint before anything is encrypted or sent: an absolute https
/// URL whose host resolves only to public addresses. The reason names the
/// host and the class of address, never the address.
let private judgeEndpoint (endpoint: string) : Async<EndpointVerdict> = async {
    match Uri.TryCreate(endpoint, UriKind.Absolute) with
    | true, uri when uri.Scheme = Uri.UriSchemeHttps ->
        try
            let! addresses = Dns.GetHostAddressesAsync uri.DnsSafeHost |> Async.AwaitTask

            if Array.isEmpty addresses then
                return Unresolved(sprintf "WebPush endpoint host '%s' did not resolve to any address" uri.Host)
            else
                match AddressClass.firstNonPublic addresses with
                | Some(_, addressClass) ->
                    return
                        Refused(
                            sprintf
                                "WebPush endpoint host '%s' resolves to %s; a push endpoint must be a public push service"
                                uri.Host
                                (AddressClass.label addressClass)
                        )
                | None -> return Sendable
        with ex ->
            return
                Unresolved(
                    sprintf "WebPush endpoint host '%s' did not resolve: %s" uri.Host (ex.GetBaseException().Message)
                )
    | _ -> return Refused "WebPush endpoint must be an absolute https URL"
}

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// Web Push sink.
type WebPushNotificationSink
    (addressBook: INotificationAddressBook, secretStore: ISecretStore, settings: WebPushSettings, logger: ILogger option)
    =

    let logWarn (message: string) =
        match logger with
        | Some l -> l.Warn message
        | None -> ()

    // One client per sink: the platform client, so the egress policy judges
    // every send, over the webhook delivery transport, whose connect step
    // connects only to addresses it classified public and follows no redirect.
    let pushClient =
        lazy
            (PlatformHttpClient.createWith
                EgressSurface.Notification
                (WebhookUrlValidator.deliveryHandler
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    (logger |> Option.defaultValue silentLogger)))

    /// Resolve every recipient's registered push tokens. An `External`
    /// recipient has no device registration in the shipped model and
    /// resolves to no tokens.
    let resolveTokens (scopeId: string) (recipients: RecipientId list) : Async<PushToken list> = async {
        let lookups =
            recipients
            |> List.map (fun recipient -> async { return! addressBook.ResolvePushTokens(recipient, scopeId) })
            |> Async.Parallel

        let! results = lookups

        return
            results
            |> Array.collect List.toArray
            |> Array.filter (fun t -> t.Platform = WebPushPlatform)
            |> Array.toList
    }

    let parseSubscription (token: PushToken) : Result<PushSubscription, string> =
        // The W3C Push API token is conventionally serialised as a
        // JSON object with `endpoint` + `keys.p256dh` + `keys.auth`.
        // Service workers persist that shape; the deployment's
        // "save-my-push-token" handler stores it directly into the
        // `UserContact.PushTokens.Token` field. Here we parse it back.
        try
            use doc = System.Text.Json.JsonDocument.Parse token.Token
            let root = doc.RootElement

            let endpoint =
                match root.TryGetProperty "endpoint" with
                | true, prop -> prop.GetString()
                | false, _ -> ""

            let keys =
                match root.TryGetProperty "keys" with
                | true, prop -> prop
                | false, _ -> System.Text.Json.JsonElement()

            let p256dh =
                match keys.ValueKind with
                | System.Text.Json.JsonValueKind.Undefined -> ""
                | _ ->
                    match keys.TryGetProperty "p256dh" with
                    | true, prop -> prop.GetString()
                    | false, _ -> ""

            let auth =
                match keys.ValueKind with
                | System.Text.Json.JsonValueKind.Undefined -> ""
                | _ ->
                    match keys.TryGetProperty "auth" with
                    | true, prop -> prop.GetString()
                    | false, _ -> ""

            if
                String.IsNullOrEmpty endpoint
                || String.IsNullOrEmpty p256dh
                || String.IsNullOrEmpty auth
            then
                Error "PushToken JSON missing endpoint or keys.p256dh / keys.auth"
            else
                Ok(PushSubscription(endpoint, p256dh, auth))
        with ex ->
            Error(sprintf "PushToken parse failed: %s" ex.Message)

    let classifyWebPushException (ex: WebPushException) : SinkResult =
        let code = int ex.StatusCode

        match code with
        | 404
        | 410 ->
            // 410 Gone = subscription expired or unsubscribed.
            // 404 = endpoint no longer exists. Both are permanent
            // for this token; the deployment's user-management flow
            // should evict expired tokens from the address book.
            SinkResult.PermanentFailure(sprintf "WebPush %d (subscription expired or removed): %s" code ex.Message)
        | 429 -> SinkResult.TransientFailure(sprintf "WebPush 429 rate limited: %s" ex.Message)
        | n when n >= 500 -> SinkResult.TransientFailure(sprintf "WebPush %d: %s" n ex.Message)
        | n -> SinkResult.PermanentFailure(sprintf "WebPush %d: %s" n ex.Message)

    interface INotificationSink with
        member _.Kind = NotificationKind.SinkKind.Push NotificationKind.PushVariant.WebPush
        member _.Provider = ProviderName

        member _.Send(scopeId, envelope) = async {
            match envelope.Notification with
            | MobilePush push ->
                let! tokens = resolveTokens scopeId push.Recipients

                if List.isEmpty tokens then
                    return SinkResult.Skipped "no_addressable_recipients"
                else
                    let! privateKey = secretStore.GetSecret(SecretScope, VapidPrivateKeyName)

                    match privateKey with
                    | None ->
                        return
                            SinkResult.PermanentFailure(sprintf "%s not configured in secret store" VapidPrivateKeyName)
                    | Some privKey ->
                        let vapid = VapidDetails(settings.VapidSubject, settings.VapidPublicKey, privKey)

                        use webPushClient = new WebPushClient(pushClient.Value)
                        let payload = buildPayload push

                        // Per-token send. First permanent failure
                        // surfaces (the dispatcher won't retry); first
                        // transient failure surfaces too. Successes
                        // continue the loop; the last per-token
                        // outcome is returned. A future enhancement
                        // would aggregate per-token outcomes into a
                        // single composite SinkResult.
                        let mutable lastResult = SinkResult.Skipped "no_tokens_processed"
                        let mutable iter = tokens

                        while not iter.IsEmpty do
                            let head = iter.Head
                            iter <- iter.Tail

                            match parseSubscription head with
                            | Error err -> lastResult <- SinkResult.PermanentFailure err
                            | Ok subscription ->
                                match! judgeEndpoint subscription.Endpoint with
                                | Refused reason ->
                                    logWarn $"[WebPushNotificationSink] endpoint refused: {reason}"
                                    lastResult <- SinkResult.PermanentFailure reason
                                | Unresolved reason -> lastResult <- SinkResult.TransientFailure reason
                                | Sendable ->
                                    try
                                        do!
                                            webPushClient.SendNotificationAsync(subscription, payload, vapid)
                                            |> Async.AwaitTask

                                        lastResult <- SinkResult.Delivered None
                                    with
                                    | ProviderException(ex: WebPushException) ->
                                        lastResult <- classifyWebPushException ex
                                    | Unwrapped ex ->
                                        logWarn
                                            $"[WebPushNotificationSink] unhandled exception: {ex.GetType().Name}: {ex.Message}"

                                        lastResult <-
                                            SinkResult.TransientFailure(sprintf "%s: %s" (ex.GetType().Name) ex.Message)

                        return lastResult
            | other ->
                return
                    SinkResult.PermanentFailure
                        $"WebPushNotificationSink received unexpected notification kind: {NotificationKind.ofNotification other}"
        }

module WebPushNotificationSink =
    let create
        (addressBook: INotificationAddressBook)
        (secretStore: ISecretStore)
        (settings: WebPushSettings)
        (logger: ILogger option)
        : INotificationSink =
        WebPushNotificationSink(addressBook, secretStore, settings, logger) :> _

    let fromEnv (addressBook: INotificationAddressBook) (secretStore: ISecretStore) (logger: ILogger option) =
        WebPushNotificationSink(addressBook, secretStore, WebPushSettings.fromEnv (), logger) :> INotificationSink