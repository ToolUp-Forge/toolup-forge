# Migration — Phase 1536: a fit's support over a withheld input states no value

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer that matches `FitSupportBreach` exhaustively (it gains a case) or calls
`FitSupport.statement` (it takes the declassified inputs first). Behaviour changes only for a model-backed forecast
over an input its surface withholds and a declassification routine admitted.

## What changed

A Compute fit's support holds the least and greatest training value, or the levels, of every input its score reads.
`forecast_with_model` refused an input outside it naming its value and the bound it crossed, and the grounding
certificate's forecast admission carried every input's range. Once a withheld input can be admitted to the score
through a declassification routine, those are values of a series the surface may not disclose. Now:

- **The check is unchanged.** A value outside the support is refused whether or not the bound is stated; a model is
  never extrapolated.
- **A refusal states no value and no bound for a withheld input.** Where the answering surface withholds the input
  and the routine admitted it, the refusal is `OutsideSupport(line, FitSupportBreach.Withheld(input, direction,
  policies))`: the input, which way it lay (`Below`, `Above`, `UnseenLevel`, `Incomparable`) and the policies it is
  withheld under. `FitSupport.describe` stays the one wording.
- **The certificate states no range and no levels for a withheld input.** The forecast admission's `support`
  attribute states, for an input its `declassified` attribute names, that it lay inside and the policies:
  `spend=inside (withheld under supplier-terms)`.
- **Each surface answers for itself.** The tool answers in the conversation, the gate's re-score at the surface it
  is asked about. An input the conversation may see and a publishing surface withholds is refused with its bound in
  the conversation and without it at the publishing surface.
- **An input the surface may show is stated exactly as before**, with its value, bound and range.

The rule keys on what the disclosure gate admitted at the surface (`DeclassifiedInput`, by metric), never on
anything a caller supplies.

## Public surface

- New: `FitSupportDirection` (`Below`, `Above`, `UnseenLevel`, `Incomparable`).
- `FitSupportBreach` gains `Withheld of input * direction * policies`. `FitSupport.breach` never returns it; an
  exhaustive match adds the case.
- New: `FitSupport.redact (declassified) (breach)`, the breach as a surface withholding those inputs may state it.
- `FitSupport.statement` takes `DeclassifiedInput list` first: `FitSupport.statement [] support` is the earlier
  rendering.

## What a deployment does

Nothing. A deployment that declares no declassification routine for the forecast operation sees no change, and
neither does one whose model inputs are all visible where they are asked for. A consumer that rendered a support
statement itself passes the record's `Declassified` list:

```fsharp skip=fragment
record.Support |> List.map (FitSupport.statement record.Record.Declassified)
```
