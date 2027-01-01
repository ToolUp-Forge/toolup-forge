# Declared fact tables

A module that computes a quantity for a whole population — every product, every store, every
account — can declare the result as a **fact table**: one row per subject at one level of a
registered subject hierarchy, one column per registered metric. The table is part of the module's
output contract, exactly as its metrics and subject hierarchies are, and it is refreshed as **one
run with one commit** rather than as one assertion per subject per metric.

A module knows the table's *logical* identity (its declared id). The composition binds its
*physical* destination. The module writes through `IFactTableWriter`, and no connection string,
physical table name or storage type ever crosses that seam.

## Declaring a table

```fsharp skip=fragment
open ToolUp.Platform.Grounding

let skuSales: FactTableDefinition = {
    Id = "sku-sales"
    SchemaVersion = 1
    Hierarchy = "products"          // a registered SubjectDefinition id
    Level = "sku"                   // one of that hierarchy's Levels
    Columns = [
        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
        { FactTableDefinition.column "segment" FactTableValueShape.Categorical with
            Disclosure = Some FactTableDisclosure.Internal }
    ]
    PeriodGrain = FactTablePeriodGrain.Month
    ProducingOperation = "sales-rollup"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = FactTableHistoryMode.Replace
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Required
}

ServerModule.create "sales"
|> ServerModule.declareMetrics [ revenue; segment ]
|> ServerModule.declareSubjects [ products ]
|> ServerModule.declareFactTables [ skuSales ]
```

`declareFactTables` composes left to right beside `declareMetrics` and `declareSubjects`. A module
that declares no table is unchanged: no registry, no preflight validator and no writer is composed.

| Field | Meaning |
|---|---|
| `Id` / `SchemaVersion` | The stable logical identity, and the declaration's version (recorded on every run). |
| `Hierarchy` / `Level` | Where the rows sit. A row's subject path has exactly as many members as the level's depth. |
| `Columns` | Registered metric ids, each with the `FactValue` shape its cells take. `Absent` is admitted in any column. |
| `PeriodGrain` | Declared metadata ("this table is monthly"); the commit checks each period is half-open and never re-buckets. |
| `ProducingOperation` | Becomes the method of every fact the table writes, so the table is its own lineage. |
| `RefreshCadence` | Drives staleness, and how long a run may stay open. |
| `HistoryMode` | `AppendByRun` — every run is a complete, attributable snapshot. `Replace` — a cell is rewritten only when it changed. |
| `Disclosure` | The default for every column; a column may declare its own. |
| `Requirement` | `Required` tables must be bound and must commit; `Optional` ones may not. |

## Binding it, and what the composition checks

The composition binds tables to a store. The facts companion's default writer binds every declared
table:

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withConfig {
    ServerConfig.defaults with
        Stores = {
            ServerConfig.defaults.Stores with
                FactStore = FeatureMode.Enabled
        }
}
|> ServerApp.addModules [ salesModule ]
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true   // binds every table to the default writer
}
```

A composition that declares a table, or binds one by name, gets a structural preflight
(`FactTablePreflight`, validator `fact-table-declarations`), which runs even under `SkipPreflight`:

| Rule | Severity | Fires when |
|---|---|---|
| `fact-table-duplicate-id` | error | two modules declare one table id |
| `fact-table-malformed` | error | empty id or producing operation, no columns, a metric in two columns, non-positive cadence |
| `fact-table-unregistered-metric` | error | a column names a metric no module registers |
| `fact-table-unknown-subject-level` | error | the hierarchy is not registered, or the level is not one of its levels |
| `fact-table-unbound-required` | error | a `Required` table is bound to no store; the app refuses to start, naming the table |
| `fact-table-metric-two-homes` | warning | two tables carry one metric at one level, or a table carries a metric the composition also recomputes fact by fact (`Eager` / `OnQuery` recompute policy) |
| `fact-table-binding-undeclared` | error | a by-name binding (`ServerApp.bindFactTables`, or `FactsComposeOptions.DelegateFacts`) names a table no module declares |

These rules are a separate family from `CompositionValidator.rules` and are exported as their own
`ruleManifest`. That keeps the published composition rule manifest, and every composition that
declares no table, exactly as they were.

**One home per metric and level.** A metric lives in a fact table or in individual assertions, not
both, or the competing-methods rules become confusing. The two-homes warning checks what the
composition can see: nothing declares ad-hoc `IFactStore.Assert` calls, so a handler asserting the
same metric at the same level by hand is not visible at compose time.

## Writing a run

```fsharp skip=fragment
let writer = services.GetRequiredService<IFactTableWriter>()

let! run = writer.OpenRun(scopeId, "sku-sales")            // Result<FactTableRunRecord, _>
for batch in rows |> List.chunkBySize 5_000 do
    let! _ = writer.WriteRows(scopeId, run.RunId, batch)    // staged; nothing visible yet
    ()
let! commit = writer.Commit(scopeId, run.RunId)             // Result<FactTableCommit, _>
```

The commit is the one act a refresh is:

- It **validates every row** against the declaration: the subject path sits at the declared level
  and has no empty member, no subject-and-period key appears twice, the period is half-open, every
  declared column has a value of its declared shape, and no undeclared column appears.
- On **any** failure it rejects the whole run and writes nothing. The refusal,
  `FactTableRowsRejected`, names each bad row by position and subject.
- On success it swaps the table's current run, mints the **watermark** (table, a sequence strictly
  increasing per table and scope, the commit time, a content digest), computes the **change
  summary** against the previous run, and writes **one audit record** for the run.

The change summary counts rows as new, changed, unchanged or removed, and lists the scalar cells
that moved most. A run can also be abandoned. `Runs` and `Status` report the history, the
watermark, freshness against the cadence, and the latest run's outcome:

| Outcome | When |
|---|---|
| `Succeeded` | committed |
| `InProgress` | open and within the cadence |
| `Failed` | a `Required` table's run that was rejected, abandoned, or left open past the cadence |
| `Discarded` | the same, for an `Optional` table |

A table whose last commit is older than its cadence reads as `Stale`: a missed refresh shows up
through the cadence, not as silence.

### The run record and its lifecycle

A run is one record, `FactTableRunRecord`, and everything a run declared when it was opened rides
it. `OpenRun`'s options (the inputs, the period slice, the method, the history mark) are kept on the record as
`Options : RunOptions`, so `OpenRun`, `Runs` and `Status` all return them and a commit observer
reads which inputs and period a run published from the record alone:

```fsharp skip=fragment
let! runs = writer.Runs(scopeId, "sku-daily")
match runs with
| Ok(latest :: _) ->
    latest.Options.Inputs       // the content hashes the run declared
    latest.Options.Slice        // the period it replaced, if any
    latest.Options.Method       // the method that produced it, if any
| _ -> ()
```

`RunOptions` is the record form in `ToolUp.Platform.Core`; `FactTableRunOptions` stays the builder a
producer opens a run with (`FactTableRunOptions.toRun` / `ofRun` move between the two). A record
written before the options were kept reads with `Options = RunOptions.empty` and
`RecordVersion = 0`; a record written now carries `RecordVersion = FactTableRunRecord.CurrentVersion`.
A run such a release opened kept its options beside its staged rows; the default writer honours them
at commit and commits the run on a current-version record that carries them, so an observer of that
commit (a delivery trigger) reads the slice and inputs the commit replaced.

The lifecycle is one pure state machine over the record, `FactTableRun`, and every writer executes
it rather than restating it:

| Transition | From | To |
|---|---|---|
| `FactTableRun.opened` | — | `Open`, nothing staged, carrying its options |
| `FactTableRun.stage` | `Open` | `Open`, more rows staged |
| `FactTableRun.commit` | `Open` | `Committed` |
| `FactTableRun.reject` | `Open` | `Rejected` (nothing was written) |
| `FactTableRun.abandon` | `Open` | `Abandoned` |

Every transition but `opened` takes an `OpenFactTableRun`, which only `FactTableRun.tryOpen` hands
out, and only for an `Open` record. An ended run is refused there, naming its status (the writer's
`FactTableRunClosed`), so no transition out of a terminal outcome can be written. Where a run is kept,
the one-open-run claim that serialises opens, and the commit's writes stay the executing writer's.
An orphan sweep reclaims only the leftovers of a run that has ended (`FactTableRun.hasEnded`); an
open run is never swept, and an open run past its cadence reads `Failed` or `Discarded` by the clock.
The delegate writer's end of a run reclaims that run's leftovers and those of the runs a sweep record
names as owed (a delete the store refused, a record it could not read), finding a run's provenance and
method by name; it does not walk the provenance every committed run keeps. A scope with no sweep record
is walked whole once, and the record is written when that walk leaves nothing at rest. A host's
`SweepOrphans` walks the whole scope: it reclaims the provenance or method of a run that stopped
between its terminal record and its own end. On a store with conditional writes, two ends that change
the sweep record at once both keep what they changed: the later write is made over the record the
earlier left. On a store without them, an owed run a concurrent end's record write dropped is left to
`SweepOrphans`.

### One envelope for every kind of run

`FactTableRunRecord` is what a writer keeps and the wire carries. The plane reads every kind of run
it keeps (a fact-table run, a fit, an evaluation and its folds, a comparison, a promotion decision)
as one envelope, `RunRecord` in `ToolUp.Platform.Core`: its `Kind`, the `Scope` it ran in, its
`Subject`, `StartedAt`, the `Options` it declared, its `Provenance` and its `Outcome`, and an `Id`
over the canonical frame with the kind's label first, so two kinds never share an id. Each kind
keeps its own stored record and projects onto the envelope (`FactTableRun.toRunRecord`,
`EvaluationRun.toRunRecord`, `ModelArtifact.toRunRecord` for a fit, and so on).

The scope is a `ResolvedScope`, never a string. A projection takes the scope the reader resolved,
and a modelling projection refuses a record stored under any other shard
(`RunRecord.inScope`), so a run cannot be read across shards and nothing mints a scope to read one.

## The default writer

`DefaultFactTableWriter` writes each cell as an ordinary fact through the composed `IFactStore`, so
every point and population read (and the AI tools over them) answers over a committed table with
no extra wiring:

- **Method:** `Computed(producingOperation, "v<schemaVersion>", tableId)`. **Evidence:** the run's
  watermark. **Disclosure:** the column's.
- **`Replace`:** the content address carries the value, so an unchanged cell is an idempotent skip
  and re-running an unchanged population writes nothing. **`AppendByRun`:** the watermark is part of
  the address too, so every run writes every cell and names itself.
- **Removed rows:** a row the new run no longer carries is superseded by an `Absent` fact per cell,
  so the current population is exactly the latest run.
- **Audit:** the trail holds one `FactTableRunCommitted` (or `…Rejected` / `…Abandoned`) record per
  run under the `_facts` source. The facts themselves go through one `AssertBatch`, whose single
  summarised receipt row the run record cites by digest. Nothing is audited per row.
- **Atomicity:** validation is all-or-nothing and runs before the first write. The table's current
  run (its head, which names the table's [period index](#the-period-index), and its summary) moves in
  one write. On a store with conditional writes the head moves first and the batch follows, finished
  by whichever call meets the commit, and the table's status answers the commit only once its facts
  are written ([two writers](#two-writers-on-one-default-writer-table)). On a store without them the
  head moves after the batch succeeds, and a storage failure part-way through the batch leaves the head
  where it was and the run open. Either way re-committing is exact because facts are content-addressed. A deployment that wants one physical transaction
  composes a table store behind the same seam.
- **Size:** correct at any size. The committed rows are kept by period, so a run that declares a
  period slice reads and writes only the committed rows inside it, plus the parts of the period index
  its slice meets and the index's root; the head is the same size however many periods the table
  holds, and a whole-table run costs the table. A table committed by an earlier release is carried
  into the index by its next commit, which re-stamps no fact.
- **What it keeps beside the runs:** for each table, a pointer to its latest run, so `Status` reads a
  fixed number of blobs; and its standing: the newest period a committed, sliced run stated, the run
  that stated it, and the newest period any other run stated. A delivery trigger observing a commit
  reads the run's own record by its id and that standing, never the run ledger, so a late commit in a
  long history costs what an early one does. Both are written with a run's record and only move
  forward; a re-delivery of the newest period stands on the period the run it re-delivers stated. A
  scope written by an earlier release needs no migration: the first read that finds no index reads the
  ledger once and keeps every table's records, and a release that predates them reads the ledger as it
  always did. `Runs` still reads the whole ledger, because it answers every run of the table.
- **A table's run history by its keys:** with every record of a run, the writer also writes the run's
  key, an empty blob under `run-index/<table>/` whose name carries when the run opened, the committed
  sequence it opened against, its id and, once it commits, when and at what sequence. The fact browse
  surface pages a table's runs, lists the days it committed on and reads its standing at a day from
  one listing of that table's keys and the records the answer names, so a page costs the same reads
  after fifty runs as after ten, whatever else the scope holds. A scope written by an earlier release
  is indexed by the first such read, which reads the ledger once, as the latest-run pointer's index
  does, and within the same precision: a run a replica of an earlier release opens and ends after
  that is not keyed. The delegate writer keeps the same records under its own root.

## Portability (GP 12)

`IFactTableWriter` is identity-by-value (string ids, record values), async throughout, and reports
every failure as a `FactTableWriteError` case. It keeps no state between calls: staged rows and run
records live in the backing store. Ordering holds only within one (scope, table). Times are at
second precision. The contract pack `IFactTableWriterContract.tests` holds any implementation to
the same bar.

Where a run's facts come from is part of the contract too. `OpenRun` takes an optional
`FactTableRunProvenance`. With no argument, or with `ComputedRun`, the run writes the table's own
lineage. With `ImportedRun`, each origin's rows are written `Imported`; team publication opens its
runs this way. Every writer honours the provenance, and every decorator passes it through untouched.
`IFactTableWriterContract.provenanceTests` and `IFactTableWriterContract.decoratorTests` check both.
See [the migration note](../migrations/938-run-provenance-in-the-fact-table-writer.md).

## Decorating a writer

A platform writer offers two capabilities beside `IFactTableWriter`, each found by a type test on the
writer a caller holds: the orphan sweep (`IFactTableOrphanSweep`), and the narrow run reads a trigger
observes a commit through and the fact browse pages a table's runs through (one run's record and
standing, a table's run keys, the named runs' records). A writer that lacks the narrow reads is still
answered, through `Runs`, which lists the table's whole run ledger and reads every run record, so a
late commit in a long history costs what the history costs. A decorator stands between the caller and
the writer, so a decorator that does not carry a capability hides it, and nothing fails.

**Build a decorator on `FactTableWriterDecorator`.** Every member is the decorated writer's until
overridden, and every capability the decorated writer has is carried, by construction. Over the
writer `inner` a host composes:

```fsharp skip=fragment
{ new FactTableWriterDecorator(inner) with
    override _.Commit(scope, runId) = async {
        let! result = inner.Commit(scope, runId)
        // what the decorator adds, after the commit
        return result
    }
}
:> IFactTableWriter
```

Every decorator the platform composes (the change signal, the delivery and tolerance triggers, the
slice-vintage job, the browse notice) is built this way. The sweep and the narrow reads go to the
decorated writer, not through the overrides: a decorator that changes what `Runs` or `Status` answers
changes those members only.

**A decorator written directly over `IFactTableWriter` still works**, and carries no capability: its
sweep reclaims nothing, and observing its commits reads the run ledger. The first such read logs one
warning a process for that writer type, naming it, on the platform's console logger. The narrow reads
are internal to the facts tier, so the base class is the only way a decorator outside it carries them.

The release class is additive: `FactTableWriterDecorator` is new, and no existing signature moved.
`IFactTableWriterContract.capabilityTests` finds every writer type in the shipped assemblies by a scan
and fails one that implements `IFactTableWriter` without both capabilities, so a new decorator that
hides one fails it without a case being added; it also walks each shipped decorator, alone and in the
order a host composes them, over a writer that has both, and holds every read to the capability.

## Run inputs, period slices, and one open run per table

`OpenRun` also takes `FactTableRunOptions`, so a producer that publishes a daily delivery writes
one run for that day:

- **Inputs.** The content hashes of the files the run was computed from, as `sha256:<hex>` (any
  `<algorithm>:<lowercase hex>`). Every fact the run commits names them in `Evidence.InputHashes`,
  so a number reaches its upload in one hop. `query_facts` returns them as `inputs`, and the browse
  surface's fact detail lists them. Under `Replace`, a cell re-derived from a new input is
  re-asserted naming it, even when its value did not move.
- **Period slice.** The half-open period the run replaces. Rows outside it are rejected with the
  run, the commit withdraws only committed rows inside it, and every other row stands without being
  rewritten. The change summary counts the slice only, and the watermark digests the whole table
  after the commit. A committed row the slice would split refuses the run.
- **One open run.** While a run of a table is open in a scope and within the table's refresh
  cadence, a second `OpenRun` is refused with `FactTableRunInProgress`, naming the open run.

Every writer and decorator honours the options or refuses them with `FactTableRunOptionsRefused`.
The default writer honours them over any fact store, and the delegate writer honours them over the
rows it keeps by period (see [attributed rows](#attributed-rows-and-period-slices) below).
`IFactTableWriterContract.runOptionsTests` and `exclusivityTests` check them on every writer. See [the migration note](../migrations/994-fact-run-inputs-and-periods.md).

### Loading history

A deployment that loads past periods into a table a trigger watches, a day at a time in date order, makes each
day the newest the table holds when it arrives, so each would fire as a delivery does. The load is one run per
period, as a delivery is, opened as a history load:

```fsharp skip=fragment
let loaded =
    FactTableRunOptions.none
    |> FactTableRunOptions.withInputs [ inputHash ]
    |> FactTableRunOptions.forSlice day
    |> FactTableRunOptions.asHistory

let! run = writer.OpenRun(scope, "sku-sales", options = loaded)
```

The writer validates and commits the run exactly as any other, and keeps the mark on its record
(`RunOptions.History`, `false` on a record written before the mark existed). The delivery trigger and the tolerance
triggers read the record, enqueue nothing for the commit, and log why. Both platform writers keep the mark the same
way (`IFactTableWriterContract.runRecordTests`). Load in date order and finish the load before the first ordinary
delivery: the first delivery after it fires as a new period does, and a delivery of a period older than the newest
the load brought fires nothing, as a restatement of an earlier period never does. The triggers are
[grounded-narratives.md](grounded-narratives.md#the-triggers); the upgrade is
[the migration note](../migrations/1539-history-loads-fire-nothing.md).

**Decision — a concurrent run is refused, not queued.** A queue would have the writer hold a
producer's call until another run ends. That is state between calls, and a wait no portability rule
lets an implementation promise. A refusal is data the producer can act on: it names the open run, so
the producer can retry, or abandon that run if its producer died. A run left open past the table's
cadence no longer holds the table, so a crashed producer cannot hold it for good. If that stale run
later commits, the base-sequence check refuses whichever of the two commits second. The claim is a
blob written before the run's record. On a store with conditional writes (`IConditionalBlobStorage`)
it is atomic, so concurrent opens admit exactly one run. Elsewhere it holds within the store's
read-then-write precision, and the commit's sequence check is the backstop. A claim is never
released. The run's terminal record ends it, so ending a run needs no second write that could race a
new claim.

## Delegate facts — a population held as a pointer to a table

The default writer turns every cell into a fact. For a large population that is one stored fact,
one blob and one index entry per subject per metric, most of which no answer will ever quote. A
table can instead be held as **delegate facts**: the table is kept as rows, and the fact tier holds
one record per column that points at it.

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withConfig {
    ServerConfig.defaults with
        Stores = {
            ServerConfig.defaults.Stores with
                FactStore = FeatureMode.Enabled
        }
}
|> ServerApp.addModules [ salesModule ]
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true          // every other table, as facts
        DelegateFacts = [ "sku-sales" ]
}
```

`DelegateFacts` binds each named table to the `delegate-table` destination and decorates the
composed `IFactStore` and `IFactTableWriter`. The module still writes through `IFactTableWriter`
exactly as above. The fact tools, the answer planner, the disclosure gate and the coverage
narrative resolve the same `IFactStore` they always did. A composition that names no table is
unchanged.

**Declared by a composition.** An application whose composition is a document declares the same
choice there, not in code: the composition profile's `delegateFacts` node lists the declared tables
it holds this way, one object per table,
`{ "kind": "delegateFacts", "tables": [{ "table": "sku-sales" }], "id": "delegate-facts", "children": [] }`,
and reduces to exactly this `DelegateFacts` list, each object's `table` in order
([composition-profile.md](composition-profile.md), profile §P3.25). A table the node names that no
module declares is refused, as it is here.

**The record.** Each (table, column) pair becomes a `DelegateFact`: the metric, the table id, a
source reference, the declared query spec, the table's current watermark, the method, the
disclosure class and the history fidelity. A commit asserts the record again, and the new one
supersedes the last, so the record's supersession chain is the table's run history.

**Only what is quoted becomes a fact.** A read of a delegated metric is pushed down to the table,
and the table answers only these questions:

| Read | Pushed down as | Mints |
|---|---|---|
| point read (`Query`) of a subject at the table's level | `DelegateTableRead.Point` | that subject's rows |
| population read (`QueryPopulation`) at the table's level, or at no level | `DelegateTableRead.Ranked` | the ranking, at most `PopulationQuery.MaxTopK` rows |
| coherence totals (see below) | `DelegateTableRead.ChildTotals` | nothing |
| branch read (`Query` naming a metric and a subject branch, no subject) | the table's rows under the branch | nothing |

Every row a point or population read returns becomes an ordinary fact. Its evidence names the run
by watermark, and the watermark is one of its input hashes. For an append-by-run table this is
exactly the fact the default writer would have written, with the same id. A repeated read of an
unchanged table is an idempotent re-assertion. The summary statistics describe the whole matched
population, and a subject that nobody asked about has no fact.

A **branch read** is how a tolerance trigger compares a period with the one before, how a series
read walks the periods of a chart, and how a slice-vintage read finds what a run stated. It names a
metric and a subject branch, and no subject. The table answers it from its rows in the periods
asked, each as the fact its quote would assert, with the same id, and asserts none of them. It costs
the head, the index root, the parts of the ranges those periods fall in and the chunks of those
periods, however long the table has been delivered to, and a second identical read costs no more
than the first. A tolerance trigger then quotes, by point read,
only the facts a move names, so the narrative it enqueues reads them as standing. A branch read at
another level, a superseded read, and an `AsOf` read of an `Approximate` table are not delegated.
Nor is a read naming neither a subject nor a branch ("every fact for this metric"), which is how
invalidation finds the quoted facts: it reaches the underlying store, which holds what was quoted.

**Reads by an imported method.** A run opened with imported provenance mints the rows
under each origin's root member as `Imported <certificate>`, and the table records each certificate
it imported under. A read naming that method is delegated like one naming the delegate's own
method: a point read mints the subject's rows and answers from its imported lineage, and a
population read with `OneMethod (Imported c)` ranks only the rows under the root member of the
run's origin for `c`, narrowing any path prefix the caller gave to it. A certificate the table never
recorded is not delegated, and a run with no origin for a recorded certificate answers empty. One
read is still refused, by name, on the population error channel: a run that imports one certificate
under several root members, because a single ranked read answers from one subtree and merging
rankings would also have to merge their statistics.

**No free-form query.** The query spec is a column mapping declared at composition: the subject is
the row's path at the table's level, the period is the row's period, and the value is the column's
cell. A caller supplies only what the tool parameters already carry (metric, subject, period,
ordering, count), and those arrive as a typed `DelegateTableRead`.

**History.**

- An **append-by-run** table keeps every committed row, and a record per commit of the periods it
  replaced, so its history is `Exact`. An `AsOf` read is answered from the run that was current at
  that time, with the periods as they stood then: it walks back from the head through the record of
  each later commit, one read per commit since the time asked, and undoes those commits over the
  periods of the current index it reads. A value from a run that is no longer
  current is not asserted, because asserting it now would make it the current head of its lineage.
  It is recorded beside the log as a reconstruction instead, which `Get` and the disclosure gate
  resolve like any fact.
- A **replace** table keeps only its latest rows, in storage as in reads: a commit deletes the
  chunks its index no longer names, and keeps no record of what it replaced. Its history is therefore
  `Approximate`, and an `AsOf` read is **refused**. The population read returns the refusal on its
  error channel. The point read returns one `Absent` fact whose reason is the refusal, which the
  gate resolves like any fact. Neither read approximates.

**Refresh.** A commit advances the delegate records, all of them in one batch. It then finds the
facts quoted from earlier runs, using the delegated form of the reactive-recomputation invalidation
walk, and re-reads from the new run each one in a period the commit's slice holds (every period, for
a whole-table run). A quote outside the slice reads a row the commit did not touch, so it is left as
it is. A changed row's fact is superseded by its new value, and a removed row's fact is superseded
by `Absent`. A refresh that fails marks the table, and the next commit re-reads every period. The
read path enforces the same rule: before it answers, it mints the current row and retires the
removed rows of the periods it read. So a fact from a run that is no longer current is never served
as a current head, even if a refresh fails.

**Whole-store walks.**

- **Coherence checking** removes delegate-owned facts from the fact list it would otherwise compare.
  A quoted sample would read as a partial load. For each delegated additive metric it asks the table
  instead: per-parent totals when the table holds the children, and point reads of the named
  parents when the table holds the parents.
- **Invalidation** narrows its read to the delegated metric and method (the facts that were quoted)
  and compares each one's run against the table's current watermark.

Neither walk mints a fact or reads the population into the fact tier.

**Disclosure.** A minted fact is born with the column's class, or the table's class where the
column declares none, so the gate judges it like any other fact.

**Coverage narrative.** A delegated metric's narrative is built from the declaration and the last
run's reach: row count, distinct subjects, comparable cells and period range. The table records all
of these at commit, so the narrative reads no row and mints nothing. It therefore cites no fact.
Its posture comes from the class: a surfaceable column is described, and an internal or restricted
column is reported as restricted.

**Writer.** The delegate writer has the default writer's run lifecycle, validation, watermark,
change summary and single audit record. It keeps the table's rows by period, beside the scope's
facts under `_delegate-tables/`, and it writes no fact (`FactsWritten = 0`). A table bound anywhere
else goes to the writer that was already composed.

**What a commit costs.** A commit writes the rows it delivers into chunks of its own, packed by
period as the default writer packs its rows, and the table's [period index](#the-period-index)
records the chunk that keeps each period with that period's row count and digest, exactly as the
default writer's does. A commit with a period slice reads the head, the index root and the part of
each range its slice meets, the chunks of the periods inside its slice, and a tally of the table's
rows by subject (from which the run's reach counts distinct subjects; the run's row count and period
range come from the index root). It writes its chunk, the tally, the parts it changed, a new root,
the head and, for an append-by-run table, the record of what it replaced. Its blob operations stay
the same however long the table has been delivered to, and its bytes are bounded by the slice-cost
law at 1,024 bytes per held period (`IFactTableWriterContract.sliceCostTests`), well above what the
index costs. A whole-table run reads and writes the whole table. A point read of one subject-period
reads the head, the index root, the one part, the chunk that keeps that period, and what that row's
writer mints with; the root and parts are kept in memory by name once read.

### Attributed rows and period slices

Every stored row names the run that wrote it, and each chunk carries the runs its rows name. A
run's declared inputs, method and provenance therefore reach exactly the rows it wrote:

- A run with no slice writes the whole table, and every row in it is its own.
- A run with a **period slice** replaces exactly the committed periods inside the slice. Every other
  period keeps its chunk, and every row in it still names the run that wrote it. A carried row is
  minted under that run's watermark, inputs, method and provenance, so its fact is the fact its own
  run minted. A quoted row the slice dropped is withdrawn under the slicing run, and the change
  summary counts the slice only. A row outside the slice rejects the run, and a slice that would
  split a committed row refuses it, exactly as the default writer does.

A table stored before rows were kept by period holds a head naming every commit and one whole image
per commit. It is read as it is, and its next commit carries it over: it reads the current image
once and keeps its rows in chunks of its own, recorded in a period index. An append-by-run table keeps the earlier images for
the `AsOf` reads they answer; a replace table deletes them.

An image stored before rows were attributed (before 0.38.0) holds rows that name no writer. Such an
image was always written whole by its own run, so its rows are read under that run, unchanged. A
slice over it is refused by name at `OpenRun`, because carried over those rows would name no
writer; a whole-table run is still taken. Record the attribution once:

```text
toolup facts migrate --attribute-delegate-rows --all-scopes --dry-run   # report, write nothing
toolup facts migrate --attribute-delegate-rows --all-scopes             # record it
```

The task (`facts-attribute-delegate-rows`, composed by
`FactsOperatorTaskCompose.withFactsOperatorTasks`) reads each image's writer from the table's head,
the run that committed that sequence, and never guesses one. A second run finds nothing to do.

**Read faults.** A delegated table, quote or lineage that cannot be read answers `StorageFault`, on
the point door as on the population door. It is never answered with fewer facts, and never with a
refusal fact standing in for the fault. The `IFactStore` contract's read-fault law
(`IFactStoreContract.readFaultTests`) holds the blob, Postgres and delegated stores to it. A recorded
quote that downloads and does not read as its own fact answers `IntegrityFault`, naming it, rather than
a `StorageFault` a job would retry. The writer holds its commit to the same rule: a staged batch the
run's listing names and a read then finds absent fails the commit, retryably, and is never left out of
it.

**Chains outside the tables.** Composing delegated tables changes nothing about how a fact outside
them is chained or judged. The supersession chain is the underlying store's. An empty one is answered
from the tables only for a quote they recorded beside the log (a value of an earlier run, or an
`AsOf` refusal) of a fact the underlying store does not hold. A fact the underlying store holds and
cannot chain, such as a PostgreSQL row whose lineage key is damaged or misfiled, chains to nothing, so
the grounding gate refuses a citation of it as unresolved. Until this release such a citation grounded
as current whenever tables were delegated. A fact the default writer minted before its table was
delegated is the underlying store's and is chained there. A quote whose record is gone chains to
nothing, and one whose record cannot be read is a fault, never a current fact.

**Migrating a host that delegates tables.** `facts-migrate` reaches the PostgreSQL store through the
delegated store, and through any other decorator: `PostgresFactStoreCompose.withPostgresFactStore`
records the store the composed fact store serves from, and the task reads that record. It moves what
it moved without delegation, the underlying blob store's facts, which include every fact a delegate
minted by asserting it. It reads and moves no delegate record and no quote. Those stay in the blob
store the delegated store reads them from, and `--ids` leaves their ids as they are. A PostgreSQL store
that is composed and then replaced is refused with exit code 2, naming the store that serves facts,
before anything is read. A composition with no PostgreSQL store composed through that call runs
`--ids` over the blob store only, and says so.

**A fact with no value stops its scope's id move.** A stored fact whose value is missing or null has nothing to be
written under a new id, so `--ids` refuses the scope that holds it, dry run or not, and writes nothing in it. The
report names every fact that stopped the scope and why, and the blob store and the PostgreSQL store give the same
cause:

```text
  blob REFUSED: scope team-a holds 1 blob(s) that do not read as their own fact; nothing was migrated: _facts/<id>.json (the fact's value is missing or null)
  postgres REFUSED: scope team-a holds 1 row(s) that do not read as their own fact; nothing was migrated: <id> (the fact's value is missing or null)
```

The other scopes still run, and the task exits `1`. The refusal covers a fact already under its current id too: until
this release such a fact was passed over and the scope reported as migrated. The migration never supplies a value,
drops the fact or rewrites it. Restore the named blob or row from a backup that holds its value, or remove it if the
deployment can do without the fact, then run `--ids` again. Until then the scope's facts stay under the ids they have,
and a read of one still under an old id answers a `StorageFault` that names the migration.

## The period index

Both writers keep a table's committed periods out of its head, in a period index under
`<root>index/<table>/` (`_fact-tables/` for the default writer, `_delegate-tables/` for the delegate
writer). The head holds the commit and the name of the index's root, so its size never depends on
the periods the table holds.

- **Ranges.** A period belongs to the range that holds its start: whole ranges of 64 days counted
  from 1970-01-01, the same for every table and grain. A day-grain table holds at most 64 periods a
  range; a month-grain table one or two.
- **Parts.** Each range's periods (start, end, row count, the digest of the period's rows, and the
  chunk that keeps them) are one part, written once under a name carrying the sequence of the commit
  that wrote it. A chunk never holds periods of two ranges.
- **Root.** One reference a range: its part's sequence, its period and row counts, its earliest start
  and latest end, and the part's digest. The root is written once a commit, and names the blobs the
  commit stopped naming, which the next commit deletes, so a read that began before a commit can
  still finish.
- **Digest.** The watermark's `ContentDigest` digests the table id, the range length, and each
  range's digest in range order; a range's digest digests its periods' endpoints, row counts and row
  digests in period order. It is a commitment to every period, and a commit computes it from the root's
  references and the parts it rewrote, never from every period. Every read of the index is checked:
  the root against the head's digest, each part against the root's reference, so a changed, dropped
  or added period, or a dropped part, fails the commit or the read and is never read as a smaller
  table. `FactTableSnapshot.digest` over a table's rows gives the same value.

What each reader costs, for a table of `D` periods in `R` ranges (`D/64` for a day-grain table):

| Reader | Reads | Writes |
|---|---|---|
| A one-period commit, either writer | the head (twice for the default writer: at open and at commit), the root (`R` references), one part (at most 64 entries); the default writer on a store with conditional writes also reads the run's record, the record of the run the head names and the table's intent | the period's chunk, the part, a new root, the head; it deletes the blobs the previous commit retired. The default writer on a store with conditional writes also writes the intent and the run's fence before the head, and moves the run's record after its facts are asserted |
| A read of one period (delegate writer: a point read, a cell, a quote) | the head, the root, one part, the period's chunk | nothing |
| A read of a date range (a series, a branch read, a refresh of a slice) | the head, the root, the parts of the `k` ranges the dates meet, the chunks of the periods | nothing |
| A whole-table read, or a whole-table run | the head, the root, all `R` parts, every chunk | a whole-table run writes every chunk and part |
| The delegate writer's `Status`, a table's standing, a trigger's status read, the orphan sweep | the head alone | nothing |
| The default writer's `Status` | the head and the table's latest run; while the head's commit is not settled, also the record of the run the head names (unless the latest run is that run) and the root, and, when the root cannot answer and the head has moved, the head and its root once more | nothing |

The root grows by one reference, about 300 bytes, for each range the table holds: a decade of daily
periods is 58 references. A range of dates resolves in two reads of the index plus one a range, each
blob immutable under its name, so 1,200 daily points of one subject are the head, the root, 19 parts
and their chunks; for a delegated table, the head, the root and 19 blocks once its ranges are copied
into [blocks](#blocks-a-series-read-of-a-delegated-table).

**Earlier layouts.** A head release 0.50 wrote names its index root in `Index`. Before that, a
default-writer head written by release 0.48 or 0.49 holds every period itself, and one written by
release 0.47 or earlier names a whole-table snapshot; a delegate-writer head written by release 0.49
holds every period itself, and one written by release 0.48 or earlier names a whole image per commit.
A default-writer head this release writes over conditional writes names its index root in `IndexRoot`
([the fence](#changing-release)). Each is read as it is, and the table's next commit writes its index
from what the head holds and leaves it in this layout, with no migration step. A chunk that a release
holding periods in its head packed across a range's end is recorded as shared by each range that names it, and deleted only when none
does. A replica of an earlier release reading a head this release wrote over conditional writes finds
no index it reads and refuses its commit, never reading the table as empty
([the fence](#changing-release)): upgrade every replica of a deployment before its next commit.

**Failure and concurrency.** A commit writes its chunks, its parts and its root under new names
before it swaps the head, and deletes nothing before the swap except, for the default writer on a
store with conditional writes, a stale snapshot at its own landing sequence, which nothing names
([the fence](#changing-release)). A commit that fails, or a process
that stops, between writing its index and swapping its head leaves the head naming the old root,
whose parts are all still there: the table reads at its old state. On a store with conditional
writes, either writer's retry takes the next sequence and never writes under a name a failed commit
used; on a store without them, the default writer's retried run writes over what the failed one left. Two writers are decided by the run's claim, the commit's
second read of the head, and, on a store with conditional writes, the commit's intent, the run's
fence and its guarded head write ([below](#two-writers-on-one-delegated-table)).

### Two writers on one delegated table

Two replicas of a host can commit to one table at once: the claim keeps a second run out only while
the first is within the table's cadence, and on a store without conditional writes only within its
read-then-write precision. Two calls can also commit one run at once, or one call can commit a run
while another abandons it. On a store with conditional writes (`IConditionalBlobStorage`) the delegate
writer keeps one rule: **the table's head is the truth about what landed.** A run's record, the
table's intent, the tally and the fact tier are derived from the head, and nothing is deleted, and no
run is ended, until the attempt it concerns is proved never to land: its head write was never issued,
or the head, read, says it cannot land.

- **A sequence is held before anything is written under it, and never taken twice.** After its rows
  validate, a commit reads the table's intent blob (`_delegate-tables/committing/<table>.json`) with
  its etag and writes its own over it: the run, the sequence it will write under, and a fresh nonce.
  The sequence is the one after the head's, unless the intent names a later one. A sequence a commit
  gave up is burned: the next commit takes the one after it. One held by a run still committing (open
  and within the cadence), or by a run that has committed past the head this commit read, refuses this
  commit. One held by a run that holds the table no more is passed over, and a run passed over that
  did not commit is logged as a warning (`Trace.TraceWarning`). A holder whose record cannot be read is
  never passed over: the commit answers a retryable `FactTableStorageFailure`. When every retry answers
  it, the record is gone (removed by something other than the writer), and the failure names the
  intent: a host removes it once every writer of the table has stopped.
- **Every call of a run holds the run's fence before it writes.** The fence
  (`_delegate-tables/fences/<run>.json`) is a small blob written only by conditional writes, with bytes
  no other write repeats. A commit call writes it as committing, before its first chunk and again
  before each re-issue of its head write; an end of the run (`Abandon`, or a refusal) writes it as
  ended. Of a commit and an end of one run, exactly one wins: a commit never writes over an ended
  fence, and an end over a committing fence first proves, from the head, that no call of the run can
  still land.
- **The head write is guarded** by the etag the commit read the head at (create-only for a table's first
  head), and every head this writer writes carries a fresh stamp, so a head's etag names that one write
  on a store that hashes content as well as on one that mints an etag per write. Of two commits over
  one head, exactly one moves it.
- **A head write answered as refused or failed may still have been applied, now or later** (a request
  retried after a timeout). The commit reads the head before it deletes anything: a head naming this
  commit's index is this commit's, and it lands; a head naming another call of the same run is that
  call's, and the commit answers its commit; a head still at the etag the commit wrote over is written
  again, under a renewed fence, a bounded number of times; a head at the run's base written again since
  (an end's re-stamp, below) means this attempt never landed, and the commit answers a
  `FactTableStorageFailure` that names the re-stamp; a head past the base, written over a run that
  reads `Open`, refuses this commit with `FactTableCommitConflict`. Only then does the commit delete what
  it wrote and burn its sequence. When the head cannot prove either way, the commit deletes nothing and
  answers a `FactTableStorageFailure` that says the outcome is not known. The refusal ends the loser's
  run `Rejected` only where that end can be proved (below); where it cannot, the commit still answers
  the conflict, and the run stays `Open` until an end of it lands; past its cadence it no longer holds the table.
- **A head that reads before the run's base ends nothing.** A head read that fails can answer as no
  head, and an earlier layout's head left beside the current one reads as an earlier commit. A commit
  that reads the head before its run's base answers a retryable `FactTableStorageFailure`, deletes
  nothing and leaves the run open; it never treats the read as a conflict.
- **A landed run is settled before any other run builds on it.** The commit that lands, a retry that
  finds its run in the head, an end that finds it there, or the next commit over it, does the run's
  settling in one order: the table's lineages (the certificates its imported runs carry, merged by a
  guarded read-modify-write), the fact tier's refresh, then the run's record, written `Committed` over
  the etag it was read at. The landing call refreshes the periods its run wrote; any other settler
  refreshes every period. The tally and the deletes of what the base retired follow the record, and
  only the call whose write moved the record makes those deletes. A commit reads the record of the run
  its head names before it validates: one that still reads `Open` is settled first, and a record that
  is missing is recreated from the head, taking the run's base from the commit record (an
  append-by-run table keeps one); with no commit record the base is not known, and no call deletes what
  it retired. One that reads `Rejected` or `Abandoned`, which only a host of an earlier release writes
  under a landed head, is passed with a warning (`Trace.TraceWarning`).
- **What a run's end owes is finished by the next call that touches the run.** The call whose record
  write lands writes the run's audit first, then the pointers and standing kept beside the record and
  the reclaim of the run's staged rows, whether or not the audit was written; an audit the event store
  refused is then the call's answer (an exception). Running that call again audits the run when the
  call is the run's own (its `Commit` or `Abandon`). When another run's commit settled it, running that
  commit again finds the run `Committed` and passes it, and the run stays unaudited until a call of
  the run itself is made. A call that finds
  the record already ended (a retry of `Commit` or `Abandon`, an end of the run, or a settler whose own
  record write was refused) does what the call that ended it may not have: the pointers and standing,
  the reclaim, and the audit when the audit log holds none for the run. So a run whose process stopped
  between its record write and its audit is audited once a call touches it again: after a crash, run
  the commit again. The next run's commit does not do it, since it settles only a run that reads
  `Open`. A run can be audited more than once: once by each of several calls that find it ended at the
  same time, and again by a call that cannot see an audit already written (the persistent event
  store's index of events by type is written after the event, and a failure to write it is swallowed;
  its retention policy removes old events).
- **The fact tier's refresh ends on the head it saw last.** After a refresh, the settler reads the head
  again; if it moved, it refreshes every period from the newer head, until the head stays still. A
  refresh that fails or raises, or a head read after it that answers a failure, marks the intent, and
  the next commit refreshes every period; the mark is for a refresh that was tried and failed. Until
  that commit, the fact tier can lag the head. A head read that raises, before the refresh or after
  it, marks nothing: the settle stops with the exception, the run's record stays `Open`, and the next
  call that finds the run settles it.

**A run's end is proved.** `Abandon` of a run, and a commit's refusal, write the run's fence as ended
and its record `Abandoned` or `Rejected` only when no call of it can land: the fence was never held, or
the head was read past the run's base over a record that reads `Open`, or the head at the run's base
was re-stamped (written again with a new stamp, naming the same commit) so that no write over the etag
a call read can land. A run another call has committed is never rewritten as ended: `Abandon` answers
its refusal, and a refusal answers the commit. When the proof cannot be made, `Abandon` answers a
`FactTableStorageFailure` and the run stays `Open`. A table's first run is one such case: while a call of
it holds its fence and the table has no head, nothing can be re-stamped, and `Abandon` stays unknown.
Run the run's commit again (it lands, or answers why it cannot), or let another run commit once this
one passes its cadence: that head proves the end, and `Abandon` then answers it. A host that does not
declare the run's table ends it under the same proof, with no audit; when the table's head names the run,
its `Abandon` is refused and writes nothing, since only a host that declares the table finishes that commit.

**A failed commit is not a lost commit.** A commit that answers a `FactTableStorageFailure` may have
landed, and its head may land later still. A host that then abandons the run can be told the run
committed. On an outcome that is not known, run the commit again. The retry answers the commit that
landed, or lands; or `FactTableCommitConflict`, when another run landed past its base meanwhile, with
the run `Rejected` where its end can be proved and left `Open` where it cannot; or the re-stamp failure, when an end of a run at that base re-stamped the head; or
`FactTableRunClosed`, when the run was ended meanwhile; or a `FactTableStorageFailure` again. A retry of a
run whose record already reads `Committed` answers that commit. Or abandon the run and read the answer:
`Abandoned`, or the refusal that names the commit.

**A commit that stops part-way.** A process that stops after taking its sequence leaves the intent
held by its run. While that run is open and within its cadence, other runs' commits are refused, as
its claim already refuses their opens; the run's own retry takes the next sequence and lands, and once
the run is ended or past its cadence, the next run's commit passes it over. No blob need be removed by
hand. A read of the intent that fails refuses the commit with a failure naming it: run the commit
again. An intent that reads but cannot be parsed refuses every commit with a failure naming it. One the
store cannot decrypt reads as a read that failed, so a read failure that every retry answers is a
damaged intent too. A host may remove `_delegate-tables/committing/<table>.json` only once every
writer of that table has stopped, and once every write a stopped commit issued has drained (no request
of it still pending at the store); the next commit then takes the sequence after the head, which may
be a sequence an earlier attempt gave up. Removed while a commit is running, it lets that commit and
the next take one sequence: both write the same names, one head lands, and the other's discard
deletes the chunks and index the landed head names, so the table cannot be read.

**What can be left behind.** What a commit wrote is deleted when it is proved never to land. Of a
landed commit, the landing call deletes the chunks its commit stopped naming and a table carried over
from the earlier layout's whole images, whether or not it moved the run's record; the call whose
write moved the record deletes the index parts the commit's base retired and what the sequences the
commit passed over wrote. What a commit leaves when its process stops, when its own deletes are
refused or the listing that finds them fails, when its outcome is not known, or when a write it issued
is applied after the commit that landed past it deleted that sequence, stays under a sequence no head
names. So do those deletes when the call that owes them stops first or has them refused: no other call
makes them, and a retry that finds the record `Committed` does not; nor does any call delete what a
recreated record's base retired, when no commit record names that base. No reader is sent there, and nothing
removes it: the orphan sweep reclaims staged rows, provenance and methods, not chunks, index blobs or
commit records. It costs storage only. Sequences are therefore
contiguous except after a commit that failed, stopped or was passed over: a watermark names its own
commit, and nothing reads the gap.

**Decision — the loser is refused, not retried on the new head.** The run's validation, the rows it
replaces and its change summary were computed against the head it opened on. Retried on another head,
it would land a change summary the producer never saw. The refusal is data the producer acts on, as the
default writer's stale-commit refusal is: open a run on the new head and deliver again.

**Cost.** Measured in the composed history-load pack over the in-memory store, where a read with its
etag is one request as it is on Azure Blob Storage and Amazon S3, a commit makes four more requests than
one of the release before: a read and a write of the intent, a write of the fence, a read of the record
of the run its head names, and a read of the head after the refresh, less the refresh mark's existence
check, now carried in the intent. Its own run's record is read once, with its etag, and written over
that read. A run with imported certificates makes four more too. A warm read of a table makes no more
requests than it did: a run's provenance and the table's lineages are kept once read. The first read in
a process makes up to two more, once per current run: the lineages read also reads the current run's
provenance. On Google Cloud
Storage, where a read with its etag is two requests, a commit makes about seven more, and `WriteRows`
one more. `Abandon` and a refusal each write the fence once more. The intent is about 135 bytes and the
fence about 100, and the head grows by about 60. A failed or refused commit pays for its re-reads. A
call that finds a run already ended reads every audit event of that kind in the scope (on the
persistent event store, a listing and a download per event) and does the run's pointers, standing and
reclaim again, on every such call, so a host that polls an ended run pays that each time. The fence
directory grows by one blob per run, as the run records do, and nothing lists it.

**A read that fails can read as absent.** A store read that fails twice in a row reads as an absent
blob; on the read path that answer is kept for the life of the process, as before this change: a run's
provenance and the table's lineages are kept once read, so such a fault reads as "imported nothing"
until the process restarts.

**Hosts of an earlier release beside this one.** A host of the release before this one writes the head
without a guard, keeps no intent and no fence, and ends a run by writing its record. What is safe:

- Earlier hosts that only read a table (queries, series, quotes) beside hosts of this release that
  commit to it. They read the heads this release writes.
- Earlier hosts committing to tables that no host of this release commits to, and this release taking
  such a table over once every earlier host that commits to it has stopped. Its first commit reads the
  earlier head as it is.

Every other mix, an earlier host and a host of this release both committing to one table or ending its
runs, is not safe: an earlier head write can replace a head this release landed, and an earlier end can
end a run whose head has landed. Stop the earlier hosts that write a table before a host of this release
commits to it.

One run can never be ended by this release on its own: a run a call of which holds its fence, opened at a
base before a head an earlier host wrote. Its end cannot be proved, since that head says nothing about
the runs it replaced, so `Abandon` answers a `FactTableStorageFailure` each time, and its commit answers
`FactTableCommitConflict`, or a `FactTableStorageFailure` saying its outcome is not known (a host of an
earlier release wrote the table's head since the run's base), with the run left `Open`; a retry of
the latter answers the conflict.
Once every writer of the table has stopped, a host removes the run's fence,
`_delegate-tables/fences/<run>.json`, and abandons the run: with no fence held, the end needs no proof.
A table's first run whose `Abandon` stays unknown (above) is cleared the same way.

**A store without conditional writes.** Azure Blob Storage, Amazon S3, Google Cloud Storage and the
local file store implement `IConditionalBlobStorage`, and the encrypting and resilient decorators
forward it. `LocalFileStorage`'s guard holds within one instance: two instances over one directory, in
one process or in two, are not guarded against each other, so give every committing writer of a
directory the one instance. A store that implements
only `IBlobStorage` (a custom store, the testing fake) keeps the read-then-write path, with no intent and
no fence, as the release before this one did: the commit's second read refuses a commit whose head has
moved, but two commits between one read and the other's write both answer `Ok` at the same sequence,
and the table keeps the later head over chunks the other may have written in its place: rows are lost,
or the index fails its digest check and the table cannot be read. A writer there never writes another run's
record, never settles another run, and never issues a failed head write again: a commit whose head
write fails answers a `FactTableStorageFailure`, and its retry lands. On such a store, run one
committing writer per table: one replica commits, or commits to a table are serialised outside the
store. The encrypting and resilient decorators say whether the store beneath them honours conditional
writes (`IConditionalWriteCapability`), and both writers and the run claim take that one answer
(`ConditionalBlobStorage.tryOf`): over a store without them, a decorated store takes the
read-then-write path above, as the bare store does. A wrapper of a host's own that implements
`IConditionalBlobStorage` implements `IConditionalWriteCapability` too; one that does not is taken at
its word, and over a store without conditional writes it refuses every guarded write, and a run's open
(its claim) is refused there before any commit. A store that claims conditional writes and does not
honour them is not detected.

### Two writers on one default-writer table

On a store with conditional writes the default writer keeps the delegate writer's rule, and the same
three guards: the table's intent (`_fact-tables/committing/<table>.json`), the run's fence
(`_fact-tables/fences/<run>.json`) and the head write over the etag it was read at. A sequence is never
taken twice, a head write that answered as failed is classified before anything is deleted, a run's end
is proved, and a store without conditional writes keeps the read-then-write path, each as
[above](#two-writers-on-one-delegated-table). Of two commits racing for one table, one head lands, the
winner's; the loser answers `FactTableCommitConflict`, its run ends `Rejected` where that end can be
proved and otherwise stays `Open`, and nothing it wrote is named by the head.
`IFactTableWriterContract.defaultRaceTests` runs every two-writer case against this writer, and
`defaultCommitPathTests` holds the cases below, on the in-memory and local-file stores.

What differs is the order. The default writer asserts a run's facts into the fact store, and an
assertion cannot be taken back, so **the head moves first and the facts follow**:

1. The run's record is read with its etag. A run that has committed answers its commit.
2. The head is read with its etag. A head that names this run is the run's own landed commit: it is
   finished, as below, and answered, and nothing lands again.
3. The run's base is checked against the head, as above.
4. The head's own commit is settled before anything is built over it: a head whose run reads
   `Committed` is the base; one whose run reads open is finished first; one whose run reads `Rejected` or `Abandoned` is refused by name.
5. The run's rows, provenance and options are read and validated, and its facts are drafted and checked
   against the fact store's own rules. A batch the fact store would refuse whatever it holds is refused
   here, before the commit takes a sequence.
6. The intent takes the sequence and the fence is held. The commit's chunks, its index parts and its
   index root are written, then the head over the head as read.
7. The commit is finished: its facts go to the fact store in one `AssertBatch`, then the run's record is
   moved to `Committed` over the record as read. The call whose record write moved the run deletes what
   the head no longer names and what attempts at sequences the commit passed over wrote, then does what
   a run's end owes (the pointers, the standing, the reclaim of staged rows, the audit).

The index root keeps what a call that did not make the commit needs to finish it: the version of the
way facts are derived from rows, a digest of the drafted facts, the table's declaration as committed,
the run's options, a digest of its provenance, the staged batches and the row count read, and the head
the commit replaced with its receipt. The head binds the root by its SHA-256 (`RootDigest`) and carries
a placeholder receipt (no facts written, an empty batch digest); the receipt is the run record's once
the run reads `Committed`.

- **Whichever call meets a landed commit finishes it**: the committing call, a retry, the next
  commit (step 4), or an `Abandon` of the run, which is then refused as for a run that has committed: a
  run whose commit has landed is never ended. A call that did not make the commit rebuilds the drafts from the
  root, the batches it lists and the base it keeps, and asserts them only when their digest is the
  one kept, so it asserts exactly the facts the committing call would have, or nothing. A root kept
  under another derivation version is refused by name: finish the commit from the release that made it.
- **A run's record that is gone.** The sweep never deletes a run's record. If one is missing under a
  head that names its run, the commit is finished from the run's staged inputs and the record
  recreated, by the next commit of the table: a retry or an `Abandon` of that run reads its record
  first, and answers `FactTableRunUnknown`. If those inputs are gone too, the run had read `Committed` (only the sweep removes them,
  and only once the record has ended), so the record is recreated `Committed` with the head's
  placeholder receipt, nothing is asserted, and one warning (`Trace.TraceWarning`) names the table, the
  run, the sequence and the missing record. One case is read wrongly: a record lost and the run's staged
  rows removed by any path other than this release's own finish, under a landed head, is read as
  finished. A host that suspects it compares the fact tier with the table.
- **The status never answers a commit whose facts are not in the fact tier.** While the head's run does
  not read `Committed`, `Status` answers the commit the head replaced, from the root, with its receipt,
  and no commit for a table whose first commit is not finished; its freshness follows that commit. A
  root that is missing, is not the one the head binds or keeps no settlement fails the status, naming the
  root. A head that moves while `Status` reads its root can retire that root: `Status` then reads once
  more over the head as it stands, and fails, retryably, saying the head moved if it moves again. If the
  head run's record is lost, `Status` answers the commit before it until a commit recreates the record.
- **Rows are staged over the record as read.** `WriteRows` writes the next batch only where none is and
  moves the run's record over the record it read; a run that has ended refuses the rows. A batch already
  there that holds the same rows, byte for byte, is the same call's and is recorded once. A commit takes
  only the batches its run's record counts, and they must follow on to that count; a listed batch that
  cannot be read, a gap or a short tiling fails the commit by name, rows read past the count fail it with
  both counts, and it never holds fewer rows than the record counts. Finish staging a run before
  committing it: rows staged after the commit has read the run's record are answered `Ok` and are not
  part of the commit, and the call that records the commit logs a warning naming the run and both counts. While a run whose commit has landed is still
  being staged, a finish of it by another call fails, retryably, naming the run, so commits to the table
  wait until the staging stops. A staging call that answered a failure may still have been applied, and
  its retry then stages the rows twice: the commit rejects the run for duplicate keys. Stage again in a
  new run.

**A run that commits under this release** is never rewritten as `Rejected` or reopened, and a second
call of it answers its commit.

**A loser proved dead** deletes only what its own attempt wrote, all under the sequence it took, then
burns that sequence: nothing the head or its base names. Over a base an earlier release wrote whole it
has also deleted a stale snapshot at that sequence, which nothing names. A write of a stalled loser that the store
applies after the loser returned stays under that sequence, which no head names and nothing reads; the
next commit to land deletes it with the other sequences it passed over, and one applied after that stays
for good.

**What can be left, and is safe to leave.** None of it is read; it costs storage.

- A commit finished by two calls at once, or asserted twice, records the receipt of whichever call's
  record write landed: a repeated assertion reads as already stored, so the recorded receipt can count
  no facts written. A record recreated from swept inputs carries the placeholder receipt.
- A call that stops after it moved the record leaves what the head no longer names and what attempts at
  passed-over sequences wrote; no later call deletes them. What the run's end owes (its pointers, its
  standing, the reclaim of its staged rows and its audit) is done by the next call of that run, such as
  a retry of its commit.
- Each committing run keeps its fence blob. Nothing lists the fences, and none is deleted, since a
  deleted fence could be held again by a call of an ended run.
- A staged batch whose write lands after its run was swept stays until the next orphan sweep.
- A snapshot an earlier release left at the sequence after a whole-table head stays when the commit
  that carries the table into periods lands past that sequence, as it does when an attempt burned it:
  that commit deletes a snapshot only at the sequence it lands at, and nothing lists snapshots.

**Every state that refuses every later commit** names the blob or the commit, and the repair:

| State | Cleared by |
|---|---|
| The intent is held by a run whose record is gone, or cannot be parsed or read | a host removes the intent once every writer of the table has stopped and their writes have drained, as [above](#two-writers-on-one-delegated-table) |
| The fact store refuses the facts of a landed commit | [repairing the fact store](#a-commit-the-fact-store-refuses); the next call finishes the commit. Otherwise the hand undo |
| A landed commit kept under another derivation version | finishing it from the release that made it, or the hand undo |
| The root the head names is missing, is not the one the head binds (`RootDigest`) or keeps no settlement | restoring the root as the commit wrote it. The hand undo reads the head it writes back from that root, so it cannot be performed without it |
| The root is the one the head binds, and the facts rebuilt from it, a provenance blob or the count of the staged rows do not match what it keeps | restoring the blob as the commit wrote it, or the hand undo |
| A blob a landed commit is finished from cannot be read, while its run reads open | running the commit again; a blob that is gone is restored, or, unless it is the root, the hand undo |
| The head's run reads `Rejected` or `Abandoned` (an earlier release or a hand edit ended it) | the hand undo, without the fence step and without the abandon step, if the commit's facts were not asserted before the run was ended ([below](#a-commit-the-fact-store-refuses)) |
| The period index a settled head names is damaged: its root or a part is missing or is not the one the head or the root commits to (`the table's period index '…' is missing`, `… is not the one its head commits to`) | damage: restore the blob as the commit wrote it |
| A head written under conditional writes and not finished, met by a host that sees the store without them | finishing it from a host whose store honours conditional writes |
| A head that names a run of a table this host does not declare | a host that declares the table finishes the commit |
| A head names a snapshot that is missing (`the table's current snapshot '…' is missing`) | on this release, damage: restore the snapshot. On an earlier release, the fence below |

#### A commit the fact store refuses

When the fact store refuses the facts of a commit whose head has landed (an integrity fault, a refusal),
every call that meets the commit answers a `FactTableStorageFailure` that names the table, the run, the
sequence and the store's refusal, and every commit to the table is refused the same way: open no run of
the table until the store is repaired. Repair what the refusal names; the next call then finishes the
commit, and the table carries on. A refusal is the store's: on the blob fact store a stored fact that
cannot be read refuses every later assertion of its column too, so the next commit of that column meets
the same refusal, after its own head lands, until the store is repaired.

A fact store assertion that a call had already issued before a later commit landed cannot be withdrawn,
and can rewrite stored facts from the plan it was made with. Closing that needs a guard in the fact
store.

**The hand undo** writes the head back to the commit before it. It is right only while the commit's facts
are not in the fact tier, as when the fact store refuses them; a commit whose facts were asserted is
finished on this release instead. It reads the head it writes back from the commit's index root, so it
cannot be performed while that root is missing or is not the one the head binds: restore the root
first. It is also how a head whose run is already ended is cleared, without the fence step and without
the abandon step (steps 5 and 6), and there the same condition holds: if the commit's facts were
asserted before the run was ended, the undo leaves them in the fact tier while the table reads at the
base. That arises only with a host of an earlier release writing beside this one, which is not
supported, or with a hand edit of the run's record; before the undo, compare the fact tier with the
table. For table `<t>`, refused at sequence `n` for run `r`:

1. Stop every host that writes `<t>` (commits, `WriteRows`, `Abandon`, the orphan sweep), and wait until
   every write they issued has drained.
2. Read `_fact-tables/head/<t>.json`. Check that its `Sequence` is `n`, its `RunId` is `r` and it carries
   `RootDigest`; otherwise stop, since the head has moved.
3. Read the blob its `IndexRoot` names, and check that the SHA-256 of its bytes, in lowercase hex, is
   `RootDigest`; otherwise stop.
4. In that root, read `Settlement.Base`. If it is `null` (`n` was the table's first commit), delete
   `_fact-tables/head/<t>.json`. Otherwise write its `Head` as `_fact-tables/head/<t>.json` with its
   `Stamp` set to a value never used before (a new GUID), so no etag read before the repair matches it.
5. Delete the run's fence, `_fact-tables/fences/<r>.json`. With no fence held, the end needs no proof;
   without this step the abandon of a table's first commit stays unknown.
6. From one host of this release, with the others still stopped, `Abandon` run `r`. It ends `Abandoned`.
7. From that host, `Abandon` every other open run of `<t>` opened on commit `n`, its base sequence `n`.
   The head is now below their base, so a commit of such a run fails, retryably, naming the head and the
   run's base, and the run stays open; it would be rejected only once a commit past `n` lands. Such a
   run never held a fence, since its commit stopped before it took a sequence, so its abandon ends it.
8. Restart the hosts, and open new runs for what those runs held.

The table then reads as at the base commit, and `Status` answers it. A retry of `r` answers
`FactTableRunClosed`. A run opened on the base commits at `n + 1`, passing over `n`, and its finish
deletes what `n` wrote. `defaultCommitPathTests` performs these steps on the storage, for a commit the
fact store refuses and for a table's first commit.

#### Changing release

Every host that writes a table runs this release before the table's first commit under it; tables
written by earlier releases then read and commit with no migration. A host of an earlier release writing
beside this one is not supported. While hosts of this release run, no host of an earlier release commits
to the table or abandons its runs: an earlier release's `Abandon` reads no head, so it can end a run
whose commit has landed.

**The fence.** A head this release writes over conditional writes names its index root in a member,
`IndexRoot`, that no earlier release reads. An earlier release finds neither an index nor periods in it,
looks for a whole-table snapshot that is not there, and refuses the table's commits with "the table's
current snapshot '…' is missing" before it writes anything. An earlier release that wrote a table whole
may have left a snapshot at the next sequence when its own head write failed, so the commit that carries
such a table into periods first deletes any snapshot at the sequence it lands, one request more; a delete
that fails fails that commit, retryably, before its head is written. That refusal on an earlier release means this
release committed to the table. An earlier release cannot finish a commit this release left unfinished:
it refuses the table's commits, and its commit or abandon of that commit's run ends the run and removes
its staged rows, after which only the hand undo clears the table. A host of an earlier release reading
such a head (its `Status`, its browse) shows the commit with no facts written and an empty batch digest:
the receipt is in the run's record. A head written without conditional writes keeps its root in `Index`,
as before.

**Before a release is changed, up or down,** every unfinished commit is finished or undone by hand,
abandoning included. A commit met by a release that derives facts differently is refused by name.

**The step back to release 0.50**, per table, with every writer of the table stopped and every write
they issued drained. Release 0.50 takes no intent and commits at the sequence after the head, which an
attempt of this release that burned it may have used: a write of that attempt that lands late replaces
the blob release 0.50 wrote under the same name, and every read and commit of the table is then refused
on its digest. Check that the head's run reads `Committed` (otherwise finish the commit on this
release, or undo it by hand); then write the head again with the name in `IndexRoot` moved to `Index`
and `IndexRoot` removed. Release 0.50 reads it, and so does this one. The head keeps the placeholder
receipt this release wrote (no facts written, an empty batch digest), so release 0.50's `Status` shows
no facts written until its next commit of the table; the receipt is in the run's record. Releases 0.49
and earlier read no period index at all, as their own notes say.

**A store without conditional writes** keeps the order of release 0.50: the head moves after the
batch, and the head and the run's record are written without guards, so run one committing writer per
table, as above. A host that sees the store that way refuses, by name, in `Commit` and in `Abandon`, a
head of this release whose commit is not finished: it must be finished from a host whose store honours
conditional writes.

**Cost.** Measured over a store that keeps conditional writes and counts each request, where a read with
its etag is one request as it is on Azure Blob Storage and Amazon S3: a one-day commit of a daily table
made 24 requests before this release and makes 28, four more: a read of the record of the run the head
names, a read and a write of the intent, and a write of the fence. The delegate writer makes 29, as
before. On Google Cloud Storage, where a read with its etag is two requests, a commit makes about seven
more. `IFactTableWriterContract.sliceCostTests` holds the default writer to four more and the delegate
writer to what it made before; the composed history-load pack holds a daily load's commits to four more each on the default writer, and to what they
made before on the delegate writer.

### Blocks: a series read of a delegated table

A delegated table loaded a day at a time keeps each day's rows in a chunk of their own, and each day's
run in a record of its own, so a read of a date range reads them per period: for one subject over `N`
daily periods, one chunk and three reads of the writing run's minting (its provenance, which only an
imported run keeps, and its record) a period, `4N + 2 + k` operations, and every subject's rows of every
period. A chunk and a run record are written once, by the commit that delivered them, so the only way to
read a range in fewer blobs is a copy made after the commit, and a copy made by a commit would raise the
commit's cost. The copy is made by a maintenance call instead, and the composition declares when it is made
([below](#who-makes-the-call)):

`DelegatedFactStore.Compact scope` (the decorator a composition registers, resolved from the host's
services) copies each current range of each delegated table of the scope into **blocks**, under
`_delegate-tables/blocks/<table>/<range>/<generation>-<bucket>-of-<buckets>.json`. A block holds one
range's current rows for a bucket of about four subjects (a stable hash of the subject's path, so the
call and the read agree), each row naming its writer, and each writer with the provenance, inputs and
method it mints with. Its name carries the generation of the range's part, so a block is written once,
two calls write the same bytes under the same name, and a block of a range committed into since is
never read: its name no longer matches. The call copies only the parts the committed root names, and,
on a store with conditional writes, two commits never write a part under one name ([above](#two-writers-on-one-delegated-table)), so a block
is never copied from a part a losing commit wrote. The call reports the ranges it copied, the blocks it wrote and
removed, and what it skipped.

A read of one subject at the table's level (a series) over the current state reads, for each range its
dates meet, that subject's block; where there is none it reads the range as before. Every other read, a
slice, a trigger, a point read, a quote, a ranking, an `AsOf` read of an earlier state, the refresh and
the commit's own reads, never reads a block.

| One subject's series, cold | Before the call | After the call |
|---|---|---|
| Operations | `4N + 2 + k`, and one read that misses (with its existence check) a range | the head, the root and one block a range: `2 + k` |
| 1,200 daily points (`k` = 19) | 4,821 operations (4,859 with the misses) | 21 operations |
| Bytes at 500 subjects a day | every subject's rows of every period | about four subjects' rows a period and their runs, the same at 5 or 500 subjects |
| Warm (the same instance again) | about the same as cold | the head alone |

**What it costs.** The call reads what a read of the whole table reads, once, and writes a block a
bucket a range: at 500 subjects a day that is 125 blocks a 64-day range. It reads no range whose blocks
are all there, so a call after each load copies the ranges that load touched. No commit reads or writes
a block, so a commit costs exactly what it cost before.

**The blocks a read holds.** The decorator keeps the blocks it has decoded, weighed by their stored
bytes, up to 16 MiB stored, and evicts the block read longest ago, so a read over a subject's whole
history finds every block the same read met before and decodes none. A decoded block occupies about 3.6
times its stored bytes when its texts repeat and 3.3 times when every row carries a long text of its
own, so the bound is at most 64 MiB of memory. One decorator keeps one such cache for every table and
scope it reads, and a composition builds one, so it is the process's bound. At the measured shape (a
block of four subjects over about two months of days, two metrics, about 77 KB stored) one subject's
five years meet 29 blocks, 2.2 MB stored, and three and a half years 21: the bound holds seven such
histories, of any tables and scopes. A block heavier than the whole bound is read and answered but not
held, and evicts nothing. A read of one subject's five years, warm, went from re-decoding all 29 blocks
(about 100 ms) to decoding none (about 45 ms), in memory. There is no setting.

**What it leaves.** A table the call never passed over reads as it always did. A call that stops part-way leaves
some ranges without blocks, and those ranges read as before; the next call writes the rest. The call
removes a block whose range has since been rewritten by a commit at or before the head it read, and
leaves a block written by a call that read a later head. The orphan sweep at a run's end walks staged
rows and run provenance only and never touches a block.

**Earlier layouts.** A table whose head holds its periods itself (written by forge 0.49.0 or earlier) or
whole images has no period index: the call does not walk it and a read is as before. Its next commit
indexes it (above), and the call after that copies it. No migration step.

**Integrity.** A block repeats its range, generation, range digest and bucket, and one that does not match
the root's reference is read as absent. The call checks each period's rows against the row count its
index records before it copies a range, and skips a range that does not match.

#### Who makes the call

`FactsComposeOptions.DelegateCompaction` says when a composition's delegated tables are compacted, and the fact tier
makes the call through the job scheduler:

| Declaration | When the call is made |
|---|---|
| `DelegateCompactionSchedule.AfterCommit` | After a delegated table commits, for the commit's scope. |
| `DelegateCompactionSchedule.OnCadence(cadence, principals)` | On a cron trigger, for the scope each declared principal resolves to. |
| `DelegateCompactionSchedule.NotScheduled reason` | Never by the composition: the host calls `Compact` itself, or reads no series. |
| nothing (the default) | Never, and the startup check `fact-delegate-compaction` warns, naming the tables. |

```fsharp skip=fragment
FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        EnableStore = true
        DelegateFacts = [ "sku-sales" ]
        DelegateCompaction = Some DelegateCompactionSchedule.AfterCommit
}
```

**After a commit.** The commit lands first. A compaction of its scope is then asked for: when the delivery or the
request in progress completes, or at once outside both. At most one run is pending for a scope. The ask leaves a
request (`_delegate-tables/compaction/requested.json`), further commits ask for nothing while it is there, and the run
deletes it before it reads a table, so a commit that found it in place is in what the run copies and a commit after it
asks again. A request older than an hour is taken as lost and asked for again. An ask costs the scope one read when a
run is pending; otherwise one read, one write and what the scheduler stores to fire a job. None of it is part of the
commit, whose result is the writer's own: a scheduler that refuses is logged at Warning. Under daily deliveries a cold
364-day series read stays at 9 storage operations, against 1,479 for the same table never compacted.

**On a cadence.** A run with nothing new to copy writes nothing. It costs at most three storage operations a table: the
head, the period index root and one listing.

**When a run fails.** A range it could not copy fails the job's attempt, naming the table, the range and the reason. The
scheduler retries it under its default policy, and a retry copies only what is missing. The commit that asked is
unaffected, and the range reads as before. A run that copied, removed or skipped anything writes one
`DelegateTablesCompacted` event (source module `_facts`) with its `DelegateCompactionReport`.

**Once, by hand.** The task is composed wherever delegated tables are:

```text
toolup facts migrate --compact-delegate-tables --all-scopes --dry-run   # list the ranges, write nothing
toolup facts migrate --compact-delegate-tables --all-scopes             # copy them
```

The migration page is [`docs/migrations/1780-delegated-tables-compacted-on-a-schedule.md`](../migrations/1780-delegated-tables-compacted-on-a-schedule.md).

### The browse reads a delegated table as rows

The fact browse reads a series or a slice as rows when the store offers it (`IFactSeriesRowRead`,
`IFactSliceRowRead`) and the gate judges rows (`IHeldFactRowDisclosureGate`). `DelegatedFactStore`
offers both, so composing it over another store keeps that store's row reads and adds the table's own:

- **A metric no delegate answers** is read through the inner store's own row read: a series through
  its series read, a slice through its slice read (or a series read a metric, where it offers only
  that). A store such as `PostgresFactStore` keeps its one-query slice under the decorator. Over an
  inner store with no row read, the decorator declines, and the browse reads facts as before.
- **A branch of a delegated table** (a series of one subject or of a branch, a slice) is read from the
  table once for every metric the read names that the table holds: one read of the head, and of each
  block or period the dates meet, whatever the number of metrics. Each cell is answered as the row of
  the fact a quote of it would mint (the same id, period, value, method and class, at its run's
  commit), without making the fact and without asserting anything into the inner store.
- **A point read of a delegated metric** (one named subject) is declined: `Query` answers it, minting
  what it quotes, as it always has.

The rows are `Query`'s answer exactly, cell for cell and in `Query`'s order, so the browse's slices,
series (at every grain) and withheld counts are the same whichever form read them. What a row read of a
delegated table does not save is the content address: each cell's id is computed as a quote's is,
because the id is what the gate judges and audits. Over one instance, a fact read a metric at a time
reads the head again for each metric and takes its blocks from the instance's cache; the row read reads
each once.

### A coarse-grain read of a delegated table is summed in one pass

A series or a view's input read at a coarser period grain (`FactPeriodGrain.IsoWeek`,
`FactPeriodGrain.CalendarMonth`) asks the store for buckets when it offers the bucketed read
(`IFactBucketRowRead`) and the gate judges rows. `DelegatedFactStore` offers it:

- **A metric no delegate answers** is the inner store's own bucketed read, so `PostgresFactStore` keeps
  summing in the database under the decorator. Over an inner store with no bucketed read the decorator
  declines, and the browse sums the heads of the row read itself.
- **A branch of a delegated table** is summed in one pass over the rows the read keeps, read once for
  every metric the read names that the table holds. Each cell is placed in the bucket its period starts
  in, under its subject (or the subject truncated to the grouping's level), and only its contributor is
  kept: the id and classification of the row the row read would have returned for it. No fact is made,
  nothing is asserted into the inner store and no head list is built.

A grouping to a coarser subject level (`FactBucketGrouping.SubjectDepth`) is grouped in the same pass.
The decorator declines, and the browse sums the row read's heads as before, wherever the sum could
differ from that: a grain it does not offer, a grouping that sums a metric the registry does not
declare additive, a cell straddling its bucket's end, two cells of one subject overlapping in a bucket,
cells with different labels in one bucket at the table's own period, and a sum a `decimal` would round.
The answers, withheld buckets, policies and audit rows are the engine path's under every gate
configuration, because the gate is handed every contributor's id and classification.

The pass saves what the browse held and grouped per head; it does not save reading the table, nor each
cell's content address, which the contributor carries for the gate. See
[the bucketed row read](../migrations/1649-bucketed-row-read.md#phase-1650--a-delegated-table-summed-in-one-pass)
for the measurement.

### A cell is judged as the fact it would be

A cell nothing has quoted is no stored fact, and the disclosure gate judges it as the fact a quote of it
would mint. Under a policy that walks taint that means what its run was derived from: the cell inherits
the restrictions of the inputs its run declared (`FactTableRunOptions.withInputs`), and a contributing
party has an access row for each of its figures shown. The same holds for a quote of a past run, which the
store reconstructs and records beside its log.

- **Where the derivation comes from.** The gate hands the figures it judges to the store
  (`IDisclosureTaintFigureSource`), each saying where it was read (`HeldFactRow.Derivation`). The store
  reads those rows of its table again, once per table whatever the number of metrics, and answers with
  each cell's evidence. Nothing is stored for a cell, and a policy that does not walk taint causes no read.
- **A cell is not derived from its own run's records.** A commit leaves one record per delegated column,
  and each cell of the run names what the record produced. That edge is not followed from a cell, so a
  column's policy is judged once, as the cell's own. A figure derived from the run as a whole inherits
  from the records as before.
- **A cell keeps the class it was committed under.** It is judged under the class in its column's record
  and under the class declared now. Lowering a column's class does not release what was committed under
  the older one; deliver the period again to release it. A cell asked for by its id is also held to the
  class it was quoted under. Under a policy that does not walk taint the class in the column's record is not
  read: a cell read from its table is judged by the class its column has now, and a quoted cell asked for by
  its id by the class it was stored with.
- **A cell committed under an older schema version holds both versions**, its record's and the one declared
  now. A routine limited to either (`DeclassificationRoutine.Versions`) clears nothing at it. That does not
  cover a stored figure derived from a quoted cell, which is judged by the quote as it is stored, at the
  version declared when it was quoted.
- **A row a later commit replaced is judged by its stored fact**, where it was quoted while it was current:
  under the class that fact is stored with, exactly as its id is. That covers a commit between the read and
  the check.
- **A cell whose derivation cannot be found is withheld**, under `unknown-derivation`: a later commit
  replaced the row and it was not quoted while it was current, its column's record is missing, or its run names a fact
  (`fact:<id>`) no store holds a node for. A run record that cannot be read fails the check.
- **A fact the default writer stored before its table was delegated is no cell.** It is judged as it is
  stored. The default writer's record of the run (`_fact-tables/runs/`) is what says so, so keep those
  records when a table is delegated.
- **A figure derived from a cell is not covered.** A stored figure whose evidence names a cell that has no
  node, one nothing has quoted or a quote of a past run, inherits nothing from that cell. Quote a current
  cell before deriving a figure from it.

See [the migration page](../migrations/1779-delegated-cells-have-taint-nodes.md).

## Reading a deployment's storage transactions

A deployment that loads a table a day at a time pays for each day in blob storage transactions. Read a
period's count against the number of requests that delivered data in it, not against the days or the
size of the history: a request commits one run per table for each day it carries. Divide, and the
figure to watch is the transactions per commit.

**Flat is the healthy shape.** A commit's own work is its rows, the facts or chunks they become, the
events it writes and the jobs its triggers schedule, and none of that depends on how many earlier
days the table holds. When the transactions per commit, and the bytes per commit, read the same in
the third year as in the first month, the cost of the load is the cost of its rows. When they climb
with the history, read which area of blob names climbs (an area is the leading folders of a name):

- `_fact-tables/head` and `_delegate-tables/head` are a table's head. Its bytes read and written per
  commit are the same however many periods the table holds.
- `_fact-tables/index` and `_delegate-tables/index` are a table's [period index](#the-period-index).
  A commit reads and writes the root and one part a range its slice meets, so its bytes grow with
  the ranges the table holds (a reference a 64-day range) and with where in its range the day falls,
  never with the table's rows.
- `jobs/definitions` is the scheduler's store. Each event a commit writes asks the scheduler which
  jobs it triggers, and the in-process scheduler answers by reading every stored definition of the
  scope. A slice-vintage binding stores a job for each commit it sees, so that count grows too.
- `_delegate-tables/runs` and `_delegate-tables/methods` are a delegated table's run records and the
  methods its runs declared. Ending a run reads no earlier run's record unless a sweep record
  (`_delegate-tables/sweep.json`) names it as owed, so the count is flat; a scope an earlier release
  wrote reads them all once, at its first run's end.
- `_delegate-tables/committing` is a delegated table's commit intent: one read and one write a
  commit, of about 135 bytes each, on a store with conditional writes; nothing on one without.
- `_delegate-tables/fences` is a run's fence: one write of about 100 bytes a commit call, one more
  for each head write it issues again and for each end, on a store with conditional writes; one blob a
  run, listed by nothing.
- `_delegate-tables/blocks` is written by the [maintenance call](#blocks-a-series-read-of-a-delegated-table)
  alone, never by a commit; a commit's count there is zero.
- `_delegate-tables/compaction` is the request that bounds a scope to one pending compaction, under
  [`AfterCommit`](#who-makes-the-call) alone: one blob a scope, there only while a run is pending.
- `_facts` and `_factindex` are the blob fact store. Under the default writer it lists both whole on
  each commit, so the names a listing returns grow with every fact the scope holds, and the fact
  surface it rewrites (`_factsurface`) grows with the metric's history.

Both writers read a blob by downloading it, so a blob that is there costs one transaction. `IBlobStorage`
answers a missing blob and a failed download with the same `Error`, so only a download that fails is
followed by an existence check. A blob the check finds may have been created between the two calls, so it
is downloaded once more, and a blob still there that cannot be read is a storage failure, never an absent
one, so a head that cannot be read refuses the run rather than reading as a table with nothing committed. The
`exists` count per commit is therefore the reads that found nothing (a computed run's provenance, a
table's lineages before any import), and the delegate writer's refresh marker of the earlier release, read
only when the table has no intent. A run's claim is read the
same way, with no probe on a store with conditional writes: the claim it then writes is create-only.
A run reads its table's head when it opens and again when it commits. The second read is kept: it is
what detects a run that outlived its claim, and the delegate writer's guarded head write is made over
it. The head it reads is small and the same size whatever
the table holds, so the second read costs a few hundred bytes. A history load
([above](#loading-history)) fires no trigger, so it schedules no job. A delivery runs the triggers, and
the tolerance triggers read the facts of the slice delivered, which costs more per commit than a
history load does but does not grow either.

The measurement is a test pack, `ComposedHistoryLoadTests` in `ToolUp.Platform.Tests`. It composes
the fact tier as a host does and prints every figure for an early and the last request. Its
environment variables (`TOOLUP_COMPOSED_HISTORY_DAYS`, `_ROWS`, `_SERIES_DAYS` and `_WRITERS`) size it
to a deployment's own shape.

## A dataset model over the tables

A module may say how its fact tables relate and what may be computed over them: a **dataset model**, checked by
`Fuaran.DB` (the published dataset-model package, core only; see
[the open-core boundary](open-core-boundary.md#the-third-instance-the-dataset-model-phase-1348)).

```fsharp skip=fragment
ServerModule.create "trade"
|> ServerModule.declareFactTables [ dailyTrade; dailyMargin ]
|> ServerModule.describeFactTables [ tradeDescription; marginDescription ]
|> ServerModule.declareDatasetModel {
    Tables = [ "daily-trade"; "daily-margin" ]
    Relations = [
        { Name = "trade-margin"; Left = "daily-trade"; Right = "daily-margin"
          On = [ "subject", "subject"; "period_from", "period_from" ] }
    ]
    Measures = [
        { Name = "total revenue"; Table = "daily-trade"; Column = "revenue"
          Aggregate = "sum"; Publishes = "total-revenue" }
    ]
}
|> ServerModule.declareViews [ revenueAndMargin ]
```

**The model adds relations, measures and views, and restates nothing.** Its tables are the module's fact tables, each
column is the column a pipeline reads the table's slice under (`subject`, `subject_path`, a subject level,
`period_from`, a metric id, …), and every description is the table's own `FactTableDescription`. A table read with no model in mind is described
exactly as one read through it: `list_fact_tables`, the fact browse, a slice read and `evaluate_pipeline` serve the
description as before, modelled or not.

**Each subject level is a column.** A table's slice, and so its model, carries one string column per level of its
subject hierarchy, from the root down to the table's own level, named by the level and holding that level's member id
(null when a row sits above the level). They follow `subject_path`, root first; every other column keeps its name, type
and order. For a `stores` hierarchy with levels `region`, `site`, `department`, a table at `department` carries `region`,
`site` and `department`, and a table at `site` carries `region` and `site`. The level columns are existence columns,
classified `existence:<table>` like `subject` and the period columns, so two tables that share a level can be related on
it, and a view filters, groups or joins on a key without parsing `subject_path`:

```fsharp skip=fragment
Relations = [
    { Name = "department-site"; Left = "daily-department"; Right = "daily-site"
      On = [ "site", "site"; "period_from", "period_from" ] }
]
```

A relation on a level only one of the two tables carries is still refused (`DB-JOIN-DANGLING`): a table above that level
has no column for it. `describe_dataset_model` lists each table's levels beside its description, and each level column's
description says which level and hierarchy it reads.

**Decision — a level column is named by its level, and a collision is refused, never renamed.** The level names come
from the table's subject definition (`SubjectDefinition.Levels`, down to the table's `Level`); nothing on the table
restates them. A level whose name another column of the table already takes would read as that column, so the facts
companion's structural preflight (validator `fact-table-level-columns`, rule `fact-table-level-column-collision`) refuses
the start, naming the module, the table and the collision, and `DatasetModelRegistry.register` refuses a modelled table
by the same rule. A collision is a level named like a fixed column (`row`, `subject`, `subject_path`, `period_from`,
`period_to`, `period_label`), like a metric the table carries or a column under it (`m`, `m/…`), or like an earlier level
of the same hierarchy (`FactBrowseSlice.levelCollisions`). A prefixed or suffixed name would have avoided some of these,
but every key a relation or a view names would then differ from the level the author declared, and a metric named like
the prefix would still collide; one rule with a named refusal is the smaller surface. The remedy is to rename the level
or the metric.

**What the composition checks.** The fact-table preflight (`FactTablePreflight`) refuses, by rule:

| Rule | When |
|---|---|
| `dataset-model-table-undeclared` | a modelled table the module does not declare; a relation, measure or view naming a table the model does not model; a view with no model |
| `dataset-model-measure-metric-undeclared` | a measure publishing no registered metric, or aggregating a column its table does not carry |
| `dataset-model-table-undescribed` | a modelled table with no `FactTableDescription` |
| `dataset-model-malformed` | a blank or repeated name, a relation with no key pair, an aggregate or parameter type outside its vocabulary, a view with no column or an undescribed one |

`DatasetModelRegistry.register app` runs the same checks, lowers each model to `Fuaran.DB` and runs its model rules;
`ViewRegistry.register app` (or `registerOrRefuse`, which fails the composition) then checks every view's pipeline
with `Fuaran.DB`'s pipeline check against its model. A view reading a column the model does not name, joining along a
relation it does not declare, naming a parameter it does not declare, or answering columns other than the ones it
declares is refused by name.

**Shape and cost, never disclosure.** A model declares no grant, row policy or group floor. Every cell a view or a
pipeline reads is judged by the fact gate exactly as before, and withholding propagates through the result's lineage
(`evaluate_pipeline`'s rule): a view over a table the gate withholds answers withheld cells, not values. A pipeline
must pass both the model check and the gate, and neither admits what the other refuses.

**What the assistant reads.** `FactsComposeOptions.DatasetModels` (`DatasetModelsDeclaration.create resolver registry`) registers the registry and
`describe_dataset_model`, which answers from each caller's projection of each model (`ModelProjection`): a
classification is granted at the tool-result door as the deployment's policy resolver grants it, so a table whose every
metric would be withheld there is not named. The tool serves the outline, the tables with their own descriptions, the
relations and the measures with the metrics they publish. Give `evaluate_pipeline` the joins with
`PipelineProfile.withRelationCheck (DatasetModelRegistry.relationCheck resolver registry)`: a join along a declared
relation is admitted and any other is refused by name before anything is read. The join step is checked over the
table's own columns, so a key an earlier step renamed is refused rather than guessed.

**Views run as method tools.** `ViewRegistry.bindings views` gives one `MethodBinding` per view for the deployment's one
`MethodRegistry.register` call: the description is the card's meaning, the parameters its signature, the columns its
outputs, and the evaluator binds the parameters and evaluates the pipeline over the gated slice of the view's table and
the tables it joins, as `evaluate_pipeline` does. The tool is `view_<id>`, listed in the method profile, and its answer
names the view, its version, the pipeline hash and the model hash. There is no separate tool for running a view.

## The latest covered day of a drill-down

A report that names no day first asks which day is the latest its table covers. That is the
population's period coverage (`Population.PeriodFrom` and `PeriodTo` on a `FactRowPage`), and
`IFactBrowseApi.QueryCoverage` answers it alone: a `FactRowQuery` in, a `FactCoverage` out, the same
two dates the page for that query reports and the same refusal where the page is refused. Coverage is
existence-level, so it rides whatever the gate withholds of the members, on the page as here.

**What it costs.** Over a delegated table whose current head records its periods (a period index, or
the head's own period list), a read of the whole current population (no subject prefix, no day named)
is answered from the head and its index root: two blobs, at 14 days of history or at 365. It is
answered there only when the head shows every row holding a comparable value in the metric's column,
because the head's coverage is every row's and the population's is only those rows'. Every other read
(a prefix, a day named, a column some rows lack, a table stored before its rows were kept by period, a
store that is not delegated) is answered by reading the page, so its answer is the page's by
construction. The coverage-narrative decorator (`FactsComposeOptions.CoverageNarratives`) composed above
the delegated store forwards the read to it, so a host that composes both pays the same. A fault in a
blob the head read does not open (a run record, a provenance, a chunk) does
not refuse the coverage read; a fault in the head or its index root does.

**What the ranking page costs.** The page itself must read every value of the population, since a
ranking over the whole history consults the whole history: one chunk per delivered period, read once
per read. What it no longer reads for every row is what the rows were minted with. The summary needs
only each row's method, which only an imported run's provenance changes, so one listing of the kept
provenances replaces a provenance read per writer (a computed run keeps none). The ids the ranking's
tiebreak and the answered rows need are computed only for the rows ranked at or above the page's last
value, ties included, so the run records read are those rows' writers. The bound for one population
read of depth `k` over `D` delivered periods written by `R` runs is:

- chunks: `D`, and the head and index root;
- provenance: one listing, and the blob of each imported run among the writers;
- run records: the writers of the rows ranked at or above the `k`-th value, at most `R`.

A browse page judges a population of at most `PopulationQuery.MaxTopK` comparable members whole, so it
reads such a population a second time at that depth, and then every writer's record. The ranking, the
summary and the rows answered are the read over every row's id, unchanged.

## The order of a store replacement and delegate facts

`DelegateFacts` and `CoverageNarratives` decorate the `IFactStore` the composition holds when they are composed. A
`StoreImplementation` removes every earlier `IFactStore` registration, so a replacement composed after them would remove
the store they decorate: the delegate writer would keep writing the delegated tables into a store no read looks at, and
every read of a delegated table would answer nothing. The replacement therefore comes first.

- **In one record the order is the composition's.** `FactsCompose.withOptions` composes `StoreImplementation` before
  every field that decorates the store, whatever order the record is written in.
- **Across calls, a replacement after a decoration is refused.** A `withOptions` (or the PostgreSQL companion's
  `PostgresFactStoreCompose.withPostgresFactStore`, which sets `StoreImplementation`) composed after a call that declared
  `DelegateFacts` or `CoverageNarratives` raises `CompositionRefused` with
  `InvalidDeclaration("FactsComposeOptions.StoreImplementation", …)` when the composition's registrations are applied,
  naming the fields, the delegated tables and the order that works. It is refused even when a later call declares the
  same tables again, and whatever the replacement's backend.
- **Delegated tables are declared once.** A second call that declares `DelegateFacts` is refused with
  `InvalidDeclaration("FactsComposeOptions.DelegateFacts", …)`, naming both sets of tables: the composition holds one
  delegated store, which its writer, its walks and a coherence sweep all read. Put every delegated table in one list in
  one call. `CoverageNarratives` may be declared again; each declaration decorates the store before it.
- **The working order composes and reads as before.** The replacement, then the decorations:

```fsharp skip=fragment
enabledApp
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        DelegateFacts = [ "sku-sales" ]
}
```

A coherence sweep reads the delegated store (`IDelegatedFactWalks`), which in this order decorates the replacement. A
composition that declares neither field may compose its replacement before or after its other options, as before.
[`docs/migrations/1739-a-store-replaced-after-the-tables-it-delegates-is-refused.md`](../migrations/1739-a-store-replaced-after-the-tables-it-delegates-is-refused.md)
says what a host that composed the other order changes.

## What reading a stored value costs

A row image, a chunk, a block, a staged batch and the metric surface's value column hold each value in its
stored JSON shape (`FactStorageJson`), and a read decodes every value of every row it reads, whatever it
returns. A stored value is read straight from the JSON reader the serializer holds: no document is built for
it, and a row's map of values is read value by value from the reader that holds the map. A value keeps its
decimal text exactly, and what is accepted and refused is unchanged: a value whose JSON is malformed is
refused for that first, then a value that is not an object of one member, then a value its case cannot read.
What is written is unchanged, so nothing stored is rewritten.

What it buys, measured on one block a delegated store compacted (306 KB, 240 rows of 40 values; Release, in
memory, 31 interleaved runs, five runs of the pack on a machine with other builds running):

| One block | Before (median) | After (median) |
|---|---|---|
| `JsonDocument.Parse`, the structural floor | 1.0 to 1.1 ms | (the same) |
| The row maps of values alone | 8.5 to 11.2 ms | 4.5 to 5.0 ms, 1.8 to 2.2 times as fast |
| The whole block | 13.7 to 16.9 ms | 9.5 to 10.9 ms, 1.4 to 1.55 times as fast |

The rest of a block's decode is the platform's record and list converters, which read each nested member
through a document of its own, so a block's bytes are parsed once for the block, once for its rows and once
for each row before its values are reached. The timing is the test `FactStorageJsonDecodeTests` ("one block's
decode"); it prints the figures and asserts nothing about time.
