module ToolUp.NotificationChannels.Tests.SendGridNotificationSinkTests

open System.IO
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.NotificationChannels.Email.SendGrid
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Testing
open System
open System.Threading
open Expecto
open ToolUp.Platform.HealthChecks
open ToolUp.Platform.NotificationChannels.Email

/// Bind `INotificationSinkContract` to the SendGrid sink. The factory
/// configures the sink against a deliberately-unreachable endpoint; a
/// `Send` will resolve to `SinkResult.TransientFailure` (network) or
/// `SinkResult.PermanentFailure` (no API key) — both valid contract
/// outcomes. The point is to verify the metadata and that vendor
/// failures classify rather than throwing. A real round-trip test
/// against a recording mock or sandbox API key is deferred — same
/// convention as the SMTP env-gated test.
let private contractTests =
    let factory () =
        let addressBook =
            NotificationAddressBook.NoOpNotificationAddressBook() :> INotificationAddressBook

        // Empty in-memory secret store — no SENDGRID_API_KEY → first
        // Send returns PermanentFailure with the configuration error.
        let secretStore =
            let root = (TempDir.forRun "tests-sg").Path
            FileSecretStore.FileSecretStore(root) :> ISecretStore

        let settings: SendGridSettings = {
            DefaultFromAddress = "noreply@example.com"
            DefaultFromDisplayName = None
            EndpointOverride = Some "https://localhost.invalid/v3/mail/send"
        }

        SendGridNotificationSink.create addressBook secretStore settings None

    let sampleEnvelope (scopeId: string) : NotificationEnvelope =
        let payload: EmailEnvelope = {
            Recipients = [ RecipientId.User(UserId "user-x") ]
            Content = InlineEmail("Test subject", "Test body", None)
            CorrelationId = None
        }

        NotificationEnvelope.create scopeId (TransactionalEmail payload)

    INotificationSinkContract.tests "SendGridNotificationSink" factory sampleEnvelope

// ─── A sink the deployment has not set up ────────────────────────

/// What a refused send leaves behind: one email published through the transactional dispatcher with `sink` as its
/// only email sink, and every audit row the dispatcher records for it.
module RefusedSend =
    let audit (sink: INotificationSink) : Async<(string * AuditEvent) list> = async {
        let auditLog = TransactionalDispatcherTests.CapturingAuditLog()

        let prefs = Map.ofList [ ConfigKeys.NotificationPrefsKeys.EmailEnabled, "true" ]

        let retry = {
            TransactionalRetryPolicy.defaults with
                MaxAttempts = 2
                InitialBackoff = TimeSpan.FromMilliseconds 1.0
                MaxBackoff = TimeSpan.FromMilliseconds 1.0
        }

        let dispatcher =
            new TransactionalDispatcher.TransactionalDispatcher(
                [ sink ],
                TransactionalDispatcherTests.FakeConfigStore(prefs) :> IConfigStore,
                auditLog :> IAuditLog,
                Logger.recording () :> ILogger,
                retry,
                ToolUp.Platform.Infra.Tracing.NoOpActivitySink() :> ToolUp.Platform.Infra.Tracing.IActivitySink
            )

        do! dispatcher.StartAsync(CancellationToken.None) |> Async.AwaitTask

        try
            let channel =
                TransactionalDispatcher.DispatchingNotificationChannel(
                    NotificationChannel.InMemoryNotificationChannel(None) :> INotificationChannel,
                    dispatcher
                )
                :> INotificationChannel

            let email: EmailEnvelope = {
                Recipients = [ RecipientId.User(UserId "user-x") ]
                Content = InlineEmail("Subject", "Body", None)
                CorrelationId = None
            }

            do! channel.Publish("scope-A", TransactionalEmail email)
            auditLog.WaitFor 1
            return auditLog.Recorded
        finally
            dispatcher.StopAsync(CancellationToken.None) |> ignore
    }

    /// The one row a refused send must leave: a delivery failure on the first attempt whose error names each of
    /// `settings`, and no row saying it was sent.
    let expectRefused (rows: (string * AuditEvent) list) (settings: string list) =
        match rows with
        | [ _, NotificationDeliveryFailed payload ] ->
            Expect.equal payload.Attempts 1 "a refusal is permanent: one attempt, no retry"

            for setting in settings do
                Expect.stringContains payload.Error setting "the recorded failure names the setting"
        | other -> failtestf "expected one NotificationDeliveryFailed and nothing else, got %A" other

let private lookupOf (pairs: (string * string) list) =
    let map = Map.ofList pairs
    fun name -> map.TryFind name

let private emailEnvelope () =
    let payload: EmailEnvelope = {
        Recipients = [ RecipientId.User(UserId "user-x") ]
        Content = InlineEmail("Test subject", "Test body", None)
        CorrelationId = None
    }

    NotificationEnvelope.create "scope-test" (TransactionalEmail payload)

let private emptySecretStore () =
    FileSecretStore.FileSecretStore((TempDir.forRun "tests-sg-setup").Path) :> ISecretStore

let private unconfigured () =
    match SendGridSettings.read (lookupOf []) with
    | Ok setup -> setup
    | Error refusal -> failtestf "no settings must not be refused: %s" refusal

let private refusalWordingTests =
    let says (missing: string list) (expected: string) = async {
        let sink =
            SendGridNotificationSink.ofSetup
                (NotificationAddressBook.NoOpNotificationAddressBook())
                (emptySecretStore ())
                (SendGridSetup.Unconfigured missing)
                None

        match! sink.Send("scope-test", emailEnvelope ()) with
        | SinkResult.PermanentFailure reason -> Expect.equal reason expected (sprintf "the refusal for %A" missing)
        | other -> failtestf "an unconfigured sink must refuse, got %A" other
    }

    testList "the refusal reads as a sentence" [
        testCaseAsync "one missing setting: until it is set"
        <| says [ "A" ] "mail is not configured: A is not set, so the SendGrid sink refuses every email until it is set"

        testCaseAsync "several missing settings: until they are set"
        <| says
            [ "A"; "B" ]
            "mail is not configured: A, B are not set, so the SendGrid sink refuses every email until they are set"
    ]

let private setupTests =
    testList "SendGridSetup" [
        refusalWordingTests

        test "no settings: the setup is unconfigured and names the sender" {
            Expect.equal
                (SendGridSettings.read (lookupOf []))
                (Ok(SendGridSetup.Unconfigured [ ConfigKeys.Names.sendGridFrom ]))
                "none of the sink's settings set is not a refusal"
        }

        testCaseAsync "no settings: the sink composes and refuses a send by naming the sender"
        <| async {
            let sink =
                SendGridNotificationSink.ofSetup
                    (NotificationAddressBook.NoOpNotificationAddressBook())
                    (emptySecretStore ())
                    (unconfigured ())
                    None

            Expect.equal sink.Provider "SendGrid" "the refusing sink keeps the provider label"
            let! result = sink.Send("scope-test", emailEnvelope ())

            match result with
            | SinkResult.PermanentFailure reason ->
                Expect.stringContains reason ConfigKeys.Names.sendGridFrom "the refusal names the setting"
                Expect.stringContains reason "not configured" "the refusal says mail is not configured"
            | other -> failtestf "an unconfigured sink must refuse, got %A" other
        }

        testCaseAsync "no settings: a refused send is recorded as a delivery failure, never as sent"
        <| async {
            let sink =
                SendGridNotificationSink.ofSetup
                    (NotificationAddressBook.NoOpNotificationAddressBook())
                    (emptySecretStore ())
                    (unconfigured ())
                    None

            let! rows = RefusedSend.audit sink
            RefusedSend.expectRefused rows [ ConfigKeys.Names.sendGridFrom ]
        }

        testCaseAsync "no settings: the health probe reports degraded, naming the sender"
        <| async {
            let probe = SendGridHealth.ofSetup (emptySecretStore ()) (unconfigured ())
            Expect.equal probe.Kind Readiness "the probe stays a readiness probe"
            let! result = probe.Check()

            match result with
            | Degraded message -> Expect.stringContains message ConfigKeys.Names.sendGridFrom "names the setting"
            | other -> failtestf "an unconfigured sink is degraded, not %A" other
        }

        testCaseAsync "no settings: the start-up finding is one warning line naming the sender and what is refused"
        <| async {
            let! result = (SendGridValidator.ofSetup (unconfigured ())).Validate()

            match result with
            | ConfigValidation.Warning message ->
                Expect.stringContains message ConfigKeys.Names.sendGridFrom "names the setting"
                Expect.stringContains message "refuse" "says what will be refused"
                Expect.isFalse (message.Contains '\n') "one line"
            | other -> failtestf "an unconfigured sink is a start-up warning, not %A" other
        }

        test "some settings: a sink with no sender is refused at start, by name" {
            for partial in
                [
                    [ ConfigKeys.Names.sendGridFromName, "ExampleCo" ]
                    [ ConfigKeys.Names.sendGridEndpoint, "https://localhost.invalid/v3/mail/send" ]
                ] do
                match SendGridSettings.read (lookupOf partial) with
                | Error refusal -> Expect.stringContains refusal ConfigKeys.Names.sendGridFrom "names the sender"
                | Ok setup -> failtestf "a partly set sink is not unset: %A read as %A" partial setup
        }

        test "all settings: the setup is the settings fromEnv reads" {
            let read =
                SendGridSettings.read (
                    lookupOf [
                        ConfigKeys.Names.sendGridFrom, "noreply@example.com"
                        ConfigKeys.Names.sendGridFromName, "ExampleCo"
                    ]
                )

            Expect.equal
                read
                (Ok(
                    SendGridSetup.Configured {
                        DefaultFromAddress = "noreply@example.com"
                        DefaultFromDisplayName = Some "ExampleCo"
                        EndpointOverride = None
                    }
                ))
                "a sender alone configures the sink"
        }

        testCaseAsync "all settings: the start-up check passes"
        <| async {
            let setup =
                SendGridSetup.Configured {
                    DefaultFromAddress = "noreply@example.com"
                    DefaultFromDisplayName = None
                    EndpointOverride = None
                }

            let! result = (SendGridValidator.ofSetup setup).Validate()
            Expect.equal result ConfigValidation.ValidationResult.Ok "a configured sender is no finding"
        }

        INotificationSinkContract.tests
            "SendGridNotificationSink (not configured)"
            (fun () ->
                SendGridNotificationSink.ofSetup
                    (NotificationAddressBook.NoOpNotificationAddressBook())
                    (emptySecretStore ())
                    (unconfigured ())
                    None)
            (fun scopeId -> {
                emailEnvelope () with
                    ScopeId = scopeId
            })
    ]

let tests = testList "SendGrid" [ contractTests; setupTests ]