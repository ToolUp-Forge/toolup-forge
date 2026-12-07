// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module SharedTypes

open System
open ToolUp.Platform
open ToolUp.Platform.Narrative

// ─── Ingestion status ─────────────────────────────────────────────

type IngestionStatus =
    | Queued
    | ExtractingText
    | Embedding of chunksProcessed: int * chunksTotal: int
    | Complete of chunkCount: int
    | Failed of reason: string
    /// The upload was refused by the deployment's
    /// `KnowledgeUploadPolicy` (oversize, disallowed extension, or an
    /// unsafe filename) *before* anything was persisted. The returned
    /// `KnowledgeDocument` carries this status purely so the client can
    /// surface the reason; nothing is stored, so it never appears in
    /// `GetDocuments` / `GetStatus`.
    | UploadRejected of reason: string
    /// The document was stored (its original stays
    /// downloadable) but no extractor recognised its type, so it is not
    /// searchable. Distinct from `Complete 0` (a recognised-but-empty
    /// file) so the UI badges "stored, not searchable" honestly rather
    /// than implying a successful index.
    | UnsupportedFormat of detail: string
    /// The document was stored, its type IS recognised, and
    /// it yielded no text because it has no text layer to yield: a
    /// scanned PDF, a photographed page, an image upload. Recovering
    /// that content needs an `IOcrProvider` companion, and this
    /// deployment composed none.
    ///
    /// This exists because the honest alternative did not: before it,
    /// such an upload reported `Complete 0` — a successful index of
    /// nothing — so the user was told their scan was searchable when it
    /// was not, and the operator got no signal that OCR was the missing
    /// piece. Distinct from `UnsupportedFormat` (the type itself is not
    /// recognised) and from `Failed` (nothing went wrong; a capability
    /// is simply absent). `detail` names the remedy, not just the
    /// symptom.
    | OcrUnavailable of detail: string

/// One chunk's outcome, as the ingestion lattice applies it.
type ChunkOutcome =
    | ChunkIndexed
    | ChunkFailed of reason: string

/// The ingestion lattice: which statuses are terminal, and how one chunk
/// outcome moves an attempt.
[<RequireQualifiedAccess>]
module IngestionStatus =

    /// True for a status that will not change again within its attempt.
    /// Only a new attempt re-seeds a document that holds one.
    let isTerminal (status: IngestionStatus) : bool =
        match status with
        | Queued
        | ExtractingText
        | Embedding _ -> false
        | Complete _
        | Failed _
        | UploadRejected _
        | UnsupportedFormat _
        | OcrUnavailable _ -> true

    /// One chunk outcome applied to an attempt that enqueued `target`
    /// chunks: a failure settles it `Failed`, the chunk that reaches the
    /// target settles it `Complete target`, any other success advances
    /// `Embedding`. A terminal status is never left, so the step is `None`.
    let step (target: int) (status: IngestionStatus) (outcome: ChunkOutcome) : IngestionStatus option =
        let processed =
            match status with
            | Embedding(p, _) -> Some p
            | Queued
            | ExtractingText -> Some 0
            | _ -> None

        match processed, outcome with
        | None, _ -> None
        | Some _, ChunkFailed reason -> Some(Failed reason)
        | Some p, ChunkIndexed when p + 1 >= target -> Some(Complete target)
        | Some p, ChunkIndexed -> Some(Embedding(p + 1, target))

// ─── Provenance ───────────────────────────────────────────────────

/// Typed provenance — the exact location within a source document from which
/// a chunk was extracted. Serialised into TextChunk.Metadata at ingestion and
/// deserialised at retrieval so retrieved facts can be traced to their origin.
type SourceLocation =
    | Page of number: int
    | Slide of number: int * title: string option
    | Sheet of name: string * rowRange: string option
    | Section of heading: string
    | RowGroup of startRow: int * endRow: int

/// Full provenance record for a text chunk. Stored as JSON in `TextChunk.Metadata["_source"]`.
type SourceReference = {
    DocumentId: string
    DocumentName: string
    /// "pdf" | "pptx" | "docx" | "xlsx" | "csv"
    FileType: string
    Location: SourceLocation
    IndexedAt: DateTimeOffset
}

module SourceLocation =
    /// Map the KB-side provenance location onto the neutral
    /// `ToolUp.Platform` `SourceLocator`. The neutral DU is
    /// deliberately smaller — slide titles and sheet row-ranges are
    /// dropped — so `ToolUp.Platform` never grows toward the KB's
    /// domain shape (GP 1). The mapping happens here, at the producer
    /// boundary; Platform/RAG code never sees `SourceLocation`.
    let toLocator (location: SourceLocation) : ToolUp.Platform.VectorKnowledgeTypes.SourceLocator =
        match location with
        | Page number -> ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Page number
        | Slide(number, _) -> ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Slide number
        | Sheet(name, _) -> ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Sheet name
        | Section heading -> ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Section heading
        | RowGroup(startRow, endRow) -> ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.RowGroup(startRow, endRow)

// ─── Source distinction ──────────────────────────────────────────

/// Identifies where a stored narrative came from — the analytical module
/// that produced it plus the settings that drove the analysis. Used by
/// the Knowledge Base to deduplicate stored narratives and to display
/// meaningful labels in the document list.
type NarrativeDocSource = {
    ModuleId: string
    PageRoute: string option
    SettingsKey: string
    SettingsDisplay: (string * string) list
    GeneratedAt: DateTimeOffset
}

/// Provenance for a user-authored note. Notes are free-form team prose
/// (decisions, conventions, "we chose X over Y because…") that a user
/// types directly into the Knowledge Base — no file, no source module.
/// `Author` is the user id that created the note; `LastEditedAt` is
/// `None` for an unedited note, `Some` after the first `UpdateNote`.
type NoteSource = {
    Title: string
    Author: string
    CreatedAt: DateTimeOffset
    LastEditedAt: DateTimeOffset option
}

/// Distinguishes user-uploaded files, narratives saved out of a running
/// module, and free-form Notes typed directly into the KB. Retrieval
/// keeps all three kinds in the same vector store but the UI, prompt
/// builders, and dedup logic all need to tell them apart.
type KnowledgeSource =
    | UploadedFile
    | FromNarrative of NarrativeDocSource
    | Note of NoteSource

// ─── Document record ──────────────────────────────────────────────

type KnowledgeDocument = {
    /// Stable GUID used as prefix for chunk IDs.
    Id: string
    FileName: string
    FileType: string
    UploadedAt: DateTimeOffset
    UploadedBy: string
    Status: IngestionStatus
    SizeBytes: int64
    /// Number of chunks enqueued at ingestion. Used to clean up the
    /// vector store when the document is deleted or an earlier version
    /// is overwritten by a new ingestion of the same narrative.
    ChunkCount: int
    Source: KnowledgeSource
    /// Lowercase SHA-256 hex of the raw uploaded bytes,
    /// stamped by `UploadDocument` so a scope-local re-upload of the
    /// same file short-circuits to this document instead of
    /// re-ingesting (see `KnowledgePolicies.Dedup`). `None` for notes,
    /// narratives, and documents ingested before the dedup landed —
    /// legacy entries never match, so the first re-upload of a legacy
    /// document still re-ingests once and the new entry then carries
    /// the hash. Deserialising a pre-14x index record leaves this
    /// `None` (missing JSON properties absorb leniently).
    ContentHash: string option
    /// 1-based version of THIS document's lineage. The
    /// `Id` is the stable lineage identity: a versioned re-upload
    /// supersedes in place (same `Id`, same `ChunkId` namespace, `{Id}:chunk:{n}`)
    /// and increments this, so the index always describes exactly one
    /// live document per lineage and retrieval structurally targets the
    /// current version — there is no stale-version chunk to filter out.
    /// Prior versions survive as immutable `KnowledgeDocumentVersion`
    /// records beside the document (GP 5) with their original bytes
    /// preserved.
    ///
    /// Always `>= 1` when read through `loadIndex`: a pre-510 index
    /// record carries no `Version` property at all, and a missing JSON
    /// *number* absorbs to `0` rather than to a sentinel we could
    /// detect later, so the store coerces `< 1` to `1` on load. Every
    /// legacy document is therefore version 1 of its own lineage, which
    /// is exactly what it is.
    Version: int
    /// Free-form document tags, normalised by
    /// `KnowledgeTags.normalise` (trimmed, lower-cased, de-duplicated,
    /// order-preserving, bounded). Set through
    /// `KnowledgeApi.SetDocumentTags`, and stamped into every one of the
    /// document's chunks as `_tag.{tag} = "true"` so
    /// `RetrievalRequest.Filters` can scope a query to them.
    ///
    /// **The tag vocabulary lives here rather than in a side index**, on
    /// the merits rather than by default. A tag is an attribute OF the
    /// document: a side index keyed by document id would be a second
    /// source of truth needing its own delete cascade, its own
    /// `ResetIndex` handling and a join on every `GetDocuments` call,
    /// and it would still have to reach the wire for a client to render
    /// or edit it. The earlier deferral chose the side index because
    /// widening a Fable-shared, persisted record was forbidden at the
    /// time; the operator lifted that on 2026-08-04 and the decision was
    /// re-taken on design grounds.
    ///
    /// The persisted-record hazard the deferral named is real and is
    /// handled the way Phase 510 handled it for `Version`: a pre-502.C
    /// `index.json` record carries no `Tags` property, and a missing
    /// JSON *list* deserialises to `null` — which F# `[]` is NOT — so
    /// `loadIndex` coerces null to `[]` once, at the store, rather than
    /// leaving an NRE waiting at each of the read sites. There is no
    /// `Fable.SimpleJson parseAs` exposure: `KnowledgeDocument` crosses
    /// the wire through ToolUp.Remoting and is not parsed client-side
    /// (grep-verified), so the throw-on-missing-field hazard that
    /// applies to `localStorage`-persisted client records does not
    /// apply here.
    Tags: string list
}

/// The document-tag vocabulary.
///
/// Tags exist to be FILTERED ON, so their whole job is to survive the
/// round trip from "what the user typed" to "a metadata key a strict
/// string-equality filter can match". Normalisation is therefore not
/// cosmetic: `"Policy "` and `"policy"` must be the same tag or a
/// filter silently returns nothing, which is the exact failure mode
/// Phase 502.A existed to remove.
module KnowledgeTags =

    /// Maximum tags per document. Every tag becomes a metadata key on
    /// every chunk, so the bound is on the chunk metadata size, not on
    /// anybody's taste in taxonomies.
    [<Literal>]
    let MaxTagsPerDocument = 24

    /// Maximum characters in one normalised tag.
    [<Literal>]
    let MaxTagLength = 48

    /// Chunk-metadata key for one tag: `_tag.{tag}`, stamped with the
    /// value `"true"`.
    ///
    /// **One key PER TAG rather than one joined `_tags` value**, and
    /// that shape is what makes tags work with the filter machinery
    /// exactly as it already ships. `RetrievalRequest.Filters` is
    /// AND-combined strict equality in which a chunk MISSING the key
    /// does not pass. A joined value could only ever be
    /// matched in full, so a two-tag document would be unreachable by a
    /// one-tag query; with a key per tag, `{"_tag.policy": "true"}`
    /// matches, and `{"_tag.policy": "true"; "_tag.2024": "true"}` is
    /// multi-tag AND for free. No pipeline change was needed for any of
    /// it — 502.C adds a vocabulary, not a filtering capability.
    let metadataKey (tag: string) = "_tag." + tag

    /// The value stamped under `metadataKey`. Presence is the signal;
    /// the value exists only because the filter compares values.
    [<Literal>]
    let MetadataValue = "true"

    /// Canonical form of one tag: trimmed, lower-cased (invariant),
    /// inner whitespace collapsed to single `-`, truncated to
    /// `MaxTagLength`. Returns `None` for anything that normalises to
    /// nothing.
    let normaliseOne (tag: string) : string option =
        if isNull tag then
            None
        else
            let collapsed =
                tag.Trim().ToLowerInvariant().Split([| ' '; '\t'; '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
                |> String.concat "-"

            if collapsed = "" then
                None
            else
                Some(
                    if collapsed.Length > MaxTagLength then
                        collapsed.Substring(0, MaxTagLength)
                    else
                        collapsed
                )

    /// Canonical form of a tag set: each tag normalised, empties
    /// dropped, duplicates removed, **input order preserved** (so a UI
    /// can show tags in the order they were typed), capped at
    /// `MaxTagsPerDocument`.
    let normalise (tags: string list) : string list =
        if isNull (box tags) then
            []
        else
            tags
            |> List.choose normaliseOne
            |> List.distinct
            |> List.truncate MaxTagsPerDocument

    /// Every chunk-metadata pair a document's tags contribute.
    let metadataPairs (tags: string list) : (string * string) list =
        tags |> normalise |> List.map (fun t -> metadataKey t, MetadataValue)

/// An immutable record of one superseded version of a
/// document lineage. Written once, at the moment a new version takes
/// over, and never mutated afterwards (GP 5): the current version is
/// described by the live `KnowledgeDocument` in `knowledge/index.json`,
/// and every version before it by one of these.
///
/// `DocumentId` is the lineage id — the same value as the live
/// `KnowledgeDocument.Id` — so a citation's
/// `RetrievedSource.OriginalRef.DocumentId` resolves to the lineage and
/// then to whichever version is asked for, without the chunk ids ever
/// having to encode a version.
type KnowledgeDocumentVersion = {
    /// The lineage id (= the live `KnowledgeDocument.Id`).
    DocumentId: string
    /// 1-based version number this record describes.
    Version: int
    FileName: string
    FileType: string
    SizeBytes: int64
    /// Chunk count this version indexed, retained so a later repair
    /// pass knows how much of the `ChunkId` namespace (`{docId}:chunk:{n}`) this
    /// version occupied.
    ChunkCount: int
    ContentHash: string option
    UploadedAt: DateTimeOffset
    UploadedBy: string
    /// Blob name of this version's preserved original bytes. The live
    /// version keeps the conventional `knowledge/{docId}/{fileName}`
    /// path; a superseded one is copied aside to
    /// `knowledge/{docId}/versions/{version}/{fileName}` before the live
    /// path is overwritten, so no version's bytes are ever lost to a
    /// re-upload.
    OriginalBlobName: string
    /// When this version stopped being current. `None` on the
    /// synthesised record for the version that is current right now.
    SupersededAt: DateTimeOffset option
}

// ─── Narrative ingestion ─────────────────────────────────────────

/// Parameters for saving a `NarrativeDocument` into the Knowledge Base.
/// The document must carry a `Provenance` — the server rejects documents
/// without it because dedup and labelling both rely on it.
///
/// `Overwrite` lets the client confirm a deliberate replacement after
/// seeing a `DuplicateExists` error: the client re-submits the same
/// request with `Overwrite = true`.
type IngestNarrativeRequest = {
    Document: NarrativeDocument
    Overwrite: bool
}

/// Error outcomes for `IngestNarrative`. `DuplicateExists` carries the
/// existing stored document so the UI can show "previous version from
/// {Date}" in the overwrite prompt.
type IngestNarrativeError =
    | MissingProvenance
    | DuplicateExists of existing: KnowledgeDocument
    | IngestFailed of reason: string

// ─── Real-time status notification ───────────────────────────────

/// Wire-format key for the `CustomNotification` published by the
/// ingestion observer when a document's status reaches a terminal
/// state. The AI Assistant chat surface subscribes to it via
/// `NotificationClient` so the user sees ingestion completing without
/// waiting for the next 2s status poll.
[<Literal>]
let IngestionStatusNotificationKey = "KnowledgeBase.IngestionStatus"

/// Payload of `CustomNotification(IngestionStatusNotificationKey, _)`.
/// Serialised on the server with `FableConverters`; parsed on the
/// client with `Fable.SimpleJson`. Fires once per terminal status —
/// incremental progress is noise in chat.
///
/// Wire shape is intentionally flat (no embedded DU): subscribers in
/// other companion packages (e.g. the AI Assistant chat surface) parse
/// this without having to mirror the `IngestionStatus` DU across the
/// module boundary.
type IngestionStatusUpdate = {
    DocumentId: string
    FileName: string
    /// The terminal status: "Complete", "Failed", "UnsupportedFormat",
    /// "OcrUnavailable" or "UploadRejected". A subscriber ignores a value
    /// it does not render.
    Outcome: string
    /// Chunk count when `Outcome = "Complete"`, 0 otherwise.
    ChunkCount: int
    /// The failure reason or the status detail for every outcome but
    /// "Complete", empty for "Complete".
    ErrorReason: string
    UploadedBy: string
}

// ─── Inventory summary notification ──────────────────────────────

/// Wire-format key for the `CustomNotification` published whenever the
/// team's knowledge-base inventory changes (document/note added,
/// removed, or edited; standing AI-context entry saved). Subscribers in
/// other companion packages — typically the AI Assistant side panel —
/// use this to maintain a presence badge ("KB has N items") without
/// pulling on `KnowledgeApi` directly, which would create a forbidden
/// `AI → KnowledgeBase` compile-time edge.
///
/// External KB replacements that want their inventory surfaced in the
/// AI panel must publish a `CustomNotification` with this exact key and
/// an `InventorySummary`-shaped JSON payload.
[<Literal>]
let InventoryUpdatedNotificationKey = "KnowledgeBase.InventoryUpdated"

/// Payload of `CustomNotification(InventoryUpdatedNotificationKey, _)`.
/// Serialised on the server with `FableConverters`; parsed on the
/// client with `Fable.SimpleJson`. Fired on every additive or destructive
/// inventory change — fine-grained enough for badges, coarse enough that
/// downstream consumers don't have to reason about per-document state.
type InventorySummary = {
    /// Total uploaded documents in the team's KB (including failed and
    /// in-progress ingests — the badge is presence-of-content, not
    /// retrieval-readiness).
    DocumentCount: int
    /// Total free-form notes in the team's KB.
    NoteCount: int
    /// Whether a standing AI-context entry has been written. Tracked
    /// separately because it carries different semantics from notes — a
    /// single entry that's always-injected, not a searchable collection.
    HasAIContext: bool
    /// Server-side timestamp of the change that produced this snapshot.
    /// Used by the badge to ignore out-of-order publishes.
    LastUpdated: DateTime
    /// Up to 5 zero-state suggested questions tailored to the team's
    /// current KB content. Empty when the KB has no documents or notes.
    /// AI clients render these as clickable affordances on a fresh
    /// (empty) conversation. Carrying them in the inventory payload
    /// keeps the AI client free of any KB compile-time dependency —
    /// same wire-format channel as the existing badge.
    SuggestedQuestions: string list
}

// ─── Original-document retrieval ─────────────────────

/// Wire record returned by `KnowledgeApi.GetOriginalDocument` — the
/// *original* ingested bytes behind a `KnowledgeDocument`, plus the
/// metadata a client needs to save or render them. Raw originals
/// persist at upload (`knowledge/{docId}/{filename}`) and survive
/// ingestion; this record is the first-class retrieval shape so
/// callers never rebuild the blob-name convention by hand.
type OriginalDocument = {
    /// Original file name (e.g. "Q3 brand audit.pdf"; "note.md" bodies
    /// surface under the note's display file name).
    FileName: string
    /// MIME content type ("application/pdf", "text/markdown", …) so a
    /// client can set the download / render disposition directly.
    ContentType: string
    /// Size of `Content` in bytes.
    SizeBytes: int64
    /// The original document bytes.
    Content: byte[]
}

/// The content types a knowledge-base original is stored under. The
/// server's extension map (`OriginalSourceResolver.contentTypeFor`)
/// returns these, and `OriginalDisposition` reads its passive set from
/// them, so the two cannot drift apart.
[<RequireQualifiedAccess>]
module OriginalContentType =
    /// PDF.
    [<Literal>]
    let Pdf = "application/pdf"

    /// PowerPoint (OpenXml).
    [<Literal>]
    let Pptx =
        "application/vnd.openxmlformats-officedocument.presentationml.presentation"

    /// Word (OpenXml).
    [<Literal>]
    let Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document"

    /// Excel (OpenXml).
    [<Literal>]
    let Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"

    /// Comma-separated values.
    [<Literal>]
    let Csv = "text/csv"

    /// Plain text.
    [<Literal>]
    let PlainText = "text/plain"

    /// Markdown (notes and `.md` uploads).
    [<Literal>]
    let Markdown = "text/markdown"

    /// PNG image.
    [<Literal>]
    let Png = "image/png"

    /// JPEG image.
    [<Literal>]
    let Jpeg = "image/jpeg"

    /// GIF image.
    [<Literal>]
    let Gif = "image/gif"

    /// WebP image.
    [<Literal>]
    let Webp = "image/webp"

    /// The safe download disposition: a browser never renders it.
    [<Literal>]
    let OctetStream = "application/octet-stream"

/// How a client hands an original's bytes to the browser. A `blob:` URL
/// is same-origin with the app, so opening stored bytes under an active
/// type (`text/html`, `image/svg+xml`, `application/xhtml+xml`, ...)
/// would run their script in the app's origin. Only a passive type is
/// opened; everything else is downloaded as `application/octet-stream`.
[<RequireQualifiedAccess>]
type OriginalDisposition =
    /// Open the bytes under their own (passive) content type.
    | Open
    /// Deliver the bytes as an `application/octet-stream` download.
    | Download

[<RequireQualifiedAccess>]
module OriginalDisposition =
    /// The content types a browser renders without running script. An
    /// allow-list: a type absent from it is downloaded, never opened.
    let passiveContentTypes: Set<string> =
        set [
            OriginalContentType.Pdf
            OriginalContentType.Pptx
            OriginalContentType.Docx
            OriginalContentType.Xlsx
            OriginalContentType.Csv
            OriginalContentType.PlainText
            OriginalContentType.Markdown
            OriginalContentType.Png
            OriginalContentType.Jpeg
            OriginalContentType.Gif
            OriginalContentType.Webp
        ]

    /// `Open` for a passive content type (parameters such as `charset`
    /// and letter case ignored), `Download` for an active, unknown,
    /// empty or null one.
    let forContentType (contentType: string) : OriginalDisposition =
        let essence =
            if isNull contentType then
                ""
            else
                contentType.Split(';').[0].Trim().ToLowerInvariant()

        if passiveContentTypes.Contains essence then
            OriginalDisposition.Open
        else
            OriginalDisposition.Download

/// Typed refusals for `KnowledgeApi.GetOriginalDocument`. Absence and
/// denial are results, never exceptions (GP 9).
type KnowledgeBaseError =
    /// The document id is not visible in the caller's scope — it may
    /// belong to another team or not exist at all. Deliberately
    /// indistinguishable so out-of-scope callers cannot probe for
    /// document existence (GP 4); a denial audit is emitted.
    | NotInScope
    /// The document exists in the caller's scope but its source kind
    /// has no retrievable original (module-generated narratives,
    /// AI-context entries), or the underlying blob is gone. Resolution
    /// is per-`KnowledgeSource` via `IOriginalSourceResolver`.
    | NoOriginalAvailable
    /// The fetch failed for an operational reason (storage error).
    /// Carries the underlying message for diagnostics.
    | OriginalRetrievalFailed of reason: string

// ─── Original-document preview ───────────────────────
//
// Phase 106 gave a citation a `SourceLocator` — *where* in the original
// the answer came from. Phase 102/104 gave the caller the original's
// bytes. Nothing tied the two together, so every consumer had to
// re-derive "open the PDF at page 4 and highlight it" from two
// unrelated values. `PreviewAnchor` + `PreviewTarget` are that tie: a
// neutral, viewer-agnostic descriptor a consumer's PDF / PPTX / HTML
// viewer reads to open-at-and-highlight. The SDK ships no viewer
// (GP 1) — only the seam, the descriptor, and the projection.

/// Where a consumer's viewer should open the original document, and
/// what it should highlight. Deliberately *neutral*: it names a
/// location in document terms (page, slide, sheet, heading, row range,
/// character range), never a viewer API, a DOM selector, or a
/// URL-fragment convention — so one anchor serves a PDF.js viewer, a
/// server-side render, and a plain download alike.
///
/// `RequireQualifiedAccess` because the case names collide with
/// `SourceLocation`'s, which files commonly open alongside this one.
///
/// **Consuming each case** (the documented anchor contract; see
/// `docs/migrations/200-original-document-preview-anchor-highlight-seam.md`):
///
///   * `Page n` — PDF viewers: scroll to 1-based page `n`
///     (`#page=n` in the PDF open-parameters convention).
///   * `Slide n` — PPTX viewers: 1-based slide index.
///   * `Sheet name` — XLSX viewers: activate the named worksheet.
///   * `Section heading` — DOCX / HTML / markdown: locate the heading
///     text and scroll to it. Text, not an id — the SDK does not
///     control the viewer's id scheme.
///   * `Rows(from, to)` — CSV / tabular: inclusive 1-based *source*
///     row range, header row included in the numbering.
///   * `CharRange(from, to)` — a document-relative character span,
///     half-open `[from, to)`, for text-shaped originals where a
///     citation carries exact offsets rather than a structural
///     location. This is the case a character-offset citation span maps
///     onto (see `PreviewAnchor.ofCharSpan`).
///   * `WholeDocument` — no precise anchor is known. Open at the top
///     and highlight nothing. Never fabricated into a guessed page
///     (GP 9): absence is a case, not a default of 1.
[<RequireQualifiedAccess>]
type PreviewAnchor =
    /// 1-based page within a paginated document (PDF).
    | Page of number: int
    /// 1-based slide within a presentation (PPTX).
    | Slide of number: int
    /// Worksheet name within a workbook (XLSX).
    | Sheet of name: string
    /// Section heading text within a structured document (DOCX, md).
    | Section of heading: string
    /// Inclusive 1-based source-row range within tabular data (CSV).
    | Rows of startRow: int * endRow: int
    /// Half-open `[startOffset, endOffset)` document-relative character
    /// span for text-shaped originals.
    | CharRange of startOffset: int * endOffset: int
    /// No precise anchor — open at the top, highlight nothing.
    | WholeDocument

module PreviewAnchor =
    /// Project the neutral `SourceLocator` a citation carries (Phase
    /// 106) onto the anchor a viewer consumes. Total and lossless in
    /// the direction that matters: every locator case has an anchor,
    /// and a citation with *no* locator becomes `WholeDocument` rather
    /// than a fabricated page 1 (GP 9).
    let ofLocator (locator: ToolUp.Platform.VectorKnowledgeTypes.SourceLocator option) : PreviewAnchor =
        match locator with
        | None -> PreviewAnchor.WholeDocument
        | Some(ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Page number) -> PreviewAnchor.Page number
        | Some(ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Slide number) -> PreviewAnchor.Slide number
        | Some(ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Sheet name) -> PreviewAnchor.Sheet name
        | Some(ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.Section heading) -> PreviewAnchor.Section heading
        | Some(ToolUp.Platform.VectorKnowledgeTypes.SourceLocator.RowGroup(startRow, endRow)) ->
            PreviewAnchor.Rows(startRow, endRow)

    /// Project a **document-relative character span** onto a
    /// `CharRange` anchor. Takes a plain offset pair rather than any
    /// citation-span type so the preview seam never grows a dependency
    /// on a retrieval-side record: a caller holding a span record maps
    /// it here at its own boundary, exactly as `SourceLocation.toLocator`
    /// maps at the producer boundary.
    ///
    /// A degenerate span (negative start, or an end at or before the
    /// start) degrades to `WholeDocument` — a viewer asked to highlight
    /// nothing should open the document, not throw or highlight a
    /// nonsense range.
    let ofCharSpan (startOffset: int) (endOffset: int) : PreviewAnchor =
        if startOffset < 0 || endOffset <= startOffset then
            PreviewAnchor.WholeDocument
        else
            PreviewAnchor.CharRange(startOffset, endOffset)

/// How the original's bytes reach the consumer's viewer.
///
/// `Inline` embeds the `OriginalDocument` (the Phase 102 wire record) —
/// simplest, and what a deployment that composes nothing extra gets.
/// `SignedUrl` hands back a **time-bound** URL instead, so large
/// originals are fetched directly from storage rather than streamed
/// through the API — the same byte-light posture `IMediaLibrary` takes
/// for range-served media. The URL carries its own expiry so
/// a client can tell a stale link from a denied one without a round trip.
[<RequireQualifiedAccess>]
type PreviewContent =
    /// The original bytes, inline.
    | Inline of original: OriginalDocument
    /// A time-bound URL and the instant it stops working (UTC).
    | SignedUrl of url: string * expiresAt: DateTimeOffset

/// Everything a consumer's viewer needs to open the original document
/// at the cited location: the content reference plus the neutral anchor.
/// Carries the original's metadata at the top level so the
/// `SignedUrl` delivery mode can pick a viewer by content type without
/// first downloading anything.
///
/// For `PreviewContent.Inline`, `FileName` / `ContentType` / `SizeBytes`
/// mirror the embedded `OriginalDocument`'s fields — construct through
/// `PreviewTarget.ofOriginal` / `PreviewTarget.withSignedUrl` so the two
/// cannot diverge.
type PreviewTarget = {
    /// The `KnowledgeDocument.Id` this preview is of.
    DocumentId: string
    /// Original file name (e.g. "Q3 brand audit.pdf").
    FileName: string
    /// MIME content type — which viewer to pick.
    ContentType: string
    /// Size of the original in bytes.
    SizeBytes: int64
    /// How the bytes are delivered.
    Content: PreviewContent
    /// Where to open, and what to highlight.
    Anchor: PreviewAnchor
}

module PreviewTarget =
    /// Inline-delivery target over a resolved original.
    let ofOriginal (documentId: string) (anchor: PreviewAnchor) (original: OriginalDocument) : PreviewTarget = {
        DocumentId = documentId
        FileName = original.FileName
        ContentType = original.ContentType
        SizeBytes = original.SizeBytes
        Content = PreviewContent.Inline original
        Anchor = anchor
    }

    /// Signed-URL-delivery target over a resolved original: the same
    /// metadata, but the bytes stay out of the response.
    let withSignedUrl
        (documentId: string)
        (anchor: PreviewAnchor)
        (original: OriginalDocument)
        (url: string)
        (expiresAt: DateTimeOffset)
        : PreviewTarget =
        {
            DocumentId = documentId
            FileName = original.FileName
            ContentType = original.ContentType
            SizeBytes = original.SizeBytes
            Content = PreviewContent.SignedUrl(url, expiresAt)
            Anchor = anchor
        }

// ─── Upload policy ────────────────────────────────────

/// How an upload whose type no extractor recognises is handled.
/// `Reject` refuses it outright (a typed `UploadRejected`); `AcceptUnindexed`
/// stores the original (so it stays downloadable) but flags it
/// `UnsupportedFormat` — stored, never searchable.
type UnsupportedUploadHandling =
    | Reject
    | AcceptUnindexed

/// Compose-time Knowledge Base upload policy. Every lever is opt-in;
/// the default (`KnowledgeUploadPolicy.permissive`, what a deployment
/// that never calls `withUploadPolicy` gets) imposes no size cap and no
/// type allowlist and stores unrecognised types unindexed — pre-119
/// behaviour, save for the always-on filename sanitisation and the
/// `Complete 0` → `UnsupportedFormat` status fix. Value-typed (GP 12),
/// opt-in (GP 13).
type KnowledgeUploadPolicy = {
    /// Hard ceiling on a single upload's byte length, enforced at the KB
    /// boundary *before* the bytes are persisted. `None` = no KB-level
    /// cap (the only lever is then Kestrel's `MaxRequestBodySize`, which
    /// holds the whole `byte[]` in memory through Remoting + extraction).
    MaxUploadBytes: int64 option
    /// Extension allowlist — lower-case, no leading dot (e.g.
    /// `Set.ofList [ "pdf"; "csv" ]`). `None` allows any extension; an
    /// upload whose extension is absent from a `Some` set is rejected.
    AllowedExtensions: Set<string> option
    /// What to do when no extractor recognises the upload's type.
    OnUnsupportedType: UnsupportedUploadHandling
    /// Explicit opt-out for the `Team` / `MultiTeam` preflight `Warning`
    /// that fires when `MaxUploadBytes = None` (an in-memory-DoS lever in
    /// a shared deployment). Mirrors `AcceptSharedEmbeddingCacheInTeamMode`.
    /// `false` by default; set `true` to accept unbounded uploads and
    /// silence the warning.
    AcceptUnboundedUploads: bool
}

module KnowledgeUploadPolicy =
    /// The default policy: no size cap, no allowlist, unrecognised types
    /// stored-but-unsearchable. Pre-119 behaviour (modulo the always-on
    /// filename sanitisation and the `UnsupportedFormat` status fix).
    /// Resolved when a deployment never composes `withUploadPolicy`.
    let permissive: KnowledgeUploadPolicy = {
        MaxUploadBytes = None
        AllowedExtensions = None
        OnUnsupportedType = AcceptUnindexed
        AcceptUnboundedUploads = false
    }

    /// `true` when `ext` (lower-case, no leading dot) is admitted by the
    /// policy's allowlist (`None` = allow all).
    let allowsExtension (ext: string) (policy: KnowledgeUploadPolicy) : bool =
        match policy.AllowedExtensions with
        | None -> true
        | Some allowed -> allowed.Contains ext

    /// `Some reason` when `byteLength` exceeds the policy's cap,
    /// `None` otherwise (no cap, or within it).
    let exceedsSizeCap (byteLength: int64) (policy: KnowledgeUploadPolicy) : string option =
        match policy.MaxUploadBytes with
        | Some max when byteLength > max ->
            Some(sprintf "file is %d bytes, exceeding the %d-byte upload limit" byteLength max)
        | _ -> None

    /// `true` when the preflight validator should warn: a `Team` /
    /// `MultiTeam` deployment (`teamScoped`) left `MaxUploadBytes`
    /// unset and did not explicitly accept unbounded uploads. The
    /// uncapped in-memory `byte[]` is then a per-tenant DoS lever.
    let warnsUncappedInTeamMode (teamScoped: bool) (policy: KnowledgeUploadPolicy) : bool =
        teamScoped && policy.MaxUploadBytes.IsNone && not policy.AcceptUnboundedUploads

// ─── Per-scope quota + retention ─────────────────────

/// Compose-time per-scope Knowledge Base storage quota — the corpus-level
/// sibling of `KnowledgeUploadPolicy`, which caps ONE upload. Both levers
/// are `None` by default (`KnowledgeQuotaPolicy.unlimited`, what a
/// deployment that never calls `withKnowledgeQuota` gets), so an
/// uncomposed deployment is byte-for-byte its pre-512 self: no count is
/// taken, no refusal is possible (GP 11 / GP 13). Value-typed (GP 12).
///
/// The quota is always evaluated against the caller's **resolved scope**
/// — the container the server-side scope resolver produced, never a
/// caller-supplied id — so one team's corpus can never consume another
/// team's headroom (GP 4).
type KnowledgeQuotaPolicy = {
    /// Maximum number of `KnowledgeDocument`s a scope may hold. `None` =
    /// unlimited. Counted across every `KnowledgeSource` kind — uploads,
    /// notes, and committed narratives all occupy the same index, so the
    /// cap describes the corpus a scope actually carries.
    MaxDocuments: int option
    /// Maximum total `SizeBytes` across a scope's documents. `None` =
    /// unlimited. Distinct from `KnowledgeUploadPolicy.MaxUploadBytes`,
    /// which is a per-file in-memory-DoS guard; this bounds accumulated
    /// storage growth.
    MaxBytes: int64 option
}

module KnowledgeQuotaPolicy =
    /// The default: no document-count cap, no byte cap. Resolved when a
    /// deployment never composes `withKnowledgeQuota` — pre-512 behaviour
    /// exactly (GP 11).
    let unlimited: KnowledgeQuotaPolicy = { MaxDocuments = None; MaxBytes = None }

    /// `true` when neither lever is set — the upload path can then skip
    /// the usage tally entirely (GP 13: an uncomposed deployment pays
    /// nothing, not even a `List.sumBy`).
    let isUnlimited (policy: KnowledgeQuotaPolicy) : bool =
        policy.MaxDocuments.IsNone && policy.MaxBytes.IsNone

    /// `Some reason` when admitting one more document of `incomingBytes`
    /// would breach the scope's quota, `None` otherwise. The reason is
    /// user-legible on purpose — it is surfaced verbatim through the
    /// existing `IngestionStatus.UploadRejected` (a quota breach IS a
    /// pre-persist policy refusal, so it needs no new status case) and
    /// has to tell the uploader what to delete, not merely that they
    /// were refused (GP 9).
    ///
    /// The document cap is evaluated as "does the scope already hold
    /// `MaxDocuments`" and the byte cap as "would current + incoming
    /// exceed `MaxBytes`" — so a policy of `MaxDocuments = Some 0` or
    /// `MaxBytes = Some 0` refuses every upload rather than admitting a
    /// first freebie.
    let exceeds
        (currentDocuments: int)
        (currentBytes: int64)
        (incomingBytes: int64)
        (policy: KnowledgeQuotaPolicy)
        : string option =
        match policy.MaxDocuments with
        | Some maxDocs when currentDocuments >= maxDocs ->
            Some(
                sprintf
                    "knowledge-base document quota reached — this scope holds %d of %d permitted documents. Delete an existing document before uploading another."
                    currentDocuments
                    maxDocs
            )
        | _ ->
            match policy.MaxBytes with
            | Some maxBytes when currentBytes + incomingBytes > maxBytes ->
                Some(
                    sprintf
                        "knowledge-base storage quota reached — this scope uses %d of %d permitted bytes and the upload adds %d. Delete an existing document before uploading another."
                        currentBytes
                        maxBytes
                        incomingBytes
                )
            | _ -> None

/// Compose-time per-scope age-based retention. `MaxAge = None`
/// (`KnowledgeRetentionPolicy.retainForever`, what a deployment that
/// never calls `withKnowledgeRetention` gets) retains everything
/// forever — pre-512 behaviour, and the reason an uncomposed deployment
/// registers no sweep job at all (GP 11 / GP 13).
///
/// Expiry is deliberately **per source kind**. An uploaded file ageing
/// out of a corpus is routine; a hand-authored note or a committed
/// narrative disappearing on a timer is a data-loss surprise, so both
/// are opt-in on top of `MaxAge` rather than swept by default.
type KnowledgeRetentionPolicy = {
    /// Documents whose `UploadedAt` is older than this are purged on the
    /// next sweep. `None` = retain forever (no sweep is scheduled).
    MaxAge: TimeSpan option
    /// Expire `Note` documents too. `false` by default.
    ExpireNotes: bool
    /// Expire `FromNarrative` documents too. `false` by default.
    ExpireNarratives: bool
    /// Five-field cron expression for the sweep, in the subset
    /// `IJobScheduler` validates (`*`, integers, comma lists, `*/N`).
    /// Defaults to 03:00 daily — off the ingestion peak, and `Minute`
    /// precision so the in-process scheduler accepts it (GP 12 rule 6).
    SweepSchedule: string
}

module KnowledgeRetentionPolicy =
    /// The default: nothing ever expires, uploads-only if a `MaxAge` is
    /// later set, daily 03:00 sweep cadence.
    let retainForever: KnowledgeRetentionPolicy = {
        MaxAge = None
        ExpireNotes = false
        ExpireNarratives = false
        SweepSchedule = "0 3 * * *"
    }

    /// `true` when the policy can never expire anything — no `MaxAge`.
    /// The compose helper reads this to decide whether to register the
    /// sweep job at all.
    let isInert (policy: KnowledgeRetentionPolicy) : bool = policy.MaxAge.IsNone

    /// `true` when `source`'s kind is in scope for expiry under `policy`.
    let appliesTo (source: KnowledgeSource) (policy: KnowledgeRetentionPolicy) : bool =
        match source with
        | UploadedFile -> true
        | Note _ -> policy.ExpireNotes
        | FromNarrative _ -> policy.ExpireNarratives

    /// `true` when `doc` is past `MaxAge` *and* its source kind is in
    /// scope. Pure — the sweep's whole selection decision, testable
    /// without storage, a scheduler, or a clock.
    let isExpired (now: DateTimeOffset) (policy: KnowledgeRetentionPolicy) (doc: KnowledgeDocument) : bool =
        match policy.MaxAge with
        | None -> false
        | Some maxAge -> appliesTo doc.Source policy && now - doc.UploadedAt > maxAge

    /// The expired subset of `docs`, in index order. `retainForever`
    /// returns `[]` for any input — the GP 11 guarantee stated as code.
    let selectExpired
        (now: DateTimeOffset)
        (policy: KnowledgeRetentionPolicy)
        (docs: KnowledgeDocument list)
        : KnowledgeDocument list =
        docs |> List.filter (isExpired now policy)

/// Per-scope Knowledge Base usage against the composed quota — what the
/// UI renders as a headroom bar and what the dev endpoint reports.
/// Wholly *derived* from the scope's document index plus the composed
/// `KnowledgeQuotaPolicy`; nothing new is persisted for it, so it can
/// never drift from the corpus it describes.
type KnowledgeScopeUsage = {
    /// Documents the scope currently holds, all source kinds.
    DocumentCount: int
    /// Sum of `SizeBytes` across those documents.
    TotalBytes: int64
    /// The composed caps, echoed so a client can render "12 / 50"
    /// without a second round-trip. `None` = that lever is unlimited.
    MaxDocuments: int option
    MaxBytes: int64 option
    /// Headroom, floored at zero. `None` exactly when the corresponding
    /// cap is `None` — an unlimited quota has no "remaining" to render,
    /// which is a different statement from "zero remaining".
    DocumentsRemaining: int option
    BytesRemaining: int64 option
}

module KnowledgeScopeUsage =
    /// Project a scope's document index onto its usage against `policy`.
    let ofDocuments (policy: KnowledgeQuotaPolicy) (docs: KnowledgeDocument list) : KnowledgeScopeUsage =
        let count = List.length docs
        let bytes = docs |> List.sumBy _.SizeBytes

        {
            DocumentCount = count
            TotalBytes = bytes
            MaxDocuments = policy.MaxDocuments
            MaxBytes = policy.MaxBytes
            DocumentsRemaining = policy.MaxDocuments |> Option.map (fun m -> max 0 (m - count))
            BytesRemaining = policy.MaxBytes |> Option.map (fun m -> max 0L (m - bytes))
        }

    /// An empty scope under an unlimited quota — the zero value.
    let empty: KnowledgeScopeUsage = ofDocuments KnowledgeQuotaPolicy.unlimited []

// ─── Bulk / programmatic import ──────────────────────
//
// Corpus-scale ingestion: a zip of 500 documents, a programmatic batch,
// or a fetch-by-URL — instead of one browser interaction per file.
//
// **The single-item path is the only path.** Every item this surface
// admits is routed through `uploadDocument`, so the Phase 515 content
// scan, the Phase 14x dedup, the Phase 512 corpus quota, the Phase 510
// versioning decision and the Phase 119 policy checks all apply per
// item, in their established order, with no second copy of any of them.
// A bulk path that re-implemented persistence would be a bulk path that
// could silently skip a gate — which is precisely what four phases of
// upload-boundary work exists to prevent.
//
// What is genuinely new here is only what a batch adds: expanding an
// archive into items safely, deciding whether a URL may be fetched at
// all, and reporting per-item outcomes plus one completion signal.

/// Compose-time archive-expansion limits. Every lever is
/// a resource guard: a zip is attacker-controlled input whose declared
/// sizes are also attacker-controlled, so expansion is bounded on the
/// entry count, on each entry, on the total, AND on the compression
/// ratio — a 42 KB archive that declares 4.5 GB of content passes an
/// entry-count check and a per-entry check and is still a bomb.
///
/// **Unlike every other KB policy in this file, the defaults here are
/// NOT permissive.** GP 11 asks that an existing deployment be
/// byte-for-byte unchanged when it upgrades, and it is: the pre-511
/// single-file upload path takes none of these levers, and a deployment
/// that never calls `ImportBatch` never reaches them. But bulk import is
/// a NEW surface, and shipping a new archive-expansion surface whose
/// out-of-the-box posture is "no bomb guards" would be a defect dressed
/// as a default. A deployment that genuinely wants larger archives raises
/// the caps deliberately.
type ArchiveImportPolicy = {
    /// Maximum entries an archive may declare. `None` = unbounded.
    MaxEntries: int option
    /// Maximum uncompressed bytes for any single entry. `None` =
    /// unbounded.
    MaxEntryBytes: int64 option
    /// Maximum uncompressed bytes summed across every entry. `None` =
    /// unbounded.
    MaxTotalUncompressedBytes: int64 option
    /// Maximum ratio of total uncompressed bytes to the archive's own
    /// byte length. `None` = unbounded. This is the lever that catches a
    /// bomb whose individual entries are each modest.
    MaxCompressionRatio: float option
}

module ArchiveImportPolicy =
    /// The default a deployment gets without calling
    /// `withArchiveImportPolicy`: 1,000 entries, 100 MB per entry, 1 GB
    /// total, 100:1 ratio. Chosen to be uncontroversial for a real
    /// migration batch and hostile to a bomb.
    let defaults: ArchiveImportPolicy = {
        MaxEntries = Some 1_000
        MaxEntryBytes = Some 104_857_600L
        MaxTotalUncompressedBytes = Some 1_073_741_824L
        MaxCompressionRatio = Some 100.0
    }

    /// Every guard off. Exists so a deployment can state that choice
    /// explicitly (and so the falsification step has something to flip);
    /// it is never what an uncomposed deployment resolves.
    let unbounded: ArchiveImportPolicy = {
        MaxEntries = None
        MaxEntryBytes = None
        MaxTotalUncompressedBytes = None
        MaxCompressionRatio = None
    }

    /// Names every lever this policy leaves unbounded, in
    /// the order they appear on the type. `defaults` yields `[]`;
    /// `unbounded` yields all four.
    ///
    /// Pure and total so the compose-time validator states a *posture*
    /// rather than a verdict: the preflight prints these names back at
    /// the operator, and a deployment that genuinely wants an unguarded
    /// expander still gets one (`Warning`, never `Error` — GP 11).
    ///
    /// Note the ratio lever is the one that catches a bomb whose entries
    /// are each individually modest, so "MaxEntries and MaxEntryBytes are
    /// set" is not on its own a guarded posture.
    let unguardedLevers (policy: ArchiveImportPolicy) : string list = [
        if Option.isNone policy.MaxEntries then
            "MaxEntries"
        if Option.isNone policy.MaxEntryBytes then
            "MaxEntryBytes"
        if Option.isNone policy.MaxTotalUncompressedBytes then
            "MaxTotalUncompressedBytes"
        if Option.isNone policy.MaxCompressionRatio then
            "MaxCompressionRatio"
    ]

    /// `true` when at least one archive-expansion guard is off.
    let isUnguarded (policy: ArchiveImportPolicy) : bool =
        not (List.isEmpty (unguardedLevers policy))

/// Compose-time URL-ingestion allowlist. **Inert by
/// default and inert by construction**: `AllowedHosts` is a `Set`, the
/// empty set admits nothing, and there is no wildcard case — so a
/// deployment that never composes `withUrlIngestion` cannot fetch any
/// URL, and one that composes an empty allowlist cannot either. Server-
/// side request forgery is a class you close by having no reachable
/// fetch, not by filtering one.
///
/// Matching is **exact host equality, lower-cased** — deliberately not
/// suffix matching. `endsWith "example.com"` admits
/// `notexample.com` and `example.com.evil.test`, which is how allowlists
/// are usually defeated; a deployment wanting a subdomain lists it.
type UrlIngestionPolicy = {
    /// Exact hostnames a fetch may target. Empty = URL ingestion is
    /// inert.
    AllowedHosts: Set<string>
    /// Maximum redirect hops followed. Each hop is re-gated against this
    /// same policy, so a redirect can never leave the allowlist.
    MaxRedirects: int
    /// Hard ceiling on a fetched body, independent of the per-file
    /// `KnowledgeUploadPolicy.MaxUploadBytes` that applies afterwards.
    MaxResponseBytes: int64
    /// Per-request timeout in seconds.
    TimeoutSeconds: int
}

module UrlIngestionPolicy =
    /// The default: no host allowed, so no fetch is possible. What a
    /// deployment that never calls `withUrlIngestion` resolves.
    let disabled: UrlIngestionPolicy = {
        AllowedHosts = Set.empty
        MaxRedirects = 3
        MaxResponseBytes = 104_857_600L
        TimeoutSeconds = 30
    }

    /// Allow exactly these hosts (case-insensitive; stored lower-cased).
    let allowingHosts (hosts: string seq) : UrlIngestionPolicy = {
        disabled with
            AllowedHosts = hosts |> Seq.map (fun h -> h.Trim().ToLowerInvariant()) |> Set.ofSeq
    }

    /// `true` when no host is allowed — the fetch path is unreachable and
    /// nothing about it needs evaluating (GP 13).
    let isInert (policy: UrlIngestionPolicy) : bool = Set.isEmpty policy.AllowedHosts

    /// `true` when `host` is admitted. Exact, lower-cased equality — see
    /// the type's remarks on why this is not a suffix test.
    let allowsHost (host: string) (policy: UrlIngestionPolicy) : bool =
        not (isNull host)
        && policy.AllowedHosts.Contains(host.Trim().ToLowerInvariant())

    /// The allowlist size at or above which the compose-time
    /// preflight calls the egress surface *broad*.
    ///
    /// A threshold rather than a judgement about which hosts are risky,
    /// because there is no such judgement to make: exact-host matching
    /// means every entry is precise, and the thing that degrades is
    /// *reviewability* — an allowlist nobody reads is one nobody notices
    /// a stale entry in. Ten is the point past which a reader stops
    /// checking each line, not a security boundary, which is why the
    /// finding is a `Warning` naming the count rather than a refusal.
    [<Literal>]
    let BroadAllowlistThreshold = 10

    /// `true` when the allowlist is large enough to warrant naming at
    /// compose time. An inert policy is never broad.
    let isBroadAllowlist (policy: UrlIngestionPolicy) : bool =
        Set.count policy.AllowedHosts >= BroadAllowlistThreshold

// ─── The knowledge base's policies, as one record ────

/// Which extractor a `.docx` upload goes through. `Flat` reads a document as
/// per-heading text; `Structured` reads the OpenXml model: the full heading
/// path keys each chunk, list items keep their bullet shape, and tables
/// become citable table chunks.
[<RequireQualifiedAccess>]
type DocxExtractionMode =
    | Flat
    | Structured

/// Every compose-time policy the knowledge base reads, as one value. Each
/// `KnowledgeBase.Server.with*` builder sets its field on the one registered
/// record; a deployment that calls none of them reads `KnowledgePolicies.defaults`,
/// which is the behaviour of a deployment that composed nothing (GP 11).
/// The seams some policies drive (the content scanner, the URL transport)
/// are services, not policy, and are resolved beside this record.
type KnowledgePolicies = {
    /// Size cap, extension allowlist and unsupported-type handling for one upload.
    Upload: KnowledgeUploadPolicy
    /// Content-hash dedup. When `true` (the default), an upload whose
    /// SHA-256 matches a document the scope already holds returns that
    /// document instead of ingesting a second copy; the decision is audited
    /// (`KnowledgeDocumentDeduplicated`) and announced as an Info message.
    /// `false` keeps byte-identical uploads as separate documents.
    Dedup: bool
    /// Upload versioning. When `true`, re-uploading an edited file under a
    /// name the scope already holds supersedes that document in place (same
    /// `Id`, `Version + 1`, the prior version preserved). `false` by default,
    /// because versioning changes what a re-upload means: a corpus where
    /// every revision is its own record is a legitimate shape. It composes
    /// after dedup: a byte-identical re-upload still dedups.
    Versioning: bool
    /// Original retention in `IDataObjectStore`. When `true`, new originals
    /// are saved through the store under `objectId = docId` with the
    /// `Versioned` policy, and reads go store-first with the
    /// `knowledge/{docId}/{fileName}` blob as the fallback. `false` by
    /// default: a store is registered for every composed deployment, so its
    /// presence cannot be the opt-in signal.
    ObjectRetention: bool
    /// The per-scope corpus quota.
    Quota: KnowledgeQuotaPolicy
    /// Age-based retention.
    Retention: KnowledgeRetentionPolicy
    /// What the upload boundary does when the composed scanner is unavailable.
    Scan: ContentScanPolicy
    /// The `.docx` extractor.
    DocxMode: DocxExtractionMode
    /// The archive-expansion resource guards for a bulk import.
    Archive: ArchiveImportPolicy
    /// The URL-ingestion host allowlist (empty: URL ingestion is inert).
    Url: UrlIngestionPolicy
}

module KnowledgePolicies =
    /// What a deployment that composed no policy reads: uploads uncapped,
    /// dedup on, versioning and object retention off, no quota, retained
    /// forever, scanning fail-closed, the flat DOCX extractor, the shipped
    /// archive guards, URL ingestion inert.
    let defaults: KnowledgePolicies = {
        Upload = KnowledgeUploadPolicy.permissive
        Dedup = true
        Versioning = false
        ObjectRetention = false
        Quota = KnowledgeQuotaPolicy.unlimited
        Retention = KnowledgeRetentionPolicy.retainForever
        Scan = ContentScanPolicy.defaults
        DocxMode = DocxExtractionMode.Flat
        Archive = ArchiveImportPolicy.defaults
        Url = UrlIngestionPolicy.disabled
    }

    /// `DataType` stamped on every original saved through `IDataObjectStore`,
    /// so `ListObjects` / `IDataCatalog` can select the knowledge base's
    /// originals out of a scope that also holds other object kinds.
    [<Literal>]
    let OriginalObjectDataType = "knowledge-document"

/// One thing to import. `Archive` expands into many items server-side;
/// `Url` is fetched only when the deployment allowlisted its host.
///
/// **Wire cost, stated because it is not obvious.** The multipart
/// optimisation the KB client composes only applies to *top-level*
/// `byte[]` ARGUMENTS (that is what `UploadDocument: byte[] -> string`
/// gets); a `byte[]` nested inside this DU travels the JSON path, where
/// a Fable client encodes it as an array of numbers — roughly 4× the
/// raw size. The server absorbs that form (`ByteArrayConverter` accepts
/// both a numeric array and base64), so it is correct, not merely
/// tolerated; but a browser submitting a 200 MB archive should expect to
/// send appreciably more than 200 MB. The programmatic caller — a
/// migration script talking to the API directly — pays base64's 33%
/// instead. Deployments moving very large corpora upload the archive
/// with `UploadDocument`'s optimised path or split the batch.
///
/// **the compact cases close that cost without moving the
/// transport.** `FileBase64` / `ArchiveBase64` carry the same payload as
/// `File` / `Archive` but type it as a `string`, so the encoding is
/// pinned by the SHAPE rather than left to whichever host serialises the
/// DU. That is the whole mechanism: a `byte[]` field is base64 on the
/// .NET host (`ByteArrayConverter` writes `WriteBase64StringValue`) and
/// a numeric array on the Fable host (`Fable.SimpleJson` emits
/// `[n, n, …]`), and only the second is expensive — roughly 4× raw
/// against base64's 1.33×. A `string` field has no such fork: both hosts
/// send the same ~1.33× characters, and the server decodes once.
///
/// The `byte[]` cases are untouched and still accepted (GP 11) — a
/// programmatic caller already paying base64 through
/// `ByteArrayConverter` gains nothing by migrating, and no existing
/// submission changes meaning. A malformed base64 string is one
/// classified `Refused` line, never a thrown batch.
[<RequireQualifiedAccess>]
type BulkImportSource =
    /// Raw bytes under a caller-supplied name — the programmatic
    /// equivalent of one `UploadDocument` call.
    | File of fileName: string * content: byte[]
    /// A zip archive to expand. Each surviving entry becomes its own
    /// item and takes the full single-item path.
    | Archive of fileName: string * content: byte[]
    /// A URL to fetch. Refused unless the deployment allowlisted the
    /// host.
    | Url of url: string
    /// `File` with the payload carried as base64 text.
    /// Identical admission; the only difference is what crosses the
    /// wire.
    | FileBase64 of fileName: string * contentBase64: string
    /// `Archive` with the payload carried as base64 text.
    /// Identical expansion under the same `ArchiveImportPolicy`.
    | ArchiveBase64 of fileName: string * contentBase64: string

module BulkImportSource =
    /// Decode a base64 payload, or say why it could not be.
    ///
    /// Total by construction: `Convert.FromBase64String` throws on
    /// malformed input, and a batch of 500 items must not lose 499
    /// outcomes because one caller sent a truncated string. The error is
    /// user-legible and names the field rather than surfacing a BCL
    /// message about a "base-64 char array" (GP 9).
    let tryDecodeBase64 (contentBase64: string) : Result<byte[], string> =
        if isNull contentBase64 then
            Error "base64 content is missing"
        else
            try
                Ok(Convert.FromBase64String contentBase64)
            with _ ->
                Error(
                    sprintf
                        "base64 content is not decodable (%d character(s) submitted); send standard base64 with padding, or use the byte[] form"
                        contentBase64.Length
                )

    /// The compact wire form of a raw payload — what a browser client
    /// composes instead of `File`, and the one place the encoding choice
    /// is spelled so a caller cannot half-adopt it.
    let ofFileBytes (fileName: string) (content: byte[]) : BulkImportSource =
        BulkImportSource.FileBase64(fileName, Convert.ToBase64String content)

    /// The compact wire form of an archive payload. See `ofFileBytes`.
    let ofArchiveBytes (fileName: string) (content: byte[]) : BulkImportSource =
        BulkImportSource.ArchiveBase64(fileName, Convert.ToBase64String content)

/// A batch submission. One list, so ordering across kinds is the
/// caller's and the report can be read against the request positionally.
type BulkImportRequest = { Sources: BulkImportSource list }

/// What became of one item.
///
/// **`Admitted` carries whatever the single-item path returned, verbatim
/// — including a document whose `Status` is `UploadRejected`.** That is
/// deliberate rather than lossy: a per-item policy refusal already has a
/// precise typed vocabulary in `IngestionStatus`, and mirroring it into
/// a second bulk-specific enum would create two descriptions of one
/// decision that could disagree. `Refused` is reserved for the genuinely
/// new failures — an archive that never expanded, an entry whose name
/// was hostile, a URL the deployment does not allow — which have no
/// `IngestionStatus` because nothing ever reached the upload boundary.
[<RequireQualifiedAccess>]
type BulkItemOutcome =
    /// Routed through `UploadDocument`. Read `document.Status` for the
    /// per-item verdict.
    | Admitted of document: KnowledgeDocument
    /// Never reached the upload path. `reason` is classified and
    /// user-legible (GP 9).
    | Refused of reason: string

module BulkItemOutcome =
    /// `true` when the item reached the upload path AND was not refused
    /// there. The one place the two refusal vocabularies are folded
    /// together, so callers do not each fold them differently.
    let isImported (outcome: BulkItemOutcome) : bool =
        match outcome with
        | BulkItemOutcome.Refused _ -> false
        | BulkItemOutcome.Admitted doc ->
            match doc.Status with
            | UploadRejected _ -> false
            | _ -> true

/// Per-item line of the batch report.
type BulkImportItemReport = {
    /// Where the item came from, for a human reading the report:
    /// the submitted file name, `"corpus.zip → docs/a.pdf"` for an
    /// archive entry, or the URL.
    Source: string
    /// The name the item was imported under — already the server-side
    /// safe name, so an archive entry's directory component is gone.
    FileName: string
    Outcome: BulkItemOutcome
}

/// The result of one batch: every item's outcome plus the counts a UI
/// renders without folding the list itself.
type BulkImportReport = {
    /// Correlates this report with the `BulkImportSummary` notification
    /// published on completion.
    BatchId: string
    StartedAt: DateTimeOffset
    CompletedAt: DateTimeOffset
    Items: BulkImportItemReport list
    /// Items that reached the upload path and were not refused there.
    Imported: int
    /// Items refused, at either boundary.
    Refused: int
}

module BulkImportReport =
    /// Assemble a report from its items, deriving the counts so they can
    /// never disagree with the list they summarise.
    let ofItems
        (batchId: string)
        (startedAt: DateTimeOffset)
        (completedAt: DateTimeOffset)
        (items: BulkImportItemReport list)
        : BulkImportReport =
        let imported =
            items
            |> List.filter (fun i -> BulkItemOutcome.isImported i.Outcome)
            |> List.length

        {
            BatchId = batchId
            StartedAt = startedAt
            CompletedAt = completedAt
            Items = items
            Imported = imported
            Refused = List.length items - imported
        }

/// Wire-format key for the **single** `CustomNotification` a batch
/// publishes when it completes. One signal per batch, not
/// one per file: a 500-document migration that emitted 500 toasts would
/// be indistinguishable from an outage from the user's seat.
///
/// The per-document ingestion lifecycle is unaffected — extraction and
/// embedding still report through `IngestionStatusNotificationKey` as
/// they always have, because those describe work that continues long
/// after the batch call returns.
[<Literal>]
let BulkImportNotificationKey = "KnowledgeBase.BulkImport"

/// Payload of `CustomNotification(BulkImportNotificationKey, _)`.
/// Intentionally flat (no embedded DU), for the same reason
/// `IngestionStatusUpdate` is: subscribers in other companion packages
/// parse it without mirroring this module's types.
type BulkImportSummary = {
    BatchId: string
    /// Items submitted after archive expansion — i.e. the number of
    /// lines in the report, not the number of `Sources`.
    TotalItems: int
    Imported: int
    Refused: int
    CompletedAt: DateTimeOffset
    /// Who ran the batch.
    RequestedBy: string
}

// ─── Note authoring ──────────────────────────────────────────────

/// Parameters for creating a free-form note.
type AddNoteRequest = {
    Title: string
    /// Markdown body. Empty body is rejected.
    Body: string
}

/// Parameters for editing an existing note. `DocId` must reference a
/// `KnowledgeDocument` whose `Source` is `Note _` in the caller's scope.
type UpdateNoteRequest = {
    DocId: string
    Title: string
    Body: string
}

/// Parameters for replacing a document's tag set.
///
/// **Replace, not add/remove.** A set-valued PUT is idempotent and has
/// one obvious outcome; an add/remove pair would need conflict rules
/// the caller cannot see (two clients removing different tags from a
/// stale view). `Tags = []` clears them.
type SetDocumentTagsRequest = {
    DocId: string
    /// The new tag set, normalised server-side by
    /// `KnowledgeTags.normalise` — the caller never has to.
    Tags: string list
}

// ─── Standing AI context ────────────────────────────────────────

/// Team-curated standing context the AI assistant sees on every
/// message. Stored separately from the KB document index because it is
/// prompt-injection content, not retrieval-target content. Loaded by
/// `KnowledgeBase.Server.standingContextBuilder` and composed into the
/// system prompt at the deployment's `composeWithAI` call.
type AIContextEntry = {
    /// Markdown body. Empty body clears the standing context — the
    /// builder returns `""` and `compose` drops the contribution.
    Body: string
    UpdatedAt: DateTimeOffset
    /// User id of the author of the most recent edit. Surfaced in the
    /// UI for accountability and recorded in the `AIContextUpdated`
    /// audit event.
    UpdatedBy: string
}

// ─── API contract ─────────────────────────────────────────────────

type KnowledgeApi = {
    /// Anonymous-mode deployments upload KB documents into session
    /// scope; the handler derives the target scope from the resolved
    /// `StorageScope`, never from the caller (GP 4).
    // Document ingestion (extract + chunk + embed) is
    // an expensive multi-stage path. Conservative per-subject cap;
    // dormant until an `IRateLimitStore` is composed.
    [<AllowAnonymous>]
    [<RateLimit(20, RateLimitSeconds.perMinute)>]
    UploadDocument: byte[] -> string -> Async<KnowledgeDocument>
    [<AllowAnonymous>]
    GetDocuments: unit -> Async<KnowledgeDocument list>
    /// Delete a single document from the caller's KB scope — removes the
    /// index entry, raw blob, and embedded vector chunks. Owner / Admin
    /// only in Team / MultiTeam modes (server-side gate, mirroring
    /// `SetAIContext`); unrestricted in Anonymous / AuthenticatedEphemeral
    /// / Individual modes where the caller only reaches their own scope.
    /// Refused with `Error` when storage scope is unresolved
    /// (ScopeResolutionMiddleware unwired). Idempotent on an unknown id.
    /// Stays `[<AllowAnonymous>]` at the dispatcher (anonymous users manage
    /// their own session-scoped KB); the per-mode owner/admin gate is a
    /// runtime decision the handler makes. Successful deletes emit a
    /// `Custom:KnowledgeDocumentDeleted` audit row.
    [<AllowAnonymous>]
    [<Audit "Custom:KnowledgeDocumentDeleted">]
    DeleteDocument: string -> Async<Result<unit, string>>
    [<AllowAnonymous>]
    GetStatus: string -> Async<IngestionStatus>
    [<AllowAnonymous>]
    IngestNarrative: IngestNarrativeRequest -> Async<Result<KnowledgeDocument, IngestNarrativeError>>
    /// Create a free-form team note. Body is split by blank lines into
    /// paragraph chunks and enqueued through the same RAG ingestion path
    /// as uploads, so the AI can retrieve the note like any other KB
    /// content. Empty body returns `Error`.
    [<AllowAnonymous>]
    AddNote: AddNoteRequest -> Async<Result<KnowledgeDocument, string>>
    /// Edit an existing note. Re-chunks the body, replaces the prior
    /// chunks in the vector store (per-doc scope-delete + re-enqueue),
    /// bumps `LastEditedAt`. Returns `Error` if `DocId` is not a note
    /// in the caller's scope.
    [<AllowAnonymous>]
    UpdateNote: UpdateNoteRequest -> Async<Result<KnowledgeDocument, string>>
    /// Read the team's standing AI context. Returns `None` when no
    /// context has been written for this scope or when the scope is
    /// `Anonymous` (no persistent scope).
    [<AllowAnonymous>]
    GetAIContext: unit -> Async<AIContextEntry option>
    /// Write the team's standing AI context. Body must be markdown;
    /// passing `""` clears the entry. Owner / Admin only in Team and
    /// MultiTeam modes; unrestricted in Individual /
    /// AuthenticatedEphemeral. Always rejected in Anonymous mode (no
    /// persistent scope). Emits an `AIContextUpdated` audit event on
    /// every successful write.
    [<RequiresClaim "scope">]
    SetAIContext: string -> Async<Result<AIContextEntry, string>>
    /// Wipe the caller's KB scope: deletes the index, every uploaded blob,
    /// and every embedded vector chunk. Owner / Admin only in Team and
    /// MultiTeam modes (server-side gate, mirroring `SetAIContext`);
    /// unrestricted in Anonymous / AuthenticatedEphemeral / Individual
    /// modes (the user only has access to their own scope). Refused with
    /// `Error` when storage scope is unresolved (ScopeResolutionMiddleware
    /// unwired) so a raw call can't wipe the shared anonymous container.
    /// Idempotent — calling twice on an empty index returns `Ok ()`.
    [<AllowAnonymous>]
    [<Audit "Custom:KnowledgeIndexReset">]
    ResetIndex: unit -> Async<Result<unit, string>>
    /// Suggested zero-state questions for the AI side panel. The AI
    /// client renders 3-5 of these as clickable affordances when the
    /// conversation is empty so the user has a starting point grounded
    /// in their actual KB content. Pass the active module name (or
    /// `None` for global suggestions); the server samples document
    /// names and notes from the KB to produce contextual prompts.
    /// Returns an empty list when the KB is empty.
    [<AllowAnonymous>]
    GetSuggestedQuestions: string option -> Async<string list>
    /// Re-publish a fresh `InventoryUpdated` notification so subscribed
    /// clients (the AI side panel's KB-presence badge, the suggested-
    /// questions zero-state) re-anchor to the current KB state. Inventory
    /// is published automatically on every mutation, so this endpoint
    /// exists for two cases: (a) clients that connected after recent
    /// mutations and want to force a fresh snapshot, and (b) operators
    /// who want a manual "push current state to AI" affordance.
    /// Idempotent — safe to call repeatedly.
    [<AllowAnonymous>]
    RefreshAIContext: unit -> Async<unit>
    /// Fetch the *original* ingested document for a `KnowledgeDocument`
    /// id — the handle a citation's
    /// `RetrievedSource.OriginalRef.DocumentId` carries. Scope-gated:
    /// the lookup runs against the caller's resolved scope only, so an
    /// out-of-scope id returns `Error NotInScope` (no bytes, no
    /// existence signal) and emits a denial audit. Source-kind-aware
    /// via `IOriginalSourceResolver`: uploaded files return
    /// their raw bytes + content type, notes return their markdown,
    /// synthetic sources (narratives, AI-context) return
    /// `Error NoOriginalAvailable`. Every successful fetch emits a
    /// `KnowledgeOriginalRetrieved` audit event.
    /// Deliberately NOT `[<Audit>]`-annotated — the Phase 107 handler
    /// emits the richer `KnowledgeOriginalRetrieved` row; a dispatcher
    /// attribute here would double-row the trail.
    [<AllowAnonymous>]
    GetOriginalDocument: string -> Async<Result<OriginalDocument, KnowledgeBaseError>>
    /// The same fetch, delivery-mode aware. Returns
    /// `PreviewContent.Inline` carrying exactly what
    /// `GetOriginalDocument` would have returned, unless the deployment
    /// composed `withSignedOriginalUrls` AND its blob backend can mint
    /// time-bound URLs, in which case it returns
    /// `PreviewContent.SignedUrl` and the bytes are fetched straight
    /// from object storage instead of streamed through this API.
    ///
    /// Scope-gated identically to `GetOriginalDocument` — the container
    /// comes from the server-side resolver, an out-of-scope id returns
    /// `NotInScope`, and the gate runs BEFORE any URL is minted, so a
    /// signed URL cannot be obtained for another team's document
    /// (GP 4). Emits the same Phase 107 audit events.
    ///
    /// A deployment that never opts in gets `Inline` every time, which
    /// is why `GetOriginalDocument` is left exactly as Phase 102 shipped
    /// it: this method is the opt-in surface, not a replacement.
    [<AllowAnonymous>]
    GetOriginalDelivery: string -> Async<Result<PreviewContent, KnowledgeBaseError>>
    /// The caller's scope usage against the composed
    /// `KnowledgeQuotaPolicy` (document count / total bytes, the caps,
    /// and the remaining headroom). Read-only and derived from the
    /// scope's own document index, so it carries no cross-tenant signal
    /// (GP 4) and needs no owner/admin gate — a member reading their own
    /// scope's headroom is the point. A deployment that composed no
    /// quota gets counts with `None` caps and `None` remaining, which is
    /// how a UI tells "unlimited" from "full".
    [<AllowAnonymous>]
    GetScopeUsage: unit -> Async<KnowledgeScopeUsage>
    /// The version history of one document lineage, newest
    /// first: the current version (synthesised from the live index
    /// entry, `SupersededAt = None`) followed by every superseded
    /// version still preserved beside it. Scope-gated exactly like
    /// `GetOriginalDocument` — the lookup runs against the caller's
    /// resolved scope's index only, so an out-of-scope or unknown id
    /// returns `[]` rather than an existence signal (GP 4).
    ///
    /// A deployment that never composed `withDocumentVersioning`
    /// returns a single-element list for every document — which is
    /// honest rather than empty: an unversioned document genuinely IS
    /// version 1 of its own lineage.
    [<AllowAnonymous>]
    GetDocumentVersions: string -> Async<KnowledgeDocumentVersion list>
    /// Corpus-scale import: many documents, expanded
    /// archives, and (only where allowlisted) fetched URLs, in one call,
    /// with a per-item outcome report and one batch completion signal.
    ///
    /// **Every admitted item takes the ordinary single-item upload
    /// path.** Content scanning, dedup, the corpus quota, versioning and
    /// the Phase 119 policy checks all apply per item exactly as they do
    /// for `UploadDocument`, because this handler calls the same
    /// function rather than re-implementing persistence. A bad item does
    /// not fail the batch — it becomes one refused line in the report.
    ///
    /// Archive expansion is bounded by the composed
    /// `ArchiveImportPolicy` (entry count, per-entry size, total size,
    /// compression ratio) and entries whose names would escape their
    /// root are refused by name rather than silently flattened. URL
    /// ingestion is **inert unless the deployment composed
    /// `withUrlIngestion` with a non-empty host allowlist**.
    ///
    /// Rate-limited more tightly than `UploadDocument`: one call can
    /// carry a whole corpus.
    [<AllowAnonymous>]
    [<RateLimit(4, RateLimitSeconds.perMinute)>]
    ImportBatch: BulkImportRequest -> Async<BulkImportReport>
    /// Replace a document's tag set, and re-stamp its
    /// chunks so the tags are actually filterable.
    ///
    /// Tags become `_tag.{tag} = "true"` on every chunk of the
    /// document, which is what `RetrievalRequest.Filters` matches — so
    /// setting a tag is not a labelling operation, it is a re-index of
    /// the document's chunk metadata. That is why this returns
    /// `Result` and why it is gated: the write costs an extraction and
    /// an upsert per chunk (embeddings come back from the
    /// content-hash-keyed cache, since the content did not change).
    ///
    /// **Setting tags on a `FromNarrative` document is REFUSED, not
    /// silently partial.** A narrative's chunks are produced by the
    /// owning module, so tags written here could never reach retrieval
    /// — and a tag that lands on the record but not the chunks is
    /// exactly the silent no-op class Phase 502.A existed to remove.
    ///
    /// Owner / Admin gated in Team / MultiTeam modes (the same gate
    /// `DeleteDocument` uses — a tag change rewrites what other
    /// members' queries can reach), unrestricted in Anonymous /
    /// AuthenticatedEphemeral / Individual where the caller only reaches
    /// their own scope. Refused when storage scope is unresolved.
    /// Idempotent: setting the tags a document already has re-indexes
    /// nothing.
    [<AllowAnonymous>]
    [<Audit "Custom:KnowledgeDocumentTagsSet">]
    SetDocumentTags: SetDocumentTagsRequest -> Async<Result<KnowledgeDocument, string>>
}