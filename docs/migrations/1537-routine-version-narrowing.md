# Migration — Phase 1537: a declassification routine can name the versions of its operation it clears

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer that builds a `DeclassificationRoutine`, a `TaintCrossing`, a
`DisclosureTaintNode` or a `FactDisclosureDeclassifiedEvent` with a record literal, since each gains a field, and for
a caller of the functions whose signatures gain a version below. Behaviour changes only for a deployment that names
versions on a routine.

## What changed

A routine names an operation, and the method behind one operation changes: a forecast method is re-declared at a new
version, a model line is promoted again. A routine can now name the versions it clears, so an operator who reviewed
one version does not clear the next by default.

- `DeclassificationRoutine.Versions: string list`. Each entry is matched exactly against the version a fact was
  computed at, the second field of `Computed(operation, version, params)`. An empty list clears at every version,
  which is what every routine declared before this change did. A routine that names versions clears nothing where
  the version is unknown.
- The rule is still one predicate. `DisclosureTaintConfig.routineClears config routine version policyRef` decides
  every crossing: the stored-fact walk, a derived figure's admission and `AssemblyTaint.declassify`. The version is
  necessary and never sufficient: a party-scoped policy still needs the party in `AcceptingScopes`.
- A forecast crosses at its method's name and version, `<name>@<version>`, from the new
  `ForecastDeclaration.methodVersion`: a declared forecast at its declaration's name and version, a model-backed
  forecast at its line and promotion. This is the version a kept forecast is asserted under.
- A crossing records the version it cleared at, and the `FactDisclosureDeclassified` audit row names it.

## Public surface

- New fields: `DeclassificationRoutine.Versions: string list`, `DisclosureTaintNode.Versions: string list`
  (`ToolUp.Facts.Core`), `FactDisclosureDeclassifiedEvent.OperationVersion: string` (empty when the walk saw no single
  version), `TaintCrossing.OperationVersion: string option` (`ToolUp.Facts.Server`).
- New: `DisclosureTaintNode.versionOf`, `ForecastDeclaration.methodVersion`.
- Signatures that gain the version the operation crossed at: `DisclosureTaintConfig.routineClears` (a
  `string option` before the policy ref), `AssemblyTaint.declassify` (a `string option` before the label),
  `DisclosureTaint.analyzeDerived` (the figure's operation is now `(operationId, version) option`),
  `DisclosureStages.derivedInput` (a `string` after the routine), `IDerivedFigureDisclosureGate.JudgeInputs` and
  `RecordDerived`, and `DerivedFigure.judge`, `judgeAt` and `record` (a `string` after the operation id).

A record literal adds the field (`Versions = []` keeps a routine's behaviour; `OperationVersion = None` on a crossing).
A caller of `routineClears` or `declassify` that has no version passes `None`; an unnarrowed routine decides as before.

## What a deployment does

Nothing, unless it wants to narrow a routine. To clear only a reviewed forecast method:

```fsharp skip=fragment
{ OperationId = NarrativeForecasts.FactOperationId
  Rationale = "a forecast publishes a fitted trend, never an input value"
  AcceptingScopes = [ "supplier-a" ]
  Versions = [ "weekly-trend@3" ] }
```

**A derivation index persisted before this change records no version.** Such a node reads as recording none: an
unnarrowed routine decides there as before, and a narrowed routine clears nothing there until the store re-records the
node. A deployment that narrows a routine over facts written before this change re-records the index once: on the blob
store, delete each scope's `_disclosuretaint/index.json` (the next read rebuilds it from the facts); on Postgres,
delete the scope's rows from the facts table's `_taint` table (the next read re-records them). Until then the narrowed
routine withholds; it never clears more than it names.
