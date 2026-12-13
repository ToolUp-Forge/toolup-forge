# Phase 1222 — the assistant forecasts with an approved, Compute-native model

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** The model registry, model lines and the Compute fit provider had no door the assistant could reach.
A deployment may now allowlist model lines, and the assistant gains `forecast_with_model`: it names an allowed line, a
series and a horizon, passes no numbers, and the server resolves the line to its current artifact, reads the model's
inputs as facts and scores them with `Predict` over the stored coefficients. The grounding gate scores every
model-backed `fcst:` reference again through the same function, and admits it only when its bytes equal the tool's.

**What breaks.**

- **`FactsComposeOptions` gains a field**, `ModelForecasts: ModelForecastsDeclaration option`. A root built from
  `FactsComposeOptions.defaults` with `with` changes nothing; one that writes the whole record adds
  `ModelForecasts = None`.
- **`ForecastMethod` gains a case**, `ModelLine`. A match over the union adds it. `NarrativeForecasts.declare` refuses
  a declaration of that method: a model line is allowlisted, never declared.
- **`FactNarrativeGroundingGate`'s primary constructor takes the bound model lines last**
  (`BoundModelForecasts option`). The six-, seven- and eight-argument constructors remain, and pass none.
- **`forecast` declares read-and-compute** (`ReadFacts` and `ComputeFacts`); with `ForecastFacts`, its write beside
  them. A tool policy whose ceiling admits `ReadFacts` alone now refuses it: add `ComputeFacts`.

Nothing else changes for a deployment that allowlists no line: no tool, and a `fcst:` reference is read as a declared
forecast's, exactly as before.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md) under
"Forecasts from an approved model".

## Declaring the allowlist

```fsharp skip=fragment
let demand: ModelForecastLine = {
    Line = "demand" // a model line in the caller's scope
    Metric = "units" // the series it forecasts
    Period = ForecastPeriod.Month
    MaximumHorizon = 3
    Inputs = [ "spend" ] // each an input column, read as the fact of the series' subject at the period ahead
    Label = "Forecast"
    Rounding = { Places = 1; Mode = CalculationRoundingMode.HalfEven }
    Format = CalculationFormat.Number
}

app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        ModelForecasts =
            Some {
                Allow = [ demand ]
                Deps = fun sp -> modelForecastDepsFrom sp // registry, line store, artifact store, audit, budget, clock
            }
}
```

**Default deny.** `None`, and an allowlist with no line, offer no tool. `FactsCompose.withOptions` refuses, naming
`FactsComposeOptions.ModelForecasts`, an invalid line name, a line allowed twice, an empty metric, label or input, an
input named `subject`, `period_from` or `period_to`, a maximum horizon below 1, and a line named like a declared
forecast (a `fcst:` reference names either by the same segment).

`Deps` builds the substrate from the container: the model registry, the model line store, the data-object store the
Compute fit provider keeps its artifacts in, the audit log, the compute budget guard (or `None`) and the clock. A
scoring call by the tool is admitted at the guard's `forecast-with-model` surface as agent-initiated work; the gate's
re-score is never charged.

## What the tool refuses

Each by name, in the same words in a chat and in a report (`ModelForecastRefusal.describe`): a line the allowlist does
not name; a line nothing was promoted onto, a vacated line, and a line whose artifact was retired outside it; an
artifact that is not approved, or retired; an artifact of any provider but `fuaran.compute.fit`, even approved and
allowlisted; a series of another metric; a horizon over the line's cap; and an input that is missing, competing, not
a number, or that the caller may not see (naming the fact and the policy, never the value).

## What a model-backed forecast states

The scored frame for each period ahead is `subject`, `period_from`, `period_to` and one decimal column per input. Its
reference is `fcst:<line>@<promotion>/<series>/<after>..<after>/<horizon>/<as-of>/<address>`, where the promotion is
the line entry that made the artifact current and the content address covers the artifact's composite key. Each point
is stated with its label, its period and the fit's residual standard error:

    Forecast for 2026-03: 35.3 (fit sigma 0.6)

The stored coefficients carry no covariance, so a model-backed forecast states no prediction interval, and a published
report refuses it as `IncompleteForecast` naming the interval: keep it to chat and internal reports. The certificate's
`forecast` admission names the line (`line`), the artifact's composite key (`artifact`), the as-of (`asOf`), the
inputs, the horizon, the points, the fit sigma (`fitSigma`) and the address.
