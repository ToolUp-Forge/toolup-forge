# Migration — Phase 1801: a series read answers several columns in one read

> **Valid as of SDK 0.56.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in source. `IFactBrowseApi` gains a member, `QuerySeriesColumns`, so a hand-built
literal of the record (a test fake, a stub client) no longer compiles until it names it. Added:
`FactSeriesColumnsQuery`, `FactSeriesColumn`, `FactBrowseApi.MaxSeriesColumns`,
`FactBrowseApi.seriesColumnsRefusal`, `PresentationRequest.toColumnQueries` and
`BlockSeriesResolver.resolveColumns`. `QuerySeries`, its request, its answer and every other member are
unchanged, on the wire as well.

## What you must do

Only if you build an `IFactBrowseApi` yourself, add the member:

```diff
     QuerySeries = fun _ -> async { return Error "not in this fake" }
+    QuerySeriesColumns = fun _ -> async { return Error "not in this fake" }
```

A deployment that composes fact browse (`FactsCompose.withFactBrowse`) serves the new route,
`/api/_facts/browse/QuerySeriesColumns`, under the same `scope` claim as its siblings, with nothing to
register. Deploy the server before a client that calls it: an older server has no such route.

## What you may do

Read the columns of one view, or of one table, together where you now read them one by one:

```diff
-    let! units = api.QuerySeries { query with Metric = "units" }
-    let! revenue = api.QuerySeries { query with Metric = "revenue" }
+    let! columns = api.QuerySeriesColumns(FactSeriesColumnsQuery.ofSingle [ "units"; "revenue" ] query)
```

The outer `Error` is a refusal of the request. Each `FactSeriesColumn` in the `Ok` carries its own
`Series: Result<FactSeries, string>`, which is what `QuerySeries` answers for that column alone, its
withheld points included. The gate decides each fact as it does for the single read. A fact that several
columns read in one joint read is judged and audited once for that read, so an audit reader sees one row
where the single reads would have written one each. A view's column refused after the joint read was
judged, over the point cap or the result cap, is judged and audited again by its own read.

- At most `FactBrowseApi.MaxSeriesColumns` (10) columns in a read, each named once.
- At a coarser period grain, a column that does not add up is refused and the others are served.
- The server reads the columns together where that is shown to answer each as its own read does, and
  otherwise one at a time, at the cost of the single reads, and of the joint read as well where that was
  made first and set aside. It reads them alone when the disclosure gate
  composes a declassification budget, or is not the platform's own gate; when a view's columns do not share
  the same rows and period labels; when the one read is refused before the gate, as when it passes the
  server's input ceiling; when no one plan of the view serves them all; and, for the one column concerned,
  when a metric it reads does not add up at the grain, or its result is refused over the point cap or the
  result cap.

`PresentationRequest.toQueries` still answers one query for each metric. If you run a presentation
request's reads yourself, `toColumnQueries` gives them together; hand the builders one `SeriesAnswer`
for each metric of each read, in order.

**Verify.** With fact browse composed, call `QuerySeriesColumns` for two metric columns of a refreshed
table and compare each series with `QuerySeries` for that column: they are equal.

The behaviour in full is in `docs/platform/facts.md`, "Several columns in one read".
