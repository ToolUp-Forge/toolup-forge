# Phase 1636: `DocumentAttributed` vs `FactVerified` provenance and `StrictFactOnly`

## Summary

Under `AnswerGateStrict`, RAG answers quoting figures from uploaded documents or notes (such as a notice period or fee cap in a cited contract) were previously withheld whenever no structured `Fact` matched the numeral.

This change separates grounded Fact / calculation provenance from document-citation prose provenance across `ToolUp.AI.Core`, `ToolUp.AI.Server`, and `ToolUp.AI.Client`:

1. **New provenance classifier (`ToolUp.AI.Core`):**
   - `NumberVerificationClass` (`FactVerified | CalculationVerified | DocumentAttributed of chunkId: string | Unverified`) with `tryOfAdmission` and `tryOfVerifiedNumber`.
   - `AdmissionClass.DocumentCitation of chunkId: string` (wire label `"document-attributed"`), recorded in `VerifiedNumber.AdmittedBy` without changing `VerifiedNumber`, `AnswerVerification`, or `ConversationMessage` record shapes.
   - `AnswerVerification.documentAttributed`, `hasDocumentAttributed`, and `documentAttributedChunkIds`.
2. **Citation-bound document admission (`ToolUp.AI.Server`):**
   - `AnswerVerifier.AdmittedChunk`, `AnswerVerifier.admittedChunks`, `IAnswerPassageVerifier`, `NumericFidelity.verifyTurnWithPassages`, and `AnswerVerifier.runVerificationStageForTurnWithPassages`.
   - `AIAssistantHandler.verifyAnswer` joins `context.Input.Chunks` (full admitted passage text) with `turn.Contribution.RetrievedSources` (`ChunkOrigin`) by `ChunkId`, preserving prompt order so canonical citation markers never shift when a chunk is ineligible.
   - Outside `StrictFactOnly`, a numeral not admitted by Facts or existing non-document classes is admitted as `DocumentCitation chunkId` only when its sentence carries a valid canonical citation marker (`[¹]`–`[⁹]`, `[10]`–`[99]`, or ASCII `[1]`–`[9]`) referencing a gate-passed `Document` or `Note` chunk whose unwrapped passage body literally contains that exact canonical numeral (no rounding, matching `%` flag, no conflicting currency glyph).
   - `Narrative`, `AIContext`, `Conversation`, `Other`, unknown-origin, and non-gate-passed chunks are never admitted. `DocumentCitation` tokens never set `MatchedFactId` or `DerivedFrom`, so they never enter `CitedFactIds` or `ProvenanceChainHead`.
3. **`StrictFactOnly` verifier (`ToolUp.AI.Server`):**
   - `AnswerVerifier.StrictFactOnlyMode` (`"StrictFactOnly"`), `IStrictFactOnlyVerifier`, and `StrictFactOnlyVerifier()`.
   - Compose via `AICompose.withAnswerVerifier AnswerGateStrict (AnswerVerifier.StrictFactOnlyVerifier())` to withhold even validly cited `Document` or `Note` prose numerals unless backed by a `Fact` or another non-document class.
   - `AnswerGateMode` remains unchanged (3 cases: `AnswerGateOff`, `AnswerGateAnnotate`, `AnswerGateStrict`) so the composition profile binding stays unchanged.
4. **Distinct UI badge (`ToolUp.AI.Client`):**
   - `AnswerProvenanceBadge` and `AnswerProvenanceBadge.tryOfVerification` in `AIClientTypes.fs`.
   - `AIAssistantUI.fs` renders an explicit amber provenance badge (*"From document citation (N figure(s)) — not a verified Fact"*) on assistant messages containing `DocumentAttributed` tokens.

## Compatibility and Surface Impact

- **`ToolUp.AI.Core`:** `AdmissionClass` gains the `DocumentCitation of chunkId: string` case (breaking for exhaustive F# matches over `AdmissionClass`, classified `Breaking` by `SemVerBump.fs`; the core draft is already at `0.54.0` for Phase 1749). `NumberVerificationClass` and `AnswerVerification` module helpers are additive. Existing records (`VerifiedNumber`, `AnswerVerification`, `ConversationMessage`, `ModelInput`, `AdmittedPassage`, `Chunk`) are unchanged.
- **`ToolUp.AI.Server`:** Strictly additive (`AdmittedChunk`, `admittedChunks`, `StrictFactOnlyMode`, `IAnswerPassageVerifier`, `IStrictFactOnlyVerifier`, `StrictFactOnlyVerifier`, `verifyTurnWithPassages`, `runVerificationStageForTurnWithPassages`). `AnswerTurn`, `AnswerGateMode`, `IAnswerVerifier`, and `IAnswerTurnVerifier` are unchanged.
- **`ToolUp.AI.Client`:** Strictly additive (`AnswerProvenanceBadge`).

## Action Required

- **Exhaustive matches over `AdmissionClass`:** Add a branch for `DocumentCitation chunkId` (note: persisted JSON payloads carrying `DocumentCitation` decode cleanly on updated readers and omit no existing fields).
- **Regulated quantitative deployments:** Compose `AICompose.withAnswerVerifier AnswerGateStrict (AnswerVerifier.StrictFactOnlyVerifier())` if document-attributed prose figures must remain withheld.
- **Standard RAG deployments using `AnswerGateStrict`:** No composition change is required; cited `Document` and `Note` numerals matching exact canonical values are now admitted as `DocumentCitation` and rendered with the amber document-attributed badge.
