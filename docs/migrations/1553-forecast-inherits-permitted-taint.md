# Migration — Phase 1553: a forecast inherits the restriction of an input its surface permits

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. `DeclassifiedInput` gains a field, so a record literal of it no longer compiles, and a
forecast over an input a `TaintPropagating` policy permits at the surface, which used to be admitted with nothing
recorded, is now refused unless a declassification routine for the forecast operation clears the policy.

## What changed

A `TaintPropagating` policy permits its facts at the surfaces it names and taints whatever is derived from them. A
fact computed from such an input was already withheld unless a routine cleared it; a forecast over the same input
was not. The disclosure gate now judges every input of a derived figure by what the figure would inherit from it:

- An input the surface shows that carries no taint and is no `TaintPropagating` source is admitted as before.
- An input whose policy, own or inherited, taints the figure is admitted only when the routine declared for
  `toolup.facts.forecast` clears every such policy at the forecast's version (`DisclosureTaintConfig.routineClears`).
  A party-scoped policy needs the party in the routine's `AcceptingScopes`; a routine narrowed by `Versions` clears
  only at a version it names. Otherwise the forecast is refused naming the input and the policy, and no value.
- An admitted input is walked, budgeted and audited at its release as a withheld one is: a
  `FactDisclosureDeclassified` row per crossing and a `FactDisclosureAccessed` row where a party's data left, both
  naming the forecast, and a reservation against a declassification budget where one is composed.
- An input the surface withholds is decided exactly as before. `Plain` policies, unrestricted inputs and a
  configuration that cannot taint (`DisclosureTaintConfig.isTaintInert`) decide every forecast as before.

## Public surface

- `DeclassifiedInput` gains `InputWithheld: bool`: `true` for an input the surface withholds itself, `false` for one
  it shows whose taint the routine cleared for the figure. A record literal adds the field. `DeclassifiedInput.merge`
  keeps it `true` when any surface withheld the input.
- `DerivedInputVerdict.Declassified` and `.Withheld` now also arise for an input the surface discloses.
- `ForecastRecord.Declassified` and the certificate's `declassified` attribute name every input the routine cleared.
  A consumer that read the list as "the inputs a surface withholds" filters on `InputWithheld`.

## What a deployment does

Nothing, unless one of its `TaintPropagating` policies permits facts at the tool-result or narrative-publication
surface and a forecast reads them. Such a forecast now refuses. To keep it, either:

- declare the routine, as for a withheld input, in the taint configuration the deployment already composes:

```fsharp skip=fragment
let taint =
    DisclosureTaintConfig.ofLists
        [ supplierTerms ] // TaintPropagating, permitted at FactToolResult
        [ { OperationId = NarrativeForecasts.FactOperationId
            Rationale = "a forecast publishes a fitted trend, never an input value"
            AcceptingScopes = [ "supplier-a" ]
            Versions = [] } ]
```

- or, where nothing derived from the input was meant to be restricted, register the policy as `Plain`.

A gate decorator or test double that does not implement `IDerivedFigureDisclosureGate` is asked in the id form,
which decides each input by its own disclosure: a permitted input passes there with no routine. A decorator over the
platform gate keeps the rule by implementing the entry and forwarding it.
