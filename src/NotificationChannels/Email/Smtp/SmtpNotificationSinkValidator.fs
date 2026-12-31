module ToolUp.Platform.NotificationChannels.Email.SmtpValidator

open System
open System.Net.Sockets
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.NotificationChannels.Email.Smtp

// ─── SMTP config preflight ──────────────────────────────────
//
// TCP-connect to the configured `Host:Port`. We deliberately do NOT
// authenticate, issue STARTTLS, or send SMTP commands — credential-
// using probes generate audit-log noise on the SMTP server and
// connection-level reachability is sufficient signal for "is the
// server up at deploy time". A successful TCP handshake means the
// SMTP daemon is listening; whether it accepts our credentials is a
// runtime concern surfaced through the existing
// `TransactionalDispatcher` retry / dead-letter path.
//
// Mirrors the `SmtpNotificationSinkHealth` probe exactly; the
// validator runs once at compose end while the health probe runs on
// every `/ready` poll.

// The name says which line the recipients are on, because the start-up
// log prints every check's name and a passing check carries no message.

type private Impl(settings: SmtpSettings) =
    let recipients =
        match settings.RecipientLine with
        | SmtpRecipientLine.To -> "To"
        | SmtpRecipientLine.Bcc -> "Bcc"

    interface IConfigValidator with
        member _.Name =
            sprintf "smtp-notification (%s:%d, recipients in %s)" settings.Host settings.Port recipients

        member _.Timeout = TimeSpan.FromSeconds 5.0

        member _.Validate() = async {
            try
                use client = new TcpClient()
                do! client.ConnectAsync(settings.Host, settings.Port) |> Async.AwaitTask
                return Ok
            with ex ->
                return Error(sprintf "TCP connect to %s:%d failed: %s" settings.Host settings.Port ex.Message)
        }

/// Construct a validator from explicit settings. Matches the
/// `SmtpNotificationSink.create` shape so deployments wiring custom
/// settings can re-use the same record.
let create (settings: SmtpSettings) : IConfigValidator = Impl(settings) :> IConfigValidator

/// Read SMTP settings from env via `SmtpSettings.fromEnv` and return a
/// validator. Fails fast on missing required vars — same contract as
/// `SmtpNotificationSink.fromEnv`. Use only when the deployment has
/// already decided to compose the SMTP companion, so the failure
/// shape matches the sink's.
let fromEnv () : IConfigValidator = create (SmtpSettings.fromEnv ())

/// The start-up check a setup comes to: a configured setup checks as `create` does; an unconfigured one answers one
/// `Warning` line, the start-up finding, saying mail is not configured, which settings are missing and that every
/// email is refused until they are set.
let ofSetup (setup: SmtpSetup) : IConfigValidator =
    match setup with
    | SmtpSetup.Configured settings -> create settings
    | SmtpSetup.Unconfigured missing ->
        let finding = notConfigured missing

        { new IConfigValidator with
            member _.Name = "smtp-notification (not configured)"
            member _.Timeout = TimeSpan.FromSeconds 1.0
            member _.Validate() = async { return Warning finding }
        }