# Phase 1497 — a forecast reads a finer-grain additive metric rolled up to its grain

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A declared forecast read only Facts whose period was exactly one period of its grain, so a
deployment that published a metric daily could declare a weekly forecast, but every request for it was refused
(`has no point for 2026-W01; a gap is never filled in`). A consumer may now declare a forecast at a **coarser grain
than its Facts**: when a series holds no Fact at the declared grain, and its Facts are at a finer grain the declared
one holds a whole number of, the `forecast` tool sums each declared period from them, per subject, before the method
runs. Days sum into ISO weeks, months, quarters and years; months into quarters and years; quarters into years.

- **Only an additive metric is summed.** The metric's registered roll-up must be `RollUp.Additive`, the declaration
  the coherence check and the hierarchy aggregate already read. A `NonAdditive` metric, a metric that declares no
  roll-up, and a deployment with no metric registry are each refused, naming why.
- **A declared period is a point only when every finer period it spans is present** once, as a single number. A
  missing day is the declaration's existing gap rule (`has no point for 2026-W03`), never a partial sum, so the
  newest, still-open period is never read as history. The 366-period history cap counts declared periods.
- **Provenance.** The reference names the grain in a last segment past the address
  (`fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/<as-of>/<address>/day`), the content address covers
  it, the inputs are every Fact summed in period order, and the certificate's admission adds
  `NarrativeForecasts.SourceGrainAttribute` (`sourceGrain`). A forecast kept as facts names it in its method's
  parameters (`;source=day`), and its evidence names every Fact summed.
- **Accuracy is measured at one grain.** A kept forecast summed from days is paired with its actual summed from days
  the same way: an incomplete week is `Awaiting`, and a landed one is `Landed` with the ids of the Facts summed,
  joined by `+`, in period order.
- **Refused by name:** a declared grain finer than the Facts (`a period is never split`), and a grain pair with no
  exact containment, such as weekly Facts under a monthly forecast (`an ISO week is not a part of a month`).

**What does not change.** A series that holds any Fact at its declared grain is read at that grain, exactly as before:
the same points, inputs, reference, content address and certificate admission, byte for byte. Nothing is summed
unless a forecast's own grain has no Fact at all. Model lines (`forecast_with_model`) still read their inputs at the
line's grain.

**What breaks.** Nothing: no type, record field or union case changes. The refusals reuse `EvaluationFailed`, and
`MetricUnregistered` for a summed metric the registry does not hold. One literal is added,
`NarrativeForecasts.SourceGrainAttribute`.

## Declaring a coarser forecast

Compose the metric registry with the metric declared additive, and declare the forecast at the grain you want to
read; publish the Facts at their natural grain once. A deployment that already composes a registry and passes it to
the narrative forecasts needs nothing else. The registry must reach both the `forecast` tool and the grounding gate:
a gate built without one cannot say the Facts add up, and refuses a summed forecast it is asked to admit.
