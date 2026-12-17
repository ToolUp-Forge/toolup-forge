# A covered range read of its own

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

`IFactBrowseApi` gains `QueryCoverage: FactRowQuery -> Async<Result<FactCoverage, string>>`, which
answers the periods the population of a drill-down covers without its ranking. `FactCoverage` is a new
record: `TableId`, `Metric`, `SubjectPrefix`, `PeriodFrom` and `PeriodTo`. The two dates are exactly
the `Population.PeriodFrom` and `PeriodTo` the `QueryRows` page reports for the same query, and a
query the page refuses is refused with the page's message. `FactBrowseHandler.queryCoverage` is the
server's implementation.

Over a delegated table whose head records its periods, the read costs the head and its index root
however long the table's history is. See
[the latest covered day of a drill-down](../platform/fact-tables.md#the-latest-covered-day-of-a-drill-down).

## Why it is breaking

`IFactBrowseApi` is a record of functions, so every value of it names every field. Code that builds
an `IFactBrowseApi` (a fake in a test, a proxy, a decorator) no longer compiles until it sets
`QueryCoverage`. Code that only calls the API is unaffected.

## How to adopt

- **A value of `IFactBrowseApi` you build** sets the new field. A fake that is never called sets it
  to the same failing function as its other members; a decorator forwards it.
- **A report that finds its latest covered day** by reading a ranking page and taking
  `Population.PeriodTo` may call `QueryCoverage` with the same `FactRowQuery` instead. The answer is
  the same; only the cost moves.
