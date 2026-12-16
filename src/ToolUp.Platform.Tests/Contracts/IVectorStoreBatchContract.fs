module ToolUp.Platform.Tests.Contracts.IVectorStoreBatchContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore

// ─── IVectorStoreBatch contract pack ─────────────────────────────────
//
// Conformance bar for `IVectorStoreBatch` implementations (the pgvector
// store, the Postgres knowledge chunk store, and any future vector store that
// writes a batch in one round-trip). Pins the seam's own promise: a batch
// leaves the store exactly as the same upserts made one at a time would, so
// it is idempotent on (scope, chunkId), the later of two entries for one id
// wins, it clears a tombstone, an empty batch writes nothing, it writes into
// its one scope only, and what it wrote survives a reopen.

/// How a binding hands the pack a store. `Open` builds a store over the
/// binding's backing storage and may be called again after `Close` (the
/// reopen); `Dispose` releases the storage once the case is done.
/// `Dimensions` is the vector width every opened store accepts, at least 8.
type VectorStoreHarness = {
    Dimensions: int
    Open: unit -> IVectorStore
    Close: IVectorStore -> unit
    Dispose: unit -> unit
}

let private chunk (content: string) : TextChunk = {
    Content = content
    Metadata = Map.ofList [ "tag", content ]
}

let private freshScopes () =
    let id = Guid.NewGuid().ToString "N"
    Team("vbatch-a-" + id), Team("vbatch-b-" + id)

let private axis (dimensions: int) (i: int) : float32 array =
    Array.init dimensions (fun d -> if d = i % dimensions then 1.0f else 0.0f)

/// The live chunks of `scope`, by id, as content.
let private contents (store: IVectorStore) (scope: VectorScope) = async {
    let! chunks = store.ListChunks scope false
    return chunks |> List.map (fun (id, c) -> id, c.Content) |> Map.ofList
}

let private withHarness
    (factory: unit -> VectorStoreHarness)
    (body: VectorStoreHarness -> (unit -> IVectorStore) -> IVectorStore -> Async<unit>)
    =
    async {
        let harness = factory ()
        let mutable current = harness.Open()

        let reopen () =
            harness.Close current
            current <- harness.Open()
            current

        try
            do! body harness reopen current
        finally
            try
                harness.Close current
            finally
                harness.Dispose()
    }

let private batchOf (store: IVectorStore) = store :?> IVectorStoreBatch

/// The `IVectorStoreBatch` contract pack. `name` labels the implementation;
/// `factory` builds a fresh `VectorStoreHarness` per case whose opened store
/// implements `IVectorStoreBatch`.
let tests (name: string) (factory: unit -> VectorStoreHarness) =
    let case label body =
        testCaseAsync label (withHarness factory body)

    testList (sprintf "IVectorStoreBatch contract — %s" name) [
        case "implements IVectorStoreBatch"
        <| fun _ _ store -> async {
            Expect.isTrue (box store :? IVectorStoreBatch) "the bound store must implement IVectorStoreBatch"
        }

        case "an empty batch writes nothing"
        <| fun _ _ store -> async {
            let a, _ = freshScopes ()
            do! (batchOf store).UpsertBatch a []
            let! listed = store.ListChunks a true
            Expect.isEmpty listed "an empty batch leaves its scope empty"
            let! scopes = store.ListScopes()
            Expect.isFalse (List.contains a scopes) "an empty batch does not bring its scope into being"
        }

        case "a batch is idempotent, the later duplicate wins, it writes its one scope only, and survives reopen"
        <| fun harness reopen store -> async {
            let a, b = freshScopes ()
            let v = axis harness.Dimensions

            let rows = [
                "c1", v 0, chunk "first"
                "c2", v 1, chunk "second"
                "c1", v 2, chunk "third"
            ]

            do! (batchOf store).UpsertBatch a rows
            do! (batchOf store).UpsertBatch a rows
            do! (batchOf store).UpsertBatch b [ "c1", v 0, chunk "other" ]

            let expected = Map.ofList [ "c1", "third"; "c2", "second" ]
            let! inA = contents store a
            Expect.equal inA expected "one row per id, the later entry's content, after the batch ran twice"

            let! nearest = store.Search [ a ] (v 2) 1
            Expect.equal (nearest |> List.map _.ChunkId) [ "c1" ] "the later entry's vector is the one stored"

            Expect.equal
                (nearest |> List.map (fun m -> m.Metadata.TryFind "tag"))
                [ Some "third" ]
                "the later entry's metadata is the one stored"

            let reopened = reopen ()
            let! afterReopen = contents reopened a
            Expect.equal afterReopen expected "the batch persists across a reopen"

            let! inB = contents reopened b
            Expect.equal inB (Map.ofList [ "c1", "other" ]) "the other scope holds only its own batch"
        }

        case "a batch clears a tombstone, so a re-written chunk is live again"
        <| fun harness reopen store -> async {
            let a, _ = freshScopes ()
            let v = axis harness.Dimensions

            do! store.Upsert a "c1" (v 0) (chunk "lighthouse")
            do! store.DeleteChunk a "c1"
            let! whileDeleted = contents store a
            Expect.isEmpty whileDeleted "the chunk is hidden while deleted"

            do! (batchOf store).UpsertBatch a [ "c1", v 1, chunk "lighthouse restored" ]
            let! live = contents store a
            Expect.equal live (Map.ofList [ "c1", "lighthouse restored" ]) "the batch made the chunk live again"

            let! found = store.Search [ a ] (v 1) 5
            Expect.equal (found |> List.map _.ChunkId) [ "c1" ] "the re-written chunk is searchable"

            let reopened = reopen ()
            let! afterReopen = contents reopened a
            Expect.equal afterReopen live "and stays live across a reopen"
        }

        case "a batch leaves the store as the same upserts made one at a time would"
        <| fun harness _ store -> async {
            Expect.isGreaterThanOrEqual harness.Dimensions 8 "the case needs eight orthogonal axes"
            let batched, sequential = freshScopes ()
            let v = axis harness.Dimensions

            let rows = [ for i in 0..7 -> sprintf "c%d" (i % 5), v i, chunk (sprintf "entry %d" i) ]

            do! (batchOf store).UpsertBatch batched rows

            for id, vector, c in rows do
                do! store.Upsert sequential id vector c

            let listed scope = async {
                let! chunks = store.ListChunks scope false

                return
                    chunks
                    |> List.map (fun (id, c) -> id, (c.Content, c.Metadata.TryFind "tag"))
                    |> Map.ofList
            }

            let! fromBatch = listed batched
            let! fromSequence = listed sequential
            Expect.equal fromBatch fromSequence "the same chunks, contents and metadata"
            Expect.equal fromBatch.Count 5 "one row per distinct id"

            // The surviving vectors are axes 3..7; a query along each has
            // exactly one nearest chunk, so the comparison has no ties.
            for i in 3..7 do
                let! viaBatch = store.Search [ batched ] (v i) 1
                let! viaSequence = store.Search [ sequential ] (v i) 1

                Expect.equal
                    (viaBatch |> List.map _.ChunkId)
                    (viaSequence |> List.map _.ChunkId)
                    (sprintf "the same nearest chunk for a query along axis %d" i)

                for m in viaBatch do
                    Expect.equal m.Scope batched "a match is stamped with the scope it came from"
        }
    ]