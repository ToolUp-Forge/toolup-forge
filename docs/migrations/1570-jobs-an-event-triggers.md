# Migration — Phase 1570: the jobs an event triggers

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. `IJobStore` gains an abstract member, so an implementation outside this repository no longer
compiles until it adds it. `IJobScheduler` is unchanged, and no caller changes: `SchedulerPolicy.eventTriggered`, which
both shipped schedulers call on every event, now asks the store's new member instead of listing the scope's jobs.

## The member

```fsharp skip=fragment
type IJobStore =
    // ...
    abstract EventTriggeredJobs: scopeId: string * eventType: string -> Async<JobDefinition list>
```

It answers the `Active` jobs in the scope whose trigger is `OnEvent eventType`, in `CreatedAt` order. A scheduler asks
it on every event written, so it costs what the event triggers, not what the scope holds: an implementation must not
satisfy it by reading every job in the scope.

## Implementing it

- **A store** indexes its `Active` on-event jobs by event type, in the write that saves the definition, and re-checks
  each job it resolves against the definition. `BlobJobStore` keeps an `_on-event` secondary index beside its
  idempotency, next-run and shard-key indexes.
- **A decorator** forwards to the store it wraps, as the Quartz companion's store does.
- **A test double** that holds its jobs in memory may filter them. The `IJobStoreContract` pack holds every binding to
  the same answer, and its restart arm holds a job saved or cancelled through one store instance to be seen by the next
  lookup through another.
- **A scheduler binding** that builds on `SchedulerPolicy.eventTriggered` changes nothing; one that listed the scope's
  jobs and filtered them itself calls the store's member, or the policy function, in its place.

## Stores written before the upgrade

`BlobJobStore` needs no migration step. A scope its index has not yet covered is read whole on its first event, its
on-event jobs are entered in the index, and the scope is recorded as indexed; every later event reads the index. If an
earlier release keeps writing jobs beside this one during a rolling upgrade, run the job-index rebuild for each scope
once the upgrade is complete (`BlobJobStore.Rebuild`, `MaintenanceApi.RebuildJobIndexes`).
