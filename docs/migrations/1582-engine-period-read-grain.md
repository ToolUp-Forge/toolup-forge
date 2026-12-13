# Migration — Phase 1582: a series reads at a coarser period grain, summed before a view divides

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in source. `FactSeriesQuery` gains a last field, `Grain: string option`, and
`FactSeries` gains a last field, `Grain: string`, so a full record literal of either no longer
compiles. Added: the module `FactPeriodGrain` (`Native`, `IsoWeek`, `CalendarMonth`, `all`,
`ofRequest`, `bucketOf`, `label`, `check`). On the wire nothing breaks: a request with no `Grain`
member decodes as `None` and reads the table's own periods, and a table-sourced series read that
way answers exactly as before, apart from the new `"grain": "native"` member of the answer.

## What changes

A series may ask for a coarser period grain than its table's own: `Grain = Some FactPeriodGrain.IsoWeek`
(Monday to Monday, labelled `2026-W41`) or `Some FactPeriodGrain.CalendarMonth` (the first of the month
to the first of the next, labelled `2026-10`). The engine sums each subject's heads into those buckets
before anything else reads them:

- **A table series** answers one point per subject per bucket, its value the sum of the bucket's
  heads. The cap (`MaxPoints`) counts buckets.
- **A view-sourced series** sums each table the view reads into the buckets first, then evaluates the
  view once over the bucketed rows. A view that divides two sums (an average unit value, revenue over
  orders) therefore divides the weekly totals, which is not the mean of the daily ratios. Summing a
  view's daily ratios after the fact is the wrong number, and nothing here does it.

Only a metric whose registry declaration says it adds up is summed: `MetricDefinition.RollUp =
Some(Additive _)`, served on the series as `RollUp = "additive"`. A metric declared non-additive (a
stock level, a price, a rate), one with no declaration and one the registry does not hold are each
refused by name, naming the metric and the reason, for a table series and for any view that reads
it. Nothing is ever averaged, or taken as the first, last, least or greatest, in its place: the
registry declares no such rule, so the engine offers none.

What else a bucketed series is:

- **Whole buckets only.** The range must start and end on bucket boundaries; a range that does not is
  refused, naming the aligned range to ask for. A head whose own period straddles a bucket boundary
  (a Wednesday-to-Wednesday week read by ISO week, a week read by month) is refused, as are two heads
  of one bucket whose periods overlap.
- **The gate judges every head.** A bucket holding a head the gate withholds is withheld whole, under
  that head's policy, and counted once; its sum is never served. A view column whose lineage reads a
  withheld bucket is withheld as before.
- **No fact id.** A bucket is a derived figure: its point carries `FactId = ""`, its `AsOf` is its
  oldest head's, and it is stale when that head is.
- **Not citable.** `ViewRegistry.citationOf` refuses a point of a series read at a coarser grain;
  cite the series at its table's own periods.
- **Only `QuerySeries` answers it.** `FactBrowseSlice.coversSeries` is false for a coarser grain and
  `FactBrowseSlice.series` refuses one, as does `ViewRegistry.series`, which reads through the browser
  slice. A view reader that offers the server-internal read (`ViewRegistry.withSeries`) answers it.
- **Bounded on the server.** The heads summed for one table are bounded by
  `FactBrowseHandler.MaxViewInputCells` (1,000,000).

The store is read as before, then summed in the engine: the same answer from the blob store, from
PostgreSQL and from a delegated table.

## The design, in four decisions

1. **The grain's shape.** `FactPeriodGrain` is a set of named string values on an optional field,
   the shape `FactRollUp` already has: `None`, or the field absent on the wire, is `Native`, so an
   older client's request is unchanged, and a grain the server does not offer is refused by name,
   listing those it does. Adding a grain later adds a value, not a union case, so it breaks no
   consumer's match. Adding the field itself is breaking in F# source (a full record literal), and
   is recorded as such.
2. **How a column crosses periods.** Summed, when its declaration says it adds up, and otherwise
   refused by name. The registry declares nothing about extremes, so no column is read as a minimum
   or maximum over a bucket; that waits for a declaration that says so. The declaration read is the
   one the series already serves as `RollUp`, read in one place in the handler, so a later
   declaration of how a metric aggregates over time changes that one place.
3. **A withheld day.** The gate judges every head, then a bucket holding a withheld head is
   withheld whole under that head's policy (the first by name when several are withheld), and
   counted once. Nothing of its sum is served, and a view reading it withholds as it does for a
   withheld cell.
4. **Partial buckets.** None are served. A range must start and end on bucket boundaries, and one
   that does not is refused with the aligned range to ask for instead; a head whose own period
   straddles a boundary is refused rather than split or assigned.

## What to do

- **A full record literal of `FactSeriesQuery`.** Add `Grain = None`. The request reads exactly as
  before.
- **A full record literal of `FactSeries`** (a test fixture, a stub reader). Add
  `Grain = FactPeriodGrain.Native`.
- **A chart or answer that wants weekly or monthly figures.** Ask for them at the grain rather than
  summing the daily points yourself, so a view divides the totals and a withheld day withholds its
  week:

```fsharp skip=fragment
let weekly = {
    daily with
        PeriodFrom = DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc)
        PeriodTo = DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc)
        Grain = Some FactPeriodGrain.IsoWeek
}
```

- **A metric that should be summable but is refused.** Declare it additive in its registration
  (`RollUp = Some(Additive tolerance)`). Declare it only if its values genuinely add up over periods:
  a stock or a price must stay non-additive.
