# Phase 1221 — a Compute fit is a governed model artifact

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** The model registry, the scorer and the evaluation harness had no provider whose output the
platform could re-score itself: every fit ran in a worker. `ToolUp.Facts` now ships one that runs in process on
`Fuaran.Compute`'s pinned kernel. `ComputeFitModelProvider` fits a pipeline whose last step is a `Fit`, stores the
coefficient and summary tables as the artifact, and scores with `Predict` over the stored coefficients. Its outcome
is an ordinary `FitOutcome`, so the artifact is registered, approved, scored, evaluated and promoted by the shipped
machinery, unchanged.

**What breaks.** Nothing. The provider, its refusal union and its functions are new; no existing type gains a field
or a case, and nothing is composed by default. A deployment that does not construct the provider is unchanged.

## The composite key

| Member | Holds |
|---|---|
| `SpecHash` | the pipeline's content address, `Pipeline.hash`: `sha256:` and 64 lowercase hex over its canonical bytes, the same on every host. The spec's `SpecHashAlgorithm` is `Pipeline.hashAlgorithm`. |
| `DatasetVersion` | the vintage the fit read, as every fit carries it |
| `Seed` | `ComputeFitModelProvider.NoSeed`, which is `0`: the fit is deterministic, and any other seed is refused |
| `ProviderId` | `fuaran.compute.fit` |
| `ProviderVersion` | the loaded `Fuaran.Compute` release, so a Compute pin raise re-keys every fit |

The spec hash is carried in its prefixed form. A pipeline-hash column recorded elsewhere without the prefix names the
same bytes, but a join between the two needs the prefix added, never removed.

## Composing it

```fsharp skip=fragment
let provider = ComputeFitModelProvider(datasets, dataObjects)
let fits = ModelFitProviderRegistry [ provider :> IModelFitProvider ]
let scores = ModelScoreProviderRegistry [ provider :> IModelScoreProvider ]
let scorer = ModelScorer.create scores datasets audit ModelScorePolicy.approvedOnly
let runner = ModelEvaluationRunner.create fits registry scorer datasets dataObjects audit
```

The provider fits from the dataset store and keeps its artifacts in the data-object store, in the fit's own scope.
Register the same object as the fit and the score provider: the provider that fitted an artifact scores it.

## Fitting

```fsharp skip=fragment
let pipeline = [
    Derive("x2", Binary(Mul, Col "x", Col "x"))
    Fit(FitSpec.ols "y" [ "x", Col "x"; "x2", Col "x2" ])
]

match ComputeFitModelProvider.request vintage pipeline gates SubmitterClass.Human with
| Ok request -> ModelFitEnvelope.runFit fits audit request // then IModelRegistry.Register
| Error refusal -> failwith (ComputeFitRefusal.describe refusal)
```

The steps before the `Fit` are the regressor pipeline; the `Fit` is last, answers its coefficients, and is the only
model step. An ungrouped fit reports its summary as diagnostics (`n`, `df`, `rank`, `sigma`, `r2`, `deviance`,
`iterations`, `converged`), so gates can be declared over them; every fit reports `groups`.

**Refused, by name:** a seed; a pipeline that is not one fit, last; a column the fit or the scored frame would read
whose bytes depend on the host (a host function the pipeline does not define, or a host-rounded input), as
`NotExact` naming the column; a rank-deficient design, naming the aliased terms; a fit that did not converge. The fit
envelope reports a refusal as the provider's failure, with the refusal's description.

**An unchanged refit is not refitted.** The artifact is stored under its composite key, and a fit whose key is
stored answers from the stored bytes; the registry then replays the registration.

## Scoring and evaluation

`Predict` scores with the stored coefficients, so scoring the same rows on any host gives the same bytes. The scored
frame keeps the input's columns and appends `predicted`. Evaluation reports `mae`, `mse`, `rmse` and `n` over the
holdout's one target column, carried forward in the scored frame, computed on the kernel. Compare and promote with
`IModelEvaluationRunner.Compare` and `ChampionChallengerGate`, as for any provider.
