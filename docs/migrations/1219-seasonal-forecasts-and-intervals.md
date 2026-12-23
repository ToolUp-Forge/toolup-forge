# Phase 1219 — seasonal and event forecasts, with prediction intervals

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A declared forecast could only be a straight line, and it carried no interval, so a
published report refused every forecast. A deployment may now declare its **calendar features** as data
and two more methods over them: `linearTrendSeasonal` (the trend, a period-of-cycle indicator, a long
cycle's flag and any declared events) and `linearTrendWithEvents` (the trend and the declared events).
Both are fitted by `Fuaran.Compute`'s `Fit` and scored by its `Predict`, which states a prediction
interval at the level the declaration names; the gate re-evaluates them through the same pinned kernel,
from the cited Facts, and admits one only when its bytes equal the tool's. A forecast stated with its
interval is admitted in a published report:

    Forecast for 2026-W32: 412 (80% interval 371–453, backtest MAE 18)

Separately, the pipeline profile gains a **model switch**, off by default, that admits `fit` and
`predict` in `evaluate_pipeline`. No Compute pin moves: the pinned release already carries `Fit`,
`Predict` and the t quantile its intervals read.

**What breaks.** Closed unions gain cases and records gain fields:

- `ForecastMethod` gains `LinearTrendSeasonal` and `LinearTrendWithEvents`, and `ForecastRefusal` gains
  `CalendarGap`, `FeatureUnseen`, `RankDeficient` and `NotConverged`. A consumer that matches either
  exhaustively adds the cases.
- `ForecastDeclaration` gains `Events: string list` and `IntervalLevel: decimal option`. A declaration
  written as a literal adds both; an existing `linearTrend` declaration takes `Events = []` and
  `IntervalLevel = None` and keeps every reference it issued, since its content address is unchanged.
- `ForecastPoint` gains `Interval: ForecastInterval option`; `ForecastResult` gains `Intervals` and
  `Fit`; `PipelineProfile` gains `Models: bool`. A consumer that builds one of these as a literal adds
  the field (`Interval = None`, `Intervals = []`, `Fit = None`, `Models = false`).
- `ForecastPeriod` and `ForecastPeriodIndex` moved to `ForecastCalendarFeatures.fs`, in the same
  namespace: no call site changes.

Nothing changes for a deployment that declares no fitted method and does not turn the model switch on.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md)
under "Seasonal and event forecasts".

## Declaring calendar features

One row per period a forecast may read or reach, labelled in the forecasts' grain. The position is the
period-of-cycle indicator's level; a long cycle's extra period keeps the position the deployment gives
it and sets `LongCycle`, which the seasonal method fits as a coefficient of its own; an event is set at
the periods it falls in, wherever the calendar moves it.

```fsharp skip=fragment
let calendar: ForecastCalendarFeatures = {
    Period = ForecastPeriod.IsoWeek
    CycleLength = 52
    Events = [ "promo" ]
    Periods = [
        for week in deploymentWeeks -> // the deployment's own calendar, as rows
            {
                Period = week.Label // "2026-W53"
                PeriodIndex = week.Position // 1 to 52; a 53rd week maps within the cycle
                LongCycle = week.IsExtra // true at a 53rd week
                Events = week.Events // [ "promo" ] where it falls
            }
    ]
}
```

## Declaring a fitted forecast

```fsharp skip=fragment
let forecasts =
    NarrativeForecasts.declareWithCalendar calendar [
        {
            Name = "weekly-seasonal"
            Version = 1
            Method = ForecastMethod.LinearTrendSeasonal
            Metrics = [ "revenue" ]
            Period = ForecastPeriod.IsoWeek
            MinimumHistory = 104 // more than the design's columns: 52 + 2 + one per event
            MaximumHorizon = 13
            MaximumHorizonFraction = 0.25m
            StructuralBreaks = []
            ErrorMeasure = ForecastErrorMeasure.Mae
            Label = "Forecast"
            Rounding = { Places = 0; Mode = CalculationRoundingMode.HalfEven }
            Format = CalculationFormat.Number
            Events = [ "promo" ]
            IntervalLevel = Some 0.8m // an 80% prediction interval on every point
        }
    ]
    |> Result.defaultWith (fun refusals -> failwith (String.concat "; " refusals))
```

Compose it exactly as before, on `FactsComposeOptions.NarrativeForecasts`: the calendar travels inside
the one value, so the tool and the gate always read the same calendar. `NarrativeForecasts.declare`
(no calendar) refuses a fitted method by name. Bump `Version` whenever the calendar changes as well as
the declaration: a forecast fitted over an edited calendar no longer matches its address.

## Admitting models in `evaluate_pipeline`

```fsharp skip=fragment
let profile = PipelineProfile.defaultProfile |> PipelineProfile.withModels
```

The switch admits `fit` and `predict`. A `predict` step's model is fitted over the request's own fact
table, named by its id in the model's `source`; another table, or one written into the pipeline, is
refused by name. A profile that admits `predict` without the switch is refused at registration, as
before; `fit` alone is still admitted by `withSteps`, as it was. An exploratory prediction is a computation, not a forecast: only a declared forecast is
admissible in a report.
