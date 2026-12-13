# Phase 1447 — a provider's refusal is terminal, not retried

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A model provider can now say *refused*: the request cannot succeed on any retry. A provider raises
`ModelProviderRefusedException` (beside `IModelFitProvider`) with its reason, and the fit, scoring and evaluation
envelopes report it as a `ProviderRefused` case. The job layer fails that job **once**, terminally, with the provider's
reason in the failure text, where it used to retry it until the job's attempts ran out. Any other exception a provider
raises is still a provider failure, and is still retried exactly as before.

**What breaks.**

- **Unions gain cases.** `ModelFitError.ProviderRefused of kind * reason` and `ScoreError.ProviderRefused of
  providerId * reason`. A match over either union adds the arm; `ModelFitError.describe` and `ScoreError.describe`
  describe it, and `ModelFitJobHandler.failureOf` and `ModelScoringJobHandler.failureOf` read it as terminal.
  `EvaluationError.ProviderRefused` already existed; a provider raising the refusal from an evaluation surface now
  reaches it too, and a scoring leg's refusal (`EvaluationError.ScoreFailed(ScoreError.ProviderRefused _)`) is terminal.
- **The Compute fit provider refuses by name, once.** Every `ComputeFitRefusal` but two is final: a seed, an unreadable
  or mismatched specification, a pipeline that is not one fit, a column that is not exact, an unsupported column or an
  out-of-range value, an input with no training value, a kernel refusal, a rank-deficient design and a fit that did not
  converge. `Fit` raises each as a `ModelProviderRefusedException` whose inner exception is `ComputeFitRefused`, and
  the scorer returns each as `ScoreError.ProviderRefused`. An unreadable vintage (`DatasetUnavailable`) or artifact
  (`ArtifactUnavailable`) is still raised as `ComputeFitRefused` and still retried. `ComputeFitRefusal.isRetriable`
  states the split. Code that caught `ComputeFitRefused` from `Fit` directly catches the refusal and reads its
  `InnerException`.
- **The external fit provider honours its own retriability.** `ExternalModelFitProvider.Fit` raises a failure that
  `ExternalFitFailure.isRetriable` rules out (an unaccepted envelope, a scope mismatch, an unresolvable vintage, a
  worker failure the worker marked not retriable, a cancellation, an unreadable artifact descriptor, a unit mismatch) as
  a `ModelProviderRefusedException` whose inner exception is the `ExternalModelFitException` it raised before. Such a
  fit job now fails once instead of three times. A timeout and a failure the backend marks retriable are unchanged.
- **The scoring wire did not change in this phase.** `ModelExecutionScoreRefusal` mirrors `ScoreError` on the
  model-execution wire, and that vocabulary has its own specification. Here a refusal crossed it as the existing
  `ProviderFailed(kind, message)` case, carrying the provider's reason as the message. Phase 1487 has since given a
  refusal its own case on that wire, so a client can now tell a refusal from a failure: see
  [`1487-wire-refused-case.md`](1487-wire-refused-case.md).

## Implementing a provider

Decide, for every way your provider can fail, whether asking again with the same request could succeed.

- **It cannot** — the request, the data it names or your own rules rule it out: raise
  `ModelProviderRefusedException(reason)`, or `ModelProviderRefusedException(reason, cause)` to keep your own typed
  cause as the inner exception. From `IModelScoreProvider.Predict`, which returns a `Result`, you may return
  `Error(ScoreError.ProviderRefused(kind, reason))` instead.
- **It might** — a store or a service was unavailable, a worker went away: raise any other exception (from `Predict`,
  return `ScoreError.ProviderFailed`). The job is retried under its retry policy.

```fsharp skip=fragment
member _.Fit(request) = async {
    match! fitWith request with
    | Ok outcome -> return outcome
    | Error(Unavailable reason) -> return failwith reason                                // retried
    | Error refusal -> return raise (ModelProviderRefusedException(describe refusal))    // fails once
}
```

Raise the refusal only when a retry is certain to be refused again. A refusal raised for a transient fault turns a
recoverable job into a failed one.

The worker side of an external fit is unchanged: a worker reports `"retriable": false` on a failed fit, as
[`model-fit-worker-contract.md`](../platform/model-fit-worker-contract.md) says, and the fit now fails once on it.
