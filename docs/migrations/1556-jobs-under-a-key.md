# Migration — Phase 1556: one kind of job under one key

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. `IJobScheduler` and `IJobStore` each gain an abstract member, so an implementation of either
outside this repository no longer compiles until it adds it. No caller changes: every existing member answers as
before.

## The members

```fsharp skip=fragment
type IJobScheduler =
    // ...
    abstract ListJobsUnderKey: scopeId: string * handler: string * shardKey: string -> Async<JobDefinition list>

type IJobStore =
    // ...
    abstract ListJobsUnderKey: scopeId: string * handler: string * shardKey: string -> Async<JobDefinition list>
```

Both answer the jobs in the scope whose `Handler` is `handler` and whose `ShardKey` is `Some shardKey`, oldest first,
every status included, as `ListJobs` lists them. A job registered with no `ShardKey` is under no key and is never
listed. The answer costs what the key holds, not what the scope holds: an implementation must not satisfy it by
reading every job in the scope.

## Implementing it

- **A scheduler** that answers from an `IJobStore` forwards to the store's member, as the in-process scheduler and
  the Quartz binding do. A decorator forwards to the scheduler it wraps.
- **A store** indexes its definitions on `(Handler, ShardKey)`. The blob-backed `BlobJobStore` keeps a
  `_shard-key` secondary index, written on every `Save` and `Update` beside the idempotency and next-run indexes, and
  re-verifies each job it resolves against its definition, so a stale entry is never answered.
- **A test double** that holds its jobs in memory may filter them; the contract packs
  (`IJobSchedulerContract`, `IJobStoreContract`) hold every binding to the same answer: present, absent, and a job of
  the same handler under another key.

## Jobs saved before the upgrade

`BlobJobStore` writes the index as jobs are saved, so a job saved by an earlier version is not under any key until
the store's index rebuild has run for its scope (`BlobJobStore.Rebuild`, the maintenance API's job-index rebuild),
which now re-writes the `_shard-key` index too. Until then the tolerance trigger does not see a run's earlier job,
and a move it had already said is said once more: one extra narrative per run, never a missed one.

## Who reads it

The tolerance trigger's already-said check (`ToleranceTrigger.decorate`) reads the narrative handler's jobs under
the run's key, which its job registration already sets (`ShardKey = Some runKey`), in place of the scope's whole job
list. What it enqueues is unchanged.
