# Migration — Phase 1601: the host's checks report a ruled setting and a defaulted token

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking, in behaviour and in one exception's base type. No signature a consumer calls is removed. A setting
whose value is outside its rule no longer stops `--validate-config` or `--print-config` from answering; a refused start
ends with exit code 78 on every operating system; and `--print-config --json` gives every setting two more members.
The composition profile moves to `server-app-host` 8.14.

## What breaks, and for whom

- **Scripts and pipelines that read the exit code of a refused start.** A start the host refuses (a setting outside its
  rule, an unrecognised configuration profile, a configuration manifest it cannot load, a validator that answered an
  error, or the auth mode's refused combinations) used to end with the runtime's code for an unhandled error: 134 on
  Linux, `0xE0434352` on Windows. It now ends with `78` on both, after writing the refusal to standard error. A check
  that tested for 134, or for "any non-zero", keeps working only in the second case.
- **Scripts that ran `--validate-config` and treated a crash as a refusal.** A setting outside its rule is now one error
  in the check's report, named `setting-rule:<SETTING>`, and the check exits 1 as for any other validator error. Its
  JSON form (`--validate-config --json`) counts it under `counts.error`.
- **Readers of `--print-config --json` that refuse unknown members.** Every entry of `settings` now carries
  `outsideRule` (a boolean) and `replacedBy` (the default the host uses in place of a token it does not recognise, else
  null). A reader that tolerates additional members needs no change.
- **Code that caught a refused start by its type.** `ConfigPreflightFailedException` now derives from
  `ConfigResolver.StartRefusedException`, which derives from `InvalidOperationException`; `AuthProvider.fromEnv` and
  `fromEnvMetered` raise `StartRefusedException` where they raised a plain `InvalidOperationException`. A handler for
  `InvalidOperationException` or `Exception` still catches both. A handler that tested the exact type
  `InvalidOperationException` (`ex.GetType() = typeof<InvalidOperationException>`) does not.
- **Readers of the environment profile's data.** Its one start refusal is now code `78`, in place of `134`.

## What changes

| Case | Before | Now |
|---|---|---|
| `--validate-config` with a setting outside its rule | process ended with an unhandled error, reporting nothing | one error per setting, naming it and its rule; exit 1 |
| `--print-config` with a setting outside its rule | process ended with an unhandled error | prints the value as supplied, marked `outside its rule`; exit 0 |
| `--print-config --json`, a token the host replaces by its default | the value as supplied, nothing else | the value, `outsideRule: false`, `replacedBy: "<default>"` |
| a plain start with a setting outside its rule | unhandled error: 134 (Linux), `0xE0434352` (Windows) | the refusal on standard error, exit 78 |
| a plain start with an unknown profile or a refused combination | unhandled error, as above | the refusal on standard error, exit 78 |

No message names a secret's value: a secret setting outside its rule is named, and its value is not shown.

## How to migrate

1. Where a deployment script or a probe checked a refused start's exit code, test for `78`
   (`ConfigResolver.StartRefusalExitCode`).
2. Where a pipeline ran `--validate-config` to catch a mistyped setting, read its report: the error names the setting
   and the tokens it accepts. Unset the setting to use its default, or set one of those tokens.
3. Where a reader parses `--print-config --json` strictly, admit `outsideRule` and `replacedBy` on each setting.
