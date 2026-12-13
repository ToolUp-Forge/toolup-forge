# Migration — Phase 1535: a forecast over withheld inputs is decided as a derived figure is

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer that builds a `NarrativeForecasts.ForecastRecord` with a record literal, since
the record gains a field. Behaviour changes only for a deployment that declares a declassification routine for the
forecast operation.

## What changed

The `forecast` and `forecast_with_model` tools, and the grounding gate's re-score of each, used to refuse any
forecast whose input the surface withholds. They now ask the disclosure gate to decide the forecast as it decides a
fact derived from the same inputs by the same operation (`toolup.facts.forecast`):

- An input withheld by a `TaintPropagating` policy, its own or one it inherits, is admitted when a declassification
  routine for `toolup.facts.forecast` clears every such policy through `DisclosureTaintConfig.routineClears`. A
  party-scoped policy is cleared only when the routine's `AcceptingScopes` names that party.
- Each admission is recorded as a disclosed derived fact's is: a `FactDisclosureDeclassified` audit row per crossing,
  a `FactDisclosureAccessed` row where a contributing party's data left, and a reservation against a declassification
  budget where one is composed. A budget that refuses withholds the forecast under its
  `declassification-budget-exhausted:` ref.
- An input withheld as `Internal`, under a `Plain` or an unregistered policy, for its purpose or for its viewer is
  refused exactly as before, with the same refusal and wording.
- No input value appears in an audit row or an answer. The forecast's grounding certificate names what was cleared
  in a new `declassified` admission attribute, one value per admitted input, and only when something was admitted.

## Public surface

- `NarrativeForecasts.ForecastRecord` gains `Declassified: DeclassifiedInput list`. A record literal adds the field
  (`Declassified = []`); `NarrativeForecasts.recordWith` sets it.
- New in `ToolUp.Facts.Server`: `DeclassifiedInput` (with `statement` and `merge`), `DerivedInputVerdict`,
  `IDerivedFigureDisclosureGate`, which the platform gate implements, the `DerivedFigure` module, the stage
  `DisclosureStages.derivedInput` and the walk `DisclosureTaint.analyzeDerived`.
- New: the literal `CertificateAdmission.DeclassifiedAttribute` (`"declassified"`).

## What a deployment does

Nothing, unless it wants a forecast to read through a withheld input. A deployment that declares no routine for
`toolup.facts.forecast` sees no change. To admit one, register the input's policy as `TaintPropagating` and declare
the routine in the taint configuration it already composes:

```fsharp skip=fragment
let taint =
    DisclosureTaintConfig.ofLists
        [ supplierTerms ] // a TaintPropagating DisclosurePolicy, scoped to the contributing party
        [ { OperationId = NarrativeForecasts.FactOperationId
            Rationale = "a forecast publishes a fitted trend, never an input value"
            AcceptingScopes = [ "supplier-a" ]
            Versions = [] } ] // [] clears at every version
```

Compose a `DeclassificationBudgetConfig` for the same operation to bound how often a forecast may cross.

A gate decorator or test double that does not implement `IDerivedFigureDisclosureGate` keeps the old behaviour: the
tools then ask it in the id form, so it admits nothing it would not disclose.
