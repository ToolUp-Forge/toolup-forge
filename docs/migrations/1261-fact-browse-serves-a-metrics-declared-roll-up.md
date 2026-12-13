# The fact browse serves a metric's declared roll-up

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Shared and ToolUp.Facts.Server, the next release. The class is breaking: two shared
records gain a field, so a full record literal of either no longer compiles until it names the field.

**Affected:** a client of the fact browse (`IFactBrowseApi`) that totals a series or a slice column, and any code
that builds a `FactSeries` or a `FactSliceMetric` as a full record literal (test fixtures, a view that draws its
own series).

## What changed

`FactSeries` and `FactSliceMetric` carry `RollUp: string` beside `DisplayFormat`: what the metric's registry
declaration says of a parent's value against its children's, spelled as the fact definition wire spells it.

| `RollUp` | The registry declares | A client |
|---|---|---|
| `FactRollUp.Additive` (`"additive"`) | `RollUp.Additive` | may total the values |
| `FactRollUp.NonAdditive` (`"nonAdditive"`) | `RollUp.NonAdditive` (a ratio, an average, a share) | must not total them |
| `FactRollUp.Undeclared` (`""`) | nothing | implies no total |

`FactRollUp.isAdditive` answers the one question a client asks. A kind travels as a string, so a client one
release behind reads an unfamiliar kind as not additive rather than failing to decode the page.

A series drawn from a registered view (`FactSeriesQuery.View`) carries `FactRollUp.Undeclared`: its column is the
view's figure, which the view's pipeline may have averaged or divided, so the table metric's declaration does not
follow it. A series a client derives from a held slice (`FactBrowseSlice.series`) carries the slice column's
roll-up, so it reads as the server's series does.

## Adopting it

A client that keeps its own list of the metrics it may total drops the list and asks the wire:

```fsharp skip=fragment
let total (series: FactSeries) : decimal option =
    if FactRollUp.isAdditive series.RollUp then
        series.Points |> List.choose _.Value |> List.sum |> Some
    else
        None
```

Declare the roll-up where the metric is registered (`MetricDefinition.RollUp`); a metric missing a declaration
reads as `Undeclared` and is not totalled, so a page loses a total rather than printing a wrong one.

A full record literal of `FactSeries` or `FactSliceMetric` adds the field. A fixture that has no declaration to
state writes `RollUp = FactRollUp.Undeclared`.
