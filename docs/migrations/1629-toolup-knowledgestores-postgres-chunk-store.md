# A PostgreSQL knowledge chunk store: one row per chunk, filters ahead of the top k

**Stability:** additive. A new package, `ToolUp.KnowledgeStores.Postgres` (version group `knowledge-stores`,
`0.1.0-alpha`), and two additive members on `ToolUp.FactStores.Postgres`. No member was removed or changed in
shape. One behaviour changes for deployments of `PostgresFactStore` with `AutoMigrate`: start-up builds one more
index on the fact table, concurrently.

## What changed

**The new store.** `PostgresKnowledgeChunkStore` holds each chunk once, in one table, with its keyword column
generated from its text and its embedding in a `halfvec` (or `vector`) column under a partial HNSW index. It is
both legs of hybrid retrieval:

- an `IVectorStore` (with `IVectorStoreBatch`) and an `ISparseIndex` (with `ISparseIndexBatch` and
  `ISparseIndexLifecycle`) over the same rows, so a soft delete through either interface hides the chunk from
  both, and a keyword write of changed text drops the embedding that described the old text;
- an `IFilteredRetrievalStore` for both legs, so the retrieval pipeline's scopes, required metadata and origins
  are a `WHERE` clause inside each candidate query. With 10 matching rows in 1,000, a filtered page holds the 10,
  where a filter applied after a 64-row pool held none;
- `HybridSearch`, which answers both legs, their reciprocal-rank fusion and the join from each page entry's
  citation edges to the fact table in one statement, from one REPEATABLE READ snapshot. `CitationAdmission.admit`
  keeps the entries whose every citation is disclosable: a cited fact the join found absent (or in another fact
  scope) is `Unresolved`, one no longer the head of its lineage `Superseded`, a citation carrying a table-run
  watermark is judged by the run's classifications, and every other citation by the composed
  `ICitationDisclosureGate`.

A batch write is a binary `COPY` into a staging table (the embedding encoded as `halfvec_recv` reads it) and one
`INSERT ... ON CONFLICT`. Each search sets `hnsw.ef_search`, and on pgvector 0.8 on `hnsw.iterative_scan`, for its
own transaction alone, and a dense page the index leaves short is answered again exactly.

**The fact store's citation index.** `PostgresFactStore` with `AutoMigrate` now builds, after adding the row read's
columns:

```sql
CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_cite_idx ON toolup_facts (scope, fact_id) INCLUDE (disclosure, is_head);
```

`CONCURRENTLY`, so a populated table keeps taking writes while it builds; a build that fails is reported through
`Trace` and the store starts. The index is keyed as the primary key is, so the planner may answer a lookup by id through
either; both probe one row by key. Each fact write maintains one more B-tree. `Sql.citationIndex` and `Sql.citationIndexName` name the statement and the index.
The knowledge store builds the same index under the same name when it is composed over the fact table. The
test pack reads the hybrid statement's plan after `VACUUM ANALYZE`: the cited facts are an `Index Only Scan`
of this index with `Heap Fetches: 0`, and the dense candidates an `Index Scan` of the HNSW index under the `LIMIT`.

**CI.** The `postgres-live` job runs `pgvector/pgvector:pg17`, pinned by the digest `compose.parity.yml` pins, in
place of `postgres:16`, sets `TOOLUP_PGVECTOR_CONNECTION_STRING` beside `TOOLUP_TEST_POSTGRES`, and runs the new
pack's `PostgresKnowledgeChunkStore (live)` list (gate row `KnowledgeStores.Postgres`) with a floor of 67 passed.

**Batch writes have a contract pack.** `IVectorStoreBatchContract` pins what `IVectorStoreBatch` promises: a batch
leaves the store as the same upserts made one at a time would. It is bound to the pgvector store and to this store
(halfvec and vector storage); a third-party vector store that implements the seam can bind it the same way.

## What to do

Nothing, to keep what you have. To use the store:

```fsharp skip=fragment
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore

let store = PostgresKnowledgeChunkStore.create connectionString (KnowledgeStoreOptions.forDimensions 1536)

rag
|> RagOptions.withVectorStore store
|> RagOptions.withSparseIndex store
```

The server needs the pgvector extension (0.7.0 or later for the default `halfvec` storage). The store's chunks are
its own: it does not read an existing `ToolUp.VectorStores.Pgvector` or `ToolUp.SparseIndices.Postgres` table, so
moving to it is a re-index. Compose it with `createWithDataSource` over the fact store's data source to have
`HybridSearch` read the fact table; `FactsTable` names it (`toolup_facts` by default, `None` for no join).

A `PostgresFactStore` deployment with `SchemaMode = VerifyOnly` builds the citation index out of band with the
statement above. On a large fact table under `AutoMigrate`, the start-up that builds it waits for transactions
already open, as the span index's does.

## Not covered

- **The retrieval pipeline does not call `HybridSearch`.** It drives the store through the vector and keyword
  interfaces and their filtered searches, two statements and two snapshots, and fuses in process. Routing it
  through the single-statement path needs a seam on the pipeline, which this change does not add.
- **Tags and time ranges are not pushed down.** `RetrievalFilter` carries scopes, required metadata and origins
  only; the store pushes down what the filter carries, and offers a collection column where `CollectionKey` names
  a metadata key.
- **No migration from the existing stores' tables.**
