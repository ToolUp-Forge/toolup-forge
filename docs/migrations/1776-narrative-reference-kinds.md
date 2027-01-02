# A narrative declares which reference kinds it may cite, and the gate refuses the rest

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** `ToolUp.Platform.Core`, `ToolUp.Platform.Server`, `ToolUp.Facts.Server`, `ToolUp.AI.Server`. Breaking (rides `0.57.0`).

**Affected:** deployments composing `IModelledFactStore` or custom `ICitableReferenceKind` implementations whose grounded narratives cite `mfact:` or `<kind>:` references without declaring those kinds on `GroundedNarrativeDefinition`, exhaustive F# matches over `GroundingOffenceReason`, and code constructing `GroundedNarrativeDefinition` or `GroundingCheckOptions` record literals.

## Design decisions and release classes

1. **How a definition states its citable reference kinds.**
   - `GroundedNarrativeDefinition` (`ToolUp.Platform.Server`) gains `ReferenceKinds: Set<string>`, carried to the gate via `GroundingCheckOptions.Narrative: GroundingNarrative option` (`{ Key: string; ReferenceKinds: Set<string> }`). Observed Facts (`"fact"`, cited by bare Fact id) are always included.
   - `GroundedNarrativeDefinition.withCitableReferenceKinds (kinds: string list)` adds non-Fact kinds (`"mfact"`, or a registered `ICitableReferenceKind.Kind` such as `"calendar"`) alongside `defaultReferenceKinds`. `GroundedNarrativeDefinition.withReferenceKinds (kinds: string list)` sets the exact set admitted alongside `"fact"` when a narrative must also exclude `"calc"`, `"fcst"`, `"view"`, or `"knowledge"`. `GroundedNarrativeDefinition.reword` preserves `ReferenceKinds`, so saved prompt overrides cannot widen what a narrative may cite.
   - *Alternatives and reversal cost:* overloading `ModelledRunModePolicy` was rejected because it lives in `ToolUp.Facts.Server`, is deployment-wide per surface rather than per narrative key, and governs only modelled run modes; filtering tools alone was rejected because projections or model prose can still emit `<kind>:` tokens. Carrying `Set<string>` on the definition and `GroundingNarrative option` on `GroundingCheckOptions` keeps `ToolUp.Platform.Server` decoupled from `ToolUp.Facts.Server`; changing either record field later is a breaking record change.
2. **The default for a definition that states none.**
   - `GroundedNarrativeDefinition.defaultReferenceKinds` (`GroundedNarrativeDefinition.create`) is `set [ "fact"; "calc"; "fcst"; "view"; "knowledge" ]`: observed Facts, deterministic or fitted derivations over observed Facts (`calc:`, `fcst:`, `view:`), and context-only knowledge passages (`knowledge:`, which ground no figure).
   - Published model outputs (`"mfact"`, in `IModelledFactStore`) and custom `ICitableReferenceKind`s are **excluded by default**: composing a modelled fact store for one report or for the chat assistant no longer opens `mfact:` citations on sibling reports.
   - Under `GroundingCheckOptions.none` and `INarrativeGroundingGate.Check`, `Narrative` is `None`, leaving bare document checks against all composed kinds unchanged.
3. **The gate refusal, where it runs, and run tool/instruction alignment.**
   - `GroundingOffenceReason.UndeclaredReferenceKind of narrativeKey: string * kind: string * reference: string` (`ToolUp.Platform.Core`) carries the narrative's `Key`, the refused `kind` prefix, and the cited `reference` (never the value), worded by `GroundingOffenceReason.describe` as `"reference '<reference>' names kind '<kind>', which narrative '<narrativeKey>' does not declare as a citable reference kind"` (`NarrativeOffenceClass.MisattributedReference`).
   - Enforced in `NarrativeGrounding.judgeWith` and `FactNarrativeGroundingGate` (which also skips store reads for undeclared kinds) across the draft check, requested projection checks, repair rounds, late-stage settlement, and `CertifyWith` certificate sealing. Dropping the citation while keeping the number in repair is refused as `UnreferencedNumber` or `MetricWithoutReference`.
   - `GroundedNarrativeRun.systemPrompt` states the narrative's admitted reference kinds (`referenceKindsRule`), and `GroundedNarrativeRunner` (`admitsTool` / `toolReferenceKind`, plus `sourceForKind` for custom `IGroundedNarrativeToolSource` tools) withholds any tool (`query_modelled_facts`, `list_modelled_fact_models`, `calculate`, `forecast`, `forecast_with_model`, `read_knowledge`) that yields or lists only a refused kind.
4. **Release class per surface.**
   - **Breaking (`0.57.0`):** `ToolUp.Platform.Core` (new `GroundingOffenceReason.UndeclaredReferenceKind` union case), `ToolUp.Platform.Server` (`GroundedNarrativeDefinition.ReferenceKinds` and `GroundingCheckOptions.Narrative` record fields, `FS0764`), `ToolUp.Facts.Server` and `ToolUp.AI.Server` (default refusal of undeclared `mfact:` / custom `<kind>:` citations and withholding of tools for refused kinds on narrative runs).

## Migration

```fsharp skip=fragment
// Exhaustive matches add:
| GroundingOffenceReason.UndeclaredReferenceKind(narrativeKey, kind, reference) -> ...

// Opt a narrative into published model outputs (mfact:), while sibling narratives keep the default:
let executiveBriefing =
    GroundedNarrativeDefinition.create "executive-briefing" "Executive briefing" "analytics" "narrator" "Executive briefing" "Summarise actuals and modelled contributions." sections
    |> GroundedNarrativeDefinition.withCitableReferenceKinds [ ModelledFactCitation.ReferenceKind ]
```
