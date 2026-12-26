module ToolUp.RAG.RAGPromptBuilder

open ToolUp.Platform
open ToolUp.Platform.Narrative
// Before the vector types, so their `User` / `Team` scope cases win.
open ToolUp.AI
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IRetrievalTracer
open ToolUp.Platform.Infra.IRagTelemetry
open ToolUp.AI.SystemPromptBuilder
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

/// Threshold below which `RAGPromptBuilder.withRetrieval` emits a
/// `KnowledgeRetrievalMiss` diagnostic via `IRetrievalTracer.Miss`.
/// Less than two surviving matches is the cutoff: a single match might
/// be the right answer, but two-or-more is the qualitative signal the
/// corpus has *something* to offer. Below that the team's KB is too
/// thin / noisy / off-topic for the queries it's getting.
let private MissThreshold = 2

// ─── Tool-aware framing ──────────────────────────────

/// A compact, request-independent summary of the tools
/// available to the assistant, derived once at compose time from the
/// deployment's registered tool list. Drives tool-aware retrieval
/// framing: when the deployment has live-interface tools loaded, the
/// framing (and the empty-retrieval message) teach the model that a
/// knowledge-base miss is not the only fallback — "what is on the user's
/// screen right now" is answered by calling the inspection tool, not by
/// the knowledge base. A deployment with no such tools sees the historical
/// knowledge-base-first behaviour unchanged.
type ToolFraming = {
    /// True when the deployment has at least one live-interface tool — a
    /// tool that reads or drives the browser-resident module state the
    /// user is currently looking at, so a question about live on-screen
    /// state is answerable without the knowledge base.
    HasLiveUiTools: bool
}

module ToolFraming =
    /// The zero value: no tools known / no live-interface awareness. The
    /// back-compat `withRetrieval` and any caller that doesn't thread a
    /// tool list use this, so their behaviour is byte-identical to the
    /// knowledge-base-first framing.
    let none = { HasLiveUiTools = false }

    /// A tool counts as a "live-interface" tool when it reads or drives
    /// the user's on-screen module state. Two triggers, both typed
    /// :
    ///
    ///  * `IsLiveInterface = true` — the tool *declares* the capability.
    ///    This is the provider-agnostic opt-in: a host adapter, a
    ///    companion, or a forge-native tool says what it is rather than
    ///    hoping its name matches a convention.
    ///  * `Location = ClientResident` — implied by construction: the
    ///    body runs in the browser against live UI state.
    ///
    /// Server-resident analytical tools — including the `_platform.ai.*`
    /// cross-module read family — are *not* live-interface tools: they
    /// read persisted data, so the knowledge-base-first framing still
    /// applies to them.
    ///
    /// An earlier third arm matched the tool *name* against the
    /// `_platform.ui.` prefix. That coupled forge's own framing to a
    /// naming convention forge never emits — a differently-named
    /// live-interface tool silently missed the framing, and a
    /// server-resident tool that merely happened to carry the prefix
    /// wrongly tripped it. The flag replaces it; no name is inspected.
    ///
    /// The predicate itself is `CompositionManifest.isLiveInterfaceTool`,
    /// so the composition manifest's `LiveInterfaceTools` and this framing
    /// share one definition rather than two that happen to agree.
    let private isLiveUiTool (def: AIToolDefinition) : bool =
        CompositionManifest.isLiveInterfaceTool def

    /// Derive the framing summary from the deployment's full tool list
    /// (the `AIToolDefinition`s aggregated on the base `ServerApp`, which
    /// `RAGCompose` reads at compose time).
    let fromTools (tools: AIToolDefinition list) : ToolFraming = {
        HasLiveUiTools = tools |> List.exists isLiveUiTool
    }

// ─── Source reference deserialisation ────────────────────────────

let private jsonOptions = PlatformJson.options

let private tryDeserialise<'T> (json: string) =
    try
        Some(JsonSerializer.Deserialize<'T>(json, jsonOptions))
    with _ ->
        None

// ─── Citation formatting ──────────────────────────────────────────

/// Treat `SourceReference` opaquely here — deserialise only the fields we
/// care about via dynamic JSON so `RAGPromptBuilder` has no compile-time
/// dependency on `KnowledgeBase.SharedTypes`.
type private SourceFields = {|
    DocumentId: string
    DocumentName: string
    FileType: string
    Location: obj
|}

let private trySource (m: VectorMatch) =
    m.Metadata.TryFind "_source" |> Option.bind tryDeserialise<SourceFields>

/// Citation markers used when injecting retrieved chunks into the system
/// prompt. The model is asked (via the framing preamble) to append these
/// to sentences it grounds in the corresponding chunk; client renderers
/// then highlight them as click-through references to the Sources panel.
/// Falls back to bracketed integers (`[10]`, `[11]`) past the superscript
/// digit set so a freakishly large `TopK` doesn't break the convention.
let private citationMarker (i: int) =
    let supers = [| "[¹]"; "[²]"; "[³]"; "[⁴]"; "[⁵]"; "[⁶]"; "[⁷]"; "[⁸]"; "[⁹]" |]

    if i >= 0 && i < supers.Length then
        supers[i]
    else
        $"[{i + 1}]"

/// Scope-origin annotation for citation headers. `Platform` matches are
/// labelled `(from Platform KB)` so the model can distinguish
/// deployment-curated reference content (the Platform Knowledge
/// Base) from per-team content. Team matches get `(from your team's KB)`.
/// `Deployment` matches use a generic `(from deployment knowledge)`
/// label — this scope is reserved for deployment-wide content seeded
/// outside the Platform KB; same universal-read semantics.
let private scopeOriginLabel (scope: VectorScope) =
    match scope with
    | Platform -> "from Platform KB"
    | Deployment -> "from deployment knowledge"
    | Team _ -> "from your team's KB"
    | User _ -> "from your knowledge base"

/// Format a single `VectorMatch` as a cited context block. The `index`
/// (0-based) drives the citation marker — `[¹]` for the first match,
/// `[²]` for the second, etc. — so the model has a stable handle to
/// cite when it grounds a sentence in the chunk. The scope-origin
/// suffix in parentheses lets the model qualify its answer with the
/// authority level of the citation (deployment-curated vs team-private).
/// The body is the admitted passage's text as the model is shown it
/// (`ModelInput.passageText`), the same text the turn's `ModelInput`
/// records for the chunk.
/// Additive side-data binding for historical `AsOf` and valid-time bounds on
/// a `PromptContext` turn, keyed to `context.RetrievedSources` (mirroring
/// `PromptGrounding`) so `PromptContext` gains no record field.
[<RequireQualifiedAccess>]
module PromptTemporal =

    let private cells =
        System.Runtime.CompilerServices.ConditionalWeakTable<RetrievedSource list ref, RetrievalTemporalBounds ref>()

    /// Attach `bounds` to the turn `context` belongs to.
    let bind (context: PromptContext) (bounds: RetrievalTemporalBounds) : unit =
        let cell =
            cells.GetValue(context.RetrievedSources, (fun _ -> ref RetrievalTemporalBounds.current))

        lock cell (fun () -> cell.Value <- bounds)

    /// Read any `RetrievalTemporalBounds` attached to `context`, defaulting to
    /// `RetrievalTemporalBounds.current`.
    let ofContext (context: PromptContext) : RetrievalTemporalBounds =
        match cells.TryGetValue context.RetrievedSources with
        | true, cell -> lock cell (fun () -> cell.Value)
        | false, _ -> RetrievalTemporalBounds.current

let private formatMatch (index: int) (m: VectorMatch, passage: AdmittedPassage) =
    let originLabel = scopeOriginLabel m.Scope

    let header =
        match trySource m with
        | Some src -> $"{citationMarker index} {src.DocumentName} ({originLabel})"
        | None -> $"{citationMarker index} {originLabel}"

    match NarrativeFacts.RestatementNotice.formatBlock (ModelInput.passageRestatements passage) with
    | None -> $"{header}\n{ModelInput.passageText passage}"
    | Some noticeBlock -> $"{header}\n{noticeBlock}\n{ModelInput.passageText passage}"

// ─── Typed grounding ──────────────────────────────────────────────

/// How a chunk's text is framed for the model. Only text the platform
/// authored is carried verbatim: a committed narrative and the
/// deployment's own standing context. Everything else — an uploaded
/// document, a typed note, an indexed conversation, an origin a producer
/// outside the SDK stamped or none at all — is untrusted.
let private framingOf (m: VectorMatch) : PassageFraming =
    match
        m.Metadata.TryFind ChunkMetadata.OriginKey
        |> Option.map ChunkOrigin.fromMetadataValue
    with
    | Some Narrative
    | Some AIContext -> PlatformAuthored
    | _ -> UntrustedDocument

/// The witness for a chunk the pipeline returned. The pipeline's
/// admission and derived-citation disclosure already decided the chunk is
/// readable by this caller; a returned chunk is that verdict, recorded
/// against the scope the request resolved to, never judged again here.
let private passageOf (scope: ResolvedScope) (m: VectorMatch) : PassageVerdict =
    ModelInput.disclosePassageWithRestatements
        scope
        m.ChunkId
        m.Content
        (trySource m |> Option.map _.DocumentName)
        (framingOf m)
        (RetrievalRestatements.ofMatch m)

/// The disclosed record of a fact the pipeline returned: the pipeline's
/// fact stage released only facts the disclosure gate admitted, in the
/// scope the request resolved to.
let private disclosedFactOf (scope: ResolvedScope) (m: VectorMatch) =
    let factId =
        m.Metadata.TryFind ChunkMetadata.FactIdKey |> Option.defaultValue m.ChunkId

    ModelInput.disclose scope factId m.Content FactDisclosable

// ─── Fact-first framing ───────────────────────────────

/// Whether a match is a resolved fact (the pre-vector stage stamped
/// `_origin = "Fact"`) rather than a similarity chunk.
let private isFactMatch (m: VectorMatch) =
    match m.Metadata.TryFind ChunkMetadata.OriginKey with
    | Some v -> ChunkOrigin.fromMetadataValue v = Fact
    | None -> false

/// Format one resolved fact for the facts block: a `[F<n>]` marker, the
/// metric id, the value rendering (quoted verbatim), and a freshness note
/// carrying the supersession pointer when stale.
let private formatFact (index: int) (m: VectorMatch) =
    let metric =
        m.Metadata.TryFind ChunkMetadata.FactMetricKey |> Option.defaultValue "fact"

    let freshness =
        match m.Metadata.TryFind ChunkMetadata.FactFreshnessKey with
        | Some v when v.StartsWith "Stale:" ->
            let since = v.Substring 6

            match m.Metadata.TryFind ChunkMetadata.FactSupersededByKey with
            | Some s -> sprintf " (STALE as of %s — superseded by fact %s)" since s
            | None -> sprintf " (STALE as of %s)" since
        | _ -> " (current)"

    sprintf "[F%d] %s: %s%s" (index + 1) metric m.Content freshness

/// The facts block prepended ahead of any narrative-chunk context. Carries
/// the instruction contract — numbers are quoted from facts verbatim (the
/// numeric-fidelity gate enforces it). Empty when no facts
/// resolved, so a clause-less turn's prompt is unchanged (GP 11).
let private factsBlock (facts: VectorMatch list) =
    if List.isEmpty facts then
        ""
    else
        let body = facts |> List.mapi formatFact |> String.concat "\n"

        "Verified facts (authoritative — quote these numbers verbatim; do NOT paraphrase, round, or recompute them, and prefer them over any figure appearing in the context passages below):\n\n"
        + body

// ─── Source-record projection ────────────────────────────────────

let private snippet (charLimit: int) (content: string) =
    if isNull content then ""
    elif content.Length <= charLimit then content
    else content.Substring(0, charLimit) + "…"

/// Project a `VectorMatch` into the wire-format `RetrievedSource` the AI
/// client renders in its Sources panel. `_source` carries provenance; the
/// `_origin` and `_locationHint` metadata flags are stamped by the chunk
/// producer so retrieval doesn't have to parse the structured `_source`
/// JSON for either field. `_originalRef` carries the
/// producer-stamped `OriginalDocumentRef` — a `ToolUp.Platform` type, so
/// it deserialises here directly with no producer compile-time edge;
/// chunks without the key (notes, narratives, pre-Phase-103 ingests)
/// surface `OriginalRef = None`, never a rebuilt blob-name guess.
/// Public so contract tests can pin the projection; not otherwise part
/// of the consumer-facing surface.
let toRetrievedSource (charLimit: int) (m: VectorMatch) : RetrievedSource =
    let src = trySource m

    let origin =
        m.Metadata.TryFind ChunkMetadata.OriginKey
        |> Option.map ChunkOrigin.fromMetadataValue
        |> Option.defaultValue (Other "unknown")

    let locationHint = m.Metadata.TryFind ChunkMetadata.LocationHintKey

    let originalRef =
        m.Metadata.TryFind ChunkMetadata.OriginalRefKey
        |> Option.bind tryDeserialise<OriginalDocumentRef>

    // Fact-origin matches carry their id / rendering / metric /
    // freshness / supersession pointer in metadata (stamped by the
    // pre-vector fact-resolution stage). Project them onto the fact
    // fields; a non-fact source leaves every fact field `None`.
    let factId = m.Metadata.TryFind ChunkMetadata.FactIdKey
    let factRendering = m.Metadata.TryFind ChunkMetadata.FactRenderingKey
    let factMetric = m.Metadata.TryFind ChunkMetadata.FactMetricKey

    let factFreshness =
        m.Metadata.TryFind ChunkMetadata.FactFreshnessKey
        |> Option.map (fun v ->
            if v.StartsWith "Stale:" then
                FactStale(v.Substring 6)
            else
                FactFresh)

    let factSupersededBy = m.Metadata.TryFind ChunkMetadata.FactSupersededByKey

    // The chunk producer stamps the source character span it
    // derived the chunk from. Three things can go wrong on the way here and
    // all three land in the same place: the key is absent (a producer that
    // does not know its offsets, or an ingest from before spans), the JSON does not
    // deserialise, or it deserialises into a span that is internally
    // inconsistent (negative start, zero width, a `Text` whose length
    // disagrees with the offsets — including the `null` `Text` a legacy
    // record materialises). Each yields `None`, i.e. the
    // chunk-granular citation. A malformed span is never passed through:
    // downstream it would become a highlight over the wrong region, which is
    // worse than no highlight at all.
    //
    // Note the *stronger* check — that the span still resolves to the same
    // text in the live document — cannot happen here, because retrieval does
    // not hold the original bytes. It belongs to whichever surface fetches
    // the original, via `SourceSpan.resolvesIn`.
    let span =
        m.Metadata.TryFind ChunkMetadata.SpanKey
        |> Option.bind tryDeserialise<SourceSpan>
        // A literal `null` payload deserialises to a null record rather than
        // throwing, so filter it before `sanitise` dereferences `Text`.
        |> Option.filter (fun s -> not (isNull (box s)))
        |> SourceSpan.sanitise

    {
        DocumentId = src |> Option.map _.DocumentId |> Option.defaultValue ""
        DocumentName =
            src
            |> Option.map _.DocumentName
            |> Option.defaultWith (fun () ->
                match m.Scope with
                | Platform -> "Platform knowledge"
                | Deployment -> "Deployment knowledge"
                | Team _ -> "Team knowledge"
                | User _ -> "Your knowledge")
        Snippet = snippet charLimit m.Content
        Score = m.Score
        Origin = origin
        LocationHint = locationHint
        OriginalRef = originalRef
        // Scope drives the Sources-panel authority badge; chunk id is the
        // stable join key between a source and its citation marker. Both
        // are always present on a live VectorMatch — `None` exists only
        // for conversation payloads persisted before the fields existed.
        Scope = Some m.Scope
        ChunkId = Some m.ChunkId
        FactId = factId
        FactRendering = factRendering
        FactMetric = factMetric
        FactFreshness = factFreshness
        FactSupersededBy = factSupersededBy
        Span = span
    }

// ─── Retrieval builder ────────────────────────────────────────────

/// The message injected when knowledge-base retrieval found
/// nothing for the turn. With no live-interface tools the wording is the
/// historical neutral one (byte-identical — a no-UI-tools deployment sees
/// no change). When the deployment *does* have live-interface tools, the
/// empty result is no longer framed as a dead end: the model is told to
/// call the interface inspection tool before concluding it cannot answer,
/// so a "what filters do I have applied?" question resolves via inspection
/// rather than an "I don't have that in the knowledge base" refusal.
let private emptyRetrievalMessage (toolFraming: ToolFraming) : string =
    if toolFraming.HasLiveUiTools then
        "Knowledge-base search ran for this turn and returned no relevant matches. \
         If the user's question is about the live state of the interface they are viewing — the filters currently applied, the current selection, or the values on screen — call the interface inspection tool before concluding you cannot answer, rather than treating this empty result as the final word."
    else
        "Knowledge-base search ran for this turn and returned no relevant matches."

/// Build a `SystemPromptBuilder` that injects retrieved context from the
/// team's knowledge base into the system prompt.
///
/// - Skips retrieval when `ctx.CurrentMessage = None` (graceful no-op for
///   non-message contexts such as system-level prompt construction at startup).
/// - Limits query to the caller's authorised team scope; falls back to
///   Platform + Deployment when the caller has no team.
/// - Emits an explicit miss signal when no chunks match, so the model can
///   distinguish "search ran and found nothing" from "no KB exists" — paired
///   with `ragAwarePreamble` in `RAGCompose` to prevent silent hallucination.
/// - Populates `ctx.RetrievedSources` with one `RetrievedSource` per match so
///   `AIAssistantHandler` can attach them to the outbound `ConversationMessage`
///   for the client's Sources panel — without coupling the prompt-builder
///   return type to the wire-format shape.
/// - Applies `RetrievalDefaults` knobs: `TopK`, `Merge`, `MinScore` (drops
///   matches scoring at or below the threshold, in the score space the
///   pipeline returned — `RetrievalScoreSpace`: cosine similarity for a
///   dense-only composition, the pool-normalised `[0, 1]` fused score for
///   the default hybrid one), and `SnippetCharLimit` (controls Sources
///   panel preview length).
/// - Records the post-filter outcome via `IRagTelemetry.RecordRetrieval`
///   when one is supplied so `/health/rag` reflects what the user actually
///   saw (raw pipeline results pre-filter would over-count hits when
///   `MinScore` is gating a noisy corpus).
/// - Emits a `KnowledgeRetrievalMiss` diagnostic via `IRetrievalTracer.Miss`
///   when fewer than `MissThreshold` matches survive the score filter, so
///   admins can spot teams whose KB is too thin for their queries without
///   sampling individual conversations.
///
/// `toolFraming` makes the empty-retrieval message tool-aware:
/// when the deployment has live-interface tools loaded, a knowledge-base
/// miss redirects the model to the interface inspection tool instead of
/// framing the miss as a dead end (see `emptyRetrievalMessage`). Pass
/// `ToolFraming.none` (as the back-compat `withRetrieval` wrapper does) for
/// the historical knowledge-base-first empty message.
///
/// `clausePlanner` is the fact-clause feeder. See
/// `withRetrievalPlanned` below, which this delegates to with no planner,
/// so this entry point never compiles a fact clause.
let rec withRetrievalToolAware
    (defaults: RetrievalDefaults)
    (telemetry: IRagTelemetry option)
    (tracer: IRetrievalTracer option)
    (toolFraming: ToolFraming)
    (pipeline: IRetrievalPipeline)
    : SystemPromptBuilder =
    // Eta-expanded for the same reason `withRetrieval` below is: a
    // point-free delegation reflects as a different arity and trips the
    // public-API baseline gate.
    fun ctx ->
        withRetrievalPlanned defaults telemetry tracer toolFraming None FactClausePlanOptions.disabled pipeline ctx

/// The retrieval builder with the fact-clause feeder attached.
///
/// Everything `withRetrievalToolAware` documents holds; what is added is
/// one stage in front of the retrieval request. When a deployment composed
/// the fact tier, `clausePlanner` is the seam over the answer
/// planner: the user's turn is compiled into (subject, metric, period)
/// clauses, and the first resolvable one populates
/// `RetrievalRequest.FactClause`, so a question naming registered
/// vocabulary gets its facts **pushed** into the prompt — ahead of the
/// chunks, at score 1.0, under the verbatim-quoting contract — without a
/// tool round-trip. Without it, every non-test request leaves the field
/// `None` and the push path is dormant.
///
/// Three properties are load-bearing:
///
/// - **Dormant without the substrate (GP 13).** No planner, or
///   `Enabled = false`, and not a single line below runs: the request is
///   the one `withRetrievalToolAware` always built, no telemetry is
///   recorded, and the composition is byte-for-byte the planner-less one.
/// - **Bounded, and it degrades rather than fails.** The compile
///   can cost a provider round-trip and it sits in front of retrieval,
///   which sits in front of the answering call — so an unbounded compile
///   stalls the user's whole turn. It runs under
///   `FactClausePlanOptions.TimeoutMs`; on overrun *or any exception* the
///   turn proceeds with no clause and a `FactClausePlanTimeout` stage mark
///   is recorded. A push is an enhancement over a path that already works;
///   it must never be able to break it.
/// - **No guessing enters retrieval (GP 9).** The planner refuses
///   unrecognised vocabulary with a typed reason rather than reaching for
///   a nearest match, so a question that resolves nothing produces no
///   clause — not an approximate one.
///
/// The plan id lands in `ctx.PlannedAnswerId` so the answer's provenance
/// recording names the plan computed here instead of recompiling the same
/// question.
and withRetrievalPlanned
    (defaults: RetrievalDefaults)
    (telemetry: IRagTelemetry option)
    (tracer: IRetrievalTracer option)
    (toolFraming: ToolFraming)
    (clausePlanner: IFactClausePlanner option)
    (planOptions: FactClausePlanOptions)
    (pipeline: IRetrievalPipeline)
    : SystemPromptBuilder =
    fun ctx -> async {
        match ctx.CurrentMessage with
        | None -> return ""
        | Some query ->
            // A team caller reads Platform + Deployment + its own team scope;
            // a non-team caller reads Platform + Deployment + its own *user*
            // scope. The `User` leg matters: a non-team caller's own
            // uploads live in `User ctx.Access.UserId`, not the shared
            // `Deployment` scope, so `authorisedScopes` admits only the
            // caller's own chunks and never another user's.
            let scopes =
                match ctx.Access.TeamId with
                | Some teamId -> [ Platform; Deployment; Team teamId ]
                | None -> [ Platform; Deployment; User ctx.Access.UserId ]

            // The fact-clause feeder. Runs BEFORE the request
            // is built, because its whole output is one field on it.
            //
            // The scope handed to the planner is the one the platform's
            // scope resolution minted for this request — never
            // one derived here from `Access`. The planner resolves and gates
            // under it through the fact tier's `ResolvedScope` members, so a
            // pushed clause was resolved in the shard the request resolved
            // to. `principal` is the acting user, so the planner's
            // disclosure gate judges under the same identity
            // the pipeline's egress door will.
            let! planned =
                match clausePlanner with
                | Some planner when planOptions.Enabled -> async {
                    let opts = FactClausePlanOptions.clamp planOptions
                    let sw = System.Diagnostics.Stopwatch.StartNew()

                    // The bound is on the wait, not the work: a compile
                    // whose provider call is still in flight is abandoned.
                    // The guarantee owed to the user is that the turn proceeds.
                    let! outcome =
                        ToolUp.RAG.RetrievalPipeline.Bounded.run
                            (Some opts.TimeoutMs)
                            (planner.PlanClauses(ctx.Scope, ctx.Access.UserId, query))

                    sw.Stop()
                    let elapsedMs = sw.Elapsed.TotalMilliseconds

                    // The mark rides `RecordRetrievalStages` rather than a
                    // new `IRagTelemetry` member: the interface has shipped
                    // implementations outside this repo, and a stage entry
                    // is exactly what this is — one named, timed step of
                    // the retrieval path, surfacing in `/health/rag`'s
                    // per-stage P50/P95 beside the others.
                    let mark (stage: string) =
                        match telemetry with
                        | None -> ()
                        | Some t -> t.RecordRetrievalStages [ stage, elapsedMs ]

                    match outcome with
                    | Ok planned when not (PlannedFactClauses.isEmpty planned) ->
                        mark "FactClausePlan"
                        ctx.PlannedAnswerId.Value <- Some planned.PlanId
                        return planned
                    | Ok _ ->
                        // Ran, resolved nothing. Still worth a mark — the
                        // difference between "the feeder is costing us a
                        // round-trip per turn and never firing" and "the
                        // feeder is off" is otherwise invisible.
                        mark "FactClausePlanEmpty"
                        return PlannedFactClauses.none
                    | Error _ ->
                        // Timeout or planner fault. Never rethrown: the
                        // turn proceeds exactly as a fact-less one would.
                        mark "FactClausePlanTimeout"
                        return PlannedFactClauses.none
                  }
                | _ -> async.Return PlannedFactClauses.none

            let request = {
                RetrievalRequest.create query scopes defaults.TopK defaults.Merge with
                    OriginFilter = defaults.OriginFilter
                    // The clause the planner produced, or
                    // `None` on every turn that planned nothing, which is
                    // byte-identical to a request built with no planner.
                    //
                    // The FIRST clause, because `RetrievalRequest` carries
                    // one: the field is shaped as a single
                    // (subject, metric, period) query and the resolver
                    // seam answers exactly that. A multi-triple question
                    // therefore pushes its leading triple and leaves the
                    // rest to the tool door — a narrowing, not a silent
                    // drop, and the natural place to widen it is the
                    // budgeting work that owns how much fact material a
                    // turn may carry at all.
                    FactClause = List.tryHead planned.Clauses
                    // The fact stage reads in the scope the
                    // platform minted for this request (the one the fact
                    // tools read), never one derived from `ctx.Access`.
                    FactScope = ctx.Scope
                    // The metadata-equality scope for this
                    // turn. This is the wiring that makes `Filters` reachable
                    // from the prompt path at all: the default pipeline
                    // honours the field, but this builder constructs its
                    // own `RetrievalRequest`, so without it the AI panel and
                    // every deployment composing RAG could not scope a
                    // query. The deployment-level bound
                    // (`RetrievalDefaults.Filters`, set via
                    // `RagOptions.withRetrievalFilters`) and the per-request
                    // one (`PromptContext.RetrievalFilters`, arriving from
                    // `AIMessageRequest`) merge here, deployment winning any
                    // shared key. Both `None` ⇒ `None`, so an unscoped turn
                    // is byte-identical to an unfiltered request (GP 11).
                    Filters = RetrievalDefaults.mergeFilters defaults.Filters ctx.RetrievalFilters
                    ActiveModule = ctx.ActiveModule
                    // The prior turns, forwarded so a composed
                    // `IQueryRewriter` can resolve a follow-up query against
                    // them. This is the wiring that makes `History` a live
                    // field rather than a documented one: without it a
                    // multi-turn conversation retrieves as a sequence of
                    // unrelated first turns. `None` on an empty list keeps a
                    // first-turn (or conversation-store-less) request
                    // byte-identical to a history-less one — the pipeline's
                    // rewrite stage matches on `Some (_ :: _)`, so an empty
                    // `Some []` would read the same, but sending `None`
                    // keeps the request value itself unchanged too.
                    History =
                        match ctx.ConversationHistory with
                        | [] -> None
                        | turns -> Some turns
            }

            let temporal = PromptTemporal.ofContext ctx

            let request =
                if RetrievalTemporalBounds.isUnbounded temporal then
                    request
                else
                    RetrievalTemporal.withBounds temporal request

            // The pool carries the space its scores are in; a pipeline that
            // declares none is read in the default composition's space.
            let! pool =
                ScoredPool.retrieve
                    (RetrievalPipeline.RetrievalScoreSpace.ofComposition true false)
                    pipeline
                    request
                    ctx.Access

            let rawMatches = pool.Matches

            // Split resolved facts from similarity chunks. Facts
            // lead the result set (the pipeline merged them ahead); they are
            // exact hits, so the MinScore gate and the KB miss/telemetry
            // classification below apply to CHUNKS only — a fact must never
            // be score-gated, and facts must not inflate KB-quality signals.
            let rawFacts, rawChunks = rawMatches |> List.partition isFactMatch

            // Apply MinScore filter to chunks: a deployment that wants to
            // refuse weak matches drops them here so neither the prompt nor
            // the Sources panel surfaces them — keeps the model and the user
            // aligned. The threshold is read in the space the pool declares.
            let chunks =
                rawChunks
                |> List.filter (fun m -> RetrievalScoreSpace.admits pool.Space defaults.MinScore m.Score)

            let rawTop =
                match rawChunks with
                | top :: _ -> top.Score
                | [] -> 0.0

            let threshold = defaults.MinScore |> Option.defaultValue 0.0

            // Telemetry classifies hit / low-score-miss / empty. A scored
            // recorder reads the chunk pool in its own space, so "returned
            // nothing" (Empty) and "returned only chunks the gate drops"
            // (LowScoreMiss) stay distinct; a plain recorder gets the raw
            // top score and the count that reached the model.
            match telemetry with
            | None -> ()
            | Some(:? RagTelemetry.IScoredRagTelemetry as scored) ->
                scored.RecordScoredRetrieval({ pool with Matches = rawChunks }, defaults.MinScore)
            | Some t -> t.RecordRetrieval(rawTop, chunks.Length, threshold)

            // Miss diagnostic: fewer than `MissThreshold` chunks surviving
            // the gate is the signal the team's KB is too thin / off-topic
            // for the queries it's getting. Emitted via the existing
            // tracer so admin UIs can scan one event source. Facts are not
            // KB chunks, so they don't count towards this signal.
            if chunks.Length < MissThreshold then
                match tracer with
                | None -> ()
                | Some t ->
                    let miss: RetrievalMiss = {
                        QueryHash = ToolUp.RAG.RetrievalTracers.hashQuery query
                        QueryLength = if isNull query then 0 else query.Length
                        Scopes = scopes
                        MatchesAboveMinScore = chunks.Length
                        MinScoreThreshold = threshold
                        TopScore = rawTop
                    }

                    do! t.Miss miss ctx.Access

            // Each surviving chunk with the witness it carries to the turn's
            // model input. A chunk whose witness is refused (one with no
            // chunk id, which could be neither cited nor audited) is shown
            // to neither the model nor the Sources panel.
            let admitted =
                chunks
                |> List.choose (fun m ->
                    match passageOf ctx.Scope m with
                    | PassageAdmitted passage as verdict -> Some(m, passage, verdict)
                    | PassageRefused _ -> None)

            let passages = admitted |> List.map (fun (m, passage, _) -> m, passage)
            let chunks = passages |> List.map fst

            // The typed record of what this prompt is grounded on, reported
            // beside the text so the turn assembles its `ModelInput` from
            // it: each pushed fact with its disclosure, each passage with
            // its admission, both for the scope the request resolved to.
            PromptGrounding.report ctx {
                Facts = rawFacts |> List.map (disclosedFactOf ctx.Scope)
                Passages = admitted |> List.map (fun (_, _, verdict) -> verdict)
            }

            // Sources panel: facts first (they lead the answer), then the
            // surviving chunks — the same order the prompt presents them.
            ctx.RetrievedSources.Value <- (rawFacts @ chunks) |> List.map (toRetrievedSource defaults.SnippetCharLimit)

            if List.isEmpty rawFacts && List.isEmpty chunks then
                return emptyRetrievalMessage toolFraming
            else
                let facts = factsBlock rawFacts

                let chunkContext =
                    if List.isEmpty chunks then
                        ""
                    else
                        let formattedChunks = passages |> List.mapi formatMatch |> String.concat "\n\n"

                        // The standing instruction leads the passages
                        // whenever one of them is framed as untrusted.
                        let instruction =
                            if passages |> List.exists (fun (_, p) -> p.Framing = UntrustedDocument) then
                                PassageFraming.Instruction + "\n\n"
                            else
                                ""

                        let hasPlatform =
                            chunks
                            |> List.exists (fun m ->
                                match m.Scope with
                                | Platform -> true
                                | _ -> false)

                        let hasTeam =
                            chunks
                            |> List.exists (fun m ->
                                match m.Scope with
                                | Team _ -> true
                                | _ -> false)

                        // "your knowledge base" covers both the team leg and
                        // the per-user leg — the non-team caller now retrieves
                        // from its own `User` scope, so "your team's" would
                        // misdescribe the Individual-mode case.
                        let preamble =
                            match hasPlatform, hasTeam with
                            | true, true -> "Relevant context from the Platform KB and your knowledge base"
                            | true, false -> "Relevant context from the Platform KB"
                            | false, _ -> "Relevant context from your knowledge base"

                        $"{preamble}:\n\n{instruction}{formattedChunks}"

                // Facts lead, narrative context follows. Either block may be
                // empty (facts-only or chunks-only); join with a blank line
                // only when both are present.
                return
                    match facts, chunkContext with
                    | "", c -> c
                    | f, "" -> f
                    | f, c -> $"{f}\n\n{c}"
    }

/// Back-compat retrieval builder (pre-Phase-14r shape). Delegates to
/// `withRetrievalToolAware` with `ToolFraming.none`, so the empty-retrieval
/// message and every other behaviour are byte-identical to the historical
/// knowledge-base-first path. Callers that can supply the deployment's tool
/// list (e.g. `RAGCompose`) call `withRetrievalToolAware` directly.
let withRetrieval
    (defaults: RetrievalDefaults)
    (telemetry: IRagTelemetry option)
    (tracer: IRetrievalTracer option)
    (pipeline: IRetrievalPipeline)
    : SystemPromptBuilder =
    // Eta-expanded over `ctx` (rather than a point-free delegation) so the
    // compiled arity matches the pre-Phase-14r `withRetrieval` exactly — a
    // point-free `= withRetrievalToolAware …` would reflect as a 4-arg method
    // returning a function, tripping the public-API baseline gate on an
    // otherwise source-compatible change. Keeps IL-level back-compat.
    fun ctx -> withRetrievalToolAware defaults telemetry tracer ToolFraming.none pipeline ctx