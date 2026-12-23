# A grounded narrative cites a figure read through a declared view

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Server, next release. Additive: new types and functions only; no record gains a field and
no union gains a case. A deployment that does not compose the new reference kind is unchanged.

**Affected:** a deployment that declares views, draws them as series (`ViewRegistry.withSeries`) and wants a published
narrative to state one of those figures. A consumer whose narrative prompts name tables today changes nothing: a
figure read from a table is still cited by its fact id. Only a figure the narrative takes from a view's series is cited
by the new reference, and requesting a narrative's table or chart over a view is not part of this change.

## What changes

A view-sourced series point carries no fact id, so until now a narrative could not cite it: a `view:` reference was
refused as an unregistered kind, and the figure uncited was refused as a metric with no reference.

1. **The reference.** `ViewRegistry.citationOf series source point` mints the reference for a point a page drew through
   `QuerySeries` with `FactSeriesQuery.View`:
   `view:<view>@<version>/<column>/<read subject>/<read from>/<read to>/<subject>/<from>/<to>[/<name>=<type>:<value>]…`,
   each segment escaped and the arguments ordered by name. It refuses a withheld point, a point with no number and a
   series not drawn from that view.
2. **The kind.** `ViewRegistry.withCitations views` registers an `ICitableReferenceKind` named `view` (an
   `IViewCitationKind`), which the composed narrative gate already takes from the container. `ViewRegistry.citations
   views deps` builds the same kind by hand.
3. **The gate.** `FactNarrativeGroundingGate` admits a `view:` reference by derivation: it reads the view again for the
   narrative's reader, every slice judged at the narrative's surface, finds the cited point and compares the stated
   figure with it. A point the reader may not see is `UndisclosableReference`; a view whose version moved is
   `SupersededReference`; a malformed reference, an undeclared view, arguments the view does not take, a refused read
   or a missing point is `UnresolvedReference`, with the named refusal (`ViewCitationRefusal`,
   `ViewCitation.describe`) on the kind's `Recheck`.
4. **The certificate.** `CertifyWith` seals a `view` admission (`ViewCitation.admission`): the view and its version,
   its pipeline and model hashes, the column, the arguments, the read, the point, its rendering and the facts behind
   it. Those facts join the cited fact ids, so the provenance chain reaches them. Over a view that keeps each result row
   one point's own (filters, sorts, projections, copies and groupings by subject and period), the inputs are the
   point's own facts; over one that combines rows (a join, a ranking), they are every fact the read read, a superset.

## Adopting it

```fsharp skip=fragment
let models, views = ViewRegistry.registerOrRefuse app

app
|> FactsCompose.withDatasetModels resolver models
|> ViewRegistry.withSeries views
|> ViewRegistry.withCitations views
```

A narrative producer that holds the page's series cites a point by its reference:

```fsharp skip=fragment
match ViewRegistry.citationOf series source point with
| Ok reference -> InlineSpan.Metric("revenue", Option.get point.Rendering, Some reference)
| Error reason -> failwith reason
```

## Verifying

`dotnet run --project src/ToolUp.Platform.Tests -- --filter-test-list "A grounded narrative cites a figure read through a declared view"`:
a cited figure admitted and a misstated one refused, the point traced to its one fact, each refusal by name, the
certificate sealed and verified, and the composition.

## Rolling back

Drop `ViewRegistry.withCitations`. A narrative that still cites `view:` references is then refused as citing an
unregistered kind.
