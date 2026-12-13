# The answer gate admits numbers by declared classes

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.Platform.Server, ToolUp.Facts.Server, ToolUp.AI.Core and ToolUp.AI.Server,
next release. Three records gain a field and one type moves assembly, which breaks a full record literal of any of
those records and a reference to the moved type by its old name; everything else is additive.

**Affected:** code that builds a `VerifiedNumber`, an `AnswerVerificationTokenAudit` or an `AIAgentEngine.TurnServices`
with a full record literal adds one field. Code that names `ToolUp.Facts.NarrativeGrounding.NumberMention` by its full .NET name moves to
`ToolUp.Platform.Compose.GroundingGrammar.NumberMention`; F# code that writes `NarrativeGrounding.NumberMention` still
compiles, since the name stays as an abbreviation. A deployment that composes the numeric-fidelity gate in `Strict`
sees fewer sentences withheld, and a quantity claim made with no Facts in scope withheld where it used to pass. One in
`Annotate` sees a footnote only for figures no class admits. One in `Off`, or with no gate, is unchanged byte for byte.

## What changes

1. **The classes.** `NumericFidelity.verifyTurn` tries each number against a closed list of classes, in a fixed order,
   and records the first that admits it on `VerifiedNumber.AdmittedBy` (`ToolUp.AI.Core`): `NotAQuantity form`,
   `GroundedValue`, `DerivedTotal`, `CitableReference reference`, `DeclaredComparison kind`, `InstructionEcho`,
   `StructuralCount`. `AdmissionClass.label` gives the stable label the audit row records. The behaviour of each class
   is in [`docs/ai/api-reference.md`](../ai/api-reference.md#the-answer-gate-the-numbers-it-admits-by-class).
2. **The turn.** `AnswerVerifier.AnswerTurn` carries what the classes beyond a Fact read: the Facts in scope, the
   subject of each, the references that resolved, the user's message and the rows of each table in the turn's tool
   results. `IAnswerTurnVerifier` (which `NumericFidelityVerifier` implements) verifies over it, and
   `runVerificationStageForTurn` is the stage over a turn. `runVerificationStageWithScope` and the older entry points
   delegate to it with `AnswerTurn.ofFacts`. The assistant handler assembles the turn from its tool results with
   `toolResultFacts`, `toolResultSubjects`, `toolResultReferences` and `toolResultCounts`, and resolves references
   with `resolveReferences` through the kinds `TurnServices.ReferenceKinds` holds, which `TurnServices.resolve` reads
   from the container when the turn's services are registered.
3. **No Facts in scope.** Under `Strict` a number no class admits is withheld whether or not Facts were in scope; it
   used to pass when none were. `Annotate` is unchanged there.
4. **A withheld decimal is withheld whole.** A `.` between two digits no longer ends a sentence, so `Strict` withholds
   `£23.75` and its sentence together, where it used to leave `75.` behind.
5. **The audit row names the class.** `AnswerVerificationTokenAudit` (`ToolUp.Platform.Core`) gains
   `AdmittedBy: string option`. The token row omits it when `None`, so a row recorded before the field, or a token no
   class admitted, keeps its stored bytes; the audit wire corpus is unchanged.
6. **One grammar, both gates.** The number grammar the narrative grounding gate reads prose with (`englishNumberWords`,
   `NumberMention`, `mentions`, `echoes`, `singular`, the calendar's period labels) moves from `ToolUp.Facts.Server` to
   `GroundingGrammar` in `ToolUp.Platform.Server`. `NarrativeGrounding`'s functions of those names delegate to it and
   keep their behaviour.
7. **The verified count grows.** A number admitted by a class counts as verified, so `AnswerVerification.Verified`, the
   `toolup.ai.answer.verified` counter and the choice between an `AnswerVerificationPassed` and an
   `AnswerVerificationFlagged` row read the classes too.

## Migration

```fsharp skip=fragment
// A VerifiedNumber literal:
{ Token = t; Canonical = c; Verdict = v; MatchedFactId = id; DerivedFrom = None; AdmittedBy = None }

// An AnswerVerificationTokenAudit literal:
{ Token = t; Canonical = c; Verdict = v; MatchedFactId = id; AdmittedBy = None }

// The moved type, by its new name:
open ToolUp.Platform.Compose
let mention: GroundingGrammar.NumberMention = { Whole = Some 3; Following = [ "category" ] }
```

A custom `IAnswerVerifier` needs no change: the stage asks for `IAnswerTurnVerifier` and falls back to
`IAnswerVerifier.Verify` over the turn's Facts.

## Decisions

- **The grammar moved rather than being copied.** The instruction echo must mean the same thing in a narrative and in
  a chat answer, and two copies would drift. `ToolUp.Platform.Server` is the one assembly both the fact tier and the
  AI tier reference, and it already holds the seam types the two gates share (`ICitableReferenceKind`,
  `GroundingCheckOptions`), so the grammar went there.
- **The structural count applies outright in chat.** A narrative admits a count only at its repair loop's late stage,
  after the model was asked to cite and could not. A chat answer has no repair loop, so there is no later stage to
  wait for, and the count is bounded by what the turn holds: the subjects the answer's grounded values cite, the
  answer's own lists and tables, and the tables its tools returned.
- **No Facts in scope: `Strict` withholds.** A strict gate that passes a quantity claim because there was nothing to
  check it against is not strict. The alternative not taken was to keep passing such numbers and flag them, which is
  what `Annotate` already offers. The classes that need no Fact (a date, the instruction echo, a count of the answer's
  own list) still admit their numbers when none are in scope.
- **Comparable pairs.** Two Facts are comparable when they carry the same metric, whatever subject or period each is
  about; a Fact is also comparable with an additive total it is an input of (a share of the total). A percentage is
  compared only with a percentage change or a share, a plain number with a difference or a ratio.
- **Tolerance.** A comparison agrees when the stated number is within half a unit of its own last stated place of the
  re-derived value: correctly rounded to the precision the number states.
- **Order.** The classes are tried in the order of the table, cheapest and most certain first. Not-a-quantity runs
  first so a date is never matched to a Fact by coincidence of digits. The structural count runs last, after the
  values it counts the subjects of are known.
- **Period labels.** The chat gate reads the calendar's period forms only. A deployment's own period patterns are a
  narrative's grounding policy, and the composed narrative gate uses the default policy too.

## Measured

A labelled synthetic corpus in `AnswerVerifierTests` (16 ordinary answers and 16 adversarial ones) is run through
`Strict`. Before this change, 19 of its 28 segments that hold no unverified figure were wrongly withheld, and 2 of its
16 segments holding an unverified figure passed (both made with no Facts in scope). After it, neither happens, and
the test holds both at zero.

## Limits

- The gate checks values, not attributions: a figure equal to any Fact in scope verifies whatever the sentence says it
  is. A grounded narrative's resolved reference is the stronger check.
- A comparison is admitted when some comparable pair bears it out, whichever pair the sentence names.
- A year after a temporal word is read as a time only when no noun follows it or a pronoun opens the next clause, so
  "in 2025 revenue grew" is withheld under `Strict`.
- A table's rows in a tool result admit their count whatever the answer says the count is of.
