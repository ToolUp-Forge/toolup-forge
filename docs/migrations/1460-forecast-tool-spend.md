# Phase 1460 — forecast_with_model declares its spend

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** `forecast_with_model` charges each scoring call to the compute budget where a guard is composed
(`ModelForecastDeps.Budget`, at the surface `ModelForecasts.BudgetSurface`). Its declaration now says so: beside
`ReadFacts` and `ComputeFacts` it declares `Spend ComputeBudget.Domain`, the compute budget's own label
(`"compute-budget"`, the domain the budget's ledger, refusals and audit rows already carry). The spend is declared
always, whether or not the deployment composes a budget guard: the definition is fixed when the tool is declared,
before the substrate is bound, and a tool that may spend declares it.

The plain `forecast` tool is unchanged. It computes over declared forecasts, charges nothing, and still declares
`ReadFacts` and `ComputeFacts` only. The grounding gate's re-score of a model-backed `fcst:` reference is still never
charged.

**What breaks.**

- **A bounded tool policy that admits only the read-only classes stops offering the tool.** Under
  `ToolPolicy.readOnly`, or any `ToolPolicy.bounded [ … ]` that does not name `ToolEffectClass.Spend`, the registry no
  longer lists `forecast_with_model` to the model and refuses a call to it at dispatch, naming
  `spend(compute-budget)`. That is the point of the change: a read-only policy offered a tool that spends.
- **Nothing else moves.** A deployment under `ToolPolicy.unrestricted` (the policy when none is composed) offers the
  tool exactly as before. No type, signature or wire shape changes; a test that compared the tool's declaration with
  `ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts ]` adds the spend.

No composition, sample or template in this repository offers the tool under a bounded policy, so none was widened.

## Offering the tool under a bounded policy

A host that composes `FactsComposeOptions.ModelForecasts` under a bounded policy, and means the assistant to forecast
with a model line, admits the spend by name:

```fsharp skip=fragment
let policy =
    ToolPolicy.bounded (Set.toList ToolEffectClass.readOnly @ [ ToolEffectClass.Spend ])

let ai = options |> AIOptions.withToolEffects CompositionProfile.Standard policy
```

A policy is bounded by class, so admitting `Spend` admits every tool that declares a spend of any budget, not this one
alone. Hold spending tools for the user's decision with `ToolPolicy.withApprovalFor [ ToolEffectClass.Spend ]` where
that is wanted. A host that leaves its read-only policy as it is no longer offers `forecast_with_model`, and the plain
`forecast` tool is unaffected.

The full description is in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md) under
"Forecasts from an approved model".
