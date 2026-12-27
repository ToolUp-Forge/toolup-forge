// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module KnowledgeBase.ServerKnowledgeCatalogStore

open System
open Microsoft.Extensions.DependencyInjection
open SharedTypes
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Narrative

/// Why a scope's knowledge catalog could not be read. Absence is not an error:
/// a scope that has never held a document reads as empty.
type CatalogReadError =
    /// The catalog exists and the underlying storage could not read it.
    | Unreadable of reason: string
    /// The catalog payload was read and did not decode cleanly.
    | Corrupt of reason: string

/// Helpers for rendering `CatalogReadError` values.
[<RequireQualifiedAccess>]
module CatalogReadError =

    /// Human-readable description carried by refusals and operator logs.
    let describe (error: CatalogReadError) : string =
        match error with
        | Unreadable reason -> sprintf "the knowledge index for this scope could not be read (%s)" reason
        | Corrupt reason -> sprintf "the knowledge index for this scope is corrupt (%s)" reason

/// Optional bitemporal window carried alongside a document version ledger entry,
/// enabling historical `AsOf` queries without requiring schema migrations.
type CatalogTemporalWindow = {
    /// Transaction timestamp (UTC) when this version was recorded.
    AsOf: DateTimeOffset
    /// Valid-time start (UTC) for dated reports or narratives.
    ValidFrom: DateTimeOffset option
    /// Valid-time end (UTC) for dated reports or narratives.
    ValidTo: DateTimeOffset option
    /// Transaction timestamp (UTC) when this version was superseded.
    SupersededAt: DateTimeOffset option
}

/// Outcome of an optimistic-concurrency update against a catalog document head.
type CatalogConcurrencyOutcome =
    /// The update succeeded and returned the stored document.
    | Applied of document: KnowledgeDocument
    /// No live document exists for the given `(scope, docId)`.
    | NotFound
    /// Another writer modified the document's version or provenance before this
    /// write could commit.
    | Conflict of reason: string

/// Outcome of a provenance-keyed document upsert (for example, programmatic
/// narrative commits keyed by `(moduleId, settingsKey)`).
type ProvenanceUpsertOutcome =
    /// The document was inserted or overwritten cleanly.
    | Upserted of document: KnowledgeDocument
    /// A live document already exists for `(scope, provenanceModule, provenanceKey)`
    /// and `overwrite` was `false`.
    | ProvenanceConflict of existing: KnowledgeDocument

/// Scope-isolated Knowledge Base document, version, and chunk-hash catalog seam.
///
/// Raw uploaded binary originals (PDF, DOCX, XLSX, raw note markdown) remain in
/// `IBlobStorage` (or `IDataObjectStore` when object retention is composed);
/// this seam owns only document head metadata, provenance deduplication,
/// immutable version ledger records, differential `chunk_sha256` manifests,
/// soft-delete tombstones, and per-scope erasure.
///
/// GP 12 distribution contract:
/// - Identity by value: every scope, document id, hash, and version is a plain value.
/// - Async at every boundary: every method returns `Async<'T>`.
/// - No callbacks: updates carry data values, never lambdas.
/// - Per-scope isolation: `scope` is the structural shard key; cross-scope reads
///   and writes are impossible by construction.
type IKnowledgeCatalogStore =
    /// Return every live (non-soft-deleted) document head in `scope`.
    abstract member ListDocuments: scope: string -> Async<Result<KnowledgeDocument list, CatalogReadError>>

    /// Look up one live document head by id in `scope`. Returns `Ok None` when
    /// absent or soft-deleted.
    abstract member TryGetDocument:
        scope: string * docId: string -> Async<Result<KnowledgeDocument option, CatalogReadError>>

    /// Look up a live document head by its narrative/programmatic provenance
    /// key `(provenanceModule, provenanceKey)` in `scope`.
    abstract member FindByProvenance:
        scope: string * provenanceModule: string * provenanceKey: string ->
            Async<Result<KnowledgeDocument option, CatalogReadError>>

    /// Look up a live, non-`Failed` document head matching `contentHash` in
    /// `scope` (content-hash deduplication for uploaded files).
    abstract member FindByContentHash:
        scope: string * contentHash: string -> Async<Result<KnowledgeDocument option, CatalogReadError>>

    /// Look up a live `UploadedFile` document head matching `fileName` in
    /// `scope` whose status is neither `Failed` nor `UploadRejected`
    /// (predecessor lookup for upload versioning).
    abstract member FindByFileName:
        scope: string * fileName: string -> Async<Result<KnowledgeDocument option, CatalogReadError>>

    /// Insert or replace a live document head in `scope`. Updating an existing
    /// `docId` clears any prior soft-delete tombstone and preserves any
    /// previously saved differential `chunk_sha256` manifest until
    /// `SaveChunkHashes` explicitly replaces it.
    abstract member UpsertDocument: scope: string * document: KnowledgeDocument -> Async<unit>

    /// Atomically insert or overwrite a document head keyed by
    /// `(scope, provenanceModule, provenanceKey)`. When a live document already
    /// holds that provenance key and `overwrite` is `false`, returns
    /// `ProvenanceConflict existing` without mutating the catalog.
    abstract member UpsertByProvenance:
        scope: string * provenanceModule: string * provenanceKey: string * document: KnowledgeDocument * overwrite: bool ->
            Async<ProvenanceUpsertOutcome>

    /// Replace an existing live document head only if its current `Version`
    /// equals `expectedVersion` (optimistic concurrency). Preserves any saved
    /// differential `chunk_sha256` manifest.
    abstract member CompareAndSwapDocument:
        scope: string * expectedVersion: int * document: KnowledgeDocument -> Async<CatalogConcurrencyOutcome>

    /// Transition a live document head's `Status` (and optionally its
    /// `ChunkCount`). When `expectedVersion` is `Some v`, refuses with
    /// `Conflict` if the stored version differs.
    abstract member TransitionStatus:
        scope: string * docId: string * status: IngestionStatus * chunkCount: int option * expectedVersion: int option ->
            Async<CatalogConcurrencyOutcome>

    /// Update a live document head's `Tags`. When `expectedVersion` is `Some v`,
    /// refuses with `Conflict` if the stored version differs.
    abstract member UpdateTags:
        scope: string * docId: string * tags: string list * expectedVersion: int option ->
            Async<CatalogConcurrencyOutcome>

    /// Append an immutable version ledger record for `version.DocumentId` in
    /// `scope`, idempotent on `(scope, DocumentId, Version)`. Optional
    /// `temporal` stamps bitemporal `AsOf` / `ValidFrom` / `ValidTo` /
    /// `SupersededAt` metadata when supported by the backend.
    abstract member AppendVersion:
        scope: string * version: KnowledgeDocumentVersion * temporal: CatalogTemporalWindow option -> Async<unit>

    /// Return all recorded version ledger entries for `docId` in `scope`,
    /// ordered by `Version` ascending.
    abstract member ListVersions: scope: string * docId: string -> Async<KnowledgeDocumentVersion list>

    /// Return the index-ordered per-chunk SHA-256 hashes recorded for `docId`
    /// in `scope`, or `[]` when none exist.
    abstract member GetChunkHashes: scope: string * docId: string -> Async<string list>

    /// Replace the index-ordered per-chunk SHA-256 hashes recorded for `docId`
    /// in `scope`.
    abstract member SaveChunkHashes: scope: string * docId: string * hashes: string list -> Async<unit>

    /// Soft-delete the named live documents in `scope` at `deletedAt`, hiding
    /// them from live reads and freeing their provenance keys while keeping
    /// version records until purged. Returns the count of live documents
    /// actually transitioned to soft-deleted.
    abstract member SoftDeleteDocuments: scope: string * docIds: string list * deletedAt: DateTimeOffset -> Async<int>

    /// Hard-delete the named documents (live or soft-deleted) along with their
    /// version ledger records and chunk-hash manifests in `scope`. Does not
    /// delete raw uploaded binary originals in `IBlobStorage`. Returns the
    /// count of document records removed.
    abstract member PurgeDocuments: scope: string * docIds: string list -> Async<int>

    /// Hard-delete every soft-deleted document in `scope` whose deletion
    /// timestamp is strictly earlier than `cutoff`, along with its version
    /// ledger records and chunk-hash manifests. Returns the purged document ids.
    abstract member PurgeSoftDeletedBefore: scope: string * cutoff: DateTimeOffset -> Async<string list>

    /// Hard-delete every catalog document (live and soft-deleted), version
    /// ledger record, and chunk-hash manifest in `scope`. Does not delete raw
    /// uploaded binary originals in `IBlobStorage`. Returns the count of
    /// distinct document records removed.
    abstract member EraseScope: scope: string -> Async<int>

/// Register an `IKnowledgeCatalogStore` singleton on `app` so Knowledge Base
/// handlers, retention sweeps, and ingestion status observers route catalog
/// state through it instead of the default JSON-blob index.
let withKnowledgeCatalogStore (store: IKnowledgeCatalogStore) (app: ServerApp) : ServerApp =
    let register (services: IServiceCollection) =
        services.AddSingleton<IKnowledgeCatalogStore>(store)

    app |> ServerApp.addServiceConfig register

/// An immutable version ledger record paired with its bitemporal window
/// (`AsOf`, `ValidFrom`, `ValidTo`, `SupersededAt`).
type TemporalDocumentVersion = {
    /// The version ledger entry.
    Version: KnowledgeDocumentVersion
    /// The bitemporal transaction-time and valid-time window recorded for `Version`.
    Temporal: CatalogTemporalWindow
}

/// Additive bitemporal query helpers over any `IKnowledgeCatalogStore`
/// implementation without adding abstract members to `IKnowledgeCatalogStore`.
[<RequireQualifiedAccess>]
module KnowledgeCatalogTemporal =

    type private TemporalReader = string -> string -> Async<TemporalDocumentVersion list>

    let private readers =
        System.Runtime.CompilerServices.ConditionalWeakTable<IKnowledgeCatalogStore, TemporalReader>()

    /// Convert `(version, temporalOpt)` into its canonical `CatalogTemporalWindow`.
    let windowOf (version: KnowledgeDocumentVersion) (temporal: CatalogTemporalWindow option) : CatalogTemporalWindow =
        match temporal with
        | Some w -> {
            AsOf = w.AsOf.ToUniversalTime()
            ValidFrom = w.ValidFrom |> Option.map _.ToUniversalTime()
            ValidTo = w.ValidTo |> Option.map _.ToUniversalTime()
            SupersededAt =
                w.SupersededAt
                |> Option.orElse version.SupersededAt
                |> Option.map _.ToUniversalTime()
          }
        | None -> {
            AsOf = version.UploadedAt.ToUniversalTime()
            ValidFrom = None
            ValidTo = None
            SupersededAt = version.SupersededAt |> Option.map _.ToUniversalTime()
          }

    /// Convert a `TemporalDocumentVersion` into the pure tick-based
    /// `NarrativeFacts.BitemporalVersionWindow`.
    let toTickWindow (entry: TemporalDocumentVersion) : NarrativeFacts.BitemporalVersionWindow = {
        Version = entry.Version.Version
        AsOfTicks = entry.Temporal.AsOf.ToUniversalTime().Ticks
        ValidFromTicks = entry.Temporal.ValidFrom |> Option.map (fun d -> d.ToUniversalTime().Ticks)
        ValidToTicks = entry.Temporal.ValidTo |> Option.map (fun d -> d.ToUniversalTime().Ticks)
        SupersededAtTicks = entry.Temporal.SupersededAt |> Option.map (fun d -> d.ToUniversalTime().Ticks)
    }

    /// Bind a backend-native temporal version reader to `store` and wire it
    /// into `BitemporalVersionRegistry` for retrieval-time version visibility.
    let register
        (store: IKnowledgeCatalogStore)
        (reader: string -> string -> Async<TemporalDocumentVersion list>)
        : unit =
        readers.Remove store |> ignore
        readers.Add(store, reader)

        BitemporalVersionRegistry.registerReader (box store) (fun scope docId -> async {
            let! entries = reader scope docId

            if entries.IsEmpty then
                return None
            else
                return Some(entries |> List.map toTickWindow)
        })

    /// Return all recorded version entries for `(scope, docId)` paired with
    /// their `CatalogTemporalWindow`, ordered by `Version` ascending. Falls
    /// back to `store.ListVersions` when a custom store registered no reader.
    let listTemporalVersions
        (store: IKnowledgeCatalogStore)
        (scope: string)
        (docId: string)
        : Async<TemporalDocumentVersion list> =
        match readers.TryGetValue store with
        | true, reader -> reader scope docId
        | false, _ -> async {
            let! plain = store.ListVersions(scope, docId)

            return
                plain
                |> List.map (fun v -> {
                    Version = v
                    Temporal = windowOf v None
                })
          }

    /// Return the version entry visible in `(scope, docId)` under `bounds`
    /// (`AsOf = None` selects the unsuperseded head; `AsOf = Some t` selects
    /// the version active at `t`), choosing the highest visible version when
    /// multiple match.
    let tryResolveVersion
        (bounds: RetrievalTemporalBounds)
        (store: IKnowledgeCatalogStore)
        (scope: string)
        (docId: string)
        : Async<TemporalDocumentVersion option> =
        async {
            let! entries = listTemporalVersions store scope docId
            let asOfTicks = RetrievalTemporalBounds.asOfTicks bounds
            let validFromTicks = RetrievalTemporalBounds.validFromTicks bounds
            let validToTicks = RetrievalTemporalBounds.validToTicks bounds

            return
                entries
                |> List.filter (fun e ->
                    NarrativeFacts.BitemporalVersionWindow.isVisibleAt
                        asOfTicks
                        validFromTicks
                        validToTicks
                        (toTickWindow e))
                |> List.sortByDescending (fun e -> e.Version.Version)
                |> List.tryHead
        }