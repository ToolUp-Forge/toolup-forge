// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Unified composition helpers that wire PostgreSQL-backed chunk storage,
/// durable `FOR UPDATE SKIP LOCKED` ingestion queuing, and `halfvec` embedding
/// caching onto `RagOptions` over one shared `NpgsqlDataSource` — satisfying
/// `ReplicaCount > 1` startup preflight with zero Redis dependency.
module ToolUp.KnowledgeStores.Postgres.KnowledgeStoresCompose

open System
open Microsoft.Extensions.DependencyInjection
open Npgsql
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.RAG.IngestionTypes
open ToolUp.RAG.RAGCompose
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.PostgresNarrativeStore
open ToolUp.KnowledgeStores.Postgres.PostgresIngestionQueueStore
open ToolUp.KnowledgeStores.Postgres.PostgresEmbeddingCache

/// Bundled options for the unified PostgreSQL RAG / Knowledge Base stack.
type PostgresKnowledgeStackOptions = {
    /// Options for `PostgresKnowledgeChunkStore` (`toolup_kb_chunk` + citations).
    Chunks: KnowledgeStoreOptions
    /// Options for `PostgresIngestionQueueStore` (`toolup_kb_ingestion_queue`).
    Queue: PostgresIngestionQueueOptions
    /// Options for `PostgresEmbeddingCache` (`toolup_embedding_cache`).
    EmbeddingCache: PostgresEmbeddingCacheOptions
}

/// Defaults for `PostgresKnowledgeStackOptions`.
[<RequireQualifiedAccess>]
module PostgresKnowledgeStackOptions =

    /// Default unified stack options for `dimensions`-wide embeddings.
    let forDimensions (dimensions: int) : PostgresKnowledgeStackOptions = {
        Chunks = KnowledgeStoreOptions.forDimensions dimensions
        Queue = PostgresIngestionQueueOptions.defaults
        EmbeddingCache = PostgresEmbeddingCacheOptions.defaults
    }

    /// Unified stack options for `dimensions`-wide embeddings with
    /// `TOOLUP_KNOWLEDGE_STORE_SCHEMA` and
    /// `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` applied when set. Raises
    /// `KnowledgeStoreException` on an unrecognised setting value.
    let fromEnv (dimensions: int) : PostgresKnowledgeStackOptions =
        let baseOpts = forDimensions dimensions

        let schemaMode =
            match KnowledgeSchemaMode.fromSetting baseOpts.Chunks.SchemaMode with
            | Ok mode -> mode
            | Error problem -> fail ("[KnowledgeStore] " + problem)

        let storage =
            match KnowledgeStoreSettings.embeddingStorageFromSetting baseOpts.Chunks.Storage with
            | Ok s -> s
            | Error problem -> fail ("[KnowledgeStore] " + problem)

        {
            Chunks = {
                baseOpts.Chunks with
                    SchemaMode = schemaMode
                    Storage = storage
            }
            Queue = {
                baseOpts.Queue with
                    SchemaMode = schemaMode
            }
            EmbeddingCache = {
                baseOpts.EmbeddingCache with
                    SchemaMode = schemaMode
                    Storage = storage
            }
        }

/// All three PostgreSQL knowledge-plane stores sharing one `NpgsqlDataSource`.
type PostgresKnowledgeStack
    internal
    (
        dataSource: NpgsqlDataSource,
        chunks: PostgresKnowledgeChunkStore,
        queue: PostgresIngestionQueueStore,
        embeddingCache: PostgresEmbeddingCache,
        ownsDataSource: bool
    ) =

    /// The shared PostgreSQL data source.
    member _.DataSource = dataSource

    /// The unified `halfvec` + `tsvector` chunk and citation store.
    member _.Chunks = chunks

    /// The `FOR UPDATE SKIP LOCKED` durable ingestion queue store.
    member _.Queue = queue

    /// The cross-replica `halfvec` embedding cache.
    member _.EmbeddingCache = embeddingCache

    interface IDisposable with
        member _.Dispose() =
            (chunks :> IDisposable).Dispose()
            (queue :> IDisposable).Dispose()
            (embeddingCache :> IDisposable).Dispose()

            if ownsDataSource then
                dataSource.Dispose()

/// Construct the unified PostgreSQL knowledge stack over an existing
/// `NpgsqlDataSource` (for example the one shared with `ToolUp.FactStores.Postgres`).
/// The caller retains ownership of `dataSource`.
let createWithDataSource
    (dataSource: NpgsqlDataSource)
    (options: PostgresKnowledgeStackOptions)
    : PostgresKnowledgeStack =
    let chunks =
        PostgresKnowledgeChunkStore.createWithDataSource dataSource options.Chunks

    let queue =
        PostgresIngestionQueueStore.createWithDataSource dataSource options.Queue

    let cache =
        PostgresEmbeddingCache.createWithDataSource dataSource options.EmbeddingCache

    new PostgresKnowledgeStack(dataSource, chunks, queue, cache, false)

/// Construct the unified PostgreSQL knowledge stack over its own
/// `NpgsqlDataSource`, disposed when the returned stack is disposed.
let create (connectionString: string) (options: PostgresKnowledgeStackOptions) : PostgresKnowledgeStack =
    if String.IsNullOrWhiteSpace connectionString then
        fail
            "[KnowledgeStore] The connection string is empty. Supply it from ISecretStore / configuration at compose time."

    let dataSource =
        try
            NpgsqlDataSource.Create connectionString
        with ex ->
            fail (sprintf "[KnowledgeStore] The connection string could not be parsed: %s" ex.Message)

    try
        let chunks =
            PostgresKnowledgeChunkStore.createWithDataSource dataSource options.Chunks

        let queue =
            PostgresIngestionQueueStore.createWithDataSource dataSource options.Queue

        let cache =
            PostgresEmbeddingCache.createWithDataSource dataSource options.EmbeddingCache

        new PostgresKnowledgeStack(dataSource, chunks, queue, cache, true)
    with _ ->
        dataSource.Dispose()
        reraise ()

/// Wire every PostgreSQL store in `stack` onto `options`:
/// - `withVectorStore` (`PostgresKnowledgeChunkStore`, `VectorIndexLocality.Shared`)
/// - `withSparseIndex` (`PostgresKnowledgeChunkStore`, `VectorIndexLocality.Shared`)
/// - `withDurableIngestionQueue` (`PostgresIngestionQueueStore`, `IsDurable = true`)
/// - `withEmbeddingCache` (`PostgresEmbeddingCache`, `EmbeddingCacheLocality.Shared`)
///
/// A `ReplicaCount > 1` host composed with this helper passes RAG startup
/// preflight and `--validate-config` with zero Redis configuration.
let withPostgresKnowledgeStores (stack: PostgresKnowledgeStack) (options: RagOptions) : RagOptions =
    options
    |> RagOptions.withVectorStore (stack.Chunks :> IVectorStore)
    |> RagOptions.withSparseIndex (stack.Chunks :> ISparseIndex)
    |> RagOptions.withDurableIngestionQueue (stack.Queue :> IIngestionQueueStore)
    |> RagOptions.withEmbeddingCache (stack.EmbeddingCache :> IEmbeddingCache)

/// Register `catalogStore` as the deployment's `IKnowledgeCatalogStore`
/// singleton on `app` (also recording the concrete `PostgresKnowledgeCatalogStore`
/// for operator tasks such as `kb-migrate`).
let withPostgresKnowledgeCatalog (catalogStore: PostgresKnowledgeCatalogStore) (app: ServerApp) : ServerApp =
    let registerConcrete (services: IServiceCollection) =
        services.AddSingleton<PostgresKnowledgeCatalogStore>(catalogStore)

    app
    |> withKnowledgeCatalogStore (catalogStore :> IKnowledgeCatalogStore)
    |> ServerApp.addServiceConfig registerConcrete

/// Register `narrativeStore` as the deployment's `INarrativeStore` singleton on
/// `app`, replacing the in-memory or blob-backed default (also recording the
/// concrete `PostgresNarrativeStore` for operator tasks such as `kb-migrate`).
let withPostgresNarrativeStore (narrativeStore: PostgresNarrativeStore) (app: ServerApp) : ServerApp =
    let register (services: IServiceCollection) =
        services.AddSingleton<PostgresNarrativeStore>(narrativeStore) |> ignore
        services.AddSingleton<INarrativeStore>(narrativeStore :> INarrativeStore)

    app |> ServerApp.addServiceConfig register

/// Record `stack` on `app` so operator tasks such as `kb-migrate` can resolve
/// the deployment's composed `PostgresKnowledgeChunkStore` and shared
/// `NpgsqlDataSource` even when `IVectorStore` / `ISparseIndex` are wrapped.
let withPostgresKnowledgeStackServices (stack: PostgresKnowledgeStack) (app: ServerApp) : ServerApp =
    let register (services: IServiceCollection) =
        services.AddSingleton<PostgresKnowledgeStack>(stack) |> ignore
        services.AddSingleton<PostgresKnowledgeChunkStore>(stack.Chunks)

    app |> ServerApp.addServiceConfig register

/// Construct a `PostgresKnowledgeCatalogStore` sharing `stack.DataSource`.
let createCatalogForStack
    (stack: PostgresKnowledgeStack)
    (options: PostgresKnowledgeCatalogOptions)
    : PostgresKnowledgeCatalogStore =
    PostgresKnowledgeCatalogStore.createWithDataSource stack.DataSource options

/// Construct a `PostgresNarrativeStore` sharing `stack.DataSource`.
let createNarrativeStoreForStack
    (stack: PostgresKnowledgeStack)
    (options: PostgresNarrativeStoreOptions)
    : PostgresNarrativeStore =
    PostgresNarrativeStore.createWithDataSource stack.DataSource options