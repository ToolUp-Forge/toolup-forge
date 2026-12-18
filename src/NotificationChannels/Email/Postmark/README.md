# Postmark email notification companion (not shipped)

This directory holds no code. **No Postmark `INotificationSink` ships**: there
is no Postmark project, package or sink type in this repository, and no
setting selects one.

The email sinks that ship are:

- `src/NotificationChannels/Email/Smtp/` — the no-paid-deps default
  (works against any SMTP server / mail relay, Postmark's SMTP endpoint
  included).
- `src/NotificationChannels/Email/SendGrid/` — the worked example for
  the paid-service-key pattern with `ISecretStore` lookup.

A team that needs Postmark's HTTP API today implements its own sink
against `INotificationSink` and composes it with
`ServerApp.withTransactionalSink`. The contract test pack
(`src/ToolUp.Platform.Tests/Contracts/INotificationSinkContract.fs`)
binds against any concrete sink, so such a sink can be checked against
the same bar as the shipped ones.
