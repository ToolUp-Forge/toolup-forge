# Phase 1224 — forecasts kept as facts, and forecast accuracy as a query

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A declared forecast's `fcst:` reference is fitted again whenever it is cited and names no
fact, so nothing kept a forecast to check it against what happened. A deployment may now opt in: with
`FactsComposeOptions.ForecastFacts = true`, the `forecast` tool takes `assert: true` and keeps the forecast as
`Computed` facts of the series' own metric, one per period ahead. Each is a forecast because its period lies
beyond its as-of, and once the actual lands, `ForecastAccuracy.query` pairs the two and states the error by the
declaration's measure.

**What breaks.** `FactsComposeOptions` is a record and gains a field, `ForecastFacts: bool`. A consumer that
builds the record from `FactsComposeOptions.defaults` with `with` (the documented form) changes nothing. One
that writes the whole record as a literal adds the field:

```fsharp skip=fragment
{
    // …every field you already set…
    ForecastFacts = false
}
```

Nothing else changes for a deployment that does not opt in: the `forecast` tool takes no `assert`, declares a
read only, and keeps nothing. A series read also skips any fact whose method is a kept forecast's, which no
store holds until a deployment opts in.

The full description is in [`docs/platform/facts.md`](../platform/facts.md) under "A forecast kept as a fact,
and how accurate it was".

## Opting in

```fsharp skip=fragment
app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        NarrativeForecasts = Some forecasts
        ForecastFacts = true
}
```

`ForecastFacts` without `NarrativeForecasts` in the same record is refused by `FactsCompose.withOptions`, naming
`FactsComposeOptions.ForecastFacts`. A grounded run that is handed its tools directly takes
`ForecastFacts.tools forecasts` in place of `NarrativeForecasts.tools forecasts`.

## What a kept forecast is

| Part | Holds |
|---|---|
| Subject, metric | the series' own, so the actual is a competing fact of another method |
| Period | the period ahead, in the declaration's grain |
| Method | `Computed("toolup.facts.forecast", "<name>@<version>", "asOf=<as-of>;history=<from>..<to>")` |
| Value | the stated point, in the metric's own units |
| Evidence | every history fact as `fact:<id>`, and the `fcst:` reference as the result |
| Confidence | a stated interval: the level, and `interval:<lower>..<upper>` in the metric's units |

A period ahead that has already ended is refused: it would not be a forecast once asserted. A forecast made from
another as-of is another lineage, so earlier forecasts stay beside later ones. Other readers of the metric see a
kept forecast as a competing method; declare the metric's `CanonicalMethod` to keep method-less reads on the
actuals.

## Asking how accurate a forecast was

```fsharp skip=fragment
ForecastAccuracy.query forecasts store gate scope principal FactToolResult {
    Forecast = "weekly-trend"
    Series = { Metric = "revenue"; Subject = { Hierarchy = "brand"; Path = [ "acme" ] } }
    AsOfFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    AsOfTo = DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)
    ActualMethod = None // the store's selection; name one where actuals compete
}
```

Each pair's `Actual` is `Landed` (with the error and, where an interval was kept, whether the actual fell inside
it), `Awaiting` (never interpolated), `Withheld`, `ForecastWithheld`, `Contested`, `NotANumber` or `ZeroActual`
(MAPE). A revised actual supersedes, and the accuracy follows the head.
