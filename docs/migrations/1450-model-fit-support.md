# Phase 1450 — a fit declares its support, and a model forecast refuses an input outside it

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A Compute fit now records its **support** in the artifact it stores: for every dataset column its
score reads, the least and greatest value the training vintage held of a number, the levels it held of a category,
and no bound on a timestamp. The artifact format is `fuaran.compute.fit/v2`. `forecast_with_model`, and the grounding
gate's re-score of a model-backed `fcst:` reference, refuse a value outside that support, naming the line, the input,
its value and the bound it crossed, and refuse an artifact that declares no support, saying its line needs a refit.

**What breaks.**

- **An existing model line stops forecasting until it is refitted.** An artifact fitted before this release is in the
  earlier format (`fuaran.compute.fit/v1`), records nothing of its training inputs, and so declares no support. It
  still loads, scores through the provider and evaluates exactly as before; only `forecast_with_model` and the gate
  refuse it, as `ModelForecastRefusal.NoSupport`.
- **The provider version moves.** `ComputeFitModelProvider.ProviderVersion` is now `<Compute release>+<artifact
  format>` (for example `0.50.1+fuaran.compute.fit/v2`), so a refit of an unchanged pipeline over an unchanged vintage
  is a **new composite key**, never the stored earlier-format artifact. An earlier artifact keeps its key.
- **A fit can be refused for a new reason**, `ComputeFitRefusal.NoTrainingValues`: an input the score reads has no
  non-missing value in the training vintage, so no support can be declared.
- **Unions gain cases.** `ComputeFitRefusal.NoTrainingValues`, `ModelForecastRefusal.NoSupport` and
  `ModelForecastRefusal.OutsideSupport`. A match over either union adds them.
- **`ModelForecastRecord` gains a field**, `Support: FitInputSupport list`. A full literal of the record adds it.
- **A refused input may be one you serve today.** A line whose planned inputs run past what it was trained on now
  refuses those periods by name. That is the point of the change; widen the training vintage and refit, or forecast
  only inside the support.

The model-backed `forecast` admission on a grounding certificate gains a `support` attribute: one value per input,
`spend=[7,14]`, `region={north,south}` or `period_from=unbounded`.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md) under
"Forecasts from an approved model".

## Refitting a line

Fit the line's pipeline again over the vintage it names, register and approve the new artifact, and promote it onto
the line. The vintage is the one in the current artifact's composite key (`CompositeKey.DatasetVersion`), or a newer
one if the line should move on as well.

```fsharp skip=fragment
let refit (vintage: DatasetVersionRef) (pipeline: Transform list) = async {
    let request =
        ComputeFitModelProvider.request vintage pipeline [] SubmitterClass.Human |> Result.toOption |> Option.get

    match! ModelFitEnvelope.runFit fits audit request with
    | Error e -> return Error(ModelFitError.describe e)
    | Ok outcome ->
        // A new key: the provider version names the artifact format.
        let! registered = registry.Register(scopeId, outcome, owner, Map.empty, "")
        // ... approve it (`TransitionStatus` to `Approved`), then `ModelLines.promote` it onto the line.
        return Ok outcome.CompositeKey
}
```

A line under a declared refresh policy (`ModelLineRefresh`) gains a support at its next refresh, since every refit
the policy runs is fitted by the current provider. To forecast from it before then, refit it by hand as above.

**Check a line before you rely on it.** `ComputeFitModelProvider.support` reads the support an artifact declares:
`FitSupport.Declared` with each input's range, or `FitSupport.Undeclared` naming the earlier format.
