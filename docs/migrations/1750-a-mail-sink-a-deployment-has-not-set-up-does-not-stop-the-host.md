# Migration — Phase 1750: a mail sink a deployment has not set up does not stop the host

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. The composition profile moves to `server-app-host` 8.19. Each email sink gains a setup that a
host reads at start instead of the settings; nothing is removed or changes behaviour. Ships in the release after
0.53.0.

**Affected:** a host that composes the SMTP or SendGrid sink from the environment; an evaluator that reduces a
composition declaring a `standingSubscription` to a forge host; a tool that reads `spec/` pinned at 8.18.

## What changes

- **A setup per email sink.** `SmtpSetup.fromEnv ()` (`ToolUp.NotificationChannels.Email.Smtp`) and
  `SendGridSetup.fromEnv ()` (`ToolUp.NotificationChannels.Email.SendGrid`) read the same variables as
  `SmtpSettings.fromEnv ()` and `SendGridSettings.fromEnv ()`, and answer:
  - **none of the sink's variables set** — `Unconfigured missing`, where `missing` names the settings the sink cannot
    send without (`TOOLUP_SMTP_HOST`, `TOOLUP_SMTP_PORT`, `TOOLUP_SMTP_FROM`; or `TOOLUP_SENDGRID_FROM`);
  - **some set and one of those missing, or `TOOLUP_SMTP_PORT` not an integer in 1-65535** — it raises at start,
    naming every setting at fault. Nothing is defaulted;
  - **all set** — `Configured settings`, the record `fromEnv` returns.

  `SmtpSettings.read` and `SendGridSettings.read` are the same reading over any lookup, returning the refusal as an
  `Error` rather than raising.
- **What an unconfigured setup composes to.** `SmtpNotificationSink.ofSetup` gives a sink that refuses every email as
  `SinkResult.PermanentFailure` naming the missing settings, so the dispatcher records `NotificationDeliveryFailed`,
  never `NotificationSent`. `SmtpHealth.ofSetup` reports `Degraded` with the same message, which leaves `/ready`
  answering ready. `SmtpValidator.ofSetup` answers one `Warning`: the start-up finding saying mail is not configured,
  which settings are missing and that every email is refused. The SendGrid three (`SendGridNotificationSink.ofSetup`,
  `SendGridHealth.ofSetup`, the new `SendGridValidator.ofSetup`) do the same. A configured setup composes to exactly
  what `create` builds.
- **`fromEnv` is unchanged.** `SmtpSettings.fromEnv`, `SmtpNotificationSink.fromEnv`, `SmtpValidator.fromEnv`,
  `SendGridSettings.fromEnv` and `SendGridNotificationSink.fromEnv` still throw when a required variable is unset.
- **The environment profile.** The four settings above were already optional in `spec/environment-profile.json`;
  their `whenUnset` now says what a host that reads the sink's setup does without them, and §P9.2 states it. No member,
  token, rule or refusal class is added, and a composition valid at 8.18 keeps its bytes, verdict and meaning.

## What to do

A host that should start before its deployment has set up mail replaces

```fsharp skip=fragment
|> ServerApp.withTransactionalSink (SmtpNotificationSink.fromEnv addressBook logger)
```

with

```fsharp skip=fragment
let setup = SmtpSetup.fromEnv ()

app
|> ServerApp.withTransactionalSink (SmtpNotificationSink.ofSetup addressBook setup logger)
|> ServerApp.withHealthCheck (SmtpHealth.ofSetup setup)
|> ServerApp.withConfigValidator (SmtpValidator.ofSetup setup)
```

and likewise for SendGrid. A host that must not start without mail keeps `fromEnv`. A tool pinned to the profile
raises its pin from 8.18 to 8.19; the registry, the vectors and the facet declaration are unchanged.
