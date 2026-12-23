# PostgreSQL durable ingestion queue and embedding cache without Redis

`ToolUp.KnowledgeStores.Postgres` now ships a durable `FOR UPDATE SKIP LOCKED`
ingestion queue (`PostgresIngestionQueueStore`), a cross-replica `halfvec`
embedding cache (`PostgresEmbeddingCache`), and a unified composition helper
(`KnowledgeStoresCompose`) so multi-replica (`ReplicaCount > 1`) RAG and
Knowledge Base deployments pass startup preflight and `--validate-config` on
PostgreSQL alone, with zero Redis dependency.

## What is new (additive)

- **`KnowledgeStoreSchema` (`ToolUp.KnowledgeStores.Postgres`)**
  - `PostgresIngestionQueueOptions` (`TableName = "toolup_kb_ingestion_queue"`,
    `MaxDeliveryAttempts = 3`, `InitialRetryBackoff = 2s`,
    `MaxRetryBackoff = 5m`, `SchemaMode = AutoMigrate`) with `validate`,
    `backoffForAttempt`, `Ddl.ingestionQueueTable`, `Ddl.ingestionQueueIndexes`
    (including the partial ready-queue index `WHERE dead_letter_reason IS NULL`),
    and `reconcileQueue`.
  - `PostgresEmbeddingCacheOptions` (`TableName = "toolup_embedding_cache"`,
    `Storage = EmbeddingStorage.Halfvec`, `SchemaMode = AutoMigrate`) with
    `validate`, `Ddl.embeddingCacheTable`
    (`PRIMARY KEY (provider_id, model_id, dimensions, text_sha256)`),
    `Ddl.embeddingCacheIndexes` (`last_hit_at`), and `reconcileEmbeddingCache`.
  - `KnowledgeStoreOptions` is unchanged.
- **`PostgresIngestionQueueStore` (`ToolUp.KnowledgeStores.Postgres`)**
  - Implements `IIngestionQueueStore` (`Name = "postgres"`) using atomic
    `FOR UPDATE SKIP LOCKED` lease acquisition, lease renewal (`RenewLease`),
    expired-lease reclamation after worker crash (`ReclaimExpired`), exponential
    retry backoff, dead-letter transitions (`ListDeadLetters`), scope-filtered
    depth/status metrics (`Metrics`), and DSR scope erasure (`EraseScope`).
- **`PostgresEmbeddingCache` (`ToolUp.KnowledgeStores.Postgres`)**
  - Implements `IEmbeddingCache`, `IEmbeddingCacheBatch`, and
    `IEmbeddingCacheLocality` (`Some EmbeddingCacheLocality.Shared`).
  - Encodes and decodes `halfvec` (or `vector`) payloads via `HalfvecBinaryCopy`
    with zero `Pgvector` NuGet dependency, performs batched multi-hash lookups
    (`TryGetBatch`) and `ON CONFLICT DO NOTHING` writes (`SetBatch`), and
    supports `last_hit_at` retention pruning (`PruneUnused`).
- **`KnowledgeStoresCompose` (`ToolUp.KnowledgeStores.Postgres`)**
  - `PostgresKnowledgeStackOptions`, `PostgresKnowledgeStack`,
    `create` / `createWithDataSource`, and `withPostgresKnowledgeStores` wire
    chunk storage, the durable ingestion queue, and the cross-replica embedding
    cache onto `RagOptions` over one shared `NpgsqlDataSource`.
- **`CachingEmbeddingProvider` (`ToolUp.RAG.Server`)**
  - Additive `IEmbeddingCacheBatch` optional capability probed by
    `GenerateEmbeddings` so network-backed caches resolve and persist batches in
    one round-trip. Existing `IEmbeddingCache` implementations keep their
    unchanged sequential path.
- **`RagConfigValidator` (`ToolUp.RAG.Server`)**
  - Multi-replica operator guidance for `team-mode-shared-embedding-cache` and
    `rag-ingestion-instance` now names `ToolUp.KnowledgeStores.Postgres`
    alongside Redis.

## Adopting in a multi-replica PostgreSQL deployment

```fsharp
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoresCompose
open ToolUp.RAG.Compose

let stack =
    KnowledgeStoresCompose.createWithDataSource
        sharedPostgresDataSource
        (PostgresKnowledgeStackOptions.forDimensions embedder.Dimensions)

let ragOptions =
    RagOptions.create providerFactory providerProfile embedder
    |> KnowledgeStoresCompose.withPostgresKnowledgeStores stack
```

Existing Redis companions (`ToolUp.IngestionQueues.Redis`,
`ToolUp.EmbeddingCaches.Redis`) and process-local defaults remain unchanged.
