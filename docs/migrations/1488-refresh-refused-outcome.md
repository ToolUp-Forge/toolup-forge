# Phase 1488 — the model-line refresh records a provider's refusal as a refusal

> **Valid as of SDK 0.47.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** When a refit's fit provider raises `ModelProviderRefusedException`, the model-line refresh
(`ModelLineRefresh.refresh`) records the new outcome `ModelLineRefreshOutcome.FitRefused`, with the provider's reason in
the record's `Detail`. It used to record `FitFailed`, so a line the provider declined to refit read as a broken one.
`FitRefused` is **final** (`ModelLineRefreshOutcome.isFinal`): a later pass on the same vintage is answered from the
stored record and nothing is fitted again. Any other fit or registry failure is still `FitFailed`, which is not final,
so the next pass refits as before.

**What breaks.**

- **The union gains a case.** `ModelLineRefreshOutcome.FitRefused`, beside `FitFailed`. A consumer matching
  `ModelLineRefreshOutcome` exhaustively adds the arm. Where it treated `FitFailed` as "the provider could not fit
  this", it now handles `FitRefused` the same way and reads the reason from `Detail`; where it counted `FitFailed` as
  a transient error to alert on, `FitRefused` is not one and will not clear by itself.
- **A stored record keeps its outcome.** A refusal recorded as `FitFailed` before the upgrade stays `FitFailed`, and is
  therefore re-tried once on the next pass, which records `FitRefused` if the provider still refuses.

**When a refused line is refit.** The refresh record is keyed by scope, line, policy version and vintage, and the
refused request is built only from the vintage and the policy (its spec, provider kind, seed, gates and window). So a
refused line is refit when a new vintage is minted or the policy's `Version` moves. **The provider's own version is not
part of that key**: if an upgraded provider would accept a fit it refused before, raise the policy's `Version` to have
the current vintage refit.
