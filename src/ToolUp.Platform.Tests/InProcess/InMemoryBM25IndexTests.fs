module ToolUp.Platform.Tests.InProcess.InMemoryBM25IndexTests

open System
open System.Text
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.RAG.InMemoryBM25Index
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing

// ─── InMemoryBM25Index snapshot persistence ───────────────────────
//
// Regression pack for the "Corrupt index … starting empty" defect: the
// index's `DocEntry` / `ScopeSnapshot` types are `private` records marked
// `[<CLIMutable>]`, and `FSharpCliMutableRecordConverter` previously
// (a) enumerated properties with `BindingFlags.Public` only — a private
//     record's getters are assembly-level, so the persisted snapshot
//     serialised as `{}`; and
// (b) constructed via `Activator.CreateInstance(typeof<'T>, args)`,
//     which binds public constructors only — a private record's
//     constructor is assembly-level, so every load threw
//     `MissingMethodException: Constructor on type … not found` and the
//     index misdiagnosed a healthy snapshot as corrupt, re-ingesting the
//     whole corpus on every boot.
//
// The converter-level round-trip below reproduces the shape directly
// (the index's own types are private to its module, by design); the
// index-level tests drive the real save → load path end to end.

[<CLIMutable>]
type private PrivateDocEntry = {
    ChunkId: string
    Length: int
    Tokens: string array
    Content: string
    Metadata: Map<string, string>
}

[<CLIMutable>]
type private PrivateSnapshot = { Docs: PrivateDocEntry array }

let private jsonOptions = PlatformJson.options

let private chunk content metadata : TextChunk = {
    Content = content
    Metadata = metadata
}

let private deploymentBlobName = "_rag/deployment/bm25.json"

let private bm25Harness () : ISparseIndexContract.SparseIndexHarness =
    let storage = InMemoryBlobStorage() :> IBlobStorage

    {
        Open = fun () -> new InMemoryBM25Index(storage, flushIntervalMs = 60000) :> ISparseIndex
        Close = fun index -> (index :?> IDisposable).Dispose()
        Dispose = ignore
    }

[<Tests>]
let tests =
    testList "InMemoryBM25Index persistence" [
        test "private CLIMutable record round-trips through FableConverters" {
            let original = {
                Docs = [|
                    {
                        ChunkId = "chunk-1"
                        Length = 3
                        Tokens = [| "alpha"; "beta"; "gamma" |]
                        Content = "alpha beta gamma"
                        Metadata = Map [ "origin", "test" ]
                    }
                |]
            }

            let json = JsonSerializer.Serialize(original, jsonOptions)

            Expect.stringContains
                json
                "chunk-1"
                "serialised snapshot must contain the document payload (a `{}` here means the \
                 converter's property enumeration missed the private record's assembly-level getters)"

            let roundTripped = JsonSerializer.Deserialize<PrivateSnapshot>(json, jsonOptions)

            Expect.equal roundTripped original "round-trip through FableConverters must preserve the snapshot"
        }

        testAsync "snapshot survives restart: save → load round-trip via IBlobStorage" {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            // First boot: ingest two chunks, then dispose (final flush persists).
            do
                use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
                let sparse = index :> ISparseIndex

                sparse.Upsert Deployment "doc-1" (chunk "the quick brown fox" (Map [ "k", "v" ]))
                |> Async.RunSynchronously

                sparse.Upsert Deployment "doc-2" (chunk "lazy dogs sleep all day" Map.empty)
                |> Async.RunSynchronously

            // The persisted blob must actually carry the corpus.
            let! blob = storage.Download("_rag", deploymentBlobName)

            match blob with
            | Error e -> failtest $"snapshot blob was not persisted: {e}"
            | Ok bytes ->
                let json = Encoding.UTF8.GetString bytes

                Expect.stringContains
                    json
                    "quick brown fox"
                    "persisted snapshot must contain document content, not an empty object"

            // Second boot over the same storage: the snapshot must load —
            // no "Corrupt index" warning, and search hits without re-ingestion.
            let logger = Logger.recording ()

            use index2 =
                new InMemoryBM25Index(storage, logger = logger, flushIntervalMs = 60000)

            let sparse2 = index2 :> ISparseIndex

            let! results = sparse2.Search [ Deployment ] "quick fox" 10

            Expect.isNonEmpty results "restarted index must answer queries from the loaded snapshot"

            Expect.equal
                (results |> List.map _.ChunkId)
                [ "doc-1" ]
                "the matching chunk must come back from the persisted snapshot"

            Expect.isEmpty
                (logger.MessagesAt LogSeverity.Warn
                 |> List.filter (fun w -> w.Contains "Corrupt index"))
                "loading a healthy snapshot must not be misdiagnosed as corrupt"
        }

        testAsync "legacy empty-object blob loads as an empty index without crashing" {
            // Blobs written by the broken Write path contain `{}`. They must
            // fall through to an empty index (one more re-ingestion), not crash.
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let! _ = storage.Upload("_rag", deploymentBlobName, Encoding.UTF8.GetBytes "{}")

            use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
            let! results = (index :> ISparseIndex).Search [ Deployment ] "anything" 10

            Expect.isEmpty results "legacy empty-object snapshot must yield an empty index"
        }

        testAsync "genuinely corrupt blob degrades to starting-empty with a warning" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let! _ = storage.Upload("_rag", deploymentBlobName, Encoding.UTF8.GetBytes "not json {{{")

            let logger = Logger.recording ()

            use index = new InMemoryBM25Index(storage, logger = logger, flushIntervalMs = 60000)
            let! results = (index :> ISparseIndex).Search [ Deployment ] "anything" 10

            Expect.isEmpty results "corrupt snapshot must yield an empty index"

            Expect.isNonEmpty
                (logger.MessagesAt LogSeverity.Warn
                 |> List.filter (fun w -> w.Contains "Corrupt index"))
                "corrupt snapshot must be surfaced with the starting-empty warning"
        }

        testAsync "a scope that holds no document has no snapshot at rest once tombstones are vacuumed" {
            // `DeleteByScope` hard-deletes the scope immediately, so its blob is
            // removed on flush. `DeleteChunk` tombstones the chunk so
            // `RestoreChunk` can survive a restart; once `Vacuum` purges the
            // last tombstone, the emptied scope's snapshot blob is deleted too.
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let wiped = Team(Guid.NewGuid().ToString "N")
            let emptied = Team(Guid.NewGuid().ToString "N")

            let blobOf scope =
                $"_rag/{VectorScope.key scope}/bm25.json"

            let tombstoneBlobOf scope =
                $"_rag/{VectorScope.key scope}/bm25-tombstones.json"

            do
                use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
                let sparse = index :> ISparseIndex

                for scope in [ wiped; emptied ] do
                    sparse.Upsert scope "doc-1" (chunk "alpha beta" Map.empty)
                    |> Async.RunSynchronously

            for scope in [ wiped; emptied ] do
                let! present = storage.Exists("_rag", blobOf scope)
                Expect.isTrue present "the first boot persisted each scope"

            do
                use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
                let sparse = index :> ISparseIndex
                sparse.DeleteByScope wiped |> Async.RunSynchronously
                sparse.DeleteChunk emptied "doc-1" |> Async.RunSynchronously

            let! wipedPresent = storage.Exists("_rag", blobOf wiped)
            Expect.isFalse wipedPresent "DeleteByScope removes the snapshot blob immediately"

            let! emptiedLivePresent = storage.Exists("_rag", blobOf emptied)
            Expect.isFalse emptiedLivePresent "DeleteChunk removes the deleted text from bm25.json immediately"

            let! tombstonedPresent = storage.Exists("_rag", tombstoneBlobOf emptied)
            Expect.isTrue tombstonedPresent "DeleteChunk retains the tombstone in bm25-tombstones.json for RestoreChunk"

            do
                use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
                let sparse = index :> ISparseIndex
                let hidden = sparse.Search [ emptied ] "alpha" 10 |> Async.RunSynchronously
                Expect.isEmpty hidden "tombstoned chunk stays hidden after restart"

                let purged =
                    SparseIndexLifecycle.vacuum sparse emptied (DateTimeOffset.UtcNow.AddHours 1.0)
                    |> Async.RunSynchronously

                Expect.equal purged 1 "Vacuum purges the tombstoned chunk"

            let! afterVacuumPresent = storage.Exists("_rag", tombstoneBlobOf emptied)
            Expect.isFalse afterVacuumPresent "the tombstone snapshot of the vacuumed empty scope is deleted"

            use index = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
            let! results = (index :> ISparseIndex).Search [ wiped; emptied ] "alpha" 10
            Expect.isEmpty results "nothing comes back after a restart"
        }

        testAsync
            "RetrievalPipeline.IndexBatch dispatches one ISparseIndexBatch.UpsertBatch call and falls back for ISparseIndex-only" {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            use vs =
                new ToolUp.RAG.InMemoryVectorStore.InMemoryVectorStore(storage, flushIntervalMs = 60000)

            let scope = Team(Guid.NewGuid().ToString "N")

            let embedder =
                { new ToolUp.Platform.Infra.IEmbeddingProvider.IEmbeddingProvider with
                    member _.ProviderId = "test"
                    member _.ModelId = "unit"
                    member _.Dimensions = 2
                    member _.GenerateEmbedding _ = async.Return [| 1.0f; 0.0f |]

                    member _.GenerateEmbeddings texts =
                        async.Return(texts |> Seq.map (fun _ -> [| 1.0f; 0.0f |]) |> Seq.toArray)
                }

            let mutable batchCalls = 0
            let mutable singleCalls = 0
            let backing = new InMemoryBM25Index(storage, flushIntervalMs = 60000)
            use _ = backing

            let batchSpy =
                { new ISparseIndex with
                    member _.Upsert s id c = async {
                        singleCalls <- singleCalls + 1
                        do! (backing :> ISparseIndex).Upsert s id c
                    }

                    member _.Search scopes q k =
                        (backing :> ISparseIndex).Search scopes q k

                    member _.DeleteByScope s =
                        (backing :> ISparseIndex).DeleteByScope s

                    member _.DeleteChunk s id =
                        (backing :> ISparseIndex).DeleteChunk s id

                    member _.Erase(s, u, p, d) =
                        (backing :> ISparseIndex).Erase(s, u, p, d)
                  interface ISparseIndexBatch with
                      member _.UpsertBatch s chunks = async {
                          batchCalls <- batchCalls + 1
                          do! (backing :> ISparseIndexBatch).UpsertBatch s chunks
                      }

                      member _.DeleteBatch s ids =
                          (backing :> ISparseIndexBatch).DeleteBatch s ids
                }

            let pipeline =
                ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(vs, embedder, sparseIndex = batchSpy)

            let batcher = pipeline :> ToolUp.RAG.RetrievalPipeline.IBatchIndexer
            Expect.isTrue batcher.SupportsBatch "SupportsBatch is true when sparse index implements ISparseIndexBatch"

            do!
                batcher.IndexBatch
                    [
                        "d1:chunk:0", chunk "alpha batching one" Map.empty
                        "d1:chunk:1", chunk "alpha batching two" Map.empty
                        "d1:chunk:2", chunk "alpha batching three" Map.empty
                    ]
                    scope

            Expect.equal batchCalls 1 "all three chunks go through one UpsertBatch call"
            Expect.equal singleCalls 0 "no per-chunk Upsert calls issued"

            // Fallback path for a custom ISparseIndex-only implementation.
            let mutable fallbackSingleCalls = 0

            let customOnly =
                { new ISparseIndex with
                    member _.Upsert _ _ _ = async { fallbackSingleCalls <- fallbackSingleCalls + 1 }
                    member _.Search _ _ _ = async.Return []
                    member _.DeleteByScope _ = async.Return()
                    member _.DeleteChunk _ _ = async.Return()

                    member _.Erase(_, _, _, _) =
                        async.Return(
                            Ok {
                                HandlerName = "custom"
                                RecordsAffected = 0
                                Note = None
                            }
                        )
                }

            let fallbackPipeline =
                ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(vs, embedder, sparseIndex = customOnly)

            let fallbackBatcher = fallbackPipeline :> ToolUp.RAG.RetrievalPipeline.IBatchIndexer

            do!
                fallbackBatcher.IndexBatch
                    [
                        "d2:chunk:0", chunk "beta one" Map.empty
                        "d2:chunk:1", chunk "beta two" Map.empty
                    ]
                    scope

            Expect.equal fallbackSingleCalls 2 "custom ISparseIndex-only falls back to per-chunk Upsert"
        }

        // The ISparseIndex, ISparseIndexBatch, and ISparseIndexLifecycle
        // contract packs, bound first to the in-process index. Each case gets
        // its own blob storage; re-opening disposes the index (its final
        // synchronous flush) and constructs another over the same storage — a
        // restart.
        ISparseIndexContract.tests "InMemoryBM25Index" bm25Harness
        ISparseIndexBatchContract.tests "InMemoryBM25Index" bm25Harness
        ISparseIndexLifecycleContract.tests "InMemoryBM25Index" bm25Harness

        // The restart laws of the vector-store pack's sparse
        // half: every mutation hydrates a lazily loaded scope first, and an
        // unreadable snapshot refuses it.
        IVectorStoreContract.sparseIndexTests
            "InMemoryBM25Index"
            (function
            | :? RagScopeSnapshotUnreadableException -> true
            | _ -> false)
            (fun storage -> new InMemoryBM25Index(storage, flushIntervalMs = 60000) :> ISparseIndex)
    ]