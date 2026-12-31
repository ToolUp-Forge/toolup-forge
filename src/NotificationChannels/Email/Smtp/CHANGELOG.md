# Changelog — ToolUp.Platform.NotificationChannels.Email.Smtp

All notable changes to the `ToolUp.Platform.NotificationChannels.Email.Smtp` package are recorded here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versions track the coordinated `ToolUp.Sdk` meta-release; per the
SemVer-on-0.x policy (see the repository `CLAUDE.md` "Versioning"
section), during `0.x` a minor bump may carry breaking changes while a
patch bump stays non-breaking.

## [Unreleased]

### Added

- `TOOLUP_SMTP_RECIPIENTS`, `to` (the default) or `bcc`: under `bcc` the
  message names no recipient of the send, its To line holds the sender's
  own address, and every recipient is on the SMTP envelope alone. Any
  other value is refused at start, naming the setting.
- `SmtpRecipientLine`, and the start-up check's name says which line the
  sink uses.

### Changed

- **Breaking:** `SmtpSettings` gains the field `RecipientLine`. Code that
  builds the record itself adds `RecipientLine = SmtpRecipientLine.To` to
  keep the behaviour it had.

### Fixed

- Vendor exceptions arriving wrapped in `AggregateException` are now
  matched through the wrapper (flatten + inner-exception match) — the
  Phase 734 sweep of the class the first armed cloud-parity run
  (2026-08-27) proved live in the AWS companions. MailKit's
  connect/authenticate/disconnect calls are non-generic `Task` awaits
  — the highest-risk shape — and a wrapped `SmtpCommandException`
  would have lost the mechanical 4xx-transient / 5xx-permanent
  classification to the generic transient arm.

## [0.1.2]

Coordinated SDK release. No package-specific source changes since 0.1.0;
the version moved in lockstep with the `ToolUp.Sdk` meta-manifest.

## [0.1.0] - 2026-05-11

- Initial public release.
