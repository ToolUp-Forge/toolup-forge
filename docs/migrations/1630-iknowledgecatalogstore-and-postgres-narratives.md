# `IKnowledgeCatalogStore` seam, PostgreSQL document/version catalog, and `PostgresNarrativeStore`

`ToolUp.KnowledgeBase.Server` now extracts an additive `IKnowledgeCatalogStore`
seam with the existing JSON-blob `IndexStorage` adapted as its zero-Postgres
default (`BlobKnowledgeCatalogStore`), and `ToolUp.KnowledgeStores.Postgres`
adds `PostgresKnowledgeCatalogStore` (`toolup_kb_document` and
`toolup_kb_document_version`) and `PostgresNarrativeStore` (`toolup_narratives`,
implementing `INarrativeStore` and `IIndexedNarrativeStaleQuery`). Raw uploaded
binary originals (PDF, DOCX, XLSX, raw note markdown) remain in `IBlobStorage`
(or `IDataObjectStore` when object retention is composed).

## What is new (additive)

- **`IKnowledgeCatalogStore` (`ToolUp.KnowledgeBase.Server`)**
  - New `KnowledgeBase.ServerKnowledgeCatalogStore` module defining
    `IKnowledgeCatalogStore`, `CatalogReadError`, `CatalogTemporalWindow`,
    `CatalogConcurrencyOutcome`, `ProvenanceUpsertOutcome`, and
    `withKnowledgeCatalogStore` (re-exported on `KnowledgeBase.Server`).
  - Covers document head upsert/read/status/tag transitions, optimistic
    concurrency (`CompareAndSwapDocument`), provenance-key deduplication
    (`UpsertByProvenance`, `FindByProvenance`), content-hash and filename
    lookups (`FindByContentHash`, `FindByFileName`), immutable version ledger
    entries (`AppendVersion`, `ListVersions`), differential `chunk_sha256`
    manifests (`GetChunkHashes`, `SaveChunkHashes`), soft-delete and retention
    purge (`SoftDeleteDocuments`, `PurgeSoftDeletedBefore`, `PurgeDocuments`),
    and per-scope erasure (`EraseScope`).
  - `BlobKnowledgeCatalogStore` in `KnowledgeBase.ServerIndexStorage` adapts
    the existing `knowledge/index.json` + sidecar blobs as the zero-Postgres
    default. Both backends pass the shared `IKnowledgeCatalogStoreContract`
    pack.
  - `KnowledgeBase.Server` API handlers (`Documents`, `Narrative`,
    `NarrativeIngestor`, `Notes`), `RetentionSweep` (`sweepScopeWithCatalog`),
    `IngestionObserver` (`makeIngestionStatusObserverWithCatalog`), `Inventory`,
    `PlatformAdmin`, and `KnowledgeCollections` route through the composed
    `IKnowledgeCatalogStore` without changing the public `KnowledgeApiDeps`
    record constructor.
- **`IIndexedNarrativeStaleQuery` (`ToolUp.Platform.Server`)**
  - Additive optional capability interface in `ToolUp.Platform.Compose`.
    `NarrativeSupersession.findStaleNarratives` dispatches to it when supported
    so staleness sweeps run as a single indexed query instead of `List` + `N`
    full-document `Get` downloads, while keeping the fallback intact for
    `InMemoryNarrativeStore` and `PersistentNarrativeStore`.
- **`KnowledgeStoreSchema` (`ToolUp.KnowledgeStores.Postgres`)**
  - `PostgresKnowledgeCatalogOptions` (`DocumentTable = "toolup_kb_document"`,
    `VersionTable = "toolup_kb_document_version"`, `SchemaMode = AutoMigrate`)
    with `validate`, `Ddl.documentTable`, `Ddl.documentIndexes` (including the
    partial unique index on `(scope, provenance_module, provenance_key) WHERE
    provenance_module IS NOT NULL AND deleted_at IS NULL`), `Ddl.versionTable`
    (carrying bitemporal `as_of_ticks`, `valid_from_ticks`, `valid_to_ticks`,
    and `superseded_at_ticks`), `Ddl.versionIndexes`, and `reconcileCatalog`.
  - `PostgresNarrativeStoreOptions` (`TableName = "toolup_narratives"`,
    `RetentionPolicy = NarrativeRetentionPolicy.defaults`,
    `SchemaMode = AutoMigrate`) with `validate`, `Ddl.narrativeTable`,
    `Ddl.narrativeIndexes` (`(scope, published_at_ticks DESC, narrative_id DESC)`,
    `(scope, provenance_module, provenance_key)`, GIN `tags`, and GIN
    `cited_fact_ids`), and `reconcileNarratives`.
  - Existing `KnowledgeStoreOptions` and `PostgresKnowledgeStackOptions`
    records are unchanged.
- **`PostgresKnowledgeCatalogStore` (`ToolUp.KnowledgeStores.Postgres`)**
  - Implements `IKnowledgeCatalogStore` over `toolup_kb_document` and
    `toolup_kb_document_version` with synchronous startup reconciliation,
    partial-unique provenance dedup, row-level optimistic concurrency, and
    differential `chunk_sha256` storage.
- **`PostgresNarrativeStore` (`ToolUp.KnowledgeStores.Postgres`)**
  - Implements `INarrativeStore` and `IIndexedNarrativeStaleQuery` over
    `toolup_narratives` so `List`, `ListByTag`, `ReplaceLatest`, and
    `findStaleNarratives` execute as single indexed queries without downloading
    `document_json`.
  - `PostgresNarrativeStore.publishToKnowledgeBaseAtomic` coordinates one
    shared-connection PostgreSQL transaction across `PostgresNarrativeStore`,
    `PostgresKnowledgeCatalogStore`, and `PostgresKnowledgeChunkStore`, rolling
    back all five tables on any chunk, citation, or provenance failure.
- **`KnowledgeStoresCompose` (`ToolUp.KnowledgeStores.Postgres`)**
  - Adds `createCatalogForStack`, `createNarrativeStoreForStack`,
    `withPostgresKnowledgeCatalog`, and `withPostgresNarrativeStore`.

## Adopting in a PostgreSQL deployment

```fsharp
open ToolUp.KnowledgeStores.Postgres
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

let catalog =
    PostgresKnowledgeCatalogStore.createWithDataSource
        sharedPostgresDataSource
        PostgresKnowledgeCatalogOptions.defaults

let narratives =
    PostgresNarrativeStore.createWithDataSource
        sharedPostgresDataSource
        PostgresNarrativeStoreOptions.defaults

let app =
    serverApp
    |> KnowledgeStoresCompose.withPostgresKnowledgeCatalog catalog
    |> KnowledgeStoresCompose.withPostgresNarrativeStore narratives
```

Zero-Postgres deployments require no changes and continue running on
`BlobKnowledgeCatalogStore` (`knowledge/index.json`) and `InMemoryNarrativeStore`
/ `PersistentNarrativeStore`.
