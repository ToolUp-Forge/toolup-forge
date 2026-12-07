// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Offline.Tests.OfflineReplayAuthorizationTests

open System
open System.Collections
open System.Reflection
open System.Text
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Http
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.EntityTypes
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Jobs
open ToolUp.Offline
open ToolUp.Offline.OfflineSyncApi
open ToolUp.Offline.OfflineSyncHandler
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Offline.Tests.OfflineSyncHandlerTests

// Each replayed entity type says who may write it, and nothing replays
// without that answer. A replayed mutation writes only the entity it names, whichever adapter
// carries it; and the durable co-editing store refuses a document id a
// backend could read as a path step, a payload over its cap, and keeps
// its per-document gates only while a document is in use.

let private contextFor (scopeId: string) (userId: string) : HttpContext =
    let ctx = DefaultHttpContext()
    AccessContexts.stampUserId ctx.Items userId

    AccessContexts.stampScope ctx.Items {
        ScopeId = scopeId
        Container = sprintf "team-%s" scopeId
        Persist = true
    }

    ctx :> HttpContext

let private payloadOf (entity: Inspection) =
    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entity, PlatformJson.options))

/// A save mutation queued for `entityId` whose payload is `entity`.
let private mutation (id: string) (entityId: string) (entity: Inspection) : QueuedMutation = {
    Id = id
    EnqueuedAt = DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero)
    ScopeId = "team-a"
    EntityType = "Inspection"
    EntityId = entityId
    Operation = SaveOp
    Payload = payloadOf entity
    BaseVersion = 0
    LocalRevision = 1
}

let private inspection (id: string) (entityType: string) = {
    Id = id
    Type = entityType
    Version = 0
    Notes = "offline note"
}

let private apiOver (store: IEntityStore) (replays: OfflineEntityReplay list) =
    offlineSyncApi
        store
        (OfflineSyncOptions.defaults |> OfflineSyncOptions.withReplays replays)
        (contextFor "team-a" "alice")

let private allowAll: OfflineReplayAuthorizer = fun _ -> async { return Ok() }

let private reference = [ OfflineEntityReplay.ofJson<Inspection> "Inspection" allowAll ]

let private writesTo (store: FakeEntityStore) =
    store.Actors
    |> List.filter (fun (call, _) -> call = "Save" || call = "SaveIfVersion")

let private exists (store: FakeEntityStore) (entityId: string) =
    match
        (store :> IEntityStore).Get<Inspection>("team-a", "Inspection", entityId)
        |> Async.RunSynchronously
    with
    | Ok _ -> true
    | Error _ -> false

/// A hand-written adapter that persists through the unconditional `Save`
/// whatever it was given: the guard holds it too, because the guard is
/// the store the handler hands it, not code the adapter has to call.
let private careless: OfflineEntityReplay = {
    EntityType = "Inspection"
    Authorize = allowAll
    Current = fun _ _ -> async { return Ok None }
    Apply =
        fun ctx actor _ payload -> async {
            let entity =
                JsonSerializer.Deserialize<Inspection>(Encoding.UTF8.GetString payload, PlatformJson.options)

            match! ctx.Store.Save<Inspection>(ctx.ScopeId, actor, entity) with
            | Ok saved -> return Ok(payload, saved.Version)
            | Error err -> return Error(ReplayRejected(EntityError.message err))
        }
}

let payloadIdentityTests =
    testList "a replay writes only the entity it names" [
        test "a payload whose id differs from the mutation's entity id is refused, and nothing is written" {
            let store = FakeEntityStore()

            let outcome =
                (apiOver store reference).Apply(mutation "m-1" "e1" (inspection "e2" "Inspection"))
                |> Async.RunSynchronously

            match outcome with
            | Rejected reason ->
                Expect.stringContains reason "Inspection/e2" "the refusal names the payload's entity"
                Expect.stringContains reason "Inspection/e1" "the refusal names the mutation's entity"
            | other -> failtestf "expected Rejected, got %A" other

            Expect.isEmpty (writesTo store) "the store was never asked to write"
            Expect.isFalse (exists store "e2") "the payload's entity was not written"
            Expect.isFalse (exists store "e1") "nor was the mutation's"
        }

        test "a payload whose type differs from the mutation's entity type is refused" {
            let store = FakeEntityStore()

            let outcome =
                (apiOver store reference).Apply(mutation "m-1" "e1" (inspection "e1" "Invoice"))
                |> Async.RunSynchronously

            match outcome with
            | Rejected reason -> Expect.stringContains reason "Invoice/e1" "the refusal names the payload's type"
            | other -> failtestf "expected Rejected, got %A" other

            Expect.isEmpty (writesTo store) "the store was never asked to write"
        }

        test "a payload that is the entity it names applies" {
            // The go-red partner: a guard that refused every write would
            // pass both tests above.
            let store = FakeEntityStore()

            let outcome =
                (apiOver store reference).Apply(mutation "m-1" "e1" (inspection "e1" "Inspection"))
                |> Async.RunSynchronously

            match outcome with
            | Applied _ -> Expect.isTrue (exists store "e1") "the entity was written"
            | other -> failtestf "expected Applied, got %A" other
        }

        test "a hand-written adapter writing through the unconditional Save is held to the same rule" {
            let store = FakeEntityStore()
            let api = apiOver store [ careless ]

            match
                api.Apply(mutation "m-1" "e1" (inspection "e2" "Inspection"))
                |> Async.RunSynchronously
            with
            | Rejected reason -> Expect.stringContains reason "Inspection/e2" "the refusal names the payload"
            | other -> failtestf "expected Rejected, got %A" other

            Expect.isFalse (exists store "e2") "the careless adapter wrote nothing"

            match
                api.Apply(mutation "m-2" "e3" (inspection "e3" "Inspection"))
                |> Async.RunSynchronously
            with
            | Applied _ -> Expect.isTrue (exists store "e3") "a matching payload still applies through it"
            | other -> failtestf "expected Applied, got %A" other
        }

        test "a refused mutation in a batch leaves the rest of the batch to apply" {
            let store = FakeEntityStore()

            let results =
                (apiOver store reference).ApplyBatch [
                    mutation "m-1" "e1" (inspection "e1" "Inspection")
                    mutation "m-2" "e2" (inspection "e9" "Inspection")
                    mutation "m-3" "e3" (inspection "e3" "Inspection")
                ]
                |> Async.RunSynchronously

            let outcome id =
                results |> List.find (fun r -> r.MutationId = id) |> (fun r -> r.Outcome)

            Expect.equal (List.length results) 3 "every mutation has a result"

            match outcome "m-1", outcome "m-2", outcome "m-3" with
            | Applied _, Rejected _, Applied _ -> ()
            | other -> failtestf "expected Applied, Rejected, Applied; got %A" other

            Expect.isFalse (exists store "e9") "the mismatched payload was not written"
        }
    ]

/// Admits only the caller "alice", and records every request it is asked.
let private aliceOnly () =
    let asked = ResizeArray<OfflineReplayRequest>()

    let authorize: OfflineReplayAuthorizer =
        fun request -> async {
            asked.Add request

            if request.Access.UserId = "alice" then
                return Ok()
            else
                return Error "only alice edits inspections offline"
        }

    asked, authorize

let private apiAs (userId: string) (store: IEntityStore) (replays: OfflineEntityReplay list) =
    offlineSyncApi
        store
        (OfflineSyncOptions.defaults |> OfflineSyncOptions.withReplays replays)
        (contextFor "team-a" userId)

let authorizationTests =
    testList "each entity type says who may replay a write to it" [
        test "a save the entity type's authorizer refuses is rejected, and nothing is written" {
            let store = FakeEntityStore()
            let asked, authorize = aliceOnly ()

            let api =
                apiAs "bob" store [ OfflineEntityReplay.ofJson<Inspection> "Inspection" authorize ]

            match
                api.Apply(mutation "m-1" "e1" (inspection "e1" "Inspection"))
                |> Async.RunSynchronously
            with
            | Rejected reason ->
                Expect.stringContains
                    reason
                    "only alice edits inspections offline"
                    "the authorizer's reason reaches the client"

                Expect.stringContains reason "save 'Inspection/e1'" "the refusal names the act and the entity"
            | other -> failtestf "expected Rejected, got %A" other

            Expect.isEmpty (writesTo store) "the store was never asked to write"

            let request = Seq.exactlyOne asked
            Expect.equal request.Access.UserId "bob" "the authorizer sees the resolved caller"
            Expect.equal request.ScopeId "team-a" "and the server-resolved scope"
            Expect.equal (request.EntityType, request.EntityId) ("Inspection", "e1") "and the entity"
            Expect.equal request.Operation SaveOp "and the operation"
        }

        test "a delete the authorizer refuses is rejected, and the entity stays" {
            let store = FakeEntityStore()
            store.Seed("Inspection", "e1", """{"Id":"e1","Type":"Inspection","Version":1,"Notes":"n"}""", 1)
            let _, authorize = aliceOnly ()

            let api =
                apiAs "bob" store [ OfflineEntityReplay.ofJson<Inspection> "Inspection" authorize ]

            let delete = {
                mutation "m-1" "e1" (inspection "e1" "Inspection") with
                    Operation = DeleteOp
                    BaseVersion = 1
            }

            match api.Apply delete |> Async.RunSynchronously with
            | Rejected reason -> Expect.stringContains reason "delete 'Inspection/e1'" "the refusal names the delete"
            | other -> failtestf "expected Rejected, got %A" other

            Expect.isTrue (exists store "e1") "the entity was not deleted"
        }

        test "the caller the authorizer admits replays as before" {
            // The go-red partner: an authorizer refusing everyone would
            // pass both tests above.
            let store = FakeEntityStore()
            let _, authorize = aliceOnly ()

            let api =
                apiAs "alice" store [ OfflineEntityReplay.ofJson<Inspection> "Inspection" authorize ]

            match
                api.Apply(mutation "m-1" "e1" (inspection "e1" "Inspection"))
                |> Async.RunSynchronously
            with
            | Applied _ -> Expect.isTrue (exists store "e1") "the entity was written"
            | other -> failtestf "expected Applied, got %A" other
        }

        test "a refused mutation leaves the rest of its batch to apply, each type asked for itself" {
            let store = FakeEntityStore()
            let _, authorize = aliceOnly ()

            let notes = OfflineEntityReplay.ofJson<Inspection> "Note" allowAll

            let api =
                apiAs "bob" store [ OfflineEntityReplay.ofJson<Inspection> "Inspection" authorize; notes ]

            let note = {
                mutation "m-2" "n1" (inspection "n1" "Note") with
                    EntityType = "Note"
            }

            let results =
                api.ApplyBatch [ mutation "m-1" "e1" (inspection "e1" "Inspection"); note ]
                |> Async.RunSynchronously

            match results |> List.map _.Outcome with
            | [ Rejected _; Applied _ ] -> ()
            | other -> failtestf "expected Rejected then Applied, got %A" other
        }

        test "a registration without an authorizer fails when the handler is composed" {
            let unauthorized = {
                OfflineEntityReplay.ofJson<Inspection> "Inspection" allowAll with
                    Authorize = Unchecked.defaultof<OfflineReplayAuthorizer>
            }

            let options =
                OfflineSyncOptions.defaults |> OfflineSyncOptions.withReplays [ unauthorized ]

            Expect.throwsT<ArgumentException>
                (fun () -> offlineSyncApi (FakeEntityStore()) options |> ignore)
                "composing the handler refuses it, before any request"
        }

        test "two registrations for one entity type fail when the handler is composed" {
            let options =
                OfflineSyncOptions.defaults
                |> OfflineSyncOptions.withReplays [
                    OfflineEntityReplay.ofJson<Inspection> "Inspection" allowAll
                    OfflineEntityReplay.ofJson<Inspection> "Inspection" (snd (aliceOnly ()))
                ]

            Expect.throwsT<ArgumentException>
                (fun () -> offlineSyncApi (FakeEntityStore()) options |> ignore)
                "the second registration, and its authorizer, would be silently shadowed"
        }
    ]

// ─── The durable co-editing store ────────────────────────────────────

let private storeOver (blobs: IBlobStorage) =
    BlobCrdtDocumentStore(blobs, CrdtSnapshotPolicy.defaults)

let private storedBlobs (blobs: IBlobStorage) =
    blobs.List(ScopeKey.PlatformContainer, "crdt/") |> Async.RunSynchronously

let private refused (work: unit -> Async<'T>) =
    Expect.throwsT<ArgumentException> (fun () -> work () |> Async.RunSynchronously |> ignore)

/// The store's gate map, read by reflection: the map is private state,
/// and its size is the property under test. A rename of the field fails
/// here by name rather than passing vacuously.
let private openGates (store: BlobCrdtDocumentStore) =
    let field =
        typeof<BlobCrdtDocumentStore>.GetField("gates", BindingFlags.NonPublic ||| BindingFlags.Instance)

    Expect.isNotNull field "BlobCrdtDocumentStore keeps its gate map in a field named 'gates'"
    (field.GetValue store :?> ICollection).Count

let crdtStoreTests =
    testList "the durable co-editing store" [
        test "a document id or scope that is empty, '.' or '..' is refused before anything is stored" {
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver blobs :> ICrdtDocumentStore

            for docId in [ ""; "."; ".." ] do
                refused
                    (fun () -> store.Append({ Scope = "team-a"; DocId = docId }, [| 1uy |], "s1"))
                    $"DocId '{docId}' is refused"

                refused (fun () -> store.Snapshot { Scope = "team-a"; DocId = docId }) $"DocId '{docId}' is not read"

            for scope in [ ""; "."; ".." ] do
                refused
                    (fun () -> store.Append({ Scope = scope; DocId = "doc-1" }, [| 1uy |], "s1"))
                    $"scope '{scope}' is refused"

            Expect.isEmpty (storedBlobs blobs) "nothing was written for a refused ref"
        }

        test "an id that merely contains dots or a separator is an ordinary document" {
            // The go-red partner: the refusal is of path steps, not of
            // every id with a '.' in it.
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver blobs :> ICrdtDocumentStore

            for docId in [ "doc.v1"; "..doc"; "a/../b" ] do
                let ref = { Scope = "team-a"; DocId = docId }
                store.Append(ref, [| 7uy |], "s1") |> Async.RunSynchronously |> ignore
                let snapshot = store.Snapshot ref |> Async.RunSynchronously
                Expect.equal (snapshot.Updates |> List.map _.Payload) [ [| 7uy |] ] $"'{docId}' round-trips alone"
        }

        test "a payload over the cap is refused; one at the cap is stored" {
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver blobs :> ICrdtDocumentStore
            let ref = { Scope = "team-a"; DocId = "doc-1" }

            refused
                (fun () -> store.Append(ref, Array.zeroCreate (BlobCrdtLimits.MaxPayloadBytes + 1), "s1"))
                "an oversized update is refused"

            Expect.isEmpty (storedBlobs blobs) "the oversized update wrote nothing"

            let stored =
                store.Append(ref, Array.zeroCreate BlobCrdtLimits.MaxPayloadBytes, "s1")
                |> Async.RunSynchronously

            Expect.equal stored.Payload.Length BlobCrdtLimits.MaxPayloadBytes "a payload at the cap is stored"
        }

        test "a merged base over the cap is refused by Compact" {
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver blobs :> ICrdtDocumentStore
            let ref = { Scope = "team-a"; DocId = "doc-1" }
            store.Append(ref, [| 1uy |], "s1") |> Async.RunSynchronously |> ignore
            let covers = store.GetStateVector ref |> Async.RunSynchronously

            refused
                (fun () -> store.Compact(ref, Array.zeroCreate (BlobCrdtLimits.MaxPayloadBytes + 1), covers))
                "an oversized merged base is refused"

            let compacted = store.Compact(ref, [| 9uy |], covers) |> Async.RunSynchronously
            Expect.equal (compacted.Updates |> List.map _.Payload) [ [| 9uy |] ] "a merged base under the cap compacts"
        }

        test "the gate map holds only the documents with an operation in flight" {
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver blobs
            let seam = store :> ICrdtDocumentStore

            [ 1..40 ]
            |> List.map (fun i ->
                seam.Append(
                    {
                        Scope = "team-a"
                        DocId = $"doc-{i % 8}"
                    },
                    [| byte i |],
                    "s1"
                ))
            |> Async.Parallel
            |> Async.RunSynchronously
            |> ignore

            for i in 1..25 do
                seam.Snapshot {
                    Scope = "team-a"
                    DocId = $"cold-{i}"
                }
                |> Async.RunSynchronously
                |> ignore

            refused (fun () -> seam.Append({ Scope = "team-a"; DocId = ".." }, [| 1uy |], "s1")) "refused ref"

            Expect.equal (openGates store) 0 "no gate outlives the operations that held it"

            let sequences =
                [ 0..7 ]
                |> List.map (fun i ->
                    (seam.Snapshot { Scope = "team-a"; DocId = $"doc-{i}" } |> Async.RunSynchronously).Updates
                    |> List.map _.Sequence)

            for sequence in sequences do
                Expect.equal sequence [ 1L .. int64 sequence.Length ] "concurrent appends still took distinct sequences"
        }
    ]

[<Tests>]
let tests =
    testList "OfflineReplayAuthorization" [ authorizationTests; payloadIdentityTests; crdtStoreTests ]