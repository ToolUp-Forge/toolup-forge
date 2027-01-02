// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.AI

open Feliz
open ToolUp.Platform

// ─── Client-only AI assistant branding + slot fills ──────────────
//
// `AIAssistantBranding` (in `Shared/AITypes.fs`) carries `Icon: string`
// because the server's `AIAssistantServerConfig.Branding` nests it and
// must stay wire-friendly. The client side wants a typed
// `Icon: ReactElement` so app composition roots can pass a typed
// `vite-plugin-svgr`-imported component (e.g.
// `ToolUp.AIProviders.Claude.Icons.claude`). Splitting the two types
// keeps each side simple: the server's branding stays in shared types,
// the client's branding lives here in client-only territory.

/// Client-side branding for the AI assistant module and side panel.
/// Carries a typed `ReactElement` for the icon so the sidebar can
/// render the SVG component inline (with `currentColor` cascading
/// from the parent's CSS color). Mirror of the shared
/// `AIAssistantBranding` minus the URL-string Icon.
type AIAssistantClientBranding = {
    /// Display name for the AI module page
    Name: string
    /// Typed icon component (typically a vite-plugin-svgr import)
    Icon: ReactElement
    /// Whether to show the conversation side panel
    ShowSidePanel: bool
}

/// What fills each of the AI companion's shell slots. The
/// assistant family is three slots of the shell's slot table (declared
/// through `ShellSlotFills.Extensions`), so a deployment can empty or
/// replace any of them as it can every built-in: the assistant page, the
/// per-user AI settings, and the platform-admin keys page. Client-only —
/// server-side AI configuration goes through `AIAssistantServerConfig`.
type AISlotFills = {
    /// The AI assistant page. `Configured branding` renames it, sets its
    /// icon and decides whether the conversation side panel shows; the
    /// side panel shows for `Default` and `External`, and never for
    /// `Empty`.
    AIAssistant: SlotFill<AIAssistantClientBranding>
    /// The per-user AI settings page (bring-your-own key, model choice).
    /// Present beside the assistant whatever the deployment's key policy:
    /// under a platform-only policy it renders a managed-by-deployment
    /// notice, so enabling BYOK later is a policy flip, not a module-list
    /// change.
    AISettings: SlotFill<ModuleLabel>
    /// The platform-admin keys page. Its sidebar group's role gate hides
    /// it from non-admin callers.
    PlatformAIKeys: SlotFill<ModuleLabel>
}

/// The AI slots' fills.
module AISlotFills =
    /// The built-in assistant family, each page under its own name.
    let defaults: AISlotFills = {
        AIAssistant = SlotFill.Default
        AISettings = SlotFill.Default
        PlatformAIKeys = SlotFill.Default
    }

    /// The built-in family with the assistant rebranded (its name, its
    /// icon, and whether the side panel shows).
    let configured (branding: AIAssistantClientBranding) : AISlotFills = {
        defaults with
            AIAssistant = SlotFill.Configured branding
    }

    /// No AI page at all, and no side panel.
    let empty: AISlotFills = {
        AIAssistant = SlotFill.Empty
        AISettings = SlotFill.Empty
        PlatformAIKeys = SlotFill.Empty
    }

/// Provenance badge model derived from an assistant message's
/// `AnswerVerification`, distinguishing figures quoted from uploaded
/// document or note citations from `FactVerified` grounded figures.
type AnswerProvenanceBadge = {
    /// Visible badge label.
    Label: string
    /// Hover tooltip detailing the attributed chunk ids and Fact counts.
    Title: string
    /// Distinct chunk ids backing `DocumentAttributed` figures.
    DocumentChunkIds: string list
    /// Number of `DocumentAttributed` tokens in the message.
    DocumentAttributedCount: int
    /// Number of `FactVerified` or `CalculationVerified` tokens in the message.
    FactOrCalculationCount: int
}

/// Helpers for deriving provenance badge content from `AnswerVerification`.
[<RequireQualifiedAccess>]
module AnswerProvenanceBadge =
    /// Return the amber document-attributed badge data when `verification`
    /// contains at least one `DocumentAttributed` figure; `None` otherwise.
    let tryOfVerification (verification: AnswerVerification option) : AnswerProvenanceBadge option =
        match verification with
        | None -> None
        | Some v ->
            let docTokens = AnswerVerification.documentAttributed v

            if List.isEmpty docTokens then
                None
            else
                let docCount = docTokens.Length
                let chunkIds = AnswerVerification.documentAttributedChunkIds v

                let factOrCalcCount =
                    v.Numbers
                    |> List.filter (fun n ->
                        match NumberVerificationClass.tryOfVerifiedNumber n with
                        | Some NumberVerificationClass.FactVerified
                        | Some NumberVerificationClass.CalculationVerified -> true
                        | _ -> false)
                    |> List.length

                let label =
                    if docCount = 1 then
                        "From document citation (1 figure) — not a verified Fact"
                    else
                        $"From document citation ({docCount} figures) — not a verified Fact"

                let chunksNote =
                    if List.isEmpty chunkIds then
                        ""
                    else
                        let joined = String.concat ", " chunkIds
                        $" ({joined})"

                let factNote =
                    if factOrCalcCount = 0 then
                        ""
                    elif factOrCalcCount = 1 then
                        "; 1 other figure verified against Facts or calculations"
                    else
                        $"; {factOrCalcCount} other figures verified against Facts or calculations"

                Some {
                    Label = label
                    Title =
                        $"Quoted from uploaded document or note citation{chunksNote}, not a verified Fact{factNote}."
                    DocumentChunkIds = chunkIds
                    DocumentAttributedCount = docCount
                    FactOrCalculationCount = factOrCalcCount
                }

/// Badge model derived from an assistant message's `AnswerVerification` when
/// at least one verified figure came from a preview model run
/// (`"extendedPreview"` or `"refitPreview"`).
type ModelledPreviewBadge = {
    /// Visible badge label naming the preview count and run mode(s).
    Label: string
    /// Hover tooltip detailing the preview run mode(s) and cited references.
    Title: string
    /// Distinct preview run-mode codes in answer order.
    RunModes: string list
    /// Distinct `mfact:` references backing preview figures in answer order.
    References: string list
    /// Number of verified preview modelled figures in the message.
    PreviewCount: int
}

/// Helpers for deriving preview-model-output badge content from `AnswerVerification`.
[<RequireQualifiedAccess>]
module ModelledPreviewBadge =
    /// Return the preview-model-output badge data when `verification` contains
    /// at least one verified preview modelled figure (`"extendedPreview"` or
    /// `"refitPreview"`); `None` for approved (`"promoted"` / `"frozen"`) or
    /// non-modelled figures.
    let tryOfVerification (verification: AnswerVerification option) : ModelledPreviewBadge option =
        match verification with
        | None -> None
        | Some v ->
            let previews = AnswerVerification.previewModelled v

            if List.isEmpty previews then
                None
            else
                let count = previews.Length
                let modes = AnswerVerification.previewModelledRunModes v

                let refs =
                    previews |> List.map (fun (_, reference, _) -> reference) |> List.distinct

                let modesJoined = String.concat ", " modes

                let label =
                    if count = 1 then
                        $"Includes preview model output (1 figure: {modesJoined})"
                    else
                        $"Includes preview model output ({count} figures: {modesJoined})"

                Some {
                    Label = label
                    Title =
                        $"Verified against unapproved preview model run ({modesJoined}); not yet promoted or frozen."
                    RunModes = modes
                    References = refs
                    PreviewCount = count
                }