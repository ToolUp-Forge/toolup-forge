// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// PostgreSQL-backed `INarrativeStore` and `IIndexedNarrativeStaleQuery` over
/// `toolup_narratives`, plus shared-connection transactional publication across
/// `PostgresNarrativeStore`, `PostgresKnowledgeCatalogStore`, and
/// `PostgresKnowledgeChunkStore`.
///
/// Turns `List`, `ListByTag`, `ReplaceLatest`, and `findStaleNarratives` from
/// O(N) blob downloads into single indexed SQL queries using `(scope,
/// published_at_ticks DESC)`, `(scope, provenance_module, provenance_key)`,
/// GIN `tags`, and GIN `cited_fact_ids`.
module ToolUp.KnowledgeStores.Postgres.PostgresNarrativeStore

open System
open System.Text.Json
open System.Threading
open Npgsql
open NpgsqlTypes
open SharedTypes
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Remoting.Json.SystemTextJson
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore

/// SQL statements generated from `PostgresNarrativeStoreOptions`.
[<RequireQualifiedAccess>]
module Sql =

    /// Insert one narrative row with indexed provenance, tags, and cited fact ids.
    let insert (o: PostgresNarrativeStoreOptions) =
        $"""INSERT INTO {o.TableName} (
    scope, narrative_id, module_id, page_route, title, subtitle,
    published_at_ticks, tags, provenance_module, provenance_key,
    cited_fact_ids, document_json
) VALUES (
    @scope, @narrative_id, @module_id, @page_route, @title, @subtitle,
    @published_at_ticks, @tags, @provenance_module, @provenance_key,
    @cited_fact_ids, @document_json::jsonb
)"""

    /// Delete prior rows matching `(scope, module_id, page_route, subtitleKey)`
    /// for `ReplaceLatest` / `ReplaceLatestTagged`. When `@subtitle_key` is NULL,
    /// matches any subtitle for that `(scope, module_id, page_route)` tuple.
    let deleteMatchingForReplace (o: PostgresNarrativeStoreOptions) =
        $"""DELETE FROM {o.TableName}
WHERE scope = @scope
  AND module_id = @module_id
  AND page_route IS NOT DISTINCT FROM @page_route
  AND (@subtitle_key IS NULL OR subtitle = @subtitle_key)"""

    /// Evict entries older than `@cutoff_ticks` in `scope`.
    let evictOlderThan (o: PostgresNarrativeStoreOptions) =
        $"DELETE FROM {o.TableName} WHERE scope = @scope AND published_at_ticks < @cutoff_ticks"

    /// Evict entries past `@max_per_scope` newest rows in `scope`.
    let evictOverLimit (o: PostgresNarrativeStoreOptions) =
        $"""DELETE FROM {o.TableName}
WHERE scope = @scope
  AND narrative_id IN (
      SELECT narrative_id
      FROM {o.TableName}
      WHERE scope = @scope
      ORDER BY published_at_ticks DESC, narrative_id DESC
      OFFSET @max_per_scope
  )"""

    /// List newest summary rows in `scope` without fetching `document_json`.
    let list (o: PostgresNarrativeStoreOptions) =
        $"""SELECT narrative_id, module_id, page_route, title, subtitle, published_at_ticks, tags
FROM {o.TableName}
WHERE scope = @scope
ORDER BY published_at_ticks DESC, narrative_id DESC
LIMIT @limit"""

    /// List newest summary rows in `scope` carrying `@tag` via GIN `tags`.
    let listByTag (o: PostgresNarrativeStoreOptions) =
        $"""SELECT narrative_id, module_id, page_route, title, subtitle, published_at_ticks, tags
FROM {o.TableName}
WHERE scope = @scope
  AND tags @> ARRAY[@tag]::text[]
ORDER BY published_at_ticks DESC, narrative_id DESC
LIMIT @limit"""

    /// Single-query indexed staleness check over the newest `@limit` entries in
    /// `scope`: never reads `document_json`.
    let findStale (o: PostgresNarrativeStoreOptions) =
        $"""SELECT narrative_id, module_id, page_route, title, subtitle, published_at_ticks, tags, cited_fact_ids
FROM (
    SELECT narrative_id, module_id, page_route, title, subtitle, published_at_ticks, tags, cited_fact_ids
    FROM {o.TableName}
    WHERE scope = @scope
    ORDER BY published_at_ticks DESC, narrative_id DESC
    LIMIT @limit
) recent
WHERE recent.cited_fact_ids && @superseded_ids
ORDER BY recent.published_at_ticks DESC, recent.narrative_id DESC"""

    /// Primary-key lookup of a single narrative entry including `document_json`.
    let getById (o: PostgresNarrativeStoreOptions) =
        $"""SELECT narrative_id, module_id, page_route, title, subtitle, published_at_ticks, tags, document_json
FROM {o.TableName}
WHERE scope = @scope AND narrative_id = @narrative_id"""

    /// Delete every narrative in `scope`.
    let deleteScope (o: PostgresNarrativeStoreOptions) =
        $"DELETE FROM {o.TableName} WHERE scope = @scope"

/// Input for an atomic single-transaction narrative and Knowledge Base publish
/// spanning `PostgresNarrativeStore`, `PostgresKnowledgeCatalogStore`, and
/// `PostgresKnowledgeChunkStore`.
type NarrativeKnowledgePublishRequest = {
    /// Narrative store scope id (for example `ResolvedScope.ScopeId`).
    NarrativeScopeId: string
    /// Knowledge catalog scope / container key (for example `StorageScope.Container`).
    CatalogScope: string
    /// Chunk and vector scope (for example `VectorScope.ofContainer storageScope`).
    VectorScope: VectorScope
    /// Owning module id.
    ModuleId: string
    /// Optional page route within the module.
    PageRoute: string option
    /// Optional subtitle dedup key when `ReplaceLatestNarrative` is `true`.
    SubtitleKey: string option
    /// When `true`, replaces prior narrative entries matching
    /// `(NarrativeScopeId, ModuleId, PageRoute, SubtitleKey)`; otherwise appends.
    ReplaceLatestNarrative: bool
    /// Classification tags stamped on the `toolup_narratives` row.
    NarrativeTags: string list
    /// The narrative document to publish.
    Document: NarrativeDocument
    /// The KB catalog document head to upsert under the narrative's provenance.
    CatalogDocument: KnowledgeDocument
    /// When `false` and a live KB document already holds the same provenance key,
    /// rolls back the transaction and returns `Error (ProvenanceConflict existing)`.
    OverwriteCatalog: bool
    /// Optional immutable version ledger record (and bitemporal window) to
    /// append alongside the catalog head upsert.
    VersionRecord: (KnowledgeDocumentVersion * CatalogTemporalWindow option) option
    /// Pre-embedded chunks to upsert into `toolup_kb_chunk` (with metadata-derived
    /// citation edges).
    Chunks: (string * float32 array * TextChunk) list
    /// Optional explicit citation edges (with table-run watermarks) to persist
    /// per chunk into `toolup_kb_chunk_citation`.
    ExplicitCitations: (string * (NarrativeFacts.CitationRef * TableRunWatermark option) list) list
    /// Optional trailing chunk ids to soft-delete in the same transaction.
    OrphanChunkIds: string list
    /// Optional per-chunk SHA-256 hashes to persist on the catalog head.
    ChunkHashes: string list option
}

/// Output of an atomic narrative and Knowledge Base publish.
type NarrativeKnowledgePublishResult = {
    /// Assigned narrative id in `toolup_narratives`.
    NarrativeId: NarrativeId
    /// Committed KB catalog document head in `toolup_kb_document`.
    CatalogDocument: KnowledgeDocument
}

/// PostgreSQL-backed `INarrativeStore` and `IIndexedNarrativeStaleQuery`.
type PostgresNarrativeStore
    internal (dataSource: NpgsqlDataSource, options: PostgresNarrativeStoreOptions, ownsDataSource: bool) =

    let mutable lastPublishedTicks = 0L

    // Ensure strictly increasing UTC ticks across rapid back-to-back writes on
    // the same node so newest-first ordering is deterministic even within one
    // OS clock quantum.
    let nextUtcTicks () =
        let mutable result = 0L
        let mutable done' = false

        while not done' do
            let prev = Volatile.Read(&lastPublishedTicks)
            let now = DateTime.UtcNow.Ticks
            let next = if now > prev then now else prev + 1L

            if Interlocked.CompareExchange(&lastPublishedTicks, next, prev) = prev then
                result <- next
                done' <- true

        result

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

    let readInfo (reader: Data.Common.DbDataReader) : NarrativeEntryInfo = {
        Id = reader.GetGuid 0
        ModuleId = reader.GetString 1
        PageRoute = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
        Title = reader.GetString 3
        Subtitle = if reader.IsDBNull 4 then None else Some(reader.GetString 4)
        PublishedAt = DateTime(reader.GetInt64 5, DateTimeKind.Utc)
        Tags = reader.GetFieldValue<string array> 6 |> Array.toList
    }

    let applyRetentionInTx (conn: NpgsqlConnection) (tx: NpgsqlTransaction) (scopeId: string) = async {
        match options.RetentionPolicy.MaxAge with
        | Some maxAge when maxAge > TimeSpan.Zero ->
            let cutoffTicks = (DateTime.UtcNow - maxAge).Ticks
            use ageCmd = command conn tx (Sql.evictOlderThan options)
            add ageCmd "scope" scopeId
            add ageCmd "cutoff_ticks" cutoffTicks
            let! _ = ageCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
        | _ -> ()

        match options.RetentionPolicy.MaxPerScope with
        | Some maxPerScope when maxPerScope >= 0 ->
            use capCmd = command conn tx (Sql.evictOverLimit options)
            add capCmd "scope" scopeId
            add capCmd "max_per_scope" maxPerScope
            let! _ = capCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
        | _ -> ()
    }

    let publishInTx
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scopeId: string)
        (moduleId: string)
        (pageRoute: string option)
        (subtitleKey: string option)
        (replaceExisting: bool)
        (document: NarrativeDocument)
        (tags: string list)
        : Async<NarrativeId> =
        async {
            if replaceExisting then
                use delCmd = command conn tx (Sql.deleteMatchingForReplace options)
                add delCmd "scope" scopeId
                add delCmd "module_id" moduleId
                addTyped delCmd "page_route" NpgsqlDbType.Text (optional pageRoute)
                addTyped delCmd "subtitle_key" NpgsqlDbType.Text (optional subtitleKey)
                let! _ = delCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()

            let id = Guid.NewGuid()
            let publishedTicks = nextUtcTicks ()
            let provMod = document.Provenance |> Option.map _.ModuleId
            let provKey = document.Provenance |> Option.map _.SettingsKey
            let citedFacts = NarrativeFacts.factRefs document |> Set.toArray
            let docJson = JsonSerializer.Serialize(document, PlatformJson.options)

            use insCmd = command conn tx (Sql.insert options)
            add insCmd "scope" scopeId
            add insCmd "narrative_id" id
            add insCmd "module_id" moduleId
            addTyped insCmd "page_route" NpgsqlDbType.Text (optional pageRoute)
            add insCmd "title" document.Title
            addTyped insCmd "subtitle" NpgsqlDbType.Text (optional document.Subtitle)
            add insCmd "published_at_ticks" publishedTicks
            add insCmd "tags" (Array.ofList tags)
            addTyped insCmd "provenance_module" NpgsqlDbType.Text (optional provMod)
            addTyped insCmd "provenance_key" NpgsqlDbType.Text (optional provKey)
            add insCmd "cited_fact_ids" citedFacts
            add insCmd "document_json" docJson
            let! _ = insCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            do! applyRetentionInTx conn tx scopeId
            return id
        }

    /// The options this store was built with.
    member _.Options = options

    /// A cheap reachability round-trip against the narratives table.
    member _.Probe() : Async<unit> = async {
        use cmd = dataSource.CreateCommand($"SELECT 1 FROM {options.TableName} LIMIT 1")
        let! _ = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return ()
    }

    member internal _.PublishInTransaction
        (
            conn: NpgsqlConnection,
            tx: NpgsqlTransaction,
            scopeId: string,
            moduleId: string,
            pageRoute: string option,
            subtitleKey: string option,
            replaceExisting: bool,
            document: NarrativeDocument,
            tags: string list
        ) : Async<NarrativeId> =
        publishInTx conn tx scopeId moduleId pageRoute subtitleKey replaceExisting document tags

    member internal _.DeleteScopeInTransaction
        (conn: NpgsqlConnection, tx: NpgsqlTransaction, scopeId: string)
        : Async<int> =
        async {
            use cmd = command conn tx (Sql.deleteScope options)
            add cmd "scope" scopeId
            return! cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        }

    interface INarrativeStore with
        member _.Publish(scopeId, moduleId, pageRoute, document) =
            inTransaction (fun conn tx -> publishInTx conn tx scopeId moduleId pageRoute None false document [])

        member _.PublishTagged(scopeId, moduleId, pageRoute, document, tags) =
            inTransaction (fun conn tx -> publishInTx conn tx scopeId moduleId pageRoute None false document tags)

        member _.ReplaceLatest(scopeId, moduleId, pageRoute, subtitleKey, document) =
            inTransaction (fun conn tx -> publishInTx conn tx scopeId moduleId pageRoute subtitleKey true document [])

        member _.ReplaceLatestTagged(scopeId, moduleId, pageRoute, subtitleKey, document, tags) =
            inTransaction (fun conn tx -> publishInTx conn tx scopeId moduleId pageRoute subtitleKey true document tags)

        member _.List(scopeId, limit) =
            if limit <= 0 then
                async.Return []
            else
                inTransaction (fun conn tx -> async {
                    use cmd = command conn tx (Sql.list options)
                    add cmd "scope" scopeId
                    add cmd "limit" limit
                    return! readAll cmd readInfo
                })

        member this.ListByTag(scopeId, limit, tagFilter) =
            if limit <= 0 then
                async.Return []
            else
                match tagFilter with
                | None -> (this :> INarrativeStore).List(scopeId, limit)
                | Some tag ->
                    inTransaction (fun conn tx -> async {
                        use cmd = command conn tx (Sql.listByTag options)
                        add cmd "scope" scopeId
                        add cmd "tag" tag
                        add cmd "limit" limit
                        return! readAll cmd readInfo
                    })

        member _.Get(scopeId, id) =
            inTransaction (fun conn tx -> async {
                use cmd = command conn tx (Sql.getById options)
                add cmd "scope" scopeId
                add cmd "narrative_id" id

                return!
                    readOne cmd (fun r ->
                        let info = readInfo r
                        let docJson = r.GetString 7

                        let doc =
                            JsonSerializer.Deserialize<NarrativeDocument>(docJson, PlatformJson.options)

                        {
                            Id = info.Id
                            ModuleId = info.ModuleId
                            PageRoute = info.PageRoute
                            Title = info.Title
                            Subtitle = info.Subtitle
                            PublishedAt = info.PublishedAt
                            Tags = info.Tags
                            Document = doc
                        })
            })

        member this.GetSection(scopeId, id, sectionId) = async {
            let! entry = (this :> INarrativeStore).Get(scopeId, id)

            return
                entry
                |> Option.bind (fun e -> e.Document.Sections |> List.tryFind (fun s -> s.Id = sectionId))
        }

        member this.DeleteScope(scopeId) =
            inTransaction (fun conn tx -> this.DeleteScopeInTransaction(conn, tx, scopeId))

    interface IIndexedNarrativeStaleQuery with
        member _.FindStaleNarratives(scopeId, limit, supersededBy) =
            if Map.isEmpty supersededBy || limit <= 0 then
                async.Return []
            else
                inTransaction (fun conn tx -> async {
                    let supersededIds = supersededBy |> Map.keys |> Seq.toArray
                    use cmd = command conn tx (Sql.findStale options)
                    add cmd "scope" scopeId
                    add cmd "limit" limit
                    add cmd "superseded_ids" supersededIds

                    let! rows =
                        readAll cmd (fun r ->
                            let info = readInfo r
                            let cited = r.GetFieldValue<string array> 7 |> Set.ofArray

                            let flags =
                                supersededBy
                                |> Map.toList
                                |> List.filter (fun (factId, _) -> cited.Contains factId)
                                |> List.map (fun (factId, head) -> {
                                    NarrativeFacts.StaleNarrativeFlag.SupersededFactId = factId
                                    NarrativeFacts.StaleNarrativeFlag.SupersededByFactId = head
                                })

                            info, flags)

                    return rows |> List.filter (fun (_, flags) -> not flags.IsEmpty)
                })

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

/// Atomically publish a narrative entry (`PostgresNarrativeStore`), upsert its
/// Knowledge Base catalog head and optional version ledger entry
/// (`PostgresKnowledgeCatalogStore`), and write its chunks, orphan tombstones,
/// and citation edges (`PostgresKnowledgeChunkStore`) on ONE shared
/// `NpgsqlConnection` and ONE `NpgsqlTransaction`.
///
/// Any failure at any step (provenance conflict when `OverwriteCatalog = false`,
/// invalid embedding width, citation foreign-key failure, SQL error) rolls back
/// the entire transaction so no store observes a partial publish.
let publishToKnowledgeBaseAtomic
    (dataSource: NpgsqlDataSource)
    (narrativeStore: PostgresNarrativeStore)
    (catalogStore: PostgresKnowledgeCatalogStore)
    (chunkStore: PostgresKnowledgeChunkStore)
    (request: NarrativeKnowledgePublishRequest)
    : Async<Result<NarrativeKnowledgePublishResult, ProvenanceUpsertOutcome>> =
    async {
        let provenanceModule, provenanceKey =
            match request.Document.Provenance, request.CatalogDocument.Source with
            | Some p, _ -> p.ModuleId, p.SettingsKey
            | None, FromNarrative n -> n.ModuleId, n.SettingsKey
            | None, _ -> request.ModuleId, request.CatalogDocument.Id

        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let! narrativeId =
            narrativeStore.PublishInTransaction(
                conn,
                tx,
                request.NarrativeScopeId,
                request.ModuleId,
                request.PageRoute,
                request.SubtitleKey,
                request.ReplaceLatestNarrative,
                request.Document,
                request.NarrativeTags
            )

        let! catalogOutcome =
            catalogStore.UpsertByProvenanceInTransaction(
                conn,
                tx,
                request.CatalogScope,
                provenanceModule,
                provenanceKey,
                request.CatalogDocument,
                request.OverwriteCatalog
            )

        match catalogOutcome with
        | ProvenanceConflict existing ->
            do! tx.RollbackAsync() |> Async.AwaitTask
            return Error(ProvenanceConflict existing)
        | Upserted committedDoc ->
            match request.VersionRecord with
            | Some(ver, temporal) ->
                do! catalogStore.AppendVersionInTransaction(conn, tx, request.CatalogScope, ver, temporal)
            | None -> ()

            match request.ChunkHashes with
            | Some hashes ->
                do! catalogStore.SaveChunkHashesInTransaction(conn, tx, request.CatalogScope, committedDoc.Id, hashes)
            | None -> ()

            if not request.OrphanChunkIds.IsEmpty then
                do! chunkStore.TombstoneInTransaction(conn, tx, request.VectorScope, request.OrphanChunkIds)

            if not request.Chunks.IsEmpty then
                do! chunkStore.WriteBatchInTransaction(conn, tx, request.VectorScope, request.Chunks)

            for chunkId, citations in request.ExplicitCitations do
                do! chunkStore.WriteCitationsInTransaction(conn, tx, request.VectorScope, chunkId, citations)

            do! tx.CommitAsync() |> Async.AwaitTask

            return
                Ok {
                    NarrativeId = narrativeId
                    CatalogDocument = committedDoc
                }
    }

let private validateOrFail (options: PostgresNarrativeStoreOptions) =
    match PostgresNarrativeStoreOptions.validate options with
    | Ok() -> ()
    | Error reason -> fail (sprintf "[KnowledgeStore] Invalid PostgresNarrativeStoreOptions: %s" reason)

/// Construct a `PostgresNarrativeStore` over an existing `NpgsqlDataSource`
/// (shared with `PostgresKnowledgeCatalogStore`, `PostgresKnowledgeChunkStore`,
/// and `ToolUp.FactStores.Postgres`). The caller retains ownership of
/// `dataSource`.
let createWithDataSource
    (dataSource: NpgsqlDataSource)
    (options: PostgresNarrativeStoreOptions)
    : PostgresNarrativeStore =
    validateOrFail options
    reconcileNarrativesSync dataSource options
    new PostgresNarrativeStore(dataSource, options, false)

/// Construct a `PostgresNarrativeStore` over its own `NpgsqlDataSource`,
/// disposed when the store is disposed.
let create (connectionString: string) (options: PostgresNarrativeStoreOptions) : PostgresNarrativeStore =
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
        reconcileNarrativesSync dataSource options
        new PostgresNarrativeStore(dataSource, options, true)
    with _ ->
        dataSource.Dispose()
        reraise ()