# Migration — Phase 1632: `toolup kb migrate` CLI verb and `spec/` environment-profile registration for `ToolUp.KnowledgeStores.Postgres`

> **Valid as of SDK 0.54.0 and `server-app-host` 8.24.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. Existing blob and split-Postgres deployments continue to run unchanged until they adopt `ToolUp.KnowledgeStores.Postgres` or run `toolup kb migrate`. The composition profile moves additively from `server-app-host` 8.23 to `8.24`.

**Affected:** deployments migrating live Knowledge Base catalogs (`knowledge/index.json`), version ledgers (`versions.json`), narratives (`PersistentNarrativeStore`), and optional split-Postgres RAG tables (`toolup_rag_chunks` + `toolup_rag_fulltext`) into `ToolUp.KnowledgeStores.Postgres`; declarative hosts reading `spec/environment-profile.json`, `spec/registry.json`, and `spec/surface-binding.json`.

## What changes

- **Resumable `KnowledgeStoreMigration` engine (`ToolUp.KnowledgeStores.Postgres`).**
  - Migrates one or all scopes from `IBlobStorage` (`IndexStorage` + `PersistentNarrativeStore`, leaving raw uploaded binary originals untouched in `IBlobStorage`) and optional split-Postgres tables (`toolup_rag_chunks`, `toolup_rag_fulltext`) into `ToolUp.KnowledgeStores.Postgres` with **zero re-embedding API calls**.
  - Streams chunks in transactional pages via raw binary `COPY` (`NpgsqlConnection.BeginRawBinaryCopy` + `HalfvecBinaryCopy.CopyStream`), checkpoints per-scope progress in `toolup_kb_chunk_migration` for safe resumability, drops and rebuilds the partial HNSW index once after `COPY`, assesses `maintenance_work_mem` against the `~3.8 KB` per `halfvec(1536)` row sizing rule ahead of index construction, runs a post-copy count/hash/citation differential check (exiting non-zero naming every differing document, version, narrative, chunk, or citation ID without deleting source data), emits a `KnowledgeStoreMigrated` audit event to `IEventStore`, and supports a read-only `--dry-run` preview and `--verify` check.
- **`toolup kb migrate` CLI verb (`ToolUp.Cli`).**
  - Pure-BCL subcommand mirroring `toolup facts migrate`: invokes the deployment's composition root in `--operator-task kb-migrate` startup mode without binding a listener (`KnowledgeStoreMigrationCompose.withKbMigrateTask`).
  - Reads storage and PostgreSQL credentials exclusively from environment variables or the composed `ISecretStore` — connection strings and passwords are explicitly refused on CLI flags.
  - Prints per-scope document, version, narrative, chunk, and citation counts, `maintenance_work_mem` posture, differential verification verdict, and audit record ID.
- **Registered configuration keys (`ToolUp.Platform.Core`).**
  - `TOOLUP_KNOWLEDGE_STORE_SCHEMA` (`auto-migrate`, default, or `verify-only`; read by `KnowledgeSchemaMode.fromSetting`).
  - `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` (`halfvec`, default, or `vector`; read by `KnowledgeStoreSettings.embeddingStorageFromSetting`).
  - Unrecognised values refuse startup by name.
- **Composition and environment profile (`server-app-host` 8.24, format `0.2`).**
  - `spec/registry.json` and `spec/surface-binding.json` register `companionSelection.slot` token `knowledgeStore` (bound to `IKnowledgeCatalogStore`) and `configKnob.key` `KnowledgeStoreBackend` (`Blob`, default, or `Postgres`, bound to `KnowledgeStoresCompose.withPostgresKnowledgeStores`).
  - `spec/environment-profile.json` and `spec/composition-profile.md` register both config keys, declare the PostgreSQL + `pgvector` `relationalStore` demand selected by `knob:KnowledgeStoreBackend=Postgres` (carried by `TOOLUP_KNOWLEDGE_STORE_SCHEMA` and `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE`), and record the Redis-free multi-replica rule (`ReplicaCount > 1` RAG and Knowledge Base startup validators are satisfied on PostgreSQL + `pgvector` alone with zero Redis dependency).

## What to do

1. **Compose the unified stack and operator task in your server root:**

```fsharp skip=fragment
open ToolUp.KnowledgeStores.Postgres
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoresCompose
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreMigration

let stackOptions = PostgresKnowledgeStackOptions.fromEnv 1536
let stack = KnowledgeStoresCompose.create connectionString stackOptions
let catalog = KnowledgeStoresCompose.createCatalogForStack stack PostgresKnowledgeCatalogOptions.defaults
let narratives = KnowledgeStoresCompose.createNarrativeStoreForStack stack PostgresNarrativeStoreOptions.defaults

app
|> KnowledgeStoresCompose.withPostgresKnowledgeStackServices stack
|> KnowledgeStoresCompose.withPostgresKnowledgeCatalog catalog
|> KnowledgeStoresCompose.withPostgresNarrativeStore narratives
|> KnowledgeStoreMigrationCompose.withKbMigrateTask
```

2. **Preview a migration without writing to PostgreSQL:**

```bash
toolup kb migrate --project ./src/MyApp.Server --all-scopes --dry-run
```

3. **Stop ingestion writers, size `maintenance_work_mem` if the dry-run reports a disk spill, and run the migration:**

```bash
toolup kb migrate --project ./src/MyApp.Server --all-scopes --maintenance-work-mem-mb 1536
```

4. **Re-verify at any time without modifying target or source data:**

```bash
toolup kb migrate --project ./src/MyApp.Server --all-scopes --verify
```

Raw uploaded binary originals (PDF, DOCX, XLSX, notes) remain in `IBlobStorage` and are never copied into PostgreSQL or deleted by `toolup kb migrate`.
