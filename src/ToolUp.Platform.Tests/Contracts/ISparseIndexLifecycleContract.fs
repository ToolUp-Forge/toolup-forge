module ToolUp.Platform.Tests.Contracts.ISparseIndexLifecycleContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Tests.Contracts.ISparseIndexContract

// ─── ISparseIndexLifecycle contract pack ─────────────────────────────
//
// Conformance bar for `ISparseIndexLifecycle` implementations
// (`InMemoryBM25Index`, `PostgresFullTextIndex`, and any future sparse-index
// companion that supports soft-delete tombstones, restore, and retention
// vacuum). Pins tombstone hiding, restore across reopen, vacuum cutoff
// semantics, and permanent hard-delete on `Erase` and `DeleteByScope`.

let private chunk (content: string) : TextChunk = {
    Content = content
    Metadata = Map.empty
}

let private freshScopes () =
    let id = Guid.NewGuid().ToString "N"
    Team("lifecycle-a-" + id), Team("lifecycle-b-" + id)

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

/// The `ISparseIndexLifecycle` contract pack. `name` labels the implementation;
/// `factory` builds a fresh `SparseIndexHarness` per case whose opened index
/// implements `ISparseIndexLifecycle`.
let tests (name: string) (factory: unit -> SparseIndexHarness) =
    let case label body =
        testCaseAsync label (withHarness factory body)

    testList (sprintf "ISparseIndexLifecycle contract — %s" name) [
        case "implements ISparseIndexLifecycle (probe reports true)"
        <| fun _ index -> async {
            Expect.isTrue
                (SparseIndexLifecycle.supportsLifecycle index)
                "bound implementation must implement ISparseIndexLifecycle"
        }

        case "DeleteChunk + RestoreChunk restores across reopen; Vacuum purges permanently"
        <| fun reopen index -> async {
            let a, _ = freshScopes ()
            do! index.Upsert a "c1" (chunk "maritime salvage arbitration")
            do! index.Upsert a "c2" (chunk "maritime salvage registry")
            do! index.DeleteChunk a "c1"

            let! whileDeleted = index.Search [ a ] "arbitration" 10
            Expect.isEmpty whileDeleted "tombstoned chunk is hidden from Search"

            // Restore survives a restart boundary before RestoreChunk is called.
            let reopened = reopen ()
            let lifecycle = reopened :?> ISparseIndexLifecycle
            do! lifecycle.RestoreChunk a "c1"
            // Restoring an already-live or absent chunk is a no-op.
            do! lifecycle.RestoreChunk a "c1"
            do! lifecycle.RestoreChunk a "never-existed"

            let! afterRestore = reopened.Search [ a ] "arbitration" 10
            Expect.equal (ids afterRestore) [ "c1" ] "RestoreChunk makes the chunk searchable again"

            // Delete again; vacuum with past cutoff leaves it restorable.
            do! reopened.DeleteChunk a "c1"
            let! purgedPast = lifecycle.Vacuum a (DateTimeOffset.UtcNow.AddHours -1.0)
            Expect.equal purgedPast 0 "past cutoff does not purge a fresh tombstone"

            // Vacuum with future cutoff purges permanently.
            let! purgedFuture = lifecycle.Vacuum a (DateTimeOffset.UtcNow.AddHours 1.0)
            Expect.equal purgedFuture 1 "future cutoff purges the tombstoned chunk"

            let reopened2 = reopen ()
            let lifecycle2 = reopened2 :?> ISparseIndexLifecycle
            do! lifecycle2.RestoreChunk a "c1"
            let! afterVacuumRestore = reopened2.Search [ a ] "arbitration" 10
            Expect.isEmpty afterVacuumRestore "a vacuumed chunk cannot be restored"

            let! survivor = reopened2.Search [ a ] "registry" 10
            Expect.equal (ids survivor) [ "c2" ] "live sibling chunk is untouched by Vacuum"
        }

        case "Erase hard-deletes live and tombstoned chunks so RestoreChunk never brings them back"
        <| fun reopen index -> async {
            let a, _ = freshScopes ()
            do! index.Upsert a "c1" (chunk "audit trail for subject-gdpr-99 live")
            do! index.Upsert a "c2" (chunk "audit trail for subject-gdpr-99 tombstoned")
            do! index.DeleteChunk a "c2"

            let! erased = index.Erase(a, UserId "subject-gdpr-99", ErasurePolicy.HardDelete, false)

            match erased with
            | Ok summary -> Expect.equal summary.RecordsAffected 2 "erase removes both live and tombstoned rows"
            | Error e -> failtestf "erase failed: %A" e

            let reopened = reopen ()
            let lifecycle = reopened :?> ISparseIndexLifecycle
            do! lifecycle.RestoreChunk a "c1"
            do! lifecycle.RestoreChunk a "c2"

            let! afterRestore = reopened.Search [ a ] "audit" 10
            Expect.isEmpty afterRestore "erased rows never reappear after RestoreChunk"
        }

        case "DeleteByScope hard-deletes live and tombstoned chunks in that scope only"
        <| fun reopen index -> async {
            let a, b = freshScopes ()
            do! index.Upsert a "c1" (chunk "port customs manifest")
            do! index.Upsert b "c1" (chunk "port customs manifest")
            do! index.DeleteChunk a "c1"
            do! index.DeleteByScope a

            let reopened = reopen ()
            let lifecycle = reopened :?> ISparseIndexLifecycle
            do! lifecycle.RestoreChunk a "c1"

            let! fromA = reopened.Search [ a ] "customs" 10
            Expect.isEmpty fromA "DeleteByScope permanently removes tombstones in that scope"

            let! fromB = reopened.Search [ b ] "customs" 10
            Expect.equal (ids fromB) [ "c1" ] "other scope is untouched"
        }
    ]