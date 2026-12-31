module ToolUp.NotificationChannels.Tests.SmtpNotificationSinkTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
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
            RecipientLine = SmtpRecipientLine.To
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

let private setupTests =
    testList "SmtpSetup" [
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
                    ConfigKeys.Names.smtpRecipients, "bcc"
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
                        RecipientLine = SmtpRecipientLine.Bcc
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
                RecipientLine = SmtpRecipientLine.To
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

// ─── Which line the recipients of a send are on ──────────────────

/// What a client handed a mail server over one connection: every line it sent, the address of each `RCPT TO`, and the
/// message of each `DATA`.
type private Session = {
    Bytes: string
    Envelope: string list
    Messages: string list
}

/// The session one send makes with a loopback mail server that accepts everything, and the send's result.
let private sendTo (settingsAt: int -> SmtpSettings) (addressBook: INotificationAddressBook) (email: EmailEnvelope) = async {
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()

    try
        let serve = async {
            use! client = listener.AcceptTcpClientAsync() |> Async.AwaitTask
            use stream = client.GetStream()
            use reader = new StreamReader(stream, Encoding.Latin1)

            use writer =
                new StreamWriter(stream, Encoding.Latin1, NewLine = "\r\n", AutoFlush = true)

            let bytes = StringBuilder()
            let envelope = ResizeArray<string>()
            let messages = ResizeArray<string>()

            let readLine () =
                match reader.ReadLine() with
                | null -> None
                | line ->
                    bytes.Append(line).Append('\n') |> ignore
                    Some line

            let rec readMessage (message: StringBuilder) =
                match readLine () with
                | None
                | Some "." -> messages.Add(string message)
                | Some line -> readMessage (message.Append(line).Append('\n'))

            let rec converse () =
                match readLine () with
                | None -> ()
                | Some line when line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase) ->
                    writer.WriteLine "221 bye"
                | Some line when line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase) ->
                    writer.WriteLine "354 go on"
                    readMessage (StringBuilder())
                    writer.WriteLine "250 accepted"
                    converse ()
                | Some line ->
                    if line.StartsWith("RCPT TO:<", StringComparison.OrdinalIgnoreCase) then
                        envelope.Add(line.Substring("RCPT TO:<".Length).Split('>')[0])

                    writer.WriteLine "250 ok"
                    converse ()

            writer.WriteLine "220 loopback"
            converse ()

            return {
                Bytes = string bytes
                Envelope = List.ofSeq envelope
                Messages = List.ofSeq messages
            }
        }

        let! session = Async.StartChild(serve, 30_000)
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let sink = SmtpNotificationSink.create addressBook (settingsAt port) None
        let! result = sink.Send("scope-test", NotificationEnvelope.create "scope-test" (TransactionalEmail email))
        let! session = session
        return result, session
    finally
        listener.Stop()
}

let private readers = [ "ann@example.com"; "bob@example.com"; "cy@example.com" ]

/// An address book whose users' ids are their addresses.
let private addressesAreIds =
    { new INotificationAddressBook with
        member _.ResolveEmail(recipient, _) = async {
            return
                match recipient with
                | RecipientId.User(UserId address) ->
                    Some {
                        Address = address
                        DisplayName = None
                    }
                | _ -> None
        }

        member _.ResolvePhone(_, _) = async { return None }
        member _.ResolvePushTokens(_, _) = async { return [] }
        member _.ResolveWhatsApp(_, _) = async { return None }
    }

/// One send to `recipients` with `TOOLUP_SMTP_RECIPIENTS` at `line`, or unset.
let private sendWith (line: string option) (recipients: string list) =
    let settingsAt (port: int) =
        let pairs = [
            ConfigKeys.Names.smtpHost, "127.0.0.1"
            ConfigKeys.Names.smtpPort, string port
            ConfigKeys.Names.smtpFrom, "noreply@example.com"
            ConfigKeys.Names.smtpTls, "false"
            for line in Option.toList line do
                ConfigKeys.Names.smtpRecipients, line
        ]

        match SmtpSettings.read (lookupOf pairs) with
        | Ok(SmtpSetup.Configured settings) -> settings
        | other -> failtestf "%A configures the sink, read as %A" pairs other

    sendTo settingsAt addressesAreIds {
        Recipients = recipients |> List.map (UserId >> RecipientId.User)
        Content = InlineEmail("Weekly report", "The report is ready.", Some "<p>The report is ready.</p>")
        CorrelationId = None
    }

/// The value of a header of a message on the wire, its continuation lines joined; `None` when it has none.
let private header (name: string) (message: string) =
    let head = message.Split("\n\n")[0]

    head.Replace("\n ", " ").Replace("\n\t", " ").Split '\n'
    |> Array.tryFind _.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)
    |> Option.map (fun line -> line.Substring(name.Length + 1).Trim())

let private expectOneMessage (result: SinkResult, session: Session) =
    match result with
    | SinkResult.Delivered _ -> ()
    | other -> failtestf "the server accepted the message, and the send answered %A" other

    Expect.hasLength session.Messages 1 "one send is one message"
    session.Messages.Head

let private recipientLineTests =
    testList "recipient line" [
        for line in [ None; Some "to"; Some "TO"; Some "  " ] do
            testCaseAsync (sprintf "%A: one message, every recipient on the To line and the envelope" line)
            <| async {
                let! result, session = sendWith line readers
                let message = expectOneMessage (result, session)
                let toLine = header "To" message |> Option.defaultValue ""

                Expect.equal
                    (toLine.Split(',') |> Array.map _.Trim() |> List.ofArray)
                    readers
                    "To is every recipient, in order"

                Expect.isNone (header "Bcc" message) "and there is no Bcc header"
                Expect.equal session.Envelope readers "the envelope is every recipient"
            }

        for line in [ "bcc"; "BCC"; " Bcc " ] do
            testCaseAsync (sprintf "%A: one message naming no recipient, every recipient on the envelope alone" line)
            <| async {
                let! result, session = sendWith (Some line) readers
                let message = expectOneMessage (result, session)

                Expect.equal (header "To" message) (Some "noreply@example.com") "To is the sender's own address"
                Expect.isNone (header "Bcc" message) "no Bcc header reaches the server"
                Expect.isNone (header "Resent-Bcc" message) "nor a resent one"
                Expect.equal session.Envelope readers "the envelope is every recipient, and not the sender"

                for reader in readers do
                    Expect.isFalse (message.Contains reader) (sprintf "the message names %s nowhere" reader)

                    Expect.equal
                        (session.Bytes.Split(reader).Length - 1)
                        1
                        (sprintf "%s crosses the wire once, on the envelope" reader)
            }

        testCaseAsync "bcc: a recipient listed twice is sent one copy, as on the To line"
        <| async {
            let twice = readers @ [ readers.Head.ToUpperInvariant() ]
            let! _, onTo = sendWith None twice
            let! _, onBcc = sendWith (Some "bcc") twice
            Expect.equal onTo.Envelope readers "the To line's envelope holds each address once"
            Expect.equal onBcc.Envelope onTo.Envelope "the Bcc envelope is the same"
        }

        testCaseAsync "bcc: a sender who is also a recipient is still sent the message"
        <| async {
            let withSender = readers @ [ "noreply@example.com" ]
            let! _, session = sendWith (Some "bcc") withSender
            Expect.equal session.Envelope withSender "no recipient is dropped"
        }

        test "an unknown value is refused at start, naming the setting and what it admits" {
            for value in [ "cc"; "both"; "true"; "to,bcc" ] do
                expectRefusedAtStart (complete @ [ ConfigKeys.Names.smtpRecipients, value ]) [
                    ConfigKeys.Names.smtpRecipients
                    value
                    "to, bcc"
                ]
        }

        test "an unknown value beside a missing setting: the refusal names both" {
            expectRefusedAtStart (List.tail complete @ [ ConfigKeys.Names.smtpRecipients, "cc" ]) [
                ConfigKeys.Names.smtpHost
                ConfigKeys.Names.smtpRecipients
            ]
        }

        test "the setting alone is a partly set sink, refused as a lone TLS setting is" {
            for value in [ "to"; "bcc" ] do
                expectRefusedAtStart [ ConfigKeys.Names.smtpRecipients, value ] required
        }

        test "fromEnv reads the setting, and refuses an unknown value by name" {
            let withEnvironment (pairs: (string * string) list) (body: unit -> unit) =
                let before =
                    pairs
                    |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

                try
                    for name, value in pairs do
                        Environment.SetEnvironmentVariable(name, value)

                    body ()
                finally
                    for name, value in before do
                        Environment.SetEnvironmentVariable(name, value)

            withEnvironment (complete @ [ ConfigKeys.Names.smtpRecipients, "bcc" ]) (fun () ->
                Expect.equal (SmtpSettings.fromEnv ()).RecipientLine SmtpRecipientLine.Bcc "bcc is read as Bcc")

            withEnvironment (complete @ [ ConfigKeys.Names.smtpRecipients, "" ]) (fun () ->
                Expect.equal (SmtpSettings.fromEnv ()).RecipientLine SmtpRecipientLine.To "unset is To")

            withEnvironment (complete @ [ ConfigKeys.Names.smtpRecipients, "cc" ]) (fun () ->
                Expect.throwsC (fun () -> SmtpSettings.fromEnv () |> ignore) (fun ex ->
                    Expect.stringContains ex.Message ConfigKeys.Names.smtpRecipients "the refusal names the setting"))
        }

        test "the start-up check of a configured sink says which line the recipients are on" {
            let nameWith (pairs: (string * string) list) =
                match SmtpSettings.read (lookupOf (complete @ pairs)) with
                | Ok setup -> (SmtpValidator.ofSetup setup).Name
                | Error refusal -> failtestf "refused: %s" refusal

            Expect.equal
                (nameWith [])
                "smtp-notification (smtp.example.com:587, recipients in To)"
                "the name the start-up log prints says To when the setting is unset"

            Expect.equal
                (nameWith [ ConfigKeys.Names.smtpRecipients, "bcc" ])
                "smtp-notification (smtp.example.com:587, recipients in Bcc)"
                "and Bcc when it is bcc"
        }
    ]
    |> testSequenced

let tests = testList "Smtp" [ contractTests; setupTests; recipientLineTests ]