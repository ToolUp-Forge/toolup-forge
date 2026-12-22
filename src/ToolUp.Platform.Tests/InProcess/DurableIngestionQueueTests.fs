module ToolUp.Platform.Tests.InProcess.DurableIngestionQueueTests

// ─── Phase 509 — durable ingestion queue: seam + store contract ──────
//
// The shipped ingestion queue is a process-local `Channels` channel, so
// a restart mid-ingestion loses every queued document and
// `ragIngestionInstanceValidator` refuses `ReplicaCount > 1`. Phase 509
// puts an `IIngestionQueue` seam over the queue and an
// `IIngestionQueueStore` under it, so a durable backing can be composed.
//
// Two arms:
//
//  • **Seam / back-compat (always on).** With no store composed the queue
//    behaves exactly as before — same capacity refusal, same depth gauge
//    — and reports `IsDurable = false`, which is what keeps the
//    multi-replica refusal firing (GP 11 / GP 13).
//
//  • **Store contract (always on).** The properties the acceptance rests
//    on, pinned against `InMemoryIngestionQueueStore` — the reference
//    implementation of the same contract the Redis companion implements:
//      - a claim is ATOMIC, so N drainers over ONE queue never process a
//        document twice (a real concurrency test, not a comment);
//      - an unacknowledged lease is reclaimed and REDELIVERED, so a
//        drainer that dies mid-document loses nothing;
//      - redelivery is attempt-capped, so a poison document is dropped
//        and counted rather than spinning a replica forever.
//
// The Redis companion binds the same store contract, over a real Redis, in its
// own family's pack.

open System
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.IngestionTypes
open ToolUp.Platform.Config
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IIngestionQueueStoreContract

let private run = Async.RunSynchronously

// ─── Seam / back-compat arm ──────────────────────────────────────────

let private seamTests =
    testList "IIngestionQueue seam — in-memory default unchanged" [
        test "no store composed ⇒ IsDurable = false and the channel backing is named" {
            let q = IngestionQueue(4)

            Expect.isFalse
                q.IsDurable
                "the default queue is NOT durable — this is what keeps the multi-replica refusal firing"

            Expect.equal q.BackingName "in-memory-channel" "backing named for health output"
        }

        test "capacity refusal is unchanged through the seam" {
            let q = IngestionQueue(2) :> IIngestionQueue
            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "first accepted"
            Expect.isTrue (run (q.EnqueueAsync(mkJob "b"))) "second accepted"

            Expect.isFalse
                (run (q.EnqueueAsync(mkJob "c")))
                "third rejected at capacity — the caller's backpressure contract"
        }

        test "Dequeue hands back the enqueued job and drops the depth gauge" {
            let concrete = IngestionQueue(4)
            let q = concrete :> IIngestionQueue
            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "enqueued"
            Expect.equal concrete.Count 1 "depth gauge sees the pending job"

            let lease =
                Expect.wantSome (run (q.Dequeue CancellationToken.None)) "a queued job must be dequeued"

            Expect.equal lease.Job.DocumentId "a" "the same job comes back"
            Expect.equal lease.Attempt 1 "first delivery"
            Expect.equal concrete.Count 0 "depth gauge drops at dequeue, as it always has"
        }

        test "Ack / Abandon / RecoverStranded are inert on the channel (nothing to redeliver from)" {
            let q = IngestionQueue(4) :> IIngestionQueue
            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "enqueued"

            let lease = Expect.wantSome (run (q.Dequeue CancellationToken.None)) "dequeued"

            run (q.Abandon(lease.LeaseId, "drainer died"))

            Expect.equal
                (run (q.RecoverStranded()))
                0
                "a process-local channel has no stranded state to recover — it died with the process, which is exactly the gap the durable arm closes"
        }
    ]

// ─── Depth gauge over a store-side drop ──────────────────────────────

let private depthTests =
    testList "IngestionQueue depth gauge over a store" [
        test "a job the store drops at its attempt cap leaves Depth equal to the jobs still queued" {
            let store = InMemoryIngestionQueueStore(2)
            let concrete = IngestionQueue(10, store = (store :> IIngestionQueueStore))
            let q = concrete :> IIngestionQueue

            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "a enqueued"
            Expect.isTrue (run (q.EnqueueAsync(mkJob "b"))) "b enqueued"
            Expect.equal concrete.Count 2 "two jobs queued"

            // Abandon `a` until the store's two-attempt budget drops it.
            let rec abandonUntilDropped () =
                match run (q.TryDequeue()) with
                | Some lease when lease.Job.DocumentId = "a" ->
                    run (q.Abandon(lease.LeaseId, "drainer failed"))

                    if store.Dropped = 0 then
                        abandonUntilDropped ()
                | Some lease ->
                    // `b` is returned untouched so it stays queued.
                    run (q.Abandon(lease.LeaseId, "not this one"))
                    abandonUntilDropped ()
                | None -> failtest "the queue ran dry before the store dropped `a`"

            abandonUntilDropped ()

            Expect.equal store.Dropped 1 "the store dropped `a` at its attempt cap"
            let stillQueued = run ((store :> IIngestionQueueStore).Depth())
            Expect.equal concrete.Count stillQueued "the depth gauge counts exactly the jobs still queued"
        }
    ]

// ─── Store-contract arm ──────────────────────────────────────────────

// ─── The validator lift (509.D) ──────────────────────────────────────

let private cfg (replicaCount: int) (escapeHatch: bool) : ServerConfig = {
    ServerConfig.defaults with
        MultiInstance = {
            ServerConfig.defaults.MultiInstance with
                ReplicaCount = replicaCount
        }
        RiskAcknowledgements = {
            ServerConfig.defaults.RiskAcknowledgements with
                AcceptInProcessIngestionInMultiInstance = escapeHatch
        }
}

let private validate (config: ServerConfig) (durableQueue: bool) : ValidationResult =
    let v =
        ToolUp.RAG.RagConfigValidator.ragIngestionInstanceValidator (config, durableQueue, DropWrite, (fun () -> 0))

    v.Validate() |> Async.RunSynchronously

let private validatorTests =
    testList "Phase 509.D — the multi-replica refusal is lifted by a durable queue, not removed" [
        test "in-memory queue + ReplicaCount = 1 → Ok" {
            Expect.equal (validate (cfg 1 false) false) Ok "single instance was always fine"
        }

        test "in-memory queue + ReplicaCount = 2 → Error (the refusal still fires)" {
            match validate (cfg 2 false) false with
            | Error msg ->
                Expect.stringContains msg "ReplicaCount = 2" "names the replica count"
                Expect.stringContains msg "process-local channel" "names why"

                Expect.stringContains
                    msg
                    "withDurableIngestionQueue"
                    "points at the fix this phase shipped, not just the escape hatch"

                Expect.stringContains msg "AcceptInProcessIngestionInMultiInstance" "still documents the escape hatch"
            | other -> failtestf "expected Error, got %A" other
        }

        test "DURABLE queue + ReplicaCount = 2 → Ok (the premise of the refusal no longer holds)" {
            Expect.equal
                (validate (cfg 2 false) true)
                Ok
                "a durable queue outlives the process and claims atomically, so multi-replica ingestion is safe"
        }

        test "escape hatch still works for a deployment that accepts best-effort ingestion" {
            Expect.equal (validate (cfg 2 true) false) Ok "explicit opt-in unchanged"
        }
    ]

// ─── Composition: a durable store makes the composed queue durable ───

let private compositionTests =
    testList "composed queue reports its backing" [
        test "a store composed ⇒ IsDurable = true and the backing is named" {
            let store = InMemoryIngestionQueueStore() :> IIngestionQueueStore
            let q = IngestionQueue(10, DropWrite, store)
            Expect.isTrue q.IsDurable "the composed queue is durable"
            Expect.equal q.BackingName "in-memory" "reports the store's own name"
        }

        test "an enqueue through the queue lands in the store, and vice versa" {
            let store = InMemoryIngestionQueueStore() :> IIngestionQueueStore

            let q =
                IngestionQueue(10, DropWrite, store, TimeSpan.FromMinutes 1.0, TimeSpan.FromMilliseconds 5.0)
                :> IIngestionQueue

            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "enqueued through the queue"

            Expect.equal
                (run (store.Depth()))
                1
                "the store holds it — the queue is not buffering behind the store's back"

            // A job put straight into the store is visible to the queue —
            // this is the shape a SIBLING replica's enqueue takes.
            Expect.isTrue (run (store.Enqueue(mkJob "b", 10))) "sibling replica enqueued"

            let drained =
                [
                    for _ in 1..2 do
                        match run (q.Dequeue CancellationToken.None) with
                        | Some lease ->
                            run (q.Ack lease.LeaseId)
                            yield lease.Job.DocumentId
                        | None -> ()
                ]
                |> List.sort

            Expect.equal drained [ "a"; "b" ] "this replica drains its own AND the sibling's document"
        }

        test "RecoverStranded on the composed queue reclaims an expired lease" {
            let store = InMemoryIngestionQueueStore() :> IIngestionQueueStore

            let q =
                IngestionQueue(10, DropWrite, store, TimeSpan.FromMilliseconds 50.0, TimeSpan.FromMilliseconds 5.0)
                :> IIngestionQueue

            Expect.isTrue (run (q.EnqueueAsync(mkJob "a"))) "enqueued"

            // Dequeue and never Ack — the process "dies" here.
            run (q.Dequeue CancellationToken.None) |> ignore
            Thread.Sleep 400

            Expect.equal (run (q.RecoverStranded())) 1 "the stranded lease is reclaimed by the restarted replica"

            let lease =
                Expect.wantSome (run (q.Dequeue CancellationToken.None)) "and the document is drainable again"

            Expect.equal lease.Job.DocumentId "a" "no document lost across the restart"
            Expect.equal lease.Attempt 2 "the redelivery is counted"
        }
    ]

[<Tests>]
let tests =
    testList "Phase 509 — durable ingestion queue" [
        seamTests
        depthTests
        compositionTests
        IIngestionQueueStoreContract.tests
            "in-memory reference store"
            (fun () -> InMemoryIngestionQueueStore(2) :> IIngestionQueueStore)
            ignore
        validatorTests
    ]