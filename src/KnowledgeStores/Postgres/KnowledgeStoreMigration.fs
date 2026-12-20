// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Resumable migration engine from `IBlobStorage` (`IndexStorage` +
/// `PersistentNarrativeStore`, leaving raw uploaded binary originals in
/// `IBlobStorage`) and optional split-Postgres RAG tables
/// (`toolup_rag_chunks` + `toolup_rag_fulltext`) into
/// `ToolUp.KnowledgeStores.Postgres` via raw binary `COPY`, with post-`COPY`
/// HNSW index construction, `maintenance_work_mem` sizing preflight,
/// count/hash/citation differential verification, audit emission, and
/// `--dry-run` preview.
module ToolUp.KnowledgeStores.Postgres.KnowledgeStoreMigration

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open Npgsql
open NpgsqlTypes
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Config
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Remoting.Json.SystemTextJson
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.PostgresNarrativeStore
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoresCompose

// ─── Scope mapping ───────────────────────────────────────────────────

/// Maps an operator scope name to its catalog container, narrative scope,
/// and canonical `VectorScope` key (`platform`, `deployment`, `team:<id>`,
/// `user:<id>`).
[<RequireQualifiedAccess>]
module MigrationScopeMapping =

    /// Canonical `VectorScope` for an operator scope name (either a container
    /// name such as `_platform`, `_deployment`, `team-<id>`, `user-<id>` or a
    /// `VectorScope.key` such as `platform`, `team:<id>`).
    let vectorScope (scope: string) : VectorScope =
        match VectorScope.tryOfKey scope with
        | Some vs -> vs
        | None when scope = ScopeKey.PlatformContainer -> VectorScope.Platform
        | None when scope = VectorScope.DeploymentContainer -> VectorScope.Deployment
        | None ->
            match ScopeKey.tryParseContainer scope with
            | Some(ScopeKey.Team id) -> VectorScope.Team id.Value
            | Some(ScopeKey.User id) -> VectorScope.User id.Value
            | _ -> VectorScope.Team scope

    /// Canonical `VectorScope.key` string stored in `toolup_kb_chunk.scope`,
    /// `toolup_rag_chunks.scope`, and `toolup_rag_fulltext.scope`.
    let vectorScopeKey (scope: string) : string = VectorScope.key (vectorScope scope)

// ─── S0-5 maintenance_work_mem sizing preflight ──────────────────────

/// Assessed `maintenance_work_mem` posture ahead of post-`COPY` HNSW index
/// creation.
type MaintenanceWorkMemPosture = {
    /// Raw PostgreSQL `SHOW maintenance_work_mem` string (e.g. `64MB`).
    CurrentSetting: string
    /// Parsed current setting in mebibytes, when parseable.
    CurrentMb: int option
    /// Recommended minimum `maintenance_work_mem` in mebibytes so HNSW build
    /// stays in RAM (`~3.8 KB` per `halfvec(1536)` row, scaled by width and
    /// storage type, floor 64 MB).
    RecommendedMb: int
    /// Number of searchable chunks to be indexed.
    ChunkCount: int
    /// Embedding dimensionality of the target chunk table.
    Dimensions: int
    /// Target embedding storage (`Halfvec` or `Vector`).
    Storage: EmbeddingStorage
    /// `true` when the current setting is below `RecommendedMb` (or unreadable)
    /// and `ChunkCount > 0`, indicating HNSW construction is expected to spill
    /// to disk.
    WillSpill: bool
    /// Operator-facing summary and SQL guidance.
    Guidance: string
}

/// Computes `maintenance_work_mem` sizing recommendations for HNSW index
/// builds from the empirical `~3.8 KB` per `halfvec(1536)` tuple baseline.
[<RequireQualifiedAccess>]
module MaintenanceWorkMemSizing =

    /// Empirical HNSW graph construction memory per `halfvec(1536)` row
    /// (`3.8 KiB = 3891.2` bytes; `1,536 MB` spills past `427,891` rows).
    [<Literal>]
    let BytesPerRowHalfvec1536 = 3891.2

    /// Floor recommendation in MiB (PostgreSQL's default `maintenance_work_mem`).
    [<Literal>]
    let MinimumRecommendedMb = 64

    /// Estimated RAM bytes required to build an HNSW graph in memory for
    /// `rowCount` chunks of `dimensions` stored as `storage`.
    let estimatedBytes (storage: EmbeddingStorage) (dimensions: int) (rowCount: int) : int64 =
        if rowCount <= 0 || dimensions <= 0 then
            0L
        else
            let dimScale = float dimensions / 1536.0

            let storageScale =
                match storage with
                | EmbeddingStorage.Halfvec -> 1.0
                | EmbeddingStorage.Vector -> 2.0

            int64 (Math.Ceiling(float rowCount * BytesPerRowHalfvec1536 * dimScale * storageScale))

    /// Recommended `maintenance_work_mem` in MiB (floor 64 MiB).
    let recommendedMb (storage: EmbeddingStorage) (dimensions: int) (rowCount: int) : int =
        let bytes = estimatedBytes storage dimensions rowCount
        let mb = int (Math.Ceiling(float bytes / (1024.0 * 1024.0)))
        max MinimumRecommendedMb mb

    /// Parse PostgreSQL `SHOW maintenance_work_mem` text (`64MB`, `1536MB`,
    /// `2GB`, `65536kB`, `1048576B`, `1TB`) into mebibytes.
    let parsePostgresMemoryMb (raw: string) : int option =
        if String.IsNullOrWhiteSpace raw then
            None
        else
            let trimmed = raw.Trim()
            let mutable i = 0

            while i < trimmed.Length && (Char.IsDigit trimmed[i] || trimmed[i] = '.') do
                i <- i + 1

            if i = 0 then
                None
            else
                let numPart = trimmed.Substring(0, i)
                let unitPart = trimmed.Substring(i).Trim().ToLowerInvariant()

                match Double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture) with
                | false, _ -> None
                | true, value when value < 0.0 -> None
                | true, value ->
                    let mb =
                        match unitPart with
                        | ""
                        | "mb" -> Some value
                        | "kb" -> Some(value / 1024.0)
                        | "gb" -> Some(value * 1024.0)
                        | "tb" -> Some(value * 1024.0 * 1024.0)
                        | "b" -> Some(value / (1024.0 * 1024.0))
                        | _ -> None

                    mb |> Option.map (Math.Floor >> int)

    /// Assess `currentSetting` against the recommended RAM budget for
    /// `chunkCount` rows.
    let assess
        (currentSetting: string)
        (storage: EmbeddingStorage)
        (dimensions: int)
        (chunkCount: int)
        : MaintenanceWorkMemPosture =
        let currentMb = parsePostgresMemoryMb currentSetting
        let recMb = recommendedMb storage dimensions chunkCount

        let willSpill =
            chunkCount > 0
            && (match currentMb with
                | Some current -> current < recMb
                | None -> true)

        let guidance =
            if chunkCount = 0 then
                sprintf "maintenance_work_mem=%s (no chunks to index; recommended floor %dMB)" currentSetting recMb
            elif willSpill then
                sprintf
                    "maintenance_work_mem=%s is below recommended %dMB for %d %s(%d) chunks (~3.8 KB/row at halfvec(1536)); HNSW build will spill to disk — run `SET maintenance_work_mem = '%dMB';` or pass --maintenance-work-mem-mb %d"
                    currentSetting
                    recMb
                    chunkCount
                    (match storage with
                     | EmbeddingStorage.Halfvec -> "halfvec"
                     | EmbeddingStorage.Vector -> "vector")
                    dimensions
                    recMb
                    recMb
            else
                sprintf
                    "maintenance_work_mem=%s fits %d %s(%d) chunks in RAM (recommended >= %dMB)"
                    currentSetting
                    chunkCount
                    (match storage with
                     | EmbeddingStorage.Halfvec -> "halfvec"
                     | EmbeddingStorage.Vector -> "vector")
                    dimensions
                    recMb

        {
            CurrentSetting = currentSetting
            CurrentMb = currentMb
            RecommendedMb = recMb
            ChunkCount = chunkCount
            Dimensions = dimensions
            Storage = storage
            WillSpill = willSpill
            Guidance = guidance
        }

// ─── Options and target ──────────────────────────────────────────────

/// Options governing `KnowledgeStoreMigration`.
type KnowledgeStoreMigrationOptions = {
    /// Chunks streamed per raw binary `COPY` transaction — also the
    /// resumability checkpoint granularity.
    PageSize: int
    /// Logical source name recorded in progress rows and audit events.
    SourceName: string
    /// Maximum chunks read and verified per scope.
    MaxScopeChunks: int
    /// Optional legacy `PgvectorVectorStore` table (`toolup_rag_chunks` by
    /// default). Skipped silently if `None` or if the table does not exist.
    LegacyVectorTable: string option
    /// Optional legacy `PostgresFullTextIndex` table (`toolup_rag_fulltext` by
    /// default). Skipped silently if `None` or if the table does not exist.
    LegacyFullTextTable: string option
    /// When `true`, drops the HNSW index before bulk `COPY` of new chunks and
    /// builds it once after `COPY` completes, verifying `indisvalid`.
    BuildHnswAfterCopy: bool
    /// Optional session `maintenance_work_mem` in MiB to set ahead of
    /// post-`COPY` HNSW creation.
    TargetMaintenanceWorkMemMb: int option
    /// When `true`, migrates blob narratives from `PersistentNarrativeStore`
    /// (`_platform` container under `narratives/{scope}/`).
    IncludeNarratives: bool
    /// Optional cap on chunk pages copied in a single invocation (primarily for
    /// deterministic resumability testing). `None` copies all remaining pages.
    MaxPagesPerRun: int option
}

/// Defaults and validation for `KnowledgeStoreMigrationOptions`.
[<RequireQualifiedAccess>]
module KnowledgeStoreMigrationOptions =

    /// Default migration options: 1,000-chunk binary `COPY` pages, up to
    /// 300,000 chunks per scope, optional `toolup_rag_chunks` +
    /// `toolup_rag_fulltext` migration, post-`COPY` HNSW build, narratives
    /// enabled.
    let defaults: KnowledgeStoreMigrationOptions = {
        PageSize = 1000
        SourceName = "BlobAndSplitPostgres"
        MaxScopeChunks = 300_000
        LegacyVectorTable = Some "toolup_rag_chunks"
        LegacyFullTextTable = Some "toolup_rag_fulltext"
        BuildHnswAfterCopy = true
        TargetMaintenanceWorkMemMb = None
        IncludeNarratives = true
        MaxPagesPerRun = None
    }

    /// Every problem with `options`, empty when valid.
    let validate (options: KnowledgeStoreMigrationOptions) : string list = [
        if options.PageSize < 1 then
            sprintf "PageSize must be at least 1 (got %d)." options.PageSize
        if options.MaxScopeChunks < 1 then
            sprintf "MaxScopeChunks must be at least 1 (got %d)." options.MaxScopeChunks
        if String.IsNullOrWhiteSpace options.SourceName then
            "SourceName must not be empty."
        match options.LegacyVectorTable with
        | Some t when not (KnowledgeStoreOptions.isSafeIdentifier t) ->
            sprintf "LegacyVectorTable must be a plain SQL identifier; got '%s'." t
        | _ -> ()
        match options.LegacyFullTextTable with
        | Some t when not (KnowledgeStoreOptions.isSafeIdentifier t) ->
            sprintf "LegacyFullTextTable must be a plain SQL identifier; got '%s'." t
        | _ -> ()
        match options.TargetMaintenanceWorkMemMb with
        | Some mb when mb < 1 -> sprintf "TargetMaintenanceWorkMemMb must be at least 1 MB (got %d)." mb
        | _ -> ()
        match options.MaxPagesPerRun with
        | Some p when p < 1 -> sprintf "MaxPagesPerRun must be at least 1 (got %d)." p
        | _ -> ()
    ]

/// Target PostgreSQL data source and table options for migration.
type KnowledgeStoreMigrationTarget = {
    DataSource: NpgsqlDataSource
    ChunkOptions: KnowledgeStoreOptions
    CatalogOptions: PostgresKnowledgeCatalogOptions
    NarrativeOptions: PostgresNarrativeStoreOptions
}

/// Construction helpers for `KnowledgeStoreMigrationTarget`.
[<RequireQualifiedAccess>]
module KnowledgeStoreMigrationTarget =

    /// Build a migration target from composed PostgreSQL stores sharing
    /// `dataSource`.
    let ofStores
        (dataSource: NpgsqlDataSource)
        (chunks: PostgresKnowledgeChunkStore)
        (catalog: PostgresKnowledgeCatalogStore)
        (narratives: PostgresNarrativeStore)
        : KnowledgeStoreMigrationTarget =
        {
            DataSource = dataSource
            ChunkOptions = chunks.Options
            CatalogOptions = catalog.Options
            NarrativeOptions = narratives.Options
        }

    /// Build a migration target from a `PostgresKnowledgeStack` and optional
    /// composed catalog / narrative stores (defaulting to standard table names
    /// when a store was not composed separately).
    let ofStack
        (stack: PostgresKnowledgeStack)
        (catalog: PostgresKnowledgeCatalogStore option)
        (narratives: PostgresNarrativeStore option)
        : KnowledgeStoreMigrationTarget =
        {
            DataSource = stack.DataSource
            ChunkOptions = stack.Chunks.Options
            CatalogOptions =
                catalog
                |> Option.map _.Options
                |> Option.defaultValue PostgresKnowledgeCatalogOptions.defaults
            NarrativeOptions =
                narratives
                |> Option.map _.Options
                |> Option.defaultValue PostgresNarrativeStoreOptions.defaults
        }

// ─── Differences, outcomes, reports, audit payload ───────────────────

/// One discrepancy found during source inspection or post-copy differential
/// verification. Each case names the affected document, version, narrative,
/// chunk, or citation id.
type KnowledgeMigrationDifference =
    | MissingDocumentOnTarget of docId: string
    | ExtraDocumentOnTarget of docId: string
    | DocumentDiffers of docId: string * field: string * source: string * target: string
    | MissingVersionOnTarget of docId: string * version: int
    | ExtraVersionOnTarget of docId: string * version: int
    | VersionDiffers of docId: string * version: int * field: string * source: string * target: string
    | MissingNarrativeOnTarget of narrativeId: Guid
    | ExtraNarrativeOnTarget of narrativeId: Guid
    | NarrativeDiffers of narrativeId: Guid * field: string * source: string * target: string
    | MissingChunkOnTarget of chunkId: string
    | ExtraChunkOnTarget of chunkId: string
    | ChunkDiffers of chunkId: string * field: string * source: string * target: string
    | MissingCitationOnTarget of chunkId: string * refKind: string * refId: string
    | ExtraCitationOnTarget of chunkId: string * refKind: string * refId: string
    | InvalidSource of id: string * reason: string
    | UnreadableSource of location: string * reason: string
    | ScopeExceedsBound of chunks: int * bound: int

/// Human-readable rendering for `KnowledgeMigrationDifference`.
[<RequireQualifiedAccess>]
module KnowledgeMigrationDifference =

    /// Render one difference as a single line naming the offending entity id.
    let describe (d: KnowledgeMigrationDifference) : string =
        match d with
        | MissingDocumentOnTarget id -> sprintf "document %s: missing on target" id
        | ExtraDocumentOnTarget id -> sprintf "document %s: present on target but not source" id
        | DocumentDiffers(id, field, s, t) -> sprintf "document %s: %s is %s on source, %s on target" id field s t
        | MissingVersionOnTarget(id, v) -> sprintf "document %s version %d: missing on target" id v
        | ExtraVersionOnTarget(id, v) -> sprintf "document %s version %d: present on target but not source" id v
        | VersionDiffers(id, v, field, s, t) ->
            sprintf "document %s version %d: %s is %s on source, %s on target" id v field s t
        | MissingNarrativeOnTarget id -> sprintf "narrative %O: missing on target" id
        | ExtraNarrativeOnTarget id -> sprintf "narrative %O: present on target but not source" id
        | NarrativeDiffers(id, field, s, t) -> sprintf "narrative %O: %s is %s on source, %s on target" id field s t
        | MissingChunkOnTarget id -> sprintf "chunk %s: missing on target" id
        | ExtraChunkOnTarget id -> sprintf "chunk %s: present on target but not source" id
        | ChunkDiffers(id, field, s, t) -> sprintf "chunk %s: %s is %s on source, %s on target" id field s t
        | MissingCitationOnTarget(cid, k, r) -> sprintf "citation %s -> %s:%s: missing on target" cid k r
        | ExtraCitationOnTarget(cid, k, r) -> sprintf "citation %s -> %s:%s: present on target but not source" cid k r
        | InvalidSource(id, reason) -> sprintf "source %s: invalid: %s" id reason
        | UnreadableSource(loc, reason) -> sprintf "source %s: unreadable: %s" loc reason
        | ScopeExceedsBound(chunks, bound) ->
            sprintf "scope holds %d chunks, above MaxScopeChunks=%d; raise --max-scope-chunks to proceed" chunks bound

/// Outcome of migrating, previewing, or verifying one scope.
type KnowledgeScopeMigrationOutcome =
    | Verified
    | AlreadyVerified
    | VerificationFailed
    | SourceRefused
    | CopyFailed of error: string
    | Interrupted of copiedChunks: int * totalChunks: int
    | WouldMigrate

/// Detailed per-scope report for `KnowledgeStoreMigration`.
type ScopeKnowledgeMigrationReport = {
    Scope: string
    Outcome: KnowledgeScopeMigrationOutcome
    SourceDocuments: int
    SourceVersions: int
    SourceNarratives: int
    SourceChunks: int
    SourceCitations: int
    TargetDocuments: int
    TargetVersions: int
    TargetNarratives: int
    TargetChunks: int
    TargetCitations: int
    InsertedDocuments: int
    InsertedVersions: int
    InsertedNarratives: int
    InsertedChunks: int
    InsertedCitations: int
    ResumedFrom: int
    SkippedChunks: int
    MaintenanceWorkMem: MaintenanceWorkMemPosture
    HnswIndexValid: bool
    Differences: KnowledgeMigrationDifference list
    AuditId: Guid option
}

/// Multi-scope migration report.
type KnowledgeStoreMigrationReport = {
    Scopes: ScopeKnowledgeMigrationReport list
} with

    /// `true` when every scope verified, was already verified, or would migrate
    /// cleanly under `--dry-run`.
    member this.Passed =
        this.Scopes
        |> List.forall (fun s ->
            match s.Outcome with
            | Verified
            | AlreadyVerified
            | WouldMigrate -> true
            | _ -> false)

/// Payload of a `KnowledgeStoreMigrated` audit event — one per scope per run,
/// emitted under the `_knowledge` source module.
type KnowledgeStoreMigratedEvent = {
    Source: string
    Target: string
    Verification: string
    SourceDocuments: int
    SourceVersions: int
    SourceNarratives: int
    SourceChunks: int
    SourceCitations: int
    InsertedDocuments: int
    InsertedVersions: int
    InsertedNarratives: int
    InsertedChunks: int
    InsertedCitations: int
    ResumedFrom: int
    MaintenanceWorkMemCurrent: string
    MaintenanceWorkMemRecommendedMb: int
    MaintenanceWorkMemWillSpill: bool
    HnswIndexValid: bool
    Differences: int
    Detail: string
}

// ─── SQL statements ──────────────────────────────────────────────────

/// SQL statements issued by `KnowledgeStoreMigration`. Every scope-level
/// read/write binds `@scope`.
module MigrationSql =

    /// Progress tracking table beside the chunk table.
    let progressTable (chunkTable: string) = chunkTable + "_migration"

    /// Per-page binary `COPY` staging table (dropped at commit).
    [<Literal>]
    let StageTable = "toolup_kb_mig_stage"

    /// Idempotent DDL for the resumable migration progress table.
    let progressDdl (chunkTable: string) =
        $"""CREATE TABLE IF NOT EXISTS {progressTable chunkTable} (
    scope text PRIMARY KEY,
    source text NOT NULL,
    source_digest text NOT NULL,
    source_documents integer NOT NULL,
    source_versions integer NOT NULL,
    source_narratives integer NOT NULL,
    source_chunks integer NOT NULL,
    source_citations integer NOT NULL,
    copied_chunks integer NOT NULL,
    state text NOT NULL,
    detail text NULL,
    updated_at timestamptz NOT NULL
)"""

    let readProgress (chunkTable: string) =
        $"SELECT source_digest, copied_chunks, state FROM {progressTable chunkTable} WHERE scope = @scope"

    let saveProgress (chunkTable: string) =
        $"""INSERT INTO {progressTable chunkTable} (
    scope, source, source_digest, source_documents, source_versions, source_narratives,
    source_chunks, source_citations, copied_chunks, state, detail, updated_at
) VALUES (
    @scope, @source, @digest, @docs, @vers, @nars,
    @chunks, @cites, @copied, @state, @detail, now()
)
ON CONFLICT (scope) DO UPDATE SET
    source = EXCLUDED.source,
    source_digest = EXCLUDED.source_digest,
    source_documents = EXCLUDED.source_documents,
    source_versions = EXCLUDED.source_versions,
    source_narratives = EXCLUDED.source_narratives,
    source_chunks = EXCLUDED.source_chunks,
    source_citations = EXCLUDED.source_citations,
    copied_chunks = EXCLUDED.copied_chunks,
    state = EXCLUDED.state,
    detail = EXCLUDED.detail,
    updated_at = EXCLUDED.updated_at"""

    let createStage (o: KnowledgeStoreOptions) =
        $"CREATE TEMP TABLE {StageTable} (pos integer, chunk_id text, doc_id text, ordinal integer, collection_id text, origin text, content text, metadata jsonb, embedding {EmbeddingStorage.columnType o.Storage o.Dimensions}, deleted_at_text text) ON COMMIT DROP"

    [<Literal>]
    let CopyStage =
        "COPY toolup_kb_mig_stage (pos, chunk_id, doc_id, ordinal, collection_id, origin, content, metadata, embedding, deleted_at_text) FROM STDIN (FORMAT BINARY)"

    let insertStagedChunks (o: KnowledgeStoreOptions) =
        $"""INSERT INTO {o.ChunkTable} (scope, chunk_id, doc_id, ordinal, collection_id, origin, content, metadata, embedding, deleted_at)
SELECT @scope, chunk_id, doc_id, ordinal, collection_id, origin, content, metadata, embedding, deleted_at_text::timestamptz
FROM {StageTable}
ORDER BY pos
ON CONFLICT (scope, chunk_id) DO NOTHING"""

    let insertCitation (o: KnowledgeStoreOptions) =
        $"""INSERT INTO {o.CitationTable} (scope, chunk_id, ref_kind, ref_id)
SELECT @scope, n.chunk_id, n.kind, n.id
FROM unnest(@edge_chunks::text[], @edge_kinds::text[], @edge_ids::text[]) AS n(chunk_id, kind, id)
ON CONFLICT DO NOTHING"""

    let insertDocument (o: PostgresKnowledgeCatalogOptions) =
        $"""INSERT INTO {o.DocumentTable} (
    scope, doc_id, current_version, file_name, file_type, source_kind,
    provenance_module, provenance_key, tags, status, status_detail,
    content_sha256, size_bytes, chunk_count, uploaded_by, uploaded_at_ticks,
    source_metadata, chunk_hashes, deleted_at
) VALUES (
    @scope, @doc_id, @current_version, @file_name, @file_type, @source_kind,
    @provenance_module, @provenance_key, @tags, @status, @status_detail,
    @content_sha256, @size_bytes, @chunk_count, @uploaded_by, @uploaded_at_ticks,
    @source_metadata::jsonb, @chunk_hashes, NULL
)
ON CONFLICT (scope, doc_id) DO NOTHING"""

    let insertVersion (o: PostgresKnowledgeCatalogOptions) =
        $"""INSERT INTO {o.VersionTable} (
    scope, doc_id, version, file_name, file_type, size_bytes, content_sha256,
    raw_blob_path, chunk_count, created_by, uploaded_at_ticks, as_of_ticks,
    valid_from_ticks, valid_to_ticks, superseded_at_ticks
) VALUES (
    @scope, @doc_id, @version, @file_name, @file_type, @size_bytes, @content_sha256,
    @raw_blob_path, @chunk_count, @created_by, @uploaded_at_ticks, @as_of_ticks,
    NULL, NULL, @superseded_at_ticks
)
ON CONFLICT (scope, doc_id, version) DO NOTHING"""

    let insertNarrative (o: PostgresNarrativeStoreOptions) =
        $"""INSERT INTO {o.TableName} (
    scope, narrative_id, module_id, page_route, title, subtitle,
    published_at_ticks, tags, provenance_module, provenance_key,
    cited_fact_ids, document_json
) VALUES (
    @scope, @narrative_id, @module_id, @page_route, @title, @subtitle,
    @published_at_ticks, @tags, @provenance_module, @provenance_key,
    @cited_fact_ids, @document_json::jsonb
)
ON CONFLICT (scope, narrative_id) DO NOTHING"""

    let readTargetDocuments (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT doc_id, current_version, file_name, content_sha256, chunk_count, status, status_detail, chunk_hashes FROM {o.DocumentTable} WHERE scope = @scope AND deleted_at IS NULL ORDER BY doc_id COLLATE \"C\""

    let readTargetVersions (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT doc_id, version, file_name, content_sha256, raw_blob_path, size_bytes FROM {o.VersionTable} WHERE scope = @scope ORDER BY doc_id COLLATE \"C\", version ASC"

    let readTargetNarratives (o: PostgresNarrativeStoreOptions) =
        $"SELECT narrative_id, title, published_at_ticks, tags, cited_fact_ids, document_json::text FROM {o.TableName} WHERE scope = @scope ORDER BY published_at_ticks ASC, narrative_id ASC"

    let readTargetChunks (o: KnowledgeStoreOptions) =
        $"SELECT chunk_id, content, metadata::text, embedding IS NOT NULL, CASE WHEN embedding IS NULL THEN 0 ELSE vector_dims(embedding) END, deleted_at FROM {o.ChunkTable} WHERE scope = @scope ORDER BY chunk_id COLLATE \"C\""

    let readTargetCitations (o: KnowledgeStoreOptions) =
        $"SELECT chunk_id, ref_kind, ref_id FROM {o.CitationTable} WHERE scope = @scope ORDER BY chunk_id COLLATE \"C\", ref_kind COLLATE \"C\", ref_id COLLATE \"C\""

    let readLegacyVectorRows (table: string) =
        $"SELECT chunk_id, content, metadata::text, embedding::text, deleted_at FROM {table} WHERE scope = @scope ORDER BY chunk_id COLLATE \"C\""

    let readLegacyFullTextRows (table: string) =
        $"SELECT chunk_id, content, metadata::text, deleted_at FROM {table} WHERE scope = @scope ORDER BY chunk_id COLLATE \"C\""

    /// Scope-bound statements for the static `@scope` binding contract check.
    let scopeBoundStatements
        (chunks: KnowledgeStoreOptions)
        (catalog: PostgresKnowledgeCatalogOptions)
        (narratives: PostgresNarrativeStoreOptions)
        : string list =
        [
            readProgress chunks.ChunkTable
            saveProgress chunks.ChunkTable
            insertStagedChunks chunks
            insertCitation chunks
            insertDocument catalog
            insertVersion catalog
            insertNarrative narratives
            readTargetDocuments catalog
            readTargetVersions catalog
            readTargetNarratives narratives
            readTargetChunks chunks
            readTargetCitations chunks
            readLegacyVectorRows "toolup_rag_chunks"
            readLegacyFullTextRows "toolup_rag_fulltext"
        ]

// ─── Internal snapshot types ─────────────────────────────────────────

type private SourceChunk = {
    ChunkId: string
    Row: ChunkRow
    Metadata: Map<string, string>
    DeletedAt: DateTimeOffset option
}

type private SourceSnapshot = {
    Documents: (KnowledgeDocument * string list) list
    Versions: KnowledgeDocumentVersion list
    Narratives: NarrativeEntry list
    Chunks: SourceChunk list
    Citations: (string * string * string) list
    Errors: KnowledgeMigrationDifference list
}

type private TargetDocumentRow = {
    DocId: string
    Version: int
    FileName: string
    ContentHash: string option
    ChunkCount: int
    Status: string
    StatusDetail: string option
    ChunkHashes: string list
}

type private TargetVersionRow = {
    DocId: string
    Version: int
    FileName: string
    ContentHash: string option
    RawBlobPath: string option
    SizeBytes: int64
}

type private TargetNarrativeRow = {
    Id: Guid
    Title: string
    PublishedAtTicks: int64
    Tags: string list
    CitedFactIds: string list
    DocumentJson: string
}

type private TargetChunkRow = {
    ChunkId: string
    Content: string
    MetadataJson: string
    HasEmbedding: bool
    EmbeddingDims: int
    DeletedAt: DateTimeOffset option
}

// ─── Migration engine ────────────────────────────────────────────────

/// Resumable Knowledge Base migration engine.
module KnowledgeStoreMigration =

    /// Reserved source module name for `KnowledgeStoreMigrated` audit events.
    [<Literal>]
    let SourceModule = "_knowledge"

    /// Event type emitted to `IEventStore` once per migrated scope.
    [<Literal>]
    let MigratedType = "KnowledgeStoreMigrated"

    let private jsonOptions = PlatformJson.options

    let private optional (v: 'a option) : obj =
        match v with
        | Some x -> box x
        | None -> box DBNull.Value

    let private add (cmd: NpgsqlCommand) (name: string) (value: obj) =
        cmd.Parameters.AddWithValue(name, value) |> ignore

    let private addTyped (cmd: NpgsqlCommand) (name: string) (dbType: NpgsqlDbType) (value: obj) =
        let p = cmd.Parameters.Add(name, dbType)
        p.Value <- value

    let private encodeStatus (status: SharedTypes.IngestionStatus) : string * string option =
        match status with
        | SharedTypes.IngestionStatus.Queued -> "queued", None
        | SharedTypes.IngestionStatus.ExtractingText -> "extracting_text", None
        | SharedTypes.IngestionStatus.Embedding(processed, total) -> "indexing", Some(sprintf "%d/%d" processed total)
        | SharedTypes.IngestionStatus.Complete n -> "complete", Some(string n)
        | SharedTypes.IngestionStatus.Failed reason -> "failed", Some reason
        | SharedTypes.IngestionStatus.UploadRejected reason -> "upload_rejected", Some reason
        | SharedTypes.IngestionStatus.UnsupportedFormat detail -> "unsupported_format", Some detail
        | SharedTypes.IngestionStatus.OcrUnavailable detail -> "ocr_unavailable", Some detail

    let private encodeSource (source: SharedTypes.KnowledgeSource) : string * string option * string option * string =
        match source with
        | SharedTypes.KnowledgeSource.UploadedFile -> "upload", None, None, "{}"
        | SharedTypes.KnowledgeSource.FromNarrative n ->
            "narrative", Some n.ModuleId, Some n.SettingsKey, JsonSerializer.Serialize(source, jsonOptions)
        | SharedTypes.KnowledgeSource.Note _ -> "note", None, None, JsonSerializer.Serialize(source, jsonOptions)

    let private parseVectorLiteral (text: string) : Result<float32 array, string> =
        if String.IsNullOrWhiteSpace text then
            Error "empty vector literal"
        else
            let trimmed = text.Trim()

            if not (trimmed.StartsWith "[" && trimmed.EndsWith "]") then
                Error(sprintf "malformed vector literal '%s'" trimmed)
            else
                let inner = trimmed.Substring(1, trimmed.Length - 2).Trim()

                if inner = "" then
                    Ok [||]
                else
                    let parts = inner.Split ','
                    let result = Array.zeroCreate<float32> parts.Length
                    let mutable err = None
                    let mutable i = 0

                    while i < parts.Length && err.IsNone do
                        match Single.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) with
                        | true, v when Single.IsFinite v -> result[i] <- v
                        | _ -> err <- Some(sprintf "non-finite or invalid component at index %d" i)

                        i <- i + 1

                    match err with
                    | Some e -> Error e
                    | None -> Ok result

    let private tableExists (ds: NpgsqlDataSource) (tableName: string) : Async<bool> = async {
        use cmd = ds.CreateCommand(Probe.TablePresent)
        add cmd "table" tableName
        let! value = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return value = box true
    }

    let private readMaintenanceWorkMem (ds: NpgsqlDataSource) : Async<string> = async {
        use cmd = ds.CreateCommand("SHOW maintenance_work_mem")
        let! value = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return if isNull value then "unknown" else string value
    }

    let private checkHnswIndexValid (ds: NpgsqlDataSource) (o: KnowledgeStoreOptions) : Async<bool> = async {
        use cmd = ds.CreateCommand(Probe.IndexValid)
        add cmd "index" (Ddl.hnswIndex o)
        let! value = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return value = box true
    }

    let private readBlobNarratives
        (blobStorage: IBlobStorage)
        (scope: string)
        : Async<NarrativeEntry list * KnowledgeMigrationDifference list> =
        async {
            let prefix = $"narratives/{scope}/"
            let! names = blobStorage.List(ScopeKey.PlatformContainer, prefix)
            let entries = ResizeArray<NarrativeEntry>()
            let errors = ResizeArray<KnowledgeMigrationDifference>()

            for name in names |> List.sort do
                match! blobStorage.Download(ScopeKey.PlatformContainer, name) with
                | Error err -> errors.Add(UnreadableSource(name, err))
                | Ok bytes ->
                    try
                        let entry =
                            JsonSerializer.Deserialize<NarrativeEntry>(Encoding.UTF8.GetString bytes, jsonOptions)

                        if isNull (box entry) then
                            errors.Add(UnreadableSource(name, "deserialised to null"))
                        else
                            entries.Add entry
                    with ex ->
                        errors.Add(UnreadableSource(name, ex.Message))

            let sorted =
                entries
                |> Seq.sortBy (fun e -> e.PublishedAt.ToUniversalTime().Ticks, e.Id)
                |> List.ofSeq

            return sorted, List.ofSeq errors
        }

    let private readLegacyChunks
        (ds: NpgsqlDataSource)
        (chunkOpts: KnowledgeStoreOptions)
        (options: KnowledgeStoreMigrationOptions)
        (vectorScopeKey: string)
        : Async<SourceChunk list * KnowledgeMigrationDifference list> =
        async {
            let errors = ResizeArray<KnowledgeMigrationDifference>()

            let vectorMap =
                Dictionary<string, string * string * float32 array * DateTimeOffset option>(StringComparer.Ordinal)

            let fullTextMap =
                Dictionary<string, string * string * DateTimeOffset option>(StringComparer.Ordinal)

            match options.LegacyVectorTable with
            | Some vecTable ->
                let! exists = tableExists ds vecTable

                if exists then
                    use! conn = ds.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                    use cmd = new NpgsqlCommand(MigrationSql.readLegacyVectorRows vecTable, conn)
                    add cmd "scope" vectorScopeKey
                    use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                    let mutable go = true

                    while go do
                        let! more = reader.ReadAsync() |> Async.AwaitTask

                        if more then
                            let chunkId = reader.GetString 0
                            let content = reader.GetString 1
                            let metaJson = reader.GetString 2
                            let embText = reader.GetString 3

                            let deletedAt =
                                if reader.IsDBNull 4 then
                                    None
                                else
                                    Some(DateTimeOffset(reader.GetDateTime 4, TimeSpan.Zero))

                            match parseVectorLiteral embText with
                            | Error e -> errors.Add(InvalidSource(chunkId, sprintf "legacy vector parse failed: %s" e))
                            | Ok vec ->
                                if vec.Length <> chunkOpts.Dimensions then
                                    errors.Add(
                                        InvalidSource(
                                            chunkId,
                                            sprintf
                                                "legacy embedding has %d dimensions; target expects %d"
                                                vec.Length
                                                chunkOpts.Dimensions
                                        )
                                    )
                                else
                                    vectorMap[chunkId] <- (content, metaJson, vec, deletedAt)
                        else
                            go <- false
            | None -> ()

            match options.LegacyFullTextTable with
            | Some ftTable ->
                let! exists = tableExists ds ftTable

                if exists then
                    use! conn = ds.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                    use cmd = new NpgsqlCommand(MigrationSql.readLegacyFullTextRows ftTable, conn)
                    add cmd "scope" vectorScopeKey
                    use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                    let mutable go = true

                    while go do
                        let! more = reader.ReadAsync() |> Async.AwaitTask

                        if more then
                            let chunkId = reader.GetString 0
                            let content = reader.GetString 1
                            let metaJson = reader.GetString 2

                            let deletedAt =
                                if reader.IsDBNull 3 then
                                    None
                                else
                                    Some(DateTimeOffset(reader.GetDateTime 3, TimeSpan.Zero))

                            fullTextMap[chunkId] <- (content, metaJson, deletedAt)
                        else
                            go <- false
            | None -> ()

            let allIds =
                Seq.append vectorMap.Keys fullTextMap.Keys
                |> Seq.distinct
                |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> List.ofSeq

            if allIds.Length > options.MaxScopeChunks then
                errors.Add(ScopeExceedsBound(allIds.Length, options.MaxScopeChunks))
                return [], List.ofSeq errors
            else
                let chunks = ResizeArray<SourceChunk>(allIds.Length)

                for chunkId in allIds do
                    let content, metaJson, embedding, deletedAt =
                        match vectorMap.TryGetValue chunkId, fullTextMap.TryGetValue chunkId with
                        | (true, (vc, vm, ve, vd)), (true, (fc, fm, _)) ->
                            let content = if String.IsNullOrEmpty vc then fc else vc
                            let meta = if String.IsNullOrWhiteSpace vm || vm = "{}" then fm else vm
                            content, meta, Some ve, vd
                        | (true, (vc, vm, ve, vd)), (false, _) -> vc, vm, Some ve, vd
                        | (false, _), (true, (fc, fm, fd)) -> fc, fm, None, fd
                        | (false, _), (false, _) -> "", "{}", None, None

                    let metadata = Metadata.fromJson metaJson |> Map.remove ChunkMetadata.DeletedAtKey

                    let textChunk: TextChunk = {
                        Content = content
                        Metadata = metadata
                    }

                    let row = ChunkRow.ofChunk chunkOpts chunkId embedding textChunk

                    chunks.Add {
                        ChunkId = chunkId
                        Row = row
                        Metadata = metadata
                        DeletedAt = deletedAt
                    }

                return List.ofSeq chunks, List.ofSeq errors
        }

    let private readSourceSnapshot
        (blobStorage: IBlobStorage)
        (target: KnowledgeStoreMigrationTarget)
        (options: KnowledgeStoreMigrationOptions)
        (scope: string)
        : Async<SourceSnapshot> =
        async {
            let errors = ResizeArray<KnowledgeMigrationDifference>()

            let! docsWithHashes, versions = async {
                match! loadIndex blobStorage scope with
                | Error err ->
                    errors.Add(UnreadableSource(sprintf "%s/%s" scope indexBlobName, IndexReadError.describe err))
                    return [], []
                | Ok docs ->
                    let orderedDocs = docs |> List.sortBy _.Id
                    let withHashes = ResizeArray<KnowledgeDocument * string list>(orderedDocs.Length)
                    let allVersions = ResizeArray<KnowledgeDocumentVersion>()

                    for doc in orderedDocs do
                        let! hashes = loadChunkHashes blobStorage scope doc.Id
                        withHashes.Add((doc, hashes))
                        let! vers = loadVersions blobStorage scope doc.Id
                        allVersions.AddRange vers

                    let orderedVersions =
                        allVersions |> Seq.sortBy (fun v -> v.DocumentId, v.Version) |> List.ofSeq

                    return List.ofSeq withHashes, orderedVersions
            }

            let! narratives = async {
                if not options.IncludeNarratives then
                    return []
                else
                    let! entries, narErrors = readBlobNarratives blobStorage scope
                    errors.AddRange narErrors
                    return entries
            }

            let vecScopeKey = MigrationScopeMapping.vectorScopeKey scope
            let! chunks, chunkErrors = readLegacyChunks target.DataSource target.ChunkOptions options vecScopeKey
            errors.AddRange chunkErrors

            let citations =
                chunks
                |> List.collect (fun c -> c.Row.Citations |> List.map (fun (k, r) -> c.ChunkId, k, r))
                |> List.distinct
                |> List.sortWith (fun (c1, k1, r1) (c2, k2, r2) ->
                    match String.CompareOrdinal(c1, c2) with
                    | 0 ->
                        match String.CompareOrdinal(k1, k2) with
                        | 0 -> String.CompareOrdinal(r1, r2)
                        | x -> x
                    | x -> x)

            return {
                Documents = docsWithHashes
                Versions = versions
                Narratives = narratives
                Chunks = chunks
                Citations = citations
                Errors = List.ofSeq errors
            }
        }

    let private computeSourceDigest (storage: EmbeddingStorage) (snap: SourceSnapshot) : string =
        let sb = StringBuilder()

        for doc, hashes in snap.Documents do
            sb
                .Append("D|")
                .Append(doc.Id)
                .Append('|')
                .Append(doc.Version)
                .Append('|')
                .Append(doc.FileName)
                .Append('|')
                .Append(defaultArg doc.ContentHash "")
                .Append('|')
                .Append(doc.ChunkCount)
                .Append('|')
                .Append(String.concat "," hashes)
                .Append('\n')
            |> ignore

        for v in snap.Versions do
            sb
                .Append("V|")
                .Append(v.DocumentId)
                .Append('|')
                .Append(v.Version)
                .Append('|')
                .Append(defaultArg v.ContentHash "")
                .Append('|')
                .Append(v.OriginalBlobName)
                .Append('\n')
            |> ignore

        for n in snap.Narratives do
            let docHash = Sha256.hexOfUtf8 (JsonSerializer.Serialize(n.Document, jsonOptions))

            sb
                .Append("N|")
                .Append(n.Id.ToString "N")
                .Append('|')
                .Append(n.PublishedAt.ToUniversalTime().Ticks)
                .Append('|')
                .Append(n.Title)
                .Append('|')
                .Append(docHash)
                .Append('\n')
            |> ignore

        for c in snap.Chunks do
            let contentHash = Sha256.hexOfUtf8 c.Row.Content

            let embHash =
                match c.Row.Embedding with
                | Some vec -> Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encode storage vec))
                | None -> "none"

            sb
                .Append("C|")
                .Append(c.ChunkId)
                .Append('|')
                .Append(contentHash)
                .Append('|')
                .Append(c.Row.MetadataJson)
                .Append('|')
                .Append(embHash)
                .Append('|')
                .Append(
                    match c.DeletedAt with
                    | Some dt -> dt.UtcDateTime.ToString "O"
                    | None -> ""
                )
                .Append('\n')
            |> ignore

        for cid, k, r in snap.Citations do
            sb.Append("E|").Append(cid).Append('|').Append(k).Append('|').Append(r).Append('\n')
            |> ignore

        Sha256.hexOfUtf8 (sb.ToString())

    let private readProgress
        (ds: NpgsqlDataSource)
        (chunkTable: string)
        (scope: string)
        : Async<(string * int * string) option> =
        async {
            let! exists = tableExists ds (MigrationSql.progressTable chunkTable)

            if not exists then
                return None
            else
                use! conn = ds.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                use cmd = new NpgsqlCommand(MigrationSql.readProgress chunkTable, conn)
                add cmd "scope" scope
                use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let! more = reader.ReadAsync() |> Async.AwaitTask

                if more then
                    return Some(reader.GetString 0, reader.GetInt32 1, reader.GetString 2)
                else
                    return None
        }

    let private saveProgressOn
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (chunkTable: string)
        (scope: string)
        (sourceName: string)
        (digest: string)
        (snap: SourceSnapshot)
        (copiedChunks: int)
        (state: string)
        (detail: string option)
        =
        async {
            use cmd = new NpgsqlCommand(MigrationSql.saveProgress chunkTable, conn, tx)
            add cmd "scope" scope
            add cmd "source" sourceName
            add cmd "digest" digest
            add cmd "docs" snap.Documents.Length
            add cmd "vers" snap.Versions.Length
            add cmd "nars" snap.Narratives.Length
            add cmd "chunks" snap.Chunks.Length
            add cmd "cites" snap.Citations.Length
            add cmd "copied" copiedChunks
            add cmd "state" state
            addTyped cmd "detail" NpgsqlDbType.Text (optional detail)
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

    let private stageChunkRow (storage: EmbeddingStorage) (pos: int) (c: SourceChunk) : CopyField list = [
        CopyField.Int32 pos
        CopyField.Text c.Row.ChunkId
        match c.Row.DocId with
        | Some d -> CopyField.Text d
        | None -> CopyField.Null
        match c.Row.Ordinal with
        | Some n -> CopyField.Int32 n
        | None -> CopyField.Null
        match c.Row.Collection with
        | Some col -> CopyField.Text col
        | None -> CopyField.Null
        match c.Row.Origin with
        | Some o -> CopyField.Text o
        | None -> CopyField.Null
        CopyField.Text c.Row.Content
        CopyField.Jsonb c.Row.MetadataJson
        match c.Row.Embedding with
        | Some vec -> CopyField.Embedding(storage, vec)
        | None -> CopyField.Null
        match c.DeletedAt with
        | Some dt -> CopyField.Text(dt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))
        | None -> CopyField.Null
    ]

    let private readTargetSnapshot
        (target: KnowledgeStoreMigrationTarget)
        (scope: string)
        (vecScopeKey: string)
        : Async<
              TargetDocumentRow list *
              TargetVersionRow list *
              TargetNarrativeRow list *
              TargetChunkRow list *
              (string * string * string) list
           >
        =
        async {
            use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

            let docs = ResizeArray<TargetDocumentRow>()

            do! async {
                use cmd =
                    new NpgsqlCommand(MigrationSql.readTargetDocuments target.CatalogOptions, conn)

                add cmd "scope" scope
                use! r = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let mutable go = true

                while go do
                    let! more = r.ReadAsync() |> Async.AwaitTask

                    if more then
                        docs.Add {
                            DocId = r.GetString 0
                            Version = r.GetInt32 1
                            FileName = r.GetString 2
                            ContentHash = if r.IsDBNull 3 then None else Some(r.GetString 3)
                            ChunkCount = r.GetInt32 4
                            Status = r.GetString 5
                            StatusDetail = if r.IsDBNull 6 then None else Some(r.GetString 6)
                            ChunkHashes = r.GetFieldValue<string array> 7 |> Array.toList
                        }
                    else
                        go <- false
            }

            let vers = ResizeArray<TargetVersionRow>()

            do! async {
                use cmd =
                    new NpgsqlCommand(MigrationSql.readTargetVersions target.CatalogOptions, conn)

                add cmd "scope" scope
                use! r = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let mutable go = true

                while go do
                    let! more = r.ReadAsync() |> Async.AwaitTask

                    if more then
                        vers.Add {
                            DocId = r.GetString 0
                            Version = r.GetInt32 1
                            FileName = r.GetString 2
                            ContentHash = if r.IsDBNull 3 then None else Some(r.GetString 3)
                            RawBlobPath = if r.IsDBNull 4 then None else Some(r.GetString 4)
                            SizeBytes = r.GetInt64 5
                        }
                    else
                        go <- false
            }

            let nars = ResizeArray<TargetNarrativeRow>()

            do! async {
                use cmd =
                    new NpgsqlCommand(MigrationSql.readTargetNarratives target.NarrativeOptions, conn)

                add cmd "scope" scope
                use! r = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let mutable go = true

                while go do
                    let! more = r.ReadAsync() |> Async.AwaitTask

                    if more then
                        nars.Add {
                            Id = r.GetGuid 0
                            Title = r.GetString 1
                            PublishedAtTicks = r.GetInt64 2
                            Tags = r.GetFieldValue<string array> 3 |> Array.toList
                            CitedFactIds = r.GetFieldValue<string array> 4 |> Array.toList
                            DocumentJson = r.GetString 5
                        }
                    else
                        go <- false
            }

            let chunks = ResizeArray<TargetChunkRow>()

            do! async {
                use cmd = new NpgsqlCommand(MigrationSql.readTargetChunks target.ChunkOptions, conn)
                add cmd "scope" vecScopeKey
                use! r = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let mutable go = true

                while go do
                    let! more = r.ReadAsync() |> Async.AwaitTask

                    if more then
                        chunks.Add {
                            ChunkId = r.GetString 0
                            Content = r.GetString 1
                            MetadataJson = r.GetString 2
                            HasEmbedding = r.GetBoolean 3
                            EmbeddingDims = r.GetInt32 4
                            DeletedAt =
                                if r.IsDBNull 5 then
                                    None
                                else
                                    Some(DateTimeOffset(r.GetDateTime 5, TimeSpan.Zero))
                        }
                    else
                        go <- false
            }

            let cites = ResizeArray<string * string * string>()

            do! async {
                use cmd =
                    new NpgsqlCommand(MigrationSql.readTargetCitations target.ChunkOptions, conn)

                add cmd "scope" vecScopeKey
                use! r = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let mutable go = true

                while go do
                    let! more = r.ReadAsync() |> Async.AwaitTask

                    if more then
                        cites.Add((r.GetString 0, r.GetString 1, r.GetString 2))
                    else
                        go <- false
            }

            return List.ofSeq docs, List.ofSeq vers, List.ofSeq nars, List.ofSeq chunks, List.ofSeq cites
        }

    let private canonicalNarrativeJsonHash (json: string) : string =
        try
            let doc = JsonSerializer.Deserialize<NarrativeDocument>(json, jsonOptions)
            Sha256.hexOfUtf8 (JsonSerializer.Serialize(doc, jsonOptions))
        with _ ->
            Sha256.hexOfUtf8 json

    let private differentialCheck
        (target: KnowledgeStoreMigrationTarget)
        (scope: string)
        (vecScopeKey: string)
        (snap: SourceSnapshot)
        : Async<KnowledgeMigrationDifference list * int * int * int * int * int> =
        async {
            let! tDocs, tVers, tNars, tChunks, tCites = readTargetSnapshot target scope vecScopeKey
            let diffs = ResizeArray<KnowledgeMigrationDifference>()

            // 1. Documents
            let tDocMap = Dictionary<string, TargetDocumentRow>(StringComparer.Ordinal)

            for d in tDocs do
                tDocMap[d.DocId] <- d

            let sDocIds = HashSet<string>(StringComparer.Ordinal)

            for doc, hashes in snap.Documents do
                sDocIds.Add doc.Id |> ignore

                match tDocMap.TryGetValue doc.Id with
                | false, _ -> diffs.Add(MissingDocumentOnTarget doc.Id)
                | true, td ->
                    if td.Version <> max 1 doc.Version then
                        diffs.Add(
                            DocumentDiffers(doc.Id, "current_version", string (max 1 doc.Version), string td.Version)
                        )

                    if td.FileName <> doc.FileName then
                        diffs.Add(DocumentDiffers(doc.Id, "file_name", doc.FileName, td.FileName))

                    if td.ContentHash <> doc.ContentHash then
                        diffs.Add(
                            DocumentDiffers(
                                doc.Id,
                                "content_sha256",
                                defaultArg doc.ContentHash "NULL",
                                defaultArg td.ContentHash "NULL"
                            )
                        )

                    if td.ChunkCount <> doc.ChunkCount then
                        diffs.Add(DocumentDiffers(doc.Id, "chunk_count", string doc.ChunkCount, string td.ChunkCount))

                    let sStatus, sDetail = encodeStatus doc.Status

                    if td.Status <> sStatus || td.StatusDetail <> sDetail then
                        diffs.Add(DocumentDiffers(doc.Id, "status", sStatus, td.Status))

                    if td.ChunkHashes <> hashes then
                        diffs.Add(
                            DocumentDiffers(
                                doc.Id,
                                "chunk_hashes",
                                String.concat "," hashes,
                                String.concat "," td.ChunkHashes
                            )
                        )

            for td in tDocs do
                if not (sDocIds.Contains td.DocId) then
                    diffs.Add(ExtraDocumentOnTarget td.DocId)

            // 2. Versions
            let tVerMap = Dictionary<string * int, TargetVersionRow>()

            for v in tVers do
                tVerMap[(v.DocId, v.Version)] <- v

            let sVerKeys = HashSet<string * int>()

            for v in snap.Versions do
                let key = (v.DocumentId, v.Version)
                sVerKeys.Add key |> ignore

                match tVerMap.TryGetValue key with
                | false, _ -> diffs.Add(MissingVersionOnTarget(v.DocumentId, v.Version))
                | true, tv ->
                    if tv.FileName <> v.FileName then
                        diffs.Add(VersionDiffers(v.DocumentId, v.Version, "file_name", v.FileName, tv.FileName))

                    if tv.ContentHash <> v.ContentHash then
                        diffs.Add(
                            VersionDiffers(
                                v.DocumentId,
                                v.Version,
                                "content_sha256",
                                defaultArg v.ContentHash "NULL",
                                defaultArg tv.ContentHash "NULL"
                            )
                        )

                    let expectedRaw =
                        if String.IsNullOrEmpty v.OriginalBlobName then
                            ""
                        else
                            v.OriginalBlobName

                    let actualRaw = defaultArg tv.RawBlobPath ""

                    if actualRaw <> expectedRaw then
                        diffs.Add(VersionDiffers(v.DocumentId, v.Version, "raw_blob_path", expectedRaw, actualRaw))

                    if tv.SizeBytes <> v.SizeBytes then
                        diffs.Add(
                            VersionDiffers(
                                v.DocumentId,
                                v.Version,
                                "size_bytes",
                                string v.SizeBytes,
                                string tv.SizeBytes
                            )
                        )

            for tv in tVers do
                if not (sVerKeys.Contains(tv.DocId, tv.Version)) then
                    diffs.Add(ExtraVersionOnTarget(tv.DocId, tv.Version))

            // 3. Narratives
            let tNarMap = Dictionary<Guid, TargetNarrativeRow>()

            for n in tNars do
                tNarMap[n.Id] <- n

            let sNarIds = HashSet<Guid>()

            for n in snap.Narratives do
                sNarIds.Add n.Id |> ignore

                match tNarMap.TryGetValue n.Id with
                | false, _ -> diffs.Add(MissingNarrativeOnTarget n.Id)
                | true, tn ->
                    if tn.Title <> n.Title then
                        diffs.Add(NarrativeDiffers(n.Id, "title", n.Title, tn.Title))

                    let expectedTicks = n.PublishedAt.ToUniversalTime().Ticks

                    if tn.PublishedAtTicks <> expectedTicks then
                        diffs.Add(
                            NarrativeDiffers(
                                n.Id,
                                "published_at_ticks",
                                string expectedTicks,
                                string tn.PublishedAtTicks
                            )
                        )

                    if tn.Tags <> n.Tags then
                        diffs.Add(NarrativeDiffers(n.Id, "tags", String.concat "," n.Tags, String.concat "," tn.Tags))

                    let expectedFacts = NarrativeFacts.factRefs n.Document |> Set.toList |> List.sort
                    let actualFacts = tn.CitedFactIds |> List.sort

                    if actualFacts <> expectedFacts then
                        diffs.Add(
                            NarrativeDiffers(
                                n.Id,
                                "cited_fact_ids",
                                String.concat "," expectedFacts,
                                String.concat "," actualFacts
                            )
                        )

                    let sDocHash = Sha256.hexOfUtf8 (JsonSerializer.Serialize(n.Document, jsonOptions))
                    let tDocHash = canonicalNarrativeJsonHash tn.DocumentJson

                    if tDocHash <> sDocHash then
                        diffs.Add(NarrativeDiffers(n.Id, "document_json_sha256", sDocHash, tDocHash))

            for tn in tNars do
                if not (sNarIds.Contains tn.Id) then
                    diffs.Add(ExtraNarrativeOnTarget tn.Id)

            // 4. Chunks
            let tChunkMap = Dictionary<string, TargetChunkRow>(StringComparer.Ordinal)

            for c in tChunks do
                tChunkMap[c.ChunkId] <- c

            let sChunkIds = HashSet<string>(StringComparer.Ordinal)

            for c in snap.Chunks do
                sChunkIds.Add c.ChunkId |> ignore

                match tChunkMap.TryGetValue c.ChunkId with
                | false, _ -> diffs.Add(MissingChunkOnTarget c.ChunkId)
                | true, tc ->
                    let sHash = Sha256.hexOfUtf8 c.Row.Content
                    let tHash = Sha256.hexOfUtf8 tc.Content

                    if sHash <> tHash then
                        diffs.Add(ChunkDiffers(c.ChunkId, "content_sha256", sHash, tHash))

                    let targetMeta =
                        Metadata.fromJson tc.MetadataJson |> Map.remove ChunkMetadata.DeletedAtKey

                    if targetMeta <> c.Metadata then
                        diffs.Add(ChunkDiffers(c.ChunkId, "metadata", c.Row.MetadataJson, tc.MetadataJson))

                    let expectedEmb = c.Row.Embedding.IsSome

                    if tc.HasEmbedding <> expectedEmb then
                        diffs.Add(ChunkDiffers(c.ChunkId, "has_embedding", string expectedEmb, string tc.HasEmbedding))
                    elif expectedEmb && tc.EmbeddingDims <> target.ChunkOptions.Dimensions then
                        diffs.Add(
                            ChunkDiffers(
                                c.ChunkId,
                                "embedding_dims",
                                string target.ChunkOptions.Dimensions,
                                string tc.EmbeddingDims
                            )
                        )

                    if c.DeletedAt.IsSome <> tc.DeletedAt.IsSome then
                        diffs.Add(
                            ChunkDiffers(c.ChunkId, "deleted_at", string c.DeletedAt.IsSome, string tc.DeletedAt.IsSome)
                        )

            for tc in tChunks do
                if not (sChunkIds.Contains tc.ChunkId) then
                    diffs.Add(ExtraChunkOnTarget tc.ChunkId)

            // 5. Citations
            let sCiteSet = HashSet<string * string * string>(snap.Citations)
            let tCiteSet = HashSet<string * string * string>(tCites)

            for cid, k, r in snap.Citations do
                if not (tCiteSet.Contains(cid, k, r)) then
                    diffs.Add(MissingCitationOnTarget(cid, k, r))

            for cid, k, r in tCites do
                if not (sCiteSet.Contains(cid, k, r)) then
                    diffs.Add(ExtraCitationOnTarget(cid, k, r))

            return List.ofSeq diffs, tDocs.Length, tVers.Length, tNars.Length, tChunks.Length, tCites.Length
        }

    let private emitAudit
        (events: IEventStore)
        (target: KnowledgeStoreMigrationTarget)
        (options: KnowledgeStoreMigrationOptions)
        (report: ScopeKnowledgeMigrationReport)
        : Async<ScopeKnowledgeMigrationReport> =
        async {
            let verification =
                match report.Outcome with
                | Verified -> "verified"
                | AlreadyVerified -> "already-verified"
                | VerificationFailed -> "verification-failed"
                | SourceRefused -> "source-refused"
                | CopyFailed _ -> "copy-failed"
                | Interrupted _ -> "interrupted"
                | WouldMigrate -> "dry-run"

            let detail =
                match report.Outcome with
                | CopyFailed err -> err
                | Interrupted(copied, total) -> sprintf "interrupted after %d/%d chunks" copied total
                | _ ->
                    report.Differences
                    |> List.truncate 20
                    |> List.map KnowledgeMigrationDifference.describe
                    |> String.concat "; "

            let payload: KnowledgeStoreMigratedEvent = {
                Source = options.SourceName
                Target = sprintf "postgres:%s" target.ChunkOptions.ChunkTable
                Verification = verification
                SourceDocuments = report.SourceDocuments
                SourceVersions = report.SourceVersions
                SourceNarratives = report.SourceNarratives
                SourceChunks = report.SourceChunks
                SourceCitations = report.SourceCitations
                InsertedDocuments = report.InsertedDocuments
                InsertedVersions = report.InsertedVersions
                InsertedNarratives = report.InsertedNarratives
                InsertedChunks = report.InsertedChunks
                InsertedCitations = report.InsertedCitations
                ResumedFrom = report.ResumedFrom
                MaintenanceWorkMemCurrent = report.MaintenanceWorkMem.CurrentSetting
                MaintenanceWorkMemRecommendedMb = report.MaintenanceWorkMem.RecommendedMb
                MaintenanceWorkMemWillSpill = report.MaintenanceWorkMem.WillSpill
                HnswIndexValid = report.HnswIndexValid
                Differences = report.Differences.Length
                Detail = detail
            }

            let id = Guid.NewGuid()

            do!
                EventStore.writeOrRaise events {
                    Id = id
                    OccurredAt = DateTime.UtcNow
                    ScopeId = report.Scope
                    SourceModule = SourceModule
                    EventType = MigratedType
                    Payload = JsonSerializer.Serialize(payload, jsonOptions)
                }

            return { report with AuditId = Some id }
        }

    let private emptyReport
        (scope: string)
        (outcome: KnowledgeScopeMigrationOutcome)
        (snap: SourceSnapshot)
        (posture: MaintenanceWorkMemPosture)
        (hnswValid: bool)
        (resumedFrom: int)
        (diffs: KnowledgeMigrationDifference list)
        : ScopeKnowledgeMigrationReport =
        {
            Scope = scope
            Outcome = outcome
            SourceDocuments = snap.Documents.Length
            SourceVersions = snap.Versions.Length
            SourceNarratives = snap.Narratives.Length
            SourceChunks = snap.Chunks.Length
            SourceCitations = snap.Citations.Length
            TargetDocuments = 0
            TargetVersions = 0
            TargetNarratives = 0
            TargetChunks = 0
            TargetCitations = 0
            InsertedDocuments = 0
            InsertedVersions = 0
            InsertedNarratives = 0
            InsertedChunks = 0
            InsertedCitations = 0
            ResumedFrom = resumedFrom
            SkippedChunks = 0
            MaintenanceWorkMem = posture
            HnswIndexValid = hnswValid
            Differences = diffs
            AuditId = None
        }

    let private validateOptionsOrFail (options: KnowledgeStoreMigrationOptions) =
        match KnowledgeStoreMigrationOptions.validate options with
        | [] -> ()
        | problems ->
            fail (sprintf "[KnowledgeStore] Invalid KnowledgeStoreMigrationOptions: %s" (String.concat " " problems))

    /// Read-only dry-run preview over `scopes`: reads source blobs and optional
    /// legacy tables, inspects existing progress and `maintenance_work_mem`,
    /// writes nothing to PostgreSQL and emits no audit event.
    let preview
        (blobStorage: IBlobStorage)
        (target: KnowledgeStoreMigrationTarget)
        (options: KnowledgeStoreMigrationOptions)
        (scopes: string list)
        : Async<KnowledgeStoreMigrationReport> =
        async {
            validateOptionsOrFail options
            let! currentMwm = readMaintenanceWorkMem target.DataSource
            let! hnswValid = checkHnswIndexValid target.DataSource target.ChunkOptions
            let reports = ResizeArray<ScopeKnowledgeMigrationReport>(scopes.Length)

            for scope in scopes do
                let! snap = readSourceSnapshot blobStorage target options scope

                let posture =
                    MaintenanceWorkMemSizing.assess
                        currentMwm
                        target.ChunkOptions.Storage
                        target.ChunkOptions.Dimensions
                        snap.Chunks.Length

                if not snap.Errors.IsEmpty then
                    reports.Add(emptyReport scope SourceRefused snap posture hnswValid 0 snap.Errors)
                else
                    let digest = computeSourceDigest target.ChunkOptions.Storage snap
                    let! prior = readProgress target.DataSource target.ChunkOptions.ChunkTable scope

                    let outcome, resumedFrom =
                        match prior with
                        | Some(d, _, "verified") when d = digest -> AlreadyVerified, snap.Chunks.Length
                        | Some(d, copied, "copying") when d = digest -> WouldMigrate, copied
                        | _ -> WouldMigrate, 0

                    reports.Add(emptyReport scope outcome snap posture hnswValid resumedFrom [])

            return { Scopes = List.ofSeq reports }
        }

    /// Read-only differential verification comparing source blobs + optional
    /// legacy tables against target PostgreSQL tables. Writes nothing and
    /// emits no audit event.
    let verify
        (blobStorage: IBlobStorage)
        (target: KnowledgeStoreMigrationTarget)
        (options: KnowledgeStoreMigrationOptions)
        (scopes: string list)
        : Async<KnowledgeStoreMigrationReport> =
        async {
            validateOptionsOrFail options
            let! currentMwm = readMaintenanceWorkMem target.DataSource
            let! hnswValid = checkHnswIndexValid target.DataSource target.ChunkOptions
            let reports = ResizeArray<ScopeKnowledgeMigrationReport>(scopes.Length)

            for scope in scopes do
                let! snap = readSourceSnapshot blobStorage target options scope

                let posture =
                    MaintenanceWorkMemSizing.assess
                        currentMwm
                        target.ChunkOptions.Storage
                        target.ChunkOptions.Dimensions
                        snap.Chunks.Length

                if not snap.Errors.IsEmpty then
                    reports.Add(emptyReport scope SourceRefused snap posture hnswValid 0 snap.Errors)
                else
                    let vecScopeKey = MigrationScopeMapping.vectorScopeKey scope
                    let! diffs, tDocs, tVers, tNars, tChunks, tCites = differentialCheck target scope vecScopeKey snap
                    let outcome = if diffs.IsEmpty then Verified else VerificationFailed

                    reports.Add {
                        emptyReport scope outcome snap posture hnswValid 0 diffs with
                            TargetDocuments = tDocs
                            TargetVersions = tVers
                            TargetNarratives = tNars
                            TargetChunks = tChunks
                            TargetCitations = tCites
                    }

            return { Scopes = List.ofSeq reports }
        }

    let private migrateOneScope
        (blobStorage: IBlobStorage)
        (target: KnowledgeStoreMigrationTarget)
        (events: IEventStore)
        (options: KnowledgeStoreMigrationOptions)
        (currentMwm: string)
        (scope: string)
        : Async<ScopeKnowledgeMigrationReport> =
        async {
            let! snap = readSourceSnapshot blobStorage target options scope

            let posture =
                MaintenanceWorkMemSizing.assess
                    currentMwm
                    target.ChunkOptions.Storage
                    target.ChunkOptions.Dimensions
                    snap.Chunks.Length

            let! initialHnswValid = checkHnswIndexValid target.DataSource target.ChunkOptions

            if not snap.Errors.IsEmpty then
                let report =
                    emptyReport scope SourceRefused snap posture initialHnswValid 0 snap.Errors

                return! emitAudit events target options report
            else
                let digest = computeSourceDigest target.ChunkOptions.Storage snap
                let vecScopeKey = MigrationScopeMapping.vectorScopeKey scope
                let! prior = readProgress target.DataSource target.ChunkOptions.ChunkTable scope

                match prior with
                | Some(d, _, "verified") when d = digest ->
                    return {
                        emptyReport scope AlreadyVerified snap posture initialHnswValid snap.Chunks.Length [] with
                            TargetDocuments = snap.Documents.Length
                            TargetVersions = snap.Versions.Length
                            TargetNarratives = snap.Narratives.Length
                            TargetChunks = snap.Chunks.Length
                            TargetCitations = snap.Citations.Length
                    }
                | _ ->
                    let resumedFrom =
                        match prior with
                        | Some(d, copied, "copying") when d = digest && copied > 0 && copied <= snap.Chunks.Length ->
                            copied
                        | _ -> 0

                    try
                        // Ensure progress table exists.
                        do! async {
                            use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

                            use ddlCmd =
                                new NpgsqlCommand(MigrationSql.progressDdl target.ChunkOptions.ChunkTable, conn)

                            let! _ = ddlCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                            return ()
                        }

                        // 1. Copy catalog documents, version ledger, and narratives idempotently.
                        let mutable insDocs = 0
                        let mutable insVers = 0
                        let mutable insNars = 0

                        do! async {
                            use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                            use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                            for doc, hashes in snap.Documents do
                                let statusStr, statusDetail = encodeStatus doc.Status
                                let srcKind, provMod, provKey, srcMeta = encodeSource doc.Source

                                use cmd =
                                    new NpgsqlCommand(MigrationSql.insertDocument target.CatalogOptions, conn, tx)

                                add cmd "scope" scope
                                add cmd "doc_id" doc.Id
                                add cmd "current_version" (max 1 doc.Version)
                                add cmd "file_name" doc.FileName
                                add cmd "file_type" doc.FileType
                                add cmd "source_kind" srcKind
                                addTyped cmd "provenance_module" NpgsqlDbType.Text (optional provMod)
                                addTyped cmd "provenance_key" NpgsqlDbType.Text (optional provKey)
                                add cmd "tags" (Array.ofList doc.Tags)
                                add cmd "status" statusStr
                                addTyped cmd "status_detail" NpgsqlDbType.Text (optional statusDetail)
                                addTyped cmd "content_sha256" NpgsqlDbType.Text (optional doc.ContentHash)
                                add cmd "size_bytes" doc.SizeBytes
                                add cmd "chunk_count" doc.ChunkCount
                                add cmd "uploaded_by" doc.UploadedBy
                                add cmd "uploaded_at_ticks" doc.UploadedAt.UtcTicks
                                add cmd "source_metadata" srcMeta
                                add cmd "chunk_hashes" (Array.ofList hashes)
                                let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                insDocs <- insDocs + n

                            for v in snap.Versions do
                                use cmd =
                                    new NpgsqlCommand(MigrationSql.insertVersion target.CatalogOptions, conn, tx)

                                add cmd "scope" scope
                                add cmd "doc_id" v.DocumentId
                                add cmd "version" v.Version
                                add cmd "file_name" v.FileName
                                add cmd "file_type" v.FileType
                                add cmd "size_bytes" v.SizeBytes
                                addTyped cmd "content_sha256" NpgsqlDbType.Text (optional v.ContentHash)
                                addTyped cmd "raw_blob_path" NpgsqlDbType.Text (box v.OriginalBlobName)
                                add cmd "chunk_count" v.ChunkCount
                                add cmd "created_by" v.UploadedBy
                                add cmd "uploaded_at_ticks" v.UploadedAt.UtcTicks
                                add cmd "as_of_ticks" v.UploadedAt.UtcTicks

                                addTyped
                                    cmd
                                    "superseded_at_ticks"
                                    NpgsqlDbType.Bigint
                                    (optional (v.SupersededAt |> Option.map _.UtcTicks))

                                let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                insVers <- insVers + n

                            for nar in snap.Narratives do
                                let provMod = nar.Document.Provenance |> Option.map _.ModuleId
                                let provKey = nar.Document.Provenance |> Option.map _.SettingsKey
                                let citedFacts = NarrativeFacts.factRefs nar.Document |> Set.toArray
                                let docJson = JsonSerializer.Serialize(nar.Document, jsonOptions)

                                use cmd =
                                    new NpgsqlCommand(MigrationSql.insertNarrative target.NarrativeOptions, conn, tx)

                                add cmd "scope" scope
                                add cmd "narrative_id" nar.Id
                                add cmd "module_id" nar.ModuleId
                                addTyped cmd "page_route" NpgsqlDbType.Text (optional nar.PageRoute)
                                add cmd "title" nar.Title
                                addTyped cmd "subtitle" NpgsqlDbType.Text (optional nar.Subtitle)
                                add cmd "published_at_ticks" (nar.PublishedAt.ToUniversalTime().Ticks)
                                add cmd "tags" (Array.ofList nar.Tags)
                                addTyped cmd "provenance_module" NpgsqlDbType.Text (optional provMod)
                                addTyped cmd "provenance_key" NpgsqlDbType.Text (optional provKey)
                                add cmd "cited_fact_ids" citedFacts
                                add cmd "document_json" docJson
                                let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                insNars <- insNars + n

                            do! tx.CommitAsync() |> Async.AwaitTask
                        }

                        // 2. Drop HNSW ahead of bulk binary COPY when configured and chunks remain.
                        let remainingChunks = snap.Chunks |> List.skip resumedFrom

                        let dropAndRebuildHnsw =
                            options.BuildHnswAfterCopy
                            && not remainingChunks.IsEmpty
                            && target.ChunkOptions.SchemaMode = AutoMigrate

                        if dropAndRebuildHnsw then
                            use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                            use dropCmd = new NpgsqlCommand(Ddl.dropHnswIndex target.ChunkOptions, conn)
                            let! _ = dropCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                            ()

                        // 3. Stream remaining chunks in pages via raw binary COPY, checkpointing progress per page.
                        let mutable copiedTotal = resumedFrom
                        let mutable insChunks = 0
                        let mutable skippedChunks = 0
                        let mutable insCites = 0
                        let mutable pagesRun = 0
                        let mutable stoppedEarly = false

                        let pages = remainingChunks |> List.chunkBySize options.PageSize

                        for page in pages do
                            match options.MaxPagesPerRun with
                            | Some maxP when pagesRun >= maxP -> stoppedEarly <- true
                            | _ ->
                                use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                                use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                                use stageCmd =
                                    new NpgsqlCommand(MigrationSql.createStage target.ChunkOptions, conn, tx)

                                let! _ = stageCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                                do! async {
                                    use copy = conn.BeginRawBinaryCopy MigrationSql.CopyStage

                                    CopyStream.write
                                        copy
                                        (page |> List.mapi (stageChunkRow target.ChunkOptions.Storage))
                                }

                                use insCmd =
                                    new NpgsqlCommand(MigrationSql.insertStagedChunks target.ChunkOptions, conn, tx)

                                add insCmd "scope" vecScopeKey
                                let! written = insCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                insChunks <- insChunks + written
                                skippedChunks <- skippedChunks + (page.Length - written)

                                let pageEdges =
                                    page
                                    |> List.collect (fun c ->
                                        c.Row.Citations |> List.map (fun (k, r) -> c.ChunkId, k, r))

                                if not pageEdges.IsEmpty then
                                    use edgeCmd =
                                        new NpgsqlCommand(MigrationSql.insertCitation target.ChunkOptions, conn, tx)

                                    add edgeCmd "scope" vecScopeKey

                                    add
                                        edgeCmd
                                        "edge_chunks"
                                        (pageEdges |> List.map (fun (c, _, _) -> c) |> Array.ofList)

                                    add
                                        edgeCmd
                                        "edge_kinds"
                                        (pageEdges |> List.map (fun (_, k, _) -> k) |> Array.ofList)

                                    add edgeCmd "edge_ids" (pageEdges |> List.map (fun (_, _, r) -> r) |> Array.ofList)
                                    let! edgesWritten = edgeCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                    insCites <- insCites + edgesWritten

                                copiedTotal <- copiedTotal + page.Length
                                pagesRun <- pagesRun + 1

                                do!
                                    saveProgressOn
                                        conn
                                        tx
                                        target.ChunkOptions.ChunkTable
                                        scope
                                        options.SourceName
                                        digest
                                        snap
                                        copiedTotal
                                        "copying"
                                        None

                                do! tx.CommitAsync() |> Async.AwaitTask

                        // 4. Rebuild HNSW index after COPY (with optional session maintenance_work_mem).
                        if dropAndRebuildHnsw then
                            use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

                            match options.TargetMaintenanceWorkMemMb with
                            | Some mb ->
                                use setCmd = new NpgsqlCommand($"SET maintenance_work_mem = '{mb}MB'", conn)
                                let! _ = setCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                                ()
                            | None -> ()

                            use idxCmd = new NpgsqlCommand(Ddl.createHnswIndex target.ChunkOptions, conn)
                            idxCmd.CommandTimeout <- 0
                            let! _ = idxCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                            ()

                        let! hnswValid = checkHnswIndexValid target.DataSource target.ChunkOptions

                        if stoppedEarly && copiedTotal < snap.Chunks.Length then
                            let report = {
                                emptyReport
                                    scope
                                    (Interrupted(copiedTotal, snap.Chunks.Length))
                                    snap
                                    posture
                                    hnswValid
                                    resumedFrom
                                    [] with
                                    InsertedDocuments = insDocs
                                    InsertedVersions = insVers
                                    InsertedNarratives = insNars
                                    InsertedChunks = insChunks
                                    InsertedCitations = insCites
                                    SkippedChunks = skippedChunks
                            }

                            return! emitAudit events target options report
                        else
                            // 5. Differential verification across documents, versions, narratives, chunks, and citations.
                            let! diffs, tDocs, tVers, tNars, tChunks, tCites =
                                differentialCheck target scope vecScopeKey snap

                            let outcome, state, detail =
                                if diffs.IsEmpty then
                                    Verified, "verified", None
                                else
                                    let summary =
                                        diffs
                                        |> List.truncate 10
                                        |> List.map KnowledgeMigrationDifference.describe
                                        |> String.concat "; "

                                    VerificationFailed, "verification-failed", Some summary

                            do! async {
                                use! conn = target.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                                use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                                do!
                                    saveProgressOn
                                        conn
                                        tx
                                        target.ChunkOptions.ChunkTable
                                        scope
                                        options.SourceName
                                        digest
                                        snap
                                        copiedTotal
                                        state
                                        detail

                                do! tx.CommitAsync() |> Async.AwaitTask
                            }

                            let report = {
                                emptyReport scope outcome snap posture hnswValid resumedFrom diffs with
                                    TargetDocuments = tDocs
                                    TargetVersions = tVers
                                    TargetNarratives = tNars
                                    TargetChunks = tChunks
                                    TargetCitations = tCites
                                    InsertedDocuments = insDocs
                                    InsertedVersions = insVers
                                    InsertedNarratives = insNars
                                    InsertedChunks = insChunks
                                    InsertedCitations = insCites
                                    SkippedChunks = skippedChunks
                            }

                            return! emitAudit events target options report
                    with ex ->
                        let report =
                            emptyReport scope (CopyFailed ex.Message) snap posture initialHnswValid resumedFrom []

                        return! emitAudit events target options report
        }

    /// Migrate `scopes` resumably from `blobStorage` and optional legacy
    /// split-Postgres tables into `target`, verifying every scope and emitting
    /// one `KnowledgeStoreMigrated` audit event per migrated scope. Source data
    /// is never modified or deleted.
    let migrate
        (blobStorage: IBlobStorage)
        (target: KnowledgeStoreMigrationTarget)
        (events: IEventStore)
        (options: KnowledgeStoreMigrationOptions)
        (scopes: string list)
        : Async<KnowledgeStoreMigrationReport> =
        async {
            validateOptionsOrFail options
            let! currentMwm = readMaintenanceWorkMem target.DataSource
            let reports = ResizeArray<ScopeKnowledgeMigrationReport>(scopes.Length)

            for scope in scopes do
                let! r = migrateOneScope blobStorage target events options currentMwm scope
                reports.Add r

            return { Scopes = List.ofSeq reports }
        }

    /// Process exit code for an operator host: `0` when every scope verified
    /// (or would migrate cleanly), `1` otherwise.
    let exitCode (report: KnowledgeStoreMigrationReport) : int = if report.Passed then 0 else 1

    /// Render the multi-scope migration report for operator output.
    let render (report: KnowledgeStoreMigrationReport) : string =
        let sb = StringBuilder()

        for s in report.Scopes do
            let outcome =
                match s.Outcome with
                | Verified -> "verified"
                | AlreadyVerified -> "already verified"
                | VerificationFailed -> "VERIFICATION FAILED"
                | SourceRefused -> "SOURCE REFUSED"
                | CopyFailed err -> "COPY FAILED: " + err
                | Interrupted(copied, total) -> sprintf "INTERRUPTED (%d/%d chunks committed)" copied total
                | WouldMigrate -> "would migrate (dry run, nothing written)"

            let audit =
                match s.AuditId with
                | Some id -> sprintf ", audit record %O" id
                | None -> ""

            sb.AppendLine(
                sprintf
                    "%s: %s — %d documents (%d inserted), %d versions (%d inserted), %d narratives (%d inserted), %d chunks (%d inserted, %d skipped, resumed from %d), %d citations (%d inserted), hnsw valid=%b, %d differences%s"
                    s.Scope
                    outcome
                    s.SourceDocuments
                    s.InsertedDocuments
                    s.SourceVersions
                    s.InsertedVersions
                    s.SourceNarratives
                    s.InsertedNarratives
                    s.SourceChunks
                    s.InsertedChunks
                    s.SkippedChunks
                    s.ResumedFrom
                    s.SourceCitations
                    s.InsertedCitations
                    s.HnswIndexValid
                    s.Differences.Length
                    audit
            )
            |> ignore

            sb.AppendLine("  " + s.MaintenanceWorkMem.Guidance) |> ignore

            for d in s.Differences do
                sb.AppendLine("  " + KnowledgeMigrationDifference.describe d) |> ignore

        sb.ToString()

// ─── The migration as an operator task ───────────────────────────────

/// What `kb-migrate` does to each scope it is given.
[<RequireQualifiedAccess>]
type KbMigrateMode =
    /// Copy, rebuild HNSW post-COPY, verify, and audit.
    | Migrate
    /// Read source, inspect `maintenance_work_mem` posture, write nothing.
    | DryRun
    /// Compare existing target rows against source; write nothing.
    | Verify

/// Which scopes `kb-migrate` runs over.
[<RequireQualifiedAccess>]
type KbMigrateScopes =
    | Named of string list
    | All

/// A parsed `kb-migrate` invocation.
type KbMigrateRequest = {
    Mode: KbMigrateMode
    Scopes: KbMigrateScopes
    Options: KnowledgeStoreMigrationOptions
}

/// Resolved dependencies handed to `KbMigrateTask.runWith` from the
/// composition root's DI registration factory.
type KbMigrateDependencies = {
    BlobStorage: IBlobStorage option
    EventStore: IEventStore option
    Stack: PostgresKnowledgeStack option
    Catalog: PostgresKnowledgeCatalogStore option
    Narratives: PostgresNarrativeStore option
    ScopeEnumerator: IScopeEnumerator option
    TeamStore: TeamManagement.ITeamStore option
    DefaultOptions: KnowledgeStoreMigrationOptions option
}

/// The `kb-migrate` operator task invoked by `toolup kb migrate`.
module KbMigrateTask =

    /// The operator task name used by `--operator-task` and `toolup kb migrate`.
    [<Literal>]
    let Name = "kb-migrate"

    /// Usage string returned on malformed invocations.
    let usage =
        String.concat "\n" [
            "kb-migrate (--scope <id>... | --all-scopes) [--dry-run | --verify]"
            "           [--max-scope-chunks <n>] [--skip-legacy-tables] [--skip-narratives]"
            "           [--no-hnsw-rebuild] [--maintenance-work-mem-mb <n>]"
            "  --scope <id>                   A scope to migrate; repeatable."
            "  --all-scopes                   Every scope the composition enumerates."
            "  --dry-run                      Read source and report maintenance_work_mem posture; write nothing."
            "  --verify                       Compare target tables against source; write nothing."
            "  --max-scope-chunks <n>         Raise the per-scope chunk bound (default 300,000)."
            "  --skip-legacy-tables           Do not read split toolup_rag_chunks / toolup_rag_fulltext tables."
            "  --skip-narratives              Do not migrate blob narratives from PersistentNarrativeStore."
            "  --no-hnsw-rebuild              Keep existing HNSW index in place during COPY."
            "  --maintenance-work-mem-mb <n>  Set session maintenance_work_mem (in MB) before post-COPY HNSW build."
        ]

    /// Parse `kb-migrate` task arguments. Never accepts connection strings or
    /// credentials on CLI flags.
    let parse (args: string list) : Result<KbMigrateRequest, string> =
        let rec go (scopes: string list) (all: bool) (dry: bool) (verify: bool) options rest =
            match rest with
            | [] ->
                match List.rev scopes, all with
                | [], false -> Error "name a scope (--scope <id>) or pass --all-scopes"
                | _ :: _, true -> Error "--scope and --all-scopes are exclusive"
                | named, _ ->
                    if dry && verify then
                        Error "--dry-run and --verify are exclusive (--verify writes nothing already)"
                    else
                        let mode =
                            if dry then KbMigrateMode.DryRun
                            elif verify then KbMigrateMode.Verify
                            else KbMigrateMode.Migrate

                        match KnowledgeStoreMigrationOptions.validate options with
                        | [] ->
                            Ok {
                                Mode = mode
                                Scopes =
                                    if all then
                                        KbMigrateScopes.All
                                    else
                                        KbMigrateScopes.Named named
                                Options = options
                            }
                        | problems -> Error(String.concat " " problems)
            | "--scope" :: id :: tail when not (id.StartsWith "--") -> go (id :: scopes) all dry verify options tail
            | "--scope" :: _ -> Error "--scope needs a scope id"
            | "--all-scopes" :: tail -> go scopes true dry verify options tail
            | "--dry-run" :: tail -> go scopes all true verify options tail
            | "--verify" :: tail -> go scopes all dry true options tail
            | "--skip-legacy-tables" :: tail ->
                go
                    scopes
                    all
                    dry
                    verify
                    {
                        options with
                            LegacyVectorTable = None
                            LegacyFullTextTable = None
                    }
                    tail
            | "--skip-narratives" :: tail ->
                go
                    scopes
                    all
                    dry
                    verify
                    {
                        options with
                            IncludeNarratives = false
                    }
                    tail
            | "--no-hnsw-rebuild" :: tail ->
                go
                    scopes
                    all
                    dry
                    verify
                    {
                        options with
                            BuildHnswAfterCopy = false
                    }
                    tail
            | "--max-scope-chunks" :: n :: tail ->
                match Int32.TryParse n with
                | true, value -> go scopes all dry verify { options with MaxScopeChunks = value } tail
                | _ -> Error(sprintf "--max-scope-chunks needs a whole number (got '%s')" n)
            | [ "--max-scope-chunks" ] -> Error "--max-scope-chunks needs a whole number"
            | "--maintenance-work-mem-mb" :: n :: tail ->
                match Int32.TryParse n with
                | true, value ->
                    go
                        scopes
                        all
                        dry
                        verify
                        {
                            options with
                                TargetMaintenanceWorkMemMb = Some value
                        }
                        tail
                | _ -> Error(sprintf "--maintenance-work-mem-mb needs a whole number (got '%s')" n)
            | [ "--maintenance-work-mem-mb" ] -> Error "--maintenance-work-mem-mb needs a whole number"
            | unknown :: _ -> Error(sprintf "unknown argument '%s'" unknown)

        go [] false false false KnowledgeStoreMigrationOptions.defaults args

    /// Enumerate scopes from `deps` (`IScopeEnumerator`, else `ITeamStore`,
    /// else well-known platform/deployment containers).
    let listScopes (deps: KbMigrateDependencies) : Async<string list> =
        match deps.ScopeEnumerator, deps.TeamStore with
        | Some enumerator, _ -> enumerator.ListScopes()
        | None, Some teams -> (ScopeEnumeration.fromTeamStore teams).ListScopes()
        | None, None -> async { return ScopeEnumeration.wellKnownContainers }

    let private header (request: KbMigrateRequest) (scopes: string list) =
        let doing =
            match request.Mode with
            | KbMigrateMode.Migrate -> "migrating"
            | KbMigrateMode.DryRun -> "dry run — reading source and assessing maintenance_work_mem, writing nothing —"
            | KbMigrateMode.Verify -> "verifying, writing nothing —"

        sprintf "kb-migrate: %s %d scope(s)\n" doing scopes.Length

    /// Run `kb-migrate` with pre-resolved `deps`. Storage and PostgreSQL
    /// credentials come strictly from the composed dependencies — never from
    /// CLI flags.
    let runWith (deps: KbMigrateDependencies) (args: string list) : Async<string * int> = async {
        match parse args with
        | Error problem -> return sprintf "kb-migrate: %s\n%s\n" problem usage, 2
        | Ok request ->
            let effectiveOpts =
                match deps.DefaultOptions with
                | Some baseOpts -> {
                    baseOpts with
                        MaxScopeChunks =
                            if
                                request.Options.MaxScopeChunks
                                <> KnowledgeStoreMigrationOptions.defaults.MaxScopeChunks
                            then
                                request.Options.MaxScopeChunks
                            else
                                baseOpts.MaxScopeChunks
                        LegacyVectorTable =
                            if request.Options.LegacyVectorTable.IsNone then
                                None
                            else
                                baseOpts.LegacyVectorTable
                        LegacyFullTextTable =
                            if request.Options.LegacyFullTextTable.IsNone then
                                None
                            else
                                baseOpts.LegacyFullTextTable
                        IncludeNarratives = request.Options.IncludeNarratives && baseOpts.IncludeNarratives
                        BuildHnswAfterCopy = request.Options.BuildHnswAfterCopy && baseOpts.BuildHnswAfterCopy
                        TargetMaintenanceWorkMemMb =
                            request.Options.TargetMaintenanceWorkMemMb
                            |> Option.orElse baseOpts.TargetMaintenanceWorkMemMb
                  }
                | None -> request.Options

            match deps.Stack, deps.BlobStorage, deps.EventStore with
            | None, _, _ ->
                return
                    "kb-migrate: no PostgresKnowledgeStack is composed in this root. Compose KnowledgeStoresCompose.withPostgresKnowledgeStackServices (alongside withPostgresKnowledgeStores, withPostgresKnowledgeCatalog, withPostgresNarrativeStore, and KnowledgeStoreMigrationCompose.withKbMigrateTask) in your composition root, then run again.\n",
                    2
            | _, None, _ ->
                return "kb-migrate: no IBlobStorage is composed in this root; cannot read source KB blobs.\n", 2
            | _, _, None -> return "kb-migrate: no IEventStore is composed in this root; cannot emit audit record.\n", 2
            | Some pgStack, Some blobStorage, Some events ->
                let target =
                    KnowledgeStoreMigrationTarget.ofStack pgStack deps.Catalog deps.Narratives

                let! scopes =
                    match request.Scopes with
                    | KbMigrateScopes.Named named -> async { return named }
                    | KbMigrateScopes.All -> listScopes deps

                let head = header request scopes

                let! report =
                    match request.Mode with
                    | KbMigrateMode.DryRun -> KnowledgeStoreMigration.preview blobStorage target effectiveOpts scopes
                    | KbMigrateMode.Verify -> KnowledgeStoreMigration.verify blobStorage target effectiveOpts scopes
                    | KbMigrateMode.Migrate ->
                        KnowledgeStoreMigration.migrate blobStorage target events effectiveOpts scopes

                return head + KnowledgeStoreMigration.render report, KnowledgeStoreMigration.exitCode report
    }

/// Composition for the `kb-migrate` operator task.
module KnowledgeStoreMigrationCompose =

    /// Contribute the `kb-migrate` operator task so `toolup kb migrate`
    /// (`--operator-task kb-migrate`) can run against this composition without
    /// binding a listener. Dependencies are resolved once inside the DI
    /// singleton factory when the task is activated.
    let withKbMigrateTask (app: ServerApp) : ServerApp =
        let register (services: IServiceCollection) =
            services.AddSingleton<StartupModes.OperatorTask>(fun (sp: IServiceProvider) ->
                let catalog =
                    match sp.GetService(typeof<PostgresKnowledgeCatalogStore>) with
                    | :? PostgresKnowledgeCatalogStore as pg -> Some pg
                    | _ ->
                        match sp.GetService(typeof<IKnowledgeCatalogStore>) with
                        | :? PostgresKnowledgeCatalogStore as pg -> Some pg
                        | _ -> None

                let narratives =
                    match sp.GetService(typeof<PostgresNarrativeStore>) with
                    | :? PostgresNarrativeStore as pg -> Some pg
                    | _ ->
                        match sp.GetService(typeof<INarrativeStore>) with
                        | :? PostgresNarrativeStore as pg -> Some pg
                        | _ -> None

                let deps: KbMigrateDependencies = {
                    BlobStorage =
                        match sp.GetService(typeof<IBlobStorage>) with
                        | :? IBlobStorage as s -> Some s
                        | _ -> None
                    EventStore =
                        match sp.GetService(typeof<IEventStore>) with
                        | :? IEventStore as s -> Some s
                        | _ -> None
                    Stack =
                        match sp.GetService(typeof<PostgresKnowledgeStack>) with
                        | :? PostgresKnowledgeStack as s -> Some s
                        | _ -> None
                    Catalog = catalog
                    Narratives = narratives
                    ScopeEnumerator =
                        match sp.GetService(typeof<IScopeEnumerator>) with
                        | :? IScopeEnumerator as s -> Some s
                        | _ -> None
                    TeamStore =
                        match sp.GetService(typeof<TeamManagement.ITeamStore>) with
                        | :? TeamManagement.ITeamStore as s -> Some s
                        | _ -> None
                    DefaultOptions =
                        match sp.GetService(typeof<KnowledgeStoreMigrationOptions>) with
                        | :? KnowledgeStoreMigrationOptions as s -> Some s
                        | _ -> None
                }

                StartupModes.OperatorTask(
                    KbMigrateTask.Name,
                    "migrate blob KB catalog/narratives and split-Postgres RAG chunks into ToolUp.KnowledgeStores.Postgres",
                    fun _ args -> KbMigrateTask.runWith deps args
                ))

        app
        |> ServerApp.addContribution (
            Contribution.service (ComponentId.forCompanionSlot "ToolUp.KnowledgeStores.Postgres") register
        )