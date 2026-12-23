# Phase 1218 — declared forecasts

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A grounded report could state a Fact or an authorised calculation, and nothing that
looks ahead: a forecast is neither, so "Forecast for 2026-W32: 412 (backtest MAE 18)" was refused. A
deployment may now declare the forecasts a report may state. The model requests one through a
`forecast` tool and passes no numbers; the server reads the series, fits it, predicts and backtests it;
and the grounding gate fits it again from the cited Facts before it admits it, stated with its label,
its period and its backtest error. A forecast the model computes itself is still an unreferenced
number, and is refused.

**What breaks.** `GroundingOffenceReason` is a closed union and gains a case,
`IncompleteForecast of reference: string * missing: string list`. A consumer that matches it
exhaustively adds the case:

```fsharp skip=fragment
match reason with
// …every case you already match…
| IncompleteForecast(reference, missing) -> sprintf "%s is missing its %s" reference (String.concat " and " missing)
```

The fact tier's `GroundingResolution` gains `GroundingForecast` (a consumer that builds its own
resolutions for `NarrativeGrounding.checkWith` matches it the same way), and the primary constructor of
`FactNarrativeGroundingGate` takes the forecasts last; the six- and seven-argument constructors remain.
Nothing else changes for a deployment that declares no forecast: no tool, no kind, no instruction line,
and a `fcst:` reference is an unregistered kind.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md)
under "Declared forecasts".

## Declaring forecasts

1. Build the declarations once and validate them. `NarrativeForecasts.declare` returns every problem
   by name.

   ```fsharp skip=fragment
   let forecasts =
       NarrativeForecasts.declare [
           {
               Name = "weekly-trend"
               Version = 1
               Method = ForecastMethod.LinearTrend // the declared trend, y = a + b·t
               Metrics = [ "revenue" ]
               Period = ForecastPeriod.IsoWeek
               MinimumHistory = 8 // periods, every one present
               MaximumHorizon = 4 // periods ahead…
               MaximumHorizonFraction = 0.25m // …and at most a quarter of the history
               StructuralBreaks = [ "2026-W14" ] // a history may start here, not span it
               ErrorMeasure = ForecastErrorMeasure.Mae
               Label = "Forecast"
               Rounding = { Places = 0; Mode = CalculationRoundingMode.HalfEven }
               Format = CalculationFormat.Number
           }
       ]
       |> Result.defaultWith (fun refusals -> failwith (String.concat "; " refusals))
   ```

2. Compose them on the options record, so the gate fits every `fcst:` reference against the same
   declarations the tool computes with, and a chat finds the tool beside the fact tools:

   ```fsharp skip=fragment
   app
   |> FactsCompose.withOptions {
       FactsComposeOptions.defaults with
           NarrativeForecasts = Some forecasts
   }
   ```

3. Give a grounded run the tool beside the fact tools:

   ```fsharp skip=fragment
   GroundedNarrativeRunOptions.create (NarrativeGrounding.factTools @ NarrativeForecasts.tools forecasts)
   ```

   Its instruction gains one line, `GroundedNarrativeRun.forecastRule`: to state a forecast, call the
   tool and cite one point exactly as rendered; never forecast, extrapolate or project a figure itself.
   A deployment that writes its own instruction adds the same line.

Bump `Version` whenever anything in a declaration changes: every reference issued under the old
version is refused as superseded, naming the reference the forecast has now.

## Where a forecast may be stated

In a tool result or retrieved context (a chat answer, or an internal report whose
`GroundedNarrativeDefinition.Surface` is `FactToolResult`) a forecast carries its backtest error. At
every surface that publishes beyond the conversation it must carry a prediction interval, which this
release does not compute, so a published report refuses every forecast as `IncompleteForecast` naming
the interval. Keep forecasts to internal reports and chat until intervals land.
