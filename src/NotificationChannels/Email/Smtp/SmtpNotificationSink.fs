module ToolUp.Platform.NotificationChannels.Email.Smtp

open System
open MailKit.Net.Smtp
open MimeKit
open ToolUp.Platform
open ToolUp.Platform.ProviderExceptions
open ToolUp.Platform.Jobs

// ─── Public surface ──────────────────────────────────────────────
//
// SDK-default email sink. Implements `INotificationSink`
// over MailKit's `SmtpClient` (MIT-licensed, no paid deps required —
// works against any vanilla SMTP server: customer-owned mail relay,
// MailHog / Mailpit for local dev, AWS SES / SendGrid SMTP-mode
// endpoints).
//
// **Why MailKit instead of `System.Net.Mail.SmtpClient`.** The BCL
// implementation is officially deprecated for new code; MailKit is
// the actively maintained successor recommended by Microsoft. MIT-
// licensed under MimeKit so GP 2 (no paid deps) holds.
//
// **Connection per send vs. pooled.** The current implementation
// opens a fresh SMTP connection for each `Send` call. SMTP is
// connection-oriented, so a real production deployment with high
// volume would want connection pooling — that's a follow-up
// optimisation; the fresh-connection-per-send path is simpler to
// reason about, easier to test, and trades off latency (~50ms per
// send for connection setup) against throughput rather than
// correctness.

/// Which line of the message holds the recipients of one send. A send is one message either way, and every
/// recipient is on its envelope.
[<RequireQualifiedAccess>]
type SmtpRecipientLine =
    /// Every recipient is on the To line, so each reads the others' addresses.
    | To
    /// No recipient is named in the message, so none reads another's address. The To line holds the sender's own.
    | Bcc

/// Connection settings for the SMTP sink. `fromEnv` builds one from
/// the documented `TOOLUP_SMTP_*` environment variables. Apps that
/// load settings from a different source (a config file, a deployment
/// secret manager, KMS-encrypted env) construct this record directly.
type SmtpSettings = {
    /// SMTP server hostname or IP.
    Host: string
    /// Port number. Conventionally 25 (legacy / no encryption), 587
    /// (STARTTLS submission), or 465 (implicit TLS).
    Port: int
    /// SASL username for AUTH, or `None` for an open relay.
    Username: string option
    /// SASL password / API token used as password.
    Password: string option
    /// `true` to enable STARTTLS / implicit TLS based on `Port`. MailKit
    /// auto-detects: port 465 → implicit TLS, 587 → STARTTLS, 25 →
    /// plain unless the server advertises STARTTLS.
    UseTls: bool
    /// Default `From:` address when the publishing scope's
    /// `_platform.notification_prefs.email.fromAddress` config is
    /// blank. Empty string = no fallback (sink rejects with
    /// `PermanentFailure` so the audit trail records the gap).
    DefaultFromAddress: string
    /// Display name attached to the default `From:` address.
    DefaultFromDisplayName: string option
    /// Which line of the message holds the recipients of one send.
    RecipientLine: SmtpRecipientLine
}

/// What a deployment's `TOOLUP_SMTP_*` settings come to at start.
[<RequireQualifiedAccess>]
type SmtpSetup =
    /// The host, port and sender are set and readable: the sink sends with these settings.
    | Configured of
        /// The settings the sink sends with.
        settings: SmtpSettings
    /// None of the sink's settings is set. The host starts, says so at start and through health, and the sink
    /// refuses every send by naming `missing`, the settings it cannot send without.
    | Unconfigured of
        /// The settings the sink cannot send without, each by its variable name.
        missing: string list

module SmtpSettings =
    /// The recipient line `raw` names, blank read as unset and unset as To. `Error` names the setting and the values
    /// it admits, so a value the sink does not know is read as neither.
    let private recipientLine (raw: string option) : Result<SmtpRecipientLine, string> =
        let key = ConfigKeys.key ConfigKeys.Names.smtpRecipients

        match ConfigKeys.ConfigKey.ruleViolation key raw, raw with
        | Some refusal, _ -> Error refusal
        | None, Some v when v.Trim().Equals("bcc", StringComparison.OrdinalIgnoreCase) -> Ok SmtpRecipientLine.Bcc
        | None, _ -> Ok SmtpRecipientLine.To

    /// Read connection details from the standard env vars:
    ///   TOOLUP_SMTP_HOST       — required
    ///   TOOLUP_SMTP_PORT       — required, parsed as int
    ///   TOOLUP_SMTP_USERNAME   — optional (open relay if absent)
    ///   TOOLUP_SMTP_PASSWORD   — optional, paired with username
    ///   TOOLUP_SMTP_TLS        — "true" / "false" (default: true)
    ///   TOOLUP_SMTP_FROM       — required default `From:` address
    ///   TOOLUP_SMTP_FROM_NAME  — optional `From:` display name
    ///   TOOLUP_SMTP_RECIPIENTS — "to" / "bcc" (default: to)
    ///
    /// Throws on missing required env vars, and on a recipient line it
    /// does not know — a deployment with an
    /// `EnabledSmtp` config but no host / from is misconfigured and
    /// should fail loudly at startup, not silently swallow every send.
    /// A host that may start before its mail is set up reads
    /// `SmtpSetup.fromEnv` instead.
    let fromEnv () : SmtpSettings =
        let read name =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> None
            | v -> Some v

        let readRequired name =
            match read name with
            | Some v -> v
            | None -> failwithf "Smtp: env var %s is required" name

        let port =
            match Int32.TryParse(readRequired ConfigKeys.Names.smtpPort) with
            | true, n when n >= 1 && n <= 65535 -> n
            | _ -> failwithf "Smtp: TOOLUP_SMTP_PORT must be an integer in 1-65535"

        let useTls =
            match read ConfigKeys.Names.smtpTls with
            | Some v -> v.Equals("false", StringComparison.OrdinalIgnoreCase) |> not
            | None -> true

        let recipients =
            match recipientLine (read ConfigKeys.Names.smtpRecipients) with
            | Ok line -> line
            | Error refusal -> failwithf "Smtp: %s" refusal

        {
            Host = readRequired ConfigKeys.Names.smtpHost
            Port = port
            Username = read ConfigKeys.Names.smtpUsername
            Password = read ConfigKeys.Names.smtpPassword
            UseTls = useTls
            DefaultFromAddress = readRequired ConfigKeys.Names.smtpFrom
            DefaultFromDisplayName = read ConfigKeys.Names.smtpFromName
            RecipientLine = recipients
        }

    /// Read the sink's settings through `lookup`, which gives a setting's value by name, `None` when it is unset.
    /// `Ok Unconfigured` when none of the `TOOLUP_SMTP_*` settings is set; `Ok Configured` when the host, port and
    /// sender are set, the port is an integer in 1-65535 and the recipient line is unset or one the sink knows.
    /// Anything else, a partly set sink, an unreadable port or an unknown recipient line, is `Error` naming every
    /// such setting: no host, port or sender is ever defaulted.
    let read (lookup: string -> string option) : Result<SmtpSetup, string> =
        let value name =
            lookup name |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let required = [
            ConfigKeys.Names.smtpHost
            ConfigKeys.Names.smtpPort
            ConfigKeys.Names.smtpFrom
        ]

        let optional = [
            ConfigKeys.Names.smtpUsername
            ConfigKeys.Names.smtpPassword
            ConfigKeys.Names.smtpTls
            ConfigKeys.Names.smtpFromName
            ConfigKeys.Names.smtpRecipients
        ]

        let port =
            value ConfigKeys.Names.smtpPort
            |> Option.map (fun v ->
                match Int32.TryParse v with
                | true, n when n >= 1 && n <= 65535 -> Some n
                | _ -> None)

        let recipients = recipientLine (value ConfigKeys.Names.smtpRecipients)

        if required @ optional |> List.forall (value >> Option.isNone) then
            Ok(SmtpSetup.Unconfigured required)
        else
            match value ConfigKeys.Names.smtpHost, port, value ConfigKeys.Names.smtpFrom, recipients with
            | Some host, Some(Some port), Some from, Ok line ->
                Ok(
                    SmtpSetup.Configured {
                        Host = host
                        Port = port
                        Username = value ConfigKeys.Names.smtpUsername
                        Password = value ConfigKeys.Names.smtpPassword
                        UseTls =
                            value ConfigKeys.Names.smtpTls
                            |> Option.forall (fun v -> not (v.Equals("false", StringComparison.OrdinalIgnoreCase)))
                        DefaultFromAddress = from
                        DefaultFromDisplayName = value ConfigKeys.Names.smtpFromName
                        RecipientLine = line
                    }
                )
            | Some _, Some(Some _), Some _, Error refusal ->
                Error(sprintf "the SMTP sink cannot be started: %s" refusal)
            | _ ->
                let faults = [
                    for name in required do
                        if (value name).IsNone then
                            sprintf "%s is not set" name
                    if port = Some None then
                        sprintf "%s is not an integer in 1-65535" ConfigKeys.Names.smtpPort

                    match recipients with
                    | Error refusal -> refusal.TrimEnd '.'
                    | Ok _ -> ()
                ]

                Error(
                    sprintf
                        "the SMTP sink is partly configured and cannot send: %s. Set %s, or none of the TOOLUP_SMTP_* settings to start without mail."
                        (String.concat "; " faults)
                        (String.concat ", " required)
                )

/// The one line an unconfigured sink refuses each send with, and its start-up finding says.
let internal notConfigured (missing: string list) =
    let names =
        match List.rev missing with
        | [] -> "its settings"
        | [ one ] -> one
        | last :: rest -> sprintf "%s and %s" (rest |> List.rev |> String.concat ", ") last

    let are = if List.length missing = 1 then "is" else "are"

    sprintf "mail is not configured: %s %s not set, so the SMTP sink refuses every email until %s set" names are are

/// Reading the SMTP sink's setup at start.
module SmtpSetup =
    /// Read the setup from the process environment. Raises, naming every setting at fault, when the sink is
    /// partly set, its port unreadable or its recipient line unknown, so a host that composes the sink at start is
    /// refused there.
    let fromEnv () : SmtpSetup =
        match SmtpSettings.read (Environment.GetEnvironmentVariable >> Option.ofObj) with
        | Ok setup -> setup
        | Error refusal -> invalidOp refusal

/// Stable provider string — separate constant so test code asserts
/// against the same value the dispatcher route sees. The sink's
/// `Kind` is a `NotificationKind.SinkKind` DU value, not a string;
/// the wire-format representation is `SinkKind.toWireString`.
[<Literal>]
let private ProviderName = "Smtp"

/// Build a MimeKit `MimeMessage` from an `EmailEnvelope`'s
/// `EmailContent`, its To line placed by `line`. Under `Bcc` the
/// message names no recipient at all, not even in a Bcc header, so no
/// later step has one to strip: the envelope alone carries them, and To
/// holds the sender, because some servers refuse or mark down a message
/// with no To. `TemplatedEmail` is an `Error` because SMTP has no
/// vendor-side template substitution — the sink rejects templated
/// envelopes with `PermanentFailure` so deployments switching from a
/// templated provider (SendGrid) to SMTP fail fast rather than
/// silently dropping the variables map.
let private buildMessage
    (line: SmtpRecipientLine)
    (fromAddress: MailboxAddress)
    (toAddresses: MailboxAddress list)
    (content: EmailContent)
    : Result<MimeMessage, string> =
    match content with
    | InlineEmail(subject, bodyText, bodyHtml) ->
        let msg = new MimeMessage()
        msg.From.Add fromAddress

        match line with
        | SmtpRecipientLine.To ->
            for addr in toAddresses do
                msg.To.Add addr
        | SmtpRecipientLine.Bcc -> msg.To.Add fromAddress

        msg.Subject <- subject

        let body = BodyBuilder()
        body.TextBody <- bodyText

        match bodyHtml with
        | Some html -> body.HtmlBody <- html
        | None -> ()

        msg.Body <- body.ToMessageBody()
        Ok msg
    | TemplatedEmail _ ->
        Error
            "SMTP does not support vendor-side templates; switch to a templated sink (SendGrid) or rewrite as InlineEmail"

/// Resolve the `From:` address for `scopeId`. The current
/// implementation uses the settings-supplied default; per-team
/// override (`_platform.notification_prefs.email.fromAddress`) is a
/// follow-up that needs `IConfigStore` resolution.
let private resolveFromAddress (settings: SmtpSettings) (_scopeId: string) : Result<MailboxAddress, string> =
    if String.IsNullOrWhiteSpace settings.DefaultFromAddress then
        Error "no From: address configured (set TOOLUP_SMTP_FROM or pass DefaultFromAddress)"
    else
        try
            let display = settings.DefaultFromDisplayName |> Option.defaultValue ""
            Ok(MailboxAddress(display, settings.DefaultFromAddress))
        with ex ->
            Error $"From: address parse failed: {settings.DefaultFromAddress} — {ex.GetType().Name}: {ex.Message}"

// Map a vendor-neutral `EmailAddress` to MailKit's `MailboxAddress`.
// MimeKit is used at the wire boundary only — `EmailAddress`
// stays in the shared layer, where the SendGrid sink reuses it.
// Vendor exceptions can surface at the `with` handlers below wrapped
// in `AggregateException` — MailKit's connect/authenticate/disconnect
// calls are non-generic `Task` awaits, the highest-risk shape for the
// class the first armed cloud-parity run (2026-08-27) proved live in
// the AWS companions. A wrapped `SmtpCommandException` would lose the
// mechanical 4xx-transient / 5xx-permanent classification. Match
// through the wrapper: flatten and take the single inner exception a
// one-Task await carries; a bare exception passes through unchanged.
//
// The match is the shared `ToolUp.Platform.ProviderExceptions` (`ProviderException` / `Unwrapped`).

let private toMailbox (addr: EmailAddress) : MailboxAddress =
    let display = addr.DisplayName |> Option.defaultValue ""
    MailboxAddress(display, addr.Address)

/// SMTP-backed transactional email sink. `addressBook` is the SDK's
/// `INotificationAddressBook` (default `BlobBackedNotificationAddressBook`,
/// or a directory-driven impl), used to resolve `Recipients` to
/// concrete `EmailAddress`es at dispatch time. `settings` carries the
/// SMTP connection details; `logger` is optional so tests can run
/// silent.
type SmtpNotificationSink(addressBook: INotificationAddressBook, settings: SmtpSettings, logger: ILogger option) =

    let logWarn (message: string) =
        match logger with
        | Some l -> l.Warn message
        | None -> ()

    /// Resolve every recipient to an address, dropping the ones with
    /// none. The parameter is a
    /// `RecipientId list`: an `External` recipient resolves through the
    /// address book's consent-gated arm, so a contact with no live
    /// opt-in yields nothing here exactly as a user with no address
    /// does. The REFUSAL that distinguishes the two is recorded
    /// upstream by the consent filter, before the envelope reaches any
    /// sink.
    let resolveRecipients (scopeId: string) (recipients: RecipientId list) : Async<MailboxAddress list> = async {
        let resolutions =
            recipients
            |> List.map (fun recipient -> async {
                let! email = addressBook.ResolveEmail(recipient, scopeId)
                return email |> Option.map toMailbox
            })
            |> Async.Parallel

        let! addresses = resolutions
        return addresses |> Array.choose id |> Array.toList
    }

    interface INotificationSink with
        member _.Kind = NotificationKind.SinkKind.Email
        member _.Provider = ProviderName

        member _.Send(scopeId, envelope) = async {
            match envelope.Notification with
            | TransactionalEmail email ->
                let! recipients = resolveRecipients scopeId email.Recipients

                if List.isEmpty recipients then
                    return SinkResult.Skipped "no_addressable_recipients"
                else
                    match resolveFromAddress settings scopeId with
                    | Error err -> return SinkResult.PermanentFailure err
                    | Ok fromAddr ->
                        match buildMessage settings.RecipientLine fromAddr recipients email.Content with
                        | Error err -> return SinkResult.PermanentFailure err
                        | Ok message ->
                            // Forward the caller's CorrelationId as
                            // RFC 5322 Message-ID when present so
                            // vendor-side dedup (SES, SendGrid) and
                            // operator audit cross-reference work.
                            match email.CorrelationId with
                            | Some corr ->
                                try
                                    message.MessageId <- corr
                                with _ ->
                                    ()
                            | None -> ()

                            try
                                use client = new SmtpClient()

                                let secureOption =
                                    if settings.UseTls then
                                        MailKit.Security.SecureSocketOptions.Auto
                                    else
                                        MailKit.Security.SecureSocketOptions.None

                                do!
                                    client.ConnectAsync(settings.Host, settings.Port, secureOption)
                                    |> Async.AwaitTask

                                match settings.Username, settings.Password with
                                | Some u, Some p -> do! client.AuthenticateAsync(u, p) |> Async.AwaitTask
                                | _ -> ()

                                // Under `Bcc` the envelope is given,
                                // not read off the message, whose To
                                // line is the sender: the sender is
                                // sent no copy.
                                let! _ =
                                    match settings.RecipientLine with
                                    | SmtpRecipientLine.To -> client.SendAsync message |> Async.AwaitTask
                                    | SmtpRecipientLine.Bcc ->
                                        client.SendAsync(message, fromAddr, recipients) |> Async.AwaitTask

                                do! client.DisconnectAsync(true) |> Async.AwaitTask

                                // SMTP doesn't return a vendor-side
                                // message id; the message-id header
                                // (caller's CorrelationId or a MimeKit-
                                // generated Guid) is the closest
                                // equivalent.
                                return SinkResult.Delivered(Some message.MessageId)
                            with
                            | ProviderException(ex: SmtpCommandException) ->
                                // SMTP error codes 4xx are transient
                                // (mailbox temporarily unavailable,
                                // service shutting down, exceeded
                                // storage allocation); 5xx are
                                // permanent (bad address, message
                                // rejected). MailKit's
                                // SmtpCommandException carries the
                                // numeric status code so we classify
                                // mechanically.
                                let code = int ex.StatusCode

                                if code >= 400 && code < 500 then
                                    return SinkResult.TransientFailure(sprintf "SMTP %d: %s" code ex.Message)
                                else
                                    return SinkResult.PermanentFailure(sprintf "SMTP %d: %s" code ex.Message)
                            | ProviderException(ex: System.Net.Sockets.SocketException) ->
                                // Network-level failure: connection
                                // refused, DNS lookup failed, TCP
                                // reset. All transient — retry could
                                // succeed.
                                return SinkResult.TransientFailure(sprintf "SMTP socket: %s" ex.Message)
                            | Unwrapped ex ->
                                // Any other exception (TLS handshake
                                // failure, protocol parse error) is
                                // also transient by default — the
                                // dispatcher's retry budget will
                                // promote it to permanent if it keeps
                                // failing, and that promotion is the
                                // correct audit shape.
                                logWarn $"[SmtpNotificationSink] unhandled exception: {ex.GetType().Name}: {ex.Message}"
                                return SinkResult.TransientFailure(sprintf "%s: %s" (ex.GetType().Name) ex.Message)
            | other ->
                // Non-email notifications shouldn't reach this sink
                // (the dispatcher routes by Kind). Defensive case:
                // PermanentFailure rather than panic so the audit
                // trail records the routing bug.
                return
                    SinkResult.PermanentFailure
                        $"SmtpNotificationSink received unexpected notification kind: {NotificationKind.ofNotification other}"
        }

module SmtpNotificationSink =
    /// Construct an `INotificationSink` from explicit settings.
    /// Apps wanting per-deployment custom config (a YAML file, KMS
    /// secrets) build `SmtpSettings` themselves.
    let create
        (addressBook: INotificationAddressBook)
        (settings: SmtpSettings)
        (logger: ILogger option)
        : INotificationSink =
        SmtpNotificationSink(addressBook, settings, logger) :> _

    /// Construct an `INotificationSink` reading SMTP settings from the
    /// `TOOLUP_SMTP_*` env vars. Convenient for the common case where
    /// the deployment already exposes mail credentials through env.
    /// Fails fast on missing env vars — see `SmtpSettings.fromEnv`.
    let fromEnv (addressBook: INotificationAddressBook) (logger: ILogger option) : INotificationSink =
        SmtpNotificationSink(addressBook, SmtpSettings.fromEnv (), logger) :> _

    /// Construct the sink a setup comes to: a configured setup sends as `create` does; an unconfigured one yields
    /// a sink that refuses every send as a `PermanentFailure` naming the settings it cannot send without, so the
    /// dispatcher records each send as failed, never as delivered.
    let ofSetup
        (addressBook: INotificationAddressBook)
        (setup: SmtpSetup)
        (logger: ILogger option)
        : INotificationSink =
        match setup with
        | SmtpSetup.Configured settings -> create addressBook settings logger
        | SmtpSetup.Unconfigured missing ->
            let refusal = notConfigured missing

            { new INotificationSink with
                member _.Kind = NotificationKind.SinkKind.Email
                member _.Provider = ProviderName
                member _.Send(_, _) = async { return SinkResult.PermanentFailure refusal }
            }