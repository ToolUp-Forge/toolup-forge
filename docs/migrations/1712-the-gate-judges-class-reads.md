# Migration — Phase 1712: the disclosure gate judges a class read

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. No signature moves and nothing must change before taking the release. Added, in
`ToolUp.Facts.Server`: the gate capability `IFactClassDisclosureGate` and its verdict `FactClassVerdict`;
`FactDisclosureGate` implements the capability. A gate that does not offer it is judged head by head, as
a deployment's own gate always was.

## What changes

Phase 1658 let a view's leading roll-up be answered from a store's grouped read by classification
(`IFactBucketClassRead`): the store's sums and one row per metric and classification, with no head read.
Whether that answer may be served was decided by the browse, which tested for the concrete platform gate
and re-derived from its grounded read that every class was admitted, that taint was inert and that no
access row was owed. The gate's declassification budget is configured privately, so the browse could not
ask about it at all, and each facet the gate gained would have needed another condition in the browse.

The gate now decides it. The new capability judges the classes a grouped read returned, as a whole:

```fsharp
[<RequireQualifiedAccess>]
type FactClassVerdict =
    | Admitted
    | RowsNeeded of reason: string

type IFactClassDisclosureGate =
    abstract JudgeClasses:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * groups: FactBucketClassGroup list ->
            Async<FactClassVerdict>
```

The browse takes the store's groups on three conditions only: the store offers the grouped read, the gate
offers the class verdict, and the gate admits. Otherwise it reads the heads, and a refusal of that read
past `MaxViewInputCells` names the gate's reason, as it named the browse's before. A door that fixes the
gate's surface (`FactBrowseHandler.atSurface`: a `view:` citation re-check, the `view_<id>` tools, the
render and table tools) hands the browse a gate that offers no class verdict, so those reads read the heads,
exactly as they did when the browse looked for the concrete gate.

## The gate's rule

`Admitted` only where judging every head the classes count would disclose each of them and write no audit
row. The platform gate decides, in this order, naming the first reason that fails:

1. **No declassification budget is composed.** A budget charges each figure's own crossings, which no
   class can stand for. The reason is
   `a declassification budget is composed, which the disclosure gate charges for each figure whose derivation crosses a routine`.
2. **Every class is disclosed** at the surface, for the purpose claimed and for the viewer, decided from
   the class's classification by the same stages a head is decided by. A withheld class names its metric
   and policy (`a figure of metric 'units' it sums is withheld under 'unregistered'`); a classification
   the gate cannot read is a reason too.
3. **No class carries a contributing party's data.** The access row it owes names the figure.
4. **The taint configuration cannot taint a figure** (`DisclosureTaintConfig.isTaintInert`): a walk
   reaches a figure by its id.

Under those conditions the stages that decide a head read only its classification, the viewer and the
purpose claim, so every head of a class gets the class's verdict, and a disclosed head with no crossing
and no contributing party writes no audit row.

### A composed budget: declined, never skipped

The gate declines a class read whenever a budget is composed, with the reason above, rather than charging
it per class crossing. Charging per class would charge one crossing for a class whose heads may each cross
a routine, or none, since a class groups heads by classification and not by derivation; the ledger would
then disagree with what the heads, judged one by one, would have spent. Declining costs nothing a budget
could buy: a budget charges only crossings, which only a taint walk finds, and a configuration that can
walk is sent to the heads anyway. The class verdict asks the ledger nothing, so the heads are charged once,
where they are judged. `DeclassificationBudgetTests` pins it ("a class read under a composed budget"), and
the contract pack's budget law holds the platform gate to it.

### What a class verdict writes to the audit

Nothing, either way. An admitted read is one whose heads would each write no row. A read the gate sends to
the heads is audited there, head by head, once. This settles the difference Phase 1658 recorded: when a
class was withheld and the head read was then refused past the ceiling, the representatives' audit rows
existed, where the browse before 1658 refused before judging anything and wrote none. Now the refused read
writes none again; the live test "a read whose heads exceed the ceiling ..., and with one figure withheld
is refused naming why" pins it. The gate no longer reads a representative fact either: it judges the class
from the classification the store reported, under the rule the row form already keeps (the caller vouches
that what it hands the gate was read from the scope's store in this request).

## The contract pack

`IFactClassDisclosureGateContract` (in `ToolUp.Platform.Tests`) states the capability's laws against the
implementation's own row form over the same heads:

1. a class verdict never admits what the row form would refuse;
2. an admitted verdict writes the row form's audit rows, and one sent to the heads writes none;
3. under a composed budget a class verdict is charged or declined, never skipped: sent to the heads, it
   asks the ledger nothing; admitted over heads the row form charges, it charges too.

It is bound over the platform gate in each configuration the browse composes: the base gate, a taint
configuration, an inert one with a contributing party, a purpose taxonomy with a claim the browse serves
and one it refuses, the viewer-aware facet for a member and for an admin, and a composed budget.

## What it costs

Measured against PostgreSQL 17 in a container on the same machine, as Phase 1658 measured it: a daily
brand-totals view (12 brands of 200 skus, one additive metric, 364 days, a point per brand and day), the
input written outside the timed section, two warm-up reads, then the median of five.

| Heads | Path | What the read held | Facts decoded | Median | Allocated |
|---|---|---|---|---|---|
| 873,600 | store's groups, Phase 1658 | 4,368 groups and 1 class | 1 | 2,617.2 ms | 114.5 MB |
| | store's groups, this change | 4,368 groups and 1 class | 0 | 4,675.2 ms | 114.8 MB |
| | heads, this change | 873,600 heads | 0 | 45,761.4 ms | 23,826.1 MB |

The server still holds the groups and one row per metric and classification, not an id per head, and
allocates what it did. It decodes no fact now: the gate judges the class from its classification rather
than reading the representative. The time was measured against a database shared with other work, as
1658's was, and moves between runs; the allocation is the stable figure.

## What a consumer does

Nothing, to keep the behaviour. A deployment that composes its own gate keeps reading the heads, as it
did. To let such a gate serve a store's grouped read, the held gate the browse resolves
(`IHeldFactDisclosureGate`) implements `IFactClassDisclosureGate` too, and binds
`IFactClassDisclosureGateContract.tests` over it.
