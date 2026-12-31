# SMTP transactional notification sink

The SDK-default email backend. Implements `INotificationSink` over
[MailKit](https://github.com/jstedfast/MailKit) — MIT-licensed, no
paid dependency, GP 2 holds. Works against any vanilla SMTP server:
customer-owned mail relays, MailHog / Mailpit for local dev, AWS SES
SMTP-mode endpoints, etc.

## Activation

Two paths:

1. **Env-driven** (`SmtpSettings.fromEnv ()` reads these; the composition
   root still chooses the sink with `ServerApp.withTransactionalSink`):
   ```bash
   TOOLUP_SMTP_HOST=smtp.example.com
   TOOLUP_SMTP_PORT=587
   TOOLUP_SMTP_USERNAME=apikey
   TOOLUP_SMTP_PASSWORD=…
   TOOLUP_SMTP_TLS=true
   TOOLUP_SMTP_FROM=noreply@example.com
   TOOLUP_SMTP_FROM_NAME=ExampleCo
   TOOLUP_SMTP_RECIPIENTS=to   # or bcc
   ```

2. **Explicit construction** in your composition root:
   ```fsharp skip=fragment
   let addressBook = NotificationAddressBook.BlobBackedNotificationAddressBook(blobStorage, Some logger) :> INotificationAddressBook
   let settings: SmtpSettings = {
       Host = "smtp.example.com"
       Port = 587
       Username = Some "apikey"
       Password = Some "…"
       UseTls = true
       DefaultFromAddress = "noreply@example.com"
       DefaultFromDisplayName = Some "ExampleCo"
       RecipientLine = SmtpRecipientLine.To
   }

   let smtpSink = SmtpNotificationSink.create addressBook settings (Some logger)

   ServerApp.empty
   |> ServerApp.withStorage blobStorage
   |> ServerApp.withTransactionalSink smtpSink
   |> ServerApp.run
   ```

## Which line the recipients are on

One send is one message, whatever the number of recipients.
`TOOLUP_SMTP_RECIPIENTS` (`SmtpSettings.RecipientLine`) says where they
go, in any letter case:

| Value | To line | Who reads a recipient's address |
|---|---|---|
| `to`, or unset | every recipient | every recipient |
| `bcc` | the sender's own address | the mail server alone |

Under `bcc` the message carries no Bcc header: the recipients are on the
SMTP envelope only, each of them once, and the sender is sent no copy
unless it is a recipient. Any other value is refused at start, naming the
setting. `SmtpValidator` names a configured sink with the line it uses,
so the start-up log says `recipients in To` or `recipients in Bcc`.

## Starting before mail is set up

`SmtpSettings.fromEnv ()` throws when the host, port or sender is unset.
A host that may start before its deployment has set up mail reads
`SmtpSetup.fromEnv ()` instead:

- **none of the `TOOLUP_SMTP_*` variables set** — `Unconfigured`. The
  host starts; the sink refuses every email as `PermanentFailure` naming
  `TOOLUP_SMTP_HOST`, `TOOLUP_SMTP_PORT` and `TOOLUP_SMTP_FROM` (recorded
  as `NotificationDeliveryFailed`, never as sent); the health probe
  reports `Degraded`; and the start-up check is one warning line.
- **some set, one of those three missing, an unreadable port or an
  unknown recipient line** — it raises at start, naming each. Nothing is
  defaulted.
- **all set** — `Configured`, exactly as `create` builds.

```fsharp skip=fragment
let setup = SmtpSetup.fromEnv ()

ServerApp.empty
|> ServerApp.withTransactionalSink (SmtpNotificationSink.ofSetup addressBook setup (Some logger))
|> ServerApp.withHealthCheck (SmtpHealth.ofSetup setup)
|> ServerApp.withConfigValidator (SmtpValidator.ofSetup setup)
|> ServerApp.run
```

## Failure classification

| SMTP response | `SinkResult` |
|---|---|
| 4xx command | `TransientFailure` (retried) |
| 5xx command | `PermanentFailure` |
| Socket / TLS error | `TransientFailure` |
| Other exception | `TransientFailure` (dispatcher promotes to permanent on retry exhaustion) |

## Limitations

- **Templated email is not supported.** SMTP has no vendor-side
  template substitution; `TemplatedEmail` envelopes return
  `PermanentFailure`. Use the SendGrid companion for templates.
- **Connection per send.** Fresh SMTP connection on every dispatch.
  Adds ~50 ms latency per send; an obvious follow-up is connection
  pooling.

## See also

- `src/ToolUp.Platform/TECHNICAL_GUIDE.md` — transactional notification
  dispatcher, including its retry / audit semantics.
