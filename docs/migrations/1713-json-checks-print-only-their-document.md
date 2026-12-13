# Migration — Phase 1713: the JSON checks print only their document, and `--health` asks a running host

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking, in behaviour: with `--json`, and under `--describe` without `--describe-out`, what a host writes
to its standard output moves. `--health` and its `StartupMode.Health` case are additions; a `match` over
`StartupMode` that names every case gains one to name. The composition profile moves to `server-app-host` 8.15.

## What breaks, and for whom

- **Scripts that skipped log lines before a JSON check's document.** `--print-config --json`,
  `--validate-config --json` and `--describe` (without `--describe-out`) used to write the start-up log lines (the
  `Powered by ToolUp-Forge` banner, the egress-policy line and anything else logged at the configured level) to
  standard output before the document. They now write them to the error stream, at every log level, and standard
  output is the document alone. A script that dropped the first lines, or searched for the first `{`, now drops or
  skips part of the document: read standard output whole.
- **Scripts that read a JSON check's log lines from standard output.** Read them from the error stream.
- **Code that matches every case of `StartupModes.StartupMode`.** It gains `Health`; a complete match no longer
  compiles until it names it.
- **Readers of the environment profile's data.** The three JSON checks state `start` `whole` in place of
  `fromOpeningLine`, and two checks are added, `health` and `health-json`, with `needs` `running`.

The text forms are unchanged: `--print-config`, `--validate-config` and `--verify-deployment` print what the host
logs on standard output as before.

## What changes

| Case | Before | Now |
|---|---|---|
| a JSON check's standard output, default log level | two log lines, then the document | the document, whole |
| a JSON check's standard output, `TOOLUP_LOG_LEVEL=Debug` | more log lines, then the document | the document, whole |
| a JSON check's start-up log lines | standard output | the error stream |
| `--describe --describe-out <file>` | log lines on standard output, the document in the file | unchanged |
| `--health` | not a mode: the host started and served | asks the running host's `/ready`, exits 0, 1 or 3 |

## The health mode

`--health` (and `--health --json`) builds the host's composition without binding a listener, reads the address the
host's own settings bind (the first URL of its listen plan, `SERVER_BIND_ADDRESS` and `SERVER_PORT` or the host's
URL settings; an address that binds every interface is asked on loopback), and asks `/ready` there:

| Exit | Means |
|---|---|
| `0` | the host answered with a success status: every probe healthy, or the worst degraded |
| `1` | the host answered with another status: a probe is unhealthy |
| `3` | no host answered: nothing listening, no answer within ten seconds, or a process that binds no listener |

The text form prints one line; the JSON form one object of kind `hostHealth` (`outcome`, `url`, `httpStatus`,
`status`, `notHealthy`, `reason`). Neither prints a setting's value or a probe's message. Run it with the same settings
as the host it asks, so it reads the same address: a container health command, a deployment script's wait-until-ready
step, or an operator at a shell.

## How to migrate

1. Where a script parsed a JSON check's standard output after skipping lines, parse it whole.
2. Where a script needs the start-up log of a JSON check, read the error stream.
3. Where code matches every `StartupMode` case, add `Health`.
4. Where a health probe named `/ready` by hand, `--health` may replace it; its exit code is the answer.
