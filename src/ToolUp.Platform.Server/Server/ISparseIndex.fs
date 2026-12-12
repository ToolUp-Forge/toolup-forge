module ToolUp.Platform.Infra.ISparseIndex

open System
open ToolUp.Platform

open ToolUp.Platform.VectorKnowledgeTypes

/// Sparse (lexical) retrieval index. Sibling to `IVectorStore`; together they
/// support hybrid retrieval. Implementations are companion packages under
/// `src/SparseIndices/` (e.g. `ToolUp.SparseIndices.Postgres`, which holds
/// the index in the database so it is the same on every replica); the
/// in-process default is `ToolUp.RAG.InMemoryBM25Index`. A composition picks
/// one with `RagOptions.withSparseIndex` / `withAnalyzedSparseIndex`, or
/// none with `withoutSparseIndex`.
///
/// `VectorMatch.Score` is on the implementation's own scale — BM25 for the
/// in-process default (typically [0, ~20]), the database's ranking function
/// for a database-backed one. The retrieval pipeline does not assume scores
/// are bounded, normalised or comparable across implementations —
/// Reciprocal Rank Fusion treats sparse and dense scores rank-wise, not
/// absolutely — so what an implementation changes is the ORDER it ranks in.
///
/// **Ordering.** Results are sorted by score descending, and equal scores by
/// `(Scope, ChunkId)` ascending (`VectorScope`'s structural order, then the
/// ordinal chunk id), so a tie never depends on hash or storage order. The
/// `ISparseIndexContract` pack pins this, with scope isolation and delete
/// semantics, for every implementation.
///
/// Scope semantics are identical to `IVectorStore`: chunks in one scope are
/// never accessible from another. `IRetrievalPipeline` validates `AccessContext`
/// before any call here; direct callers are responsible for their own access
/// enforcement.
///
/// Portability rules:
/// 1. Identity by value — `chunkId: string`, `scope: VectorScope`
/// 2. Async at every boundary
/// 3. No callback / supervision hooks
/// 4. Stateless between calls (each operation parameterised fully)
/// 5. No cross-scope ordering promises (results ranked by score within search)
/// 6. Precision: term-level lexical matching, deterministic given the same corpus
type ISparseIndex =
    /// Index or replace a chunk's lexical representation. Idempotent on
    /// `(scope, chunkId)`. The implementation tokenises `chunk.Content`;
    /// the caller does not pre-tokenise. Re-upserting a tombstoned chunk
    /// clears its tombstone so it is live again.
    abstract Upsert: scope: VectorScope -> chunkId: string -> chunk: TextChunk -> Async<unit>

    /// Find the highest-scoring chunks for a free-text query within the
    /// given scopes. Results are returned in descending score order.
    /// Implementations should cap the candidate pool to `topK`.
    abstract Search: scopes: VectorScope list -> query: string -> topK: int -> Async<VectorMatch list>

    /// Hard-delete all chunks (live and tombstoned) belonging to `scope`.
    abstract DeleteByScope: scope: VectorScope -> Async<unit>

    /// Delete a single chunk by its stable id within a scope. Implementations
    /// that also implement `ISparseIndexLifecycle` tombstone-delete the chunk
    /// (invisible to `Search`, restorable via `RestoreChunk` until `Vacuum`);
    /// implementations without `ISparseIndexLifecycle` hard-delete immediately.
    abstract DeleteChunk: scope: VectorScope -> chunkId: string -> Async<unit>

    /// Data-subject erasure over the lexical index. Hard-deletes every chunk
    /// in `scope` (including any tombstoned rows) that names the subject (same
    /// matching contract as `IVectorStore.eraseSubject`: the subject id appears
    /// in `Content` or in any metadata value) and ensures any persisted
    /// snapshot no longer contains the erased text. `dryRun = true` reports
    /// the affected count without deleting. Erasure always hard-deletes so
    /// erased records can never be restored via `RestoreChunk`.
    abstract Erase:
        scope: VectorScope * subjectUserId: UserId * policy: ToolUp.Platform.ErasurePolicy * dryRun: bool ->
            Async<Result<ToolUp.Platform.ErasureSummary, ToolUp.Platform.ErasureError>>

/// Optional batched write surface, separate from `ISparseIndex` so the core
/// interface gains no member and no existing implementation (in-tree or
/// downstream) breaks. An index that can write or delete many chunks in one
/// round-trip implements it beside `ISparseIndex`; callers reach it through
/// `SparseIndexBatch.upsertBatch` / `SparseIndexBatch.deleteBatch`, which probe
/// for it and fall back to one `Upsert` / `DeleteChunk` per chunk.
///
/// Single-scope by construction: one call mutates exactly one `scope`, so a
/// batch never widens a caller's reach across scopes.
type ISparseIndexBatch =
    /// Index or replace every `(chunkId, chunk)` in `chunks` within `scope`,
    /// with the per-chunk semantics of `ISparseIndex.Upsert`: idempotent on
    /// `(scope, chunkId)`, clears any tombstone, and — for a chunk id repeated
    /// inside the batch — the later entry wins, exactly as sequential upserts
    /// would leave it. Implementations write the batch in a number of
    /// statements that does not depend on its size; an empty batch writes
    /// nothing.
    abstract UpsertBatch: scope: VectorScope -> chunks: (string * TextChunk) list -> Async<unit>

    /// Delete every chunk id in `chunkIds` within `scope`, with the per-chunk
    /// semantics of `ISparseIndex.DeleteChunk` (tombstone-deleting when the
    /// index also implements `ISparseIndexLifecycle`, hard-deleting otherwise).
    /// Implementations delete the batch in a number of statements that does not
    /// depend on its size; an empty batch writes nothing.
    abstract DeleteBatch: scope: VectorScope -> chunkIds: string list -> Async<unit>

/// Helpers that probe `ISparseIndex` for `ISparseIndexBatch` and fall back to
/// per-chunk calls when the implementation does not support batching.
[<RequireQualifiedAccess>]
module SparseIndexBatch =
    /// `true` when `index` implements `ISparseIndexBatch`.
    let supportsBatch (index: ISparseIndex) : bool = box index :? ISparseIndexBatch

    /// Index `chunks` into `scope` through `ISparseIndexBatch.UpsertBatch` when
    /// `index` implements it, else one `ISparseIndex.Upsert` per chunk, in
    /// order.
    let upsertBatch (index: ISparseIndex) (scope: VectorScope) (chunks: (string * TextChunk) list) : Async<unit> =
        match chunks with
        | [] -> async.Return()
        | _ ->
            match box index with
            | :? ISparseIndexBatch as batch -> batch.UpsertBatch scope chunks
            | _ -> async {
                for chunkId, chunk in chunks do
                    do! index.Upsert scope chunkId chunk
              }

    /// Delete `chunkIds` from `scope` through `ISparseIndexBatch.DeleteBatch`
    /// when `index` implements it, else one `ISparseIndex.DeleteChunk` per
    /// chunk id, in order.
    let deleteBatch (index: ISparseIndex) (scope: VectorScope) (chunkIds: string list) : Async<unit> =
        match chunkIds with
        | [] -> async.Return()
        | _ ->
            match box index with
            | :? ISparseIndexBatch as batch -> batch.DeleteBatch scope chunkIds
            | _ -> async {
                for chunkId in chunkIds do
                    do! index.DeleteChunk scope chunkId
              }

/// Optional tombstone, restore, and vacuum lifecycle surface, separate from
/// `ISparseIndex` so the core interface gains no member and no existing
/// implementation breaks. An index implementing this interface performs a
/// soft-delete (tombstone) on `ISparseIndex.DeleteChunk` and
/// `ISparseIndexBatch.DeleteBatch`, hides tombstoned rows from `Search`,
/// restores them on `RestoreChunk`, and physically removes tombstones older
/// than a cutoff on `Vacuum`.
///
/// Data-subject erasure (`ISparseIndex.Erase`) and scope wipes
/// (`ISparseIndex.DeleteByScope`) always hard-delete — including any
/// tombstoned rows — so erased records never reappear.
type ISparseIndexLifecycle =
    /// Remove the tombstone from `chunkId` in `scope` so it is once again
    /// visible to `Search`. No-op when the chunk is already live, was never
    /// indexed, was vacuumed, or was hard-erased.
    abstract RestoreChunk: scope: VectorScope -> chunkId: string -> Async<unit>

    /// Hard-delete every chunk in `scope` whose tombstone timestamp is
    /// strictly older than `olderThan`. Returns the number of tombstoned
    /// chunks physically removed.
    abstract Vacuum: scope: VectorScope -> olderThan: DateTimeOffset -> Async<int>

/// Helpers that probe `ISparseIndex` for `ISparseIndexLifecycle` and fall back
/// to no-op defaults when the implementation does not support tombstones.
[<RequireQualifiedAccess>]
module SparseIndexLifecycle =
    /// `true` when `index` implements `ISparseIndexLifecycle`.
    let supportsLifecycle (index: ISparseIndex) : bool = box index :? ISparseIndexLifecycle

    /// Restore a tombstoned chunk when `index` implements
    /// `ISparseIndexLifecycle`, else no-op.
    let restoreChunk (index: ISparseIndex) (scope: VectorScope) (chunkId: string) : Async<unit> =
        match box index with
        | :? ISparseIndexLifecycle as lifecycle -> lifecycle.RestoreChunk scope chunkId
        | _ -> async.Return()

    /// Purge tombstones older than `olderThan` when `index` implements
    /// `ISparseIndexLifecycle`, else return `0`.
    let vacuum (index: ISparseIndex) (scope: VectorScope) (olderThan: DateTimeOffset) : Async<int> =
        match box index with
        | :? ISparseIndexLifecycle as lifecycle -> lifecycle.Vacuum scope olderThan
        | _ -> async.Return 0

/// The keyword index's twin of `IVectorStoreLocality`: where this index's
/// postings live, as the index itself declares it. It reuses
/// `VectorIndexLocality` (the question and its two answers are the same for
/// a lexical index as for a vector index) and is a SEPARATE interface from
/// `ISparseIndex` for the same reason the vector one is separate from
/// `IVectorStore`: the core interface gains no member, and no existing
/// implementation breaks.
///
/// A decorator forwards the declaration of the index it wraps
/// (`member _.IndexLocality = SparseIndexLocality.declared inner`). An index
/// that declares nothing reads as not in-process (GP 11).
type ISparseIndexLocality =
    /// Where this index's postings live: `Some` for an index that knows,
    /// `None` for a decorator over an index that declares nothing.
    abstract IndexLocality: ToolUp.Platform.Infra.IVectorStore.VectorIndexLocality option

/// The probe for the keyword-index locality declaration.
[<RequireQualifiedAccess>]
module SparseIndexLocality =
    /// The locality `index` declares, or `None` when it implements no
    /// `ISparseIndexLocality`.
    let declared (index: ISparseIndex) : ToolUp.Platform.Infra.IVectorStore.VectorIndexLocality option =
        match box index with
        | :? ISparseIndexLocality as declaring -> declaring.IndexLocality
        | _ -> None

    /// `true` only when `index` declares its postings `InProcess`. An
    /// undeclared index is `false` (see `ISparseIndexLocality`).
    let isInProcess (index: ISparseIndex) : bool =
        declared index = Some ToolUp.Platform.Infra.IVectorStore.VectorIndexLocality.InProcess