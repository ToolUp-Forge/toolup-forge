# ToolUp.KnowledgeStores.Postgres

A PostgreSQL knowledge chunk store for `ToolUp.RAG`: the dense index, the keyword index and the citation edges of
every chunk in one table and its companion, read together.

`ToolUp.VectorStores.Pgvector` and `ToolUp.SparseIndices.Postgres` each hold a copy of every chunk's text and
metadata, and the retrieval pipeline asks each for a top k and applies its filter afterwards. This store holds each
chunk once: it is an `IVectorStore` and an `ISparseIndex` over the same rows, so a soft delete through either
interface hides the chunk from both legs. It is an `IFilteredRetrievalStore` for both legs, so the pipeline's slice
(its scopes, its required metadata and its origins) is a `WHERE` clause ahead of each top k, and a selective filter
fills the page instead of starving it. `HybridSearch` answers both legs, their reciprocal-rank fusion and the join
from each chunk's citations to the fact table in one statement, from one snapshot.

**Distributed-readiness: production-ready / distributed-ready.** Every replica reads and writes the one table and
the store holds no state between calls beyond its options. Server-only.

## Requirements

- PostgreSQL with the pgvector extension (the test pack runs against PostgreSQL 17 with pgvector 0.8): 0.7.0 or
  later for `halfvec` storage (the default), and 0.8.0 or later turns on the HNSW index's iterative scan for
  filtered searches.
- `AutoMigrate` creates the extension, the tables and their indexes; the role needs the rights that takes.

## Composition

```fsharp skip=fragment
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore

let options = KnowledgeStoreOptions.forDimensions 1536
let store = PostgresKnowledgeChunkStore.create connectionString options

rag
|> RagOptions.withVectorStore store
|> RagOptions.withSparseIndex store
```

The connection string comes from the deployment (`ISecretStore` / configuration); the store never reads environment
variables or configuration files itself. `createWithDataSource` takes an `NpgsqlDataSource` the caller owns, such as
the fact store's, and leaves it open when the store is disposed. Both validate the options and reconcile the schema
before returning, and raise `KnowledgeStoreException` naming what is wrong and the remedy.

## Options

`KnowledgeStoreOptions.forDimensions n` is the default for an `n`-dimensional embedding:

| Field | Default | What it decides |
|---|---|---|
| `ChunkTable` | `toolup_kb_chunk` | the chunk table |
| `CitationTable` | `toolup_kb_chunk_citation` | the citation edge table |
| `FactsTable` | `Some "toolup_facts"` | the fact store's table the citation join reads; `None` joins none |
| `Storage` | `Halfvec` | `halfvec` (2 bytes a component, HNSW up to 4,000 dimensions) or `vector` (4 bytes, 2,000) |
| `TextSearchConfiguration` | `english` | the configuration the keyword column is generated with |
| `HnswM`, `HnswEfConstruction` | 16, 64 | the HNSW index's build parameters |
| `SearchWidth` | 100 | `hnsw.ef_search`, set for each search's transaction alone |
| `CandidatePool` | 64 | each leg's candidates (at least the page size) |
| `RrfK` | 60 | the reciprocal-rank constant of `HybridSearch` |
| `ExactFallbackOnShortPage` | `true` | a dense page the index leaves short is answered again exactly |
| `CollectionKey` | `None` | a metadata key copied into the indexed `collection_id` column |
| `SchemaMode` | `AutoMigrate` | `VerifyOnly` checks the schema and creates nothing |
| `CommandTimeoutSeconds` | 0 | 0 keeps the data source's timeout |

Every table name must be a plain identifier; the store builds its statements from them.

## Schema

For the defaults at 1536 dimensions, `AutoMigrate` runs, in one transaction under an advisory lock:

```sql
CREATE EXTENSION IF NOT EXISTS vector;
CREATE TABLE IF NOT EXISTS toolup_kb_chunk (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    doc_id text NULL,
    ordinal integer NULL,
    parent_ordinal integer NULL,
    heading_path text[] NULL,
    collection_id text NULL,
    origin text NULL,
    content text NOT NULL,
    metadata jsonb NOT NULL DEFAULT '{}'::jsonb,
    tsv tsvector GENERATED ALWAYS AS (to_tsvector('english'::regconfig, content)) STORED,
    embedding halfvec(1536) NULL,
    is_searchable boolean NOT NULL DEFAULT true,
    deleted_at timestamptz NULL,
    PRIMARY KEY (scope, chunk_id)
);
CREATE INDEX IF NOT EXISTS toolup_kb_chunk_hnsw ON toolup_kb_chunk USING hnsw (embedding halfvec_cosine_ops)
    WITH (m = 16, ef_construction = 64) WHERE is_searchable AND deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS toolup_kb_chunk_tsv_gin ON toolup_kb_chunk USING gin (tsv) WHERE is_searchable AND deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS toolup_kb_chunk_collection_idx ON toolup_kb_chunk (scope, collection_id) WHERE is_searchable AND deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS toolup_kb_chunk_metadata_gin ON toolup_kb_chunk USING gin (metadata jsonb_path_ops) WHERE is_searchable AND deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS toolup_kb_chunk_tombstone_idx ON toolup_kb_chunk (scope, deleted_at) WHERE deleted_at IS NOT NULL;
CREATE TABLE IF NOT EXISTS toolup_kb_chunk_citation (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    ref_kind text NOT NULL CHECK (ref_kind IN ('fact', 'calc', 'fcst', 'mfact', 'view', 'knowledge', 'session')),
    ref_id text NOT NULL,
    table_id text NULL,
    run_id text NULL,
    root_hash text NULL,
    classification_set text[] NULL,
    PRIMARY KEY (scope, chunk_id, ref_kind, ref_id),
    CHECK ((table_id IS NULL) = (run_id IS NULL) AND (table_id IS NULL) = (root_hash IS NULL)
           AND (table_id IS NULL) = (classification_set IS NULL)),
    FOREIGN KEY (scope, chunk_id) REFERENCES toolup_kb_chunk (scope, chunk_id) ON DELETE CASCADE
);
```

The exact text for any options is `Ddl.chunkTable`, `Ddl.chunkIndexes` and `Ddl.citationTable`. Over a fact table
that has the `disclosure` column, it then builds the fact table's citation index, concurrently, outside the
transaction (the fact store builds the same index under the same name):

```sql
CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_cite_idx ON toolup_facts (scope, fact_id) INCLUDE (disclosure, is_head);
```

`VerifyOnly` checks the tables, the extension's version, that the embedding column has the configured type and width,
and that the keyword column is generated with the configured text-search configuration; a mismatch refuses
construction. A missing or INVALID fact index is reported through `Trace` and the join reads the heap.

Writing a chunk derives the columns from its id and metadata: `doc_id` and `ordinal` from a `{doc}:chunk:{n}` id,
`origin` from `_origin`, `collection_id` from `CollectionKey`, and the citation edges from `_factRefs`. A write never
tombstones: `_deletedAt` is the store's to set, and is read back from `deleted_at`. A batch of more than one chunk is
a binary `COPY` into a staging table and one `INSERT ... ON CONFLICT`.

## How a search is built

- **The slice is in each candidate query.** `scope = ANY(@scopes)`, the metadata containment test
  (`metadata @> @required`), the collection column and the origin column sit beside
  `is_searchable AND deleted_at IS NULL`, which every partial index carries. The origin test admits exactly the
  stamps `RetrievalFilter.admits` reads as an allowed origin (`originStamps`), and a row with no stamp. Tags and time
  ranges are not pushed down: `RetrievalFilter` carries neither.
- **The nearest-neighbour `ORDER BY ... LIMIT` is alone in its query**, so the HNSW index returns the candidates
  itself. Ranks are numbered outside it.
- **The keyword leg runs the query's conjunction first** (`websearch_to_tsquery`), and the disjunction of its lexemes
  only while the conjunction holds fewer than the pool. Both rank with `ts_rank_cd`. Each lexeme is quoted for the
  `tsquery` syntax, so no query text can inject an operator.
- **The text is read for the page alone.** Only keys and scores pass through the candidates and the fusion; `content`
  and `metadata` are read after the page's `LIMIT`.
- **Each search is its own read-only transaction**, which sets `hnsw.ef_search` and, on pgvector 0.8 on,
  `hnsw.iterative_scan` for itself alone.

Equal scores are ordered by `VectorScope`'s order, then scope key and chunk id, byte order, so a page is the same on
every replica.

## Hybrid search and citations

`HybridSearch { Filter; Vector; Text; TopK; FactScope }` returns, for each page entry, its fused score (the sum of
`1 / (RrfK + rank)` over the legs that ranked it), its rank in each leg, and every reference it cites. For a cited
Fact the join reads the fact row in `FactScope` (the caller's `ResolvedScope.ScopeId`; `None` reads none):
`Absent`, or `Present` with whether it is still the head of its lineage and its classification. A citation of a
view point or a delegated row may carry a table-run watermark (`WriteCitations`), which a later upsert keeps while
the chunk still cites it.

`CitationAdmission.admit` keeps the hits whose every citation is disclosable, fail-closed: an absent fact is
`Unresolved`, a superseded one `Superseded`, a watermarked citation is judged by its run's classifications, and
everything else by the composed `ICitationDisclosureGate` through `CitationDisclosure.judge`, so a kind the gate
cannot judge is never disclosable.

## Isolation, deletes and erasure

`scope` leads every key and is a predicate of every statement but `ListScopes`. The citation join reads only the
edges of the searched scopes and only the fact rows of the named fact scope: a citation of a fact in another fact
scope reads as absent.

`DeleteChunk` (through either interface) sets `deleted_at`; a repeated delete keeps the first stamp, `RestoreChunk`
clears it, and `Vacuum` hard-deletes tombstones older than its cut-off, their edges with them. A keyword write keeps
the row's embedding while the text is unchanged and clears it otherwise. `ISparseIndex.Erase` hard-deletes every row
of the scope whose text or metadata holds the subject, tombstones included; `IVectorStore.Erase` follows
`eraseSubject`.

## Configuration keys

Two optional protective environment variables configure the unified stack via `PostgresKnowledgeStackOptions.fromEnv`:

| Variable | Values | Default | Effect |
|---|---|---|---|
| `TOOLUP_KNOWLEDGE_STORE_SCHEMA` | `auto-migrate`, `verify-only` | `auto-migrate` | Controls schema reconciliation (`KnowledgeSchemaMode.fromSetting`). Under `verify-only`, tables and extensions are checked without issuing DDL. |
| `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` | `halfvec`, `vector` | `halfvec` | Controls pgvector column precision (`KnowledgeStoreSettings.embeddingStorageFromSetting`). |

Unrecognised values refuse startup by name. Connection strings and credentials are never read from CLI flags; supply them from `ISecretStore` or deployment configuration at compose time.

## Migrating existing deployments (`toolup kb migrate`)

`KnowledgeStoreMigration` migrates live Knowledge Base catalogs (`knowledge/index.json`, `versions.json`, `chunk-hashes.json`), blob narratives (`PersistentNarrativeStore`), and optional split-Postgres RAG tables (`toolup_rag_chunks`, `toolup_rag_fulltext`) into `ToolUp.KnowledgeStores.Postgres` with zero re-embedding API calls while leaving raw uploaded binary originals in `IBlobStorage`.

1. Register `KnowledgeStoresCompose.withPostgresKnowledgeStackServices`, `withPostgresKnowledgeCatalog`, `withPostgresNarrativeStore`, and `KnowledgeStoreMigrationCompose.withKbMigrateTask` in your composition root.
2. Run a read-only dry run to inspect per-scope counts and `maintenance_work_mem` sizing (`~3.8 KB` per `halfvec(1536)` row ahead of post-`COPY` HNSW creation):

```bash
toolup kb migrate --project ./src/MyApp.Server --all-scopes --dry-run
```

3. Stop ingestion writers and execute the resumable binary-`COPY` migration (passing `--maintenance-work-mem-mb <n>` if the dry run warns of disk spill):

```bash
toolup kb migrate --project ./src/MyApp.Server --all-scopes
```

Each scope checkpoints per-page progress in `toolup_kb_chunk_migration`, rebuilds the partial HNSW index after `COPY`, verifies document/version/narrative/chunk/citation parity (exiting non-zero naming every mismatched ID without deleting source data), and appends a `KnowledgeStoreMigrated` audit event to `IEventStore`.

## Dependencies

`Npgsql` and the platform's server packages. No vendor SDK.

## Testing

`ToolUp.KnowledgeStores.Postgres.Tests` runs the structural tests with no database, and the live tests against the
server `TOOLUP_PGVECTOR_CONNECTION_STRING` names (Pending without it): the vector store, batch write (for halfvec and
vector storage), keyword index and scored pipeline contracts, the filter pushdown laws, halfvec and vector parity, the hybrid statement's citation join, and
its plans read with `EXPLAIN` after `VACUUM ANALYZE`.
