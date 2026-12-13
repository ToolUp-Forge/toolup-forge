# A presentation request names a view

> **Valid as of SDK 0.50.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Presentation, ToolUp.Facts.Presentation.Server, ToolUp.Facts.Server (next release).
Breaking only for a full-literal construction of `PresentationRequest`, which gains one field. The wire is additive: a
request with no `view` member is written and read byte for byte as before, so a stored page's request hash does not
move.

**Affected:** code that builds a `PresentationRequest` in full (tests, mostly); a deployment that registers views
(`ViewRegistry.withSeries`) and wants a chart, a table, a stored page or a grounded narrative to draw one.

## The one-line fix

A full `PresentationRequest` literal adds the field:

```fsharp skip=fragment
let request: PresentationRequest = {
    Kind = PresentationKind.Trend
    TableId = "daily-trade"
    Metrics = [ "revenue" ]
    SubjectPrefix = []
    SubjectLevel = None
    Period = PresentationPeriod.Ending(day, 3)
    CompareTo = None
    Title = None
    Annotations = []
    View = None                             // reads the table, as before
}
```

## What changes

1. **ToolUp.Facts.Presentation:** `PresentationRequest.View: FactSeriesViewSource option`, written last on the wire as
   `"view": {"id": ..., "arguments": {...}}`; `toQueries` names it on every read. `PresentationNarrative.drawCiting` and
   `projectCiting` cite each cell over a view by the reference a citation function mints; `draw` and `project` refuse
   a view request by name. A view's point adds no fact id to `BlockProvenance.FactIds`; the block carries the view
   identity, which `Presentation.viewOf` reads.
2. **ToolUp.Facts.Server:** `ViewRegistry.IFactViewReads` (the tables a view reads, checked before any read), which
   `seriesReader` answers, and `ViewRegistry.tablesRead`. `ViewRegistry.citations` also answers
   `IScopedCitableReferenceKind`, so the chat answer gate re-reads a `view:` reference for the turn's principal.
3. **ToolUp.Facts.Presentation.Server:** `render_chart`, `render_table` and the layout tools' request schema take
   `view`; a view-sourced render returns its points' `view:` references in its text (`RenderTools.viewReferences`);
   `RenderTools.viewTables` and `PageReadSet.withViews` check a view and the tables it reads.

## Adopting it

Compose the view reader (`ViewRegistry.withSeries views`) and, for the answer gate, the citation kind
(`ViewRegistry.withCitations`). A request then names the view, its table the view's own and its metric a view column:

```fsharp skip=fragment
let request = {
    trend with
        Metrics = [ "net" ]
        SubjectLevel = None                 // a view decides its own rows
        View = Some { ViewId = "trade_net"; Arguments = Map.ofList [ "min", FactViewArgument.Integer 0 ] }
}
```

A narrative over it draws with `PresentationNarrative.drawCiting ViewRegistry.citationOf request series`.
