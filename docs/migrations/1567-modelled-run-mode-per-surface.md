# A modelled figure's run mode is admitted per surface

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** `ToolUp.Platform.Core`, `ToolUp.Platform.Server`, `ToolUp.Facts.Server`, `ToolUp.AI.Core`,
`ToolUp.AI.Server`, `ToolUp.AI.Client`; forge's composition profile `server-app-host` 8.27 (`modelledFacts` §P3.27,
§P2.38). Breaking on the SDK packages (rides `0.57.0`); additive minor on the composition profile (`8.27`).

**Affected:** deployments composing `IModelledFactStore` whose published narratives cite preview model outputs
(`extendedPreview` or `refitPreview`), exhaustive F# matches over `GroundingOffenceReason`, `GroundingResolution`, or
`AdmissionClass`, and code constructing `AnswerVerifier.ScopedReference` record literals.

## Design decisions and release classes

1. **Approved vs preview run modes, and how a surface's admitted run modes are declared.**
   - `Promoted` and `Frozen` are **approved** outputs; `ExtendedPreview` and `RefitPreview` are **previews**
     (`ModelledRunModeAdmission.isApproved` / `isPreview`).
   - Each surface declares `ModelledRunModeAdmission` (`ApprovedOnly | IncludingPreviews`) on `ModelledRunModePolicy`
     (`{ NarrativeRunModes; AssistantRunModes }` in `ToolUp.Facts.Server`), composed via
     `FactsCompose.withModelledRunModes`. An arbitrary subset of run modes was rejected so a surface can never admit
     previews while refusing approved outputs; reversing or widening adds a case to the closed vocabulary.
   - In `server-app-host` 8.27 (additive minor), `modelledFacts` (§P3.27) gains optional members `narrativeRunModes`
     and `assistantRunModes` over the closed vocabulary `approvedOnly` / `includingPreviews` (§P2.38).
2. **The two defaults (`ModelledRunModePolicy.defaults`).**
   - **Published narratives (`NarrativeRunModes` / `narrativeRunModes`):** `ApprovedOnly` (`approvedOnly`) — keeps
     unapproved preview estimates out of published narratives unless the composition opts in.
   - **Chat assistant (`AssistantRunModes` / `assistantRunModes`):** `IncludingPreviews` (`includingPreviews`) — lets
     analysts inspect preview runs in chat while marking them clearly on the surface.
3. **The narrative gate refusal and what it carries.**
   - `GroundingOffenceReason.UnapprovedModelledRunMode of reference: string * runMode: string` (`ToolUp.Platform.Core`)
     carries the cited `mfact:<id>` reference and the record's wire run-mode code (`"extendedPreview"` or
     `"refitPreview"`), never the figure's value (`GroundingResolution.GroundingUnapprovedRunMode` in
     `ToolUp.Facts.Server`; `ICitationDisclosureGate` withholds unapproved preview citations at commit and retrieval).
4. **How the chat verdict carries and shows the run mode.**
   - `AdmissionClass` (`ToolUp.AI.Core`) gains `ModelledReference of reference: string * runMode: string` (audit label
     `"modelled-reference:<runMode>"`), populated via `IModelledCitableReferenceKind` (`ToolUp.Platform.Server`) and
     `AnswerVerifier.ScopedReference.RunMode` (`ToolUp.AI.Server`), keeping `VerifiedNumber`, `AnswerVerification`,
     `ConversationMessage`, and `CitableReference` JSON records backward-compatible.
   - `AnswerVerification` exposes `isPreviewModelRunMode`, `previewModelled`, `hasPreviewModelled`, and
     `previewModelledRunModes`; `ToolUp.AI.Client` adds `ModelledPreviewBadge.tryOfVerification` and renders an inline
     preview badge naming the run mode(s) in `AIAssistantUI` whenever an assistant reply states a verified preview figure.
   - When `AssistantRunModes = ApprovedOnly`, preview `mfact:` records resolve as `CitableReferenceUnresolved` and do
     not verify.
5. **Release class per surface.**
   - **Breaking (0.57.0):** `ToolUp.Platform.Core` (new `GroundingOffenceReason` case), `ToolUp.AI.Core` (new
     `AdmissionClass` case), `ToolUp.AI.Server` (`ScopedReference.RunMode` field), `ToolUp.Facts.Server` (new
     `GroundingResolution` case and default narrative refusal of preview `mfact:` citations).
   - **Additive (0.57.0 / profile 8.27):** `ToolUp.Platform.Server` (`IModelledCitableReferenceKind`),
     `ToolUp.AI.Client` (`ModelledPreviewBadge`), composition profile `server-app-host` `8.27`.

## Migration

```fsharp skip=fragment
// Exhaustive matches add:
| GroundingOffenceReason.UnapprovedModelledRunMode(reference, runMode) -> ...
| AdmissionClass.ModelledReference(reference, runMode) -> ...

// Opt a deployment's narratives into previews, or restrict chat to approved outputs:
app
|> FactsCompose.withModelledFactStore
|> FactsCompose.withModelledFactTools
|> FactsCompose.withModelledRunModes {
    NarrativeRunModes = ModelledRunModeAdmission.IncludingPreviews
    AssistantRunModes = ModelledRunModeAdmission.ApprovedOnly
}
```
