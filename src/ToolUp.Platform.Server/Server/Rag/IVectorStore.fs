module ToolUp.Platform.Infra.IVectorStore

open ToolUp.Platform

open System
open ToolUp.Platform.VectorKnowledgeTypes

/// Persistent storage for embedded text chunks. Implementations are companion
/// packages under `src/VectorStores/`; the interface carries no store-specific
/// types or dependencies.
///
/// All operations are scope-aware — chunks in one scope are never accessible
/// from another. `IRetrievalPipeline` validates `AccessContext` permissions
/// before calling any method; direct callers are responsible for their own
/// access enforcement.
///
/// **Soft-delete contract.** `DeleteChunk` is a tombstone write
/// — it stamps the chunk's metadata with `_deletedAt` (ISO 8601 UTC) but
/// keeps the underlying entry. `Search` filters tombstoned chunks; `ListChunks`
/// honours an explicit include-deleted flag for re-embedding workflows;
/// `RestoreChunk` removes the tombstone within the retention window;
/// `Vacuum` hard-deletes entries whose tombstones predate `olderThan`.
/// `DeleteByScope` continues to hard-delete every chunk in the scope —
/// the scope-level operation is a configuration-grade reset, not a
/// recoverable one.
///
/// Satisfies the portability rules:
/// 1. Identity by value — `chunkId: string`, `scope: VectorScope`
/// 2. Async at every boundary
/// 3. No callback/supervision hooks
/// 4. Stateless between calls
/// 5. No cross-scope ordering promises (results ranked by score)
type IVectorStore =
    /// Store or replace a chunk. Idempotent on `(scope, chunkId)` — re-upserting
    /// with the same id replaces the previous vector and metadata. If the
    /// chunk was previously tombstoned, `Upsert` clears the tombstone — the
    /// new content supersedes the old whether or not it's been vacuumed.
    abstract Upsert: scope: VectorScope -> chunkId: string -> vector: float32 array -> chunk: TextChunk -> Async<unit>

    /// Find the nearest chunks to `query` within the given scopes. Results are
    /// returned in descending score order. When multiple scopes are provided,
    /// results from all scopes are merged before ranking. Tombstoned chunks
    /// are filtered out.
    abstract Search: scopes: VectorScope list -> query: float32 array -> topK: int -> Async<VectorMatch list>

    /// Enumerate every chunk in `scope` for administrative workloads
    /// (re-embedding, vacuum, audit). Returns `(chunkId, TextChunk)` pairs.
    /// `includeDeleted = false` skips tombstoned chunks (default for re-embed
    /// scans); `true` returns them so callers can decide what to do based on
    /// `Metadata["_deletedAt"]`.
    abstract ListChunks: scope: VectorScope -> includeDeleted: bool -> Async<(string * TextChunk) list>

    /// Tombstone-delete a single chunk by its stable id within a scope.
    /// The chunk's metadata gains `_deletedAt = <ISO 8601 UTC>`; the entry
    /// remains in the store, filtered from `Search`, until `Vacuum`
    /// hard-removes it past the retention window.
    abstract DeleteChunk: scope: VectorScope -> chunkId: string -> Async<unit>

    /// Remove the `_deletedAt` tombstone from a chunk so it is once again
    /// visible to `Search`. Call this within the configured retention
    /// window — past `Vacuum`, the entry is gone and `RestoreChunk` is
    /// a no-op.
    abstract RestoreChunk: scope: VectorScope -> chunkId: string -> Async<unit>

    /// Hard-delete every chunk in `scope` whose `_deletedAt` tombstone is
    /// older than `olderThan`. Returns the number of entries purged.
    /// Non-tombstoned chunks are untouched.
    abstract Vacuum: scope: VectorScope -> olderThan: DateTimeOffset -> Async<int>

    /// Hard-delete all chunks belonging to `scope`. Used when a team's
    /// knowledge base is cleared or a team is deleted. Bypasses tombstone
    /// semantics — there is no recovery from `DeleteByScope`.
    abstract DeleteByScope: scope: VectorScope -> Async<unit>

    /// List the scopes the store currently has chunks for (visible or
    /// tombstoned). Used by `ReembeddingService` to enumerate work after
    /// a model swap; allows the service to operate without requiring the
    /// composing app to enumerate scopes itself. The shipped
    /// in-memory stores (`InMemoryVectorStore`, `HnswVectorStore`) lazy-load
    /// scopes but list the persisted ones as well as the loaded ones, so a
    /// cold scope is enumerated after a restart; an implementation that
    /// cannot enumerate its persisted scopes may still return only the
    /// scopes it has loaded.
    abstract ListScopes: unit -> Async<VectorScope list>

    /// GDPR Article 17 erasure surface. Erase (or
    /// tombstone) every chunk in `scope` whose `Content` or a
    /// `Metadata` value names `subjectUserId`, per `policy`:
    ///
    ///  - `HardDelete` — `DeleteChunk` each match then `Vacuum`
    ///    (`olderThan = now`) to physically purge it. The
    ///    scope-wide vacuum also purges any other tombstones already
    ///    past the threshold — acceptable, since those were already
    ///    soft-deleted; documented collateral of using the store's
    ///    own retention primitive.
    ///  - `Tombstone` / `RetainPerCompliance` — `DeleteChunk` each
    ///    match (soft-delete: filtered from `Search`, purged at the
    ///    store's normal vacuum cadence). Vector chunks are derived
    ///    KB content, not the audit fabric, so neither refuses.
    ///
    /// **Subject match.** A chunk names the subject when its
    /// `Content` or any `Metadata` value contains `subjectUserId`.
    /// Blank subject is a zero-count no-op.
    ///
    /// **Scope isolation (GP 4).** Only chunks in the supplied
    /// `scope` are touched — another scope's chunks are unreachable.
    ///
    /// `dryRun = true` counts matches without mutating. Default
    /// implementations delegate to `IVectorStore.eraseSubject`
    /// (ListChunks + DeleteChunk / Vacuum over this same interface).
    /// Portability audit (GP 12): identity by value, async at
    /// boundary, failure as `ErasureError`, stateless, single-scope,
    /// precision declared above.
    abstract Erase:
        scope: VectorScope * subjectUserId: UserId * policy: ToolUp.Platform.ErasurePolicy * dryRun: bool ->
            Async<Result<ToolUp.Platform.ErasureSummary, ToolUp.Platform.ErasureError>>

/// Shared default for `IVectorStore.Erase`. Expressed purely in terms
/// of `ListChunks` + `DeleteChunk` / `Vacuum` so every concrete store
/// (in-memory, HNSW, future companions) delegates to it in one line
/// and gets identical, contract-correct behaviour.
let eraseSubject
    (store: IVectorStore)
    (scope: VectorScope)
    (subjectUserId: string)
    (policy: ToolUp.Platform.ErasurePolicy)
    (dryRun: bool)
    : Async<Result<ToolUp.Platform.ErasureSummary, ToolUp.Platform.ErasureError>> =
    async {
        if ToolUp.Platform.Erasure.isBlankSubject subjectUserId then
            return
                Result.Ok {
                    HandlerName = "vector-store"
                    RecordsAffected = 0
                    Note = Some "blank subject — no-op"
                }
        else
            let! chunks = store.ListChunks scope false

            let namesSubject (c: TextChunk) =
                c.Content.Contains subjectUserId
                || (c.Metadata |> Map.exists (fun _ v -> v.Contains subjectUserId))

            let matched =
                chunks
                |> List.choose (fun (cid, c) -> if namesSubject c then Some cid else None)

            if dryRun || List.isEmpty matched then
                return
                    Result.Ok {
                        HandlerName = "vector-store"
                        RecordsAffected = matched.Length
                        Note = Some(sprintf "%d chunk(s) would be erased in scope" matched.Length)
                    }
            else
                for cid in matched do
                    do! store.DeleteChunk scope cid

                match policy with
                | ToolUp.Platform.ErasurePolicy.HardDelete ->
                    // Physically purge the just-tombstoned chunks. The
                    // scope-wide vacuum also reaps other tombstones past
                    // the threshold — they were already soft-deleted.
                    let! _ = store.Vacuum scope (DateTimeOffset.UtcNow.AddSeconds 1.0)
                    ()
                | _ -> ()

                let verb =
                    match policy with
                    | ToolUp.Platform.ErasurePolicy.HardDelete -> "purged"
                    | _ -> "tombstoned"

                return
                    Result.Ok {
                        HandlerName = "vector-store"
                        RecordsAffected = matched.Length
                        Note = Some(sprintf "%d chunk(s) %s in scope" matched.Length verb)
                    }
    }

/// Optional batched write surface, SEPARATE from
/// `IVectorStore` so the core interface gains no member and no existing
/// implementation (in-tree or downstream) breaks. A store that can write
/// many chunks in one round-trip implements it beside `IVectorStore`;
/// callers reach it through `upsertBatch`, which probes for it and falls
/// back to one `Upsert` per chunk.
///
/// Portability (GP 12): identity by value, async at the boundary,
/// stateless, and single-scope — one call writes into exactly one
/// `scope`, so the batch never widens a caller's reach across scopes.
type IVectorStoreBatch =
    /// Store or replace every `(chunkId, vector, chunk)` in `chunks`
    /// within `scope`, with the per-chunk semantics of
    /// `IVectorStore.Upsert`: idempotent on `(scope, chunkId)`, clears a
    /// tombstone, and — for a chunk id repeated inside the batch — the
    /// LATER entry wins, exactly as sequential upserts would leave it.
    /// Implementations write the batch in a number of statements that
    /// does not depend on its size; an empty batch writes nothing.
    abstract UpsertBatch: scope: VectorScope -> chunks: (string * float32 array * TextChunk) list -> Async<unit>

/// Write `chunks` into `scope` through `IVectorStoreBatch` when `store`
/// implements it, else one `IVectorStore.Upsert` per chunk, in order. The
/// two paths leave the store in the same state; only the round-trip
/// count differs.
let upsertBatch
    (store: IVectorStore)
    (scope: VectorScope)
    (chunks: (string * float32 array * TextChunk) list)
    : Async<unit> =
    match box store with
    | :? IVectorStoreBatch as batch -> batch.UpsertBatch scope chunks
    | _ -> async {
        for chunkId, vector, chunk in chunks do
            do! store.Upsert scope chunkId vector chunk
      }

/// Where a vector store's searchable index lives, as the store
/// itself declares it through `IVectorStoreLocality`.
///
/// A new axis, NOT `CompanionCapability.Readiness`. Readiness answers
/// "may a distributed deployment host this companion?", is declared per
/// PACKAGE, and is joined componentwise across a composition. Locality
/// answers a narrower question about one composed INSTANCE: do two
/// replicas search the same index? The two come apart in practice — the
/// HNSW companion persists every scope to blob storage (so its data
/// survives a restart and could fairly be called durable) while its graph
/// is still built and searched in one process's memory, so two replicas
/// answer the same query from two different graphs. The replica warning
/// needs the second answer, read off the instance a deployment composed
/// (which may be a decorator), not a package-level posture.
[<RequireQualifiedAccess>]
type VectorIndexLocality =
    /// The searchable index lives in this process's memory: each replica
    /// holds its own copy, and a chunk written on one is invisible to
    /// another's search until a flush-and-reload.
    | InProcess
    /// Every replica searches one index held outside the process (a
    /// database, a vector service), so a write on one replica is visible
    /// to every replica's next search.
    | Shared

/// Optional locality declaration, SEPARATE from `IVectorStore`
/// (the `IVectorStoreBatch` precedent) so the core interface
/// gains no member and no existing implementation, in-tree or downstream,
/// breaks. A store implements it beside `IVectorStore`; readers reach it
/// through `VectorIndexLocality.declared`.
///
/// **A decorator forwards its inner store's declaration.** A store that
/// wraps another (telemetry, caching, a disclosure gate) does not move the
/// index, so it implements this interface as
/// `member _.IndexLocality = VectorIndexLocality.declared inner`. The member
/// is an option for exactly this reason: F# implements interfaces
/// statically, so a decorator answers the probe whatever it wraps, and
/// `None` lets it pass an undeclared inner store through as undeclared
/// rather than inventing a locality. A decorator that does not implement
/// the interface reads as undeclared, whatever it wraps.
///
/// **Undeclared reads as not in-process** (GP 11): the replica warning
/// fires only for a store that declares `InProcess`, exactly as it was
/// silent for an unrecognised store before the declaration existed. A third-party store
/// that keeps its index in memory opts in to the warning by declaring so.
type IVectorStoreLocality =
    /// Where this store's searchable index lives: `Some` for a store that
    /// knows, `None` for a decorator over a store that declares nothing.
    abstract IndexLocality: VectorIndexLocality option

/// The probe for the locality declaration.
[<RequireQualifiedAccess>]
module VectorIndexLocality =
    /// The locality `store` declares, or `None` when it implements no
    /// `IVectorStoreLocality`.
    let declared (store: IVectorStore) : VectorIndexLocality option =
        match box store with
        | :? IVectorStoreLocality as declaring -> declaring.IndexLocality
        | _ -> None

    /// `true` only when `store` declares its index `InProcess`. An
    /// undeclared store is `false` (see `IVectorStoreLocality`).
    let isInProcess (store: IVectorStore) : bool =
        declared store = Some VectorIndexLocality.InProcess

/// The predicates a filtered retrieval honours: the slice of the corpus a
/// candidate must belong to before anything ranks it. The retrieval
/// pipeline builds one per request from the authorised scopes, the
/// request's metadata filter and its origin filter.
type RetrievalFilter = {
    /// The scopes searched, already authorised for the caller. A candidate
    /// outside them is never returned.
    SearchScopes: VectorScope list
    /// Strict equality on every pair: a chunk missing a key, or carrying
    /// another value, is outside the slice. Empty constrains nothing.
    RequiredMetadata: Map<string, string>
    /// `Some origins`: a chunk whose `_origin` stamp names an origin outside
    /// the set is outside the slice; a chunk with no stamp is inside it.
    /// `None` constrains nothing.
    AllowedOrigins: Set<ChunkOrigin> option
}

/// Building and reading a `RetrievalFilter`.
[<RequireQualifiedAccess>]
module RetrievalFilter =
    /// The filter that admits every chunk in `scopes`.
    let ofScopes (scopes: VectorScope list) : RetrievalFilter = {
        SearchScopes = scopes
        RequiredMetadata = Map.empty
        AllowedOrigins = None
    }

    /// Whether `m` is inside the slice `filter` names: the reference
    /// semantics every `IFilteredRetrievalStore` honours.
    let admits (filter: RetrievalFilter) (m: VectorMatch) : bool =
        List.contains m.Scope filter.SearchScopes
        && (filter.RequiredMetadata
            |> Map.forall (fun key value -> m.Metadata.TryFind key = Some value))
        && (match filter.AllowedOrigins, m.Metadata.TryFind ChunkMetadata.OriginKey with
            | Some allowed, Some stamp -> allowed.Contains(ChunkOrigin.fromMetadataValue stamp)
            | _ -> true)

/// What a filtered retrieval ranks by: a dense vector, for a vector store,
/// or keyword text, for a keyword index.
[<RequireQualifiedAccess>]
type FilteredQuery =
    | Dense of vector: float32 array
    | Keyword of text: string

/// Optional pre-filtered candidate retrieval, SEPARATE from `IVectorStore`
/// and `ISparseIndex` (the `IVectorStoreBatch` precedent) so neither core
/// interface gains a member. A store that can evaluate a `RetrievalFilter`
/// where it ranks (a relational store, in its `WHERE` clause ahead of the
/// nearest-neighbour or full-text top-k) implements it beside the interface
/// it serves; the retrieval pipeline probes the vector store with `Dense`
/// queries and the keyword index with `Keyword` queries.
///
/// Without it the pipeline searches unfiltered and widens the search until
/// it holds enough candidates inside the slice, which gives the same
/// result at the cost of more rows read. With it one call answers. Either
/// way the pipeline re-applies the filter, the derived-citation disclosure
/// and any retrieval admission to what comes back, so a store that
/// under-filters cannot widen what a caller reads.
///
/// Portability (GP 12): identity by value, async at the boundary,
/// stateless, and the scopes travel in the filter, so a call never reads
/// beyond them.
type IFilteredRetrievalStore =
    /// The `topK` best matches for `query` among the chunks inside the slice
    /// `filter` names (`RetrievalFilter.admits`), in descending score order,
    /// tombstoned chunks excluded: the same ranking the unfiltered search
    /// gives that slice. Returns fewer than `topK` only when the slice holds
    /// fewer. `None` when this store does not answer this kind of query; the
    /// pipeline then searches unfiltered.
    abstract SearchFiltered:
        filter: RetrievalFilter -> query: FilteredQuery -> topK: int -> Async<VectorMatch list option>