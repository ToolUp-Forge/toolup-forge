module ToolUp.NotificationChannels.Tests.TwilioNotificationSinkTests

open System.IO
open System.Net
open System.Net.Sockets
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.NotificationChannels.Sms.Twilio
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Testing

/// Resolves every recipient to one phone number.
type private OnePhoneBook() =
    interface INotificationAddressBook with
        member _.ResolveEmail(_, _) = async { return None }
        member _.ResolvePhone(_, _) = async { return Some { E164 = "+15555550123" } }
        member _.ResolvePushTokens(_, _) = async { return [] }
        member _.ResolveWhatsApp(_, _) = async { return None }

/// A secret store holding only the Twilio token, so the run is hermetic.
type private TokenStore() =
    interface ISecretStore with
        member _.GetSecret(scopeId, key) = async {
            return
                if scopeId = "_platform" && key = "TWILIO_AUTH_TOKEN" then
                    Some "tok-123"
                else
                    None
        }

        member _.SetSecret(_, _, _) = async { return Error "read-only" }
        member _.DeleteSecret(_, _) = async { return Error "read-only" }
        member _.ListKeys _ = async { return [] }

/// The form body the sink posts for an envelope carrying a correlation
/// id, read off a loopback listener: the sink takes no transport seam.
let private postedForm () =
    let port =
        let probe = new TcpListener(IPAddress.Loopback, 0)
        probe.Start()
        let port = (probe.LocalEndpoint :?> IPEndPoint).Port
        probe.Stop()
        port

    let prefix = $"http://localhost:{port}/"
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()

    let received = async {
        let! context = listener.GetContextAsync() |> Async.AwaitTask
        use reader = new StreamReader(context.Request.InputStream)
        let body = reader.ReadToEnd()
        context.Response.StatusCode <- 201
        let reply = System.Text.Encoding.UTF8.GetBytes """{"sid":"SM1"}"""
        context.Response.OutputStream.Write(reply, 0, reply.Length)
        context.Response.Close()
        return body
    }

    let settings: TwilioSettings = {
        AccountSid = "AC_dummy_sid"
        FromPhoneNumber = "+15555550000"
        EndpointOverride = Some $"{prefix}Messages.json"
    }

    let sink =
        TwilioNotificationSink.create (OnePhoneBook()) (TokenStore()) settings None

    let envelope =
        NotificationEnvelope.create
            "scope-sms"
            (TransactionalSms {
                Recipients = [ RecipientId.User(UserId "user-x") ]
                Body = "Test SMS"
                CorrelationId = Some "corr-1"
            })

    let bodyTask = Async.StartAsTask received
    let result = sink.Send("scope-sms", envelope) |> Async.RunSynchronously
    bodyTask.Result, result

let private wireForm =
    testList "wire form" [
        test "a correlation id adds no form field Twilio would act on" {
            let body, result = postedForm ()

            match result with
            | SinkResult.Delivered _ -> ()
            | other -> failtestf "expected Delivered, got %A" other

            Expect.isFalse (body.Contains "ProvideFeedback") $"the form carries no ProvideFeedback: {body}"
            Expect.stringContains body "Body=Test+SMS" "the message body is posted"
        }
    ]

/// Bind `INotificationSinkContract` to the Twilio SMS sink. Same
/// no-live-backend pattern as the SendGrid binding — vendor failures
/// classify into `SinkResult` rather than throwing.
let tests =
    let factory () =
        let addressBook =
            NotificationAddressBook.NoOpNotificationAddressBook() :> INotificationAddressBook

        let secretStore =
            let root = (TempDir.forRun "tests-twilio").Path
            FileSecretStore.FileSecretStore(root) :> ISecretStore

        let settings: TwilioSettings = {
            AccountSid = "AC_dummy_sid"
            FromPhoneNumber = "+15555550000"
            EndpointOverride = Some "https://localhost.invalid/Messages.json"
        }

        TwilioNotificationSink.create addressBook secretStore settings None

    let sampleEnvelope (scopeId: string) : NotificationEnvelope =
        let payload: SmsEnvelope = {
            Recipients = [ RecipientId.User(UserId "user-x") ]
            Body = "Test SMS"
            CorrelationId = None
        }

        NotificationEnvelope.create scopeId (TransactionalSms payload)

    testList "TwilioNotificationSink" [
        INotificationSinkContract.tests "TwilioNotificationSink" factory sampleEnvelope
        wireForm
    ]