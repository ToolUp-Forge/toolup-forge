# Phase 1780 — delegated tables are compacted on a schedule

> **Valid as of the release after SDK 0.55.1.** This page records the release it ships in; it is not rewritten as the
> API moves.

**Class:** breaking for code that builds `FactsComposeOptions` as a full record; additive for everyone else. A
composition that declares nothing compacts nothing, as before, and is told so once at startup when it holds delegated
tables.

## What changes

A delegated table's [blocks](../platform/fact-tables.md#blocks-a-series-read-of-a-delegated-table) are what make a
series read cheap, and only `DelegatedFactStore.Compact` writes them. Nothing called it, so a table's series read cost
a few reads a day of history until the host wrote its own job.

- **`FactsComposeOptions` gains `DelegateCompaction: DelegateCompactionSchedule option`**, `None` in
  `FactsComposeOptions.defaults`. It says when the delegated tables are compacted, and forge then makes the call:

  | Declaration | What happens |
  |---|---|
  | `None` (the default) | Nothing is scheduled. A composition with delegated tables gets one startup warning, `fact-delegate-compaction`. |
  | `Some DelegateCompactionSchedule.AfterCommit` | A commit of a delegated table asks for one compaction of its scope. |
  | `Some(DelegateCompactionSchedule.OnCadence(cadence, principals))` | A recurring job compacts the scope each declared principal resolves to. |
  | `Some(DelegateCompactionSchedule.NotScheduled reason)` | Nothing is scheduled, on purpose. The reason replaces the warning. |

- **`toolup facts migrate --compact-delegate-tables`** makes the call once, for the scopes named, with `--dry-run` to
  report what it would copy and write nothing. Every composition with delegated tables carries its task,
  `facts-compact-delegate-tables`; there is nothing to compose for it.

## Adopting it

Code that copies `FactsComposeOptions.defaults` compiles unchanged. A full record construction adds
`DelegateCompaction = None`, which keeps today's behaviour. A composition with delegated tables then declares one of
the three. For tables loaded by deliveries, declare `AfterCommit`:

```fsharp skip=fragment
FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        EnableStore = true
        DelegateFacts = [ "sku-sales" ]
        DelegateCompaction = Some DelegateCompactionSchedule.AfterCommit
}
```

On a timer, for example when many small deliveries arrive through a day:

```fsharp skip=fragment
let compaction: DeclaredPrincipal = {
    Name = "compaction"
    UserId = UserId "nightly-compaction"
    DisplayName = "Nightly compaction"
}

DelegateCompaction = Some(DelegateCompactionSchedule.OnCadence(CronTrigger "0 3 * * *", [ compaction ]))
```

Each principal is resolved by the deployment's own scope resolver, as a user signed in with that id would be, and the
job compacts the one scope it resolves to.

Not at all, with the reason:

```fsharp skip=fragment
DelegateCompaction = Some(DelegateCompactionSchedule.NotScheduled "the host's nightly job calls Compact")
```

Both schedules need a job scheduler (`ServerConfig.JobScheduler`). A host that already calls
`DelegatedFactStore.Compact` from a job of its own can delete that job when it declares a schedule; two calls at once
write the same bytes under the same names.

A table loaded before the schedule was declared is compacted by its next commit or tick. To do it at once:

```text
toolup facts migrate --compact-delegate-tables --all-scopes --dry-run   # report, write nothing
toolup facts migrate --compact-delegate-tables --all-scopes             # copy
```

Refused at composition, by `FactsComposeOptions.refusals` and `FactsCompose.withOptions`, naming the field: a schedule
where no table is delegated, a cadence that is not a cron trigger or does not parse, a cadence with no principal, a
blank reason, and a second declaration by a later `withOptions`.

## How it works

**How the after-commit job is asked for.** When a delegated table's commit has landed, the writer that holds it asks for
a compaction of the commit's scope: once when the delivery or the request the commit belongs to completes, and at once
for a commit outside both. A commit answered again asks again, and a history load asks as a delivery does. The commit's
result is what the writer returned, whatever happens to the ask: a refusal is logged at Warning.

**How it is bounded.** A scope has one compaction job, reused, and at most one run of it pending. The ask keeps a
request blob, `_delegate-tables/compaction/requested.json`, and asks for no run while one is there. The run deletes it
before it reads any table, so a commit that found the request in place is in the state the run then reads, and a commit
that lands after the deletion asks again. The scheduler runs one scope's compactions one at a time. A request older
than an hour is taken as lost (a process that stopped between asking and running) and asked for again. On a store
without conditional writes, two commits at the same moment can both ask; the second run finds nothing to copy.

**What a failure does.** The job reports it. A range the call could not copy fails the attempt, which the scheduler
retries under its default policy (three attempts) and then records as the job's failure, naming the table, the range and
the reason. A retry copies only what is still missing. The commit is not involved: it landed before the job was asked
for, and a table whose compaction failed reads as it did before one was asked for.

**What a run records.** A run that copied, removed or skipped anything writes one `DelegateTablesCompacted` event under
the source module `_facts` in its scope, with the job's id and the `DelegateCompactionReport`. A run that found nothing
to do writes no event and no block.

**What a timer costs a scope with nothing new.** Per delegated table, at most three storage operations: the table's
head, its period index root, and one listing of its blocks. No write. The scheduler keeps its own record of the run beside that.

**When a compaction and a commit overlap.** The rules are those the blocks already have. A commit neither reads nor
writes a block. A run copies the state of the head it read. If a commit rewrites a range while the run copies it, the
blocks written carry the earlier generation in their names, so no reader of the new head reads them; the commit's own
ask, or the next tick, copies the range again and removes them. If the commit removed rows the run was still reading,
the run skips the range and the retry reads the new head.

**Changing the declaration.** Jobs are kept by the scheduler. After a change of cadence, or from a cadence to
`AfterCommit`, a run of the earlier cadence does nothing and says so as the run's warning; a platform administrator can
cancel that job. After a change to `NotScheduled` or back to nothing, no handler is registered, so cancel the job.

## Verification

`dotnet run --project src/ToolUp.Platform.Tests -- --filter-test-list "Delegate compaction"` runs the cases.

## Rollback

Set the field back to `None`, or pin the previous SDK version. Blocks already written stay valid: each is read only
while it is current.
