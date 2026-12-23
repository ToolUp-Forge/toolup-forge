# A cron schedule can name its time zone

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.Platform.Server, ToolUp.JobSchedulers.Quartz, ToolUp.Reporting.Core,
ToolUp.Reporting.Server and ToolUp.DataSources.Common, the next release. The class is **breaking**: a union gains a
case, a union case gains a field, three records gain a field, and two functions take one more argument. A schedule that
names no zone registers exactly the job it registered before.

**Affected:** code that matches `Trigger` exhaustively, constructs `DataSourceDelivery.ScheduledPull`, builds a
`ReportSubscription`, `NewReportSubscription` or `StandingReportSubscription` with a record expression, or calls
`DeclaredDelivery.idempotencyKey` / `tryParseIdempotencyKey`. A deployment whose hosts run in UTC and that names no
zone sees no change in when anything fires.

## What a zone does

`Trigger.ZonedCronTrigger(expression, timeZone)` reads a five-field cron expression on the wall clock of an IANA zone
(`Europe/London`, `America/New_York`, `UTC`). `0 7 * * *` on `Europe/London` fires at 07:00 GMT in winter and 07:00 BST
in summer; `CronTrigger "0 7 * * *"` stays 07:00 UTC all year. A local time a clock change skips fires once, at the
instant the gap ends; a local time it repeats fires once, at its first occurrence. The rule lives in one place,
`SchedulerPolicy.computeNextRunAt`: the in-process scheduler fires on it, and the Quartz backend projects the trigger
onto Quartz's own zoned schedule and skips any fire the rule does not make (`SchedulerPolicy.firesAt`).

A zone is resolved by `CronExpression.tryScheduleZone`: an IANA id this host's time-zone data knows. A Windows id
(`GMT Standard Time`) and a blank id are refused, because a schedule is declared once and read on every host.

## Adopting it

```fsharp skip=fragment
// A job.
{ registration with Trigger = Trigger.cron (Some "Europe/London") "0 7 * * *" }

// A report subscription: TimeZone on the new, stored and standing records.
{ newSubscription with Schedule = "0 6 * * 1"; TimeZone = Some "Europe/London" }

// A declared pull: the third field.
DataSourceDelivery.ScheduledPull("0 6 * * *", "loader", Some "Europe/London")
```

`Trigger.cron None expr` is `CronTrigger expr`, and `Trigger.tryCron` reads either case back as
`(expression, timeZone option)`. Code that only needs the expression matches `Trigger.tryCron` rather than both cases.

## What existing code changes

| Was | Now |
|---|---|
| a `match` on `Trigger` with three cases | add `ZonedCronTrigger(expr, zone)`, or use `Trigger.tryCron` |
| `ScheduledPull(cadence, principal)` | `ScheduledPull(cadence, principal, None)` |
| a subscription record expression | add `TimeZone = None` |
| `DeclaredDelivery.idempotencyKey src job cadence` | pass the zone option last |
| `tryParseIdempotencyKey` returning a triple | it returns `(source, job, cadence, zone option)` |

## Refused where a zone is unknown

- A job: `Schedule` answers `InvalidCron(expression, reason)`, the reason naming the zone.
- A subscription: create and update answer `UnknownTimeZone(zone, reason)`; a standing subscription refuses the start
  with `InvalidStandingSubscription(key, UnknownTimeZone …)`. A blank zone is read as none.
- A declared pull refuses the start with `InvalidTimeZone(sourceId, zone, reason)`.

## What stays the same

A stored job, subscription or delivery written before this release reads back unchanged, with no zone. Its idempotency
key is unchanged too, so a re-deploy keeps its job: a key carries `@<zone>` only when a zone is named. Changing a
subscription's or a pull's zone is handled as a changed cadence: the old job is cancelled and a new one registered.

**One behaviour moves on a host that is not in UTC.** The Quartz backend used to read a cron trigger in the host's local
zone, while the in-process scheduler read it in UTC. Both now read an unzoned trigger in UTC. A Quartz deployment on a
non-UTC host that relied on local time names the zone explicitly.

## The composition profile

`server-app-host` 7.16 carries the same member, `timeZone`, on `standingSubscription`, a `scheduledPull`
`dataDelivery` and a scheduled `groundedNarrative`, refused under `schedule-zone-unknown` when the time-zone database
does not name it ([`spec/composition-profile.md`](../../spec/composition-profile.md) §P4.103).
