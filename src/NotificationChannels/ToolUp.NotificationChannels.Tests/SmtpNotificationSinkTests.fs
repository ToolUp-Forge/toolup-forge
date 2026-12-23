module ToolUp.NotificationChannels.Tests.SmtpNotificationSinkTests

open ToolUp.Platform
open ToolUp.Platform.NotificationChannels.Email.Smtp
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Jobs
open ToolUp.Platform.Tests.InProcess
open Expecto
open ToolUp.Platform.HealthChecks
open ToolUp.Platform.NotificationChannels.Email

/// Bind `INotificationSinkContract` to the SDK SMTP sink. The factory
/// returns a sink configured against a deliberately-unreachable host:
///
///   * `Kind` and `Provider` assertions verify metadata regardless of
///     connection state.
///   * The "Send returns a SinkResult" assertion exercises the
///     classification path — connection refused / DNS-fail surfaces as
///     `SinkResult.TransientFailure`, which IS a valid result per the
///     contract. The point is that vendor failures must not throw.
///
/// A separate env-gated integration test (against MailHog / Mailpit
/// in `TOOLUP_SMTP_TEST_*`) exercises the happy path; that test is
/// not part of this contract binding because it requires external
/// infrastructure.
let private contractTests =
    let factory () =
        let addressBook =
            NotificationAddressBook.NoOpNotificationAddressBook() :> INotificationAddressBook

        let settings: SmtpSettings = {
            Host = "localhost.invalid" // unreachable; Send returns TransientFailure
            Port = 25
            Username = None
            Password = None
            UseTls = false
            DefaultFromAddress = "noreply@example.com"
            DefaultFromDisplayName = None
        }

        SmtpNotificationSink.create addressBook settings None

    let sampleEnvelope (scopeId: string) : NotificationEnvelope =
        let payload: EmailEnvelope = {
            Recipients = [ RecipientId.User(UserId "user-x") ]
            Content = InlineEmail("Test subject", "Test body", None)
            CorrelationId = None
        }

        NotificationEnvelope.create scopeId (TransactionalEmail payload)

    INotificationSinkContract.tests "SmtpNotificationSink" factory sampleEnvelope

// ─── A sink the deployment has not set up ────────────────────────

let private lookupOf (pairs: (string * string) list) =
    let map = Map.ofList pairs
    fun name -> map.TryFind name

let private required = [
    ConfigKeys.Names.smtpHost
    ConfigKeys.Names.smtpPort
    ConfigKeys.Names.smtpFrom
]

let private complete = [
    ConfigKeys.Names.smtpHost, "smtp.example.com"
    ConfigKeys.Names.smtpPort, "587"
    ConfigKeys.Names.smtpFrom, "noreply@example.com"
]

let private emailEnvelope (scopeId: string) =
    let payload: EmailEnvelope = {
        Recipients = [ RecipientId.User(UserId "user-x") ]
        Content = InlineEmail("Test subject", "Test body", None)
        CorrelationId = None
    }

    NotificationEnvelope.create scopeId (TransactionalEmail payload)

let private unconfigured () =
    match SmtpSettings.read (lookupOf []) with
    | Ok setup -> setup
    | Error refusal -> failtestf "no settings must not be refused: %s" refusal

let private unconfiguredSink () =
    SmtpNotificationSink.ofSetup (NotificationAddressBook.NoOpNotificationAddressBook()) (unconfigured ()) None

let private expectRefusedAtStart (pairs: (string * string) list) (named: string list) =
    match SmtpSettings.read (lookupOf pairs) with
    | Error refusal ->
        for setting in named do
            Expect.stringContains refusal setting (sprintf "the refusal of %A names %s" pairs setting)
    | Ok setup -> failtestf "%A must be refused at start, and read as %A" pairs setup

let private refusalWordingTests =
    let refusalFor (missing: string list) = async {
        let sink =
            SmtpNotificationSink.ofSetup
                (NotificationAddressBook.NoOpNotificationAddressBook())
                (SmtpSetup.Unconfigured missing)
                None

        match! sink.Send("scope-test", emailEnvelope "scope-test") with
        | SinkResult.PermanentFailure reason -> return reason
        | other -> return failtestf "an unconfigured sink must refuse, got %A" other
    }

    let says (missing: string list) (expected: string) = async {
        let! reason = refusalFor missing
        Expect.equal reason expected (sprintf "the refusal for %A" missing)
    }

    testList "the refusal reads as a sentence" [
        testCaseAsync "one missing setting: until it is set"
        <| says [ "A" ] "mail is not configured: A is not set, so the SMTP sink refuses every email until it is set"

        testCaseAsync "several missing settings: until they are set"
        <| says
            [ "A"; "B"; "C" ]
            "mail is not configured: A, B and C are not set, so the SMTP sink refuses every email until they are set"

        testCaseAsync "no setting listed: the plural"
        <| says
            []
            "mail is not configured: its settings are not set, so the SMTP sink refuses every email until they are set"
    ]

let private setupTests =
    testList "SmtpSetup" [
        refusalWordingTests

        test "no settings: the setup is unconfigured and names the host, port and sender" {
            Expect.equal
                (SmtpSettings.read (lookupOf []))
                (Ok(SmtpSetup.Unconfigured required))
                "none of the sink's settings set is not a refusal"
        }

        testCaseAsync "no settings: the sink composes and refuses a send by naming the settings"
        <| async {
            let sink = unconfiguredSink ()
            Expect.equal sink.Provider "Smtp" "the refusing sink keeps the provider label"
            Expect.equal sink.Kind NotificationKind.SinkKind.Email "and its kind"
            let! result = sink.Send("scope-test", emailEnvelope "scope-test")

            match result with
            | SinkResult.PermanentFailure reason ->
                for setting in required do
                    Expect.stringContains reason setting "the refusal names the setting"

                Expect.stringContains reason "not configured" "the refusal says mail is not configured"
            | other -> failtestf "an unconfigured sink must refuse, got %A" other
        }

        testCaseAsync "no settings: a refused send is recorded as a delivery failure, never as sent"
        <| async {
            let! rows = SendGridNotificationSinkTests.RefusedSend.audit (unconfiguredSink ())
            SendGridNotificationSinkTests.RefusedSend.expectRefused rows required
        }

        testCaseAsync "no settings: the health probe reports degraded, naming the settings"
        <| async {
            let probe = SmtpHealth.ofSetup (unconfigured ())
            Expect.equal probe.Name "transactional_sink:smtp" "the probe keeps its name"
            let! result = probe.Check()

            match result with
            | Degraded message ->
                for setting in required do
                    Expect.stringContains message setting "names the setting"
            | other -> failtestf "an unconfigured sink is degraded, not %A" other
        }

        testCaseAsync "no settings: the start-up finding is one warning line naming the settings and what is refused"
        <| async {
            let! result = (SmtpValidator.ofSetup (unconfigured ())).Validate()

            match result with
            | ConfigValidation.Warning message ->
                for setting in required do
                    Expect.stringContains message setting "names the setting"

                Expect.stringContains message "not configured" "says mail is not configured"
                Expect.stringContains message "refuse" "says what will be refused"
                Expect.isFalse (message.Contains '\n') "one line"
            | other -> failtestf "an unconfigured sink is a start-up warning, not %A" other
        }

        test "some settings: a sink without one of host, port or sender is refused at start, naming each" {
            expectRefusedAtStart [ ConfigKeys.Names.smtpHost, "smtp.example.com" ] [
                ConfigKeys.Names.smtpPort
                ConfigKeys.Names.smtpFrom
            ]

            expectRefusedAtStart (List.tail complete) [ ConfigKeys.Names.smtpHost ]
            expectRefusedAtStart [ ConfigKeys.Names.smtpUsername, "apikey" ] required
            expectRefusedAtStart [ ConfigKeys.Names.smtpTls, "true" ] required
        }

        test "some settings: a refusal names only the settings at fault" {
            match SmtpSettings.read (lookupOf [ ConfigKeys.Names.smtpHost, "smtp.example.com" ]) with
            | Error refusal ->
                Expect.isFalse
                    (refusal.Contains(ConfigKeys.Names.smtpHost + " is"))
                    "the host is set, so the refusal does not name it as missing"
            | Ok setup -> failtestf "a host alone must be refused, read as %A" setup
        }

        test "an unreadable port is refused at start, never defaulted" {
            for port in [ "smtp"; "0"; "65536"; "-25" ] do
                expectRefusedAtStart
                    (complete
                     |> List.map (fun (k, v) -> k, (if k = ConfigKeys.Names.smtpPort then port else v)))
                    [ ConfigKeys.Names.smtpPort ]

            expectRefusedAtStart [ ConfigKeys.Names.smtpPort, "smtp" ] required
        }

        test "all settings: the setup is the settings fromEnv reads" {
            let all =
                complete
                @ [
                    ConfigKeys.Names.smtpUsername, "apikey"
                    ConfigKeys.Names.smtpPassword, "secret"
                    ConfigKeys.Names.smtpTls, "FALSE"
                    ConfigKeys.Names.smtpFromName, "ExampleCo"
                ]

            Expect.equal
                (SmtpSettings.read (lookupOf all))
                (Ok(
                    SmtpSetup.Configured {
                        Host = "smtp.example.com"
                        Port = 587
                        Username = Some "apikey"
                        Password = Some "secret"
                        UseTls = false
                        DefaultFromAddress = "noreply@example.com"
                        DefaultFromDisplayName = Some "ExampleCo"
                    }
                ))
                "every setting read as fromEnv reads it"

            match SmtpSettings.read (lookupOf complete) with
            | Ok(SmtpSetup.Configured settings) ->
                Expect.isTrue settings.UseTls "TLS is on unless it is set false, as fromEnv reads it"
                Expect.equal (settings.Username, settings.Password) (None, None) "an open relay when no account is set"
            | other -> failtestf "the host, port and sender configure the sink, read as %A" other
        }

        testCaseAsync "all settings: the sink, probe and start-up check are the ones the settings build"
        <| async {
            let settings: SmtpSettings = {
                Host = "localhost.invalid"
                Port = 25
                Username = None
                Password = None
                UseTls = false
                DefaultFromAddress = "noreply@example.com"
                DefaultFromDisplayName = None
            }

            let setup = SmtpSetup.Configured settings

            let sink =
                SmtpNotificationSink.ofSetup (NotificationAddressBook.NoOpNotificationAddressBook()) setup None

            let! result = sink.Send("scope-test", emailEnvelope "scope-test")

            match result with
            | SinkResult.Skipped _ -> ()
            | other -> failtestf "a configured sink sends as today: no addressable recipient skips, got %A" other

            Expect.equal (SmtpValidator.ofSetup setup).Name (SmtpValidator.create settings).Name "the same check"
            Expect.equal (SmtpHealth.ofSetup setup).Name (SmtpHealth.create settings).Name "the same probe"
        }

        INotificationSinkContract.tests "SmtpNotificationSink (not configured)" unconfiguredSink emailEnvelope
    ]

let tests = testList "Smtp" [ contractTests; setupTests ]