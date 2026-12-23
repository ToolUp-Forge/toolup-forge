# 1533 — A tolerance trigger names a derived figure: a roll-up over declared levels, or a ratio of two measures

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## Decision

**A trigger names the figure it compares with one new field, `ToleranceTrigger.Figure`, a closed union
`ToleranceFigure`:**

| Case | The figure, at each of the two periods |
|---|---|
| `Cell` | each subject's own figure of `Metric`, cell by cell: the form every trigger had |
| `RollUp level` | `Metric` summed to `level`: one figure per subject at that level, the sum of the cells beneath it |
| `Ratio (denominator, None)` | `Metric` over `denominator`, another scalar column of the table, cell by cell |
| `Ratio (denominator, Some level)` | the sum of `Metric` to `level` over the sum of `denominator` to `level` |

**The vocabulary is the one the platform already declares, not a second grammar.**

- *The levels kept* are named by one label of the table's subject hierarchy (`SubjectDefinition.Levels`), the
  vocabulary the table's own `Level` and the `aggregate_metric` tool's `group_by_level` already use. A subject path is
  ordered from the top, so keeping a level keeps every level above it: the figure's subject is the path through that
  level. The level is above the table's own. The table's own level is the cell figure, which has one spelling, `Cell`
  (in the profile, the absent member); a level below the table's is a sum of nothing.
- *Summing* more than one cell is admitted only for a metric declared additive (`Fuaran.Facts.RollUp.Additive`; the
  profile's roll-up kind `additive`, §P2.8.8), the rule `aggregate_metric` already enforces. A ratio's numerator and
  denominator are each held to it when a level is named.
- *A ratio* is the calculation vocabulary's `ratio`: inputs numerator, then denominator. The trigger's `Metric` is the
  numerator, so a cell trigger reads exactly as it did.

A dataset model's measure (`FactTableMeasure`) was considered and not reused: a module declares one only where it
models its tables, a measure is evaluated by a view's pipeline over table slices rather than by the fact store a
trigger reads, and it admits aggregates (`mean`, `median`) that do not compose across a hierarchy. Naming one would
make every derived trigger depend on a declaration it has no other use for.

**A field, not a sibling case.** `ToleranceTrigger` is a record. A sibling case would turn it into a union, and every
construction and every field read would break; a field breaks construction only, and `Cell` is the meaning every
existing trigger had. It is still breaking (a record gaining a field), and so are the changes that follow from it:

- `ToleranceMove.From` and `.To` become `Fact list`: the facts the figure is read from, a cell's one fact or every cell
  a derived figure sums (a ratio's numerator cells, then its denominator's). A derived figure is stated by no one fact.
- `ToleranceReading.Compared` carries, beside the moves, the subjects whose figure is undefined at either period, each
  a sentence. A ratio whose denominator is zero, or absent (no fact, or a recorded gap), is no move, and the reading
  says so: never a division.
- `ToleranceTrigger.read` takes the hierarchy's levels, and `undeclared` and `decorate` take the metric registry, which
  holds the levels and the roll-ups.
- A derived move's change-set entry names the figure and the two periods (`@<instant>`) in place of two facts, and the
  run's `GroundedNarrativeMoveFact` gains `Derived of period`: the run is told which figure moved, for which subject,
  between which periods, and reads the figure through its tools. The payload still carries no figure. A cell move's
  entry is byte for byte what it was.

In the composition profile, the trigger object gains two OPTIONAL members, `denominator` and `level`, after `metric`.
`server-app-host` moves 8.1 → 8.2, additively: no refusal class is added, §P4.24 (`narrative-malformed`) widens, and a
composition without either member encodes byte for byte as before with the same verdict.

**Who:** a composition root that constructs a `ToleranceTrigger`; code that reads a `ToleranceMove`,
`ToleranceReading` or `GroundedNarrativeMoveFact`, or calls `ToleranceTrigger.read`, `undeclared` or `decorate`; and an
evaluator that reduces a composition's `groundedNarrative.triggers`.

**What changes:** every trigger you construct names its figure. `Figure = ToleranceFigure.Cell` keeps the trigger
exactly as it was: the same moves, the same change-set entries, the same jobs.

## The composition root

```diff
 {
     RunKey = "reading-change"
     Table = "sensor.reading"
     Metric = "temperature"
+    Figure = ToleranceFigure.Cell
     Subjects = None
     Comparison = ToleranceComparison.PreviousDelivery
     Tolerance = Tolerance.Relative 0.10m
 }
```

A derived figure names it instead: `Figure = ToleranceFigure.RollUp "region"`, or
`Figure = ToleranceFigure.Ratio("visits", Some "region")`. A summed metric must be declared `RollUp.Additive` and the
table's hierarchy must declare the level, so compose the metric registry the declarations live in (`Grounding`).

## The code that reads a move

A `ToleranceMove` holds `From` and `To` as `Fact list`: match `[ fact ]` where you read the one fact of a cell trigger.
A `ToleranceReading.Compared` is `Compared(moves, undefined)`; the second list says which subjects had no defined
figure, and is empty for a cell trigger. A match on `GroundedNarrativeMoveFact` adds a `Derived period` arm.

## The composition

Nothing to change. An evaluator that mirrors the profile reads the two optional members, `denominator` and `level`,
holds them to §P4.24, and reduces them to `ToleranceTrigger.Figure`: neither is `Cell`, `level` alone is `RollUp`, and
`denominator` is `Ratio` with the level when one is named.

```diff
   "metric": "revenue",
+  "level": "region",
   "comparison": "previousDelivery",
```

## Verify

The build names every construction that lacks `Figure`. A cell trigger's job payload is unchanged. A roll-up trigger's
change set holds `move:<table>:<metric> summed to <level>:<subject>:@<period>->@<period>`. A level the hierarchy does not
declare, a level not above the table's, or a sum of a metric not declared additive fails the `fact-tolerance-triggers`
preflight at startup.

## Rollback

Pin the previous release and remove the `Figure` lines.
