// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.VectorKnowledgeTypes

/// Determines which knowledge store a vector chunk belongs to or is queried from.
/// Scopes are ordered from broadest (Platform) to narrowest (Team). Access is
/// validated at the `IRetrievalPipeline` layer — consumers never call `IVectorStore`
/// directly; they go through the pipeline which enforces that the calling
/// `AccessContext` is permitted to read each requested scope.
type VectorScope =
    /// Cross-team global knowledge. Populated by Platform Admins via
    /// `IPlatformKnowledgeApi.UploadPlatformDocument`. When
    /// `ServerConfig.PlatformKnowledgeBase = Enabled`, universally
    /// readable for authenticated callers; when `Disabled`,
    /// `RetrievalPipeline.authorisedScopes` filters this scope out of
    /// the returned list so existing chunks stay on disk but are
    /// invisible to retrieval. `ListPlatformDocuments` keeps working
    /// either way so admins can pre-populate before flipping the read
    /// switch.
    ///
    /// HARD RULE: only Platform Admins may write to this scope.
    /// Narrative-commit, KB document upload, KB note creation, AI-
    /// context writes, and every other in-app authoring path is
    /// structurally restricted to the caller's `Team teamId` scope
    /// (or session scope in Anonymous / AuthenticatedEphemeral) — no
    /// caller-supplied scope parameter on any team-side endpoint.
    /// The only write surface that targets `Platform` is
    /// `IPlatformKnowledgeApi`, gated server-side by
    /// `AccessContext.canModifyPlatformConfig`.
    | Platform
    /// Per-deployment shared knowledge. Set up for a specific app instance and shared
    /// across all teams on that deployment (e.g. agency house style, approved vendor
    /// lists). Readable by all users; writable by deployment owners.
    ///
    /// HARD RULE: this scope is for genuinely deployment-wide *shared* content
    /// only. Per-user uploads on a non-team surface (Individual mode,
    /// AuthenticatedEphemeral, anonymous sessions) MUST NOT land here — they
    /// belong in `User` so one caller cannot retrieve another's chunks. Routing
    /// per-user content to `Deployment` reintroduces GAP-1 (cross-user KB leak).
    | Deployment
    /// Team-private knowledge. Readable and writable only by members of the named team.
    /// All team-surface `KnowledgeBase` module uploads land here by default.
    | Team of teamId: string
    /// Per-user private knowledge. The vector-layer twin of the `user-{id}`
    /// blob/index container: readable and writable only by the owning caller
    /// (matched by `AccessContext.UserId`). Every non-team KB upload
    /// (Individual mode, AuthenticatedEphemeral, anonymous session) lands here
    /// so per-user isolation carried by the blob container is preserved at the
    /// vector layer too (GP 4). Never a caller-supplied scope — derived
    /// server-side from the resolved `StorageScope` at ingestion and from the
    /// authenticated `AccessContext.UserId` at retrieval.
    | User of userId: string

/// The three renderings of a `VectorScope` and their inverses — the only
/// places a vector scope becomes a string. `key` is the store key every
/// vector store and keyword index persists under (`_rag/{key}/…` blob
/// names, the `scope` column); `container` is the storage container the
/// scope's documents live in, rendered by `ScopeKey.container`;
/// `auditScopeId` is the event-store stream a scope's RAG audit rows are
/// written under. Each is a projection: no other code spells one by hand.
[<RequireQualifiedAccess>]
module VectorScope =

    /// The deployment-wide container: deployment-scoped documents live
    /// here, and a storage scope naming it projects to `Deployment`.
    [<Literal>]
    let DeploymentContainer = "_deployment"

    [<Literal>]
    let private PlatformKey = "platform"

    [<Literal>]
    let private DeploymentKey = "deployment"

    [<Literal>]
    let private TeamKeyPrefix = "team:"

    [<Literal>]
    let private UserKeyPrefix = "user:"

    /// The store key: `platform`, `deployment`, `team:{id}` or `user:{id}`.
    /// Every persisted vector-store and keyword-index name is built from it,
    /// so its bytes never move.
    let key (scope: VectorScope) : string =
        match scope with
        | Platform -> PlatformKey
        | Deployment -> DeploymentKey
        | Team teamId -> TeamKeyPrefix + teamId
        | User userId -> UserKeyPrefix + userId

    /// The scope a store key names: the inverse of `key`, so
    /// `tryOfKey (key s) = Some s` for every scope. `None` for any string
    /// `key` does not produce (`null` included) — the caller decides what a
    /// foreign key means.
    let tryOfKey (storeKey: string) : VectorScope option =
        if isNull storeKey then
            None
        elif storeKey = PlatformKey then
            Some Platform
        elif storeKey = DeploymentKey then
            Some Deployment
        elif storeKey.StartsWith(TeamKeyPrefix, System.StringComparison.Ordinal) then
            Some(Team(storeKey.Substring TeamKeyPrefix.Length))
        elif storeKey.StartsWith(UserKeyPrefix, System.StringComparison.Ordinal) then
            Some(User(storeKey.Substring UserKeyPrefix.Length))
        else
            None

    /// The storage container a principal's scope lives in —
    /// `ScopeKey.container` of its team or user key. `None` for `Platform`
    /// and `Deployment`, which belong to no principal.
    let container (scope: VectorScope) : string option =
        match scope with
        | Team teamId -> Some(ScopeKey.container (ScopeKey.Team(TeamId teamId)))
        | User userId -> Some(ScopeKey.container (ScopeKey.User(UserId userId)))
        | Platform
        | Deployment -> None

    /// The vector scope a storage scope's chunks belong to (GP 4): a team
    /// container is the team's, the deployment container is
    /// deployment-wide, and every other container (`user-{id}`, a session,
    /// an unparseable shape) is one caller's own `User` scope keyed by the
    /// scope id. Never `Platform`: only the platform knowledge API writes
    /// there, so no storage scope projects to it.
    let ofContainer (scope: StorageScope) : VectorScope =
        match StorageScope.tryTeamId scope with
        | Some teamId -> Team teamId.Value
        | None when scope.Container = DeploymentContainer -> Deployment
        | None -> User scope.ScopeId

    /// The event-store stream every RAG audit row for `scope` is written
    /// under (the retrieval trace and miss, the over-length-query refusal,
    /// the re-embedding run, the vacuum sweep): a team by
    /// `AuditScope.streamKey` (its bare id, the stream every other team
    /// audit row uses), the platform by the platform trail, the deployment
    /// by its container's name, and a user by its store `key`.
    let auditScopeId (scope: VectorScope) : string =
        match scope with
        | Platform -> AuditScope.streamKey AuditScope.PlatformScope
        | Deployment -> DeploymentContainer
        | Team teamId -> AuditScope.streamKey (AuditScope.Scoped(ScopeKey.Team(TeamId teamId)))
        | User _ -> key scope

/// The id of one chunk of a document: the document id and the chunk's
/// position in it, rendered `{documentId}:chunk:{ordinal}`. The vector
/// stores and keyword indices keep `chunkId: string` (the wire); every
/// producer renders through `ChunkId.render` and every reader parses
/// through `ChunkId.tryParse`. The post-save vectorisation hook keys its
/// chunks by the uploaded FILE NAME rather than a document id, in the same
/// grammar, so its ids render through the same function with the file
/// name as `DocumentId`.
type ChunkId = { DocumentId: string; Ordinal: int }

/// The chunk-id grammar, spelled once.
[<RequireQualifiedAccess>]
module ChunkId =

    [<Literal>]
    let private Marker = ":chunk:"

    /// `{documentId}:chunk:{ordinal}`.
    let render (chunkId: ChunkId) : string =
        chunkId.DocumentId + Marker + string chunkId.Ordinal

    /// The chunk id a string renders, read at the LAST marker so a document
    /// id that itself contains the marker reads back whole. `None` for a
    /// string with no marker, an empty document id, or an ordinal that is
    /// not a non-negative integer — never a throw on a foreign id.
    let tryParse (chunkId: string) : ChunkId option =
        if isNull chunkId then
            None
        else
            let at = chunkId.LastIndexOf(Marker, System.StringComparison.Ordinal)

            if at <= 0 then
                None
            else
                let digits = chunkId.Substring(at + Marker.Length)

                if digits.Length > 0 && digits |> Seq.forall System.Char.IsDigit then
                    match System.Int32.TryParse digits with
                    | true, ordinal ->
                        Some {
                            DocumentId = chunkId.Substring(0, at)
                            Ordinal = ordinal
                        }
                    | _ -> None
                else
                    None

    /// The ids of a document's first `count` chunks, in order: ordinals
    /// `0 .. count - 1`. Empty for a non-positive count.
    let ofDocument (documentId: string) (count: int) : ChunkId list = [
        for ordinal in 0 .. count - 1 ->
            {
                DocumentId = documentId
                Ordinal = ordinal
            }
    ]

/// A unit of text content ready to be embedded and indexed. `Metadata` is
/// a free-form string map that travels with the vector through storage and
/// retrieval — use it to carry provenance (`"_source"`), module context
/// (`"dataTypeId"`), or any application-specific tags.
type TextChunk = {
    Content: string
    Metadata: Map<string, string>
}

/// Metadata-key constants reserved by the platform. Module authors and
/// vectorisation handlers may read these but should not write them — the
/// retrieval pipeline and vector store own their lifecycle.
module ChunkMetadata =
    /// Tombstone marker — ISO 8601 UTC timestamp of the soft-delete.
    /// `IVectorStore.Search` filters chunks where this key is present;
    /// `Vacuum` hard-removes entries past the retention window.
    [<Literal>]
    let DeletedAtKey = "_deletedAt"

    /// Origin classification — set by the producer (KB, narrative-commit,
    /// AI-context writer) at ingestion time so retrieval can filter by
    /// content kind without coupling RAG to the producer's concrete types.
    /// Value is the case name of `ChunkOrigin` (e.g. `"Document"`, `"Note"`).
    [<Literal>]
    let OriginKey = "_origin"

    /// Free-form human-readable location hint — page / slide / row / section.
    /// Set by the chunk producer alongside `_source` so retrieval can surface
    /// a click-through label without parsing the structured `_source` JSON.
    /// e.g. `"Page 4"`, `"Slide 12: Methodology"`, `"rows 102–250"`.
    [<Literal>]
    let LocationHintKey = "_locationHint"

    /// Module identifier the chunk was produced from — `ActiveModule`-aware
    /// retrieval boosts chunks whose value matches the caller's
    /// `RetrievalRequest.ActiveModule`. Stamped by narrative-commit and
    /// AI-context writers; empty / absent means "no module preference".
    [<Literal>]
    let OriginModuleKey = "_originModule"

    /// Marks a chunk as the document-level AI-generated summary produced
    /// by `VectorisationHandler.Summarise`. Retrieval applies a small
    /// score boost to summary chunks so "what is this document about?"
    /// queries reliably surface the summary first. Value is `"true"`
    /// when set; absent / any other value means "not a summary".
    [<Literal>]
    let IsSummaryKey = "_isSummary"

    /// Structured original-document reference — JSON-serialised
    /// `OriginalDocumentRef` stamped by the chunk producer at ingestion
    /// when the chunk's source has a fetchable binary original. Retrieval
    /// reads the ref instead of rebuilding the producer's blob-name
    /// convention. Absent for chunks whose source has no original
    /// (notes, narratives, AI-context) and for chunks ingested before
    /// the producer stamped refs — absence surfaces as
    /// `RetrievedSource.OriginalRef = None` (GP 9: never guessed).
    [<Literal>]
    let OriginalRefKey = "_originalRef"

    /// Referenced fact ids — a comma-separated list of the
    /// content-addressed fact ids the chunk's narrative spans cite
    /// (`InlineSpan.Metric.factRef`). Stamped by narrative-commit when a
    /// section carries fact-referencing metric spans; absent for chunks
    /// with no fact references. Retrieval's fact→narrative join
    /// reads this so a resolved fact can prefer the narrative
    /// chunks that cite it over generic similarity matches, and the
    /// derived-disclosure stage re-checks every cited fact
    /// at the `FactRetrieval` surface on each retrieval, dropping the
    /// chunk when any of them is not disclosable to the caller today.
    [<Literal>]
    let FactRefsKey = "_factRefs"

    // ─── Fact-match metadata ─────────────────────────────
    // A fact resolved by the pre-vector stage rides the retrieval result
    // set as a `VectorMatch` stamped `_origin = "Fact"` plus the keys
    // below, so `RAGPromptBuilder.toRetrievedSource` can project the fact
    // fields onto `RetrievedSource` without RAG depending on the fact
    // companion's types.

    /// Content-addressed id of a resolved fact. Present only
    /// on a `ChunkOrigin.Fact` match.
    [<Literal>]
    let FactIdKey = "_factId"

    /// Canonical value rendering of a resolved fact — the number quoted
    /// verbatim into the answer.
    [<Literal>]
    let FactRenderingKey = "_factRendering"

    /// Derived freshness of a resolved fact: `"Fresh"` or `"Stale:<iso>"`
    /// (the instant it went stale).
    [<Literal>]
    let FactFreshnessKey = "_factFreshness"

    /// When a resolved fact is stale/superseded, the id that superseded it
    /// (the lineage's current head). Absent for a fresh fact.
    [<Literal>]
    let FactSupersededByKey = "_factSupersededBy"

    /// Registered metric id a resolved fact is for — surfaced in the facts
    /// prompt block.
    [<Literal>]
    let FactMetricKey = "_factMetric"

    /// Character-offset span of the source text the chunk was derived from
    ///  — a JSON-serialised `SourceSpan`, stamped by a chunk
    /// producer that knows the offsets. Absent for producers that do not
    /// (synthesised chunks, notes, narratives, every chunk ingested before
    /// the producer stamped spans), and absence degrades the citation to
    /// today's chunk granularity rather than fabricating an anchor
    /// (GP 11 / GP 9).
    [<Literal>]
    let SpanKey = "_span"

/// Coarse classification of where a chunk came from. Stamped onto chunk
/// metadata at ingestion time under `ChunkMetadata.OriginKey`. RAG stays
/// agnostic to the producer's domain types — KB / narrative / AI-context
/// writers categorise their own output via this enum, and `RetrievalRequest`
/// can filter by origin set without naming any KB type.
type ChunkOrigin =
    /// User-uploaded document (PDF / PPTX / DOCX / XLSX / CSV / TXT).
    | Document
    /// Free-form team note typed directly into the KB.
    | Note
    /// Module-generated narrative committed via narrative-commit.
    | Narrative
    /// Standing AI-context entry. Excluded from default retrieval because
    /// the deployment already injects it verbatim every turn via a system-
    /// prompt builder — re-retrieving would be a double-injection.
    | AIContext
    /// Indexed conversation turn (scaffolding — off by default).
    | Conversation
    /// A fact resolved by the pre-vector fact-resolution stage: not a
    /// similarity match at all but an exact fact hit merged
    /// into the result set as a distinct origin, carrying its value
    /// rendering + freshness in metadata. Facts merge ahead of chunks and
    /// are rendered in a distinct prompt block whose numbers are quoted
    /// verbatim.
    | Fact
    /// Catch-all for producers that don't fit a built-in category.
    | Other of label: string

module ChunkOrigin =
    /// Round-trip a `ChunkOrigin` to its metadata-string form.
    let toMetadataValue (origin: ChunkOrigin) : string =
        match origin with
        | Document -> "Document"
        | Note -> "Note"
        | Narrative -> "Narrative"
        | AIContext -> "AIContext"
        | Conversation -> "Conversation"
        | Fact -> "Fact"
        | Other label -> sprintf "Other:%s" label

    /// Parse the metadata-string form back into `ChunkOrigin`. Unknown
    /// values are surfaced as `Other` so producers from outside the SDK
    /// round-trip cleanly through retrieval.
    let fromMetadataValue (value: string) : ChunkOrigin =
        match value with
        | "Document" -> Document
        | "Note" -> Note
        | "Narrative" -> Narrative
        | "AIContext" -> AIContext
        | "Conversation" -> Conversation
        | "Fact" -> Fact
        | s when s.StartsWith "Other:" -> Other(s.Substring 6)
        | s -> Other s

/// A retrieved chunk together with its relevance score and provenance.
/// Returned by `IRetrievalPipeline.Retrieve`; consumers inspect `Scope`
/// to understand the authority of the content (platform benchmark vs
/// team upload) and `Metadata` for source document details.
type VectorMatch = {
    ChunkId: string
    Content: string
    Score: float
    Scope: VectorScope
    Metadata: Map<string, string>
}

/// Neutral within-document locator for the cited location.
/// A deliberately small mirror of the producer-side provenance cases
/// (page / slide / sheet / section / row-group) so a Sources panel can
/// construct a deep link / scroll target into the original document —
/// without `ToolUp.Platform` referencing any producer's domain types
/// (GP 1: the KnowledgeBase `SourceLocation` DU maps onto this at the
/// producer boundary, never the reverse). `RequireQualifiedAccess`
/// because the case names (`Page`, `Section`, …) collide with
/// producer-side DUs that files commonly open alongside this module.
[<RequireQualifiedAccess>]
type SourceLocator =
    /// Page number within a paginated document (PDF). 1-based.
    | Page of number: int
    /// Slide number within a presentation (PPTX). 1-based.
    | Slide of number: int
    /// Sheet name within a workbook (XLSX).
    | Sheet of name: string
    /// Section heading within a structured document (DOCX, plain text).
    | Section of heading: string
    /// Inclusive 1-based source-row range within tabular data (CSV).
    | RowGroup of startRow: int * endRow: int

/// Character-offset span into the *source text* a chunk was derived from
/// . Where `SourceLocator` answers "which page / sheet / row
/// range", this answers "which characters" — the precision a
/// deep-link-and-highlight consumer needs to scroll to and mark the exact
/// quoted region rather than the whole chunk.
///
/// **Self-sufficient by construction.** The span carries both the offsets
/// and the text they resolve to, so a consumer holding only the span (a
/// persisted conversation payload, a wire message) can render, verify, and
/// diff it without re-fetching the source document — and a consumer that
/// *does* hold the source can prove the offsets still line up
/// (`SourceSpan.resolvesIn`) before highlighting, so a re-ingested or
/// edited document surfaces as a refused highlight rather than a
/// confidently-wrong one.
///
/// Offsets are **document-relative** (into the extracted source text, not
/// into the chunk) and measured in UTF-16 characters — the unit
/// `String.Substring` uses on both the .NET and Fable hosts, so a span
/// round-trips through the wire and resolves identically on either side.
type SourceSpan = {
    /// 0-based inclusive start offset into the source text.
    StartOffset: int
    /// Exclusive end offset. `EndOffset - StartOffset` is the length, so a
    /// well-formed span always has `EndOffset > StartOffset` (a zero-width
    /// span anchors nothing and is rejected).
    EndOffset: int
    /// The exact source substring `[StartOffset, EndOffset)` resolves to.
    /// Redundant with the offsets *given the source document* and
    /// deliberately so: it is what makes the span verifiable without one.
    Text: string
}

module SourceSpan =
    /// Character length of the span.
    let length (span: SourceSpan) : int = span.EndOffset - span.StartOffset

    /// Internal consistency — checkable without the source document.
    /// Non-negative start, strictly-positive length, and a `Text` whose
    /// length agrees with the offsets. This is the check a wire consumer
    /// can always run; `resolvesIn` is the stronger one for a consumer
    /// that also holds the source.
    let isWellFormed (span: SourceSpan) : bool =
        not (isNull span.Text)
        && span.StartOffset >= 0
        && span.EndOffset > span.StartOffset
        && span.Text.Length = span.EndOffset - span.StartOffset

    /// The full check, for a consumer holding the source text: the span is
    /// well-formed, in bounds, and the source really does read as `Text` at
    /// those offsets. A span that fails here is stale (the document was
    /// re-ingested or edited under it) — the caller downgrades to
    /// chunk-granular rather than highlighting the wrong region.
    let resolvesIn (sourceText: string) (span: SourceSpan) : bool =
        isWellFormed span
        && not (isNull sourceText)
        && span.EndOffset <= sourceText.Length
        && sourceText.Substring(span.StartOffset, span.Text.Length) = span.Text

    /// Cut a span out of `sourceText`. `None` when the requested range is
    /// out of bounds or empty — a producer never fabricates an anchor it
    /// cannot substantiate (GP 9).
    let create (sourceText: string) (startOffset: int) (endOffset: int) : SourceSpan option =
        if
            isNull sourceText
            || startOffset < 0
            || endOffset <= startOffset
            || endOffset > sourceText.Length
        then
            None
        else
            Some {
                StartOffset = startOffset
                EndOffset = endOffset
                Text = sourceText.Substring(startOffset, endOffset - startOffset)
            }

    /// GP 11 downgrade gate. A malformed span — from a buggy producer, a
    /// hand-edited payload, or a `null` `Text` materialised by a
    /// deserialiser reading a legacy record — becomes `None`, i.e. exactly
    /// the chunk-granular citation. Never a dangling anchor.
    let sanitise (span: SourceSpan option) : SourceSpan option =
        match span with
        | Some s when isWellFormed s -> Some s
        | _ -> None

/// Structured reference to the *original* ingested document behind a
/// retrieved chunk. Value-typed and producer-neutral — no
/// server handles, no KB-layer types — so it can live in
/// `ToolUp.Platform` and cross the AI/RAG/KB tri-package boundary the
/// same way `RetrievedSource` does. The ref carries no bytes and is
/// not a fetch capability: retrieving the original goes through the
/// producer's scope-gated retrieval surface (e.g. the KnowledgeBase
/// `GetOriginalDocument` API), which enforces team isolation (GP 4).
type OriginalDocumentRef = {
    /// Source-document id (matches `KnowledgeDocument.Id` for KB-sourced
    /// chunks). The handle a client passes to the retrieval surface.
    DocumentId: string
    /// Original file name (e.g. "Q3 brand audit.pdf").
    FileName: string
    /// File-type extension as stamped by the producer ("pdf", "pptx",
    /// "docx", "xlsx", "csv", "txt").
    FileType: string
    /// Size of the original blob in bytes. Lets the UI show a download
    /// size before fetching.
    SizeBytes: int64
    /// Within-document locator for the cited location.
    /// `None` when the chunk has no precise anchor (plain-text bodies,
    /// producers that don't stamp locations) — never fabricated (GP 9).
    Location: SourceLocator option
}

// ─── Fact-first retrieval seam ───────────────────────────
//
// The types that let the retrieval pipeline resolve facts *before* vector
// search and merge them into the result set as a distinct origin. They are
// deliberately fact-companion-free — opaque id / metric strings and a
// generic (subject, metric, period) clause — so `ToolUp.Platform` and the
// RAG pipeline take no dependency on the fact store's typed model (GP 1).
// The concrete resolver (over the fact store, with registry-driven
// freshness) is implemented in the fact companion and wired in at compose
// time; the pipeline consumes the seam as an optional dependency, so a
// deployment with no fact store is byte-identical (GP 13).

/// Freshness of a resolved fact, projected fact-companion-free so it can
/// ride `RetrievedSource` / `ResolvedFact` without a `ToolUp.Facts` edge.
type FactFreshnessInfo =
    /// The fact is current under its metric's staleness policy.
    | FactFresh
    /// The fact is stale/superseded; `sinceIso` is the ISO-8601 instant it
    /// went stale (its transaction time plus the freshness window, or its
    /// successor's arrival).
    | FactStale of sinceIso: string

/// The optional fact-clause selectors on a `RetrievalRequest` — a
/// generic, fact-companion-free (subject, metric, period)
/// query. The resolver maps it onto the fact store's own typed query.
/// Absent from a request ⇒ the pipeline resolves no facts and behaves
/// byte-identically (GP 11 / plan D17).
type FactClause = {
    /// Registered subject-hierarchy id.
    SubjectHierarchy: string
    /// Ordered member path from the root level down (empty = the
    /// hierarchy root, a total roll-up).
    SubjectPath: string list
    /// Registered metric id.
    Metric: string
    /// Optional valid-time window the fact's period must overlap.
    PeriodFrom: System.DateTime option
    PeriodTo: System.DateTime option
    /// Transaction-time visibility instant. `None` = the current head
    /// (latest); `Some t` reconstructs "what we knew at `t`".
    AsOf: System.DateTime option
}

/// A fact resolved by the pre-vector stage, projected
/// fact-companion-free so the RAG pipeline can carry it as a distinct
/// result origin without a `ToolUp.Facts` compile-time edge.
type ResolvedFact = {
    /// Content-addressed fact id.
    FactId: string
    /// Canonical display rendering of the value (the number quoted
    /// verbatim into the answer).
    Rendering: string
    /// Derived freshness status.
    Freshness: FactFreshnessInfo
    /// The id that superseded this fact, when it is stale/superseded.
    SupersededBy: string option
    /// Registered metric id the fact is for.
    Metric: string
}

/// Scope-filtered fact-resolution seam. Implemented over the
/// fact store in the fact companion; the RAG pipeline consumes it as an
/// optional dependency (`None` ⇒ dormant, GP 13). `Resolve` is handed the
/// caller's resolved storage scope, so tenant isolation is structural (GP
/// 4): the implementation scope-filters the store query *before* reading,
/// making a fact from one scope unreachable from another.
///
/// The scope is the `ResolvedScope` the platform's scope resolution minted
/// for the caller — never a string — so no clause can be resolved in a
/// shard nobody resolved.
///
/// GP 12 audit: identity by value (a resolved scope, value records); async
/// at the boundary; no callbacks; stateless between calls; scope is the
/// shard key with no cross-scope ordering promise; no timing primitives.
type IFactResolver =
    abstract Resolve: scope: ResolvedScope * clause: FactClause -> Async<ResolvedFact list>

// ─── Fact-clause planning seam ───────────────────────────
//
// `IFactResolver` above answers a clause; nothing in the request pipeline
// ever *produced* one. Every non-test construction of `RetrievalRequest`
// left `FactClause = None`, so the fact push path — facts entering
// the prompt ahead of chunks at score 1.0, under the verbatim-quoting
// contract — was wired end-to-end and permanently dormant, and facts
// reached the model only when it thought to call a tool.
//
// The seam below is the feeder, and it is deliberately the SAME shape as
// `IFactResolver`: fact-companion-free (opaque id strings + the generic
// `FactClause`), so the RAG tier compiles a user turn into clauses
// without a compile-time edge on the fact store's typed plan model
// (GP 1). The concrete implementation lives in the fact companion over
// the answer planner, whose refusal-over-fabrication posture
// (GP 9) is what keeps similarity guessing out of retrieval: a question
// naming no registered vocabulary yields no clause, never a nearest
// match.

/// The clauses one user turn compiled to, plus the identity of the plan
/// that produced them.
///
/// **The plan id is the reuse handle.** Compiling a question is the one
/// expensive step on this path — it can cost a provider round-trip — so
/// the answer's provenance recording must consume the plan computed here
/// rather than recompiling the same question a second time. The
/// id names that retained plan; the plan itself never crosses this seam,
/// because it is a fact-companion type and this seam exists precisely so
/// the RAG tier does not see one.
type PlannedFactClauses = {
    /// Stable identity of the plan these clauses came from, for the
    /// provenance recording that follows the answer. Empty when nothing
    /// was planned.
    PlanId: string
    /// The resolvable clauses, in plan order. Empty ⇒ the turn named no
    /// registered vocabulary (or the planner declined), and retrieval is
    /// byte-identical to a clause-less request (GP 11).
    Clauses: FactClause list
}

module PlannedFactClauses =
    /// The "nothing was planned" value — what an unwired, refusing, or
    /// timed-out planner contributes. Distinguished from a planner that
    /// ran and resolved nothing only by the telemetry mark the caller
    /// records, never by the request it produces.
    let none: PlannedFactClauses = { PlanId = ""; Clauses = [] }

    /// Whether anything is pushable. A plan that compiled to refusals
    /// only is `false` here — a refusal is an honest answer, not a clause.
    let isEmpty (planned: PlannedFactClauses) : bool = List.isEmpty planned.Clauses

/// Question-to-clause compilation seam. Implemented in the
/// fact companion over the answer planner; the AI request
/// pipeline consumes it as an optional dependency (`None` ⇒ dormant, and
/// the composition is byte-for-byte its fact-less self — GP 13).
///
/// `scopeId` is the caller's resolved fact scope and `principal` the
/// acting user, both threaded so the implementation resolves and
/// disclosure-gates under the caller's own identity (GP 4) — never a
/// caller-supplied one. The call is expected to be *bounded by its
/// caller*: it sits in front of retrieval, which sits in front of the
/// answering call, so an unbounded compile stalls the user's whole turn.
///
/// GP 12 audit: identity by value (strings + value records); async at the
/// boundary; no callbacks; stateless between calls apart from the plan
/// retention the id names; scope is the shard key with no cross-scope
/// ordering promise; no timing primitives (the bound is the caller's).
type IFactClausePlanner =
    /// Compile `question` into pushable clauses under the scope the
    /// platform's scope resolution minted for the caller, so the clauses are
    /// resolved and disclosure-gated under the resolver's scope rather than
    /// one the caller derived. Never throws for an unanswerable question — an
    /// unresolvable turn returns `PlannedFactClauses.none`, exactly as a turn
    /// that named no vocabulary does.
    abstract PlanClauses: scope: ResolvedScope * principal: string * question: string -> Async<PlannedFactClauses>

// ─── Disclosure egress seam ──────────────────────────────
//
// The fact-level `Disclosure` classification (carried on every fact from
// birth) is *enforced* at the enumerable egress choke points — retrieval
// into prompt context, AI tool results, narrative publication — never at
// module render seams. Like `IFactResolver` above, the seam here is
// deliberately fact-companion-free (opaque id / policy strings), so the
// choke points take no compile-time edge on the fact store's typed model
// (GP 1). The one predicate the gate applies lives beside the `Disclosure`
// type in the fact companion (`DisclosureEgress.evaluate`) — it is never
// re-implemented per surface; every choke point consults this seam.

/// The egress surface a disclosure check is being made for — the first
/// choke points, extended additively as later doors land
/// with their surfaces. Remaining doors
/// (external write-back, certificates) extend this DU the same way.
type FactEgressSurface =
    /// Fact resolution into retrieval results / prompt context. Default-
    /// deny at retrieval — the model never *sees* a denied fact ("see but
    /// don't say" is not a mode).
    | FactRetrieval
    /// A fact-reading AI tool returning facts to the model as a tool
    /// result.
    | FactToolResult
    /// Committing / publishing a narrative that references facts to a
    /// surfaceable store (KB commit, public-page publication).
    | FactNarrativePublication
    /// A rendered export leaving the deployment as a document — the
    /// Reporting render path over fact-referencing narrative content
    /// . Denied values are redacted to the policy-naming
    /// marker before rendering; the output notes withheld refs (id +
    /// policy, never the value).
    | FactExport
    /// An outbound fact-event webhook payload (contract-first: the
    /// surface + gate contract land before the emitter
    /// exists, so the emitter is born consulting the gate; see
    /// `FactWebhookEgress` for the pinned contract).
    | FactWebhook
    /// An answer leaving the deployment across a federation seam to a
    /// remote peer (the same contract-first posture
    /// `FactWebhook` took: the door lands with the level machinery that
    /// routes through it). A peer sits outside this deployment's trust
    /// boundary exactly as a webhook subscriber does, so the door is its
    /// own rather than borrowed: an operator narrowing what may cross a
    /// federation edge must not have to also narrow what may reach a
    /// webhook, and an audit row must say which one it was.
    | FactPeerEgress
    /// A fact row served to a person browsing the fact tables.
    /// Its own door, as exports and webhooks are, so an operator can
    /// narrow what a browsing user sees without narrowing what the model
    /// or an export sees, and an audit row says which one it was. A row
    /// the viewer may not see is ABSENT from the page (the retrieval-door
    /// posture), and the page reports a withheld count and no value.
    | FactBrowse
    /// A fact table row leaving its team for another team's table under a
    /// publication grant. Its own door, so the SOURCE team
    /// controls what leaves: an operator narrows what one team may publish
    /// to another without narrowing what its own members, the model or an
    /// export see. The audience is the target team, wider than whoever
    /// scheduled the publication, so a `Restricted` fact is decided for the
    /// least-privileged viewer of the source team: publishing never carries
    /// restricted output past the team's own output level. A row with any
    /// cell denied here is ABSENT from the publication.
    | FactTeamPublication
    /// A figure leaving the deployment in the body of a transactional email
    /// (a scheduled report's digest). Its own door, and closed unless a
    /// policy names it: a deployment that permits a document download has
    /// not thereby decided to send figures through a mail provider, whose
    /// store sits outside the deployment's retention and audit controls. Its
    /// audience is the message's recipients, wider than whoever scheduled
    /// it, so a `Restricted` fact is decided for the least-privileged viewer.
    | FactEmail

module FactEgressSurface =
    /// Canonical string form, shared by audit events and diagnostics.
    let toString (s: FactEgressSurface) : string =
        match s with
        | FactRetrieval -> "Retrieval"
        | FactToolResult -> "ToolResult"
        | FactNarrativePublication -> "NarrativePublication"
        | FactExport -> "Export"
        | FactWebhook -> "Webhook"
        | FactPeerEgress -> "PeerEgress"
        | FactBrowse -> "Browse"
        | FactTeamPublication -> "TeamPublication"
        | FactEmail -> "Email"

/// Per-fact outcome of the disclosure predicate at one egress surface.
type FactDisclosureVerdict =
    /// The fact may cross this egress surface.
    | FactDisclosable
    /// The fact must not cross this surface. `policyRef` names *why* —
    /// `"Internal"` for the internal classification, the policy ref for a
    /// `Restricted` fact, `"unknown-fact"` for an id the scope cannot see.
    /// Refusal wording built from this names the policy, never the value.
    | FactNotDisclosable of policyRef: string

module FactDisclosureVerdict =
    /// The canonical refusal wording for a denied fact — names the policy,
    /// never the value ("the control demonstrably working"). Shared by the
    /// tool-result marker and commit-refusal diagnostics so refusal text
    /// never drifts between doors.
    let refusalText (policyRef: string) : string =
        sprintf "computed, but not disclosable under policy %s" policyRef

    /// The policy ref a cited fact is withheld under when the deployment
    /// composes no `IFactDisclosureGate`: nothing can clear a fact for any
    /// surface, so a door with no gate withholds every fact it is asked to
    /// let through. Its one definition; every door that names the reason
    /// reads it.
    [<Literal>]
    let NoDisclosureGateRef = "no-disclosure-gate"

/// Scope-filtered disclosure gate over the fact base.
/// Implemented in the fact companion over the fact store + the one
/// `DisclosureEgress` predicate; registered in DI whenever the fact store
/// is composed, so a deployment without facts pays nothing (GP 13) and one
/// with facts cannot compose the store without the gate. `Check` is handed
/// the caller's resolved scope (GP 4): a fact id from another scope is
/// unresolvable and therefore denied, so disclosure never widens scope and
/// scope never overrides a deny. Every deny is audited (GP 6) with the
/// surface, fact id, policy ref, and `principal`.
///
/// GP 12 audit: identity by value (strings, value records); async at the
/// boundary; no callbacks; stateless between calls; scope is the shard key
/// with no cross-scope ordering promise; no timing primitives.
type IFactDisclosureGate =
    /// The verdict per fact id. The scope is the one the platform's scope
    /// resolution minted — for a request, the scope it resolved to; for
    /// platform-carried work, the scope the resolver re-minted from the
    /// carried `ScopeKey` at execution. It is the only way to obtain a
    /// `ResolvedScope`, so the gate cannot be asked about a scope nobody
    /// resolved.
    abstract Check:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * factIds: string list ->
            Async<Map<string, FactDisclosureVerdict>>

// ─── Webhook egress contract ───────────────────────────
//
// The outbound fact-event webhook emitter is a later surface that does
// not exist yet; its gate contract lands FIRST so the emitter is born
// consulting the gate rather than retrofitted ("doors land with their
// surfaces"). THE CONTRACT — pinned by the disclosure test pack:
//
//   1. Every outbound fact-event payload MUST pass the fact ids it
//      carries through the one `IFactDisclosureGate` at the
//      `FactWebhook` surface before emission. The predicate is never
//      re-implemented emitter-side — `permittedFactIds` below is the
//      filter the emitter builds on.
//   2. **Suppression-on-deny**: a denied fact is ABSENT from the
//      outbound payload (the retrieval-door posture) — never annotated,
//      never marker-substituted. A webhook subscriber sits outside the
//      deployment's trust boundary; even a policy-naming marker would
//      leak the fact's existence.
//   3. Fail-closed: an id without an affirmative `FactDisclosable`
//      verdict (denied, unknown, or unresolvable in scope) is
//      suppressed.
//   4. Audit rides the gate: every deny is audited by the gate itself
//      (surface `"Webhook"`, fact id, policy ref, principal — GP 6);
//      the emitter adds nothing.

/// The `FactWebhook`-surface egress filter every outbound fact-event
/// emitter consults at birth. No gate composed ⇒ the
/// emitter must not emit fact ids at all or must treat the payload as
/// unclassified per its own composition contract — this helper takes
/// the gate, so "forgot the gate" is unrepresentable at the call site.
module FactWebhookEgress =

    /// Filter an outbound payload's fact ids through the disclosure
    /// gate at the `FactWebhook` surface. Suppression-on-deny: only ids
    /// with an affirmative `FactDisclosable` verdict survive; input
    /// order and multiplicity are preserved. An empty input never
    /// consults the gate.
    let permittedFactIds
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (factIds: string list)
        : Async<string list> =
        async {
            match factIds with
            | [] -> return []
            | ids ->
                let! verdicts = gate.Check(scope, principal, FactWebhook, ids)

                return
                    ids
                    |> List.filter (fun id ->
                        match verdicts.TryFind id with
                        | Some FactDisclosable -> true
                        | Some(FactNotDisclosable _)
                        | None -> false)
        }

/// Wire-format record for a retrieved chunk surfaced to the AI client. A
/// projection of `VectorMatch` that strips the embedding-pipeline internals
/// (chunk id, full content, scope) and adds caller-friendly fields the UI
/// renders directly. The AI assistant attaches a list of these to each
/// outbound `AIMessage` so the client can render a "Sources" panel under
/// the assistant's reply, and so users can audit grounding.
///
/// Lives in `ToolUp.Platform` so it crosses the AI/RAG/KB tri-package
/// boundary via Platform — no new compile-time edges between companions.
type RetrievedSource = {
    /// Source-document id (matches `KnowledgeDocument.Id` for KB-sourced
    /// chunks). Empty string when no `_source` metadata is present.
    DocumentId: string
    /// Human-readable document name for display (e.g. "Q3 brand audit.pdf").
    DocumentName: string
    /// Up to ~240 chars of the chunk content, suitable for a one-line
    /// preview in the Sources panel. Truncated with an ellipsis when the
    /// chunk content exceeds the budget.
    Snippet: string
    /// Cosine / fused score from the retrieval pipeline. Higher = more
    /// relevant. Surfaced as a small badge so users can spot weak matches.
    Score: float
    /// Origin classification — `Document` for uploaded files, `Note` for
    /// free-form notes, `Narrative` for module-committed narratives, etc.
    /// Reads `ChunkMetadata.OriginKey` from chunk metadata; falls back to
    /// `Other "unknown"` when the producer didn't stamp one.
    Origin: ChunkOrigin
    /// Free-form location hint extracted from `_source` metadata when
    /// present (e.g. "Page 4", "Slide 12: Methodology", "rows 102–250").
    /// `None` when no `_source` metadata is present or the source kind
    /// doesn't have a meaningful location.
    LocationHint: string option
    /// Structured reference to the fetchable original document, read
    /// from the `ChunkMetadata.OriginalRefKey` metadata the
    /// producer stamped at ingestion. `Some` only when the chunk's
    /// source has a binary original (uploaded files); `None` for note /
    /// narrative / AI-context chunks and for chunks ingested before the
    /// producer stamped refs. Additive and backward-compatible (GP 11):
    /// pre-existing wire payloads without the field deserialise to
    /// `None`.
    OriginalRef: OriginalDocumentRef option
    /// Scope the chunk was retrieved from, so the Sources panel can
    /// render an authority badge (Platform-curated vs deployment-wide
    /// vs the caller's own team) instead of relying on the prompt
    /// builder's in-prose labelling. Always `Some` at production time
    /// (every `VectorMatch` carries a scope); `None` only for
    /// conversation history persisted before this field existed —
    /// replayed pre-widening payloads deserialise safely (GP 11)
    /// rather than materialising a null scope, and the UI omits the
    /// badge rather than guessing (GP 9).
    Scope: VectorScope option
    /// Vector-store chunk id of the retrieved chunk — the stable wire
    /// join key between this source and the `[¹]` citation markers in
    /// the assistant's reply (markers are positional and survive
    /// `CitationNormaliser` rewrites only by index; the chunk id gives
    /// renderers an identity that doesn't shift when markers are
    /// normalised). Always `Some` at production time; `None` only for
    /// pre-widening persisted conversation payloads (GP 11).
    ChunkId: string option
    /// When this source is a resolved fact (`Origin =
    /// Fact`), its content-addressed id; `None` for document / note /
    /// narrative / AI-context sources. Additive + backward-compatible (GP
    /// 11): pre-existing wire payloads without the field deserialise to
    /// `None`.
    FactId: string option
    /// Canonical value rendering of the fact — the number the answer
    /// quotes verbatim. `None` for non-fact sources.
    FactRendering: string option
    /// Registered metric id the fact is for, as retrieval resolved it: what
    /// the answer gate compares two retrieved Facts by. `None` for non-fact
    /// sources, and on a payload persisted before the field existed.
    FactMetric: string option
    /// Derived freshness of the fact. `None` for non-fact sources.
    FactFreshness: FactFreshnessInfo option
    /// When the fact is stale/superseded, the id that superseded it (the
    /// lineage's current head). `None` for a fresh fact or a non-fact
    /// source.
    FactSupersededBy: string option
    /// Character-offset span of the source text this chunk was
    /// derived from, read from the `ChunkMetadata.SpanKey` metadata the
    /// chunk producer stamped at ingestion and validated for
    /// well-formedness on the way out (`SourceSpan.sanitise`). `Some` only
    /// when the producer knew the offsets; `None` for synthesised chunks
    /// (spreadsheet row groups without a row-offset index, notes,
    /// narratives, AI-context), for chunks ingested before producers
    /// stamped spans, and for any span that failed validation — in every
    /// one of those cases the citation is exactly the
    /// chunk-granular one (GP 11), never a dangling anchor.
    Span: SourceSpan option
}

/// Controls how results from multiple scopes are combined.
type MergeStrategy =
    /// Re-rank all results by embedding similarity score regardless of scope.
    /// Use for AI context injection where the single most-relevant chunks win.
    | Interleaved
    /// Return results grouped by scope, labelled. Use when the caller wants
    /// to present "platform knowledge" and "your team's data" separately, or
    /// when debugging retrieval quality.
    | Separate

/// Hint to the adaptive top-K stage. When the score margin between
/// successive matches collapses below `ScoreFloor`, the pipeline truncates
/// to the smaller of `MinK` and the natural cutoff. `MaxK` caps the
/// candidate pool the pipeline asks each store for. Used by the
/// adaptive top-K stage; ignored by the cosine-only path until then.
type AdaptiveKHint = {
    MinK: int
    MaxK: int
    ScoreFloor: float
}

/// Input to `IRetrievalPipeline.Retrieve`. `Scopes` is ordered by caller
/// preference — implementations may use this for tie-breaking. `TopK`
/// applies to the total result set after merging when `Merge = Interleaved`,
/// or per-scope when `Merge = Separate`.
///
/// `Filters`, `History`, and `AdaptiveK` are optional extensions used by
/// later pipeline stages (metadata filtering, conversation-aware retrieval,
/// adaptive top-K). Construct via `RetrievalRequest.create` to default them.
type RetrievalRequest = {
    Query: string
    Scopes: VectorScope list
    TopK: int
    Merge: MergeStrategy
    /// Optional metadata-equality filter applied at retrieval time. Every
    /// pair must match the chunk's `Metadata` exactly (AND-combined), and a
    /// chunk missing the key does NOT pass — a filter is a narrowing /
    /// isolation intent ("only document X", "only tag=policy"), so a chunk
    /// that cannot prove it belongs to the requested slice is excluded
    /// rather than admitted (GP 4). Note this is deliberately stricter than
    /// `OriginFilter`, which keeps chunks with no `_origin` stamp.
    ///
    /// `None` (and an empty map) = no filter, and the pipeline is then
    /// byte-identical to a filter-unaware one (GP 11). Honoured by every
    /// shipped `IRetrievalPipeline` — the default pipeline and the
    /// static-corpus pipeline are held to the same behaviour by the
    /// `MetadataFilterContract` parity pack.
    Filters: Map<string, string> option
    /// Prior conversation turns, oldest-first. Consumed by the
    /// query-rewrite stage to resolve a follow-up query ("what about it?",
    /// "and the second one?") into a standalone one before anything embeds
    /// it — retrieval scores query *text*, so an unresolved anaphor embeds
    /// to nothing useful and multi-turn recall collapses even when the
    /// corpus holds the answer.
    ///
    /// `None` (and an empty list) = first turn / no history, and the stage
    /// does not run: no rewriter is called, no trace decision is recorded,
    /// and retrieval is byte-identical to a history-unaware pipeline
    /// (GP 11). The field also has no effect unless an `IQueryRewriter` is
    /// composed (GP 13) — populating it costs nothing on a deployment that
    /// has not opted in.
    History: string list option
    /// Adaptive top-K hint. `None` = pipeline uses fixed `TopK` exactly.
    AdaptiveK: AdaptiveKHint option
    /// When `Some`, retrieval drops chunks whose `_origin` metadata is not
    /// in the set. `None` keeps every origin — equivalent to "show me
    /// everything that matches semantically". Useful for excluding
    /// `AIContext` (already injected verbatim every turn) or restricting
    /// to a single origin (e.g. only documents, not narratives).
    OriginFilter: Set<ChunkOrigin> option
    /// Module the user was viewing when the query was submitted. When
    /// `Some`, the pipeline applies a small score boost to chunks whose
    /// `_originModule` metadata matches — surfacing module-relevant
    /// content first when the user asks from a specific module's view.
    /// `None` (default) preserves prior behaviour.
    ActiveModule: string option
    /// Optional fact clause. When `Some`, the pipeline
    /// resolves the (subject, metric, period) query against the fact store
    /// *before* vector search and merges the exact fact hits ahead of the
    /// similarity chunks as a distinct `ChunkOrigin.Fact` origin. `None`
    /// (default) ⇒ no fact resolution, byte-identical retrieval (GP 11 /
    /// plan D17). The clause has no effect unless a fact resolver is wired
    /// into the pipeline (GP 13).
    FactClause: FactClause option
    /// The scope the fact stage reads in — the `ResolvedScope`
    /// the platform's scope resolution minted for the request this
    /// retrieval serves, the same value the fact tools read through
    /// `ScopeResolution.forRequest`. The pipeline hands it to the fact
    /// resolver and the `FactRetrieval` disclosure check as given; it never
    /// derives a fact scope of its own from the access context, so one
    /// request reads one fact shard whichever door it comes through.
    ///
    /// `RetrievalRequest.create` defaults it to `ResolvedScope.anonymous`:
    /// a retrieval built without a request (ingestion, evaluation, tests)
    /// reads the anonymous shard, never a scope inferred from a user or
    /// team id. A clause-bearing request's fact stage reads it, and so
    /// does the derived-disclosure check whenever a candidate
    /// chunk cites facts, so an anonymous-scope request sees no derived
    /// chunk (its cited facts are unresolvable there, hence denied).
    FactScope: ResolvedScope
}

module RetrievalRequest =
    /// Construct a `RetrievalRequest` with the optional fields defaulted to
    /// `None` and the fact scope to the anonymous scope. Existing callers should migrate to this helper to insulate
    /// against future field additions.
    let create (query: string) (scopes: VectorScope list) (topK: int) (merge: MergeStrategy) : RetrievalRequest = {
        Query = query
        Scopes = scopes
        TopK = topK
        Merge = merge
        Filters = None
        History = None
        AdaptiveK = None
        OriginFilter = None
        ActiveModule = None
        FactClause = None
        FactScope = ResolvedScope.anonymous
    }

/// Per-deployment defaults applied by `RAGPromptBuilder.withRetrieval`. Lets
/// operators tune retrieval shape (top-K, score gate, merge strategy,
/// snippet budget, origin filter) without recompiling — wired via
/// `RagOptions.withRetrievalDefaults`.
type RetrievalDefaults = {
    /// Number of matches to include in the system-prompt context block.
    /// Higher lets the model ground in more material; too high crowds the
    /// context window and washes out per-source attention. Default 5.
    TopK: int
    /// Minimum score a match must clear to be surfaced to the model. `None`
    /// passes everything the pipeline returns; `Some x` drops every match
    /// scoring at or below `x`. Useful for deployments where a poorly-
    /// matched paragraph confuses more than it helps. Default `None`.
    MinScore: float option
    /// Merge strategy for multi-scope retrieval. `Interleaved` re-ranks by
    /// score regardless of scope; `Separate` keeps per-scope grouping.
    /// Default `Interleaved` — matches the prior behaviour.
    Merge: MergeStrategy
    /// Maximum characters of chunk content surfaced as a `RetrievedSource.Snippet`
    /// preview in the AI client's Sources panel. Trimmed with an ellipsis when
    /// content exceeds the budget. Default 240.
    SnippetCharLimit: int
    /// Default origin filter applied per-call when the `RetrievalRequest`
    /// itself doesn't carry one. Defaults exclude `AIContext` because it's
    /// already injected verbatim every turn via `standingContextBuilder` —
    /// re-retrieving would double-inject. Operators wanting AI-context
    /// chunks back in the retrieval set pass `None` to clear the gate.
    OriginFilter: Set<ChunkOrigin> option
    /// Deployment-level metadata-equality filter applied to
    /// every retrieval the prompt-builder path performs. Same semantics as
    /// `RetrievalRequest.Filters`: AND-combined, strict equality, and a
    /// chunk MISSING the key does not pass. `None` (the default) = no
    /// deployment filter, and the retrieval request is then byte-identical
    /// to one with no deployment filter merged (GP 11).
    ///
    /// This is a **constraint, not a suggestion**: `RAGPromptBuilder` merges
    /// it with the per-request filter carried on `PromptContext`, and on a
    /// key both set the DEPLOYMENT value wins. A per-request filter can
    /// therefore narrow further on other keys but can never relax a bound
    /// the operator set — an operator who scopes a deployment to
    /// `tag = "policy"` gets that regardless of what any client sends.
    Filters: Map<string, string> option
}

module RetrievalDefaults =
    /// Built-in default origin filter — excludes `AIContext` from semantic
    /// retrieval (it's injected verbatim every turn elsewhere). Anything
    /// else is allowed; modules wanting to be excluded should categorise
    /// their chunks with a different `ChunkOrigin` and the operator can
    /// extend this set via `withOriginFilter`.
    let private defaultOriginFilter: Set<ChunkOrigin> =
        Set.ofList [ Document; Note; Narrative; Conversation ]

    /// Default values used when a deployment doesn't override.
    let defaults: RetrievalDefaults = {
        TopK = 5
        MinScore = None
        Merge = Interleaved
        SnippetCharLimit = 240
        OriginFilter = Some defaultOriginFilter
        Filters = None
    }

    /// Merge a deployment-level filter with a per-request one.
    ///
    /// Both are narrowing intents, so the merge is a union of key/value
    /// pairs — the result constrains at least as much as either input. On a
    /// key BOTH set, the deployment value wins: a deployment filter is an
    /// operator-set bound and a per-request filter must not be able to
    /// relax it. (The alternative — honest AND, which for a contradictory
    /// pair matches nothing — is equally safe but silently returns an empty
    /// result set for a request that merely disagreed with a bound it could
    /// not see; deployment-wins keeps the operator's slice intact.)
    ///
    /// `None`/`None` returns `None`, so a deployment that set no filter and
    /// a request that carried none produce a `RetrievalRequest` identical to
    /// one built without merging, not a `Some Map.empty` that would merely *behave*
    /// the same (GP 11).
    let mergeFilters
        (deployment: Map<string, string> option)
        (perRequest: Map<string, string> option)
        : Map<string, string> option =
        match deployment, perRequest with
        | None, None -> None
        | Some d, None -> Some d
        | None, Some r -> Some r
        | Some d, Some r -> Some(d |> Map.fold (fun acc k v -> Map.add k v acc) r)

    /// Clamp a `RetrievalDefaults` to sane bounds. The targeted fluent
    /// setters (`withTopK` / `withMinScore` / `withSnippetCharLimit`)
    /// clamp individually, but `withRetrievalDefaults` replaces the
    /// whole record — a fat-fingered `TopK = 0` (no context surfaced)
    /// or `MinScore = Some 1.0` (every match gated) would otherwise
    /// silently disable retrieval with no diagnostic. Applied wherever
    /// a whole-record override enters, so every path is bounded
    /// identically:
    ///   * `TopK >= 1`
    ///   * `MinScore` (when set) in `[0.0, 0.99]`
    ///   * `SnippetCharLimit >= 16`
    let clamp (d: RetrievalDefaults) : RetrievalDefaults = {
        d with
            TopK = max 1 d.TopK
            MinScore = d.MinScore |> Option.map (fun t -> max 0.0 (min 0.99 t))
            SnippetCharLimit = max 16 d.SnippetCharLimit
    }

/// Per-deployment control over the fact-clause feeder — whether
/// the AI request pipeline compiles each user turn into a `FactClause`
/// before retrieval, and how long it may spend doing so.
///
/// **Why this is a knob and not a constant.** Compiling a question is the
/// one step on the retrieval path that can cost a provider round-trip, and
/// it runs per chat turn. A deployment that composed the fact tier for its
/// tool surface alone — and does not want a second model call in front of
/// every turn — turns the feeder off here and keeps the `query_facts` door
/// exactly as it was. The whole block is inert without a composed clause
/// planner, so a deployment with no fact store pays nothing either way
/// (GP 13).
type FactClausePlanOptions = {
    /// Whether a composed `IFactClausePlanner` is consulted at all.
    /// Default `true` — composing the fact tier IS the opt-in, and the
    /// push path existing but never firing is the defect the feeder closes.
    Enabled: bool
    /// Wall-clock budget for the compile, in milliseconds. On overrun the
    /// turn proceeds with no clause and the caller records a telemetry
    /// mark — a stalled compile must never become a stalled chat turn.
    /// Default 3,000 (a little above the 2,000 the query-rewrite stage
    /// allows: this call may compile several triples in one round-trip).
    TimeoutMs: int
}

module FactClausePlanOptions =
    /// Feeder on, three-second budget.
    let defaults: FactClausePlanOptions = { Enabled = true; TimeoutMs = 3_000 }

    /// Feeder off — the fact push path stays dormant and facts reach
    /// the model only through the tool door.
    let disabled: FactClausePlanOptions = { Enabled = false; TimeoutMs = 3_000 }

    /// Clamp to a sane budget: at least 1 ms (`Async.StartChild` rejects a
    /// non-positive timeout), at most 30 s (beyond that the bound is not
    /// meaningfully bounding a chat turn).
    let clamp (o: FactClausePlanOptions) : FactClausePlanOptions = {
        o with
            TimeoutMs = max 1 (min 30_000 o.TimeoutMs)
    }
// ─── Fact browse links ───────────────────────────────────
//
// The fact tier's browse surface is its own client companion, and two
// OTHER companions link into it: the knowledge base list (a coverage
// narrative's fact-table badge) and the conversation panel (a fact
// citation's "open the row"). Neither may import the fact client — a
// deployment composes any subset of the three — so the names they share
// live here, in the tier every client already compiles, as plain data:
// the browse module's id and page routes, the cross-module event topics
// the browse module subscribes to, and the provenance keys that identify
// a coverage narrative. A link is only ever offered when the browse
// module is in the shell's published module list, so a composition
// without it renders exactly as it did before this phase (GP 13).

/// Shared names for linking into the fact browse surface
/// without taking a dependency on the fact client companion.
[<RequireQualifiedAccess>]
module FactBrowseLinks =

    /// The browse module's client id. Reserved under the fact tier's
    /// `_facts` namespace, so it never collides with an application
    /// module's RBAC-managed name.
    [<Literal>]
    let ModuleId = "_facts.Browse"

    /// Page route of the table list.
    [<Literal>]
    let TablesRoute = "/tables"

    /// Page route of one table's detail: run history and population
    /// summary.
    [<Literal>]
    let TableRoute = "/table"

    /// Page route of the drill-down: paged rows of one table and the
    /// provenance of one fact.
    [<Literal>]
    let RowsRoute = "/rows"

    /// The shell sidebar id of one of the browse module's pages — the
    /// value `NavigationRequest.request` takes.
    let sidebarId (route: string) : string = ModuleId + route

    /// Whether a published module list (the shell's `RegisteredModules`
    /// snapshot, as module ids) carries the browse module. Every link
    /// into the surface is gated on this.
    let isComposed (moduleIds: string list) : bool = List.contains ModuleId moduleIds

    /// Event topic: open one table's detail page. Payload: the table id.
    [<Literal>]
    let OpenTableTopic = "facts/open-table"

    /// Event topic: open the tables that carry one metric. Payload: the
    /// metric id. The list page filters to those tables, and opens the
    /// table directly when exactly one carries it.
    [<Literal>]
    let OpenMetricTopic = "facts/open-metric"

    /// Event topic: open one fact's row and provenance. Payload: the fact
    /// id.
    [<Literal>]
    let OpenFactTopic = "facts/open-fact"

    /// `NarrativeDocSource.ModuleId` of a coverage narrative —
    /// the fact store's `_facts` source suffixed `.coverage`. Pinned
    /// against the producing constant by the fact tier's tests.
    [<Literal>]
    let CoverageNarrativeModuleId = "_facts.coverage"

    /// Prefix of a coverage narrative's settings key; the rest of the key
    /// is the metric id (`metric-coverage:<metricId>`).
    [<Literal>]
    let CoverageSettingsKeyPrefix = "metric-coverage:"

    /// The metric a knowledge document describes, when its narrative
    /// provenance (module id + settings key) is a coverage narrative's.
    /// `None` for every other document.
    let coverageMetric (moduleId: string) (settingsKey: string) : string option =
        if
            moduleId = CoverageNarrativeModuleId
            && not (isNull settingsKey)
            && settingsKey.StartsWith CoverageSettingsKeyPrefix
            && settingsKey.Length > CoverageSettingsKeyPrefix.Length
        then
            Some(settingsKey.Substring CoverageSettingsKeyPrefix.Length)
        else
            None

    /// `CustomNotification` key published once per committed fact-table
    /// run, never per fact. The payload carries the table id, the run id
    /// and the run's counts — existence-level figures, never a value.
    [<Literal>]
    let RunCommittedNotificationKey = "Facts.TableRunCommitted"