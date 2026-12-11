module ToolUp.Platform.Tests.Contracts.IJobSchedulerContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── IJobScheduler contract pack ──────────────────────────────────
//
// Parametrised tests for any `IJobScheduler` implementation. Each test
// asks the factory for a fresh `(scheduler, scopeA, scopeB)` triple
// and a `registerHandler` callback so tests can pre-register the
// handler names they Schedule against. Scopes are GUID-suffixed so
// concurrent runs against a shared substrate (filesystem, future
// distributed companion) cannot interfere.
//
// Coverage targets the interface contract — Schedule validation
// chain, idempotency, status transitions, manual trigger, scope
// isolation. Dispatch-loop behaviour (cron tick → handler execution
// → retry / dead-letter) is exercised separately in the in-process
// binding's smoke tests where the BackgroundService can be driven
// against a fast clock — that's not a portable contract concern.

// The two registration-side assertions (`JobRetryPolicy`, `ShardKey`) wait
// for a second implementation to disagree, and have one.
// The rule-4 RESTART arm lives in `restartTests` below rather than here,
// because it is the one portability rule that cannot be asked of a single
// live object: statelessness between invocations only means something
// across an invocation boundary the handler did not survive.

/// What `restartTests` needs that the plain `factory` cannot give it: a
/// scheduler that can be shut down and a second one opened over the same
/// durable store, which is how a pack simulates a process restart.
///
/// `Open` must return an instance ready to DISPATCH — an implementation
/// whose dispatch needs its `IHostedService` started starts it here, and
/// `Close` is where it stops it again. An implementation with no separate
/// start does nothing in either.
type RestartableScheduler = {
    /// Open a scheduler, ready to dispatch, over this binding's durable
    /// store. Called more than once; every call must reach the same
    /// persisted definitions and run history.
    Open: unit -> IJobScheduler
    /// Shut one down. This is the simulated process death: after it the
    /// instance is not used again.
    Close: IJobScheduler -> unit
    /// A scope id unique to this binding.
    ScopeId: string
}

let tests (name: string) (factory: unit -> IJobScheduler * string * string) =

    let mkRegistration scopeId handler trigger : JobRegistration = {
        ScopeId = scopeId
        Handler = handler
        Payload = """{}"""
        Trigger = trigger
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        CreatedBy = "alice"
        Tags = Map.empty
    }

    /// A no-op handler the tests register so `Schedule` validation
    /// passes the "handler is registered" gate. The scheduler's
    /// dispatch loop is not exercised here — these tests only call
    /// the IJobScheduler interface methods directly.
    let nullHandler =
        { new IJobHandler with
            member _.Execute(_) = async { return JobResult.Success }
        }

    /// The job id a `Schedule` named, created or coalesced.
    let jobIdOrFail label result =
        match result with
        | Ok outcome -> ScheduleOutcome.jobId outcome
        | Error err -> failtestf "%s: expected Ok, got %A" label err

    testList $"{name} — IJobScheduler contract" [

        // ─── Schedule validation chain ────────────────────────

        testCaseAsync "Schedule rejects InvalidCron"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = mkRegistration scopeA "h" (CronTrigger "not a cron expression")

            match! scheduler.Schedule registration with
            | Error(InvalidCron(expr, _)) -> Expect.equal expr "not a cron expression" "round-trips the bad expression"
            | other -> failtestf "Expected InvalidCron, got %A" other
        }

        testCaseAsync "Schedule rejects HandlerNotRegistered"
        <| async {
            let scheduler, scopeA, _ = factory ()
            // Note: handler never registered

            let registration = mkRegistration scopeA "missing-handler" (CronTrigger "* * * * *")

            match! scheduler.Schedule registration with
            | Error(HandlerNotRegistered name) -> Expect.equal name "missing-handler" "names the missing handler"
            | other -> failtestf "Expected HandlerNotRegistered, got %A" other
        }

        testCaseAsync "Schedule rejects PrecisionUnsupported(Second)"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = {
                mkRegistration scopeA "h" (CronTrigger "* * * * *") with
                    Precision = Second
            }

            match! scheduler.Schedule registration with
            | Error(PrecisionUnsupported(supplied, _)) ->
                Expect.equal supplied Second "echoes the unsupported precision"
            | other -> failtestf "Expected PrecisionUnsupported, got %A" other
        }

        testCaseAsync "Schedule succeeds with valid CronTrigger + registered handler + Minute precision"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = mkRegistration scopeA "h" (CronTrigger "0 9 * * *")

            let jobId =
                jobIdOrFail "Schedule" (scheduler.Schedule registration |> Async.RunSynchronously)

            Expect.notEqual jobId Guid.Empty "non-empty JobId returned"
        }

        testCaseAsync "Schedule succeeds with Manual trigger (no cron parsing required)"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = mkRegistration scopeA "h" Manual

            let _ =
                jobIdOrFail "Schedule (Manual)" (scheduler.Schedule registration |> Async.RunSynchronously)

            ()
        }

        // ─── Idempotency ──────────────────────────────────────

        testCaseAsync
            "Idempotency: re-Schedule same key inside TTL is Coalesced onto the existing job and creates nothing"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = {
                mkRegistration scopeA "h" Manual with
                    Idempotency =
                        Some {
                            Key = "daily-rollup"
                            TtlSeconds = 3600
                        }
            }

            let! first = scheduler.Schedule registration
            let! second = scheduler.Schedule registration

            match first, second with
            | Ok(Scheduled firstId), Ok(Coalesced secondId) ->
                Expect.equal secondId firstId "the second Schedule names the job the first created"
            | other -> failtestf "expected Scheduled then Coalesced, got %A" other

            let! jobs = scheduler.ListJobs scopeA
            Expect.hasLength jobs 1 "the coalesced Schedule created no second job"
        }

        testCaseAsync "Schedule without an idempotency key is Scheduled"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            match! scheduler.Schedule(mkRegistration scopeA "h" Manual) with
            | Ok(Scheduled _) -> ()
            | other -> failtestf "expected Scheduled, got %A" other
        }

        testCaseAsync "Idempotency: different key gets a fresh JobId"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let r1 = {
                mkRegistration scopeA "h" Manual with
                    Idempotency = Some { Key = "k1"; TtlSeconds = 3600 }
            }

            let r2 = {
                r1 with
                    Idempotency = Some { Key = "k2"; TtlSeconds = 3600 }
            }

            let id1 =
                jobIdOrFail "Schedule k1" (scheduler.Schedule r1 |> Async.RunSynchronously)

            let id2 =
                jobIdOrFail "Schedule k2" (scheduler.Schedule r2 |> Async.RunSynchronously)

            Expect.notEqual id1 id2 "different keys → different JobIds"
        }

        testCaseAsync "Idempotency: scope-bounded — same key in different scopes are independent"
        <| async {
            let scheduler, scopeA, scopeB = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration = {
                mkRegistration scopeA "h" Manual with
                    Idempotency =
                        Some {
                            Key = "shared-key"
                            TtlSeconds = 3600
                        }
            }

            let aId =
                jobIdOrFail "Schedule A" (scheduler.Schedule registration |> Async.RunSynchronously)

            let bId =
                jobIdOrFail
                    "Schedule B"
                    (scheduler.Schedule { registration with ScopeId = scopeB }
                     |> Async.RunSynchronously)

            Expect.notEqual aId bId "same key in different scopes → different JobIds"
        }

        // ─── Status transitions ───────────────────────────────

        testCaseAsync "Cancel sets Status = Cancelled"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)
            let r = mkRegistration scopeA "h" Manual
            let jobId = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)

            do! JobTransition.orRaise <| scheduler.Cancel(scopeA, jobId)

            match! scheduler.Get(scopeA, jobId) with
            | Some j -> Expect.equal j.Status Cancelled "status flipped to Cancelled"
            | None -> failtest "expected job to exist after Cancel"
        }

        testCaseAsync "Cancel is idempotent — second call is a no-op"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)
            let r = mkRegistration scopeA "h" Manual
            let jobId = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)

            do! JobTransition.orRaise <| scheduler.Cancel(scopeA, jobId)
            do! JobTransition.orRaise <| scheduler.Cancel(scopeA, jobId) // second call must not throw
        }

        testCaseAsync "Disable then Enable restores Active"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)
            let r = mkRegistration scopeA "h" (CronTrigger "0 9 * * *")
            let jobId = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)

            do! JobTransition.orRaise <| scheduler.Disable(scopeA, jobId)

            match! scheduler.Get(scopeA, jobId) with
            | Some j -> Expect.equal j.Status Disabled "Disable sets Disabled"
            | None -> failtest "expected job to exist after Disable"

            do! JobTransition.orRaise <| scheduler.Enable(scopeA, jobId)

            match! scheduler.Get(scopeA, jobId) with
            | Some j ->
                Expect.equal j.Status Active "Enable restores Active"
                Expect.isSome j.NextRunAt "Enable recomputes NextRunAt for cron triggers"
            | None -> failtest "expected job to exist after Enable"
        }

        // ─── TriggerOnce ─────────────────────────────────────

        testCaseAsync "TriggerOnce on unknown job returns Error"
        <| async {
            let scheduler, scopeA, _ = factory ()

            match! scheduler.TriggerOnce(scopeA, Guid.NewGuid(), UserId "alice") with
            | Error _ -> ()
            | Ok _ -> failtest "expected Error for unknown JobId"
        }

        testCaseAsync "TriggerOnce on cancelled job returns Error"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)
            let r = mkRegistration scopeA "h" Manual
            let jobId = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)
            do! JobTransition.orRaise <| scheduler.Cancel(scopeA, jobId)

            match! scheduler.TriggerOnce(scopeA, jobId, UserId "alice") with
            | Error TriggerError.JobCancelled -> ()
            | other -> failtestf "expected Error JobCancelled when triggering a cancelled job, got %A" other
        }

        // `Disable` stops dispatch, and a manual
        // fire is a dispatch. The in-process scheduler used to answer
        // `Ok()` and then skip the run silently; Quartz used to RUN it.
        testCaseAsync "TriggerOnce on disabled job returns Error and writes no run row"
        <| async {
            let scheduler, scopeA, _ = factory ()
            let executed = ref 0

            scheduler.RegisterHandler(
                "h",
                { new IJobHandler with
                    member _.Execute(_) = async {
                        Threading.Interlocked.Increment(&executed.contents) |> ignore
                        return JobResult.Success
                    }
                }
            )

            let r = mkRegistration scopeA "h" Manual
            let jobId = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)
            do! JobTransition.orRaise <| scheduler.Disable(scopeA, jobId)

            match! scheduler.TriggerOnce(scopeA, jobId, UserId "alice") with
            | Error TriggerError.JobDisabled -> ()
            | other -> failtestf "expected Error JobDisabled when triggering a disabled job, got %A" other

            // A would-be dispatch is asynchronous on both schedulers; give
            // it time to land before asserting it did not.
            do! Async.Sleep 500

            let! runs = scheduler.GetRecentRuns(scopeA, jobId, 10)
            Expect.isEmpty runs "a refused manual fire writes no run row"
            Expect.equal executed.Value 0 "and runs no handler"
        }

        // A stopping scheduler starts nothing, and says so: answering `Ok`
        // would report a run that never happens.
        testCaseAsync "TriggerOnce while the scheduler is stopping returns SchedulerStopping and writes no run row"
        <| async {
            let scheduler, scopeA, _ = factory ()
            let executed = ref 0

            scheduler.RegisterHandler(
                "h",
                { new IJobHandler with
                    member _.Execute(_) = async {
                        Threading.Interlocked.Increment(&executed.contents) |> ignore
                        return JobResult.Success
                    }
                }
            )

            let jobId =
                jobIdOrFail "Schedule" (scheduler.Schedule(mkRegistration scopeA "h" Manual) |> Async.RunSynchronously)

            match box scheduler with
            | :? Microsoft.Extensions.Hosting.IHostedService as hosted ->
                do! hosted.StopAsync Threading.CancellationToken.None |> Async.AwaitTask

                match! scheduler.TriggerOnce(scopeA, jobId, UserId "alice") with
                | Error TriggerError.SchedulerStopping -> ()
                | other ->
                    failtestf "expected Error SchedulerStopping after the host stopped the scheduler, got %A" other

                do! Async.Sleep 500
                let! runs = scheduler.GetRecentRuns(scopeA, jobId, 10)
                Expect.isEmpty runs "a refused manual fire writes no run row"
                Expect.equal executed.Value 0 "and runs no handler"
            | _ -> skiptest "this scheduler is not a hosted service, so the pack cannot stop it"
        }

        testCaseAsync "TriggerOnce on an unknown job returns JobNotFound"
        <| async {
            let scheduler, scopeA, _ = factory ()
            let unknown = Guid.NewGuid()

            match! scheduler.TriggerOnce(scopeA, unknown, UserId "alice") with
            | Error(TriggerError.JobNotFound(scope, jobId)) ->
                Expect.equal (scope, jobId) (scopeA, unknown) "the refusal names the scope and the job"
            | other -> failtestf "expected Error JobNotFound, got %A" other
        }

        // ─── Read paths ──────────────────────────────────────

        testCaseAsync "Get of unknown job returns None"
        <| async {
            let scheduler, scopeA, _ = factory ()

            match! scheduler.Get(scopeA, Guid.NewGuid()) with
            | None -> ()
            | Some _ -> failtest "expected None for unknown JobId"
        }

        testCaseAsync "ListJobs returns every Schedule call's job"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            let r1 = mkRegistration scopeA "h" Manual
            let id1 = jobIdOrFail "Schedule 1" (scheduler.Schedule r1 |> Async.RunSynchronously)
            let id2 = jobIdOrFail "Schedule 2" (scheduler.Schedule r1 |> Async.RunSynchronously)

            let! jobs = scheduler.ListJobs scopeA
            let ids = jobs |> List.map _.JobId |> Set.ofList
            Expect.isTrue (ids.Contains id1) "first job listed"
            Expect.isTrue (ids.Contains id2) "second job listed"
        }

        testCaseAsync "ListJobs is scope-isolated"
        <| async {
            let scheduler, scopeA, scopeB = factory ()
            scheduler.RegisterHandler("h", nullHandler)
            let r = mkRegistration scopeA "h" Manual
            let _ = jobIdOrFail "Schedule" (scheduler.Schedule r |> Async.RunSynchronously)

            let! bJobs = scheduler.ListJobs scopeB
            Expect.isEmpty bJobs "scope B sees no scope A jobs"
        }

        // ─── the registration-side assertions ──────────────────────
        //
        // `mkRegistration` above writes `JobRetryPolicy.defaults` and
        // `ShardKey = None` and asserts nothing about either; these do,
        // against every implementation the pack binds.
        // Both fields are ones the SCHEDULER never reads on the paths
        // this pack exercises, which is exactly why an implementation
        // can drop them and pass everything above.

        testCaseAsync "Phase 9c.F — rule 3: the retry policy a caller registers is the one the scheduler reports"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            // Every field differs from `JobRetryPolicy.defaults`
            // (3 / 30s / 30min / None), so an implementation that
            // reconstructed the policy from defaults fails on all four
            // rather than passing by coincidence.
            let policy: JobRetryPolicy = {
                MaxAttempts = 7
                InitialBackoff = TimeSpan.FromSeconds 45.0
                MaxBackoff = TimeSpan.FromMinutes 17.0
                DeadLetterDestination = Some "dead-letters/contract-pack"
            }

            let registration = {
                mkRegistration scopeA "h" (CronTrigger "0 9 * * *") with
                    RetryPolicy = policy
            }

            let jobId =
                jobIdOrFail "Schedule" (scheduler.Schedule registration |> Async.RunSynchronously)

            match! scheduler.Get(scopeA, jobId) with
            | Some job ->
                Expect.equal job.RetryPolicy.MaxAttempts policy.MaxAttempts "MaxAttempts"
                Expect.equal job.RetryPolicy.InitialBackoff policy.InitialBackoff "InitialBackoff"
                Expect.equal job.RetryPolicy.MaxBackoff policy.MaxBackoff "MaxBackoff"

                Expect.equal
                    job.RetryPolicy.DeadLetterDestination
                    policy.DeadLetterDestination
                    "DeadLetterDestination — the field a companion maps onto its own dead-letter target"
            | None -> failtest "expected the scheduled job"

            // Rule 3 is about retry expressed as DATA, so the record has
            // to survive the read path an admin UI uses too, not only
            // the single-job lookup.
            let! listed = scheduler.ListJobs scopeA

            match listed |> List.tryFind (fun j -> j.JobId = jobId) with
            | Some job -> Expect.equal job.RetryPolicy policy "ListJobs agrees with Get"
            | None -> failtest "expected the scheduled job in ListJobs"
        }

        testCaseAsync "Phase 9c.F — rule 5: ShardKey survives registration, and two jobs sharing one still share it"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("h", nullHandler)

            // What rule 5 makes assertable HERE is the affinity INPUT,
            // not the routing outcome. Neither shipped implementation
            // shards — both run every job in one process — so "two
            // registrations with the same key run on the same worker
            // identity" is a claim about a node topology there is
            // nothing to observe, and no SDK interface exposes a worker
            // identity to observe it with. What a sharded implementation
            // WOULD partition on is the key arriving intact, by value
            // (rule 1), from the caller's registration through to every
            // read path — which an implementation can lose, and which is
            // therefore what is pinned.
            let shared = "tenant-ledger"

            let keyed key = {
                mkRegistration scopeA "h" Manual with
                    ShardKey = key
            }

            let aId =
                jobIdOrFail "Schedule A" (scheduler.Schedule(keyed (Some shared)) |> Async.RunSynchronously)

            let bId =
                jobIdOrFail "Schedule B" (scheduler.Schedule(keyed (Some shared)) |> Async.RunSynchronously)

            let otherId =
                jobIdOrFail
                    "Schedule other"
                    (scheduler.Schedule(keyed (Some "tenant-reports")) |> Async.RunSynchronously)

            let unkeyedId =
                jobIdOrFail "Schedule unkeyed" (scheduler.Schedule(keyed None) |> Async.RunSynchronously)

            let! listed = scheduler.ListJobs scopeA

            let keyOf jobId =
                match listed |> List.tryFind (fun j -> j.JobId = jobId) with
                | Some job -> job.ShardKey
                | None -> failtestf "job %A missing from ListJobs" jobId

            Expect.equal (keyOf aId) (Some shared) "the key the caller registered arrives verbatim"
            Expect.equal (keyOf bId) (keyOf aId) "two registrations under one key still share it"
            Expect.equal (keyOf otherId) (Some "tenant-reports") "a different key stays different"
            Expect.isNone (keyOf unkeyedId) "no key means no key — not the empty string, not a default"

            match! scheduler.Get(scopeA, aId) with
            | Some job -> Expect.equal job.ShardKey (Some shared) "Get agrees with ListJobs"
            | None -> failtest "expected the scheduled job"
        }

        // ─── one kind of job under one key ─────────────────────────

        testCaseAsync "ListJobsUnderKey lists the handler's jobs under the key, every state, oldest first"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("restock", nullHandler)

            let keyed key = {
                mkRegistration scopeA "restock" Manual with
                    ShardKey = Some key
            }

            let! first = scheduler.Schedule(keyed "sku-1")
            let first = jobIdOrFail "Schedule first" first
            let! second = scheduler.Schedule(keyed "sku-1")
            let second = jobIdOrFail "Schedule second" second

            match! scheduler.Cancel(scopeA, first) with
            | Ok() -> ()
            | Error refusal -> failtestf "cancel: %A" refusal

            let! listed = scheduler.ListJobsUnderKey(scopeA, "restock", "sku-1")
            Expect.equal (listed |> List.map _.JobId |> Set.ofList) (set [ first; second ]) "both jobs under the key"

            Expect.equal
                (listed |> List.map _.CreatedAt)
                (listed |> List.map _.CreatedAt |> List.sort)
                "in CreatedAt ascending order"

            Expect.equal
                (listed |> List.find (fun job -> job.JobId = first)).Status
                JobStatus.Cancelled
                "a cancelled job is still listed, as ListJobs lists it"
        }

        testCaseAsync "ListJobsUnderKey answers none for a key no job of the handler is under"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("restock", nullHandler)
            scheduler.RegisterHandler("reprice", nullHandler)

            let! unkeyed = scheduler.Schedule(mkRegistration scopeA "restock" Manual)
            jobIdOrFail "Schedule unkeyed" unkeyed |> ignore

            let! otherKind =
                scheduler.Schedule {
                    mkRegistration scopeA "reprice" Manual with
                        ShardKey = Some "sku-1"
                }

            jobIdOrFail "Schedule another handler" otherKind |> ignore

            let! listed = scheduler.ListJobsUnderKey(scopeA, "restock", "sku-1")
            Expect.isEmpty listed "no restock job is under sku-1: an unkeyed one, and another handler's, are not"
        }

        testCaseAsync "ListJobsUnderKey does not list a job of the same handler under another key"
        <| async {
            let scheduler, scopeA, _ = factory ()
            scheduler.RegisterHandler("restock", nullHandler)

            let keyed key = {
                mkRegistration scopeA "restock" Manual with
                    ShardKey = Some key
            }

            let! mine = scheduler.Schedule(keyed "sku-1")
            let mine = jobIdOrFail "Schedule sku-1" mine
            let! other = scheduler.Schedule(keyed "sku-10")
            jobIdOrFail "Schedule sku-10" other |> ignore

            let! listed = scheduler.ListJobsUnderKey(scopeA, "restock", "sku-1")
            Expect.equal (listed |> List.map _.JobId) [ mine ] "only the job under sku-1"
        }

        testCaseAsync "ListJobsUnderKey is scope-isolated"
        <| async {
            let scheduler, scopeA, scopeB = factory ()
            scheduler.RegisterHandler("restock", nullHandler)

            let! scheduled =
                scheduler.Schedule {
                    mkRegistration scopeA "restock" Manual with
                        ShardKey = Some "sku-1"
                }

            jobIdOrFail "Schedule" scheduled |> ignore

            let! listed = scheduler.ListJobsUnderKey(scopeB, "restock", "sku-1")
            Expect.isEmpty listed "scope B sees no scope A job under the key"
        }
    ]

/// The rule-4 arm: handlers are stateless between invocations, asserted
/// across the boundary that makes the rule mean anything — a restart.
///
/// Separate from `tests` because it needs a `RestartableScheduler`
/// rather than a single instance, and because it is the one part of
/// this pack that DISPATCHES: rule 4 is about what a handler receives
/// when it runs, so a pack that never runs one cannot speak to it.
///
/// Every wait below is on the production path's own observable state
/// (the recorded context, the run row), never on a wall-clock guess. The
/// timeout is a failure path a green run never spends, which is why it
/// is generous.
let restartTests (name: string) (factory: unit -> RestartableScheduler) =

    /// A handler that keeps every context it was given — one instance
    /// per simulated process, so "did the SECOND process's handler see
    /// the first one's state" is a question about two different objects.
    let recorder () =
        let seen = System.Collections.Concurrent.ConcurrentQueue<JobContext>()

        let handler =
            { new IJobHandler with
                member _.Execute ctx = async {
                    seen.Enqueue ctx
                    return JobResult.Success
                }
            }

        seen, handler

    let waitFor (timeoutMs: int) (predicate: unit -> bool) : bool =
        let deadline = DateTime.UtcNow.AddMilliseconds(float timeoutMs)
        let mutable ok = predicate ()

        while not ok && DateTime.UtcNow < deadline do
            System.Threading.Thread.Sleep 25
            ok <- predicate ()

        ok

    testList $"{name} — IJobScheduler restart statelessness (Phase 9c.F)" [

        testCaseAsync "rule 4: a fresh scheduler over the same store runs the job again, carrying nothing across"
        <| async {
            let binding = factory ()
            let scope = binding.ScopeId
            let payload = """{"tenant":"acme","window":"nightly"}"""

            let firstSeen, firstHandler = recorder ()
            let first = binding.Open()
            first.RegisterHandler("restartable", firstHandler)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "restartable"
                Payload = payload
                Trigger = Manual
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "alice"
                Tags = Map.empty
            }

            let jobId =
                match first.Schedule registration |> Async.RunSynchronously with
                | Ok outcome -> ScheduleOutcome.jobId outcome
                | Error e -> failtestf "Schedule: %A" e

            match! first.TriggerOnce(scope, jobId, UserId "alice") with
            | Ok() -> ()
            | Error e -> failtestf "TriggerOnce (before restart): %A" e

            Expect.isTrue (waitFor 30_000 (fun () -> not firstSeen.IsEmpty)) "the handler ran before the restart"

            let succeededRuns (scheduler: IJobScheduler) () =
                scheduler.GetRecentRuns(scope, jobId, 10)
                |> Async.RunSynchronously
                |> List.filter (fun run -> run.Status = Succeeded)
                |> List.length

            Expect.isTrue
                (waitFor 30_000 (fun () -> succeededRuns first () >= 1))
                "and the first run reached a terminal row"

            // A run writes its row first and folds its outcome into the
            // definition second. The run is over only once both have landed;
            // a restart between the two is a different question from this one.
            let lastFolded = ref None

            let folded () =
                lastFolded.Value <- first.Get(scope, jobId) |> Async.RunSynchronously |> Option.bind _.LastRunStatus

                lastFolded.Value = Some Succeeded

            Expect.isTrue
                (waitFor 30_000 folded)
                $"and its outcome folded into the definition (the definition's last run status read %A{lastFolded.Value})"

            // ─── the simulated process death ─────────────────────
            binding.Close first

            let secondSeen, secondHandler = recorder ()
            let second = binding.Open()

            // A DIFFERENT handler object, registered under the same
            // name. Anything the first one accumulated is unreachable
            // from here by construction — which is the point: if the
            // scheduler needed it, this is where it would fail.
            second.RegisterHandler("restartable", secondHandler)

            match! second.Get(scope, jobId) with
            | Some job ->
                Expect.equal job.Payload payload "the definition, and its payload, outlived the first process"
                Expect.equal job.LastRunStatus (Some Succeeded) "and so did the first run's outcome"
            | None -> failtest "the definition did not survive the restart"

            match! second.TriggerOnce(scope, jobId, UserId "bob") with
            | Ok() -> ()
            | Error e -> failtestf "TriggerOnce (after restart): %A" e

            Expect.isTrue
                (waitFor 30_000 (fun () -> not secondSeen.IsEmpty))
                "the job ran once more under the fresh scheduler"

            Expect.equal
                firstSeen.Count
                1
                "and the pre-restart handler instance was never consulted again — no live handle survived"

            let ctx = secondSeen |> Seq.head

            Expect.equal ctx.ScopeId scope "the context carried the scope"

            Expect.equal
                ctx.Payload
                payload
                "the payload arrived on the parameter list, re-read from the store rather than remembered"

            Expect.equal
                ctx.Attempt
                1
                "the attempt counter is the new dispatch's own — no attempt state was carried across the restart"

            match ctx.TriggerSource with
            | ScheduledManually user ->
                Expect.equal user (UserId "bob") "the trigger source is this dispatch's, not the previous one's"
            | other -> failtestf "expected ScheduledManually, got %A" other

            Expect.isTrue
                (waitFor 30_000 (fun () -> succeededRuns second () >= 2))
                "two runs in the history — the STORE is what carried state across the restart, not the handler"

            binding.Close second
        }
    ]

/// The carried mint. What scope does a job's handler
/// receive on `JobContext.Scope`, and through which store members does a
/// job that reads the fact base read it?
///
/// Every binding RE-MINTS: a job scheduled with a
/// resolver-minted scope runs under that same scope, on every dispatch and
/// across a persistence round-trip, because the typed `Schedule` persists a
/// token the platform's `ScopeCarrier` issued and the dispatch asks the
/// platform to redeem it. A binding's `Open` must therefore bind the
/// carrier the deployment would (`IScopeCarrierBinding`) over key material
/// that survives its `Close`, as a deployment's key ring does. What NO
/// binding may do is widen: a string-scheduled job — and one whose
/// registration tried to claim a scope through the reserved tags, including
/// a genuine token lifted from another job — runs anonymous, with its string
/// `ScopeId` untouched (GP 11).
///
/// Dispatches, so it takes a `RestartableScheduler` like `restartTests`.
let carriedScopeTests (name: string) (factory: unit -> RestartableScheduler) =

    let recorder () =
        let seen = System.Collections.Concurrent.ConcurrentQueue<JobContext>()

        let handler =
            { new IJobHandler with
                member _.Execute ctx = async {
                    seen.Enqueue ctx
                    return JobResult.Success
                }
            }

        seen, handler

    let waitFor (timeoutMs: int) (predicate: unit -> bool) : bool =
        let deadline = DateTime.UtcNow.AddMilliseconds(float timeoutMs)
        let mutable ok = predicate ()

        while not ok && DateTime.UtcNow < deadline do
            System.Threading.Thread.Sleep 25
            ok <- predicate ()

        ok

    let storageFor (scopeId: string) : StorageScope = {
        ScopeId = scopeId
        Container = "team-container-" + scopeId
        Persist = true
    }

    // The test pack sits inside the platform's trust boundary
    // (`InternalsVisibleTo`), so it stands in for the scope-resolution
    // middleware, as the other packs inside that boundary do.
    let mint (scopeId: string) : ResolvedScope =
        StorageScopeResolver.ScopeResolution.ofStorageScope (storageFor scopeId)

    let registrationFor (scopeId: string) (handler: string) : JobRegistration = {
        ScopeId = scopeId
        Handler = handler
        Payload = "{}"
        Trigger = Manual
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        CreatedBy = "alice"
        Tags = Map.empty
    }

    let scheduled label (result: Result<ScheduleOutcome, ScheduleError>) : JobId =
        match result with
        | Ok outcome -> ScheduleOutcome.jobId outcome
        | Error e -> failtestf "%s: %A" label e

    let fire (scheduler: IJobScheduler) (scopeId: string) (jobId: JobId) = async {
        match! scheduler.TriggerOnce(scopeId, jobId, UserId "alice") with
        | Ok() -> ()
        | Error e -> failtestf "TriggerOnce: %A" e
    }

    testList $"{name} — the carried scope mint (Phases 818 and 935)" [

        testCaseAsync
            "a job scheduled under a resolved scope executes under the same scope across a persistence round-trip"
        <| async {
            let binding = factory ()
            let scope = mint binding.ScopeId

            let firstSeen, firstHandler = recorder ()
            let first = binding.Open()
            first.RegisterHandler("carried", firstHandler)

            // The registration names a DIFFERENT scope id: the typed
            // overload registers under the scope it was handed, never under
            // a string the caller also supplied.
            let jobId =
                first.Schedule(scope, registrationFor (binding.ScopeId + "-not-this-one") "carried")
                |> Async.RunSynchronously
                |> scheduled "typed Schedule"

            match! first.Get(binding.ScopeId, jobId) with
            | Some job -> Expect.equal job.ScopeId binding.ScopeId "registered under the resolved scope's id"
            | None -> failtest "the typed Schedule did not register under scope.ScopeId"

            do! fire first binding.ScopeId jobId
            Expect.isTrue (waitFor 30_000 (fun () -> not firstSeen.IsEmpty)) "the handler ran"

            let expectScope (ctx: JobContext) (when': string) =
                Expect.equal ctx.ScopeId binding.ScopeId (sprintf "%s: the string field is the job's scope id" when')

                Expect.equal
                    ctx.Scope
                    scope
                    (sprintf "%s: the handler runs under the scope the request resolved to" when')

                Expect.equal
                    ctx.Scope.Storage
                    (Some(storageFor binding.ScopeId))
                    (sprintf "%s: the resolver's whole StorageScope, container and persistence included" when')

            expectScope (Seq.head firstSeen) "first dispatch"

            // The provenance is persisted with the definition, not held by
            // the instance that scheduled it.
            binding.Close first

            let secondSeen, secondHandler = recorder ()
            let second = binding.Open()
            second.RegisterHandler("carried", secondHandler)

            do! fire second binding.ScopeId jobId
            Expect.isTrue (waitFor 30_000 (fun () -> not secondSeen.IsEmpty)) "the handler ran after the restart"
            expectScope (Seq.head secondSeen) "after a restart"

            binding.Close second
        }

        testCaseAsync
            "a string-scheduled job runs under the anonymous scope, its ScopeId unchanged — even when its tags claim a provenance"
        <| async {
            let binding = factory ()
            let seen, handler = recorder ()
            let scheduler = binding.Open()
            scheduler.RegisterHandler("carried", handler)

            let plain =
                scheduler.Schedule(registrationFor binding.ScopeId "carried")
                |> Async.RunSynchronously
                |> scheduled "string Schedule"

            // A genuine token, issued for another job in the same scope
            // (never fired: only its token is used).
            let typed =
                scheduler.Schedule(
                    StorageScopeResolver.ScopeResolution.ofStorageScope (storageFor binding.ScopeId),
                    registrationFor binding.ScopeId "carried"
                )
                |> Async.RunSynchronously
                |> scheduled "typed Schedule"

            let lifted =
                match scheduler.Get(binding.ScopeId, typed) |> Async.RunSynchronously with
                | Some job -> Map.tryFind ("_platform.scope." + "token") job.Tags
                | None -> None

            Expect.isSome lifted "the typed Schedule persisted a token with the job"

            // A registration that arrives over the wire is only a string
            // Schedule; it must not be able to talk its way to a resolved
            // scope by writing the tags the typed overload writes.
            let forged = {
                registrationFor binding.ScopeId "carried" with
                    Tags =
                        Map.ofList [
                            "_platform.scope." + "provenance", "resolver"
                            "_platform.scope." + "container", "team-container-" + binding.ScopeId
                            "_platform.scope." + "persist", "true"
                            "_platform.scope." + "token", lifted.Value
                            "origin", "caller"
                        ]
            }

            let claimed =
                scheduler.Schedule forged
                |> Async.RunSynchronously
                |> scheduled "forged string Schedule"

            do! fire scheduler binding.ScopeId plain
            do! fire scheduler binding.ScopeId claimed
            Expect.isTrue (waitFor 30_000 (fun () -> seen.Count >= 2)) "both jobs ran"

            for ctx in seen do
                Expect.equal ctx.ScopeId binding.ScopeId "the string field is exactly what the registration named"
                Expect.isTrue ctx.Scope.IsAnonymous "the typed field is the anonymous scope — never a widening"

            match! scheduler.Get(binding.ScopeId, claimed) with
            | Some job ->
                Expect.equal (Map.tryFind "origin" job.Tags) (Some "caller") "the caller's own tags survive"

                Expect.isFalse
                    (job.Tags
                     |> Map.exists (fun key _ -> key.StartsWith("_platform.scope.", StringComparison.Ordinal)))
                    "and every reserved key is stripped, the lifted token included"
            | None -> failtest "expected the forged-tag job"

            binding.Close scheduler
        }

        testCaseAsync "a fact recomputed by a job scheduled under a resolved scope is read and written through it"
        <| async {
            let binding = factory ()
            let scope = mint binding.ScopeId

            use scratch = TempDir.create "carried-scope-facts"
            let root = scratch.Path

            let blobs =
                LocalFileStorage.LocalFileStorage(root) :> ToolUp.Platform.BlobStorage.IBlobStorage

            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let inner = ToolUp.Facts.BlobFactStore.create blobs events

            // Which overload each read / write arrived through.
            let calls = System.Collections.Concurrent.ConcurrentQueue<string>()

            let store =
                { new ToolUp.Facts.IFactStore with
                    member _.Assert(scope: ResolvedScope, draft) =
                        calls.Enqueue "Assert(typed)"
                        inner.Assert(scope, draft)

                    member _.AssertBatch(scope: ResolvedScope, drafts) = inner.AssertBatch(scope, drafts)

                    member _.Get(scope: ResolvedScope, factId: string) =
                        calls.Enqueue "Get(typed)"
                        inner.Get(scope, factId)

                    member _.Query(scope: ResolvedScope, query) = inner.Query(scope, query)

                    member _.QueryWithCompetition(scope: ResolvedScope, query) =
                        inner.QueryWithCompetition(scope, query)

                    member _.QuerySupersessionChain(scope: ResolvedScope, factId: string) =
                        inner.QuerySupersessionChain(scope, factId)

                    member _.QueryPopulation(scope: ResolvedScope, query) = inner.QueryPopulation(scope, query)
                }

            let draftWith (inputHash: string) : ToolUp.Facts.FactDraft = {
                Subject = {
                    Hierarchy = "brand"
                    Path = [ "acme" ]
                }
                Metric = Fuaran.Facts.MetricRef "revenue"
                Value = Fuaran.Facts.Scalar(Fuaran.Facts.DecimalText.ofDecimal 10m)
                Period = {
                    From = Fuaran.Facts.Instant.ofDateTime (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
                    To = Fuaran.Facts.Instant.ofDateTime (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
                    Label = Some "Q2-2026"
                }
                Method = Fuaran.Facts.Computed("rollup", "1", "p0")
                Evidence = {
                    ResultRef = None
                    InputHashes = [ inputHash ]
                    TriggerRef = None
                }
                Confidence = None
                Disclosure = Fuaran.Facts.Surfaceable
            }

            let original =
                match inner.Assert(scope, draftWith "v1") |> Async.RunSynchronously with
                | Ok fact -> fact
                | Error e -> failtestf "seed assert: %s" (ToolUp.Facts.FactStoreError.describe e)

            let recomputer =
                { new ToolUp.Facts.IFactRecomputer with
                    member _.Recompute(_, _) = async { return Ok(Some(draftWith "v2")) }
                }

            let logger =
                { new ILogger with
                    member _.Debug _ = ()
                    member _.Info _ = ()
                    member _.Warn _ = ()
                    member _.Error(_, _) = ()
                }

            let scheduler = binding.Open()

            scheduler.RegisterHandler(
                ToolUp.Facts.RecomputeJobHandler.HandlerName,
                ToolUp.Facts.RecomputeJobHandler.create store recomputer logger
            )

            let registration = {
                registrationFor binding.ScopeId ToolUp.Facts.RecomputeJobHandler.HandlerName with
                    Payload = ToolUp.Facts.RecomputeJobHandler.payloadFor original.FactId
            }

            let jobId =
                scheduler.Schedule(scope, registration)
                |> Async.RunSynchronously
                |> scheduled "typed recompute Schedule"

            do! fire scheduler binding.ScopeId jobId

            let succeeded () =
                scheduler.GetRecentRuns(binding.ScopeId, jobId, 10)
                |> Async.RunSynchronously
                |> List.exists (fun run -> run.Status = Succeeded)

            Expect.isTrue (waitFor 30_000 succeeded) "the recompute job succeeded"

            let seen = calls |> List.ofSeq

            Expect.equal
                seen
                [ "Get(typed)"; "Assert(typed)" ]
                "the fact was read and re-asserted through the ResolvedScope members, and nothing else"

            let! heads = inner.Query(scope, ToolUp.Facts.FactQuery.all) |> TestScope.ok

            Expect.isTrue
                (heads
                 |> List.exists (fun fact ->
                     fact.Evidence.InputHashes = [ "v2" ] && fact.Supersedes = Some original.FactId))
                "the recomputed value is the new head in the job's own scope"

            binding.Close scheduler
        }
    ]

/// A store decorator a failing-store arm composes over: once armed, it
/// refuses every write (`Save`, `Update`, `RecordRun`) with a
/// `JobStoreError`, and passes every read through.
type RefusingJobStore(inner: IJobStore) =
    let mutable armed = false

    /// Refuse every write from now on.
    member _.Arm() = armed <- true

    member private _.Refuse(scopeId: string, jobId: JobId, record: string) =
        async.Return(Error(JobStoreError.WriteFailed(scopeId, jobId, record, "refused by the contract")))

    interface IJobStore with
        member this.Save definition =
            if armed then
                this.Refuse(definition.ScopeId, definition.JobId, "definition")
            else
                inner.Save definition

        member this.Update definition =
            if armed then
                this.Refuse(definition.ScopeId, definition.JobId, "definition")
            else
                inner.Update definition

        member _.Get(scopeId, jobId) = inner.Get(scopeId, jobId)

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            inner.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.EventTriggeredJobs(scopeId, eventType) =
            inner.EventTriggeredJobs(scopeId, eventType)

        member _.ListJobs scopeId = inner.ListJobs scopeId

        member _.FindByIdempotencyKey(scopeId, key, ttlSeconds, now) =
            inner.FindByIdempotencyKey(scopeId, key, ttlSeconds, now)

        member this.RecordRun run =
            if armed then
                this.Refuse(run.ScopeId, run.JobId, $"run %O{run.RunId}")
            else
                inner.RecordRun run

        member _.GetRecentRuns(scopeId, jobId, count) =
            inner.GetRecentRuns(scopeId, jobId, count)

        member _.DueJobs(scopeId, now) = inner.DueJobs(scopeId, now)

        member _.AwaitingExternalRuns(scopeId, limit) =
            inner.AwaitingExternalRuns(scopeId, limit)

        member _.ListScopesWithJobs() = inner.ListScopesWithJobs()

/// The failing-store arm. `bind` composes the scheduler under
/// test over the store decorator the pack hands it (wrapping the binding's
/// own store), registers `handler` under that name, and answers a scope.
///
/// What it holds every implementation to: a `Cancel` / `Disable` / `Enable`
/// whose write the store refused answers `JobTransitionError.StoreFailed` —
/// never `Ok`, never an exception — and leaves the job as it was.
let failingStoreTests (name: string) (bind: (IJobStore -> IJobStore) -> string -> IJobScheduler * string) =
    let handler = "failing-store-contract"

    let registration scopeId : JobRegistration = {
        ScopeId = scopeId
        Handler = handler
        Payload = "{}"
        Trigger = CronTrigger "0 9 * * *"
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        CreatedBy = "alice"
        Tags = Map.empty
    }

    let storeFailed (label: string) (answered: Choice<Result<unit, JobTransitionError>, exn>) =
        match answered with
        | Choice1Of2(Error(JobTransitionError.StoreFailed _)) -> ()
        | Choice1Of2 other -> failtestf "%s: expected StoreFailed, got %A" label other
        | Choice2Of2 ex -> failtestf "%s: a refused write is data, not an exception: %s" label ex.Message

    testList $"{name} — IJobScheduler contract, failing store" [
        testCaseAsync "a transition the store refused answers StoreFailed and leaves the job as it was"
        <| async {
            let mutable refusing = None

            let decorate (store: IJobStore) =
                let r = RefusingJobStore store
                refusing <- Some r
                r :> IJobStore

            let scheduler, scopeId = bind decorate handler
            let! scheduled = scheduler.Schedule(registration scopeId)

            let jobId =
                match scheduled with
                | Ok outcome -> ScheduleOutcome.jobId outcome
                | Error e -> failtestf "Schedule failed before the store was armed: %A" e

            refusing.Value.Arm()

            let! disabled = Async.Catch(scheduler.Disable(scopeId, jobId))
            storeFailed "Disable" disabled
            let! cancelled = Async.Catch(scheduler.Cancel(scopeId, jobId))
            storeFailed "Cancel" cancelled

            let! job = scheduler.Get(scopeId, jobId)
            Expect.equal (job |> Option.map _.Status) (Some Active) "a refused transition changed nothing"
        }
    ]

/// What `handOffTests` binds: a scheduler composed with the pack's external
/// compute dispatcher and ready to dispatch, and how to run one of its
/// reconciliation passes on demand.
type HandOffBinding = {
    Scheduler: IJobScheduler
    /// A scope id unique to this binding.
    ScopeId: string
    /// Run one reconciliation pass, resolving at most this many runs per
    /// scope, and return when it is over.
    Reconcile: int -> Async<unit>
    /// Shut the scheduler down.
    Close: unit -> unit
}

/// An external compute backend the hand-off arms script: every `Submit`
/// accepts and mints a handle, and `Poll` answers what the test set for that
/// handle, `Pending` until it does.
type ScriptedExternalDispatcher() =
    let outcomes =
        System.Collections.Concurrent.ConcurrentDictionary<Guid, ExternalOutcome>()

    /// What the next `Poll` of this handle answers.
    member _.Resolve(handleId: Guid, outcome: ExternalOutcome) = outcomes[handleId] <- outcome

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = "scripted"

        member _.Submit(scopeId, _spec) = async {
            return
                Ok {
                    HandleId = Guid.NewGuid()
                    Backend = "scripted"
                    ScopeId = scopeId
                    NativeRef = Guid.NewGuid().ToString("N")
                    SubmittedAt = DateTime.UtcNow
                }
        }

        member _.Poll handle = async {
            match outcomes.TryGetValue handle.HandleId with
            | true, outcome -> return outcome
            | _ -> return ExternalOutcome.Pending
        }

        member _.Cancel _ = async { return () }

/// External compute hand-off, the same arms for every scheduler: a run a
/// handler hands off with `JobResult.HandedOff` reaches the status its
/// external work ends in, whichever scheduler drives the reconciliation, and
/// a pass resolves at most its per-scope cap and drops no run.
let handOffTests (name: string) (factory: IExternalComputeDispatcher -> HandOffBinding) =

    /// A handler that submits to the dispatcher and hands off, recording the
    /// attempt of every invocation.
    let handingOff (dispatcher: IExternalComputeDispatcher) =
        let attempts = System.Collections.Concurrent.ConcurrentQueue<int>()

        let handler =
            { new IJobHandler with
                member _.Execute ctx = async {
                    attempts.Enqueue ctx.Attempt

                    match! dispatcher.Submit(ctx.ScopeId, ExternalWorkSpec.create "contract-work" ctx.Payload) with
                    | Ok handle -> return HandedOff handle
                    | Error e -> return PermanentFailure e.Message
                }
            }

        attempts, handler

    let waitFor (timeoutMs: int) (predicate: unit -> bool) : bool =
        let deadline = DateTime.UtcNow.AddMilliseconds(float timeoutMs)
        let mutable ok = predicate ()

        while not ok && DateTime.UtcNow < deadline do
            System.Threading.Thread.Sleep 25
            ok <- predicate ()

        ok

    let schedule (binding: HandOffBinding) (maxAttempts: int) =
        let registration: JobRegistration = {
            ScopeId = binding.ScopeId
            Handler = "handing-off"
            Payload = """{"model":"forecast"}"""
            Trigger = Manual
            Idempotency = None
            RetryPolicy = {
                JobRetryPolicy.defaults with
                    MaxAttempts = maxAttempts
                    InitialBackoff = TimeSpan.Zero
                    MaxBackoff = TimeSpan.Zero
            }
            ShardKey = None
            Precision = Minute
            CreatedBy = "alice"
            Tags = Map.empty
        }

        match binding.Scheduler.Schedule registration |> Async.RunSynchronously with
        | Ok outcome -> ScheduleOutcome.jobId outcome
        | Error e -> failtestf "Schedule: %A" e

    let runs (binding: HandOffBinding) (jobId: JobId) =
        binding.Scheduler.GetRecentRuns(binding.ScopeId, jobId, 20)
        |> Async.RunSynchronously

    /// Fire the job and wait until the hand-off has settled: the awaiting run
    /// is recorded and the definition says so, which is the dispatch's last
    /// write. Answers the awaiting run.
    let handOff (binding: HandOffBinding) (jobId: JobId) : JobRun =
        match
            binding.Scheduler.TriggerOnce(binding.ScopeId, jobId, UserId "alice")
            |> Async.RunSynchronously
        with
        | Ok() -> ()
        | Error e -> failtestf "TriggerOnce: %A" e

        let settled () =
            binding.Scheduler.Get(binding.ScopeId, jobId)
            |> Async.RunSynchronously
            |> Option.exists (fun job -> job.LastRunStatus = Some AwaitingExternal)

        Expect.isTrue (waitFor 30_000 settled) "the hand-off settled: the definition records AwaitingExternal"

        match runs binding jobId |> List.filter (fun run -> run.Status = AwaitingExternal) with
        | [ run ] ->
            Expect.isSome run.ExternalHandle "the awaiting run carries its handle"
            run
        | other -> failtestf "expected one awaiting run, got %A" (other |> List.map _.Status)

    let statusOf (binding: HandOffBinding) (jobId: JobId) (runId: Guid) =
        runs binding jobId
        |> List.tryFind (fun run -> run.RunId = runId)
        |> Option.map _.Status

    /// Hand one run off, script its external outcome, reconcile, and wait for
    /// the run to read `expected`.
    let resolvesTo (outcome: ExternalOutcome) (expected: JobRunStatus) = async {
        let dispatcher = ScriptedExternalDispatcher()
        let binding = factory dispatcher

        try
            let _, handler = handingOff dispatcher
            binding.Scheduler.RegisterHandler("handing-off", handler)
            let jobId = schedule binding 1
            let awaiting = handOff binding jobId
            dispatcher.Resolve(awaiting.ExternalHandle.Value.HandleId, outcome)

            do! binding.Reconcile 200

            Expect.isTrue
                (waitFor 30_000 (fun () -> statusOf binding jobId awaiting.RunId = Some expected))
                $"the handed-off run reached {expected} (it reads %A{statusOf binding jobId awaiting.RunId})"
        finally
            binding.Close()
    }

    testList $"{name} — IJobScheduler external compute hand-off" [

        testCaseAsync "a handed-off run reaches Succeeded when its external work succeeds"
        <| resolvesTo (ExternalOutcome.Succeeded "result-ref") Succeeded

        testCaseAsync "a handed-off run reaches DeadLettered when its external work fails terminally"
        <| resolvesTo (ExternalOutcome.Failed(ExternalComputeError.terminal "the backend refused it")) DeadLettered

        testCaseAsync "a handed-off run reaches ExternallyCancelled when its external work is cancelled"
        <| resolvesTo ExternalOutcome.Cancelled JobRunStatus.ExternallyCancelled

        testCaseAsync
            "a handed-off run reaches Failed when its external work fails retriably, and the retry continues at the next attempt"
        <| async {
            let dispatcher = ScriptedExternalDispatcher()
            let binding = factory dispatcher

            try
                let attempts, handler = handingOff dispatcher
                binding.Scheduler.RegisterHandler("handing-off", handler)
                let jobId = schedule binding 2
                let awaiting = handOff binding jobId

                dispatcher.Resolve(
                    awaiting.ExternalHandle.Value.HandleId,
                    ExternalOutcome.Failed(ExternalComputeError.retriable "the pool was pre-empted")
                )

                do! binding.Reconcile 200

                Expect.isTrue
                    (waitFor 30_000 (fun () -> statusOf binding jobId awaiting.RunId = Some Failed))
                    "the handed-off run reached Failed"

                Expect.isTrue (waitFor 30_000 (fun () -> attempts.Count >= 2)) "the retry ran the handler again"

                Expect.equal
                    (List.ofSeq attempts)
                    [ 1; 2 ]
                    "the retry is attempt 2 of the same sequence, never a fresh attempt 1"
            finally
                binding.Close()
        }

        testCaseAsync
            "a fire while a hand-off is outstanding is skipped, and the job runs again once the hand-off resolves"
        <| async {
            let dispatcher = ScriptedExternalDispatcher()
            let binding = factory dispatcher

            try
                let attempts, handler = handingOff dispatcher
                binding.Scheduler.RegisterHandler("handing-off", handler)
                let jobId = schedule binding 1
                let awaiting = handOff binding jobId

                // A second fire, while the first run's external work is still
                // pending. Accepted, because the job is Active, and then
                // skipped by the dispatch: it is neither queued nor run.
                match! binding.Scheduler.TriggerOnce(binding.ScopeId, jobId, UserId "bob") with
                | Ok() -> ()
                | Error e -> failtestf "TriggerOnce (outstanding): %A" e

                Expect.isFalse
                    (waitFor 2_000 (fun () -> attempts.Count > 1))
                    "the handler did not run again while the hand-off was outstanding"

                Expect.equal
                    (runs binding jobId |> List.map _.RunId)
                    [ awaiting.RunId ]
                    "and the skipped fire wrote no run row"

                dispatcher.Resolve(awaiting.ExternalHandle.Value.HandleId, ExternalOutcome.Succeeded "result-ref")
                do! binding.Reconcile 200

                Expect.isTrue
                    (waitFor 30_000 (fun () -> statusOf binding jobId awaiting.RunId = Some Succeeded))
                    "the outstanding hand-off resolved"

                match! binding.Scheduler.TriggerOnce(binding.ScopeId, jobId, UserId "bob") with
                | Ok() -> ()
                | Error e -> failtestf "TriggerOnce (resolved): %A" e

                Expect.isTrue
                    (waitFor 30_000 (fun () -> attempts.Count = 2))
                    "a fire after the hand-off resolved ran the handler again"

                Expect.equal
                    (List.ofSeq attempts)
                    [ 1; 1 ]
                    "two fresh dispatches, and the skipped fire is not one of them"
            finally
                binding.Close()
        }

        testCaseAsync "a pass resolves at most its per-scope cap, and the passes after it drop no run"
        <| async {
            let dispatcher = ScriptedExternalDispatcher()
            let binding = factory dispatcher

            try
                let _, handler = handingOff dispatcher
                binding.Scheduler.RegisterHandler("handing-off", handler)

                let awaiting = [
                    for _ in 1..5 do
                        let jobId = schedule binding 1
                        jobId, handOff binding jobId
                ]

                for _, run in awaiting do
                    dispatcher.Resolve(run.ExternalHandle.Value.HandleId, ExternalOutcome.Succeeded "result-ref")

                let succeeded () =
                    awaiting
                    |> List.filter (fun (jobId, run) -> statusOf binding jobId run.RunId = Some Succeeded)
                    |> List.length

                do! binding.Reconcile 2
                Expect.equal (succeeded ()) 2 "one pass resolved exactly its cap of two"

                do! binding.Reconcile 2
                Expect.equal (succeeded ()) 4 "the next pass resolved two more, none it had already resolved"

                do! binding.Reconcile 2
                Expect.equal (succeeded ()) 5 "and the last pass resolved the one left: no run was dropped"
            finally
                binding.Close()
        }
    ]