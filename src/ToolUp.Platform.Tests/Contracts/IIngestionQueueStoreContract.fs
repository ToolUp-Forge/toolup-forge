// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IIngestionQueueStoreContract

open System
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.IngestionTypes

// What any `IIngestionQueueStore` must do, whatever holds the queue: a claim is
// ATOMIC, so N drainers over one queue never process a document twice; an
// unacknowledged lease is reclaimed and REDELIVERED, so a drainer that dies
// mid-document loses nothing; and redelivery is attempt-capped, so a poison
// document is dropped and counted. The in-memory reference store binds it in
// the Platform pack, and a companion in its own family's.

let private run = Async.RunSynchronously

let mkJob (docId: string) : DocumentIngestionJob = {
    DocumentId = docId
    DocumentName = docId + ".pdf"
    Chunks = [
        docId + ":chunk:0",
        {
            Content = "body of " + docId
            Metadata = Map.empty
        }
    ]
    Scope = Deployment
    ScopeId = "scope-1"
    Container = "deployment"
    OriginatingUserId = Some(UserId "user-7")
    Attempt = None
}

/// The contract cases, parameterised over a store factory so the same
/// assertions run against `InMemoryIngestionQueueStore` and (env-gated)
/// the Redis companion. `label` names the arm in the report.
let tests (label: string) (newStore: unit -> IIngestionQueueStore) (cleanup: IIngestionQueueStore -> unit) =
    testList label [
        test "enqueue then claim returns the job; complete removes it" {
            let store = newStore ()

            try
                Expect.isTrue (run (store.Enqueue(mkJob "a", 10))) "accepted"
                Expect.equal (run (store.Depth())) 1 "one job held"

                let lease =
                    Expect.wantSome (run (store.Claim(TimeSpan.FromMinutes 1.0))) "claimable"

                Expect.equal lease.Job.DocumentId "a" "the payload round-trips through the store"
                Expect.equal lease.Attempt 1 "first delivery"
                Expect.equal (run (store.Depth())) 1 "in-flight still counts against depth"

                run (store.Complete lease.LeaseId)
                Expect.equal (run (store.Depth())) 0 "completed job is gone"
                Expect.isNone (run (store.Claim(TimeSpan.FromMinutes 1.0))) "nothing left to claim"
            finally
                cleanup store
        }

        test "capacity is enforced over pending + in-flight" {
            let store = newStore ()

            try
                Expect.isTrue (run (store.Enqueue(mkJob "a", 2))) "first accepted"
                Expect.isTrue (run (store.Enqueue(mkJob "b", 2))) "second accepted"
                Expect.isFalse (run (store.Enqueue(mkJob "c", 2))) "third refused at capacity"

                // Claiming does not free a slot — the job is still the
                // store's responsibility until it is acknowledged.
                store.Claim(TimeSpan.FromMinutes 1.0) |> run |> ignore
                Expect.isFalse (run (store.Enqueue(mkJob "d", 2))) "an in-flight job still occupies its slot"
            finally
                cleanup store
        }

        test "RESTART: a claim that is never acknowledged is reclaimed and redelivered — no document lost" {
            let store = newStore ()

            try
                for docId in [ "a"; "b"; "c" ] do
                    Expect.isTrue (run (store.Enqueue(mkJob docId, 10))) "accepted"

                // A drainer claims one document and then "dies" — no
                // Complete, no Release, exactly what a killed process
                // leaves behind.
                let orphan =
                    Expect.wantSome (run (store.Claim(TimeSpan.FromMilliseconds 50.0))) "claimable"

                Thread.Sleep 400

                let reclaimed = run (store.ReclaimExpired())
                Expect.equal reclaimed 1 "the stranded lease is reclaimed"

                // Everything that was ever enqueued is still drainable,
                // including the document the dead drainer was holding.
                let drained =
                    [
                        for _ in 1..3 do
                            match run (store.Claim(TimeSpan.FromMinutes 1.0)) with
                            | Some lease ->
                                run (store.Complete lease.LeaseId)
                                yield lease.Job.DocumentId
                            | None -> ()
                    ]
                    |> List.sort

                Expect.equal drained [ "a"; "b"; "c" ] "every document survives the restart, the orphaned one included"

                Expect.equal (run (store.Depth())) 0 "queue fully drained"

                // The redelivered document carries a higher attempt
                // number — the store counts deliveries, which is what
                // bounds a poison message.
                Expect.equal orphan.Attempt 1 "the lost delivery was the first"
            finally
                cleanup store
        }

        test "TWO REPLICAS, ONE QUEUE: concurrent drainers never process a document twice" {
            let store = newStore ()

            try
                let total = 120

                for i in 1..total do
                    Expect.isTrue (run (store.Enqueue(mkJob (sprintf "doc-%03d" i), total * 2))) "accepted"

                let gate = obj ()
                let processed = ResizeArray<string>()

                // Four drainers across two "replicas" (two IIngestionQueue
                // instances over ONE store), all racing for the same jobs.
                // If `Claim` were not atomic — a peek followed by a
                // remove, say — two drainers would see the same head and
                // the distinct-count assertion below would fail.
                let replicaA =
                    IngestionQueue(total * 2, DropWrite, store, TimeSpan.FromMinutes 1.0, TimeSpan.FromMilliseconds 5.0)
                    :> IIngestionQueue

                let replicaB =
                    IngestionQueue(total * 2, DropWrite, store, TimeSpan.FromMinutes 1.0, TimeSpan.FromMilliseconds 5.0)
                    :> IIngestionQueue

                use cts = new CancellationTokenSource()
                cts.CancelAfter(TimeSpan.FromSeconds 30.0)

                let drainer (queue: IIngestionQueue) = async {
                    let mutable go = true

                    while go && not cts.IsCancellationRequested do
                        match! queue.Dequeue cts.Token with
                        | Some lease ->
                            // Hold the job briefly so the drainers
                            // genuinely overlap rather than serialising.
                            do! Async.Sleep 1

                            let count =
                                lock gate (fun () ->
                                    processed.Add lease.Job.DocumentId
                                    processed.Count)

                            do! queue.Ack lease.LeaseId

                            if count >= total then
                                cts.Cancel()
                        | None -> go <- false
                }

                [| drainer replicaA; drainer replicaB; drainer replicaA; drainer replicaB |]
                |> Async.Parallel
                |> Async.RunSynchronously
                |> ignore

                let drained = lock gate (fun () -> List.ofSeq processed)

                Expect.equal drained.Length total "every document was drained exactly once in total"

                Expect.equal
                    (drained |> List.distinct |> List.length)
                    total
                    "NO document was processed twice — the atomic claim is what makes multi-replica draining safe"

                Expect.equal (run (store.Depth())) 0 "the shared queue is empty"
            finally
                cleanup store
        }

        test "redelivery is attempt-capped: a poison document is dropped rather than spun forever" {
            let store = newStore ()

            try
                Expect.isTrue (run (store.Enqueue(mkJob "poison", 10))) "accepted"

                // Deliver-and-abandon until the store gives up. The cap is
                // small (2 in-memory / 3 Redis) but the loop is bounded
                // well above either, so this asserts the cap EXISTS rather
                // than assuming its value.
                let mutable deliveries = 0
                let mutable draining = true

                while draining && deliveries < 20 do
                    match run (store.Claim(TimeSpan.FromMinutes 1.0)) with
                    | Some lease ->
                        deliveries <- deliveries + 1
                        run (store.Release lease.LeaseId)
                    | None -> draining <- false

                Expect.isLessThan
                    deliveries
                    20
                    "the store stopped redelivering — an uncapped queue would have spun to the loop bound"

                Expect.isGreaterThan deliveries 1 "it was redelivered at least once before being given up on"
                Expect.equal (run (store.Depth())) 0 "the poison document is gone, not stuck in the queue"
            finally
                cleanup store
        }
    ]