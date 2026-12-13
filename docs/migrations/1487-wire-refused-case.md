# Phase 1487 — a provider's refusal is its own case on the model-execution wire

> **Valid as of SDK 0.47.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A model provider that declines a request (it raised `ModelProviderRefusedException`, or a scorer
returned `ScoreError.ProviderRefused`) now reaches a model-execution client as a refusal, not as a failure. The wire
follows the model-execution specification's revision that adds the `providerRefused` refusal class, the lifecycle
status `refused` and the late `refusal` member of a fit outcome. The envelope version stays 1.

**What breaks.**

- **`ModelExecutionRefusal` gains a case**, declared last: `ProviderRefused of ModelExecutionProviderRefusal`. A match
  over the union adds the arm; `ModelExecutionRefusal.describe` describes it.
- **A new record, `ModelExecutionProviderRefusal = { Reason: string; Detail: string }`.** `Reason` is a stable
  identifier a program may branch on, and `Detail` is the provider's free text. A provider cannot state an identifier
  yet, so the platform sends `ModelExecutionProviderRefusal.Unstated` (`"unstated"`) as the reason and the provider's
  text as the detail. `ModelExecutionProviderRefusal.ofStatement` builds that value.
- **`ModelExecutionOutcome` gains a field**, declared last: `Refusal: ModelExecutionProviderRefusal option`. Code that
  builds an outcome literal adds `Refusal = None`.
- **A declined score answers differently.** `RequestScore` answers `Error(ModelExecutionRefusal.ProviderRefused …)`
  where it answered `Error(ScoreRefused(ModelExecutionScoreRefusal.ProviderFailed(kind, reason)))`. A client that read
  the provider's reason from `ProviderFailed` reads it from `Detail`. `ScoreRefused(ProviderFailed …)` now means only
  that the provider did not answer, which a retry may clear.

**What does not change.**

- A provider that failed, rather than refused, still answers `ScoreRefused(ProviderFailed …)`.
- A fit the provider refuses still fails its job and registers no outcome; a failed fit registers none either. The
  outcome type can carry a refusal, but no outcome the platform registers has one yet, so `Refusal` is `None` on every
  outcome a query returns.

## Reading a refusal

```fsharp skip=fragment
match! api.RequestScore request with
| Ok output -> use output
| Error(ModelExecutionRefusal.ProviderRefused refusal) -> report refusal.Detail      // do not retry
| Error(ModelExecutionRefusal.ScoreRefused(ModelExecutionScoreRefusal.ProviderFailed _)) -> retryLater ()
| Error other -> report (ModelExecutionRefusal.describe other)
```

Branch on `Reason` only for identifiers you know; treat `"unstated"` and any reason you do not recognise by reading
`Detail`.
