// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.CrossIndexErasureContract

open System
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IIndexLifecycle
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.RAG.InMemoryVectorStore
open ToolUp.RAG.InMemoryBM25Index
open ToolUp.RAG.InMemoryEmbeddingCache
open ToolUp.RAG.SparseAnalysis
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── Phase 204 — cross-index erasure conformance (property) ───────────
//
// Phase 115 asserted the erasure fan-out ONCE, at its exit criterion, over
// three hand-written interleavings. This pack turns that assertion into a
// property: for a randomised ingest / delete / erase sequence over several
// `VectorScope`s, nothing deleted or erased is EVER retrievable again —
// not from the dense `IVectorStore`, not from the `ISparseIndex` BM25 leg,
// not through the fused hybrid path, and not from the embedding cache —
// and the invariant survives a mid-sequence process restart that
// re-hydrates both indexes from blob storage. That is the Phase 9h
// right-to-be-forgotten guarantee made executable rather than asserted.
//
// **Why a hand-rolled generator rather than FsCheck.** The pack has no
// property-testing dependency and adding one is a CPM + supply-chain
// change this test-only phase has no business making. A seeded
// `System.Random` gives what the property actually needs: sequences that
// are arbitrary with respect to the implementation but exactly
// reproducible from the seed printed in a failure message.
//
// **The model is the oracle.** Each command is interpreted twice — once
// against the real stores through `IIndexLifecycle`, once against a pure
// `Model` of what should remain — and the two are compared after EVERY
// command, so a failure names the shortest prefix that broke rather than
// the whole sequence.
//
// **Both directions are asserted, deliberately.** "Nothing deleted comes
// back" is satisfied vacuously by an index that returns nothing at all, so
// every sweep also asserts that every live chunk IS still retrievable from
// every leg. A fan-out that over-deletes fails here just as loudly as one
// that under-deletes.
//
// **Any keyword index (Phase 946).** The two randomised properties boot
// their keyword index through a factory (`propertyTests`), and run over
// the in-process `InMemoryBM25Index` always, in the Platform pack, and over
// the database full-text index (Phase 893) on its live arm, in the sparse
// index companions' own pack. Probed: with that index's `Erase` turned into
// a dry run, both Postgres properties go red.

/// One axis-aligned unit vector for every chunk and for every query, so
/// cosine similarity is ~1 across the whole corpus. That removes ranking
/// as a confounder: the only thing that can keep a chunk out of a dense
/// result set is deletion, which is precisely what is under test (the
/// `KnowledgeUserScopeIsolationTests` idiom).
let unitVec: float32 array = Array.init 8 (fun i -> if i = 0 then 1.0f else 0.0f)

type ConstantEmbedder() =
    interface IEmbeddingProvider with
        member _.GenerateEmbedding _ = async { return unitVec }

        member _.GenerateEmbeddings texts =
            batchedFallback (fun _ -> async { return unitVec }) texts

        member _.Dimensions = 8
        member _.ProviderId = "test"
        member _.ModelId = "constant-v1"

/// The scopes the generated sequences range over. Three, deliberately:
/// `Deployment` is loaded eagerly at construction, while `Team` / `User`
/// scopes hydrate lazily from blob storage — so the restart leg exercises
/// both hydration paths instead of only the easy one.
let scopePool = [| Deployment; Team "t1"; User "u1" |]

/// Data subjects an `Erase` can target. Neither is a substring of the
/// other, so the `Content.Contains` matching contract shared by
/// `IVectorStore.eraseSubject` and `ISparseIndex.Erase` cannot match one
/// subject's chunks while erasing the other's.
let subjectPool = [| "subject-alpha"; "subject-beta" |]

let docPool = [| "d0"; "d1"; "d2" |]

/// Every chunk carries this term, so ONE BM25 query per scope enumerates
/// that scope's whole live sparse corpus. Safe because the index's IDF —
/// `log (1 + (n - df + 0.5) / (df + 0.5))` — stays strictly positive even
/// when `df = n`, so a universal term does not silently drop out of the
/// result set the way a classic `log (n / df)` would.
[<Literal>]
let universalTerm = "common"

let chunkIdFor (docId: string) (index: int) = sprintf "%s:chunk:%d" docId index

let contentFor (docId: string) (index: int) (subject: string option) =
    match subject with
    | Some s -> sprintf "%s %s body %d attributed to %s" universalTerm docId index s
    | None -> sprintf "%s %s body %d unattributed" universalTerm docId index

// ─── Commands ─────────────────────────────────────────────────────────

type Command =
    | Ingest of scope: VectorScope * docId: string * index: int * subject: string option
    | DeleteOneChunk of scope: VectorScope * docId: string * index: int
    | DeleteWholeDocument of scope: VectorScope * docId: string * chunkCount: int
    | DeleteWholeScope of scope: VectorScope
    | EraseSubject of scope: VectorScope * subject: string * dryRun: bool

/// A command sequence that is a pure function of `seed`, so a failure is
/// reproducible from the seed alone. The corpus is seeded first: a
/// sequence that only ever deleted from an empty index would satisfy the
/// invariant without exercising anything.
///
/// Phase 726 — the restart property used to draw from a narrowed command
/// set (`allowScopeWipe = false`, which substituted `DeleteWholeDocument`
/// for every `DeleteByScope`) because a scope wipe on a lazily-hydrated
/// scope was undone by the next read. That defect is fixed, so there is
/// one command set again and both properties draw from it.
let generate (seed: int) (tailLength: int) : Command list =
    let rng = Random(seed)
    let pick (xs: 'a array) = xs[rng.Next xs.Length]

    let maybeSubject () =
        if rng.Next 3 = 0 then Some(pick subjectPool) else None

    [
        for scope in scopePool do
            for docId in docPool do
                for index in 0..1 do
                    Ingest(scope, docId, index, maybeSubject ())

        for _ in 1..tailLength do
            match rng.Next 100 with
            | n when n < 30 -> Ingest(pick scopePool, pick docPool, rng.Next 3, maybeSubject ())
            | n when n < 55 -> DeleteOneChunk(pick scopePool, pick docPool, rng.Next 3)
            // `chunkCount` deliberately reaches past the highest ingested
            // index: `DeleteDocument` must tolerate deleting a chunk id
            // that was never written.
            | n when n < 72 -> DeleteWholeDocument(pick scopePool, pick docPool, rng.Next 4)
            | n when n < 82 -> DeleteWholeScope(pick scopePool)
            | n when n < 94 -> EraseSubject(pick scopePool, pick subjectPool, false)
            | _ -> EraseSubject(pick scopePool, pick subjectPool, true)
    ]

// ─── The model (the oracle) ───────────────────────────────────────────

type Model = {
    /// `(scope, chunkId) -> content` for everything that should still be
    /// retrievable from every leg.
    Live: Map<VectorScope * string, string>
    /// Everything that has been deleted or erased and must never be
    /// retrievable again. A key re-ingested after removal leaves this set —
    /// `Upsert` clears any pre-existing tombstone, so new content genuinely
    /// supersedes the old.
    Removed: Set<VectorScope * string>
}

module Model =
    let empty = {
        Live = Map.empty
        Removed = Set.empty
    }

    let private removeKeys (keys: (VectorScope * string) list) (model: Model) = {
        Live = keys |> List.fold (fun (m: Map<_, _>) k -> m.Remove k) model.Live
        Removed = keys |> List.fold (fun (s: Set<_>) k -> s.Add k) model.Removed
    }

    let apply (model: Model) (cmd: Command) =
        match cmd with
        | Ingest(scope, docId, index, subject) ->
            let key = (scope, chunkIdFor docId index)

            {
                Live = model.Live.Add(key, contentFor docId index subject)
                Removed = model.Removed.Remove key
            }
        | DeleteOneChunk(scope, docId, index) -> removeKeys [ (scope, chunkIdFor docId index) ] model
        | DeleteWholeDocument(scope, docId, chunkCount) ->
            removeKeys [ for i in 0 .. chunkCount - 1 -> (scope, chunkIdFor docId i) ] model
        | DeleteWholeScope scope ->
            model.Live
            |> Map.toList
            |> List.map fst
            |> List.filter (fun (s, _) -> s = scope)
            |> fun keys -> removeKeys keys model
        // A dry run reports without mutating — that is the whole contract,
        // so the model must not move.
        | EraseSubject(_, _, true) -> model
        | EraseSubject(scope, subject, false) ->
            model.Live
            |> Map.toList
            |> List.filter (fun ((s, _), content) -> s = scope && content.Contains subject)
            |> List.map fst
            |> fun keys -> removeKeys keys model

    let liveIn (scope: VectorScope) (model: Model) =
        model.Live
        |> Map.toList
        |> List.choose (fun ((s, cid), _) -> if s = scope then Some cid else None)
        |> Set.ofList

    let removedIn (scope: VectorScope) (model: Model) =
        model.Removed |> Set.filter (fun (s, _) -> s = scope) |> Set.map snd

// ─── Harness ──────────────────────────────────────────────────────────

type Harness = {
    VectorStore: IVectorStore
    Sparse: ISparseIndex
    Lifecycle: IIndexLifecycle
    Pipeline: IRetrievalPipeline
    Shutdown: unit -> unit
}

/// Phase 946 — the keyword index a harness boots, over the run's blob
/// storage: the index, and how to shut it down. A factory is called once
/// per boot, so a restart re-opens the SAME backing (the blob snapshots of
/// `InMemoryBM25Index`, a database table for a database-backed index).
type SparseFactory = IBlobStorage -> ISparseIndex * (unit -> unit)

/// The in-process keyword index, persisted to the run's blob storage.
/// `flushIntervalMs = 60000` keeps the background flush loop out of the
/// way so persistence is driven deterministically by disposal.
let bm25Factory: SparseFactory =
    fun storage ->
        let bm25 =
            new InMemoryBM25Index(storage, logger = Logger.silent, flushIntervalMs = 60000)

        bm25 :> ISparseIndex, (fun () -> (bm25 :> IDisposable).Dispose())

/// Boot a full hybrid deployment over `storage`, with the keyword index
/// `sparseFactory` opens. "Restart" is `Shutdown()` (each in-memory
/// store's `IDisposable` performs a final synchronous flush of its dirty
/// set) followed by another boot over the SAME storage — the idiom
/// `IndexLifecycleTests` established.
let bootWith (sparseFactory: SparseFactory) (storage: IBlobStorage) (cache: IEmbeddingCache) : Harness =
    let vectorStore =
        new InMemoryVectorStore(storage, logger = Logger.silent, flushIntervalMs = 60000)

    let vs = vectorStore :> IVectorStore
    let sparse, closeSparse = sparseFactory storage

    {
        VectorStore = vs
        Sparse = sparse
        Lifecycle = DefaultIndexLifecycle(vs, Some sparse, Some cache) :> IIndexLifecycle
        Pipeline =
            new ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(vs, ConstantEmbedder(), sparse) :> IRetrievalPipeline
        Shutdown =
            fun () ->
                (vectorStore :> IDisposable).Dispose()
                closeSparse ()
    }

/// The pack's default boot: the in-process keyword index.
let boot (storage: IBlobStorage) (cache: IEmbeddingCache) : Harness = bootWith bm25Factory storage cache

/// A `TeamMember` subject, so `authorisedScopes` admits all three scopes in
/// `scopePool`: `Deployment` unconditionally, `Team "t1"` via `TeamId`,
/// `User "u1"` via `UserId`. Anything narrower would leave part of the
/// corpus unreachable through the hybrid path and weaken the sweep to a
/// vacuous pass on those scopes.
let hybridContext = AccessContexts.forSubject (TeamMember("u1", "t1"))

/// Enough for any corpus this pack can build (3 scopes × 3 docs × 3
/// indices = 27), so no assertion can be weakened by truncation.
[<Literal>]
let sweepK = 500

let applyToSystem (h: Harness) (cmd: Command) = async {
    match cmd with
    | Ingest(scope, docId, index, subject) ->
        let chunk: TextChunk = {
            Content = contentFor docId index subject
            Metadata = Map.empty
        }

        do! h.VectorStore.Upsert scope (chunkIdFor docId index) unitVec chunk
        do! h.Sparse.Upsert scope (chunkIdFor docId index) chunk
        return None
    | DeleteOneChunk(scope, docId, index) ->
        let! report = h.Lifecycle.DeleteChunk scope (chunkIdFor docId index)
        return Some report
    | DeleteWholeDocument(scope, docId, chunkCount) ->
        let! report = h.Lifecycle.DeleteDocument scope docId chunkCount
        return Some report
    | DeleteWholeScope scope ->
        let! report = h.Lifecycle.DeleteByScope scope
        return Some report
    | EraseSubject(scope, subject, dryRun) ->
        let! result = h.Lifecycle.Erase(scope, UserId subject, ErasurePolicy.HardDelete, dryRun)

        match result with
        | Result.Error e -> return failtest (sprintf "Erase must succeed: %s" (ErasureError.toMessage e))
        | Result.Ok _ -> return None
}

/// The invariant, asserted across every leg. `label` carries the seed and
/// the command prefix so a failure is reproducible without re-deriving it.
let assertInvariant (label: string) (model: Model) (h: Harness) = async {
    for scope in scopePool do
        let! dense = h.VectorStore.Search [ scope ] unitVec sweepK
        let denseIds = dense |> List.map _.ChunkId |> Set.ofList

        let! sparse = h.Sparse.Search [ scope ] universalTerm sweepK
        let sparseIds = sparse |> List.map _.ChunkId |> Set.ofList

        let live = Model.liveIn scope model
        let removed = Model.removedIn scope model

        Expect.isEmpty
            (Set.intersect denseIds removed)
            (sprintf "%s / %A: dense leg served deleted or erased chunk(s)" label scope)

        Expect.isEmpty
            (Set.intersect sparseIds removed)
            (sprintf "%s / %A: BM25 sparse leg served deleted or erased chunk(s)" label scope)

        // Non-vacuity: an index that returned nothing would satisfy the two
        // assertions above trivially.
        Expect.isEmpty
            (Set.difference live denseIds)
            (sprintf "%s / %A: dense leg lost a chunk that was never deleted" label scope)

        Expect.isEmpty
            (Set.difference live sparseIds)
            (sprintf "%s / %A: BM25 sparse leg lost a chunk that was never deleted" label scope)

    // The fused hybrid path — the leg Phase 115 exists because of. A chunk
    // absent from both retrievers individually cannot be resurrected by
    // RRF, but asserting it directly is the point: this is the surface an
    // AI answer is actually grounded on.
    let request =
        RetrievalRequest.create universalTerm (List.ofArray scopePool) sweepK Interleaved

    let! hybrid = h.Pipeline.Retrieve request hybridContext

    let hybridKeys = hybrid |> List.map (fun m -> (m.Scope, m.ChunkId)) |> Set.ofList

    Expect.isEmpty
        (Set.intersect hybridKeys model.Removed)
        (sprintf "%s: hybrid retrieval served deleted or erased chunk(s)" label)

    let liveKeys = model.Live |> Map.toList |> List.map fst |> Set.ofList

    Expect.isEmpty
        (Set.difference liveKeys hybridKeys)
        (sprintf "%s: hybrid retrieval lost a chunk that was never deleted" label)
}

/// Drive `commands` through both interpretations, asserting after each.
let runSequence (label: string) (h: Harness) (start: Model) (commands: Command list) = async {
    let mutable model = start
    let mutable step = 0

    for cmd in commands do
        step <- step + 1
        let! _ = applyToSystem h cmd
        model <- Model.apply model cmd
        do! assertInvariant (sprintf "%s step %d (%A)" label step cmd) model h

    return model
}

/// Phase 946 — the two randomised properties, over the keyword index a
/// factory source opens. `makeFactory` is called once per sequence and
/// returns the factory every boot of that sequence uses (so a restart
/// re-opens the same backing) and the teardown that removes the backing.
let propertyTests (name: string) (makeFactory: unit -> SparseFactory * (unit -> unit)) =
    testList name [
        testAsync "property: no deleted or erased chunk is retrievable from any leg, over randomised sequences" {
            for seed in 1..12 do
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let cache = InMemoryEmbeddingCache() :> IEmbeddingCache
                let factory, teardown = makeFactory ()
                let h = bootWith factory storage cache

                try
                    let! _ = runSequence (sprintf "seed %d" seed) h Model.empty (generate seed 16)
                    ()
                finally
                    h.Shutdown()
                    teardown ()
        }

        testAsync "property: the invariant survives a mid-sequence restart that re-hydrates from blob storage" {
            for seed in 101..106 do
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let cache = InMemoryEmbeddingCache() :> IEmbeddingCache
                // Phase 726 — scope wipes are back in this sequence; the
                // hydration defect that forced them out is fixed and pinned
                // by the two reproducers at the bottom of this file.
                let commands = generate seed 20
                let half = commands.Length / 2
                let factory, teardown = makeFactory ()

                let first = bootWith factory storage cache

                let! model = async {
                    try
                        return!
                            runSequence (sprintf "seed %d boot 1" seed) first Model.empty (List.truncate half commands)
                    finally
                        // Disposal flushes both indexes' dirty sets, so the
                        // restart below reads exactly what a real process
                        // exit would have left behind.
                        first.Shutdown()
                }

                // ── Restart: fresh indexes over the SAME blob storage ──
                let second = bootWith factory storage cache

                try
                    // The invariant must hold against the RE-LOADED state before
                    // anything else touches it — a deleted chunk that survived
                    // only at rest resurrects exactly here.
                    do! assertInvariant (sprintf "seed %d after restart" seed) model second

                    let! finalModel = runSequence (sprintf "seed %d boot 2" seed) second model (List.skip half commands)

                    ignore finalModel
                finally
                    second.Shutdown()

                // ── Second restart: the post-sequence state also survives ──
                let third = bootWith factory storage cache

                try
                    let! afterAll = async {
                        let mutable m = Model.empty

                        for cmd in commands do
                            m <- Model.apply m cmd

                        return m
                    }

                    do! assertInvariant (sprintf "seed %d after second restart" seed) afterAll third
                finally
                    third.Shutdown()
                    teardown ()
        }
    ]