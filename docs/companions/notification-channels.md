# Notification channel companions

The Platform's notification subsystem covers two distinct concerns:

1. **Real-time pub/sub** — `INotificationChannel` carries notifications over SSE to subscribed clients (`SystemMessage`, `JobProgress`, `RefreshData`, etc.).
2. **Transactional delivery** — `INotificationSink` ships email / SMS / push out-of-band so PII doesn't cross the pub/sub topics.

This page is a cross-cutting overview of the shipped notification companions. For full details on the `INotificationChannel` contract + the transactional dispatcher, see [`platform/events.md`](../platform/events.md) + [`platform/architecture.md`](../platform/architecture.md) "Notifications" section.

## Real-time pub/sub (`INotificationChannel`)

The SDK ships one channel companion:

### `ToolUp.NotificationChannels.Redis`

Use when:
- Multi-instance deployments — SSE subscribers and publishers may live on different nodes.

Setup (env-var-driven):

```bash
TOOLUP_NOTIFICATION_CHANNEL=redis
TOOLUP_REDIS_CONNECTION=localhost:6379
```

The reference deployment reads these env vars at startup and registers the Redis channel:

```fsharp
open ToolUp.Platform.NotificationChannels.Redis

let notificationChannel =
    RedisNotificationChannel.fromConnectionString "localhost:6379" None

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withNotifications notificationChannel
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

Per-scope topic isolation is structural — one topic per `ScopeId`. There's no cross-tenant subscribe path. Subscribers receive events for their scope only.

Scaling characteristics:
- Pub/sub throughput limited by Redis's PUB/SUB (~tens of thousands per second).
- Subscription state stored in Redis; survives subscriber-side reconnects.
- The default `InMemoryNotificationChannel` is single-instance only — multi-instance requires the Redis companion (or a future Kafka / NATS companion).

### Default `InMemoryNotificationChannel`

Built into `ToolUp.Platform.Server`. Used when no companion is wired. Works for single-instance deployments; degrades silently to "subscribers on other nodes never see the event" in multi-instance.

`/dev/inspect` shows the active channel. Operators verify in production that Redis is wired before scaling out.

## Transactional delivery (`INotificationSink`)

Three categories: email, SMS, push. Each has one or more vendor companions.

> **The package id is not the module path.** The headings below name the **NuGet package** (`ToolUp.NotificationChannels.Email.Smtp`); the **F# module you `open`** carries an extra segment — `ToolUp.Platform.NotificationChannels.Email.Smtp`. Same for the Redis channel above. Copying the heading into an `open` is the mistake to avoid; take the `open` from the code block.

### Email — `ToolUp.NotificationChannels.Email.Smtp`

Generic SMTP via MailKit. Vendor-agnostic (works with Mailgun, Postmark, Amazon SES, in-house mail relay, etc.).

Setup:

```bash
TOOLUP_SMTP_HOST=smtp.example.com
TOOLUP_SMTP_PORT=587
TOOLUP_SMTP_USERNAME=...
TOOLUP_SMTP_PASSWORD=...
TOOLUP_SMTP_FROM=noreply@example.com
TOOLUP_SMTP_FROM_NAME="My App"
TOOLUP_SMTP_RECIPIENTS=bcc   # to (the default) or bcc
```

**Which line the recipients are on.** One send is one email, whatever the number of recipients. With `TOOLUP_SMTP_RECIPIENTS` unset or `to`, every recipient is on the To line and reads the others' addresses. With `bcc`, the message names no recipient, in To or in any other header: To holds the sender's own address, because some servers refuse or mark down a message with no To, and the recipients are on the SMTP envelope alone. The sender is not sent a copy. Any other value refuses the start, naming the setting. The start-up check names the sink with the line it uses, for example `smtp-notification (smtp.example.com:587, recipients in Bcc)`. The SendGrid sink does not read the setting.

**This is the one shipped sink that does not take an `ISecretStore`.** The SASL password is a field on `SmtpSettings` (`Password: string option`), and `SmtpSettings.fromEnv ()` reads it from `TOOLUP_SMTP_PASSWORD`. A deployment that wants the password out of the environment builds the record itself — read the value from `ISecretStore` at compose time and set `Password`. Unlike the API-keyed sinks below, rotation is therefore not per-call: a rotated SMTP password needs the settings rebuilt.

```fsharp
open ToolUp.Platform.NotificationChannels.Email.Smtp

// `create` takes the address book first and already returns
// `INotificationSink`; `SmtpSettings.fromEnv ()` reads the variables above.
let sink = SmtpNotificationSink.create addressBook (SmtpSettings.fromEnv ()) logger

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink sink
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

Use when:
- Operator has SMTP credentials to a mail relay.
- Lowest-friction setup; works with any SMTP-compliant provider.

**A deployment that has not set up mail yet.** `SmtpSettings.fromEnv ()` throws when the host, port or sender is unset, so a host built on it does not start. `SmtpSetup.fromEnv ()` reads the same variables and answers one of three ways:

- **none of the `TOOLUP_SMTP_*` variables set** — `SmtpSetup.Unconfigured`. The host starts. `SmtpNotificationSink.ofSetup` gives a sink that refuses every email as a `PermanentFailure` naming `TOOLUP_SMTP_HOST`, `TOOLUP_SMTP_PORT` and `TOOLUP_SMTP_FROM`, so the dispatcher records each send as `NotificationDeliveryFailed`, never as sent; `SmtpHealth.ofSetup` reports the sink `Degraded` (the host stays ready); `SmtpValidator.ofSetup` is the one start-up line saying mail is not configured, which settings are missing and that every email is refused.
- **some set, and the host, port or sender missing, a port that is not an integer in 1-65535, or an unknown `TOOLUP_SMTP_RECIPIENTS`** — it raises at start, naming every setting at fault. A partly set sink is a mistake, not a choice, and nothing is defaulted.
- **all set** — `SmtpSetup.Configured`: the sink, probe and check are exactly those `create` builds.

```fsharp
open ToolUp.Platform.NotificationChannels.Email
open ToolUp.Platform.NotificationChannels.Email.Smtp

// Unconfigured when no TOOLUP_SMTP_* variable is set; a partly set sink raises here, naming each setting.
let setup = SmtpSetup.fromEnv ()

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink (SmtpNotificationSink.ofSetup addressBook setup logger)
|> ServerApp.withHealthCheck (SmtpHealth.ofSetup setup)
|> ServerApp.withConfigValidator (SmtpValidator.ofSetup setup)
|> ServerApp.run
```

### Email — `ToolUp.NotificationChannels.Email.SendGrid`

SendGrid API (pure HTTP REST against `api.sendgrid.com/v3/mail/send`).

Setup:

```bash
TOOLUP_SENDGRID_FROM=noreply@example.com
TOOLUP_SENDGRID_FROM_NAME="My App"
```

API key in `ISecretStore`, key `SENDGRID_API_KEY`.

```fsharp
open ToolUp.Platform.NotificationChannels.Email.SendGrid

let sink =
    SendGridNotificationSink.create addressBook secretStore (SendGridSettings.fromEnv ()) logger

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink sink
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

The SendGrid sink reads its settings the same way: `SendGridSetup.fromEnv ()` is `Unconfigured` when none of the `TOOLUP_SENDGRID_*` variables is set, raises when another is set without `TOOLUP_SENDGRID_FROM`, and `SendGridNotificationSink.ofSetup`, `SendGridHealth.ofSetup` and `SendGridValidator.ofSetup` follow the SMTP three. The API key is not one of these settings: it is read from the secret store at each send, and a send without it is refused there, as before.

Use when:
- Templates are managed in SendGrid (operators edit; code references by template ID).
- SendGrid's deliverability features (IP reputation, link tracking) are required.

### Email — `ToolUp.NotificationChannels.Email.Postmark` (deferred)

Directory reserved at `src/NotificationChannels/Email/Postmark/README.md`. Implementation deferred; ships when there's customer demand.

### SMS — `ToolUp.NotificationChannels.Sms.Twilio`

Twilio API (pure HTTP REST against `api.twilio.com/2010-04-01/Accounts/...`).

Setup:

```bash
TOOLUP_TWILIO_ACCOUNT_SID=AC...
TOOLUP_TWILIO_FROM_NUMBER=+14155551234
```

Auth token in `ISecretStore`, key `TWILIO_AUTH_TOKEN`.

```fsharp
open ToolUp.Platform.NotificationChannels.Sms.Twilio

let sink =
    TwilioNotificationSink.create addressBook secretStore (TwilioSettings.fromEnv ()) logger

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink sink
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

### Push — `ToolUp.NotificationChannels.Push.WebPush`

RFC 8030 + VAPID via the `WebPush` NuGet package. Browser-side Service Worker handles incoming pushes.

Setup:

```bash
WEBPUSH_VAPID_SUBJECT=mailto:admin@example.com
WEBPUSH_VAPID_PUBLIC=...       # generated once; safe to expose
```

Private key in `ISecretStore`, key `WEBPUSH_VAPID_PRIVATE`.

```fsharp
open ToolUp.Platform.NotificationChannels.Push.WebPush

let sink =
    WebPushNotificationSink.create addressBook secretStore (WebPushSettings.fromEnv ()) logger

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink sink
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

Browser side: register a Service Worker (`examples/sw.js` template ships with the companion). The Service Worker handles `push` events and shows OS notifications.

### WhatsApp — the shared arm (Phase 827)

WhatsApp is one channel with two message shapes, and the platform — not a vendor companion —
enforces the rules that tell them apart. Vendor sinks register under `SinkKind.WhatsApp` (at most
one per deployment) and consume `Notification.TransactionalWhatsApp of WhatsAppEnvelope`.

- **Template messages** (`TemplateName = Some name`, `Body = None`) are how a business starts a
  conversation. The template must be registered in the deployment's `IWhatsAppTemplateRegistry`,
  in the requested `TemplateLanguage` (when one is given), and `TemplateParameters` must match its
  total arity exactly — header, then body, then button parameters, flat.
- **Free-form messages** (`TemplateName = None`, `Body = Some text`) are allowed only inside the
  24-hour customer-care window opened by the recipient's own last inbound message
  (`ExternalContact.LastInboundUtc`, recorded by `IExternalContactApi.RecordInbound`). A platform
  user has no inbound record, so a free-form send to one is always outside the window.

Both rules run in `WhatsAppSendPolicyFilter`, a channel decorator composed directly inside the
external-contact consent gate and outside the notification-preference filter — consent first,
then the WhatsApp rules, then preferences, then the dispatcher. Every refused recipient is audited
as `NotificationDeliveryRefused` with a reason naming the rule
(`outside_24h_window_no_template`, `whatsapp_template_unknown`,
`whatsapp_template_language_unsupported`, `whatsapp_template_arity_mismatch`,
`whatsapp_no_content`, `whatsapp_template_and_body`); nothing refused reaches a sink. Every
failure path — an unreadable contact, a registry that cannot answer — refuses.

The default registry reads one JSON document per template from blob storage at
`_platform/whatsapp-templates/{name}.json`, mirroring what the vendor approved:

```json
{
  "Name": "appointment_reminder",
  "Languages": ["en_GB", "cy"],
  "HeaderParameterCount": 1,
  "BodyParameterCount": 2,
  "ButtonParameterCount": 0
}
```

Register your own `IWhatsAppTemplateRegistry` to source templates elsewhere. The filter and the
default registry are composed only when a WhatsApp sink is registered, so a deployment without one
is unchanged; delivery is further gated per team by the `whatsapp.enabled` kill switch in
`_platform.notification_prefs` (default off, like every channel's). WhatsApp has no
notification-preference family yet, so the preference filter does not govern (or digest-hold) it.

### WhatsApp — `ToolUp.NotificationChannels.WhatsApp.Twilio`

Twilio's WhatsApp API (Phase 6f.B) — the same Messages endpoint, account and auth token as the SMS
companion, with `whatsapp:`-prefixed addresses. Template sends carry Twilio's `ContentSid` +
`ContentVariables`; free-form sends carry `Body`. Recipients resolve through
`INotificationAddressBook.ResolveWhatsApp`, which releases an external contact's WhatsApp number (its
phone number when it has no separate one) only under a live `SinkKind.WhatsApp` opt-in.

Setup:

```bash
TOOLUP_TWILIO_ACCOUNT_SID=AC...
TOOLUP_TWILIO_WHATSAPP_FROM=+14155238886
TOOLUP_TWILIO_WHATSAPP_CONTENT_SIDS=appointment_reminder@en_GB=HX...,appointment_reminder=HX...
```

Auth token in `ISecretStore`, key `TWILIO_AUTH_TOKEN`. `TOOLUP_TWILIO_WHATSAPP_CONTENT_SIDS` maps each
registry template NAME (optionally `@language`) onto the Twilio content SID approved for it; a template
with no entry fails permanently (`twilio_content_sid_not_configured`).

```fsharp
open ToolUp.Platform.NotificationChannels.WhatsApp
open ToolUp.Platform.NotificationChannels.WhatsApp.Twilio

let settings = TwilioWhatsAppSettings.fromEnv ()

let sink =
    TwilioWhatsAppNotificationSink.create addressBook secretStore settings logger

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink sink
|> ServerApp.withHealthCheck (TwilioHealth.create secretStore settings)
|> ServerApp.withConfigValidator (TwilioValidator.create secretStore settings)
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

The sandbox setup, content-template creation and an out-of-suite probe recipe are in the companion's
[`README.md`](../../src/NotificationChannels/WhatsApp/Twilio/README.md).

### WhatsApp — `ToolUp.NotificationChannels.WhatsApp.MetaCloud`

The Meta WhatsApp Business Cloud API (Phase 6f.C) — the Graph API's `/{phone-number-id}/messages`
over BCL `HttpClient`, no vendor SDK — plus an inbound webhook handler (kind `whatsapp-meta`, mounted
at `/webhooks/whatsapp-meta` on the `ToolUp.Webhooks` substrate) for customer messages and delivery
statuses. It consumes the same `TransactionalWhatsApp` envelope as the Twilio companion, so the two
are interchangeable; a deployment registers at most one. Template sends build Meta's `components`
array from the arity registered in the deployment's `IWhatsAppTemplateRegistry`; free-form sends are
`type: "text"`. Recipients resolve through `INotificationAddressBook.ResolveWhatsApp`, under the same
live `SinkKind.WhatsApp` opt-in.

The inbound handler is what opens the 24-hour window: a customer message stamps
`ExternalContact.LastInboundUtc` on every contact whose WhatsApp number matches the sender, and a
`failed` delivery status is audited as `NotificationDeliveryFailed`. Signatures are verified
(`X-Hub-Signature-256`) before the handler runs.

Setup:

```bash
TOOLUP_META_WHATSAPP_PHONE_NUMBER_ID=123456789012345
# optional: TOOLUP_META_WHATSAPP_GRAPH_API_VERSION, TOOLUP_META_WHATSAPP_ENDPOINT
```

The System User access token lives in `ISecretStore` (scope `_platform`, key
`meta_whatsapp_access_token`) and is read on every send, so rotation needs no restart; the inbound
handler additionally needs `meta_whatsapp_app_secret` and `meta_whatsapp_verify_token`. Composition,
the health probe (`MetaCloudHealth`), the preflight validator (`MetaCloudValidator`), webhook
subscription and an out-of-suite probe recipe are in the companion's
[`README.md`](../../src/NotificationChannels/WhatsApp/MetaCloud/README.md).

## How the dispatcher works

`TransactionalDispatcher` is a `BackgroundService` that drains a bounded `Channel<NotificationEnvelope>`. Per envelope:

1. Looks up the user's contact details via `INotificationAddressBook` (default: blob-backed `BlobBackedNotificationAddressBook` reads from `_platform/contacts/{scopeId}/{userId}.json`).
2. Resolves the vendor-neutral address (`EmailAddress` / `PhoneNumber` / `PushToken`).
3. Checks the per-team `_platform.notification_prefs` kill switches.
4. Routes by `Kind` (`SinkKind.Email` / `SinkKind.Sms` / `SinkKind.Push of PushVariant` / `SinkKind.WhatsApp`) to the matching registered `INotificationSink`. WhatsApp is transactional-only — a `TransactionalWhatsApp` envelope never rides pub/sub — and it arrives here already past the WhatsApp send policy (Phase 827): a free-form message is admitted only inside the 24-hour customer-care window opened by the recipient's last inbound message, and anything else must be a registered template of matching arity. See [WhatsApp — the shared arm](#whatsapp--the-shared-arm-phase-827).
5. Calls `sink.Send(scopeId, envelope)` and reads the returned `SinkResult` — `Delivered` / `Skipped` / `TransientFailure` / `PermanentFailure`.
6. Emits `NotificationSent` or `NotificationDeliveryFailed` audit event under `_platform.notifications`.

PII (email addresses, phone numbers, push tokens, WhatsApp numbers) NEVER crosses pub/sub topics — only recipient ids flow through the channel; addresses resolve at dispatch time via the address book.

**Obtain the channel through its composed registration when addressing external contacts.** The
`INotificationChannel` registered in DI is the wrapped one: the external-contact consent gate outside
the WhatsApp send policy outside the preference filter. A few in-process publishers — presence, the
digest job and the alert engine — are handed the compose-resolved channel directly instead, and so
publish beneath the consent gate and the WhatsApp policy. That is safe for what they send today —
none of them addresses an external contact — but it is a rule, not a seal: any caller that addresses a
`RecipientId.External` recipient must resolve `INotificationChannel` from DI (or otherwise take the
wrapped registration), never a channel captured before the wrapping, or its sends skip consent.

Duplicate-`Kind` sink registration is rejected at compose time. If you want fallback (Postmark primary, SES secondary), wrap them in a `ChainedSink` composition you write yourself.

## Contact address book

`INotificationAddressBook` resolves a `RecipientId` → vendor-neutral addresses:

```fsharp
type INotificationAddressBook =
    abstract ResolveEmail: recipient: RecipientId * scopeId: string -> Async<EmailAddress option>
    abstract ResolvePhone: recipient: RecipientId * scopeId: string -> Async<PhoneNumber option>
    abstract ResolvePushTokens: recipient: RecipientId * scopeId: string -> Async<PushToken list>
    abstract ResolveWhatsApp: recipient: RecipientId * scopeId: string -> Async<string option>
```

An `External` recipient resolves only under a live opt-in for the channel asked about; a `User`
recipient resolves no WhatsApp number in the default implementations (the persisted user contact
carries none).

One method per channel rather than one call returning a bundle: a dispatch only ever needs the
address for the kind it is delivering, so a sink that sends SMS never causes an email lookup — and an
implementation backed by an external directory can answer the cheap question cheaply.

Default `BlobBackedNotificationAddressBook` reads from `_platform/contacts/{scopeId}/{userId}.json`. Manually populated by the operator or via your app's profile-management UI.

Custom impls can integrate with external identity providers (Active Directory, Cognito user pools, etc.) — implement the interface, register via DI.

**An address lent for one send.** A report subscription addressed to an audience reads its members' addresses
from the directory at each send. It lends them to the address book for that send only, through
`RunScopedAddresses.within scopeId addresses send`, and stores none of them. Both default implementations answer
`ResolveEmail` for a `User` recipient from `RunScopedAddresses.tryEmail` first. A lent address answers only in the
scope it was lent for, and only inside that send. A custom address book does the same: consult
`RunScopedAddresses.tryEmail (recipient, scopeId)` before its own lookup. One that does not resolves no address for an
audience member, and the run fails terminally, naming the gap. It never sends to a wrong address.

## Notification preferences

Per-team `_platform.notification_prefs` blob stores per-kind kill switches:

```json
{
  "EmailEnabled": true,
  "SmsEnabled": false,
  "PushEnabled": true
}
```

The dispatcher checks before routing. `SmsEnabled = false` means SMS envelopes are dropped (with a `NotificationDropped` audit event) — useful for teams that opt out of SMS to control costs.

Admin UI for preferences is not built-in; deployments add a module that writes the prefs blob.

## Real-time vs transactional

Same Notification cases ride both paths:

```fsharp
type Notification =
    | SystemMessage of level: SystemMessageLevel * text: string          // pub/sub
    | JobCompleted of jobId: Guid * status: string * resultLink: string option  // pub/sub
    | DataRefreshed of dataTypeId: string * scopeId: string              // pub/sub
    | TeamActivity of kind: string * summary: string                     // pub/sub
    | ModuleAction of moduleId: string * actionKey: string * payloadJson: string  // pub/sub
    | CustomNotification of key: string * payloadJson: string            // pub/sub
    | MembershipChanged of MembershipChangedPayload                      // pub/sub, platform-reserved
    | TransactionalEmail of EmailEnvelope                                // out-of-band via INotificationSink
    | TransactionalSms of SmsEnvelope                                    // out-of-band via INotificationSink
    | MobilePush of PushEnvelope                                         // out-of-band via INotificationSink
```

Payloads are JSON **strings**, not a parsed `JsonValue` — the wire shape stays opaque to the SDK so a subscriber decodes it with its own converter set.

`DispatchingNotificationChannel` decorator routes by case:
- `SystemMessage` / `JobCompleted` / `DataRefreshed` / `TeamActivity` / `ModuleAction` / `CustomNotification` / `MembershipChanged` → publish over `INotificationChannel` (pub/sub).
- `TransactionalEmail` / `TransactionalSms` / `MobilePush` / `TransactionalWhatsApp` → enqueue to `TransactionalDispatcher` (out-of-band).

The decorator is auto-wired by `ServerApp.run` when transactional sinks are registered. Apps without sinks skip the dispatcher entirely.

## Activation

No setting chooses a sink: the SDK registers no selector variable for email, SMS or push. The composition root chooses which sinks run, one `ServerApp.withTransactionalSink` call each, and each sink reads only its own registered settings (`TOOLUP_SMTP_*`, `TOOLUP_SENDGRID_*`, `TOOLUP_TWILIO_*`, `TOOLUP_VAPID_*`) through its `fromEnv` / `Setup.fromEnv` helpers, as the sections above show. A deployment that wants a per-environment switch reads its own variable in its composition root.

Deployments without any sinks skip the dispatcher hosted-service entirely — zero runtime cost.

## Writing a new sink

For a vendor not covered (Postmark, Mailgun, AWS SNS, Firebase Cloud Messaging, etc.):

```fsharp skip=fragment
module MyVendor.NotificationSink

open System.Net.Http
open ToolUp.Platform

type MyVendorEmailSink(settings: MyVendorSettings, secretStore: ISecretStore, httpClient: HttpClient) =
    interface INotificationSink with
        // A `SinkKind` DU case, not a `NotificationKind` wire string.
        member _.Kind = NotificationKind.SinkKind.Email
        // Free-form vendor label, surfaced in audit and /dev/inspect.
        member _.Provider = "MyVendor"
        member _.Send(scopeId, envelope) = async {
            let payload =
                match envelope.Notification with
                | TransactionalEmail emailPayload -> emailPayload
                | _ -> failwith "Wrong kind routed to email sink"
            // `GetSecret` returns `string option`.
            let! apiKey = secretStore.GetSecret("_platform", "MYVENDOR_API_KEY")
            // POST to vendor API; parse response
            let! response = httpClient.PostAsJsonAsync(settings.Endpoint, payload) |> Async.AwaitTask

            if response.IsSuccessStatusCode then
                return SinkResult.Delivered None
            else
                // 4xx is the caller's fault and will not improve on retry;
                // 5xx / timeout is what `TransientFailure` is for.
                return SinkResult.PermanentFailure $"{int response.StatusCode}"
        }
```

Wire:

```fsharp
ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withTransactionalSink (MyVendorEmailSink(settings, secretStore, httpClient) :> INotificationSink)
// ... the deployment's other ServerApp.with* calls ...
|> ServerApp.run
```

Rules:
- `Kind` discriminates routing — exactly one sink registered per `Kind`, and the compose-time uniqueness check keys on `SinkKind.toWireString`, so `Push PushVariant.WebPush` and `Push PushVariant.Fcm` register side by side without colliding. Duplicate registration of the same wire string is rejected at compose time.
- API keys / tokens come through `ISecretStore`. Rotation is the operator's lever; the sink reads per-call so rotated values flow through immediately. (The SMTP sink is the exception — see its section above.)
- Sinks should be idempotent across retries — the dispatcher retries on `TransientFailure` only; `PermanentFailure` goes straight to the audit trail, and `Skipped` emits nothing. Use vendor dedup keys (Message-ID, idempotency tokens, etc.).
- Author an `IHealthCheck` + `IConfigValidator` for self-registration.

For HTTP-shaped sinks, use BCL `HttpClient` rather than a vendor SDK where the API is permissive. This minimises the dep graph.

## Hardening checklist for production

- Redis channel for multi-instance pub/sub.
- Transactional sinks configured for every notification kind the app emits.
- API keys / tokens in `ISecretStore`, scoped to `_platform`.
- Per-team `notification_prefs` UI (custom; not SDK-built).
- Address book populated — users without contact details get `NotificationDeliveryFailed` events instead of silent drops.
- Bounce / unsubscribe handling (vendor-specific; deployments wire webhooks back).
- Health probes for each registered sink — `SmtpNotificationSinkHealth`, `SendGridNotificationSinkHealth`, etc.
- Audit-trail replication (`IAuditSink`) captures `NotificationSent` / `NotificationDeliveryFailed` events for compliance.

## Six-rule portability audit

`INotificationChannel` satisfies all six portability rules — Identity by value, async at every boundary, no callback/supervision hooks, stateless per invocation, structural per-scope topic isolation, minute-precision floor documented.

`INotificationSink` is sync-by-design *only at its two compose-time properties*, `Kind` and `Provider`; `Send` is async. The sink's `Kind` is identity-by-value (a `NotificationKind.SinkKind` DU case); no live framework handles cross the interface.

Conformance: `INotificationChannelContract` test pack covers per-scope topic isolation + delivery ordering within a scope. Drop-in alternatives validate against the same pack.
