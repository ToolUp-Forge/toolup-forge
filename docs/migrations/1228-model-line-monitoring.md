# Phase 1228 — a model line is monitored, and suspended when it stops working

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A deployment may monitor a model line the assistant forecasts with. Each assessment keeps the line's
forecast of the watched series as facts, measures the forecasts in force over a trailing window against the actuals
that landed, reads the line's staleness, and records an assessment. A line whose rolling accuracy breaches its band,
or whose data are past its refresh policy's staleness limit, is suspended: its model-backed `fcst:` reference is
refused at every surface that publishes beyond the conversation, naming the reason and its date, and admitted in the
conversation only with the warning stated beside it.

**What breaks.**

- **`ModelForecastDeps` gains a field**, `Monitoring: IDataObjectStore option`: where the assessments and clearances
  live. A record literal adds `Monitoring = None` (nothing monitored, nothing suspended) or the data-object store the
  monitoring writes to.
- **`forecast_with_model`'s answer gains `warning`**, the warning a suspended line's forecast is stated with, and a
  suspended line's renderings end with it. A consumer that quotes the rendering keeps quoting it whole.

Nothing else changes for a deployment that composes no monitoring store.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md) under
"A model line monitored, and suspended when it stops working".

## Declaring a monitor

```fsharp skip=fragment
let demandMonitor: ModelLineMonitor = {
    Line = "demand" // an allowlisted model line
    Series = [ { Metric = "units"; Subject = acme } ] // forecast and kept at every assessment
    Horizon = 1 // periods ahead each assessment forecasts
    Window = TimeSpan.FromDays 40.0 // the forecasts kept in the 40 days before an assessment are measured
    Band = 5m // the most the mean absolute error may be, in the line's display units
    MinimumPaired = 3 // judge nothing until three actuals have landed in the window
    Clearance = ModelLineClearance.ByPersonOrRecovery // or ByPerson: only a person clears a breach
}

let monitors: ModelLineMonitorsDeclaration = {
    Monitors = [ demandMonitor ]
    Deps =
        fun sp -> {
            Models = sp.GetRequiredService<BoundModelForecasts>() // its Deps.Monitoring is where records go
            Facts = sp.GetRequiredService<IFactStore>()
            Disclosure = sp.GetRequiredService<IFactDisclosureGate>()
            Metrics = None
            RefreshPolicies = refreshPolicies // the staleness limit is the line's refresh policy's
            Refresh = Some(refreshDepsFrom sp) // None: no line is judged stale
        }
}

// Register the handler, then schedule the job for each line on a cadence of the deployment's own.
Hosting.register services (BackgroundUnit.create "model-line-monitor" OnceAtStart (ModelLineMonitorJob.hostedService monitors))
jobs.Schedule(scope, ModelLineMonitorJob.registrationFor scope.ScopeId "demand" "daily" (CronTrigger "0 6 * * *"))
```

`ModelLineMonitoring.malformed` names a monitor that cannot run: an invalid line name, no series, a horizon below 1,
a window that is not positive, a negative band, a minimum below 1 pair, and a line monitored twice. An assessment of
a line the allowlist does not name, or with no monitoring store composed, is refused and records nothing.

## What a suspension says

    model-line-suspended:demand: accuracy outside band since 2026-04-05

is the policy a publishing surface's refusal names (`UndisclosableReference`), and in the conversation every point's
rendering ends with

    Forecast for 2026-05: 41.0 (fit sigma 0.6); warning: model line 'demand' is suspended from published reports: accuracy outside band since 2026-04-05

A stale line says `model last refreshed 2026-01-15`, the instant the data its current artifact was fitted on were
read. The accuracy flag holds until `ModelLineMonitoring.clear` records a person and a reason, or, under
`ByPersonOrRecovery`, until an assessment finds the accuracy back inside the band. Staleness is judged at every read.
The assessment that first flags a line and every clearance also write an audit row: see
[1489-monitoring-audit-rows.md](1489-monitoring-audit-rows.md).

## Supersession, rollback and the evolution

A kept forecast's method names `<line>@<promotion>`. The forecasts in force are those made under a promotion of the
artifact the line names now (`ModelLine.promotionsOf`): a promotion takes the earlier artifact's forecasts out of force
and a rollback brings them back, with nothing written and nothing retracted. `ModelLineAccuracy.evolution` returns
every kept forecast of one period, one point per as-of, with its promotion, its artifact and whether it is in force.

## The evaluation record

An evaluation run is keyed by an artifact and a scored holdout vintage, and the rolling accuracy is scored over none:
it pairs kept forecast facts with the actual facts that landed. The assessment is therefore its own record
(`ModelLineAssessment`, read back with `ModelLineMonitoring.history`): the artifact in force and its promotion, the
window, every forecast and actual fact paired with its error, the mean error, the staleness read and the flag.
