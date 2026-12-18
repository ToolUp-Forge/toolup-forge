// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Cross-replica PostgreSQL `IEmbeddingCache` storing `halfvec` (or `vector`)
/// embeddings keyed by `(provider_id, model_id, dimensions, text_sha256)`.
/// Encodes and decodes vectors via `HalfvecBinaryCopy` with zero `Pgvector`
/// NuGet dependency, supports batched multi-hash lookups and `ON CONFLICT DO
/// NOTHING` writes, tracks `last_hit_at` for retention pruning, and declares
/// `EmbeddingCacheLocality.Shared` so multi-replica preflight passes without
/// Redis.
module ToolUp.KnowledgeStores.Postgres.PostgresEmbeddingCache

open System
open System.Diagnostics
open System.Runtime.ExceptionServices
open Npgsql
open NpgsqlTypes
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.RAG.CachingEmbeddingProvider
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

/// SQL statements issued by `PostgresEmbeddingCache`, exposed for structural
/// verification without a live server.
[<RequireQualifiedAccess>]
module Sql =

    /// Temporary staging table used by binary COPY writes.
    [<Literal>]
    let StageTable = "toolup_embedding_cache_stage"

    /// `COPY` command targeting `StageTable` in binary format.
    [<Literal>]
    let CopyStage =
        "COPY toolup_embedding_cache_stage (provider_id, model_id, dimensions, text_sha256, embedding) FROM STDIN (FORMAT BINARY)"

    /// The pgvector binary-send function for `storage`.
    let sendFunction (storage: EmbeddingStorage) : string =
        match storage with
        | EmbeddingStorage.Halfvec -> "halfvec_send"
        | EmbeddingStorage.Vector -> "vector_send"

    /// Create the per-transaction binary-COPY staging table.
    let createStage (o: PostgresEmbeddingCacheOptions) : string =
        $"""CREATE TEMP TABLE {StageTable} (
    provider_id text NOT NULL,
    model_id text NOT NULL,
    dimensions integer NOT NULL,
    text_sha256 text NOT NULL,
    embedding {Ddl.embeddingCacheColumnType o.Storage} NOT NULL
) ON COMMIT DROP"""

    /// Move staged rows into the cache table idempotently (`ON CONFLICT DO NOTHING`).
    let insertFromStage (o: PostgresEmbeddingCacheOptions) : string =
        $"""INSERT INTO {o.TableName} (provider_id, model_id, dimensions, text_sha256, embedding)
SELECT provider_id, model_id, dimensions, text_sha256, embedding
FROM {StageTable}
ON CONFLICT (provider_id, model_id, dimensions, text_sha256) DO NOTHING"""

    /// Single-key lookup that atomically refreshes `last_hit_at` and returns the
    /// binary wire bytes of the stored embedding.
    let tryGet (o: PostgresEmbeddingCacheOptions) : string =
        $"""UPDATE {o.TableName}
SET last_hit_at = now()
WHERE provider_id = @provider_id
  AND model_id = @model_id
  AND dimensions = @dimensions
  AND text_sha256 = @text_sha256
RETURNING {sendFunction o.Storage}(embedding)"""

    /// Batched multi-hash lookup for one `(provider_id, model_id, dimensions)`
    /// tuple, refreshing `last_hit_at` on every hit.
    let tryGetBatch (o: PostgresEmbeddingCacheOptions) : string =
        $"""UPDATE {o.TableName}
SET last_hit_at = now()
WHERE provider_id = @provider_id
  AND model_id = @model_id
  AND dimensions = @dimensions
  AND text_sha256 = ANY(@hashes)
RETURNING text_sha256, {sendFunction o.Storage}(embedding)"""

    /// DSR full flush.
    let clear (o: PostgresEmbeddingCacheOptions) : string = $"DELETE FROM {o.TableName}"

    /// Retention pruning: delete entries whose `last_hit_at` is older than
    /// `@older_than`.
    let pruneUnused (o: PostgresEmbeddingCacheOptions) : string =
        $"DELETE FROM {o.TableName} WHERE last_hit_at < @older_than"

/// Cross-replica PostgreSQL `IEmbeddingCache` + `IEmbeddingCacheBatch` +
/// `IEmbeddingCacheLocality`.
type PostgresEmbeddingCache
    internal
    (
        dataSource: NpgsqlDataSource,
        options: PostgresEmbeddingCacheOptions,
        extensionVersion: string,
        ownsDataSource: bool
    ) =

    let statsLock = obj ()
    let mutable hits = 0L
    let mutable misses = 0L

    let recordLookups (hitCount: int64) (missCount: int64) =
        lock statsLock (fun () ->
            hits <- hits + hitCount
            misses <- misses + missCount)

    let configure (cmd: NpgsqlCommand) =
        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let stageRow (key: EmbeddingCacheKey) (embedding: float32 array) : CopyField list = [
        CopyField.Text key.Version.ProviderId
        CopyField.Text key.Version.ModelId
        CopyField.Int32 key.Version.Dimensions
        CopyField.Text key.TextHash
        CopyField.Embedding(options.Storage, embedding)
    ]

    let writeBatch (entries: (EmbeddingCacheKey * float32 array) array) : Async<unit> = async {
        if entries.Length > 0 then
            try
                use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
                use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                use createStageCmd =
                    new NpgsqlCommand(Sql.createStage options, conn, tx) |> configure

                let! _ = createStageCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                do! async {
                    use copy = conn.BeginRawBinaryCopy Sql.CopyStage

                    CopyStream.write copy (entries |> Seq.map (fun (key, embedding) -> stageRow key embedding))
                }

                use insertCmd =
                    new NpgsqlCommand(Sql.insertFromStage options, conn, tx) |> configure

                let! _ = insertCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                do! tx.CommitAsync() |> Async.AwaitTask
            with ex ->
                // Cache writes are a pure recomputation optimisation; never fail
                // an embedding call on a transient cache write error.
                Trace.TraceWarning(
                    sprintf "[PostgresEmbeddingCache] Write failed (%s); entries were not cached." ex.Message
                )
    }

    let lookupBatch (keys: EmbeddingCacheKey array) : Async<Map<EmbeddingCacheKey, float32 array>> = async {
        if keys.Length = 0 then
            return Map.empty
        else
            try
                let found = ResizeArray<EmbeddingCacheKey * float32 array>()
                let groups = keys |> Array.groupBy _.Version

                for version, groupKeys in groups do
                    let distinctHashes = groupKeys |> Array.map _.TextHash |> Array.distinct

                    use cmd = dataSource.CreateCommand(Sql.tryGetBatch options) |> configure
                    cmd.Parameters.AddWithValue("provider_id", version.ProviderId) |> ignore
                    cmd.Parameters.AddWithValue("model_id", version.ModelId) |> ignore
                    cmd.Parameters.AddWithValue("dimensions", version.Dimensions) |> ignore
                    let p = cmd.Parameters.Add("hashes", NpgsqlDbType.Array ||| NpgsqlDbType.Text)
                    p.Value <- distinctHashes

                    use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask

                    let mutable hasRow = true

                    while hasRow do
                        let! next = reader.ReadAsync() |> Async.AwaitTask
                        hasRow <- next

                        if hasRow then
                            let hash = reader.GetString 0
                            let bytes = reader.GetFieldValue<byte array> 1
                            let vector = decode options.Storage bytes

                            found.Add({ Version = version; TextHash = hash }, vector)

                let hitMap = Map.ofSeq found

                let hitCount =
                    keys |> Array.sumBy (fun k -> if Map.containsKey k hitMap then 1L else 0L)

                let missCount = int64 keys.Length - hitCount
                recordLookups hitCount missCount
                return hitMap
            with ex ->
                Trace.TraceWarning(
                    sprintf "[PostgresEmbeddingCache] Batched lookup failed (%s); treating batch as misses." ex.Message
                )

                recordLookups 0L (int64 keys.Length)
                return Map.empty
    }

    /// The validated options this cache runs with.
    member _.Options = options

    /// The installed pgvector extension version reconciled at construction.
    member _.ExtensionVersion = extensionVersion

    /// Connectivity probe for health checks.
    member _.Probe() : Async<unit> = async {
        use cmd = dataSource.CreateCommand "SELECT 1" |> configure
        let! _ = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return ()
    }

    /// Batched multi-hash lookup in one SQL statement per distinct
    /// `EmbeddingVersion`.
    member _.TryGetBatch(keys: EmbeddingCacheKey array) : Async<Map<EmbeddingCacheKey, float32 array>> =
        lookupBatch keys

    /// Batched `ON CONFLICT DO NOTHING` insert using binary COPY via
    /// `HalfvecBinaryCopy`.
    member _.SetBatch(entries: (EmbeddingCacheKey * float32 array) array) : Async<unit> = writeBatch entries

    /// Delete cached entries whose `last_hit_at` is strictly older than
    /// `olderThan`. Returns the number of pruned rows.
    member _.PruneUnused(olderThan: DateTimeOffset) : Async<int> = async {
        use cmd = dataSource.CreateCommand(Sql.pruneUnused options) |> configure
        cmd.Parameters.AddWithValue("older_than", olderThan.UtcDateTime) |> ignore
        return! cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
    }

    interface IEmbeddingCacheLocality with
        member _.CacheLocality = Some EmbeddingCacheLocality.Shared

    interface IEmbeddingCacheBatch with
        member _.TryGetBatch keys = lookupBatch keys
        member _.SetBatch entries = writeBatch entries

    interface IEmbeddingCache with
        member _.TryGet(key: EmbeddingCacheKey) = async {
            try
                use cmd = dataSource.CreateCommand(Sql.tryGet options) |> configure
                cmd.Parameters.AddWithValue("provider_id", key.Version.ProviderId) |> ignore
                cmd.Parameters.AddWithValue("model_id", key.Version.ModelId) |> ignore
                cmd.Parameters.AddWithValue("dimensions", key.Version.Dimensions) |> ignore
                cmd.Parameters.AddWithValue("text_sha256", key.TextHash) |> ignore

                let! raw = cmd.ExecuteScalarAsync() |> Async.AwaitTask

                match raw with
                | null ->
                    recordLookups 0L 1L
                    return None
                | v when v = box DBNull.Value ->
                    recordLookups 0L 1L
                    return None
                | :? (byte array) as bytes ->
                    let vector = decode options.Storage bytes
                    recordLookups 1L 0L
                    return Some vector
                | _ ->
                    recordLookups 0L 1L
                    return None
            with ex ->
                Trace.TraceWarning(
                    sprintf "[PostgresEmbeddingCache] Lookup failed (%s); treating as a miss." ex.Message
                )

                recordLookups 0L 1L
                return None
        }

        member _.Set (key: EmbeddingCacheKey) (embedding: float32 array) = writeBatch [| (key, embedding) |]

        member _.HitRate() = async {
            return
                lock statsLock (fun () ->
                    let total = hits + misses
                    if total = 0L then 0.0 else float hits / float total)
        }

        member _.Clear() = async {
            try
                use cmd = dataSource.CreateCommand(Sql.clear options) |> configure
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                lock statsLock (fun () ->
                    hits <- 0L
                    misses <- 0L)
            with ex ->
                // Clear is a DSR erasure path; surface failures rather than
                // swallowing them.
                Trace.TraceWarning(
                    sprintf
                        "[PostgresEmbeddingCache] Clear failed (%s); cached embeddings of erased content may survive."
                        ex.Message
                )

                ExceptionDispatchInfo.Capture(ex).Throw()
        }

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

let private validateOrFail (options: PostgresEmbeddingCacheOptions) =
    match PostgresEmbeddingCacheOptions.validate options with
    | Ok() -> ()
    | Error message -> fail ("[KnowledgeStore] " + message)

/// Create an embedding cache over a shared `NpgsqlDataSource` owned by the
/// caller. The data source is not disposed when the cache is disposed.
let createWithDataSource
    (dataSource: NpgsqlDataSource)
    (options: PostgresEmbeddingCacheOptions)
    : PostgresEmbeddingCache =
    validateOrFail options

    let extVersion =
        reconcileEmbeddingCache dataSource options |> Async.RunSynchronously

    new PostgresEmbeddingCache(dataSource, options, extVersion, false)

/// Create an embedding cache over its own `NpgsqlDataSource`, disposed with the
/// cache.
let create (connectionString: string) (options: PostgresEmbeddingCacheOptions) : PostgresEmbeddingCache =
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
        let extVersion =
            reconcileEmbeddingCache dataSource options |> Async.RunSynchronously

        new PostgresEmbeddingCache(dataSource, options, extVersion, true)
    with _ ->
        dataSource.Dispose()
        reraise ()