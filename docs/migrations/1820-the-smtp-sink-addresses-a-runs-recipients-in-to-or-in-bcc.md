# Migration — Phase 1820: the SMTP sink addresses a run's recipients in To or in Bcc

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for code that builds `SmtpSettings` itself: the record gains a field. A deployment that sets nothing
new sends exactly as before. The composition profile moves to `server-app-host` 8.26.

**Affected:** a composition root that builds `SmtpSettings` as a record; a deployment that wants the recipients of one
email kept from reading each other's addresses; a tool that matches the SMTP start-up check by its full name, or that
reads `spec/` pinned at 8.25.

## What changes

- **A field and its type.** `SmtpSettings` (`ToolUp.NotificationChannels.Email.Smtp`) gains
  `RecipientLine: SmtpRecipientLine`, which is `SmtpRecipientLine.To` or `SmtpRecipientLine.Bcc`.
- **A setting.** `SmtpSettings.fromEnv`, `SmtpSettings.read` and `SmtpSetup.fromEnv` read it from
  `TOOLUP_SMTP_RECIPIENTS`, in any letter case:

  | Value | The message | The envelope |
  |---|---|---|
  | unset, blank or `to` | every recipient on the To line | every recipient |
  | `bcc` | the sender's own address on the To line; no recipient in any header | every recipient, and no one else |
  | anything else | the start is refused, naming the setting | |

  One send is one message under either. Set with no other `TOOLUP_SMTP_*` setting, it is a partly set sink, which
  `SmtpSetup.fromEnv` refuses as it refuses a lone `TOOLUP_SMTP_TLS`.
- **Why To holds the sender under `bcc`.** Some servers refuse or mark down a message with no To line. The address is the
  one From already shows, so it tells a recipient nothing new. The sender is not on the envelope, so its mailbox gets no
  copy and need not exist, unless it is itself a recipient of the send.
- **The start-up check's name.** `SmtpValidator.create` names its check
  `smtp-notification (<host>:<port>, recipients in To)`, or `in Bcc`, where it was `smtp-notification (<host>:<port>)`. The
  start-up log prints the name, so a configured sink says at start which line it uses.
- **The profile.** The environment profile gains `TOOLUP_SMTP_RECIPIENTS`, optional. No composition member, token or
  refusal class is added.

The SendGrid sink is unchanged and does not read the setting.

## What to do

Code that builds the record adds the field, with `To` to keep the behaviour it had:

```fsharp skip=fragment
let settings: SmtpSettings = {
    Host = "smtp.example.com"
    Port = 587
    Username = None
    Password = None
    UseTls = true
    DefaultFromAddress = "noreply@example.com"
    DefaultFromDisplayName = None
    RecipientLine = SmtpRecipientLine.To
}
```

Code that reads the settings from the environment changes nothing. To hide the recipients from each other, set
`TOOLUP_SMTP_RECIPIENTS=bcc` in the deployment, or `RecipientLine = SmtpRecipientLine.Bcc` in the record. A tool pinned to
the profile raises its pin from 8.25 to 8.26.
