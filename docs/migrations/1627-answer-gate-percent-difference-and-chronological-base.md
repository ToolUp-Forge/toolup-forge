# The answer gate states a difference as a plain number and a change over time from its earlier period

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.AI.Server, next release. One record gains a field, which breaks a full record literal of it;
everything else is additive.

**Affected:** code that builds an `AnswerVerifier.AnswerTurn` with a full record literal adds one field. A deployment
that composes the numeric-fidelity gate in `Strict` sees two kinds of figure withheld that were admitted, and one kind
admitted that was withheld, and changes nothing to get them. `Off`, or no gate, is unchanged byte for byte.

## What changes

1. **A difference is never stated as a percentage.** A declared `Difference` is in the metric's own unit, so it admits
   a plain number only (`5`, `£5`). A margin moving from 10% to 15% no longer admits "rose 5%" (it admits "rose 50%",
   the percentage change), and revenue moving from 100 to 105 no longer admits "500%". The API reference already said
   a percentage is compared only with a percentage change or a share; the gate now does.
2. **A change of one subject over two periods is over the earlier period.** `AnswerTurn` gains
   `PeriodStarts: Map<string, DateTime>`, the start of the period each Fact is about, by fact id, and
   `AnswerVerifier.toolResultPeriodStarts` reads it off a fact tool's result (an object carrying a string `factId` and
   an ISO-8601 `periodFrom`); the assistant handler fills it from the results of tools that declare `ReadFacts`, as it
   fills `Subjects`. Where two Facts of one metric carry the same subject and different period starts, the percentage
   change is `(later - earlier) / |earlier|` alone: 100 in January and 80 in February admit "-20%" and "fell 20%", and
   no longer "25%".
3. **An unsigned percentage states a change's magnitude.** "Fell 20%" is a percentage change of -20% written without
   its sign, so an unsigned percentage agrees with a percentage change of either direction. A signed one agrees only in
   its own direction: "+20%" is refused against a fall, "-25%" against a rise. Between two subjects ("Region B is 20%
   below Region A") the change is still re-derived both ways, so both "25% above" and "20% below" are admitted.

## Migration

```fsharp skip=fragment
// An AnswerTurn literal:
{ AnswerTurn.ofFacts facts with PeriodStarts = Map.empty }

// A turn assembled from fact-tool results, as the assistant handler does:
PeriodStarts = results |> List.collect AnswerVerifier.toolResultPeriodStarts |> Map.ofList
```

A turn that carries no period starts keeps the both-ways change of two Facts of one metric, as before.

## Decisions

- **The order comes from the tool, not from the answer.** A retrieved Fact (`RetrievedSource`) carries neither a
  subject nor a period, so a change over two retrieved Facts stays both ways. Only a fact tool's result says which
  period each figure is about.
- **Periods are ordered by their start.** Two Facts of one subject whose periods start on the same instant are not
  ordered, and compare both ways.
- **No tolerance moved.** The magnitude reading admits the same number at the same tolerance that the signed reading
  admitted for the opposite pair.

## Limits

- The gate reads no verb: an unsigned "grew 20%" is admitted against a fall of 20%, as "fell 20%" is.
- A sign is read from a leading minus in the number or a `+` immediately before it; a sign word ("down", "up") is not.
