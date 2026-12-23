# The strict answer gate admits four more classes

> **Valid as of SDK 0.50.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.RAG.Server, ToolUp.AI.Core and ToolUp.AI.Server, next release. Two records
gain a field and one closed union gains a case, which breaks a full record literal of either record and a complete
match over the union; everything else is additive.

**Affected:** code that builds a `RetrievedSource` (`ToolUp.Platform.Core`) or an `AnswerVerifier.AnswerTurn`
(`ToolUp.AI.Server`) with a full record literal adds one field; code that matches every `AdmissionClass` case adds one.
A deployment that composes the numeric-fidelity gate in `Strict` sees four kinds of grounded sentence returned whole
where they were withheld, and changes nothing to get them. `Annotate` footnotes fewer figures; `Off`, or no gate, is
unchanged byte for byte.

## What changes

1. **A tool result's own count.** A whole number a fact tool's result in the turn states, counting a noun, admits the
   same number counting the same noun in the answer: "the chart shows 7 points" when the drawing tool said it read
   7 point(s). The class is `ToolResultCount` (label `tool-result-count`), tried after the instruction echo by the
   echo's rule. `AnswerVerifier.toolResultStatedCounts` reads a result's counts and `AnswerTurn.StatedCounts` holds
   them; the assistant handler fills it from the results of tools that declare `ReadFacts`.
2. **A change over retrieved figures.** `RetrievedSource` gains `FactMetric: string option`, projected from the
   `_factMetric` metadata the fact-first stage already stamps, and `scopedFacts` reads it. Two retrieved Facts of one
   metric now yield the same declared comparisons as two a tool returned. The one thing a turn discloses that it did
   not is that metric id, on the source the stream sends and the message stores, beside the fact id and rendering
   already there; the model was already shown it in the prompt's facts block. A payload persisted before the field
   reads it as `None`.
3. **Fiscal labels.** A period label in a fiscal form is `NotAQuantity PeriodLabel`, as the calendar forms are:
   `FY2027`, `FY27`, `FY2026/27`, `fiscal year 2027`, `fiscal period 3` (to 13), `fiscal week 12`, `fiscal month 4`,
   `fiscal quarter 2`, and a part with its year, `Q3 FY27`, `FY2027 P3`, `H1 FY2027`.
4. **A ratio of two metrics.** Two Facts of different metrics have a ratio, `DeclaredComparison Ratio`, stated as a
   plain number and held to `comparisonTolerance` like every comparison: an average order value of £23.75 from revenue
   of £12,400 and 522 orders. `DerivedFrom` names both Facts.

## Migration

```fsharp skip=fragment
// A RetrievedSource literal:
{ source with FactMetric = None }      // or the field in a full literal

// An AnswerTurn literal:
{ AnswerTurn.ofFacts facts with StatedCounts = [] }

// A complete match over AdmissionClass:
| ToolResultCount -> "tool-result-count"
```

## Decisions

- **No tolerance moved.** Each class is a new reading or a new pair under the existing tolerance; none admits a
  number by widening one.
- **A ratio of two metrics only, and only as a plain number.** A difference or a percentage change across units
  compares nothing, and a cross-metric percentage would double the pairs a stray number could match.
- **The fiscal forms are the chat gate's.** They are passed to `GroundingGrammar.isPeriodLabel` as its declared
  patterns, not added to the calendar grammar, so a narrative's period citations are unchanged. A bare `period 3`
  stays a figure: it counts as often as it names.
- **A tool's count is cited from fact tools only,** so a document a search tool returns admits no number.

## Measured

The labelled corpus in `AnswerVerifierTests` gains three ordinary answers and six adversarial ones. Before the change
four of the new ordinary segments were withheld; after it none is, and no adversarial segment passes, old or new.

## Limits

- A ratio is admitted when any two Facts of different metrics bear it out, whichever pair the sentence names.
- A tool's count is matched by number and noun: "2 withheld" admits no "2 points".
