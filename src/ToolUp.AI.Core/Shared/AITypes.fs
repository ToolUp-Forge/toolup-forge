// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.AI

open System
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.VectorKnowledgeTypes

// `ToolParameterSchema` and `AIToolDefinition` (the module-facing tool
// declaration types) live in core at `Shared/ModuleAITypes.fs`; this file
// contains only AI-runtime types (conversation, agent protocol,
// branding/config, assistant API, streaming events).

// ─── Conversation types ──────────────────────────────────────────

/// Who sent a message in a conversation
type ParticipantType =
    | User
    | AIAssistant
    | System

/// Status of a tool call within a conversation
type ToolCallStatus =
    | Pending
    | Running
    | Completed
    | Failed of string

/// Record of a tool call made by the AI within a message
type ToolCallRecord = {
    ToolCallId: Guid
    ToolName: string
    /// JSON-encoded arguments
    Arguments: string
    /// JSON-encoded result, populated after execution
    Result: string option
    Status: ToolCallStatus
}

// ─── Numeric-fidelity verification ───────────────────────────────
//
// The numeric-fidelity answer gate extracts every numeric token from an
// assistant answer, canonicalises it under the metric registry's display
// rules, and verifies it matches a fact in the turn's retrieved set. The
// verdict rides three surfaces: the SSE stream (per-message summary), the
// persisted `ConversationMessage` (history reload), and an audit event per
// unmatched token. Fable-shared because the client renders the verdict as
// inline badges on both the live reply and history reload.

/// Per-token numeric-fidelity verdict.
type NumericVerdict =
    /// One of the declared admission classes admitted the token; the
    /// number's `AdmittedBy` names which.
    | NumberVerified
    /// Facts WERE in scope this turn, but no class admits this token — the
    /// anti-hallucination flag.
    | NumberUnmatched
    /// No facts were in scope this turn and no class admits this token.
    /// `Annotate` leaves its sentence alone; `Strict` withholds it like an
    /// unmatched figure.
    | NoFactsInScope

/// The comparisons the answer gate re-derives from two Facts: of one metric,
/// or, for a ratio, of two.
[<RequireQualifiedAccess>]
type ComparisonKind =
    /// `a - b`.
    | Difference
    /// `(a - b) / b`; of one subject over two ordered periods, `(later -
    /// earlier) / |earlier|` alone.
    | PercentageChange
    /// `a / b`, stated as a plain number: two Facts of one metric, or of two
    /// different metrics (revenue over orders, an average order value).
    | Ratio
    /// `a / b`, stated as a percentage, where `b` is a Fact or an additive
    /// total `a` is one of the inputs of.
    | Share

/// The forms of a token that is not a quantity claim.
[<RequireQualifiedAccess>]
type NonQuantityForm =
    /// Part of a calendar date: `16 November 2026`, `2026-11-16`, `16/11/2026`.
    | CalendarDate
    /// Part of a time of day: `09:30`, `3 pm`.
    | TimeOfDay
    /// A year a temporal word introduces, with no noun counted after it: `in 2025`.
    | YearReference
    /// Part of a period label the calendar recognises (`week 46`, `Q3 2026`),
    /// or one in a fiscal form (`FY2027`, `fiscal period 3`, `Q3 FY27`).
    | PeriodLabel
    /// An ordinal: `1st`, `2nd`.
    | Ordinal
    /// A list item's marker at the start of a line: `1.`, `2)`.
    | ListMarker
    /// A heading's or a section's number: `## 2. Revenue`, `section 3`.
    | SectionNumber

/// The declared class that admitted a number. Every admissible number
/// belongs to exactly one; a number in none is unverified.
type AdmissionClass =
    /// The value of a Fact in scope, at the token's precision.
    | GroundedValue
    /// A total a fact tool computed from Facts in scope, for a metric the
    /// registry declares additive, within its declared tolerance.
    | DerivedTotal
    /// The value of a reference of a kind the deployment registered, which a
    /// tool returned in the turn and which resolved current.
    | CitableReference of reference: string
    /// The value of a published model output (`mfact:`) a tool returned in the
    /// turn, which resolved current under the surface's admitted run modes,
    /// carrying the cited reference and the record's run-mode wire code
    /// (`"promoted"`, `"frozen"`, `"extendedPreview"` or `"refitPreview"`).
    | ModelledReference of reference: string * runMode: string
    /// A comparison the gate re-derived from two Facts in scope: of one
    /// metric, or a ratio of two.
    | DeclaredComparison of comparison: ComparisonKind
    /// A whole number the user's message states, counting the same noun.
    | InstructionEcho
    /// A whole number a fact tool's result in the turn states, counting the
    /// same noun: the tool's own count, cited.
    | ToolResultCount
    /// A whole number equal to what the answer or the turn's results list.
    | StructuralCount
    /// A token that is not a quantity claim at all.
    | NotAQuantity of form: NonQuantityForm
    /// A canonical numeral literally present in a `PassageVerdict`-admitted
    /// `Document` or `Note` chunk cited by the sentence's canonical marker.
    /// Never admitted for `Narrative` prose, and never entered into the
    /// Fact provenance chain head.
    | DocumentCitation of chunkId: string

/// Provenance classification of a numeric token, separating grounded Facts
/// and re-derived calculations from prose figures quoted out of uploaded
/// document or note citations.
[<RequireQualifiedAccess>]
type NumberVerificationClass =
    /// Admitted by a grounded Fact or a current registered citable reference.
    | FactVerified
    /// Admitted by an additive derived total or a re-derived comparison.
    | CalculationVerified
    /// Literally quoted from a `PassageVerdict`-admitted `Document` or
    /// `Note` chunk cited by the sentence. Not a verified Fact.
    | DocumentAttributed of chunkId: string
    /// Admitted by no Fact, calculation, or document citation.
    | Unverified

/// Stable wire labels for an admission class, as the audit row records them.
module AdmissionClass =
    let label (admission: AdmissionClass) : string =
        match admission with
        | GroundedValue -> "grounded-value"
        | DerivedTotal -> "derived-total"
        | CitableReference _ -> "citable-reference"
        | ModelledReference(_, runMode) -> "modelled-reference:" + runMode
        | DeclaredComparison ComparisonKind.Difference -> "comparison:difference"
        | DeclaredComparison ComparisonKind.PercentageChange -> "comparison:percentage-change"
        | DeclaredComparison ComparisonKind.Ratio -> "comparison:ratio"
        | DeclaredComparison ComparisonKind.Share -> "comparison:share"
        | InstructionEcho -> "instruction-echo"
        | ToolResultCount -> "tool-result-count"
        | StructuralCount -> "structural-count"
        | NotAQuantity NonQuantityForm.CalendarDate -> "not-a-quantity:date"
        | NotAQuantity NonQuantityForm.TimeOfDay -> "not-a-quantity:time"
        | NotAQuantity NonQuantityForm.YearReference -> "not-a-quantity:year"
        | NotAQuantity NonQuantityForm.PeriodLabel -> "not-a-quantity:period"
        | NotAQuantity NonQuantityForm.Ordinal -> "not-a-quantity:ordinal"
        | NotAQuantity NonQuantityForm.ListMarker -> "not-a-quantity:list-marker"
        | NotAQuantity NonQuantityForm.SectionNumber -> "not-a-quantity:section-number"
        | DocumentCitation _ -> "document-attributed"

/// One numeric token extracted from an assistant answer together with its
/// verification verdict.
type VerifiedNumber = {
    /// The numeric token exactly as it appeared in the answer text
    /// (e.g. `"£21,800"`, `"-134%"`, `"−1.3"`).
    Token: string
    /// The canonical decimal value the token normalised to, rendered as an
    /// invariant-culture string (percent folded to its fraction, currency /
    /// grouping / unicode-minus stripped). `None` when the token could not
    /// be parsed to a number (defensive — extraction only yields numerics).
    Canonical: string option
    Verdict: NumericVerdict
    /// The content-addressed id of the retrieved fact this token matched,
    /// when `NumberVerified`; `None` otherwise.
    MatchedFactId: string option
    /// When the token verified against a DERIVED value (a total a fact tool
    /// computed by declared arithmetic), the ids of the facts it was computed
    /// from, each itself in the turn's scope; `None` otherwise. The verdict
    /// names the facts, never the tool that summed them. An option rather
    /// than a list so a message persisted before the field existed reads
    /// back as `None` instead of a null list. A re-derived comparison names
    /// its two Facts here too.
    DerivedFrom: string list option
    /// The class that admitted the token, when `NumberVerified`; `None`
    /// otherwise, and on a message persisted before classes were recorded.
    AdmittedBy: AdmissionClass option
}

/// Helpers mapping admission classes and verified tokens onto their
/// provenance classification.
[<RequireQualifiedAccess>]
module NumberVerificationClass =
    /// Map a token's `AdmissionClass` onto its provenance class. Returns
    /// `None` for non-quantity tokens and structural/echo counts, which are
    /// neither verified Facts nor document prose attributions.
    let tryOfAdmission (admission: AdmissionClass) : NumberVerificationClass option =
        match admission with
        | GroundedValue
        | CitableReference _
        | ModelledReference _ -> Some NumberVerificationClass.FactVerified
        | DerivedTotal
        | DeclaredComparison _ -> Some NumberVerificationClass.CalculationVerified
        | DocumentCitation chunkId -> Some(NumberVerificationClass.DocumentAttributed chunkId)
        | NotAQuantity _
        | InstructionEcho
        | ToolResultCount
        | StructuralCount -> None

    /// Map a `VerifiedNumber` onto its provenance class when it is a Fact,
    /// calculation, document citation, or unverified token; returns `None`
    /// for non-quantity tokens, structural/echo counts, and legacy verified
    /// tokens recorded without an `AdmittedBy` class.
    let tryOfVerifiedNumber (number: VerifiedNumber) : NumberVerificationClass option =
        match number.Verdict, number.AdmittedBy with
        | NumberVerified, Some admission -> tryOfAdmission admission
        | NumberVerified, None -> None
        | NumberUnmatched, _
        | NoFactsInScope, _ -> Some NumberVerificationClass.Unverified

/// Per-message numeric-fidelity verdict summary. Rides the SSE stream and
/// the persisted `ConversationMessage`. `Off`-mode turns never produce one
/// (the field stays `None`).
type AnswerVerification = {
    /// Count of tokens with a `NumberVerified` verdict: admitted by a class.
    Verified: int
    /// Count of tokens with a `NumberUnmatched` verdict (the flagged set).
    Unmatched: int
    /// Count of tokens that could not be checked because no facts were in
    /// scope this turn (`NoFactsInScope`).
    Unverifiable: int
    /// Every extracted numeric token with its verdict, in answer order.
    Numbers: VerifiedNumber list
    /// The gate mode that produced this verdict (`"Annotate"` / `"Strict"` /
    /// `"StrictFactOnly"`). `"Off"` never emits an `AnswerVerification` at all.
    Mode: string
}

/// Queries over an `AnswerVerification` verdict.
[<RequireQualifiedAccess>]
module AnswerVerification =
    /// Tokens in `verification` admitted through a `Document` or `Note`
    /// citation rather than a grounded Fact or calculation.
    let documentAttributed (verification: AnswerVerification) : VerifiedNumber list =
        let numbers =
            if isNull (box verification.Numbers) then
                []
            else
                verification.Numbers

        numbers
        |> List.filter (fun n ->
            match n.Verdict, n.AdmittedBy with
            | NumberVerified, Some(DocumentCitation _) -> true
            | _ -> false)

    /// Whether `verification` contains at least one `DocumentAttributed` token.
    let hasDocumentAttributed (verification: AnswerVerification) : bool =
        not (List.isEmpty (documentAttributed verification))

    /// Distinct chunk ids cited by `DocumentAttributed` tokens in
    /// `verification`, in answer order.
    let documentAttributedChunkIds (verification: AnswerVerification) : string list =
        documentAttributed verification
        |> List.choose (fun n ->
            match n.AdmittedBy with
            | Some(DocumentCitation chunkId) when not (String.IsNullOrEmpty chunkId) -> Some chunkId
            | _ -> None)
        |> List.distinct

    /// Whether a run-mode wire code names a preview model run
    /// (`"extendedPreview"` or `"refitPreview"`). `"promoted"` and `"frozen"`
    /// are approved outputs.
    let isPreviewModelRunMode (runMode: string) : bool =
        runMode = "extendedPreview" || runMode = "refitPreview"

    /// Verified tokens in `verification` admitted by a preview model output
    /// (`ModelledReference` with run mode `"extendedPreview"` or
    /// `"refitPreview"`), paired with their reference and run-mode code.
    let previewModelled (verification: AnswerVerification) : (VerifiedNumber * string * string) list =
        let numbers =
            if isNull (box verification.Numbers) then
                []
            else
                verification.Numbers

        numbers
        |> List.choose (fun n ->
            match n.Verdict, n.AdmittedBy with
            | NumberVerified, Some(ModelledReference(reference, runMode)) when isPreviewModelRunMode runMode ->
                Some(n, reference, runMode)
            | _ -> None)

    /// Whether `verification` contains at least one verified figure from a
    /// preview model run (`"extendedPreview"` or `"refitPreview"`).
    let hasPreviewModelled (verification: AnswerVerification) : bool =
        not (List.isEmpty (previewModelled verification))

    /// Distinct preview run-mode codes (`"extendedPreview"`, `"refitPreview"`)
    /// carried by verified modelled tokens in `verification`, in answer order.
    let previewModelledRunModes (verification: AnswerVerification) : string list =
        previewModelled verification
        |> List.map (fun (_, _, runMode) -> runMode)
        |> List.distinct

/// A single message in a conversation
type ConversationMessage = {
    Id: Guid
    ConversationId: Guid
    Participant: ParticipantType
    Content: string
    Timestamp: DateTime
    ToolCalls: ToolCallRecord list
    /// Knowledge-base chunks the agent retrieved when producing this
    /// message. Always `[]` for User and System messages; populated for
    /// AIAssistant messages when retrieval ran and returned matches.
    /// Surfaced verbatim by `AIAssistantApi.GetConversation` so the UI
    /// can render a Sources panel on history reload as well as on the
    /// initial reply.
    RetrievedSources: RetrievedSource list
    /// Multimodal content parts. Empty for plain-text turns
    /// (`Content` carries the full message body). Populated for
    /// multipart turns: providers iterate `Parts` to emit vendor-native
    /// content-block arrays; the conversation-history round-trip
    /// preserves multipart shape so a replayed turn matches what the
    /// model originally received. The export renderer routes through
    /// `AIContentPart.exportPlaceholder` so embedded image bytes never
    /// reach paste-able markdown. A `BlockPart` (a Fuaran-UI
    /// node with the request and read that produced it) persists and
    /// replays here unchanged, and reaches a provider as its text summary.
    Parts: AIContentPart list
    /// Recorded on the first server-persisted message of a
    /// conversation; the conversation's owner. The beacon handler and
    /// `SubmitMessage` reject appends from a caller whose `UserId` does
    /// not match the first message's `CreatedBy` (rejection is gated to
    /// non-empty values for backwards compatibility — older blobs
    /// without the field deserialise to empty and are not gated).
    /// Client-side construction (local debug notes, optimistic user
    /// echo) sets this to `""` — it is authoritative only when the
    /// server writes it.
    CreatedBy: string
    /// The idempotency key of the fast-path beacon that
    /// appended this message, stamped on BOTH synthetic turns of the
    /// pair. The beacon handler scans the tail of the conversation for
    /// this value and no-ops (202) on a repeat, so a page reload
    /// mid-flight, a network blip, or any client retry cannot append the
    /// same synthetic `User + AIAssistant` pair twice. `""` everywhere
    /// else — ordinary agent-loop turns, client-side construction, and
    /// blobs persisted before this field existed (a missing field
    /// deserialises to `null` under `FableConverters` and is read
    /// through `String.IsNullOrEmpty`, so legacy history is untouched;
    /// additive + backward-compatible, GP 11).
    BeaconId: string
    /// Numeric-fidelity verdict for this assistant message.
    /// `None` for user / system turns, for assistant turns produced with
    /// the gate `Off` (the default), and for conversation history
    /// persisted before this field existed — older wire payloads without
    /// the field deserialise to `None` (additive + backward-compatible, GP
    /// 11). Populated only when the answer gate ran in `Annotate` / `Strict`
    /// mode; the client renders it as inline verification badges on both the
    /// live reply and on history reload.
    Verification: AnswerVerification option
}

module ConversationMessage =
    /// A message built on the client: a plain-text turn by `participant` in
    /// `conversationId`, with a fresh id and the current time. `CreatedBy` and
    /// `BeaconId` are `""`, the values a client-built message always carries
    /// (only the server writes them).
    let note (participant: ParticipantType) (conversationId: Guid) (content: string) : ConversationMessage = {
        Id = Guid.NewGuid()
        ConversationId = conversationId
        Participant = participant
        Content = content
        Timestamp = DateTime.UtcNow
        ToolCalls = []
        RetrievedSources = []
        Parts = []
        CreatedBy = ""
        BeaconId = ""
        Verification = None
    }

/// Conversation metadata
type Conversation = {
    Id: Guid
    Title: string option
    CreatedAt: DateTime
    UpdatedAt: DateTime
    MessageCount: int
    /// Per-conversation provider override. When `Some label`, the
    /// server prefers this configured-provider instance unless the
    /// request supplies its own one-off override. Persisted server-
    /// side via `SetConversationOverride` so picker selection
    /// survives reloads. `None` falls back to the account-level
    /// active-provider state.
    OverrideProviderLabel: string option
}

// ─── Paged, searchable conversation listing ──────────────────────

/// One request for a page of the caller's conversations.
///
/// Rows are ordered newest-activity first (`UpdatedAt` descending, ties
/// broken by id), and `Cursor` is a KEYSET cursor over that order rather
/// than an offset: a conversation started while the user is paging sorts
/// ahead of the cursor instead of shifting every later row by one, so
/// "load more" neither repeats nor skips a row.
type ConversationListQuery = {
    /// Case-insensitive substring matched against each conversation's
    /// title and message text. `None`, or a blank string, matches every
    /// conversation.
    Search: string option
    /// The `NextCursor` of the previous page; `None` asks for the first
    /// page. Opaque to the client — pass it back verbatim.
    Cursor: string option
    /// Rows per page. Clamped server-side to
    /// `1 .. ConversationListQuery.MaxPageSize`.
    PageSize: int
}

/// One page of the caller's conversations.
type ConversationPage = {
    /// The page's rows, in listing order.
    Items: Conversation list
    /// Pass back as `ConversationListQuery.Cursor` for the next page;
    /// `None` when this page is the last.
    NextCursor: string option
    /// How many conversations match the query across ALL pages.
    TotalCount: int
}

module ConversationListQuery =
    /// Rows per page when a caller has no preference.
    [<Literal>]
    let DefaultPageSize = 25

    /// Upper bound on `PageSize`; larger requests are clamped to it.
    [<Literal>]
    let MaxPageSize = 100

    /// The first page, unfiltered, at the default size.
    let firstPage: ConversationListQuery = {
        Search = None
        Cursor = None
        PageSize = DefaultPageSize
    }

// ─── Task types ──────────────────────────────────────────────────

/// Status of an AI task submitted by the user
type AITaskStatus =
    | Queued
    | InProgress
    | AITaskCompleted
    | AITaskFailed of string

/// A task submitted to the AI agent
type AITask = {
    TaskId: Guid
    ConversationId: Guid
    Prompt: string
    Status: AITaskStatus
    CreatedAt: DateTime
    CompletedAt: DateTime option
}

// ─── SSE event types ─────────────────────────────────────────────

/// Server-Sent Events for real-time streaming from server to client
type AIStreamEvent =
    | MessageDelta of conversationId: Guid * content: string
    | ToolCallStarted of conversationId: Guid * toolName: string * toolCallId: Guid
    | ToolCallCompleted of conversationId: Guid * toolCallId: Guid * result: string
    | TaskStatusChanged of taskId: Guid * status: AITaskStatus
    | MessageComplete of conversationId: Guid * messageId: Guid
    | StreamError of message: string
    /// The user cancelled the in-flight agent loop via
    /// the `/api/ai/cancel/{taskId}` endpoint. The agent loop
    /// exits cleanly at the next turn boundary. The client
    /// already buffers streaming chunks for display; on this
    /// event it commits whatever's in the buffer to chat history
    /// (rather than discarding it) and clears any watchdog.
    | StreamCancelled of conversationId: Guid
    /// Ask the client to execute a `ClientResident` tool.
    /// The client looks up the tool by name in its local registry,
    /// runs the body (typically dispatching typed `Msg`s into a
    /// module's MVU), and POSTs the result to `/api/ai/tool-result`.
    /// The agent loop is suspended on a `TaskCompletionSource` keyed
    /// by `toolCallId` until that POST arrives (server-side timeout
    /// 90 s; client should set its own watchdog inside that envelope).
    ///
    /// `activeModule` / `activePage` flow from `AIMessageRequest` so
    /// tools that need to act on "whatever the user is currently
    /// viewing" (e.g. `_platform.ui.inspect_active_module`) don't
    /// have to receive that information through the AI's tool args
    /// — the surface that initiated the chat already knows.
    | ClientToolInvoke of
        taskId: Guid *
        toolCallId: Guid *
        toolName: string *
        argsJson: string *
        activeModule: string option *
        activePage: string option
    /// Per-message numeric-fidelity verdict. Emitted once, after
    /// the final assistant text is settled, when the answer gate ran
    /// (`Annotate` / `Strict`). The client renders the verdict as inline
    /// verification badges under the reply. Absent entirely when the gate
    /// is `Off` (the default) — a deployment that never opts in sees an
    /// unchanged event stream byte-for-byte (GP 11 / GP 13).
    | AnswerVerified of conversationId: Guid * verification: AnswerVerification
    /// Ask the user to consent to a cross-module read before
    /// it happens. Emitted by a `_platform.ai.*` tool that is about to
    /// read from `targetModule` in a conversation where the user has not
    /// already allowed it; the tool is suspended on a
    /// `TaskCompletionSource` keyed by `consentId` until the browser
    /// POSTs an `AIConsentDecisionRequest` to `/api/ai/consent`, or the
    /// shared suspended-dispatch timeout fires.
    ///
    /// The payload is FSharp-primitive-only by construction (rule 1 —
    /// identity by value): every field is a `Guid` or a `string`, so no
    /// server type and no live handle crosses the wire, and a non-.NET
    /// client can render the prompt from the JSON alone.
    ///
    /// `intendedQueryKey` is the tool-specific discriminator of what is
    /// about to be read (a query key, a result type, an entity type) and
    /// is `""` when the tool has none. `redactedPayloadPreview` is a
    /// short, length-capped rendering of the model's own arguments —
    /// enough for the user to judge the request, never the module's data,
    /// which has not been read yet.
    | AIConsentRequired of
        taskId: Guid *
        consentId: Guid *
        conversationId: Guid *
        toolName: string *
        targetModule: string *
        intendedQueryKey: string *
        redactedPayloadPreview: string
    /// Ask the user to approve a consequential tool call
    /// before it runs. Emitted by the agent loop's dispatch site when the
    /// deployment's `IToolApprovalPolicy` holds this invocation; the tool
    /// is suspended on a `TaskCompletionSource` keyed by `approvalId`
    /// until the browser POSTs a `ToolApprovalDecisionRequest` to
    /// `/api/ai/tool-approval`, or the shared suspended-dispatch timeout
    /// fires and the invocation is refused.
    ///
    /// The payload is FSharp-primitive-only by construction (rule 1 —
    /// identity by value): every field is a `Guid` or a `string`, so no
    /// server type and no live handle crosses the wire, and a non-.NET
    /// client can render the prompt from the JSON alone.
    ///
    /// `summary` and `detail` are the DEPLOYMENT's own words about the
    /// consequence, from the `ApprovalPrompt` its policy returned — the
    /// SDK cannot know which of a consumer's tools is irreversible.
    /// `redactedArgumentsPreview` is a short, length-capped rendering of
    /// the model's own arguments: what the tool would be called WITH,
    /// never the module's data, which has not been read.
    | ToolApprovalRequired of
        taskId: Guid *
        approvalId: Guid *
        conversationId: Guid *
        toolName: string *
        sourceModule: string *
        summary: string *
        detail: string *
        redactedArgumentsPreview: string
    /// A part a server-resident tool attached to the
    /// assistant turn (a block), emitted when the tool round
    /// that produced it completes, one event per part in tool-call order.
    /// The final assistant message carries the same parts after its text,
    /// in the same order, and the conversation record persists them, so a
    /// reloaded conversation shows each part where the stream placed it.
    /// The part is encoded exactly as the conversation record encodes it.
    | BlockAttached of conversationId: Guid * part: AIContentPart

module AIStreamEvent =
    /// The event's case name: the label a trace entry carries beside the
    /// frame. Written with the type, so a case added to the grammar names
    /// itself here or the compiler refuses the match.
    let kind (event: AIStreamEvent) : string =
        match event with
        | MessageDelta _ -> "MessageDelta"
        | ToolCallStarted _ -> "ToolCallStarted"
        | ToolCallCompleted _ -> "ToolCallCompleted"
        | TaskStatusChanged _ -> "TaskStatusChanged"
        | MessageComplete _ -> "MessageComplete"
        | StreamError _ -> "StreamError"
        | StreamCancelled _ -> "StreamCancelled"
        | ClientToolInvoke _ -> "ClientToolInvoke"
        | AnswerVerified _ -> "AnswerVerified"
        | AIConsentRequired _ -> "AIConsentRequired"
        | ToolApprovalRequired _ -> "ToolApprovalRequired"
        | BlockAttached _ -> "BlockAttached"

// ─── Tool outcomes ───────────────────────────────────────────────
//
// Every way one tool call ends, as one value: the body produced content,
// a gate refused the call before the body ran, or the call faulted. The
// agent loop's safety rails read the value (`ToolOutcome.isError`), and
// the model reads its one rendering (`ToolOutcome.toModel`) — on the
// server and, for a client-resident tool, in the browser, so both sides
// render a fault through the same function. Primitives only, so the
// client tier shares it without importing the server.

/// A gate refused a tool call before its body ran: one case per gate in the
/// order every door runs them (`Gates.admit`), so the value says which gate
/// refused and `ToolOutcome.auditStream` says where the refusal is recorded.
[<RequireQualifiedAccess>]
type ToolRefusal =
    /// g1 — the caller holds no `Read` on the module the call reaches.
    | Unreadable of toolName: string * moduleName: string
    /// g2 — the caller's grant on that module is not live (pending the
    /// subject's acceptance, or its counterparty consent revoked).
    | GrantNotLive of toolName: string * moduleName: string
    /// g3 — the tool's declared effects are outside the deployment's tool
    /// policy; `reason` names the effects.
    | OutsideCeiling of toolName: string * reason: string
    /// g4 — the client-resident allowlist refused the call.
    | AllowlistDenied of toolName: string * reason: string
    /// g5 — the human-in-the-loop approval refused, or was not answered.
    | ApprovalRefused of toolName: string * reason: string
    /// g6 — the module has not opted into the cross-module AI surface.
    | Unqueryable of toolName: string * moduleName: string
    /// g7 — the user did not allow the read from the module.
    | ConsentRefused of toolName: string * moduleName: string * reason: string
    /// Refused before any gate: the call is malformed for where the tool
    /// runs. `reason` is what the model is told.
    | Denied of toolName: string * reason: string

/// Where a refusal is recorded.
[<RequireQualifiedAccess>]
type ToolAuditStream =
    /// The RBAC stream: the caller named a tool on a module it may not read.
    | Unauthorized
    /// The grant guard's own `UnconsentedGrantRefused` row.
    | GrantGuard
    /// The policy-denial stream: a policy the deployment authored (the
    /// ceiling, the allowlist, the approval gate), which also feeds the
    /// sustained-denial rate monitor.
    | PolicyDenial
    /// Not recorded beside the call's own trail: the module's opt-in and the
    /// user's consent are recorded where they are decided.
    | Unrecorded

module ToolAuditStream =
    /// The `SourceModule` an audit row on `stream` is written under.
    let source (stream: ToolAuditStream) : string option =
        match stream with
        | ToolAuditStream.Unauthorized -> Some "_platform.ai.unauthorized_tool"
        | ToolAuditStream.PolicyDenial -> Some "_platform.ai.tool_allowlist_denial"
        | ToolAuditStream.GrantGuard
        | ToolAuditStream.Unrecorded -> None

    /// The `EventType` an audit row on `stream` carries.
    let eventType (stream: ToolAuditStream) : string option =
        match stream with
        | ToolAuditStream.Unauthorized -> Some "UnauthorizedTool"
        | ToolAuditStream.PolicyDenial -> Some "ToolAllowlistDenied"
        | ToolAuditStream.GrantGuard
        | ToolAuditStream.Unrecorded -> None

module ToolRefusal =
    /// The tool the refusal is about.
    let toolName (refusal: ToolRefusal) : string =
        match refusal with
        | ToolRefusal.Unreadable(name, _)
        | ToolRefusal.GrantNotLive(name, _)
        | ToolRefusal.OutsideCeiling(name, _)
        | ToolRefusal.AllowlistDenied(name, _)
        | ToolRefusal.ApprovalRefused(name, _)
        | ToolRefusal.Unqueryable(name, _)
        | ToolRefusal.ConsentRefused(name, _, _)
        | ToolRefusal.Denied(name, _) -> name

    /// The explanation of a module that has not opted into the AI surface,
    /// written for the model: the remedy is a deployment change.
    let notOptedInMessage (moduleName: string) : string =
        $"Module '{moduleName}' has not opted into the cross-module AI surface, so its data cannot be read through the _platform.ai.* tools. This is a deployment-level declaration, not a permission the current user can be granted — do not retry, and do not treat it as PermissionDenied. Use list_accessible_modules to see which modules report queryable: true."

    /// What the model is told about the refusal.
    let reason (refusal: ToolRefusal) : string =
        match refusal with
        | ToolRefusal.Unreadable(_, moduleName) ->
            $"requires Read on module '{moduleName}', which you do not have access to"
        | ToolRefusal.GrantNotLive(_, moduleName) ->
            $"module '{moduleName}' requires a live grant under its declared policy; yours is not currently live"
        | ToolRefusal.Unqueryable(_, moduleName) -> notOptedInMessage moduleName
        | ToolRefusal.OutsideCeiling(_, reason)
        | ToolRefusal.AllowlistDenied(_, reason)
        | ToolRefusal.ApprovalRefused(_, reason)
        | ToolRefusal.ConsentRefused(_, _, reason)
        | ToolRefusal.Denied(_, reason) -> reason

/// How a tool call faulted. Each case renders exactly the text the model
/// has always been shown for it, so the case also fixes where the fault
/// was observed.
[<RequireQualifiedAccess>]
type ToolFault =
    /// The model named a tool the registry does not hold.
    | UnknownTool of toolName: string
    /// The tool body raised, or did not answer in time.
    | Threw of toolName: string * message: string
    /// The arguments did not decode against the tool's parameters.
    | InvalidArguments of toolName: string * detail: string
    /// The tool body checked its own arguments and refused them, answering
    /// with a JSON object of string fields (the `error` field first) — the
    /// body the built-in tools have always returned for a bad argument.
    | ArgumentsRefused of fields: (string * string) list
    /// A client-resident tool's executor raised in the browser.
    | ClientThrew of toolName: string * detail: string
    /// A client-resident tool did not finish inside the browser's watchdog.
    | ClientTimedOut of toolName: string * detail: string
    /// The browser holds no executor for the tool it was asked to run.
    | ClientToolUnregistered of toolName: string * detail: string

/// One tool call's outcome.
[<RequireQualifiedAccess>]
type ToolOutcome =
    /// The body ran and returned this content.
    | Produced of content: string
    /// A gate refused the call; the body did not run.
    | Refused of ToolRefusal
    /// The call faulted.
    | Faulted of ToolFault

module ToolFault =
    /// The fault's discriminator: the `error` token its JSON rendering
    /// carries, or the case's name for a prose rendering.
    let kind (fault: ToolFault) : string =
        match fault with
        | ToolFault.UnknownTool _ -> "UnknownTool"
        | ToolFault.Threw _ -> "ToolThrew"
        | ToolFault.InvalidArguments _ -> "InvalidArguments"
        | ToolFault.ArgumentsRefused fields ->
            fields
            |> List.tryPick (fun (name, value) -> if name = "error" then Some value else None)
            |> Option.defaultValue "InvalidArguments"
        | ToolFault.ClientThrew _ -> "ToolThrew"
        | ToolFault.ClientTimedOut _ -> "ClientWatchdogTimeout"
        | ToolFault.ClientToolUnregistered _ -> "UnknownClientTool"

module ToolOutcome =
    let private hex = "0123456789abcdef"

    /// A JSON string literal, escaping exactly what RFC 8259 requires
    /// (`"`, `\` and U+0000–U+001F) — the escaping the server's JSON
    /// writer applies, so a rendered body is byte-identical to the one
    /// the tools serialised before this rendering existed.
    let private jsonString (s: string) : string =
        let escaped =
            s
            |> String.collect (fun c ->
                match c with
                | '"' -> "\\\""
                | '\\' -> "\\\\"
                | '\b' -> "\\b"
                | '\012' -> "\\f"
                | '\n' -> "\\n"
                | '\r' -> "\\r"
                | '\t' -> "\\t"
                | c when int c < 0x20 ->
                    let code = int c
                    "\\u00" + string hex[code / 16] + string hex[code % 16]
                | c -> string c)

        "\"" + escaped + "\""

    let private jsonObject (fields: (string * string) list) : string =
        let members =
            fields
            |> List.map (fun (name, value) -> jsonString name + ":" + jsonString value)

        "{" + String.concat "," members + "}"

    let private clientEnvelope (kind: string) (toolName: string) (detail: string) =
        jsonObject [ "error", kind; "tool", toolName; "detail", detail ]

    /// The one rendering the model reads for an outcome.
    let toModel (outcome: ToolOutcome) : string =
        match outcome with
        | ToolOutcome.Produced content -> content
        | ToolOutcome.Refused refusal ->
            $"Tool '{ToolRefusal.toolName refusal}' was denied: {ToolRefusal.reason refusal}"
        | ToolOutcome.Faulted fault ->
            match fault with
            | ToolFault.UnknownTool name -> $"Unknown tool: {name}"
            | ToolFault.Threw(name, message) -> $"Tool '{name}' failed: {message}"
            | ToolFault.InvalidArguments(name, detail) -> $"Tool '{name}' received invalid arguments: {detail}"
            | ToolFault.ArgumentsRefused fields -> jsonObject fields
            | ToolFault.ClientThrew(name, detail)
            | ToolFault.ClientTimedOut(name, detail)
            | ToolFault.ClientToolUnregistered(name, detail) -> clientEnvelope (ToolFault.kind fault) name detail

    /// The stream a refusal is recorded on — a function of the value, so no
    /// door chooses it.
    let auditStream (refusal: ToolRefusal) : ToolAuditStream =
        match refusal with
        | ToolRefusal.Unreadable _ -> ToolAuditStream.Unauthorized
        | ToolRefusal.GrantNotLive _ -> ToolAuditStream.GrantGuard
        | ToolRefusal.OutsideCeiling _
        | ToolRefusal.AllowlistDenied _
        | ToolRefusal.ApprovalRefused _ -> ToolAuditStream.PolicyDenial
        | ToolRefusal.Unqueryable _
        | ToolRefusal.ConsentRefused _
        | ToolRefusal.Denied _ -> ToolAuditStream.Unrecorded

    /// Whether the outcome counts as a failed call for the agent loop's
    /// rails. A body that returned no content at all has produced nothing.
    let isError (outcome: ToolOutcome) : bool =
        match outcome with
        | ToolOutcome.Produced content -> isNull content
        | ToolOutcome.Refused _
        | ToolOutcome.Faulted _ -> true

// ─── Client-resident tool result ─────────────────────────────────

/// Payload of the `/api/ai/tool-result` POST. The browser
/// sends this after running a `ClientResident` tool; the server's
/// `ClientToolDispatchRegistry` matches by `ToolCallId` and completes
/// the suspended `TaskCompletionSource` so the agent loop can resume.
type ClientToolResultRequest = {
    /// AITask the original ClientToolInvoke event belonged to. Used
    /// for audit / logging only — registry keying is by ToolCallId.
    TaskId: Guid
    /// Identifies the specific in-flight tool call. The server's
    /// registry has a `TaskCompletionSource<string>` keyed by this
    /// value; matching POSTs complete it.
    ToolCallId: Guid
    /// The tool's JSON result, identical in shape to a server-resident
    /// tool's return value. A browser-side fault is sent as
    /// `ToolOutcome.toModel` renders it, which the agent loop reads back
    /// as the same fault.
    ResultJson: string
}

// ─── Client-resident tool authorization seam ─────────────────────

/// Outcome of a per-invocation authorization check for a
/// `ClientResident` tool. `Allow` is the seam-absent default (GP 13:
/// zero footprint on deployments that never compose the companion that
/// supplies the authorizer).
type ClientToolAuthDecision =
    | Allow
    | Deny of reason: string

/// Generic, companion-agnostic authorization seam for `ClientResident`
/// tool invocations. The agent loop resolves this from DI and consults
/// it immediately before emitting the `ClientToolInvoke` SSE event;
/// absent ⇒ every client-resident invocation is allowed. The
/// implementation is supplied by the companion that owns the
/// client-resident surface, so the AI core stays ignorant of
/// module/field semantics and the client controllable registry is
/// never mirrored server-side.
///
/// Implementations MUST NOT throw — a malformed `argsJson` is a `Deny`,
/// not an exception — and MUST be cheap: this runs on the hot
/// agent-loop path, so it is deliberately synchronous and
/// value-in/value-out (the same sync justification as the documented
/// `IMetricsSink` exception to the async-at-every-boundary rule).
type IClientToolAuthorizer =
    abstract member Authorize:
        toolName: string * argsJson: string * activeModule: string option * activePage: string option ->
            ClientToolAuthDecision

// ─── AI surface ───────────────────────────────────────────────────

/// Which AI surface the user is chatting from. Determines
/// per-turn tool filtering (see `AIToolRegistry.toProviderDef` and the
/// `AISurfaceFilter` declared by each tool in
/// `src/ToolUp.Platform/Shared/ModuleAITypes.fs`).
///
/// `SidePanel` — the lightweight side-panel chat. Mode 1 only; tools
/// declared as `FullPageOnly` are filtered out. Cross-module work
/// happens server-side end-to-end.
///
/// `FullPage` — the full-page AI assistant module. Mode 1 + Mode 2;
/// includes any client-resident UI tools a companion has wired in
/// to drive the active module's UI in front of the user.
type AISurface =
    | SidePanel
    | FullPage

// ─── Request contract ─────────────────────────────────────────────

/// Client → server request when submitting a chat message. A record rather
/// than a tuple so future metadata (selected file, UI location, etc.) can
/// be added without changing the ToolUp.Remoting contract.
type AIMessageRequest = {
    ConversationId: Guid
    Content: string
    /// The module the user was viewing when they submitted the prompt.
    /// Flows to the system prompt builder so the agent can tailor its
    /// response to that module's domain. `None` for prompts submitted
    /// from a non-module context (e.g. the dashboard home).
    ActiveModule: string option
    /// The sidebar page route within the active module when the user
    /// submitted the prompt. `Some "/price-elasticity"`, etc. `None`
    /// for single-page modules or prompts submitted from a non-module
    /// context. Carried alongside `ActiveModule` so `SystemPromptBuilder`
    /// and `AITools` can distinguish pages of the same multi-page module.
    ActivePage: string option
    /// Snapshot of the structured narrative currently shown on the
    /// active page, when the module exposes one via `ProvidesNarrative`.
    /// The built-in `SystemPromptBuilder.currentNarrativeContext`
    /// renders this into a markdown block inside the system prompt
    /// so the agent can answer "what does this page say?" without a
    /// tool call. Reflects the user's last render of the page — not
    /// a canonical store.
    ActivePageNarrative: ToolUp.Platform.Narrative.NarrativeDocument option
    /// Optional per-request provider override. When `Some label`, the
    /// handler resolves the provider via `factory.TryResolveByLabel`
    /// rather than the user's active-label state — lets the UI picker
    /// run a single message against a specific configured instance
    /// without disturbing the account-level active setting. `None`
    /// uses the normal active-provider resolution.
    OverrideProviderLabel: string option
    /// Which AI surface the user submitted from. Drives
    /// per-turn tool filtering — `SidePanel` strips tools declared as
    /// `FullPageOnly`, `FullPage` exposes them.
    /// Defaults to `SidePanel` to keep behaviour conservative for
    /// existing client code that doesn't yet attach the field
    /// (ToolUp.Remoting will see no field on the wire and fall through
    /// to default-record-construction; explicit construction sites
    /// must set this field).
    ///
    /// TRUST MODEL: this is a **client-supplied** field.
    /// Under the default `ServerConfig.AISurfaceDerivation = TrustClient`
    /// the server does not verify it, so a caller can send `FullPage`
    /// from a side-panel context and unlock `FullPageOnly` tools. The
    /// blast radius is bounded — `FullPageOnly` tools are client-resident
    /// and act on the *calling client's own browser/session*, so there is
    /// no cross-user reach, and tenant isolation + the per-call
    /// `IClientToolAuthorizer` gate on the resolved `AccessContext`, never
    /// on `Surface`. Surface gating is a UX affordance, **not** a security
    /// boundary; do not use it to withhold a capability the caller should
    /// not have at all. Deployments that want defence-in-depth set
    /// `AISurfaceDerivation = DeriveFromCookie` to derive the surface from
    /// a signed server-issued capability cookie instead of this field.
    /// See `src/ToolUp.AI/TECHNICAL_GUIDE.md` §"Surface determination &
    /// trust model".
    Surface: AISurface
    /// Per-message metadata-equality filter scoping this
    /// turn's retrieval ("answer from document X only", "only tag=policy").
    /// Threaded onto `PromptContext.RetrievalFilters` by the assistant
    /// handler and merged with the deployment-level `RetrievalDefaults.Filters`
    /// by `RAGPromptBuilder`, which puts the result on
    /// `RetrievalRequest.Filters`. `None` (the default, and what an older
    /// client sending no field deserialises to) leaves the retrieval request
    /// byte-identical to an unfiltered request (GP 11), and the field has no
    /// effect at all on a deployment that composes no RAG prompt builder
    /// (GP 13).
    ///
    /// TRUST MODEL: this is a **client-supplied** field and the server takes
    /// it at face value — deliberately, and unlike `Surface` above, because
    /// a filter can only ever REMOVE candidates. It is AND-combined on top
    /// of the scope set the prompt builder derives server-side from the
    /// resolved `AccessContext`, so no value here reaches a chunk the caller
    /// could not already retrieve: the worst a hostile client achieves is a
    /// worse answer to its own question. It is therefore not a security
    /// boundary in either direction — do not use it to withhold content a
    /// caller should not have at all; that is what scopes are for (GP 4).
    RetrievalFilters: Map<string, string> option
}

// ─── API contract (ToolUp.Remoting) ──────────────────────────────

/// API for conversation/task management (request/response, not streaming).
/// Streaming progress is delivered via SSE, not this API.
type AIAssistantApi = {
    /// Submit a message to a conversation (creates conversation if new).
    /// Anonymous-mode deployments chat with the assistant; per-scope
    /// isolation + the conversation-ownership gate run in the handler.
    // LLM inference is the platform's most expensive
    // per-call path (provider tokens + optional RAG retrieval + tool
    // loops). Conservative per-subject burst cap; dormant until an
    // `IRateLimitStore` is composed.
    [<AllowAnonymous>]
    [<RateLimit(30, RateLimitSeconds.perMinute)>]
    SubmitMessage: AIMessageRequest -> Async<AITask>
    /// Get conversation history
    [<AllowAnonymous>]
    GetConversation: Guid -> Async<ConversationMessage list>
    /// List all conversations for current user/scope, newest activity
    /// first, each row carrying its real title, message count and
    /// timestamps. Prefer `ListConversationsPage` for a
    /// panel: this reads every conversation in the scope.
    [<AllowAnonymous>]
    ListConversations: unit -> Async<Conversation list>
    /// Get available tools
    [<AllowAnonymous>]
    GetAvailableTools: unit -> Async<AIToolDefinition list>
    /// Get task status. `Some` for a task this process accepted within
    /// its retention window, reflecting the last status it emitted
    /// — the polling fallback for a client that missed the
    /// terminal SSE event. `None` for an unknown or expired task id, or
    /// one submitted by a different caller.
    [<AllowAnonymous>]
    GetTaskStatus: Guid -> Async<AITask option>
    /// Delete a conversation
    [<AllowAnonymous>]
    [<Audit "Custom:ConversationDeleted">]
    DeleteConversation: Guid -> Async<Result<unit, string>>
    /// Persist a per-conversation provider override. `Some label`
    /// records the configured-provider instance the agent loop
    /// should prefer for subsequent messages on this conversation;
    /// `None` clears any stored override (subsequent messages fall
    /// back to per-request override or the account-level active
    /// provider). Idempotent.
    [<AllowAnonymous>]
    SetConversationOverride: Guid * string option -> Async<Result<unit, string>>
    /// One page of the caller's conversations, optionally
    /// filtered by a title/content search. See `ConversationListQuery`
    /// for the ordering and cursor contract.
    [<AllowAnonymous>]
    ListConversationsPage: ConversationListQuery -> Async<ConversationPage>
}

// ─── Team conversation visibility ────────────────────────────────
//
// In a team's shared storage every conversation sits in one container, so
// nothing about the storage layout says who may read one. This is the
// declared answer: a per-team level, chosen by the team within the set the
// deployment allows. A conversation's author always sees it; personal
// (non-team) scope is owner-only by construction and is not governed here.

/// Who, besides its author, can see a conversation held in a team's shared
/// storage. A property of the TEAM: the deployment declares the
/// default a team starts with and the levels a team may choose from, and
/// the team's `Owner` chooses within that set.
///
/// The level type itself is `ToolUp.Platform.TeamVisibilityLevel`
/// (`TeamVisible` | `TeamAdmins` | `PlatformAdmins`), shared with team output
/// visibility so a team has one vocabulary for both axes. This
/// name is kept for the conversation axis.
type TeamConversationVisibility = TeamVisibilityLevel

/// The visibility rule. `canSee` is the single place the read
/// rule lives; every read path in the handler filters through it.
module TeamConversationVisibility =
    /// Every level, widest first.
    let all: TeamConversationVisibility list = TeamVisibilityLevel.all

    let private isTeamAdmin (viewerTeamRole: TeamRole option) =
        match viewerTeamRole with
        | Some TeamRole.Owner
        | Some TeamRole.Admin -> true
        | Some TeamRole.Member
        | None -> false

    let private isAuthor (viewer: string) (conversationOwner: string) =
        not (String.IsNullOrEmpty conversationOwner) && viewer = conversationOwner

    /// Whether `viewer` may see a conversation whose stored author is
    /// `conversationOwner`, under `policy`. The author always may. Under
    /// `TeamVisible` any member of the team may (`viewerTeamRole` is
    /// `Some`); under `TeamAdmins` a team `Owner` or `Admin`; under
    /// `PlatformAdmins` a platform admin. A conversation with no recorded
    /// author (persisted before authors were recorded) has no author to
    /// exempt, so only the level decides.
    let canSee
        (policy: TeamConversationVisibility)
        (viewer: string)
        (conversationOwner: string)
        (viewerTeamRole: TeamRole option)
        (viewerIsPlatformAdmin: bool)
        : bool =
        isAuthor viewer conversationOwner
        || (match policy with
            | TeamVisible -> viewerTeamRole.IsSome
            | TeamAdmins -> isTeamAdmin viewerTeamRole
            | PlatformAdmins -> viewerIsPlatformAdmin)

    /// Whether the viewer holds the level's ELEVATED role, the one that may
    /// delete or change another member's conversation: team `Owner` /
    /// `Admin` under `TeamVisible` and `TeamAdmins`, a platform admin under
    /// `PlatformAdmins`.
    let isElevated
        (policy: TeamConversationVisibility)
        (viewerTeamRole: TeamRole option)
        (viewerIsPlatformAdmin: bool)
        : bool =
        match policy with
        | TeamVisible
        | TeamAdmins -> isTeamAdmin viewerTeamRole
        | PlatformAdmins -> viewerIsPlatformAdmin

    /// Whether `viewer` may delete or otherwise change the conversation:
    /// its author always; anyone else only when they can see it AND hold
    /// the level's elevated role.
    let canModify
        (policy: TeamConversationVisibility)
        (viewer: string)
        (conversationOwner: string)
        (viewerTeamRole: TeamRole option)
        (viewerIsPlatformAdmin: bool)
        : bool =
        isAuthor viewer conversationOwner
        || (canSee policy viewer conversationOwner viewerTeamRole viewerIsPlatformAdmin
            && isElevated policy viewerTeamRole viewerIsPlatformAdmin)

    /// Stable name of a level, as a refusal or an audit row names it.
    let name (level: TeamConversationVisibility) : string = TeamVisibilityLevel.name level

    /// The sentence a member reads to know who can see what they type.
    let describe (level: TeamConversationVisibility) : string =
        match level with
        | TeamVisible -> "Every member of this team can see your conversations."
        | TeamAdmins -> "Only you and this team's owners and admins can see your conversations."
        | PlatformAdmins -> "Only you and the platform administrators can see your conversations."

/// The visibility level in force for the caller's active team, as the
/// client shows it.
type TeamConversationVisibilityView = {
    /// False outside a team scope: a personal conversation is visible to
    /// its owner only, and there is no level to show or set.
    InTeamScope: bool
    /// The level in force now.
    Level: TeamConversationVisibility
    /// The levels this deployment lets a team choose from.
    Allowed: TeamConversationVisibility list
    /// The levels THIS caller may select now. Empty when the caller may not
    /// change the level at all.
    Selectable: TeamConversationVisibility list
}

/// Read and set the active team's conversation visibility.
/// Mounted beside `AIAssistantApi`; the team is always the caller's active
/// team, never a request field.
type TeamConversationVisibilityApi = {
    /// The level in force for the caller's active team, and what the caller
    /// may change it to.
    [<AllowAnonymous>]
    GetConversationVisibility: unit -> Async<TeamConversationVisibilityView>
    /// Set the active team's level. Only the team `Owner` may; selecting
    /// `PlatformAdmins`, or leaving it, also needs a platform admin. A level
    /// outside the deployment's allowed set is refused, naming the set.
    [<RequiresClaim "scope">]
    SetConversationVisibility: TeamConversationVisibility -> Async<Result<TeamConversationVisibilityView, string>>
}

// `TeamOutputVisibilityApi` / `TeamOutputVisibilityView` live in the
// platform tier (`ToolUp.Platform`, Platform.Core
// `Shared/Types/TeamOutputVisibility.fs`), beside the per-team policy record
// they read and set, so a deployment without the assistant has them. The
// conversation API above stays here.

// ─── Branding ─────────────────────────────────────────────────────

/// Client-visible branding for the AI assistant module and side panel.
/// Shared between client (UI rendering) and server (`AIAssistantServerConfig`
/// nests it as one field). Intentionally does NOT contain `SystemPromptPrefix`
/// or other server-only behaviour — those live in `SystemPromptBuilder` on
/// the server side, where `AccessContext` is available.
type AIAssistantBranding = {
    /// Display name for the AI module page
    Name: string
    /// Icon path
    Icon: string
    /// Whether to show the conversation side panel
    ShowSidePanel: bool
}

// The client's AI slot fills (`AISlotFills`, with the client-only
// `AIAssistantClientBranding`) live in `ToolUp.AI.Client`: their icon is a
// Fable-only `ReactElement`. Server-side AI configuration uses
// `AIAssistantServerConfig.Branding` (the shared `AIAssistantBranding`).

// ─── Module AI context ────────────────────────────────────────────

/// A module's domain-expert system-prompt contribution. Each module that
/// wants the AI to understand its specialism declares one at compose time;
/// the SDK combines it into the system prompt only when that module is the
/// user's active view. "Private" in the sense that the user never sees it
/// in chat history — it is metadata sent to the model, not a user message.
///
/// Keep these contributions short and factual (typical inputs/outputs,
/// interpretation pitfalls, key jargon). Long prompts cost tokens on every
/// turn. Dynamic contributions (that depend on the module's current model
/// state) are deferred — the static string covers the majority use case
/// without needing to break type erasure.
type ModuleAIContext = {
    /// Must match the module's `ModuleDefinition.Id` (the stable
    /// permission-key identifier, not the display name) so the
    /// active-module lookup works. The client sends
    /// `AIMessageRequest.ActiveModule = Some moduleId` and the server
    /// keys into `moduleAIContextMap` using that id.
    ModuleName: string
    /// System-prompt text injected when this module is active.
    SystemPrompt: string
}
// ─── Provider fallback / failover routing ────────────────────────
//
// `FallbackChain` on every `ProviderProfile` is an ordered list of entry
// labels, "tried left-to-right when the resolved primary fails". These are
// the two things the runtime needs to honour it: the classification of
// WHICH errors justify a re-route, and the shape of the record each
// re-route emits.
//
// Both are Fable-safe (records + a total function over the wire-tier
// `AIProviderError` union), so the client tier can read a failover
// record back off the audit stream without a server-only reference.

/// Which `AIProviderError` values justify advancing to the
/// next entry of a deployment's `FallbackChain`.
module AIProviderFailover =

    /// True when `err` is an OUTAGE: the provider (or the network to
    /// it) is unavailable, so the identical request to a DIFFERENT
    /// provider may well succeed.
    ///
    /// Deliberately a thin recursion over the shipped
    /// `AIProviderError.isRetryable` taxonomy rather than a second
    /// classification — "retry the same provider" and "try another
    /// provider" answer to the same underlying question ("is the
    /// failure about this request, or about this endpoint?"), and two
    /// tables that must agree would eventually not.
    ///
    /// The one place the two differ is `RetriesExhausted`: it is NOT
    /// retryable (the provider's own budget has lapsed — another
    /// attempt at the same endpoint is what just failed repeatedly)
    /// yet it IS the commonest outage signal a chain exists to
    /// survive, so it is unwrapped and judged on the inner cause.
    ///
    /// Everything else is false, and three of them are load-bearing:
    /// - `PermanentClient` — a bad key, a malformed request, a
    ///   content-policy refusal. The same request fails identically
    ///   at the secondary, so re-routing spends a second provider's
    ///   budget to reach the same answer AND masks the misconfiguration
    ///   the operator needs to see. The turn ends.
    /// - `StreamingAborted` — partial content has ALREADY been
    ///   delivered to the user's stream. A re-route would replay the
    ///   answer from the top, duplicating output mid-message.
    /// - `MalformedResponse` / `UnsupportedCapability` /
    ///   `SchemaUnsupported` — the endpoint answered; it is the shape
    ///   of the answer that is wrong. Not an outage.
    let rec isOutageClass (err: AIProviderError) : bool =
        match err with
        | RetriesExhausted(_, inner) -> isOutageClass inner
        | other -> AIProviderError.isRetryable other

/// One recorded failover. Written through `IEventStore`
/// under `AIProviderFailoverRecord.SourceModule` each time the runtime
/// advances a turn from one chain entry to the next, so "the primary
/// was down and the secondary served the turn" is answerable from the
/// audit trail rather than inferred from a latency outlier.
///
/// Carries no key material and no prompt content — provider and model
/// identifiers, the vendor's own error text, and timings only.
type AIProviderFailoverRecord = {
    OccurredAt: DateTime
    /// Storage scope the failing turn belonged to — the same scope key
    /// `AILatencyRecord`s are written under, so the two streams join.
    ScopeId: string
    /// `Capabilities.ProviderName` / `.Model` of the entry that failed.
    FromProvider: string
    FromModel: string
    /// `ProviderProfile` entry label of the chain position advanced TO.
    ToLabel: string
    /// `Capabilities.ProviderName` / `.Model` of the entry advanced to.
    /// Empty when `Resolved` is false — the label no longer names a
    /// usable entry, so there is no provider to name.
    ToProvider: string
    ToModel: string
    /// `AIProviderError.toMessage` of the error that triggered the
    /// re-route, extended with the resolution failure when `Resolved`
    /// is false.
    Reason: string
    /// Wall-clock milliseconds the FAILED attempt consumed. The
    /// per-attempt half of failover latency; the
    /// serving attempt's latency is the `AILatencyRecord` the turn
    /// emits as usual.
    AttemptDurationMs: float
    /// 1-based position within `FallbackChain.Ordered` that was
    /// advanced to, and the chain's length. `ChainPosition =
    /// ChainLength` on the last entry, so "the chain is exhausted" is
    /// readable from a single record.
    ChainPosition: int
    ChainLength: int
    /// False when the chain entry could not be resolved (a stale label,
    /// a missing key). The runtime skips on to the next entry; the
    /// record is still written, because a chain that cannot be walked
    /// is precisely what an operator needs to be told.
    Resolved: bool
}

module AIProviderFailoverRecord =
    /// Reserved `IEventStore` source-module namespace for provider
    /// failover records. Sibling of `AILatencyRecord.SourceModule`;
    /// read back with `ReadBySource(scope, _)`.
    [<Literal>]
    let SourceModule = "_platform.ai.provider_failover"

    /// Reserved `IEventStore` event-type for one recorded failover.
    [<Literal>]
    let EventType = "AIProviderFailover"

// ─── Conversation retention / TTL policy ─────────────────────────

/// Per-scope retention policy for AI conversations.
///
/// A conversation is **expired** when EITHER limit selects it: its last
/// activity is older than `MaxAge`, or it is not among the `MaxCount`
/// most-recently-active conversations of its scope. Both `None` is the
/// default and means retain forever, byte for byte (GP 11): `withConversationRetention` registers no sweep for an
/// inert policy, and `ConversationRetention.sweepContainer` has no code
/// path from an inert policy to a delete.
///
/// "Last activity" is the newest `ConversationMessage.Timestamp` in the
/// UI blob, falling back to the blob's own `LastModified` for an empty
/// conversation. A conversation whose activity cannot be dated at all
/// (unreadable blob AND no metadata) is never purged — an undated row
/// is a repair job, not an expired one.
type ConversationRetentionPolicy = {
    /// Conversations whose last activity is older than this are purged
    /// on the next sweep. `None` = no age limit.
    MaxAge: TimeSpan option
    /// Keep at most this many conversations per scope, newest-activity
    /// first; the rest are purged. `None` = no count limit. A value of
    /// zero or less is read as "keep none" — every conversation in the
    /// scope expires — which is what the literal says, so the policy is
    /// never silently widened; compose validation is where a deployment
    /// that did not mean that is told so.
    MaxCount: int option
    /// Five-field cron expression for the sweep, in the subset
    /// `IJobScheduler` validates (`*`, integers, comma lists, `*/N`).
    /// Defaults to 04:00 daily — off the chat peak, an hour after the
    /// Knowledge Base sweep, and `Minute` precision so the in-process
    /// scheduler accepts it.
    SweepSchedule: string
}

module ConversationRetentionPolicy =
    /// The default: nothing ever expires; daily 04:00 cadence if a limit
    /// is later set.
    let retainForever: ConversationRetentionPolicy = {
        MaxAge = None
        MaxCount = None
        SweepSchedule = "0 4 * * *"
    }

    /// `true` when the policy can never expire anything — neither limit
    /// set. The compose helper reads this to decide whether to register
    /// the sweep job at all, and the sweep reads it to skip the scan.
    let isInert (policy: ConversationRetentionPolicy) : bool =
        policy.MaxAge.IsNone && policy.MaxCount.IsNone

    /// Select the conversations `policy` expires at `now`, given each
    /// conversation's id and last-activity instant. Pure — the sweep
    /// and its tests share this exact selection.
    ///
    /// Age: `now - lastActivity > MaxAge` (strictly older; a conversation
    /// exactly at the limit is kept). Count: everything past the first
    /// `MaxCount` when ordered newest-activity first, ties broken by id
    /// so two runs over the same data expire the same rows. The result
    /// is the union, oldest first, each id once.
    let selectExpired
        (now: DateTime)
        (policy: ConversationRetentionPolicy)
        (conversations: (Guid * DateTime) list)
        : Guid list =
        if isInert policy then
            []
        else
            let byAge =
                match policy.MaxAge with
                | None -> []
                | Some maxAge ->
                    conversations
                    |> List.filter (fun (_, lastActivity) -> now - lastActivity > maxAge)
                    |> List.map fst

            let byCount =
                match policy.MaxCount with
                | None -> []
                | Some maxCount ->
                    conversations
                    |> List.sortBy (fun (id, lastActivity) -> (-lastActivity.Ticks, id))
                    |> List.skip (min (max maxCount 0) conversations.Length)
                    |> List.map fst

            let expired = Set.ofList (byAge @ byCount)

            conversations
            |> List.filter (fun (id, _) -> expired.Contains id)
            |> List.sortBy (fun (id, lastActivity) -> (lastActivity.Ticks, id))
            |> List.map fst