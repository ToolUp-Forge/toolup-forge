module ToolUp.Platform.Tests.Contracts.ISparseIndexBatchContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Tests.Contracts.ISparseIndexContract

// ─── ISparseIndexBatch contract pack ─────────────────────────────────
//
// Conformance bar for `ISparseIndexBatch` implementations (`InMemoryBM25Index`,
// `PostgresFullTextIndex`, and any future sparse-index companion that supports
// batched writes). Pins batch idempotency, last-entry-wins duplicate
// resolution, empty-batch no-op, single-scope isolation, tombstone clearing on
// re-upsert, and persistence across reopen.

let private chunk (content: string) : TextChunk = {
    Content = content
    Metadata = Map.empty
}

let private freshScopes () =
    let id = Guid.NewGuid().ToString "N"
    Team("batch-a-" + id), Team("batch-b-" + id)

let private ids (matches: VectorMatch list) = matches |> List.map _.ChunkId

let private withHarness
    (factory: unit -> SparseIndexHarness)
    (body: (unit -> ISparseIndex) -> ISparseIndex -> Async<unit>)
    =
    async {
        let harness = factory ()
        let mutable current = harness.Open()

        let reopen () =
            harness.Close current
            current <- harness.Open()
            current

        try
            do! body reopen current
        finally
            try
                harness.Close current
            finally
                harness.Dispose()
    }

/// The `ISparseIndexBatch` contract pack. `name` labels the implementation;
/// `factory` builds a fresh `SparseIndexHarness` per case whose opened index
/// implements `ISparseIndexBatch`.
let tests (name: string) (factory: unit -> SparseIndexHarness) =
    let case label body =
        testCaseAsync label (withHarness factory body)

    testList (sprintf "ISparseIndexBatch contract — %s" name) [
        case "implements ISparseIndexBatch (probe reports true)"
        <| fun _ index -> async {
            Expect.isTrue (SparseIndexBatch.supportsBatch index) "bound implementation must implement ISparseIndexBatch"
        }

        case "UpsertBatch is idempotent, later duplicate wins, scope-isolated, and survives reopen"
        <| fun reopen index -> async {
            let a, b = freshScopes ()
            let batch = index :?> ISparseIndexBatch

            do! batch.UpsertBatch a []

            do!
                batch.UpsertBatch a [
                    "c1", chunk "harbour crane inspection"
                    "c2", chunk "harbour crane maintenance"
                    "c1", chunk "harbour turbine overhaul"
                ]

            do! batch.UpsertBatch b [ "c1", chunk "harbour crane inspection" ]

            let! craneA = index.Search [ a ] "crane" 10
            Expect.equal (ids craneA) [ "c2" ] "later duplicate in batch overwrote earlier c1 content"

            let! turbineA = index.Search [ a ] "turbine" 10
            Expect.equal (ids turbineA) [ "c1" ] "later duplicate c1 content is searchable"

            let reopened = reopen ()
            let! afterReopen = reopened.Search [ a ] "harbour" 10
            Expect.equal (ids afterReopen |> List.sort) [ "c1"; "c2" ] "batch upserts persist across reopen"

            let! fromB = reopened.Search [ b ] "crane" 10
            Expect.equal (ids fromB) [ "c1" ] "other scope is unaffected"
        }

        case "UpsertBatch clears any prior tombstone so re-upserted chunks are live again"
        <| fun reopen index -> async {
            let a, _ = freshScopes ()
            let batch = index :?> ISparseIndexBatch

            do! batch.UpsertBatch a [ "c1", chunk "lighthouse signal log" ]
            do! batch.DeleteBatch a [ "c1" ]

            let! whileDeleted = index.Search [ a ] "lighthouse" 10
            Expect.isEmpty whileDeleted "chunk is hidden after DeleteBatch"

            do! batch.UpsertBatch a [ "c1", chunk "lighthouse signal restored" ]

            let reopened = reopen ()
            let! afterReupsert = reopened.Search [ a ] "restored" 10
            Expect.equal (ids afterReupsert) [ "c1" ] "re-upserted chunk is live after reopen"
        }

        case "DeleteBatch removes listed chunks in scope only, tolerates duplicates/absent ids, and survives reopen"
        <| fun reopen index -> async {
            let a, b = freshScopes ()
            let batch = index :?> ISparseIndexBatch

            do!
                batch.UpsertBatch a [
                    "c1", chunk "coastal navigation beacon"
                    "c2", chunk "coastal navigation chart"
                    "c3", chunk "coastal navigation radio"
                ]

            do! batch.UpsertBatch b [ "c1", chunk "coastal navigation beacon" ]

            do! batch.DeleteBatch a []
            do! batch.DeleteBatch a [ "c1"; "c2"; "c1"; "never-existed" ]

            let! afterDelete = index.Search [ a ] "coastal" 10
            Expect.equal (ids afterDelete) [ "c3" ] "deleted batch chunks are absent"

            let reopened = reopen ()
            let! afterReopen = reopened.Search [ a ] "coastal" 10
            Expect.equal (ids afterReopen) [ "c3" ] "batch delete persists across reopen"

            let! fromB = reopened.Search [ b ] "coastal" 10
            Expect.equal (ids fromB) [ "c1" ] "other scope is untouched"
        }
    ]