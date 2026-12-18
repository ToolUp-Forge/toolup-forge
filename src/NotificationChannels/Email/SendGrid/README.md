# SendGrid transactional notification sink

Email backend over the [SendGrid v3 REST API](https://docs.sendgrid.com/api-reference/mail-send/mail-send).
Implements `INotificationSink`. Pure HTTP — no SendGrid NuGet SDK
dependency (the wire format is small and the SDK pulls in transitive
deps we'd rather avoid; mirrors the `src/AIProviders/Claude/`
pattern).

## Activation

`SendGridSettings.fromEnv ()` reads these; the composition root still
chooses the sink with `ServerApp.withTransactionalSink`.

```bash
TOOLUP_SENDGRID_FROM=noreply@example.com
TOOLUP_SENDGRID_FROM_NAME=ExampleCo  # optional
```

The API key comes from `ISecretStore`:
```bash
# whatever your secret store implements; for FileSecretStore:
# echo -n "$SENDGRID_API_KEY" > data/secrets/_platform/SENDGRID_API_KEY
```

Or in F# directly:

```fsharp skip=fragment
let sendGridSink =
    SendGridNotificationSink.fromEnv addressBook secretStore (Some logger)

ServerApp.empty
|> ServerApp.withStorage blobStorage
|> ServerApp.withTransactionalSink sendGridSink
|> ServerApp.run
```

## Starting before mail is set up

`SendGridSettings.fromEnv ()` throws when `TOOLUP_SENDGRID_FROM` is
unset. A host that may start before its deployment has set up mail
reads `SendGridSetup.fromEnv ()` instead: with none of the
`TOOLUP_SENDGRID_*` variables set it is `Unconfigured`, the host starts,
the sink refuses every email as `PermanentFailure` naming
`TOOLUP_SENDGRID_FROM` (recorded as `NotificationDeliveryFailed`, never
as sent), the health probe reports `Degraded` and the start-up check is
one warning line. Another of them set without the sender raises at
start, naming it.

```fsharp skip=fragment
let setup = SendGridSetup.fromEnv ()

ServerApp.empty
|> ServerApp.withTransactionalSink (SendGridNotificationSink.ofSetup addressBook secretStore setup (Some logger))
|> ServerApp.withHealthCheck (SendGridHealth.ofSetup secretStore setup)
|> ServerApp.withConfigValidator (SendGridValidator.ofSetup setup)
|> ServerApp.run
```

## Templated email

`TemplatedEmail (templateId, variables)` maps to SendGrid's
`dynamic_template_data`. The vendor's template id is whatever
SendGrid's UI / API calls "Template ID" (starts with `d-`).

## Failure classification

| HTTP response | `SinkResult` |
|---|---|
| 200 / 201 / 202 | `Delivered` (vendor message id from `X-Message-Id` header when present) |
| 429 | `TransientFailure` (rate limit — retried) |
| 5xx | `TransientFailure` |
| Other 4xx | `PermanentFailure` |
| Network / timeout | `TransientFailure` |

## API key rotation

Read fresh from `ISecretStore` on every send — rotating the value in
the store takes effect at the next dispatch without server restart.
