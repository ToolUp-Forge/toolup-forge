module ToolUp.Platform.Tests.Contracts.IJobStoreContract

open System
open System.IO
open Expecto
// The shipped wire codec + the generated `JobDefinition` decoder, for
// the Phase 9c.F serialiser round-trip below. Opened BEFORE
// `ToolUp.Platform` so the platform's own type names win the
// last-declaration-wins resolution.
open ToolUp.Remoting
open ToolUp.Remoting.MsgPack
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs

// ─── IJobStore contract pack ─────────────────────────────────────
//
// Parametrised tests for any `IJobStore` implementation. Each test
// asks the factory for a fresh `(store, scopeA, scopeB)` triple
// where the two scopes are GUID-suffixed so concurrent test runs
// against the same shared substrate (e.g. local disk) cannot
// interfere.
//
// Coverage targets the interface contract — round-trip, scope
// isolation (GP 4), idempotency lookup, run-history newest-first
// ordering, due-job filtering. Cron-parser correctness is exercised
// separately in `CronExpressionTests` since that module is pure.
//
// Phase 9c.F added the assertions Phase 9c deferred "until a second
// implementation exists" — the `JobRetryPolicy` and `ShardKey`
// round-trips, and the wire round-trip of a stored `JobDefinition`.
// The RESTART arm lives in `restartTests` below rather than here,
// because it needs something `factory` cannot express: a second store
// instance over the SAME durable substrate.

/// What `restartTests` needs that the plain `factory` cannot give it:
/// the ability to open a SECOND store over the same durable substrate,
/// which is the only way a pack can ask whether a write survived the
/// process that made it.
///
/// An implementation whose substrate is genuinely per-instance (a
/// purely in-memory store) has no honest binding for this arm and
/// should not bind it — a re-open that returns the same object proves
/// nothing, and a pack that accepts one would report durability it did
/// not observe.
type ReopenableStore = {
    /// Open a store over this binding's substrate. Called more than
    /// once; every call must reach the same durable state.
    Open: unit -> IJobStore
    /// A scope id unique to this binding, so a shared substrate (local
    /// disk, a shared emulator) cannot leak between runs.
    ScopeId: string
}

let tests (name: string) (factory: unit -> IJobStore * string * string) =

    let mkRegistration scopeId handlerName : JobDefinition = {
        JobId = Guid.NewGuid()
        ScopeId = scopeId
        Handler = handlerName
        Payload = """{"x":1}"""
        Trigger = CronTrigger "0 9 * * *"
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        Status = Active
        CreatedAt = DateTime.UtcNow
        CreatedBy = "alice"
        NextRunAt = Some(DateTime(2026, 4, 29, 9, 0, 0))
        LastRunAt = None
        LastRunStatus = None
        LastRunError = None
        ConsecutiveFailures = 0
        Tags = Map.empty
        LastRunWarning = None
    }

    let mkRun (job: JobDefinition) attempt status : JobRun = {
        RunId = Guid.NewGuid()
        JobId = job.JobId
        ScopeId = job.ScopeId
        Attempt = attempt
        StartedAt = DateTime.UtcNow
        CompletedAt = Some(DateTime.UtcNow)
        Status = status
        Error = None
        DurationMs = Some 100L
        ExternalHandle = None
        Warning = None
    }

    /// Phase 319 — an `ExternalHandle` with every field distinct, so a
    /// round-trip test can tell a genuinely-preserved handle from one
    /// the converter reconstructed with defaults or field-swapped.
    let mkHandle (scopeId: string) (nativeRef: string) : ExternalHandle = {
        HandleId = Guid.NewGuid()
        Backend = "contract-backend"
        ScopeId = scopeId
        NativeRef = nativeRef
        SubmittedAt = DateTime(2026, 8, 4, 11, 22, 33, DateTimeKind.Utc)
    }

    /// Phase 319 — a run parked in `AwaitingExternal`: open (no
    /// `CompletedAt`, no `DurationMs`) and carrying its handle, exactly
    /// the shape `JobResult.HandedOff` produces.
    let mkAwaitingRun (job: JobDefinition) attempt (handle: ExternalHandle) : JobRun = {
        mkRun job attempt AwaitingExternal with
            CompletedAt = None
            DurationMs = None
            ExternalHandle = Some handle
    }

    testList $"{name} — IJobStore contract" [

        testCaseAsync "Save then Get round-trips"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "test"
            do! JobStoreWrite.orRaise <| store.Save job

            match! store.Get(scopeA, job.JobId) with
            | Some retrieved ->
                Expect.equal retrieved.JobId job.JobId "id round-trip"
                Expect.equal retrieved.Handler "test" "handler round-trip"
                Expect.equal retrieved.Status Active "status round-trip"
            | None -> failtest "Expected Some, got None"
        }

        testCaseAsync "Get of unknown id returns None"
        <| async {
            let store, scopeA, _ = factory ()

            match! store.Get(scopeA, Guid.NewGuid()) with
            | None -> ()
            | Some _ -> failtest "Expected None for unknown jobId"
        }

        testCaseAsync "ListJobs returns every saved job in scope"
        <| async {
            let store, scopeA, _ = factory ()
            let j1 = mkRegistration scopeA "a"
            let j2 = mkRegistration scopeA "b"
            do! JobStoreWrite.orRaise <| store.Save j1
            do! JobStoreWrite.orRaise <| store.Save j2

            let! jobs = store.ListJobs scopeA
            let ids = jobs |> List.map _.JobId |> Set.ofList
            Expect.equal ids (Set.ofList [ j1.JobId; j2.JobId ]) "both jobs returned"
        }

        testCaseAsync "Cross-scope isolation — scope A jobs invisible to scope B"
        <| async {
            let store, scopeA, scopeB = factory ()
            let job = mkRegistration scopeA "test"
            do! JobStoreWrite.orRaise <| store.Save job

            let! bJobs = store.ListJobs scopeB
            Expect.isEmpty bJobs "scope B sees no scope A jobs"

            match! store.Get(scopeB, job.JobId) with
            | None -> ()
            | Some _ -> failtest "scope B should not see scope A's job by id"
        }

        testCaseAsync "ListJobsUnderKey returns the handler's jobs under the key, every state, oldest first"
        <| async {
            let store, scopeA, _ = factory ()

            let at (minute: int) =
                DateTime(2026, 9, 1, 9, minute, 0, DateTimeKind.Utc)

            let keyed (handler: string) (key: string option) (minute: int) = {
                mkRegistration scopeA handler with
                    ShardKey = key
                    CreatedAt = at minute
            }

            let newer = keyed "restock" (Some "sku-1") 2
            let older = keyed "restock" (Some "sku-1") 1

            for job in [ newer; older ] do
                do! JobStoreWrite.orRaise <| store.Save job

            do!
                JobStoreWrite.orRaise
                <| store.Update {
                    older with
                        Status = JobStatus.Cancelled
                }

            let! listed = store.ListJobsUnderKey(scopeA, "restock", "sku-1")

            Expect.equal (listed |> List.map _.JobId) [ older.JobId; newer.JobId ] "both, oldest first"
            Expect.equal listed.Head.Status JobStatus.Cancelled "a cancelled job is listed, as ListJobs lists it"
        }

        testCaseAsync "ListJobsUnderKey returns none for a key no job of the handler is under"
        <| async {
            let store, scopeA, scopeB = factory ()

            let keyed (scopeId: string) (handler: string) (key: string option) = {
                mkRegistration scopeId handler with
                    ShardKey = key
            }

            for job in
                [
                    keyed scopeA "restock" None
                    keyed scopeA "reprice" (Some "sku-1")
                    keyed scopeB "restock" (Some "sku-1")
                ] do
                do! JobStoreWrite.orRaise <| store.Save job

            let! listed = store.ListJobsUnderKey(scopeA, "restock", "sku-1")

            Expect.isEmpty
                listed
                "an unkeyed job, another handler's under the key, and another scope's are none of them"
        }

        testCaseAsync "ListJobsUnderKey does not return a job of the same handler under another key"
        <| async {
            let store, scopeA, _ = factory ()

            let keyed (key: string) = {
                mkRegistration scopeA "restock" with
                    ShardKey = Some key
            }

            let mine = keyed "sku-1"

            for job in [ mine; keyed "sku-10" ] do
                do! JobStoreWrite.orRaise <| store.Save job

            let! listed = store.ListJobsUnderKey(scopeA, "restock", "sku-1")
            Expect.equal (listed |> List.map _.JobId) [ mine.JobId ] "only the job under sku-1"
        }

        testCaseAsync "EventTriggeredJobs returns the Active jobs the event triggers, oldest first"
        <| async {
            let store, scopeA, scopeB = factory ()

            let on (scopeId: string) (trigger: Trigger) (minute: int) = {
                mkRegistration scopeId "restock" with
                    Trigger = trigger
                    NextRunAt = None
                    CreatedAt = DateTime(2026, 9, 1, 9, minute, 0, DateTimeKind.Utc)
            }

            let newer = on scopeA (OnEvent "shop.sold") 2
            let older = on scopeA (OnEvent "shop.sold") 1
            let disabled = on scopeA (OnEvent "shop.sold") 3
            let otherEvent = on scopeA (OnEvent "shop.restocked") 4
            let cron = on scopeA (CronTrigger "0 9 * * *") 5
            let otherScope = on scopeB (OnEvent "shop.sold") 6

            for job in [ newer; older; disabled; otherEvent; cron; otherScope ] do
                do! JobStoreWrite.orRaise <| store.Save job

            do!
                JobStoreWrite.orRaise
                <| store.Update {
                    disabled with
                        Status = JobStatus.Disabled
                }

            let! triggered = store.EventTriggeredJobs(scopeA, "shop.sold")

            Expect.equal
                (triggered |> List.map _.JobId)
                [ older.JobId; newer.JobId ]
                "the two Active jobs on the event, oldest first; not the disabled one, another event's, a cron job's or another scope's"
        }

        testCaseAsync "EventTriggeredJobs follows a job whose trigger or status an Update changed"
        <| async {
            let store, scopeA, _ = factory ()

            let job = {
                mkRegistration scopeA "restock" with
                    Trigger = OnEvent "shop.sold"
                    NextRunAt = None
            }

            do! JobStoreWrite.orRaise <| store.Save job
            let! before = store.EventTriggeredJobs(scopeA, "shop.sold")
            Expect.equal (before |> List.map _.JobId) [ job.JobId ] "triggered as saved"

            let moved = {
                job with
                    Trigger = OnEvent "shop.restocked"
            }

            do! JobStoreWrite.orRaise <| store.Update moved
            let! old = store.EventTriggeredJobs(scopeA, "shop.sold")
            let! renamed = store.EventTriggeredJobs(scopeA, "shop.restocked")
            Expect.isEmpty old "no longer triggered by the event it left"
            Expect.equal (renamed |> List.map _.JobId) [ job.JobId ] "triggered by the event it moved to"

            do!
                JobStoreWrite.orRaise
                <| store.Update {
                    moved with
                        Status = JobStatus.Cancelled
                }

            let! cancelled = store.EventTriggeredJobs(scopeA, "shop.restocked")
            Expect.isEmpty cancelled "a cancelled job is triggered by nothing"

            do! JobStoreWrite.orRaise <| store.Update { moved with Status = JobStatus.Active }

            let! restored = store.EventTriggeredJobs(scopeA, "shop.restocked")
            Expect.equal (restored |> List.map _.JobId) [ job.JobId ] "triggered again once Active"
        }

        testCaseAsync "EventTriggeredJobs returns none for an event no job is triggered by"
        <| async {
            let store, scopeA, _ = factory ()
            let! none = store.EventTriggeredJobs(scopeA, "shop.sold")
            Expect.isEmpty none "an empty scope"
            do! JobStoreWrite.orRaise <| store.Save(mkRegistration scopeA "restock")
            let! still = store.EventTriggeredJobs(scopeA, "shop.sold")
            Expect.isEmpty still "a scope holding only a cron job"
        }

        testCaseAsync "Update overwrites existing record"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "test"
            do! JobStoreWrite.orRaise <| store.Save job

            let updated = {
                job with
                    Status = Disabled
                    LastRunStatus = Some Succeeded
            }

            do! JobStoreWrite.orRaise <| store.Update updated

            match! store.Get(scopeA, job.JobId) with
            | Some r ->
                Expect.equal r.Status Disabled "status updated"
                Expect.equal r.LastRunStatus (Some Succeeded) "lastRunStatus updated"
            | None -> failtest "expected Some after Update"
        }

        testCaseAsync "FindByIdempotencyKey returns existing live match"
        <| async {
            let store, scopeA, _ = factory ()

            let job = {
                mkRegistration scopeA "test" with
                    Idempotency =
                        Some {
                            Key = "daily-rollup"
                            TtlSeconds = 3600
                        }
            }

            do! JobStoreWrite.orRaise <| store.Save job

            let! found = store.FindByIdempotencyKey(scopeA, "daily-rollup", 3600, DateTime.UtcNow)
            Expect.equal found (Some job.JobId) "live key match returns existing JobId"
        }

        testCaseAsync "FindByIdempotencyKey returns None outside TTL"
        <| async {
            let store, scopeA, _ = factory ()

            let job = {
                mkRegistration scopeA "test" with
                    CreatedAt = DateTime.UtcNow.AddSeconds(-100.0)
                    Idempotency = Some { Key = "expired"; TtlSeconds = 60 }
            }

            do! JobStoreWrite.orRaise <| store.Save job

            let! found = store.FindByIdempotencyKey(scopeA, "expired", 60, DateTime.UtcNow)
            Expect.equal found None "expired key returns None — even though job exists"
        }

        testCaseAsync "FindByIdempotencyKey honours scope boundary"
        <| async {
            let store, scopeA, scopeB = factory ()

            let job = {
                mkRegistration scopeA "test" with
                    Idempotency = Some { Key = "shared"; TtlSeconds = 3600 }
            }

            do! JobStoreWrite.orRaise <| store.Save job

            let! found = store.FindByIdempotencyKey(scopeB, "shared", 3600, DateTime.UtcNow)
            Expect.equal found None "scope B does not see scope A's idempotency key"
        }

        testCaseAsync "FindByIdempotencyKey returns None for a never-seen key"
        <| async {
            let store, scopeA, _ = factory ()

            // Populate the scope with N other definitions to make sure
            // the lookup doesn't accidentally degrade to a scan.
            for i in 1..5 do
                let job = {
                    mkRegistration scopeA $"other-{i}" with
                        Idempotency =
                            Some {
                                Key = $"other-{i}"
                                TtlSeconds = 3600
                            }
                }

                do! JobStoreWrite.orRaise <| store.Save job

            let! found = store.FindByIdempotencyKey(scopeA, "never-seen", 3600, DateTime.UtcNow)
            Expect.equal found None "an unseen key returns None even when the scope has other entries"
        }

        testCaseAsync "DueJobs returns empty when no jobs are due"
        <| async {
            let store, scopeA, _ = factory ()
            let now = DateTime.UtcNow

            // All future or non-Active.
            for i in 1..3 do
                let job = {
                    mkRegistration scopeA $"future-{i}" with
                        NextRunAt = Some(now.AddMinutes(60.0))
                }

                do! JobStoreWrite.orRaise <| store.Save job

            let! due = store.DueJobs(scopeA, now)
            Expect.isEmpty due "no jobs due → empty list"
        }

        testCaseAsync "RecordRun + GetRecentRuns round-trip newest-first"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "test"
            do! JobStoreWrite.orRaise <| store.Save job

            let r1 = {
                mkRun job 1 Failed with
                    StartedAt = DateTime.UtcNow.AddMinutes(-5.0)
            }

            let r2 = {
                mkRun job 2 Failed with
                    StartedAt = DateTime.UtcNow.AddMinutes(-3.0)
            }

            let r3 = {
                mkRun job 3 Succeeded with
                    StartedAt = DateTime.UtcNow
            }

            do! JobStoreWrite.orRaise <| store.RecordRun r1
            do! JobStoreWrite.orRaise <| store.RecordRun r2
            do! JobStoreWrite.orRaise <| store.RecordRun r3

            let! recent = store.GetRecentRuns(scopeA, job.JobId, 10)
            Expect.equal recent.Length 3 "three runs persisted"
            Expect.equal recent[0].Attempt 3 "newest first (attempt 3)"
            Expect.equal recent[2].Attempt 1 "oldest last (attempt 1)"
        }

        testCaseAsync "DueJobs filters Active + NextRunAt <= now"
        <| async {
            let store, scopeA, _ = factory ()
            let now = DateTime.UtcNow

            let dueActive = {
                mkRegistration scopeA "due" with
                    NextRunAt = Some(now.AddMinutes(-1.0))
            }

            let futureActive = {
                mkRegistration scopeA "future" with
                    NextRunAt = Some(now.AddMinutes(10.0))
            }

            let dueButDisabled = {
                mkRegistration scopeA "disabled" with
                    NextRunAt = Some(now.AddMinutes(-1.0))
                    Status = Disabled
            }

            do! JobStoreWrite.orRaise <| store.Save dueActive
            do! JobStoreWrite.orRaise <| store.Save futureActive
            do! JobStoreWrite.orRaise <| store.Save dueButDisabled

            let! due = store.DueJobs(scopeA, now)
            let names = due |> List.map _.Handler |> Set.ofList
            Expect.equal names (Set.singleton "due") "only Active + due returned"
        }

        testCaseAsync "ListScopesWithJobs enumerates distinct scopes"
        <| async {
            let store, scopeA, scopeB = factory ()
            do! JobStoreWrite.orRaise <| store.Save(mkRegistration scopeA "a")
            do! JobStoreWrite.orRaise <| store.Save(mkRegistration scopeB "b")

            let! scopes = store.ListScopesWithJobs()
            let asSet = Set.ofList scopes
            Expect.isTrue (asSet.Contains scopeA) "scope A listed"
            Expect.isTrue (asSet.Contains scopeB) "scope B listed"
        }

        // ─── Phase 319 — external hand-off persistence ───────────
        //
        // Two obligations an implementation takes on: round-trip the
        // `ExternalHandle` on a `JobRun`, and answer
        // `AwaitingExternalRuns` from the awaiting set only — including
        // taking runs OUT of it as they go terminal, which is the half
        // that fails silently (a store that only ever adds looks
        // perfectly correct until the scheduler re-polls handles for
        // work that finished days ago).

        testCaseAsync "Phase 319 — ExternalHandle round-trips through RecordRun + GetRecentRuns"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            let handle = mkHandle scopeA "backend-token-42"
            do! JobStoreWrite.orRaise <| store.RecordRun(mkAwaitingRun job 1 handle)

            let! recent = store.GetRecentRuns(scopeA, job.JobId, 10)
            Expect.equal recent.Length 1 "the awaiting run persisted"
            let run = recent.Head

            Expect.equal run.Status AwaitingExternal "status round-trip"

            match run.ExternalHandle with
            | None -> failtest "the ExternalHandle was lost on the round-trip"
            | Some h ->
                // Every field asserted individually: a converter that
                // reconstructs the record with defaults, or swaps two
                // same-typed fields, passes an `isSome` check.
                Expect.equal h.HandleId handle.HandleId "HandleId round-trip"
                Expect.equal h.Backend handle.Backend "Backend round-trip"
                Expect.equal h.ScopeId handle.ScopeId "ScopeId round-trip"
                Expect.equal h.NativeRef handle.NativeRef "NativeRef (the backend's opaque token) round-trip"
                Expect.equal h.SubmittedAt handle.SubmittedAt "SubmittedAt round-trip"

            // The control: an ordinary in-process run must round-trip
            // `None`, not an empty-ish handle. Without this the test
            // above passes against an implementation that fabricates a
            // handle for every run.
            let plain = mkRun job 2 Succeeded
            do! JobStoreWrite.orRaise <| store.RecordRun plain
            let! recent2 = store.GetRecentRuns(scopeA, job.JobId, 10)

            let plainRead = recent2 |> List.find (fun r -> r.RunId = plain.RunId)

            Expect.isNone plainRead.ExternalHandle "an in-process run carries no handle"
        }

        testCaseAsync "Phase 319 — AwaitingExternalRuns returns empty when nothing is awaiting"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "no-handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            // Populate ordinary run history, so "empty" is a real answer
            // about the awaiting set rather than an answer about an
            // empty store.
            do! JobStoreWrite.orRaise <| store.RecordRun(mkRun job 1 Succeeded)
            do! JobStoreWrite.orRaise <| store.RecordRun(mkRun job 2 Failed)
            do! JobStoreWrite.orRaise <| store.RecordRun(mkRun job 3 DeadLettered)

            let! awaiting = store.AwaitingExternalRuns(scopeA, 100)
            Expect.isEmpty awaiting "no awaiting runs → empty, despite three runs in history"
        }

        testCaseAsync "Phase 319 — AwaitingExternalRuns returns awaiting runs with handles"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            let h1 = mkHandle scopeA "ref-1"
            let h2 = mkHandle scopeA "ref-2"
            let a1 = mkAwaitingRun job 1 h1
            let a2 = mkAwaitingRun job 2 h2

            // A terminal run of the same job must not appear.
            do! JobStoreWrite.orRaise <| store.RecordRun(mkRun job 3 Succeeded)
            do! JobStoreWrite.orRaise <| store.RecordRun a1
            do! JobStoreWrite.orRaise <| store.RecordRun a2

            let! awaiting = store.AwaitingExternalRuns(scopeA, 100)

            let ids = awaiting |> List.map _.RunId |> Set.ofList
            Expect.equal ids (Set.ofList [ a1.RunId; a2.RunId ]) "exactly the two awaiting runs"

            Expect.isTrue
                (awaiting |> List.forall (fun r -> r.Status = AwaitingExternal))
                "every returned run is AwaitingExternal"

            let refs =
                awaiting
                |> List.choose (fun r -> r.ExternalHandle |> Option.map _.NativeRef)
                |> Set.ofList

            Expect.equal refs (Set.ofList [ "ref-1"; "ref-2" ]) "each returned run carries its own handle"
        }

        testCaseAsync "Phase 319 — a run that leaves AwaitingExternal leaves the awaiting set"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            let handle = mkHandle scopeA "ref-terminal"
            let awaitingRun = mkAwaitingRun job 1 handle
            do! JobStoreWrite.orRaise <| store.RecordRun awaitingRun

            let! before = store.AwaitingExternalRuns(scopeA, 100)
            Expect.equal (before |> List.map _.RunId) [ awaitingRun.RunId ] "awaiting before reconciliation"

            // Reconciliation's write: the SAME run (same RunId, same
            // StartedAt) going terminal. This is the assertion that
            // catches an implementation which only ever adds to its
            // index — the scheduler would otherwise re-poll a finished
            // handle on every tick for the life of the deployment.
            do!
                JobStoreWrite.orRaise
                <| store.RecordRun {
                    awaitingRun with
                        Status = Succeeded
                        CompletedAt = Some DateTime.UtcNow
                }

            let! after = store.AwaitingExternalRuns(scopeA, 100)
            Expect.isEmpty after "the reconciled run is no longer awaiting"

            // ...and it is still readable as a run, with its handle
            // intact. Leaving the awaiting set must not mean losing the
            // record of which backend ran it.
            let! recent = store.GetRecentRuns(scopeA, job.JobId, 10)
            let reconciled = recent |> List.find (fun r -> r.RunId = awaitingRun.RunId)
            Expect.equal reconciled.Status Succeeded "the terminal status persisted"

            Expect.equal
                (reconciled.ExternalHandle |> Option.map _.NativeRef)
                (Some "ref-terminal")
                "the handle survives reconciliation"
        }

        testCaseAsync "Phase 319 — AwaitingExternalRuns honours the scope boundary"
        <| async {
            let store, scopeA, scopeB = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            do!
                JobStoreWrite.orRaise
                <| store.RecordRun(mkAwaitingRun job 1 (mkHandle scopeA "ref-a"))

            let! bAwaiting = store.AwaitingExternalRuns(scopeB, 100)
            Expect.isEmpty bAwaiting "scope B sees none of scope A's awaiting runs (GP 4)"

            let! aAwaiting = store.AwaitingExternalRuns(scopeA, 100)
            Expect.equal aAwaiting.Length 1 "scope A still sees its own"
        }

        testCaseAsync "Phase 319 — AwaitingExternalRuns caps the batch at limit"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            for i in 1..5 do
                do!
                    JobStoreWrite.orRaise
                    <| store.RecordRun(mkAwaitingRun job i (mkHandle scopeA $"ref-{i}"))

            let! capped = store.AwaitingExternalRuns(scopeA, 2)
            Expect.equal capped.Length 2 "limit respected"

            let! all = store.AwaitingExternalRuns(scopeA, 100)
            Expect.equal all.Length 5 "the cap bounds the batch, it does not drop runs"

            let! none = store.AwaitingExternalRuns(scopeA, 0)
            Expect.isEmpty none "a non-positive limit yields nothing rather than everything"
        }

        testCaseAsync "Phase 319 — a handle-less awaiting run is still returned, not filtered"
        <| async {
            let store, scopeA, _ = factory ()
            let job = mkRegistration scopeA "handoff"
            do! JobStoreWrite.orRaise <| store.Save job

            // Malformed: AwaitingExternal with no handle. Unreachable via
            // `JobResult.HandedOff`, but the store must surface it so the
            // scheduler can fail it — filtering it here would leave the
            // run awaiting forever with nothing anywhere reporting why.
            let malformed = {
                mkRun job 1 AwaitingExternal with
                    CompletedAt = None
                    ExternalHandle = None
            }

            do! JobStoreWrite.orRaise <| store.RecordRun malformed

            let! awaiting = store.AwaitingExternalRuns(scopeA, 100)
            Expect.equal (awaiting |> List.map _.RunId) [ malformed.RunId ] "the malformed run is visible"
            Expect.isNone awaiting.Head.ExternalHandle "and it is honestly reported as handle-less"
        }

        // ─── Phase 9c.F — the deferred portability assertions ─────
        //
        // Phase 9c wrote `JobRetryPolicy.defaults` and `ShardKey = None`
        // into `mkRegistration` above and asserted nothing about either,
        // deferring the assertions "until a second implementation
        // exists". One does (Phase 9c.E), so these are what that
        // deferral owed. Each is about a field the SDK itself never
        // reads — which is exactly why a store can drop one and stay
        // green on every other case in this pack.

        testCaseAsync "Phase 9c.F — rule 3: a non-default JobRetryPolicy round-trips through the store"
        <| async {
            let store, scopeA, _ = factory ()

            // Every field differs from `JobRetryPolicy.defaults`
            // (3 / 30s / 30min / None), so a store that reconstructed
            // the policy from defaults rather than from what it
            // persisted fails on all four rather than passing by
            // coincidence.
            let policy: JobRetryPolicy = {
                MaxAttempts = 7
                InitialBackoff = TimeSpan.FromSeconds 45.0
                MaxBackoff = TimeSpan.FromMinutes 17.0
                DeadLetterDestination = Some "dead-letters/contract-pack"
            }

            let job = {
                mkRegistration scopeA "retry" with
                    RetryPolicy = policy
            }

            do! JobStoreWrite.orRaise <| store.Save job

            let expectPolicy (label: string) (actual: JobRetryPolicy) =
                Expect.equal actual.MaxAttempts policy.MaxAttempts $"%s{label}: MaxAttempts"
                Expect.equal actual.InitialBackoff policy.InitialBackoff $"%s{label}: InitialBackoff"
                Expect.equal actual.MaxBackoff policy.MaxBackoff $"%s{label}: MaxBackoff"

                Expect.equal
                    actual.DeadLetterDestination
                    policy.DeadLetterDestination
                    $"%s{label}: DeadLetterDestination"

            match! store.Get(scopeA, job.JobId) with
            | Some retrieved -> expectPolicy "Get" retrieved.RetryPolicy
            | None -> failtest "expected the saved job"

            // The list read path is a separate projection in several
            // stores, so it is asserted separately rather than assumed.
            let! listed = store.ListJobs scopeA

            match listed |> List.tryFind (fun j -> j.JobId = job.JobId) with
            | Some retrieved -> expectPolicy "ListJobs" retrieved.RetryPolicy
            | None -> failtest "expected the saved job in ListJobs"

            // And the write path that is not `Save`.
            let widened = {
                policy with
                    MaxAttempts = 2
                    DeadLetterDestination = None
            }

            do! JobStoreWrite.orRaise <| store.Update { job with RetryPolicy = widened }

            match! store.Get(scopeA, job.JobId) with
            | Some retrieved ->
                Expect.equal retrieved.RetryPolicy.MaxAttempts 2 "Update: MaxAttempts"
                Expect.isNone retrieved.RetryPolicy.DeadLetterDestination "Update: DeadLetterDestination cleared"
                Expect.equal retrieved.RetryPolicy.MaxBackoff policy.MaxBackoff "Update: MaxBackoff untouched"
            | None -> failtest "expected the updated job"
        }

        testCaseAsync "Phase 9c.F — rule 5: ShardKey survives by value, and two jobs sharing one still share it"
        <| async {
            let store, scopeA, _ = factory ()

            // What rule 5 makes assertable HERE is the affinity INPUT,
            // not the routing outcome: neither shipped implementation
            // shards (both run every job in one process), so "the same
            // key runs on the same worker" is a claim about a node
            // topology that does not exist to observe. What a router
            // WOULD need is that the key it partitions on arrives
            // intact, by value (rule 1) — and that is a property a
            // store can lose, which is why it is pinned here.
            let shared = "tenant-ledger"

            let a = {
                mkRegistration scopeA "shard-a" with
                    ShardKey = Some shared
            }

            let b = {
                mkRegistration scopeA "shard-b" with
                    ShardKey = Some shared
            }

            let other = {
                mkRegistration scopeA "shard-c" with
                    ShardKey = Some "tenant-reports"
            }

            let unkeyed = mkRegistration scopeA "shard-none"

            for job in [ a; b; other; unkeyed ] do
                do! JobStoreWrite.orRaise <| store.Save job

            let! listed = store.ListJobs scopeA

            let keyOf (job: JobDefinition) =
                match listed |> List.tryFind (fun j -> j.JobId = job.JobId) with
                | Some found -> found.ShardKey
                | None -> failtestf "job %A missing from ListJobs" job.JobId

            Expect.equal (keyOf a) (Some shared) "the key round-trips verbatim"
            Expect.equal (keyOf b) (keyOf a) "two jobs registered under one key still share it after the round-trip"
            Expect.equal (keyOf other) (Some "tenant-reports") "a different key stays different"
            Expect.isNone (keyOf unkeyed) "no key means no key — not the empty string, not a default"

            // Single-read path too: a store that keys its own index on
            // the shard key could serve the list from the index and the
            // record from the blob, and only one of them be right.
            match! store.Get(scopeA, a.JobId) with
            | Some retrieved -> Expect.equal retrieved.ShardKey (Some shared) "Get agrees with ListJobs"
            | None -> failtest "expected the saved job"
        }

        testCaseAsync "Phase 9c.F — a definition read back from the store survives the platform wire round-trip"
        <| async {
            let store, scopeA, _ = factory ()

            // Fixed, whole-second timestamps: the assertion is about
            // the wire codec's fidelity over what the STORE returned,
            // and `DateTime.UtcNow`'s sub-tick tail would make it about
            // clock precision instead.
            let job = {
                mkRegistration scopeA "wire" with
                    CreatedAt = DateTime(2026, 9, 22, 10, 11, 12, DateTimeKind.Utc)
                    NextRunAt = Some(DateTime(2026, 9, 23, 9, 0, 0, DateTimeKind.Utc))
                    Idempotency = Some { Key = "wire-key"; TtlSeconds = 600 }
                    ShardKey = Some "tenant-ledger"
                    RetryPolicy = {
                        MaxAttempts = 5
                        InitialBackoff = TimeSpan.FromSeconds 15.0
                        MaxBackoff = TimeSpan.FromMinutes 5.0
                        DeadLetterDestination = Some "dlq"
                    }
                    Tags = Map [ "origin", "contract-pack"; "replay-of", "none" ]
            }

            do! JobStoreWrite.orRaise <| store.Save job

            let! stored = async {
                match! store.Get(scopeA, job.JobId) with
                | Some retrieved -> return retrieved
                | None -> return failtest "expected the saved job"
            }

            // Out through the shipped writer, back through the GENERATED
            // decoder — the one a Fable admin UI actually reads a
            // definition with. A store that persisted a shape the wire
            // format cannot carry passes every other case in this pack
            // and fails here.
            let bytes =
                let serializer = Write.makeSerializer<JobDefinition> ()
                use buffer = new MemoryStream()
                serializer.Invoke(stored, buffer)
                buffer.ToArray()

            match Read.Reader(bytes).TryReadValue() |> Result.bind PlatformDecoders.jobDefinition with
            | Error e -> failtestf "`JobDefinition` refused its own record: %s" (DecodeError.render e)
            | Ok decoded ->
                Expect.equal decoded.JobId stored.JobId "JobId"
                Expect.equal decoded.ScopeId stored.ScopeId "ScopeId"
                Expect.equal decoded.Handler stored.Handler "Handler"
                Expect.equal decoded.Payload stored.Payload "Payload"
                Expect.equal decoded.Trigger stored.Trigger "Trigger"
                Expect.equal decoded.Idempotency stored.Idempotency "Idempotency"
                Expect.equal decoded.RetryPolicy stored.RetryPolicy "RetryPolicy — rule 3 crosses the wire"
                Expect.equal decoded.ShardKey stored.ShardKey "ShardKey — rule 5's routing input crosses the wire"
                Expect.equal decoded.Precision stored.Precision "Precision — rule 6 crosses the wire"
                Expect.equal decoded.Status stored.Status "Status"
                Expect.equal decoded.Tags stored.Tags "Tags"

                Expect.equal
                    (sprintf "%A" decoded)
                    (sprintf "%A" stored)
                    "the whole record, not only the fields named above"
        }
    ]

/// The restart-survival arm. Separate from `tests` because it needs a
/// `ReopenableStore` rather than a single instance: the question is
/// whether a write survives the process that made it, and no amount of
/// asking one live object can answer it.
///
/// This is the half of Phase 9c.A' that outlived its own phase. 9c.A'
/// proposed a journal on the premise that the shipped default was not
/// durable; the premise was wrong — `BlobJobStore` writes through
/// `IBlobStorage` — but the assertion it was going to make was never
/// written down anywhere, and an unasserted durability claim is the
/// kind that stays true until it quietly does not.
let restartTests (name: string) (factory: unit -> ReopenableStore) =

    let mkDefinition (scopeId: string) (handler: string) : JobDefinition = {
        JobId = Guid.NewGuid()
        ScopeId = scopeId
        Handler = handler
        Payload = """{"x":1}"""
        Trigger = CronTrigger "0 9 * * *"
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        Status = Active
        CreatedAt = DateTime(2026, 9, 22, 8, 0, 0, DateTimeKind.Utc)
        CreatedBy = "alice"
        NextRunAt = Some(DateTime(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc))
        LastRunAt = None
        LastRunStatus = None
        LastRunError = None
        ConsecutiveFailures = 0
        Tags = Map.empty
        LastRunWarning = None
    }

    testList $"{name} — IJobStore restart survival (Phase 9c.F)" [

        testCaseAsync "a job saved before the re-open is still listed afterwards"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let job = mkDefinition scope "survivor"

            let first = binding.Open()
            do! JobStoreWrite.orRaise <| first.Save job

            // The simulated process death: everything after this line
            // runs against an instance that was never told about the
            // write above.
            let second = binding.Open()

            let! listed = second.ListJobs scope

            Expect.isTrue
                (listed |> List.exists (fun j -> j.JobId = job.JobId))
                "the definition outlived the instance that wrote it"

            match! second.Get(scope, job.JobId) with
            | Some retrieved ->
                Expect.equal retrieved.Handler "survivor" "the handler name survived"
                Expect.equal retrieved.Payload job.Payload "the payload survived"
                Expect.equal retrieved.Status Active "and it is still schedulable"
            | None -> failtest "expected the definition after the re-open"
        }

        testCaseAsync "run history survives the re-open"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let job = mkDefinition scope "historic"

            let first = binding.Open()
            do! JobStoreWrite.orRaise <| first.Save job

            do!
                JobStoreWrite.orRaise
                <| first.RecordRun {
                    RunId = Guid.NewGuid()
                    JobId = job.JobId
                    ScopeId = scope
                    Attempt = 1
                    StartedAt = DateTime(2026, 9, 22, 9, 0, 0, DateTimeKind.Utc)
                    CompletedAt = Some(DateTime(2026, 9, 22, 9, 0, 5, DateTimeKind.Utc))
                    Status = Succeeded
                    Error = None
                    DurationMs = Some 5000L
                    ExternalHandle = None
                    Warning = None
                }

            let second = binding.Open()
            let! runs = second.GetRecentRuns(scope, job.JobId, 10)

            Expect.hasLength runs 1 "the attempt row outlived the instance that recorded it"
            Expect.equal runs.Head.Status Succeeded "with its outcome intact"
            Expect.equal runs.Head.Attempt 1 "and its attempt number"
        }

        testCaseAsync "the idempotency index survives the re-open"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId

            let job = {
                mkDefinition scope "idempotent" with
                    Idempotency =
                        Some {
                            Key = "nightly-rollup"
                            TtlSeconds = 3600
                        }
            }

            let first = binding.Open()
            do! JobStoreWrite.orRaise <| first.Save job

            let second = binding.Open()

            let! found = second.FindByIdempotencyKey(scope, "nightly-rollup", 3600, job.CreatedAt.AddMinutes 1.0)

            Expect.equal
                found
                (Some job.JobId)
                "a restart that lost the index would re-run a job the caller asked to run once"
        }

        testCaseAsync "the due-job index survives the re-open"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let job = mkDefinition scope "due"

            let first = binding.Open()
            do! JobStoreWrite.orRaise <| first.Save job

            let second = binding.Open()
            let! due = second.DueJobs(scope, DateTime(2026, 9, 22, 9, 30, 0, DateTimeKind.Utc))

            Expect.isTrue
                (due |> List.exists (fun j -> j.JobId = job.JobId))
                "a restart that lost the next-run index would silently stop firing every job it held"
        }

        testCaseAsync "scope isolation survives the re-open"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let other = scope + "-neighbour"
            let job = mkDefinition scope "isolated"

            let first = binding.Open()
            do! JobStoreWrite.orRaise <| first.Save job

            let second = binding.Open()
            let! neighbours = second.ListJobs other

            Expect.isEmpty
                neighbours
                "GP 4 is not a property of a live instance's filtering — it has to hold over what was persisted"
        }

        // Two instances open at once are two replicas: each has answered an
        // event before the other writes, so nothing either learned earlier
        // may stand in for what the store now holds.
        testCaseAsync "a job saved through one instance is triggered by the next event looked up through another"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let writer, reader = binding.Open(), binding.Open()
            let! _ = writer.EventTriggeredJobs(scope, "shop.sold")
            let! before = reader.EventTriggeredJobs(scope, "shop.sold")
            Expect.isEmpty before "nothing is triggered yet"

            let job = {
                mkDefinition scope "on-sale" with
                    Trigger = OnEvent "shop.sold"
                    NextRunAt = None
            }

            do! JobStoreWrite.orRaise <| writer.Save job
            let! after = reader.EventTriggeredJobs(scope, "shop.sold")
            Expect.equal (after |> List.map _.JobId) [ job.JobId ] "the other instance's next lookup sees the job"
        }

        testCaseAsync
            "a job cancelled through one instance is not triggered by the next event looked up through another"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let writer, reader = binding.Open(), binding.Open()

            let job = {
                mkDefinition scope "on-sale" with
                    Trigger = OnEvent "shop.sold"
                    NextRunAt = None
            }

            do! JobStoreWrite.orRaise <| writer.Save job
            let! before = reader.EventTriggeredJobs(scope, "shop.sold")
            Expect.equal (before |> List.map _.JobId) [ job.JobId ] "triggered while Active"

            do!
                JobStoreWrite.orRaise
                <| writer.Update {
                    job with
                        Status = JobStatus.Cancelled
                }

            let! after = reader.EventTriggeredJobs(scope, "shop.sold")
            Expect.isEmpty after "the other instance's next lookup no longer sees it"
        }
    ]

/// The failing-backend arm. `factory` builds the implementation
/// over a backend that refuses every write, and names a scope for the run.
/// A store with no backend to fail has no honest binding for this arm.
///
/// What it holds every implementation to: `Save`, `Update` and `RecordRun`
/// answer `JobStoreError` when the write did not persist — never `Ok`, never
/// an exception — and a refused write leaves nothing a later read returns.
let failingBackendTests (name: string) (factory: unit -> IJobStore * string) =
    let definition (scopeId: string) : JobDefinition = {
        JobId = Guid.NewGuid()
        ScopeId = scopeId
        Handler = "contract"
        Payload = "{}"
        Trigger = CronTrigger "0 9 * * *"
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        Status = Active
        CreatedAt = DateTime.UtcNow
        CreatedBy = "alice"
        NextRunAt = Some(DateTime.UtcNow.AddHours 1.0)
        LastRunAt = None
        LastRunStatus = None
        LastRunError = None
        ConsecutiveFailures = 0
        Tags = Map.empty
        LastRunWarning = None
    }

    let refused (label: string) (answered: Choice<Result<unit, JobStoreError>, exn>) =
        match answered with
        | Choice1Of2(Error _) -> ()
        | Choice1Of2(Ok()) -> failtestf "%s: a write the backend refused must not answer Ok" label
        | Choice2Of2 ex -> failtestf "%s: a refused write is data, not an exception: %s" label ex.Message

    testList $"{name} — IJobStore contract, failing backend" [
        testCaseAsync "Save answers a JobStoreError, and the job does not exist afterwards"
        <| async {
            let store, scopeId = factory ()
            let job = definition scopeId
            let! saved = Async.Catch(store.Save job)
            refused "Save" saved
            let! read = store.Get(scopeId, job.JobId)
            Expect.isNone read "an Error persisted nothing"
        }

        testCaseAsync "Update answers a JobStoreError"
        <| async {
            let store, scopeId = factory ()
            let! updated = Async.Catch(store.Update(definition scopeId))
            refused "Update" updated
        }

        testCaseAsync "RecordRun answers a JobStoreError, and no run is read back"
        <| async {
            let store, scopeId = factory ()
            let job = definition scopeId

            let run: JobRun = {
                RunId = Guid.NewGuid()
                JobId = job.JobId
                ScopeId = scopeId
                Attempt = 1
                StartedAt = DateTime.UtcNow
                CompletedAt = None
                Status = Running
                Error = None
                DurationMs = None
                ExternalHandle = None
                Warning = None
            }

            let! recorded = Async.Catch(store.RecordRun run)
            refused "RecordRun" recorded
            let! runs = store.GetRecentRuns(scopeId, job.JobId, 10)
            Expect.isEmpty runs "an Error persisted nothing"
        }
    ]