// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// PostgreSQL-backed `IKnowledgeCatalogStore` over `toolup_kb_document` and
/// `toolup_kb_document_version`.
///
/// Replaces whole-blob `knowledge/index.json` read-modify-write and per-document
/// `versions.json` / `chunk-hashes.json` sidecars with row-level indexed SQL,
/// partial-unique provenance deduplication, optimistic concurrency, and
/// bitemporal version-ledger columns (`as_of_ticks`, `valid_from_ticks`,
/// `valid_to_ticks`, `superseded_at_ticks`). Raw uploaded binary originals stay
/// in `IBlobStorage`.
module ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeCatalogStore

open System
open System.Text.Json
open Npgsql
open NpgsqlTypes
open SharedTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Narrative
open ToolUp.Remoting.Json.SystemTextJson
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

/// SQL statements generated from `PostgresKnowledgeCatalogOptions`.
[<RequireQualifiedAccess>]
module Sql =

    let internal selectDocumentColumns =
        "doc_id, current_version, file_name, file_type, source_kind, provenance_module, provenance_key, tags, status, status_detail, content_sha256, size_bytes, chunk_count, uploaded_by, uploaded_at_ticks, source_metadata"

    /// List all live documents in a scope.
    let listDocuments (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT {selectDocumentColumns} FROM {o.DocumentTable} WHERE scope = @scope AND deleted_at IS NULL ORDER BY uploaded_at_ticks ASC, doc_id ASC"

    /// Look up one live document by id.
    let tryGetDocument (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT {selectDocumentColumns} FROM {o.DocumentTable} WHERE scope = @scope AND doc_id = @doc_id AND deleted_at IS NULL"

    /// Look up one live document by provenance key.
    let findByProvenance (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT {selectDocumentColumns} FROM {o.DocumentTable} WHERE scope = @scope AND provenance_module = @provenance_module AND provenance_key = @provenance_key AND deleted_at IS NULL"

    /// Look up a live non-Failed document by content hash.
    let findByContentHash (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT {selectDocumentColumns} FROM {o.DocumentTable} WHERE scope = @scope AND content_sha256 = @content_sha256 AND status <> 'failed' AND deleted_at IS NULL ORDER BY uploaded_at_ticks ASC, doc_id ASC LIMIT 1"

    /// Look up a live UploadedFile document by filename (skipping Failed and UploadRejected).
    let findByFileName (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT {selectDocumentColumns} FROM {o.DocumentTable} WHERE scope = @scope AND file_name = @file_name AND source_kind = 'upload' AND status NOT IN ('failed', 'upload_rejected') AND deleted_at IS NULL ORDER BY uploaded_at_ticks ASC, doc_id ASC LIMIT 1"

    /// Upsert a document head while preserving any previously saved `chunk_hashes`.
    let upsertDocument (o: PostgresKnowledgeCatalogOptions) =
        $"""INSERT INTO {o.DocumentTable} (
    scope, doc_id, current_version, file_name, file_type, source_kind,
    provenance_module, provenance_key, tags, status, status_detail,
    content_sha256, size_bytes, chunk_count, uploaded_by, uploaded_at_ticks,
    valid_from_ticks, valid_to_ticks, source_metadata, deleted_at
) VALUES (
    @scope, @doc_id, @current_version, @file_name, @file_type, @source_kind,
    @provenance_module, @provenance_key, @tags, @status, @status_detail,
    @content_sha256, @size_bytes, @chunk_count, @uploaded_by, @uploaded_at_ticks,
    @valid_from_ticks, @valid_to_ticks, @source_metadata::jsonb, NULL
)
ON CONFLICT (scope, doc_id) DO UPDATE SET
    current_version = EXCLUDED.current_version,
    file_name = EXCLUDED.file_name,
    file_type = EXCLUDED.file_type,
    source_kind = EXCLUDED.source_kind,
    provenance_module = EXCLUDED.provenance_module,
    provenance_key = EXCLUDED.provenance_key,
    tags = EXCLUDED.tags,
    status = EXCLUDED.status,
    status_detail = EXCLUDED.status_detail,
    content_sha256 = EXCLUDED.content_sha256,
    size_bytes = EXCLUDED.size_bytes,
    chunk_count = EXCLUDED.chunk_count,
    uploaded_by = EXCLUDED.uploaded_by,
    uploaded_at_ticks = EXCLUDED.uploaded_at_ticks,
    valid_from_ticks = EXCLUDED.valid_from_ticks,
    valid_to_ticks = EXCLUDED.valid_to_ticks,
    source_metadata = EXCLUDED.source_metadata,
    deleted_at = NULL"""

    /// Insert a provenance-keyed document head without aborting the transaction
    /// if a concurrent writer inserted the same `(scope, provenance_module, provenance_key)`.
    let insertProvenanceIgnoreConflict (o: PostgresKnowledgeCatalogOptions) =
        $"""INSERT INTO {o.DocumentTable} (
    scope, doc_id, current_version, file_name, file_type, source_kind,
    provenance_module, provenance_key, tags, status, status_detail,
    content_sha256, size_bytes, chunk_count, uploaded_by, uploaded_at_ticks,
    valid_from_ticks, valid_to_ticks, source_metadata, deleted_at
) VALUES (
    @scope, @doc_id, @current_version, @file_name, @file_type, @source_kind,
    @provenance_module, @provenance_key, @tags, @status, @status_detail,
    @content_sha256, @size_bytes, @chunk_count, @uploaded_by, @uploaded_at_ticks,
    @valid_from_ticks, @valid_to_ticks, @source_metadata::jsonb, NULL
)
ON CONFLICT (scope, provenance_module, provenance_key)
    WHERE provenance_module IS NOT NULL AND deleted_at IS NULL
DO NOTHING
RETURNING doc_id"""

    /// Compare-and-swap update of a live document head guarded by `current_version = @expected_version`.
    let compareAndSwapDocument (o: PostgresKnowledgeCatalogOptions) =
        $"""UPDATE {o.DocumentTable}
SET current_version = @current_version,
    file_name = @file_name,
    file_type = @file_type,
    source_kind = @source_kind,
    provenance_module = @provenance_module,
    provenance_key = @provenance_key,
    tags = @tags,
    status = @status,
    status_detail = @status_detail,
    content_sha256 = @content_sha256,
    size_bytes = @size_bytes,
    chunk_count = @chunk_count,
    uploaded_by = @uploaded_by,
    uploaded_at_ticks = @uploaded_at_ticks,
    valid_from_ticks = @valid_from_ticks,
    valid_to_ticks = @valid_to_ticks,
    source_metadata = @source_metadata::jsonb
WHERE scope = @scope
  AND doc_id = @doc_id
  AND current_version = @expected_version
  AND deleted_at IS NULL
RETURNING {selectDocumentColumns}"""

    /// Status and optional chunk-count transition with optional optimistic version check.
    let transitionStatus (o: PostgresKnowledgeCatalogOptions) =
        $"""UPDATE {o.DocumentTable}
SET status = @status,
    status_detail = @status_detail,
    chunk_count = COALESCE(@chunk_count, chunk_count)
WHERE scope = @scope
  AND doc_id = @doc_id
  AND deleted_at IS NULL
  AND (@expected_version IS NULL OR current_version = @expected_version)
RETURNING {selectDocumentColumns}"""

    /// Tags update with optional optimistic version check.
    let updateTags (o: PostgresKnowledgeCatalogOptions) =
        $"""UPDATE {o.DocumentTable}
SET tags = @tags
WHERE scope = @scope
  AND doc_id = @doc_id
  AND deleted_at IS NULL
  AND (@expected_version IS NULL OR current_version = @expected_version)
RETURNING {selectDocumentColumns}"""

    /// Read current live version to distinguish `NotFound` from `Conflict`.
    let currentVersion (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT current_version FROM {o.DocumentTable} WHERE scope = @scope AND doc_id = @doc_id AND deleted_at IS NULL"

    /// Idempotent append into the bitemporal version ledger.
    let appendVersion (o: PostgresKnowledgeCatalogOptions) =
        $"""INSERT INTO {o.VersionTable} (
    scope, doc_id, version, file_name, file_type, size_bytes, content_sha256,
    raw_blob_path, chunk_count, created_by, uploaded_at_ticks, as_of_ticks,
    valid_from_ticks, valid_to_ticks, superseded_at_ticks
) VALUES (
    @scope, @doc_id, @version, @file_name, @file_type, @size_bytes, @content_sha256,
    @raw_blob_path, @chunk_count, @created_by, @uploaded_at_ticks, @as_of_ticks,
    @valid_from_ticks, @valid_to_ticks, @superseded_at_ticks
)
ON CONFLICT (scope, doc_id, version) DO UPDATE SET
    file_name = EXCLUDED.file_name,
    file_type = EXCLUDED.file_type,
    size_bytes = EXCLUDED.size_bytes,
    content_sha256 = EXCLUDED.content_sha256,
    raw_blob_path = EXCLUDED.raw_blob_path,
    chunk_count = EXCLUDED.chunk_count,
    created_by = EXCLUDED.created_by,
    uploaded_at_ticks = EXCLUDED.uploaded_at_ticks,
    as_of_ticks = EXCLUDED.as_of_ticks,
    valid_from_ticks = EXCLUDED.valid_from_ticks,
    valid_to_ticks = EXCLUDED.valid_to_ticks,
    superseded_at_ticks = EXCLUDED.superseded_at_ticks"""

    /// List immutable version ledger entries for one document, ascending by version.
    let listVersions (o: PostgresKnowledgeCatalogOptions) =
        $"""SELECT doc_id, version, file_name, file_type, size_bytes, chunk_count, content_sha256, uploaded_at_ticks, created_by, raw_blob_path, superseded_at_ticks
FROM {o.VersionTable}
WHERE scope = @scope AND doc_id = @doc_id
ORDER BY version ASC"""

    /// List immutable version ledger entries with full bitemporal window columns, ascending by version.
    let listTemporalVersions (o: PostgresKnowledgeCatalogOptions) =
        $"""SELECT doc_id, version, file_name, file_type, size_bytes, chunk_count, content_sha256, uploaded_at_ticks, created_by, raw_blob_path, as_of_ticks, valid_from_ticks, valid_to_ticks, superseded_at_ticks
FROM {o.VersionTable}
WHERE scope = @scope AND doc_id = @doc_id
ORDER BY version ASC"""

    /// Read differential chunk SHA-256 hashes for one document.
    let getChunkHashes (o: PostgresKnowledgeCatalogOptions) =
        $"SELECT chunk_hashes FROM {o.DocumentTable} WHERE scope = @scope AND doc_id = @doc_id"

    /// Replace differential chunk SHA-256 hashes for one document.
    let saveChunkHashes (o: PostgresKnowledgeCatalogOptions) =
        $"UPDATE {o.DocumentTable} SET chunk_hashes = @chunk_hashes WHERE scope = @scope AND doc_id = @doc_id"

    /// Soft-delete live documents in `scope` at `@deleted_at`.
    let softDeleteDocuments (o: PostgresKnowledgeCatalogOptions) =
        $"UPDATE {o.DocumentTable} SET deleted_at = @deleted_at WHERE scope = @scope AND doc_id = ANY(@doc_ids) AND deleted_at IS NULL"

    /// Hard-delete document heads (live or tombstoned) for named ids.
    let purgeDocuments (o: PostgresKnowledgeCatalogOptions) =
        $"DELETE FROM {o.DocumentTable} WHERE scope = @scope AND doc_id = ANY(@doc_ids)"

    /// Hard-delete version ledger entries for named ids.
    let purgeDocumentVersions (o: PostgresKnowledgeCatalogOptions) =
        $"DELETE FROM {o.VersionTable} WHERE scope = @scope AND doc_id = ANY(@doc_ids)"

    /// Atomically purge soft-deleted documents older than `@cutoff` and their versions.
    let purgeSoftDeletedBefore (o: PostgresKnowledgeCatalogOptions) =
        $"""WITH purged AS (
    DELETE FROM {o.DocumentTable}
    WHERE scope = @scope AND deleted_at IS NOT NULL AND deleted_at < @cutoff
    RETURNING doc_id
),
purged_versions AS (
    DELETE FROM {o.VersionTable}
    WHERE scope = @scope AND doc_id IN (SELECT doc_id FROM purged)
)
SELECT doc_id FROM purged ORDER BY doc_id ASC"""

    /// Hard-delete every version ledger entry in `scope`.
    let eraseScopeVersions (o: PostgresKnowledgeCatalogOptions) =
        $"DELETE FROM {o.VersionTable} WHERE scope = @scope"

    /// Hard-delete every document head (live and soft-deleted) in `scope`.
    let eraseScopeDocuments (o: PostgresKnowledgeCatalogOptions) =
        $"DELETE FROM {o.DocumentTable} WHERE scope = @scope"

// ─── Wire codecs for Status and Source ───────────────────────────────

let private encodeStatus (status: IngestionStatus) : string * string option =
    match status with
    | Queued -> "queued", None
    | ExtractingText -> "extracting_text", None
    | Embedding(processed, total) -> "indexing", Some(sprintf "%d/%d" processed total)
    | Complete n -> "complete", Some(string n)
    | Failed reason -> "failed", Some reason
    | UploadRejected reason -> "upload_rejected", Some reason
    | UnsupportedFormat detail -> "unsupported_format", Some detail
    | OcrUnavailable detail -> "ocr_unavailable", Some detail

let private decodeStatus (status: string) (detail: string option) (chunkCount: int) : IngestionStatus =
    match status with
    | "queued" -> Queued
    | "extracting_text" -> ExtractingText
    | "indexing" ->
        match detail with
        | Some s ->
            match s.Split '/' with
            | [| p; t |] ->
                match Int32.TryParse p, Int32.TryParse t with
                | (true, pv), (true, tv) -> Embedding(pv, tv)
                | _ -> Embedding(0, chunkCount)
            | _ -> Embedding(0, chunkCount)
        | None -> Embedding(0, chunkCount)
    | "complete" ->
        let n =
            detail
            |> Option.bind (fun s ->
                match Int32.TryParse s with
                | true, v -> Some v
                | _ -> None)
            |> Option.defaultValue chunkCount

        Complete n
    | "failed" -> Failed(Option.defaultValue "" detail)
    | "upload_rejected" -> UploadRejected(Option.defaultValue "" detail)
    | "unsupported_format" -> UnsupportedFormat(Option.defaultValue "" detail)
    | "ocr_unavailable" -> OcrUnavailable(Option.defaultValue "" detail)
    | other -> Failed(sprintf "unknown persisted status '%s'" other)

let private encodeSource (source: KnowledgeSource) : string * string option * string option * string =
    match source with
    | UploadedFile -> "upload", None, None, "{}"
    | FromNarrative n ->
        "narrative", Some n.ModuleId, Some n.SettingsKey, JsonSerializer.Serialize(source, PlatformJson.options)
    | Note _ -> "note", None, None, JsonSerializer.Serialize(source, PlatformJson.options)

let private decodeSource (sourceKind: string) (sourceMetadataJson: string) : KnowledgeSource =
    match sourceKind with
    | "upload" -> UploadedFile
    | _ -> JsonSerializer.Deserialize<KnowledgeSource>(sourceMetadataJson, PlatformJson.options)

/// PostgreSQL-backed `IKnowledgeCatalogStore`. Holds no per-scope mutable state
/// and is safe across concurrent tasks and multiple replicas.
type PostgresKnowledgeCatalogStore
    internal (dataSource: NpgsqlDataSource, options: PostgresKnowledgeCatalogOptions, ownsDataSource: bool) as this =

    let add (cmd: NpgsqlCommand) (name: string) (value: obj) =
        cmd.Parameters.AddWithValue(name, value) |> ignore

    let addTyped (cmd: NpgsqlCommand) (name: string) (dbType: NpgsqlDbType) (value: obj) =
        let p = cmd.Parameters.Add(name, dbType)
        p.Value <- value

    let optional (v: 'a option) : obj =
        match v with
        | Some x -> box x
        | None -> box DBNull.Value

    let command (conn: NpgsqlConnection) (tx: NpgsqlTransaction) (sql: string) =
        let cmd = new NpgsqlCommand(sql, conn, tx)

        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let inTransaction (body: NpgsqlConnection -> NpgsqlTransaction -> Async<'a>) = async {
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask
        let! result = body conn tx
        do! tx.CommitAsync() |> Async.AwaitTask
        return result
    }

    let readDocument (reader: Data.Common.DbDataReader) : KnowledgeDocument =
        let docId = reader.GetString 0
        let version = max 1 (reader.GetInt32 1)
        let fileName = reader.GetString 2
        let fileType = reader.GetString 3
        let sourceKind = reader.GetString 4
        let tags = reader.GetFieldValue<string array> 7 |> Array.toList
        let statusStr = reader.GetString 8
        let statusDetail = if reader.IsDBNull 9 then None else Some(reader.GetString 9)

        let contentHash =
            if reader.IsDBNull 10 then
                None
            else
                Some(reader.GetString 10)

        let sizeBytes = reader.GetInt64 11
        let chunkCount = reader.GetInt32 12
        let uploadedBy = reader.GetString 13
        let uploadedAtTicks = reader.GetInt64 14
        let sourceMetaJson = reader.GetString 15

        {
            Id = docId
            FileName = fileName
            FileType = fileType
            UploadedAt = DateTimeOffset(uploadedAtTicks, TimeSpan.Zero)
            UploadedBy = uploadedBy
            Status = decodeStatus statusStr statusDetail chunkCount
            SizeBytes = sizeBytes
            ChunkCount = chunkCount
            Source = decodeSource sourceKind sourceMetaJson
            ContentHash = contentHash
            Version = version
            Tags = tags
        }

    let readAll (cmd: NpgsqlCommand) (read: Data.Common.DbDataReader -> 'a) = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<'a>()
        let mutable go = true

        while go do
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then rows.Add(read reader) else go <- false

        return List.ofSeq rows
    }

    let readOne (cmd: NpgsqlCommand) (read: Data.Common.DbDataReader -> 'a) = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let! more = reader.ReadAsync() |> Async.AwaitTask
        return if more then Some(read reader) else None
    }

    let bindDocument
        (cmd: NpgsqlCommand)
        (scope: string)
        (doc: KnowledgeDocument)
        (provOverride: (string * string) option)
        =
        let sourceKind, provMod, provKey, sourceMeta = encodeSource doc.Source

        let finalProvMod, finalProvKey =
            match provOverride with
            | Some(m, k) -> Some m, Some k
            | None -> provMod, provKey

        let validFromTicks, validToTicks =
            match doc.Source with
            | FromNarrative n ->
                let vf, vt =
                    NarrativeFacts.NarrativeTemporal.tryValidPeriod {
                        ModuleId = n.ModuleId
                        PageRoute = n.PageRoute
                        GeneratedAt = n.GeneratedAt
                        SettingsKey = n.SettingsKey
                        SettingsDisplay = n.SettingsDisplay
                    }

                vf |> Option.map (fun d -> d.ToUniversalTime().Ticks),
                vt |> Option.map (fun d -> d.ToUniversalTime().Ticks)
            | _ -> None, None

        let statusStr, statusDetail = encodeStatus doc.Status
        add cmd "scope" scope
        add cmd "doc_id" doc.Id
        add cmd "current_version" (max 1 doc.Version)
        add cmd "file_name" doc.FileName
        add cmd "file_type" doc.FileType
        add cmd "source_kind" sourceKind
        addTyped cmd "provenance_module" NpgsqlDbType.Text (optional finalProvMod)
        addTyped cmd "provenance_key" NpgsqlDbType.Text (optional finalProvKey)
        add cmd "tags" (Array.ofList doc.Tags)
        add cmd "status" statusStr
        addTyped cmd "status_detail" NpgsqlDbType.Text (optional statusDetail)
        addTyped cmd "content_sha256" NpgsqlDbType.Text (optional doc.ContentHash)
        add cmd "size_bytes" doc.SizeBytes
        add cmd "chunk_count" doc.ChunkCount
        add cmd "uploaded_by" doc.UploadedBy
        add cmd "uploaded_at_ticks" doc.UploadedAt.UtcTicks
        addTyped cmd "valid_from_ticks" NpgsqlDbType.Bigint (optional validFromTicks)
        addTyped cmd "valid_to_ticks" NpgsqlDbType.Bigint (optional validToTicks)
        add cmd "source_metadata" sourceMeta

    let checkVersionOrNotFound
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: string)
        (docId: string)
        (expectedVersion: int)
        =
        async {
            use cmd = command conn tx (Sql.currentVersion options)
            add cmd "scope" scope
            add cmd "doc_id" docId
            let! current = readOne cmd (fun r -> r.GetInt32 0)

            match current with
            | None -> return NotFound
            | Some v -> return Conflict(sprintf "expected version %d, found %d" expectedVersion v)
        }

    let upsertByProvenanceInTx
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: string)
        (provenanceModule: string)
        (provenanceKey: string)
        (document: KnowledgeDocument)
        (overwrite: bool)
        : Async<ProvenanceUpsertOutcome> =
        async {
            let findExisting () = async {
                use findCmd = command conn tx (Sql.findByProvenance options + " FOR UPDATE")
                add findCmd "scope" scope
                add findCmd "provenance_module" provenanceModule
                add findCmd "provenance_key" provenanceKey
                return! readOne findCmd readDocument
            }

            let! existing = findExisting ()

            match existing with
            | Some current when not overwrite -> return ProvenanceConflict current
            | Some current ->
                if current.Id <> document.Id then
                    use delCmd =
                        command conn tx $"DELETE FROM {options.DocumentTable} WHERE scope = @scope AND doc_id = @doc_id"

                    add delCmd "scope" scope
                    add delCmd "doc_id" current.Id
                    let! _ = delCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                    ()

                use upsertCmd = command conn tx (Sql.upsertDocument options)
                bindDocument upsertCmd scope document (Some(provenanceModule, provenanceKey))
                let! _ = upsertCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                return Upserted document
            | None ->
                use insertCmd = command conn tx (Sql.insertProvenanceIgnoreConflict options)
                bindDocument insertCmd scope document (Some(provenanceModule, provenanceKey))
                let! insertedId = readOne insertCmd (fun r -> r.GetString 0)

                match insertedId with
                | Some _ -> return Upserted document
                | None ->
                    // Another concurrent writer inserted the same provenance key first.
                    let! winner = findExisting ()

                    match winner with
                    | Some current when not overwrite -> return ProvenanceConflict current
                    | Some current ->
                        if current.Id <> document.Id then
                            use delCmd =
                                command
                                    conn
                                    tx
                                    $"DELETE FROM {options.DocumentTable} WHERE scope = @scope AND doc_id = @doc_id"

                            add delCmd "scope" scope
                            add delCmd "doc_id" current.Id
                            let! _ = delCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                            ()

                        use upsertCmd = command conn tx (Sql.upsertDocument options)
                        bindDocument upsertCmd scope document (Some(provenanceModule, provenanceKey))
                        let! _ = upsertCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                        return Upserted document
                    | None ->
                        // The concurrent writer rolled back or deleted; retry plain upsert.
                        use upsertCmd = command conn tx (Sql.upsertDocument options)
                        bindDocument upsertCmd scope document (Some(provenanceModule, provenanceKey))
                        let! _ = upsertCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                        return Upserted document
        }

    let appendVersionInTx
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: string)
        (version: KnowledgeDocumentVersion)
        (temporal: CatalogTemporalWindow option)
        : Async<NarrativeFacts.BitemporalVersionWindow> =
        async {
            let asOfTicks =
                temporal
                |> Option.map (fun t -> t.AsOf.UtcTicks)
                |> Option.defaultValue version.UploadedAt.UtcTicks

            let validFromTicks = temporal |> Option.bind _.ValidFrom |> Option.map _.UtcTicks
            let validToTicks = temporal |> Option.bind _.ValidTo |> Option.map _.UtcTicks

            let supersededAtTicks =
                temporal
                |> Option.bind _.SupersededAt
                |> Option.orElse version.SupersededAt
                |> Option.map _.UtcTicks

            use cmd = command conn tx (Sql.appendVersion options)
            add cmd "scope" scope
            add cmd "doc_id" version.DocumentId
            add cmd "version" version.Version
            add cmd "file_name" version.FileName
            add cmd "file_type" version.FileType
            add cmd "size_bytes" version.SizeBytes
            addTyped cmd "content_sha256" NpgsqlDbType.Text (optional version.ContentHash)
            addTyped cmd "raw_blob_path" NpgsqlDbType.Text (box version.OriginalBlobName)
            add cmd "chunk_count" version.ChunkCount
            add cmd "created_by" version.UploadedBy
            add cmd "uploaded_at_ticks" version.UploadedAt.UtcTicks
            add cmd "as_of_ticks" asOfTicks
            addTyped cmd "valid_from_ticks" NpgsqlDbType.Bigint (optional validFromTicks)
            addTyped cmd "valid_to_ticks" NpgsqlDbType.Bigint (optional validToTicks)
            addTyped cmd "superseded_at_ticks" NpgsqlDbType.Bigint (optional supersededAtTicks)
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            BitemporalVersionRegistry.evictDocument scope version.DocumentId

            return {
                NarrativeFacts.BitemporalVersionWindow.Version = version.Version
                AsOfTicks = asOfTicks
                ValidFromTicks = validFromTicks
                ValidToTicks = validToTicks
                SupersededAtTicks = supersededAtTicks
            }
        }

    let saveChunkHashesInTx
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: string)
        (docId: string)
        (hashes: string list)
        : Async<unit> =
        async {
            use cmd = command conn tx (Sql.saveChunkHashes options)
            add cmd "scope" scope
            add cmd "doc_id" docId
            add cmd "chunk_hashes" (Array.ofList hashes)
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

    let listTemporalVersions (scope: string) (docId: string) : Async<TemporalDocumentVersion list> =
        inTransaction (fun conn tx -> async {
            use cmd = command conn tx (Sql.listTemporalVersions options)
            add cmd "scope" scope
            add cmd "doc_id" docId

            return!
                readAll cmd (fun r ->
                    let contentHash = if r.IsDBNull 6 then None else Some(r.GetString 6)
                    let rawBlob = if r.IsDBNull 9 then "" else r.GetString 9
                    let asOf = DateTimeOffset(r.GetInt64 10, TimeSpan.Zero)

                    let validFrom =
                        if r.IsDBNull 11 then
                            None
                        else
                            Some(DateTimeOffset(r.GetInt64 11, TimeSpan.Zero))

                    let validTo =
                        if r.IsDBNull 12 then
                            None
                        else
                            Some(DateTimeOffset(r.GetInt64 12, TimeSpan.Zero))

                    let supersededAt =
                        if r.IsDBNull 13 then
                            None
                        else
                            Some(DateTimeOffset(r.GetInt64 13, TimeSpan.Zero))

                    {
                        Version = {
                            DocumentId = r.GetString 0
                            Version = r.GetInt32 1
                            FileName = r.GetString 2
                            FileType = r.GetString 3
                            SizeBytes = r.GetInt64 4
                            ChunkCount = r.GetInt32 5
                            ContentHash = contentHash
                            UploadedAt = DateTimeOffset(r.GetInt64 7, TimeSpan.Zero)
                            UploadedBy = r.GetString 8
                            OriginalBlobName = rawBlob
                            SupersededAt = supersededAt
                        }
                        Temporal = {
                            AsOf = asOf
                            ValidFrom = validFrom
                            ValidTo = validTo
                            SupersededAt = supersededAt
                        }
                    })
        })

    do KnowledgeCatalogTemporal.register (this :> IKnowledgeCatalogStore) listTemporalVersions

    /// Return all recorded version ledger entries for `(scope, docId)` paired
    /// with their bitemporal `AsOf` / `ValidFrom` / `ValidTo` / `SupersededAt` windows.
    member _.ListTemporalVersions(scope: string, docId: string) : Async<TemporalDocumentVersion list> =
        listTemporalVersions scope docId

    /// The options this store was built with.
    member _.Options = options

    /// A cheap reachability round-trip against the document catalog table.
    member _.Probe() : Async<unit> = async {
        use cmd = dataSource.CreateCommand($"SELECT 1 FROM {options.DocumentTable} LIMIT 1")
        let! _ = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return ()
    }

    member internal _.UpsertByProvenanceInTransaction
        (
            conn: NpgsqlConnection,
            tx: NpgsqlTransaction,
            scope: string,
            provenanceModule: string,
            provenanceKey: string,
            document: KnowledgeDocument,
            overwrite: bool
        ) : Async<ProvenanceUpsertOutcome> =
        upsertByProvenanceInTx conn tx scope provenanceModule provenanceKey document overwrite

    member internal _.AppendVersionInTransaction
        (
            conn: NpgsqlConnection,
            tx: NpgsqlTransaction,
            scope: string,
            version: KnowledgeDocumentVersion,
            temporal: CatalogTemporalWindow option
        ) : Async<unit> =
        async {
            let! _ = appendVersionInTx conn tx scope version temporal
            return ()
        }

    member internal _.SaveChunkHashesInTransaction
        (conn: NpgsqlConnection, tx: NpgsqlTransaction, scope: string, docId: string, hashes: string list)
        : Async<unit> =
        saveChunkHashesInTx conn tx scope docId hashes

    member internal _.EraseScopeInTransaction
        (conn: NpgsqlConnection, tx: NpgsqlTransaction, scope: string)
        : Async<int> =
        async {
            use verCmd = command conn tx (Sql.eraseScopeVersions options)
            add verCmd "scope" scope
            let! _ = verCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            use docCmd = command conn tx (Sql.eraseScopeDocuments options)
            add docCmd "scope" scope
            return! docCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        }

    interface IKnowledgeCatalogStore with
        member _.ListDocuments(scope) = async {
            try
                let! docs =
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.listDocuments options)
                        add cmd "scope" scope
                        return! readAll cmd readDocument
                    })

                return Ok docs
            with ex ->
                return Error(CatalogReadError.Unreadable ex.Message)
        }

        member _.TryGetDocument(scope, docId) = async {
            try
                let! doc =
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.tryGetDocument options)
                        add cmd "scope" scope
                        add cmd "doc_id" docId
                        return! readOne cmd readDocument
                    })

                return Ok doc
            with ex ->
                return Error(CatalogReadError.Unreadable ex.Message)
        }

        member _.FindByProvenance(scope, provenanceModule, provenanceKey) = async {
            try
                let! doc =
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.findByProvenance options)
                        add cmd "scope" scope
                        add cmd "provenance_module" provenanceModule
                        add cmd "provenance_key" provenanceKey
                        return! readOne cmd readDocument
                    })

                return Ok doc
            with ex ->
                return Error(CatalogReadError.Unreadable ex.Message)
        }

        member _.FindByContentHash(scope, contentHash) = async {
            try
                let! doc =
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.findByContentHash options)
                        add cmd "scope" scope
                        add cmd "content_sha256" contentHash
                        return! readOne cmd readDocument
                    })

                return Ok doc
            with ex ->
                return Error(CatalogReadError.Unreadable ex.Message)
        }

        member _.FindByFileName(scope, fileName) = async {
            try
                let! doc =
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.findByFileName options)
                        add cmd "scope" scope
                        add cmd "file_name" fileName
                        return! readOne cmd readDocument
                    })

                return Ok doc
            with ex ->
                return Error(CatalogReadError.Unreadable ex.Message)
        }

        member _.UpsertDocument(scope, document) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.upsertDocument options)
                bindDocument cmd scope document None
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                return ()
            })

        member _.UpsertByProvenance(scope, provenanceModule, provenanceKey, document, overwrite) =
            inTransaction (fun conn tx ->
                upsertByProvenanceInTx conn tx scope provenanceModule provenanceKey document overwrite)

        member _.CompareAndSwapDocument(scope, expectedVersion, document) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.compareAndSwapDocument options)
                bindDocument cmd scope document None
                add cmd "expected_version" expectedVersion
                let! updated = readOne cmd readDocument

                match updated with
                | Some doc -> return Applied doc
                | None -> return! checkVersionOrNotFound conn tx scope document.Id expectedVersion
            })

        member _.TransitionStatus(scope, docId, status, chunkCount, expectedVersion) =
            inTransaction (fun conn tx -> async {
                let statusStr, statusDetail = encodeStatus status
                use cmd = command conn tx (Sql.transitionStatus options)
                add cmd "scope" scope
                add cmd "doc_id" docId
                add cmd "status" statusStr
                addTyped cmd "status_detail" NpgsqlDbType.Text (optional statusDetail)
                addTyped cmd "chunk_count" NpgsqlDbType.Integer (optional chunkCount)
                addTyped cmd "expected_version" NpgsqlDbType.Integer (optional expectedVersion)
                let! updated = readOne cmd readDocument

                match updated, expectedVersion with
                | Some doc, _ -> return Applied doc
                | None, Some ev -> return! checkVersionOrNotFound conn tx scope docId ev
                | None, None -> return NotFound
            })

        member _.UpdateTags(scope, docId, tags, expectedVersion) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.updateTags options)
                add cmd "scope" scope
                add cmd "doc_id" docId
                add cmd "tags" (Array.ofList tags)
                addTyped cmd "expected_version" NpgsqlDbType.Integer (optional expectedVersion)
                let! updated = readOne cmd readDocument

                match updated, expectedVersion with
                | Some doc, _ -> return Applied doc
                | None, Some ev -> return! checkVersionOrNotFound conn tx scope docId ev
                | None, None -> return NotFound
            })

        member _.AppendVersion(scope, version, temporal) = async {
            let! window = inTransaction (fun conn tx -> appendVersionInTx conn tx scope version temporal)
            BitemporalVersionRegistry.recordWindow scope version.DocumentId window
        }

        member _.ListVersions(scope, docId) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.listVersions options)
                add cmd "scope" scope
                add cmd "doc_id" docId

                return!
                    readAll cmd (fun r ->
                        let contentHash = if r.IsDBNull 6 then None else Some(r.GetString 6)
                        let rawBlob = if r.IsDBNull 9 then "" else r.GetString 9

                        let supersededAt =
                            if r.IsDBNull 10 then
                                None
                            else
                                Some(DateTimeOffset(r.GetInt64 10, TimeSpan.Zero))

                        {
                            DocumentId = r.GetString 0
                            Version = r.GetInt32 1
                            FileName = r.GetString 2
                            FileType = r.GetString 3
                            SizeBytes = r.GetInt64 4
                            ChunkCount = r.GetInt32 5
                            ContentHash = contentHash
                            UploadedAt = DateTimeOffset(r.GetInt64 7, TimeSpan.Zero)
                            UploadedBy = r.GetString 8
                            OriginalBlobName = rawBlob
                            SupersededAt = supersededAt
                        })
            })

        member _.GetChunkHashes(scope, docId) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.getChunkHashes options)
                add cmd "scope" scope
                add cmd "doc_id" docId
                let! found = readOne cmd (fun r -> r.GetFieldValue<string array> 0 |> Array.toList)
                return Option.defaultValue [] found
            })

        member _.SaveChunkHashes(scope, docId, hashes) =
            inTransaction (fun conn tx -> saveChunkHashesInTx conn tx scope docId hashes)

        member _.SoftDeleteDocuments(scope, docIds, deletedAt) =
            if docIds.IsEmpty then
                async.Return 0
            else
                inTransaction (fun conn tx -> async {
                    use cmd = command conn tx (Sql.softDeleteDocuments options)
                    add cmd "scope" scope
                    add cmd "doc_ids" (Array.ofList docIds)
                    add cmd "deleted_at" deletedAt.UtcDateTime
                    let! count = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                    for id in docIds do
                        BitemporalVersionRegistry.evictDocument scope id

                    return count
                })

        member _.PurgeDocuments(scope, docIds) =
            if docIds.IsEmpty then
                async.Return 0
            else
                inTransaction (fun conn tx -> async {
                    use verCmd = command conn tx (Sql.purgeDocumentVersions options)
                    add verCmd "scope" scope
                    add verCmd "doc_ids" (Array.ofList docIds)
                    let! _ = verCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                    use docCmd = command conn tx (Sql.purgeDocuments options)
                    add docCmd "scope" scope
                    add docCmd "doc_ids" (Array.ofList docIds)
                    let! count = docCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                    for id in docIds do
                        BitemporalVersionRegistry.evictDocument scope id

                    return count
                })

        member _.PurgeSoftDeletedBefore(scope, cutoff) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.purgeSoftDeletedBefore options)
                add cmd "scope" scope
                add cmd "cutoff" cutoff.UtcDateTime
                let! purged = readAll cmd (fun r -> r.GetString 0)

                for id in purged do
                    BitemporalVersionRegistry.evictDocument scope id

                return purged
            })

        member this.EraseScope(scope) = async {
            let! count = inTransaction (fun conn tx -> this.EraseScopeInTransaction(conn, tx, scope))
            BitemporalVersionRegistry.evictScope scope
            return count
        }

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

let private validateOrFail (options: PostgresKnowledgeCatalogOptions) =
    match PostgresKnowledgeCatalogOptions.validate options with
    | Ok() -> ()
    | Error reason -> fail (sprintf "[KnowledgeStore] Invalid PostgresKnowledgeCatalogOptions: %s" reason)

/// Construct a `PostgresKnowledgeCatalogStore` over an existing
/// `NpgsqlDataSource` (for example the one shared with
/// `PostgresKnowledgeChunkStore` and `ToolUp.FactStores.Postgres`). The caller
/// retains ownership of `dataSource`.
let createWithDataSource
    (dataSource: NpgsqlDataSource)
    (options: PostgresKnowledgeCatalogOptions)
    : PostgresKnowledgeCatalogStore =
    validateOrFail options
    reconcileCatalogSync dataSource options
    new PostgresKnowledgeCatalogStore(dataSource, options, false)

/// Construct a `PostgresKnowledgeCatalogStore` over its own `NpgsqlDataSource`,
/// disposed when the store is disposed.
let create (connectionString: string) (options: PostgresKnowledgeCatalogOptions) : PostgresKnowledgeCatalogStore =
    validateOrFail options

    if String.IsNullOrWhiteSpace connectionString then
        fail
            "[KnowledgeStore] The connection string is empty. Supply it from ISecretStore / configuration at compose time."

    let dataSource =
        try
            NpgsqlDataSource.Create connectionString
        with ex ->
            fail (sprintf "[KnowledgeStore] The connection string could not be parsed: %s" ex.Message)

    try
        reconcileCatalogSync dataSource options
        new PostgresKnowledgeCatalogStore(dataSource, options, true)
    with _ ->
        dataSource.Dispose()
        reraise ()