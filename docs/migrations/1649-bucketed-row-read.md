# Migration — Phase 1649: a coarse-grain read of a PostgreSQL-backed table is summed in the database

**Status:** additive. No signature moves and nothing must change before taking the release. Added:
the store seam `IFactBucketRowRead` with its records `FactBucketGrouping`, `FactBucketRow` and
`FactBucketContributor` and the module `FactBucketGrouping` (`none`, `sums`), all in
`ToolUp.Facts.Server`; `PostgresFactStore` implements the seam. A store that does not implement it
reads exactly as before.

## What changes

A series or a view's input read at a coarser period grain (`FactPeriodGrain.IsoWeek`,
`FactPeriodGrain.CalendarMonth`) used to read every daily head of the range from the store, decode
it, judge it at the disclosure gate and sum it into its bucket in the engine. Against PostgreSQL it
now asks the store for the buckets:

```fsharp
type IFactBucketRowRead =
    abstract QueryBucketRows:
        scope: ResolvedScope * query: FactQuery * metrics: MetricRef list * grouping: FactBucketGrouping ->
            Async<(MetricRef * FactBucketRow list) list option>
```

The store groups the same visible heads the row read (`IFactSliceRowRead.QuerySliceRows`) would
return by metric, by subject and by the bucket each head's period starts in, and sums each group
exactly in `numeric`. It decodes no stored fact. Each bucket row carries its subject, its bounds and
label, its exact sum (`None` when a head holds no number), the oldest head's `AsOf`, and its
**contributors**: the id and classification of every head summed into it.

What a reader sees is unchanged: the same points, values, withheld marks, policies, counts and audit
rows, from every store. What changes is where the sum is made, and what the server holds while it
makes it: buckets, not every daily head.

## The rule the seam keeps, and the mechanism

The disclosure gate is the rule: a bucket holding a head the gate withholds is withheld whole,
under that head's policy, and the gate writes its audit rows per head. `FactDisclosureGate` does not
change. Two ways of keeping the rule while summing in the database were weighed:

1. **Every contributor's id and classification with each bucket (chosen).** The browse passes the
   gate exactly the ids and held rows (`IHeldFactRowDisclosureGate.CheckHeldRows`) the engine path
   passes it, built from the same columns the row read projects. The verdicts and the audit rows are
   therefore the engine path's by construction, under every gate configuration.
2. **Group by classification as well, and send only the distinct classifications.** This is not
   enough. The gate's verdict is per fact and depends on configuration the caller cannot see: a
   purpose claim the surface does not serve, and a taint inherited from a licensed input, both
   withhold a head classified `Surfaceable`, and the gate writes a `FactDisclosureDenied` row per
   head it denies. A bucket of distinct classifications gives the gate neither the ids those
   decisions key off nor the rows it would audit.

So the contributors travel with each bucket. They are ids and classification strings, not decoded
facts; a bucketed read still decodes nothing.

How the rule is met under each gate configuration the comparison test runs:

| Gate configuration | Why the bucketed path decides as the engine path does |
|---|---|
| Base (`FactDisclosureGate.create`) | A `Restricted` policy the gate does not know and an `Internal` head are judged on their classification, which each contributor carries. |
| Viewer-aware (`WithViewerAwareness`), a member and an admin | The viewer is resolved from the scope and the ambient viewer, as before; the per-head policy comes from the contributor's classification. |
| Purpose (`createConfigured` with a taxonomy), a claim served and a claim refused | A refused claim denies every head by id; the contributors are every id. |
| Taint (`createWithTaint`) | Inheritance is read from the scope's taint index by fact id; the contributors are every id. |
| Budget (`createConfiguredWithBudgets`) | A budget charges a declassifying operation; the browse asks none, so the gate decides as under its taint configuration, by id. |

The browse uses the bucketed read only when the gate also judges rows
(`IHeldFactRowDisclosureGate`); a gate that does not falls back to the engine path, which reads the
heads and hands the gate the facts.

## When the store declines

`None` is "this store cannot answer every one of these reads exactly", and the browse then reads
the heads and sums them in the engine, as before. `PostgresFactStore` declines:

- a head whose period straddles a bucket boundary, and two heads of one subject whose periods overlap
  within a bucket, which the engine path refuses by name, so the refusal is unchanged;
- a head whose row was written before the classification column (a null `disclosure`);
- a bucket whose sum a `decimal` cannot hold without rounding;
- a grouping that sums the heads of a metric its registry does not declare additive
  (`RollUp = Some(Additive _)`);
- a grain it does not know, a query shape its row read does not answer (no method, a subject filter,
  superseded heads), and any fault met while reading.

Everything the engine path refused before is refused the same: a metric not declared additive is
refused by name before anything is read, and a range off the bucket boundaries is refused by
`FactPeriodGrain.check` before the store is asked.

The blob store, the delegated store and any decorator that does not say it offers the seam read as
before.

## The subject level

`FactBucketGrouping.SubjectDepth` groups to a coarser subject level: each head's path truncated to
that many members. A grouping that sums anything (a coarser grain, or a subject level) is answered
only for metrics declared additive; at the defaults (`FactBucketGrouping.none`: `Native`, no depth)
each head is its own bucket, and the read equals the ungrouped row read. The browse does not yet ask
for a subject level; the seam carries it so a roll-up by brand or region can be summed where the
data is.

## The ceiling

`FactBrowseHandler.MaxViewInputCells` (1,000,000) bounds what the server holds for one table's read.
On the engine path that is every head read; on the bucketed path it is the buckets the store
returned. A weekly view of two metrics over a year of daily heads for 14 brands of 96 skus (978,432
heads, 139,776 buckets) is therefore under the ceiling on either path, and a read whose daily heads
pass the ceiling while its buckets do not is now served from PostgreSQL where the engine path
refuses it. The contributors of each bucket are held for the gate as well, one id and one
classification string per head summed, and the ceiling does not count them: they are what the
gate is asked about, which is the same set of ids the engine path asks about, without the decoded
facts.

## What it costs

Measured against PostgreSQL 17 in a container on the same machine, the same data read through both
paths, the input written outside the timed section, two warm-up reads, then the median of five:

978,432 daily heads (14 brands of 96 skus, two additive metrics, 364 days), each read at ISO-week
grain over 52 weeks.

| Read | Path | Rows the store returned | Median | Allocated |
|---|---|---|---|---|
| A weekly series of one metric, one brand | engine | 34,944 heads | 2,013.9 ms | 296.4 MB |
| | bucketed | 4,992 buckets (34,944 contributors) | 559.8 ms | 172.1 MB |
| A weekly view-input read of both metrics, every sku | engine | 978,432 heads | 28,990.8 ms | 10,664.6 MB |
| | bucketed | 139,776 buckets (978,432 contributors) | 14,763.3 ms | 6,778.4 MB |

The two paths were measured in one run, against a database shared with other work, so the absolute
times move between runs: the same engine-path reads measured before the change, alone, took a median
712.7 ms (294.8 MB) and 19,223.6 ms (10,618.7 MB). The allocation is the stable figure. What remains
on the bucketed path is the gate: it judges every contributor, as it judges every head on the engine
path, and that judgement is what keeps the verdicts and the audit rows the engine's. Neither path
decodes a stored fact; the engine path already read rows (`IFactSliceRowRead`).

## What a consumer does

Nothing, to keep the behaviour. A custom `IFactStore` over a database can implement
`IFactBucketRowRead` to have its coarse-grain reads summed where its data is; it must return every
contributor of every bucket and decline wherever its answer could differ from summing the heads its
row read returns.

## Phase 1650 — A delegated table summed in one pass

**Status:** additive. No signature moves. `DelegatedFactStore` now implements `IFactBucketRowRead`, so
the sentence above saying the delegated store reads as before no longer holds for it: a coarse-grain
read of a delegated table is summed by the decorator, and a read of any other table is the inner
store's own bucketed read (declined over an inner store that offers none).

**The mechanism is this page's.** The decorator reads the rows the row read would keep, once for every
metric of the table the read names, and places each cell in its bucket as it meets it. Every bucket
carries its contributors: the id and classification of the row the row read returns for that cell, so
the gate is handed exactly what the engine path hands it, and the answers, withheld buckets, policies
and audit rows are the engine path's under each gate configuration in the table above. No fact is made
and nothing is asserted into the inner store.

**The subject level is grouped in the one pass.** A grouping that names a `SubjectDepth` truncates each
cell's path as the cell is placed, at the table's own period and at a coarser grain, under the same
additivity rule as the PostgreSQL store. It is not declined: the grouping costs one key per cell, and
the overlap check still runs per original subject, so two sibling skus' days in one brand bucket are a
sum and not an overlap.

**When it declines**, the browse sums the row read's heads as before: a grain not offered; a grouping
that sums a metric the registry does not declare additive; a cell straddling its bucket's end; two
cells of one subject overlapping in a bucket; cells with different labels in one bucket at the table's
own period; a sum a `decimal` would round (the sum of absolute values at the largest scale past the
mantissa, as the PostgreSQL store decides it); a query shape its row read declines; and a fault met
while reading.

**What it costs.** A table of 100 shops (ten regions) over 156 ISO weeks from Monday 1 January 2024,
two columns, 109,200 rows, written in one run and compacted; the decorator over the PostgreSQL store;
a weekly series of one metric, the input written outside the timed section, two warm-up reads, then
the median of five. "Table reads" are blobs read under the table's layout by a fresh decorator; "rows"
are what the store returned to the browse.

| Read | Path | Table reads | Rows returned | Median | Allocated |
|---|---|---|---|---|---|
| One shop | before (engine) | 20 | 1,092 heads | 10.2 ms | 12.3 MB |
| | after, engine | 20 | 1,092 heads | 12.3 ms | 12.3 MB |
| | after, bucketed | 20 | 156 buckets (1,092 contributors) | 10.0 ms | 11.2 MB |
| One region | before (engine) | 142 | 10,920 heads | 1,016.4 ms | 653.3 MB |
| | after, engine | 142 | 10,920 heads | 1,067.2 ms | 651.8 MB |
| | after, bucketed | 142 | 1,560 buckets (10,920 contributors) | 1,031.1 ms | 639.6 MB |
| The whole table (a view's input read) | before (engine) | 142 | 109,200 heads | 2,307.3 ms | 1,850.3 MB |
| | after, engine | 142 | 109,200 heads | 2,480.3 ms | 1,852.2 MB |
| | after, bucketed | 142 | 15,600 buckets (109,200 contributors) | 2,118.9 ms | 1,713.6 MB |

The rows the browse holds fall sevenfold, and with them what it groups and sums; the read itself
costs about what it did, and the reason is measured beside it. The store's own read of the whole table
alone, before the browse sees it, takes a median 1,319.5 ms and 919.7 MB as rows and 1,282.0 ms and
992.8 MB as buckets; of one region, 993.6 ms and 585.6 MB as rows. Two costs dominate, and neither is
the sum's: a branch above the table's level reads every row of the table (a region reads what the
whole table reads, 142 blobs, before it keeps a tenth of them), and each cell's content address is
computed, on both paths, because the contributor carries the id the gate judges and audits. The times
are against a database shared with other work and move between runs; the table reads and the rows
returned are the stable figures.

## Phase 1658 — a view's leading roll-up is answered by the store

### What changes

A view-sourced series whose view's pipeline begins by rolling its table up is answered from the
store's groups rather than its heads. The roll-up is any filters on the columns it keeps, then one
`groupBy` whose keys are the table's leading subject levels and the period (and, at a coarser grain,
its label), every aggregate a `sum` of a metric the view reads; `PipelineTool.leadingRollUp` decides
it, purely, and says why a pipeline has none. A store that offers the new optional seam
`IFactBucketClassRead` answers it with `QueryBucketClasses`: per metric, each group's exact sum, its
heads, how many of them hold a number, the least subject among them and its oldest `AsOf`, and one
row per classification of the heads summed (the classification, its least fact id, its count).
`PostgresFactStore` implements it in one statement, `GROUPING SETS` over the buckets and over the
metric and classification. No existing type gains a member or a field: the seam is a new interface
beside `IFactBucketRowRead`, with three new records.

### The representative argument

The gate decides a verdict from a fact's classification, the surface and the reader, except where it
reads the fact itself: a taint walk (by fact id, through the index of what a figure was derived
from), a declassification budget (which charges only the crossings a taint walk finds), and an
access row a policy with a contributing party owes per figure. So the browse asks the gate about one
fact per classification, the least id, at the browse surface (`FactDisclosureGate.Read`, which also
reports the taint outcome and the contributing parties), and serves the store's groups only when:

- every classification is admitted (a withheld one withholds the groups it is summed into, which
  needs the heads to say which);
- the gate's taint configuration is inert, so no figure can be tainted and no budget charges; and
- no admitted classification carries a contributing party, so no access row is owed per figure.

Under those conditions every head of a classification receives the representative's verdict, so the
answer is the one judging every head would give. Each group goes through the view's pipeline
unchanged, as one cell under its least subject, so the pipeline's own `groupBy` sums the same exact
partial sums in the same first-appearance order the heads would give. A group whose heads all hold a
number carries its sum; one where none does carries no number; a partly-numbered group is a number
at the table's own grain and, at a coarser grain to a subject level, is refused as the head path
refuses it.

### When the heads are read instead

The view reads its heads exactly as before when its pipeline has no leading roll-up, the view reads
a ranking, the store does not offer the seam or declines (a head with no classification column, a
subject the store and .NET would order differently), the gate is not the platform's, or any of the
three conditions fails. A representative the gate denied is audited once and is not judged again on
the head path, so every head is judged and audited once either way. A refusal of the head path past
`MaxViewInputCells` ends with why the store's result was not used, for example
`It reads rows, not the store's grouped result, because a figure of metric 'units' it sums is withheld under 'unregistered'.`
A store without the seam gives the refusal text unchanged. A plain table series, a coarse-grain read
that is not a view's leading roll-up, a `view:` citation re-check and the `view_<id>` tools read as
before.

Two consequences of that choice are deliberate:

- **A denied representative is audited before a ceiling refusal.** When the gate denies a probed
  representative and the head read is then refused past the ceiling, the representatives' audit rows
  exist, where the browse before this change refused before judging anything and wrote none.
- **A composed budget is covered by the taint condition, not checked on its own.** A
  declassification budget charges only the crossings a taint walk finds, and the store's result is
  never used where the taint configuration can taint. The handler cannot see whether a budget is
  composed without a change to the disclosure gate or to a public signature, so it does not ask. The
  live fallback test "a composed budget" pins it: the head read's answer and audit rows, and a refusal
  naming the taint configuration.

### The ceiling

On the store's path `MaxViewInputCells` counts the groups and the classifications returned, and the
server holds nothing per head. Where groups and classes are themselves over the ceiling the head
path answers, and refuses as it always did. The contributor ids the 1649 bucketed path holds (one
per head, not counted by the ceiling) remain on that path, which a coarse-grain read that is not a
view's leading roll-up still takes; bounding them would refuse reads that path serves today.

### What it costs

Measured against PostgreSQL 17 in a container on the same machine: a daily brand-totals view (12
brands of 200 or 300 skus, one additive metric, 364 days, a point per brand and day), the input written
outside the timed section, two warm-up reads, then the median of five.

| Heads | Path | What the read held | Facts decoded | Median | Allocated |
|---|---|---|---|---|---|
| 873,600 (200 skus) | heads, before the change | 873,600 heads | 0 | 36,354.6 ms | 23,849.9 MB |
| | heads, after (the same path, re-measured) | 873,600 heads | 0 | 43,345.3 ms | 23,791.2 MB |
| | store's groups | 4,368 groups and 1 class | 1 | 2,617.2 ms | 114.5 MB |
| 1,310,400 (300 skus) | heads | refused: over the ceiling | | | |
| | store's groups | 4,368 groups and 1 class | 1 | 5,794.8 ms | 114.6 MB |

The head path's two figures were measured in separate runs against a database shared with other
work, so its time moves between runs; its allocation is the stable figure. The store's path holds
the same 4,369 rows at either size: what grows with the heads is the database's own grouping. With
one figure of the 1,310,400 under a policy the gate does not know, the read is the head path's and
is refused past the ceiling, naming the withheld policy as why the store's result was not used.

### What a consumer does

Nothing, to keep the behaviour. A custom store over a database can implement `IFactBucketClassRead`;
it must count every head it sums, name each classification's least fact id by ordinal order, and
decline wherever its sums or its least subject could differ from what summing the heads its row read
returns would give.
