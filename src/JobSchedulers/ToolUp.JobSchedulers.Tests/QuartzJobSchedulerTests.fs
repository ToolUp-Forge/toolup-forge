module ToolUp.JobSchedulers.Tests.QuartzJobSchedulerTests

open System
open System.IO
open System.Threading
open Expecto
open Quartz
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.HealthChecks
open ToolUp.Platform.JobSchedulers
open ToolUp.Platform.JobSchedulers.QuartzStore
open ToolUp.Platform.JobSchedulers.QuartzScheduler
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── The Quartz companion binds BOTH contract packs ───────────────────
//
// `IJobSchedulerContract` and `IJobStoreContract` are bound here
// UNMODIFIED against `ToolUp.JobSchedulers.Quartz`, which is the whole
// point of a second companion: the packs were
// written while exactly one implementation existed, by the people who
// designed the interfaces, so they only prove portability once a second
// backend nobody shaped them around passes them as they stand.
//
// **Needs no external service.** Quartz's in-memory job store runs in
// this process, so unlike the Redis bindings there is no env gate and no
// `pending` arm — these cases run on every machine, in every lane, which
// is what makes the second binding a standing gate rather than an
// occasional one.
//
// Beyond the two packs, the cases at the bottom pin the things a
// contract pack structurally cannot see, because they are about what
// happens on the QUARTZ side of the seam: that a `Schedule` really did
// produce a Quartz job and trigger, that `Cancel` really did remove it,
// that a manual fire really does reach the registered handler and leave
// a run row behind, and that the `JobRetryPolicy` → `Quartz.RetryPolicy`
// map preserves the count and the backoff. Without those, every pack
// case could pass over a companion that persisted correctly and
// scheduled nothing.

let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async { return () }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }
    }

let private uniqueSuffix () =
    Guid.NewGuid().ToString("N").Substring(0, 8)

/// Every directory a factory below roots a store at. The contract packs
/// give a factory no per-case teardown, so the teardown case at the bottom
/// of `tests` deletes them, after the companions over them are shut down.
let private roots = System.Collections.Concurrent.ConcurrentBag<TempDir>()

let private tempRoot () =
    let root = TempDir.create "quartz-tests"
    roots.Add root
    root.Path

/// A canonical store over `root`. A second call with the same root
/// reaches the same persisted definitions through a brand-new
/// `LocalFileStorage` — which is what the restart arms use
/// to simulate a process that died and came back.
let private jobStoreAt (root: string) =
    let storage = LocalFileStorage.LocalFileStorage(root) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    JobStore.create storage eventStore

let private tempJobStore () = jobStoreAt (tempRoot ())

/// Every companion this file composes, so the teardown
/// case at the bottom of `tests` can shut them all down.
///
/// The two contract-pack factories compose
/// one companion per case (~35 over a run) and nothing ever shut one
/// down. An unstarted Quartz scheduler is not free — it registers in
/// Quartz's process-wide `SchedulerRepository` under its name and keeps
/// its scheduler thread parked — so the pack was leaking one per case
/// for the life of the test process. There is no per-case teardown hook
/// in Expecto to hang this on, so the bag is drained once at the end;
/// `tests` is `testSequenced` so nothing can still be using one when it
/// is drained.
let private composed =
    System.Collections.Concurrent.ConcurrentBag<QuartzJobScheduler>()

/// Compose the companion over a fresh temp-rooted `BlobJobStore`. Each
/// call gets its own filesystem subtree AND its own Quartz scheduler
/// instance (uniquely named — Quartz keys its registry on the name), so
/// cross-test isolation is structural on both sides of the seam.
///
/// `started = false` leaves the scheduler in the `Created` state: every
/// state operation the two packs exercise works there, and nothing
/// fires, which is what a pack asserting over `Schedule` / `Cancel` /
/// `Get` wants. The dispatch cases below start theirs explicitly.
let private composeOver (store: IJobStore) (started: bool) =
    let quartzConfig = {
        QuartzConfig.defaults with
            SchedulerName = "toolup-test-" + uniqueSuffix ()
            StartScheduler = started
    }

    let companion =
        QuartzJobScheduler.create store silentChannel ServerConfig.defaults quartzConfig Logger.silent
        |> Async.RunSynchronously

    composed.Add companion
    companion

let private compose (started: bool) = composeOver (tempJobStore ()) started

/// A canonical store whose definition writes land `lag` late, and every
/// other member delegated. A fired run writes its run row first and folds
/// the outcome into the definition second, so this store holds that second
/// write back for as long as a loaded machine might. The dispatch cases run
/// over it: an assertion that reads the definition as soon as the run row
/// appears is red on every run here, rather than once in a while on a busy
/// machine.
type private LaggingFoldStore(inner: IJobStore, lag: TimeSpan) =
    interface IJobStore with
        member _.Save definition = inner.Save definition

        member _.Update definition = async {
            do! Async.Sleep lag
            return! inner.Update definition
        }

        member _.Get(scopeId, jobId) = inner.Get(scopeId, jobId)

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            inner.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.EventTriggeredJobs(scopeId, eventType) =
            inner.EventTriggeredJobs(scopeId, eventType)

        member _.ListJobs scopeId = inner.ListJobs scopeId

        member _.FindByIdempotencyKey(scopeId, key, ttlSeconds, now) =
            inner.FindByIdempotencyKey(scopeId, key, ttlSeconds, now)

        member _.RecordRun run = inner.RecordRun run

        member _.GetRecentRuns(scopeId, jobId, count) =
            inner.GetRecentRuns(scopeId, jobId, count)

        member _.DueJobs(scopeId, now) = inner.DueJobs(scopeId, now)

        member _.AwaitingExternalRuns(scopeId, limit) =
            inner.AwaitingExternalRuns(scopeId, limit)

        member _.ListScopesWithJobs() = inner.ListScopesWithJobs()

/// How long the lagging store holds a definition write back.
let private foldLag = TimeSpan.FromMilliseconds 400.0

/// How long a fire may take before the wait gives up. A failure path,
/// never a schedule: a green run ends the moment Quartz says the fire is
/// over.
let private fireDeadline = TimeSpan.FromSeconds 60.0

/// Fire `jobId` once and return when Quartz reports the fire over.
///
/// Quartz raises `JobWasExecuted` after the job's `Execute` task has
/// completed, and that task ends after BOTH of a run's writes: the run row
/// and the outcome folded into the definition. The run row alone is not
/// the end of the run, so a wait on it reads the definition early. Past
/// the deadline the failure says what the store held at that moment.
let private fireAndAwaitTerminal (companion: QuartzJobScheduler) (scope: string) (jobId: JobId) (user: string) = async {
    let scheduler = companion :> IJobScheduler
    let quartz = companion.QuartzScheduler

    let finished =
        Tasks.TaskCompletionSource<JobExecutionException option>(
            Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let listenerName = "fire-terminal-" + uniqueSuffix ()

    let listener =
        { new IJobListener with
            member _.Name = listenerName
            member _.JobToBeExecuted(_, _) = Tasks.ValueTask.CompletedTask
            member _.JobExecutionVetoed(_, _) = Tasks.ValueTask.CompletedTask

            member _.JobWasExecuted(_, error, _) =
                finished.TrySetResult(Option.ofObj error) |> ignore
                Tasks.ValueTask.CompletedTask
        }

    quartz.ListenerManager.AddJobListener(
        listener,
        [| Matchers.Key(QuartzMapping.jobKey scope jobId) :> IMatcher<JobKey> |]
    )

    try
        match! scheduler.TriggerOnce(scope, jobId, UserId user) with
        | Ok() -> ()
        | Error e -> failtestf "TriggerOnce: %A" e

        let! ended =
            Tasks.Task.WhenAny(finished.Task, Tasks.Task.Delay fireDeadline)
            |> Async.AwaitTask

        if not (obj.ReferenceEquals(ended, finished.Task)) then
            let! runs = scheduler.GetRecentRuns(scope, jobId, 5)
            let! definition = scheduler.Get(scope, jobId)

            failtestf
                "Quartz did not report the fire over within %O. Run rows: %A; the definition's last run status: %A"
                fireDeadline
                (runs |> List.map _.Status)
                (definition |> Option.map _.LastRunStatus)
        else
            match finished.Task.Result with
            | Some error -> failtestf "the job raised to Quartz: %s" error.Message
            | None -> ()
    finally
        quartz.ListenerManager.RemoveJobListener listenerName |> ignore
}

let private nullHandler =
    { new IJobHandler with
        member _.Execute(_) = async { return JobResult.Success }
    }

// ─── The two contract packs, bound unmodified ────────────────────────

let schedulerContractTests =
    let factory () =
        let scheduler = compose false :> IJobScheduler
        let suffix = uniqueSuffix ()
        scheduler, "team-a-" + suffix, "team-b-" + suffix

    testList "QuartzJobScheduler contract" [
        IJobSchedulerContract.tests "QuartzJobScheduler" factory
        IJobSchedulerContract.failingStoreTests "QuartzJobScheduler" (fun decorate handler ->
            let scheduler = composeOver (decorate (tempJobStore ())) false :> IJobScheduler
            scheduler.RegisterHandler(handler, nullHandler)
            scheduler, "team-" + uniqueSuffix ())
    ]

let storeContractTests =
    let factory () =
        // The companion's own projecting store — the instance a
        // deployment registers as its `IJobStore` — not the blob store
        // underneath it. Binding the inner store would prove nothing
        // this repo did not already know.
        let store = (compose false).JobStore :> IJobStore
        let suffix = uniqueSuffix ()
        store, "team-a-" + suffix, "team-b-" + suffix

    testList "QuartzJobStore contract" [
        IJobStoreContract.tests "QuartzJobStore" factory
        // The projecting store's backend is the store it wraps: over one
        // that refuses every write, the projection must answer its error.
        IJobStoreContract.failingBackendTests "QuartzJobStore" (fun () ->
            let backend = IJobSchedulerContract.RefusingJobStore(tempJobStore ())
            backend.Arm()
            (composeOver backend false).JobStore :> IJobStore, "team-" + uniqueSuffix ())
    ]

// ─── The restart arms, bound the second way ──────────────────────────
//
// The Quartz side of a restart is the interesting one, and it is not
// the same question the in-process binding asks. Quartz's own store
// here is IN-MEMORY: a restart loses every job detail and trigger it
// held. What survives is the canonical `IJobStore` underneath, and the
// companion's answer is to re-project from it — so these two arms are
// where that design either holds or does not, over the same pack cases
// the durable-by-construction binding runs.

let storeRestartTests =
    let factory () =
        let root = tempRoot ()

        let binding: IJobStoreContract.ReopenableStore = {
            // The companion's own projecting store over a brand-new
            // canonical store rooted at the same place — not the inner
            // store directly, which would ask the question of
            // `BlobJobStore` a second time instead of asking it of the
            // companion.
            Open = fun () -> (composeOver (jobStoreAt root) false).JobStore :> IJobStore
            ScopeId = "team-restart-" + uniqueSuffix ()
        }

        binding

    IJobStoreContract.restartTests "QuartzJobStore" factory

let schedulerRestartTests =
    let factoryWith (bindRing: bool) =
        let root = tempRoot ()

        let binding: IJobSchedulerContract.RestartableScheduler = {
            Open =
                fun () ->
                    let companion = composeOver (jobStoreAt root) true

                    // What compose does: bind the deployment's
                    // carrier, here over the key ring the root's storage
                    // persists, so a restart redeems the job's token.
                    if bindRing then
                        (companion :> IScopeCarrierBinding)
                            .BindScopeCarrier(
                                ScopeCarrier.ofKeyRepository (
                                    BlobXmlRepository(LocalFileStorage.LocalFileStorage(root) :> IBlobStorage)
                                )
                            )

                    (companion :> Microsoft.Extensions.Hosting.IHostedService).StartAsync CancellationToken.None
                    |> Async.AwaitTask
                    |> Async.RunSynchronously

                    companion :> IJobScheduler
            Close =
                fun scheduler ->
                    match box scheduler with
                    | :? Microsoft.Extensions.Hosting.IHostedService as host ->
                        host.StopAsync CancellationToken.None
                        |> Async.AwaitTask
                        |> Async.RunSynchronously
                    | _ -> ()
            ScopeId = "team-restart-" + uniqueSuffix ()
        }

        binding

    let factory () = factoryWith true

    testList "QuartzJobScheduler — restartable contract arms" [
        IJobSchedulerContract.restartTests "QuartzJobScheduler" factory
        // A companion outside the platform's server tier
        // re-mints through the platform's carrier: it stores the token as
        // an opaque string and asks the platform to redeem it at a fire.
        IJobSchedulerContract.carriedScopeTests "QuartzJobScheduler" factory
        // The carrier binding, over schedulers nothing has bound.
        IScopeCarrierBindingContract.tests "QuartzJobScheduler" (fun () -> factoryWith false)
    ]

// ─── The Quartz side of the seam ─────────────────────────────────────

let projectionTests =
    testList "QuartzJobScheduler — Quartz-side projection" [

        testCaseAsync "Schedule projects a durable Quartz job and a cron trigger"
        <| async {
            let companion = compose false
            let scheduler = companion :> IJobScheduler
            let quartz = companion.QuartzScheduler
            let scope = "team-" + uniqueSuffix ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "h"
                Payload = "{}"
                Trigger = CronTrigger "0 9 * * *"
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "alice"
                Tags = Map.empty
            }

            let! result = scheduler.Schedule registration

            let jobId =
                match result with
                | Ok(Scheduled id | Coalesced id) -> id
                | Error e -> failtestf "Schedule: %A" e

            let! jobExists = quartz.Exists(QuartzMapping.jobKey scope jobId).AsTask() |> Async.AwaitTask
            Expect.isTrue jobExists "the Quartz job detail was created"

            let! trigger =
                quartz.GetTrigger(QuartzMapping.triggerKey scope jobId).AsTask()
                |> Async.AwaitTask

            Expect.isNotNull (box trigger) "the Quartz cron trigger was created"

            Expect.isTrue
                trigger.NextFireTimeUtc.HasValue
                "the projected trigger has a next fire time — the schedule is live on the Quartz side"
        }

        testCaseAsync "Cancel deletes the Quartz job; Disable keeps it and drops the trigger"
        <| async {
            let companion = compose false
            let scheduler = companion :> IJobScheduler
            let quartz = companion.QuartzScheduler
            let scope = "team-" + uniqueSuffix ()
            scheduler.RegisterHandler("h", nullHandler)

            let mk () : JobRegistration = {
                ScopeId = scope
                Handler = "h"
                Payload = "{}"
                Trigger = CronTrigger "0 9 * * *"
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "alice"
                Tags = Map.empty
            }

            let schedule () = async {
                match! scheduler.Schedule(mk ()) with
                | Ok(Scheduled id | Coalesced id) -> return id
                | Error e -> return failtestf "Schedule: %A" e
            }

            let! disabledId = schedule ()
            let! cancelledId = schedule ()

            do! JobTransition.orRaise <| scheduler.Disable(scope, disabledId)
            do! JobTransition.orRaise <| scheduler.Cancel(scope, cancelledId)

            let! disabledJobExists = quartz.Exists(QuartzMapping.jobKey scope disabledId).AsTask() |> Async.AwaitTask

            let! disabledTrigger =
                quartz.GetTrigger(QuartzMapping.triggerKey scope disabledId).AsTask()
                |> Async.AwaitTask

            Expect.isTrue disabledJobExists "a disabled job keeps its Quartz job detail — TriggerOnce can still fire it"

            Expect.isNull
                (box disabledTrigger)
                "a disabled job has no Quartz trigger — the schedule is what Disable stops"

            let! cancelledJobExists =
                quartz.Exists(QuartzMapping.jobKey scope cancelledId).AsTask()
                |> Async.AwaitTask

            Expect.isFalse cancelledJobExists "a cancelled job is removed from Quartz entirely"
        }

        testCaseAsync "Reproject rebuilds the Quartz view from the canonical store"
        <| async {
            let companion = compose false
            let scheduler = companion :> IJobScheduler
            let quartz = companion.QuartzScheduler
            let scope = "team-" + uniqueSuffix ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "h"
                Payload = "{}"
                Trigger = CronTrigger "*/5 * * * *"
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "alice"
                Tags = Map.empty
            }

            let! result = scheduler.Schedule registration

            let jobId =
                match result with
                | Ok(Scheduled id | Coalesced id) -> id
                | Error e -> failtestf "Schedule: %A" e

            // Lose the Quartz view, exactly as a restart of the
            // in-memory store would.
            let! _ = quartz.DeleteJob(QuartzMapping.jobKey scope jobId).AsTask() |> Async.AwaitTask
            let! goneExists = quartz.Exists(QuartzMapping.jobKey scope jobId).AsTask() |> Async.AwaitTask
            Expect.isFalse goneExists "precondition: the Quartz job is gone"

            let! projected = companion.JobStore.Reproject scope
            Expect.equal projected 1 "one definition reprojected"

            let! recoveredExists = quartz.Exists(QuartzMapping.jobKey scope jobId).AsTask() |> Async.AwaitTask
            Expect.isTrue recoveredExists "the Quartz job is back"
        }

        test "JobRetryPolicy maps onto Quartz's own retry policy, count and backoff preserved" {
            let policy = {
                MaxAttempts = 4
                InitialBackoff = TimeSpan.FromSeconds 30.0
                MaxBackoff = TimeSpan.FromMinutes 30.0
                DeadLetterDestination = None
            }

            match QuartzMapping.retryPolicy policy with
            | None -> failtest "a 4-attempt policy must map to a Quartz policy"
            | Some mapped ->
                // Forge counts DISPATCHES (4 attempts); Quartz counts
                // RETRIES after the first failure (3).
                Expect.equal mapped.MaxAttempts 3 "MaxAttempts - 1"

                // NOT `policy.InitialBackoff`: forge's first RETRY is
                // attempt 2, whose wait is already `InitialBackoff * 2`.
                Expect.equal
                    mapped.InitialDelay
                    (TimeSpan.FromSeconds 60.0)
                    "the first retry waits what forge's attempt 2 waits"

                Expect.equal mapped.BackoffFactor 2.0 "forge's doubling backoff"

                // The waits Quartz computes are the waits
                // `JobRetryPolicy.delayFor` documents, attempt for
                // attempt: retry N is the wait before dispatch N + 1.
                for retry in 1..3 do
                    Expect.equal
                        (mapped.DelayFor retry)
                        (JobRetryPolicy.delayFor policy (retry + 1))
                        $"retry {retry} waits what JobRetryPolicy.delayFor says"
        }

        test "a one-attempt policy maps to no Quartz retry policy" {
            let policy = {
                JobRetryPolicy.defaults with
                    MaxAttempts = 1
            }

            Expect.isNone (QuartzMapping.retryPolicy policy) "no retries asked for, none attached"
        }

        test "a sequence resumed at a later attempt carries the rest of its policy, with forge's waits" {
            let policy = {
                MaxAttempts = 4
                InitialBackoff = TimeSpan.FromSeconds 30.0
                MaxBackoff = TimeSpan.FromMinutes 30.0
                DeadLetterDestination = None
            }

            match QuartzMapping.retryPolicyAfter policy 2 with
            | None -> failtest "two attempts remain after attempt 2"
            | Some mapped ->
                Expect.equal mapped.MaxAttempts 2 "the retries left after attempt 2 of 4"

                for retry in 1..2 do
                    Expect.equal
                        (mapped.DelayFor retry)
                        (JobRetryPolicy.delayFor policy (retry + 2))
                        $"retry {retry} waits what JobRetryPolicy.delayFor says of attempt {retry + 2}"

            Expect.isNone (QuartzMapping.retryPolicyAfter policy 4) "nothing is left after the last attempt"

            Expect.equal
                (QuartzMapping.retryPolicyAfter policy 1)
                (QuartzMapping.retryPolicy policy)
                "attempt 1 is the whole policy"
        }
    ]

// ─── A zoned cron trigger, on Quartz ─────────────────────────────────
//
// Quartz computes a trigger's fire times itself, and the dispatch job runs
// only those `SchedulerPolicy.firesAt` names. So the instants this backend
// runs a job at are Quartz's fire times, filtered by that guard; walking a
// projected trigger's `GetFireTimeAfter` over the year is that schedule, on a
// fixed clock. Europe/London's clocks change at 01:00 UTC on 29 March and
// 25 October 2026.

let private utcAt (y: int) (mo: int) (d: int) (h: int) (mi: int) =
    DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc)

let private londonZone =
    match CronExpression.tryScheduleZone "Europe/London" with
    | Ok zone -> zone
    | Error reason -> failwith reason

/// The cron trigger the store projects for `trigger`.
let private projected (trigger: Trigger) : ICronTrigger =
    let expression, zone =
        match Trigger.tryCron trigger with
        | Some(expression, zone) ->
            expression,
            zone
            |> Option.map (fun id -> CronExpression.tryScheduleZone id |> Result.defaultWith failwith)
        | None -> failwith "a cron trigger"

    TriggerBuilder
        .Create()
        .WithSchedule(QuartzMapping.cronSchedule expression zone)
        .StartAt(DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero))
        .Build()
    :?> ICronTrigger

/// The instants this backend runs `trigger` at, after `from`: Quartz's fire
/// times that the dispatch job's guard lets through, `count` of them.
let private quartzRuns (trigger: Trigger) (from: DateTime) (count: int) : DateTime list =
    let quartz = projected trigger :> ITrigger

    let rec walk (after: DateTimeOffset) (acc: DateTime list) =
        if List.length acc = count then
            List.rev acc
        else
            let next = quartz.GetFireTimeAfter(Nullable after)

            if not next.HasValue then
                List.rev acc
            else
                let fire = next.Value.UtcDateTime

                let runs =
                    match trigger with
                    | ZonedCronTrigger _ -> SchedulerPolicy.firesAt trigger fire
                    | _ -> true

                walk next.Value (if runs then fire :: acc else acc)

    walk (DateTimeOffset(from, TimeSpan.Zero)) []

let zonedTests =
    testList "QuartzJobScheduler — a zoned cron trigger" [

        test "0 7 * * * in Europe/London runs at 07:00 local on every day of 2026" {
            let trigger = ZonedCronTrigger("0 7 * * *", "Europe/London")
            let runs = quartzRuns trigger (utcAt 2025 12 31 12 0) 365

            Expect.equal (List.length runs) 365 "one run a day"

            runs
            |> List.iteri (fun i run ->
                let local = TimeZoneInfo.ConvertTimeFromUtc(run, londonZone)
                let day = DateTime(2026, 1, 1).AddDays(float i)
                let date = day.ToString "yyyy-MM-dd"
                Expect.equal (local.Date, local.Hour, local.Minute) (day, 7, 0) $"run {i} is 07:00 on {date}")

            Expect.contains runs (utcAt 2026 3 29 6 0) "07:00 BST on the day the clocks go forward"
            Expect.contains runs (utcAt 2026 10 25 7 0) "07:00 GMT on the day they go back"
        }

        test "Quartz runs each local occurrence once, at the instants the in-process scheduler does" {
            let trigger = ZonedCronTrigger("*/30 1 * * *", "Europe/London")

            for from in [ utcAt 2026 3 27 12 0; utcAt 2026 10 23 12 0 ] do
                let runs = quartzRuns trigger from 8

                let forge =
                    List.unfold
                        (fun (after, left) ->
                            if left = 0 then
                                None
                            else
                                SchedulerPolicy.computeNextRunAt trigger after
                                |> Option.map (fun next -> next, (next, left - 1)))
                        (from, 8)

                Expect.equal runs forge $"the same instants from {from:O}"

            let autumn = quartzRuns trigger (utcAt 2026 10 24 12 0) 3

            Expect.equal
                autumn
                [ utcAt 2026 10 25 0 0; utcAt 2026 10 25 0 30; utcAt 2026 10 26 1 0 ]
                "the repeated 01:00 and 01:30 of 25 October run once each, though Quartz fires both"
        }

        test "a trigger naming no zone is read in UTC, not in the host's zone" {
            let trigger = CronTrigger "0 7 * * *"
            Expect.equal (projected trigger).TimeZone.Id TimeZoneInfo.Utc.Id "UTC"

            Expect.equal
                (quartzRuns trigger (utcAt 2026 6 30 12 0) 2)
                [ utcAt 2026 7 1 7 0; utcAt 2026 7 2 7 0 ]
                "07:00 UTC in summer, whatever the host's zone"
        }

        testCaseAsync "Schedule projects a zoned trigger in its zone, and refuses an unknown zone"
        <| async {
            let companion = compose false
            let scheduler = companion :> IJobScheduler
            let quartz = companion.QuartzScheduler
            let scope = "team-" + uniqueSuffix ()
            scheduler.RegisterHandler("h", nullHandler)

            let registration (trigger: Trigger) : JobRegistration = {
                ScopeId = scope
                Handler = "h"
                Payload = "{}"
                Trigger = trigger
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "alice"
                Tags = Map.empty
            }

            match! scheduler.Schedule(registration (ZonedCronTrigger("0 7 * * *", "Mars/Olympus_Mons"))) with
            | Error(InvalidCron(_, reason)) -> Expect.stringContains reason "Mars/Olympus_Mons" "the zone is named"
            | other -> failtestf "an unknown zone is refused at Schedule, got %A" other

            let! result = scheduler.Schedule(registration (ZonedCronTrigger("0 7 * * *", "Europe/London")))

            let jobId =
                match result with
                | Ok(Scheduled id | Coalesced id) -> id
                | Error e -> failtestf "Schedule: %A" e

            let! trigger =
                quartz.GetTrigger(QuartzMapping.triggerKey scope jobId).AsTask()
                |> Async.AwaitTask

            match trigger with
            | :? ICronTrigger as cron ->
                Expect.equal cron.TimeZone.Id londonZone.Id "the trigger reads London's wall clock"

                let local =
                    TimeZoneInfo.ConvertTimeFromUtc(cron.NextFireTimeUtc.Value.UtcDateTime, londonZone)

                Expect.equal (local.Hour, local.Minute) (7, 0) "its next fire is 07:00 local"
            | other -> failtestf "a cron trigger, got %A" other

            let! definition = scheduler.Get(scope, jobId)

            Expect.equal
                (definition |> Option.bind _.NextRunAt)
                (trigger.NextFireTimeUtc |> Option.ofNullable |> Option.map _.UtcDateTime)
                "the definition's NextRunAt is Quartz's next fire"
        }
    ]

// ─── Ranges and names: Quartz fires where forge's parser does ────────
//
// Over April 2026 (a month with a Sunday-ending week and every weekday), the
// instants Quartz projects for a range or named form are the instants the
// forge parser's own walk names.

let private forgeRunsInApril (expression: string) : DateTime list =
    let cron = CronExpression.tryParse expression |> Result.defaultWith failwith

    let monthEnd = utcAt 2026 5 1 0 0

    List.unfold
        (fun after ->
            CronExpression.nextRunAfter cron after
            |> Option.filter (fun next -> next < monthEnd)
            |> Option.map (fun next -> next, next))
        (utcAt 2026 3 31 23 59)

let rangeAndNameTests =
    testList "QuartzJobScheduler — range and name cron forms" [
        for expression in
            [
                "0 9-11 * * *"
                "0-30/10 8 * * *"
                "0 8 1,10-12 * *"
                "0 8 * * MON-FRI"
                "0 8 * * mon,wed"
                "0 8 * * FRI-SUN"
                "0 8 * APR-JUN *"
                "0 8 * * 1-5"
            ] do
            test $"Quartz fires '{expression}' at forge's instants over April 2026" {
                let forge = forgeRunsInApril expression
                Expect.isNonEmpty forge "the form fires in the test month"

                let quartz =
                    quartzRuns (CronTrigger expression) (utcAt 2026 3 31 23 59) (List.length forge)

                Expect.equal quartz forge "same fire times"
            }
    ]

/// Fire a job whose handler fails transiently on its first attempt and
/// succeeds on its second, and assert the fire was retried by the job's own
/// retry policy: attempt 2 ran, after the backoff, and succeeded. A cron
/// trigger carries its retry policy; a manual or event fire carries the same
/// one.
let private retriesTransientFailure (trigger: Trigger) (fire: IJobScheduler -> string -> JobId -> Async<unit>) = async {
    let companion = composeOver (LaggingFoldStore(tempJobStore (), foldLag)) true
    let scheduler = companion :> IJobScheduler
    let host = companion :> Microsoft.Extensions.Hosting.IHostedService
    let scope = "team-" + uniqueSuffix ()
    let attempts = System.Collections.Concurrent.ConcurrentQueue<int * DateTime>()

    let handler =
        { new IJobHandler with
            member _.Execute ctx = async {
                attempts.Enqueue(ctx.Attempt, DateTime.UtcNow)

                if ctx.Attempt = 1 then
                    return JobResult.TransientFailure "the warehouse was briefly unreachable"
                else
                    return JobResult.Success
            }
        }

    scheduler.RegisterHandler("flaky", handler)
    do! host.StartAsync CancellationToken.None |> Async.AwaitTask

    try
        let backoff = TimeSpan.FromMilliseconds 150.0

        let registration: JobRegistration = {
            ScopeId = scope
            Handler = "flaky"
            Payload = ""
            Trigger = trigger
            Idempotency = None
            RetryPolicy = {
                JobRetryPolicy.defaults with
                    MaxAttempts = 3
                    InitialBackoff = backoff
                    MaxBackoff = TimeSpan.FromSeconds 5.0
            }
            ShardKey = None
            Precision = Minute
            CreatedBy = "alice"
            Tags = Map.empty
        }

        let! result = scheduler.Schedule registration

        let jobId =
            match result with
            | Ok outcome -> ScheduleOutcome.jobId outcome
            | Error e -> failtestf "Schedule: %A" e

        do! fire scheduler scope jobId

        let succeeded () =
            scheduler.GetRecentRuns(scope, jobId, 10)
            |> Async.RunSynchronously
            |> List.exists (fun run -> run.Status = Succeeded && run.Attempt = 2)

        let deadline = DateTime.UtcNow + fireDeadline

        while not (succeeded ()) && DateTime.UtcNow < deadline do
            do! Async.Sleep 25

        let seen = List.ofSeq attempts

        Expect.isTrue
            (succeeded ())
            $"the transient failure was retried, and attempt 2 succeeded (handler attempts: %A{seen |> List.map fst})"

        Expect.equal (seen |> List.map fst) [ 1; 2 ] "one retry, at the next attempt"

        let waited = snd seen[1] - snd seen[0]

        Expect.isGreaterThanOrEqual
            waited
            (JobRetryPolicy.delayFor registration.RetryPolicy 2
             - TimeSpan.FromMilliseconds 20.0)
            "the retry waited the policy's backoff for attempt 2"
    finally
        host.StopAsync CancellationToken.None
        |> Async.AwaitTask
        |> Async.RunSynchronously
}

let dispatchTests =
    testList "QuartzJobScheduler — dispatch" [

        testCaseAsync "a manual fire reaches the handler and records a Succeeded run"
        <| async {
            let companion = composeOver (LaggingFoldStore(tempJobStore (), foldLag)) true
            let scheduler = companion :> IJobScheduler
            let host = companion :> Microsoft.Extensions.Hosting.IHostedService
            let scope = "team-" + uniqueSuffix ()
            let executed = System.Collections.Concurrent.ConcurrentQueue<JobContext>()

            let handler =
                { new IJobHandler with
                    member _.Execute ctx = async {
                        executed.Enqueue ctx
                        return JobResult.Success
                    }
                }

            scheduler.RegisterHandler("recording", handler)
            do! host.StartAsync CancellationToken.None |> Async.AwaitTask

            try
                let registration: JobRegistration = {
                    ScopeId = scope
                    Handler = "recording"
                    Payload = """{"x":1}"""
                    Trigger = Manual
                    Idempotency = None
                    RetryPolicy = JobRetryPolicy.defaults
                    ShardKey = None
                    Precision = Minute
                    CreatedBy = "alice"
                    Tags = Map.empty
                }

                let! result = scheduler.Schedule registration

                let jobId =
                    match result with
                    | Ok(Scheduled id | Coalesced id) -> id
                    | Error e -> failtestf "Schedule: %A" e

                do! fireAndAwaitTerminal companion scope jobId "alice"
                Expect.isFalse executed.IsEmpty "the registered handler ran"

                let! runs = scheduler.GetRecentRuns(scope, jobId, 5)

                Expect.isTrue
                    (runs |> List.exists (fun run -> run.Status = Succeeded))
                    "a Succeeded run row was recorded"

                let! definition = scheduler.Get(scope, jobId)

                match definition with
                | None -> failtest "the definition survives the run"
                | Some job ->
                    Expect.equal job.LastRunStatus (Some Succeeded) "the outcome folded back into the definition"
                    Expect.equal job.ConsecutiveFailures 0 "a success resets the failure counter"

                let ctx = executed |> Seq.head
                Expect.equal ctx.ScopeId scope "the handler ran in the job's scope"

                Expect.equal
                    ctx.Payload
                    """{"x":1}"""
                    "the payload was re-read from the definition, not from Quartz state"

                match ctx.TriggerSource with
                | ScheduledManually user -> Expect.equal user (UserId "alice") "the manual fire carried its user"
                | other -> failtestf "expected ScheduledManually, got %A" other
            finally
                host.StopAsync CancellationToken.None
                |> Async.AwaitTask
                |> Async.RunSynchronously
        }

        testCaseAsync "a permanent failure dead-letters without retrying"
        <| async {
            let companion = composeOver (LaggingFoldStore(tempJobStore (), foldLag)) true
            let scheduler = companion :> IJobScheduler
            let host = companion :> Microsoft.Extensions.Hosting.IHostedService
            let scope = "team-" + uniqueSuffix ()
            let mutable attempts = 0

            let handler =
                { new IJobHandler with
                    member _.Execute _ = async {
                        Interlocked.Increment(&attempts) |> ignore
                        return JobResult.PermanentFailure "malformed payload"
                    }
                }

            scheduler.RegisterHandler("doomed", handler)
            do! host.StartAsync CancellationToken.None |> Async.AwaitTask

            try
                let registration: JobRegistration = {
                    ScopeId = scope
                    Handler = "doomed"
                    Payload = ""
                    Trigger = Manual
                    Idempotency = None
                    RetryPolicy = JobRetryPolicy.defaults
                    ShardKey = None
                    Precision = Minute
                    CreatedBy = "alice"
                    Tags = Map.empty
                }

                let! result = scheduler.Schedule registration

                let jobId =
                    match result with
                    | Ok(Scheduled id | Coalesced id) -> id
                    | Error e -> failtestf "Schedule: %A" e

                do! fireAndAwaitTerminal companion scope jobId "alice"
                let! runs = scheduler.GetRecentRuns(scope, jobId, 5)

                Expect.isTrue
                    (runs |> List.exists (fun run -> run.Status = DeadLettered))
                    "a PermanentFailure dead-letters on the first attempt"

                Expect.equal attempts 1 "and is never retried — that is what makes it permanent"

                let! definition = scheduler.Get(scope, jobId)

                match definition with
                | None -> failtest "the definition survives the run"
                | Some job ->
                    Expect.equal job.LastRunStatus (Some DeadLettered) "the outcome folded back"
                    Expect.equal job.ConsecutiveFailures 1 "the failure counter advanced"
                    Expect.equal job.LastRunError (Some "malformed payload") "the reason was kept verbatim"
            finally
                host.StopAsync CancellationToken.None
                |> Async.AwaitTask
                |> Async.RunSynchronously
        }

        testCaseAsync "a manual fire retries a transient failure by the job's retry policy"
        <| retriesTransientFailure Manual (fun scheduler scope jobId -> async {
            match! scheduler.TriggerOnce(scope, jobId, UserId "alice") with
            | Ok() -> ()
            | Error e -> failtestf "TriggerOnce: %A" e
        })

        testCaseAsync "an event fire retries a transient failure by the job's retry policy"
        <| retriesTransientFailure (OnEvent "invoice.posted") (fun scheduler scope _ ->
            scheduler.NotifyEventWritten(scope, "invoice.posted", Guid.NewGuid()))
    ]

let probeTests =
    testList "QuartzJobScheduler — health + preflight" [

        testCaseAsync "the health probe reports Degraded before start and Healthy after"
        <| async {
            let companion = compose true
            let probe = QuartzHealth.QuartzJobSchedulerHealth.create companion.QuartzScheduler
            let host = companion :> Microsoft.Extensions.Hosting.IHostedService

            let! beforeStart = probe.Check()

            match beforeStart with
            | HealthResult.Degraded _ -> ()
            | other -> failtestf "an unstarted scheduler is Degraded, not %A" other

            do! host.StartAsync CancellationToken.None |> Async.AwaitTask

            try
                let! afterStart = probe.Check()
                Expect.equal afterStart HealthResult.Healthy "a started scheduler is Healthy"
            finally
                host.StopAsync CancellationToken.None
                |> Async.AwaitTask
                |> Async.RunSynchronously

            let! afterStop = probe.Check()

            match afterStop with
            | HealthResult.Unhealthy _ -> ()
            | other -> failtestf "a shut-down scheduler is Unhealthy, not %A" other
        }

        testCaseAsync "the validator refuses a thread pool that cannot run a job"
        <| async {
            let companion = compose false

            let broken = {
                QuartzConfig.defaults with
                    MaxConcurrency = 0
            }

            let validator =
                QuartzValidator.create companion.QuartzScheduler broken ServerConfig.defaults

            match! validator.Validate() with
            | ConfigValidation.Error message -> Expect.stringContains message "MaxConcurrency" "names the setting"
            | other -> failtestf "expected Error, got %A" other
        }

        testCaseAsync "the validator refuses a multi-replica deployment over a non-persistent Quartz store"
        <| async {
            let companion = compose false

            let multiReplica = {
                ServerConfig.defaults with
                    MultiInstance = {
                        ServerConfig.defaults.MultiInstance with
                            ReplicaCount = 3
                    }
            }

            let validator =
                QuartzValidator.create companion.QuartzScheduler QuartzConfig.defaults multiReplica

            match! validator.Validate() with
            | ConfigValidation.Error message ->
                Expect.stringContains message "ReplicaCount" "names the count"
                Expect.stringContains message "AcceptInProcessSchedulerInMultiInstance" "names the escape hatch"
            | other -> failtestf "expected Error, got %A" other
        }

        testCaseAsync "the validator accepts a single-replica default composition"
        <| async {
            let companion = compose false

            let validator =
                QuartzValidator.create companion.QuartzScheduler QuartzConfig.defaults ServerConfig.defaults

            match! validator.Validate() with
            | ConfigValidation.Ok -> ()
            | other -> failtestf "expected Ok, got %A" other
        }
    ]

// ─── External compute hand-off ───────────────────────────────────────

/// Compose the companion with `dispatcher`, started, over a fresh store,
/// publishing to `channel`. The internal job runs the pass every `cadence`.
let private composeHandingOffTo
    (channel: INotificationChannel)
    (dispatcher: IExternalComputeDispatcher)
    (cadence: TimeSpan)
    =
    let quartzConfig = {
        QuartzConfig.defaults with
            SchedulerName = "toolup-test-" + uniqueSuffix ()
            StartScheduler = true
    }

    let companion =
        QuartzJobScheduler.createWithExternalCompute
            dispatcher
            {
                JobScheduler.ReconciliationPolicy.defaults with
                    Cadence = cadence
            }
            InProcessDistributedLock.shared
            ignore
            (tempJobStore ())
            channel
            ServerConfig.defaults
            quartzConfig
            Logger.silent
        |> Async.RunSynchronously

    composed.Add companion

    (companion :> Microsoft.Extensions.Hosting.IHostedService).StartAsync CancellationToken.None
    |> Async.AwaitTask
    |> Async.RunSynchronously

    companion

/// `composeHandingOffTo` a channel that publishes nowhere.
let private composeHandingOff (dispatcher: IExternalComputeDispatcher) (cadence: TimeSpan) =
    composeHandingOffTo silentChannel dispatcher cadence

let private stopCompanion (companion: QuartzJobScheduler) =
    (companion :> Microsoft.Extensions.Hosting.IHostedService).StopAsync CancellationToken.None
    |> Async.AwaitTask
    |> Async.RunSynchronously

/// Adopt `companion` through `ComposeJobs`, as a deployment's `ServerApp`
/// does, under `externalCompute`, and answer the service collection and what
/// composition logged.
let private adoptInto (companion: QuartzJobScheduler) (externalCompute: FeatureMode) =
    let services =
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
        :> Microsoft.Extensions.DependencyInjection.IServiceCollection

    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IJobScheduler>(
        services,
        companion :> IJobScheduler
    )
    |> ignore

    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IJobStore>(
        services,
        companion.JobStore :> IJobStore
    )
    |> ignore

    let logger = Logger.recording ()

    let config = {
        ServerConfig.defaults with
            JobScheduler = JobSchedulerMode.QuartzJobScheduler companion.Config
            ExternalCompute = externalCompute
    }

    ComposeJobs.registerJobScheduler
        services
        config
        (LocalFileStorage.LocalFileStorage(tempRoot ()) :> IBlobStorage)
        (InMemoryEventStore.InMemoryEventStore() :> IEventStore)
        silentChannel
        (logger :> ILogger)
        (Tracing.NoOpActivitySink() :> Tracing.IActivitySink)
        None
        (LateBound<IJobScheduler option>("job scheduler", None))
        None
        InProcessDistributedLock.shared
    |> ignore

    services, logger

/// What composition logged adopting `companion` under `externalCompute`.
let private adoptUnder (companion: QuartzJobScheduler) (externalCompute: FeatureMode) =
    adoptInto companion externalCompute |> snd

/// The event `ComposeJobs` names a companion that hands off unreconciled by.
let private unreconciledEvent = "event=quartz_external_handoff_unreconciled"

/// Poll `predicate` until it holds or the fire deadline passes.
let private waitUntil (predicate: unit -> bool) =
    let deadline = DateTime.UtcNow + fireDeadline
    let mutable ok = predicate ()

    while not ok && DateTime.UtcNow < deadline do
        Thread.Sleep 25
        ok <- predicate ()

    ok

let private runsOf (companion: QuartzJobScheduler) (scope: string) (jobId: JobId) =
    (companion :> IJobScheduler).GetRecentRuns(scope, jobId, 10)
    |> Async.RunSynchronously

/// Register a handler that submits to `dispatcher` and hands off, schedule a
/// `Manual` job for it in `scope`, fire it once, and answer the job and the
/// run it handed off.
let private handOffOnce (companion: QuartzJobScheduler) (dispatcher: IExternalComputeDispatcher) (scope: string) = async {
    let scheduler = companion :> IJobScheduler

    scheduler.RegisterHandler(
        "handing-off",
        { new IJobHandler with
            member _.Execute ctx = async {
                match! dispatcher.Submit(ctx.ScopeId, ExternalWorkSpec.create "timer-work" ctx.Payload) with
                | Ok handle -> return HandedOff handle
                | Error e -> return PermanentFailure e.Message
            }
        }
    )

    let registration: JobRegistration = {
        ScopeId = scope
        Handler = "handing-off"
        Payload = "{}"
        Trigger = Manual
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        CreatedBy = "alice"
        Tags = Map.empty
    }

    let! scheduled = scheduler.Schedule registration

    let jobId =
        match scheduled with
        | Ok outcome -> ScheduleOutcome.jobId outcome
        | Error e -> failtestf "Schedule: %A" e

    match! scheduler.TriggerOnce(scope, jobId, UserId "alice") with
    | Ok() -> ()
    | Error e -> failtestf "TriggerOnce: %A" e

    Expect.isTrue
        (waitUntil (fun () ->
            runsOf companion scope jobId
            |> List.exists (fun run -> run.Status = AwaitingExternal)))
        "the run was handed off"

    return
        jobId,
        runsOf companion scope jobId
        |> List.find (fun run -> run.Status = AwaitingExternal)
}

/// A backend that declares the callback capability, keeps the credential
/// each hand-off is given, answers a scripted outcome per handle, and counts
/// its polls.
type private PushingDispatcher() =
    let inner = IJobSchedulerContract.ScriptedExternalDispatcher()

    let credentials =
        System.Collections.Concurrent.ConcurrentDictionary<Guid, ExternalCallbackCredential>()

    let mutable polls = 0

    member _.PollCount = polls
    member _.Resolve(handleId: Guid, outcome: ExternalOutcome) = inner.Resolve(handleId, outcome)

    member _.CredentialFor(handleId: Guid) =
        match credentials.TryGetValue handleId with
        | true, credential -> Some credential
        | _ -> None

    interface IExternalComputeDispatcher with
        member this.Capabilities = {
            BackendCapabilities.none with
                Callback = Some(this :> IExternalCallbackCapableBackend)
        }

        member _.Backend = "scripted"

        member _.Submit(scopeId, spec) =
            (inner :> IExternalComputeDispatcher).Submit(scopeId, spec)

        member _.Poll handle =
            Interlocked.Increment &polls |> ignore
            (inner :> IExternalComputeDispatcher).Poll handle

        member _.Cancel handle =
            (inner :> IExternalComputeDispatcher).Cancel handle

    interface IExternalCallbackCapableBackend with
        member _.AcceptCallbackCredential(handle, credential) = async { credentials[handle.HandleId] <- credential }

/// A channel that keeps every notification published to it.
type private RecordingChannel() =
    let published =
        System.Collections.Concurrent.ConcurrentQueue<string * Notification>()

    member _.Published = List.ofSeq published

    interface INotificationChannel with
        member _.Publish(scope, notification) = async { published.Enqueue((scope, notification)) }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }

/// The single instance-registered `'T` composition left in `services`.
let private registered<'T> (services: Microsoft.Extensions.DependencyInjection.IServiceCollection) =
    services
    |> Seq.filter (fun d -> d.ServiceType = typeof<'T>)
    |> Seq.map (fun d -> d.ImplementationInstance)
    |> List.ofSeq
    |> function
        | [ (:? 'T as instance) ] -> Some instance
        | [] -> None
        | other -> failtestf "expected at most one %s, got %d" typeof<'T>.Name other.Length

/// A companion with a backend that calls back, adopted under
/// `ExternalCompute = Enabled`, so composition bound its handle store and
/// registered the completion sink the callback ingress drives.
let private adoptPushing (channel: INotificationChannel) =
    let dispatcher = PushingDispatcher()
    let companion = composeHandingOffTo channel dispatcher (TimeSpan.FromHours 1.0)
    let services, _ = adoptInto companion FeatureMode.Enabled

    match registered<IExternalCompletionSink> services, registered<IExternalHandleStore> services with
    | Some sink, Some handles -> dispatcher, companion, sink, handles
    | sink, handles -> failtestf "composition registered sink %A and handle store %A" sink handles

let handOffTests =
    testList "QuartzJobScheduler — external compute hand-off" [
        // The pack's arms, with a cadence no case outlives: each pass is the
        // one the case runs.
        IJobSchedulerContract.handOffTests "QuartzJobScheduler" (fun dispatcher ->
            let companion = composeHandingOff dispatcher (TimeSpan.FromHours 1.0)

            {
                Scheduler = companion :> IJobScheduler
                ScopeId = "team-handoff-" + uniqueSuffix ()
                Reconcile = fun perScopeCap -> companion.ReconcileAwaitingExternal perScopeCap
                Close = fun () -> stopCompanion companion
            })

        testCaseAsync "with no external compute dispatcher composed, no internal job is registered"
        <| async {
            let companion = compose false

            let! exists =
                companion.QuartzScheduler.Exists(reconciliationJobKey).AsTask()
                |> Async.AwaitTask

            Expect.isFalse exists "a composition with no dispatcher pays for no reconciliation job (GP 13)"
        }

        testCaseAsync
            "composing a companion with no dispatcher under ExternalCompute = Enabled warns, naming the scheduler and the remedy"
        <| async {
            let companion = compose false
            let logger = adoptUnder companion FeatureMode.Enabled

            match
                logger.MessagesAt LogSeverity.Warn
                |> List.filter (fun message -> message.Contains unreconciledEvent)
            with
            | [ warning ] ->
                Expect.stringContains warning companion.Config.SchedulerName "it names the scheduler"

                Expect.stringContains
                    warning
                    "QuartzJobScheduler.createWithExternalCompute"
                    "and the factory that composes reconciliation"
            | other -> failtestf "expected one %s warning, got %A" unreconciledEvent other
        }

        testCaseAsync "composing a companion that reconciles, or one under ExternalCompute = Disabled, does not warn"
        <| async {
            let reconciling =
                composeHandingOff (IJobSchedulerContract.ScriptedExternalDispatcher()) (TimeSpan.FromHours 1.0)

            try
                let logger = adoptUnder reconciling FeatureMode.Enabled
                Expect.isFalse (logger.Contains unreconciledEvent) "a companion that reconciles is not warned about"
            finally
                stopCompanion reconciling

            let logger = adoptUnder (compose false) FeatureMode.Disabled

            Expect.isFalse
                (logger.Contains unreconciledEvent)
                "a deployment that did not opt into external compute hands nothing off, so nothing is said (GP 13)"
        }

        testCaseAsync "the internal job sits in the reserved group, repeats at the cadence, and is not a listed job"
        <| async {
            let cadence = TimeSpan.FromMinutes 7.0

            let companion =
                composeHandingOff (IJobSchedulerContract.ScriptedExternalDispatcher()) cadence

            try
                let quartz = companion.QuartzScheduler
                let! exists = quartz.Exists(reconciliationJobKey).AsTask() |> Async.AwaitTask
                Expect.isTrue exists "the reconciliation job is registered"
                Expect.equal reconciliationJobKey.Group ReservedGroup "in the reserved group"

                let! triggers = quartz.GetTriggersOfJob(reconciliationJobKey).AsTask() |> Async.AwaitTask

                match List.ofSeq triggers with
                | [ (:? ISimpleTrigger as trigger) ] ->
                    Expect.equal trigger.RepeatInterval cadence "it repeats at the policy's cadence"
                | other -> failtestf "expected one simple trigger, got %A" other

                let! listed = (companion :> IJobScheduler).ListJobs ReservedGroup
                Expect.isEmpty listed "the internal job is no job a deployment can list"
            finally
                stopCompanion companion
        }

        testCaseAsync "the internal job drives a handed-off run to Succeeded with nobody calling a pass"
        <| async {
            let dispatcher = IJobSchedulerContract.ScriptedExternalDispatcher()
            let companion = composeHandingOff dispatcher (TimeSpan.FromMilliseconds 200.0)
            let scope = "team-timer-" + uniqueSuffix ()

            try
                let! jobId, awaiting = handOffOnce companion dispatcher scope
                dispatcher.Resolve(awaiting.ExternalHandle.Value.HandleId, ExternalOutcome.Succeeded "result-ref")

                Expect.isTrue
                    (waitUntil (fun () ->
                        runsOf companion scope jobId
                        |> List.exists (fun run -> run.RunId = awaiting.RunId && run.Status = Succeeded)))
                    "the internal job's pass resolved the run"
            finally
                stopCompanion companion
        }
    ]

let pushCompletionTests =
    testList "QuartzJobScheduler — push completion" [
        testCaseAsync "composing a companion with no dispatcher registers no completion sink and no handle store"
        <| async {
            let services, _ = adoptInto (compose false) FeatureMode.Enabled

            Expect.isNone (registered<IExternalCompletionSink> services) "nothing a callback could drive"
            Expect.isNone (registered<IExternalHandleStore> services) "and nothing to route one with"
        }

        testCaseAsync "a push completion resolves a handed-off run before any pass, and a duplicate is a no-op"
        <| async {
            let dispatcher, companion, sink, handles = adoptPushing silentChannel
            let scope = "team-push-" + uniqueSuffix ()

            try
                let! jobId, awaiting = handOffOnce companion dispatcher scope
                let handle = awaiting.ExternalHandle.Value

                Expect.isTrue
                    (waitUntil (fun () -> (dispatcher.CredentialFor handle.HandleId).IsSome))
                    "the backend was handed a callback credential"

                match! handles.Resolve handle.HandleId with
                | Some record -> Expect.equal record.JobRunId awaiting.RunId "the handle routes to its run"
                | None -> failtest "the hand-off registered no handle"

                let! first = sink.ResolveExternal(handle, awaiting.RunId, ExternalOutcome.Succeeded "s3://out")
                Expect.equal first (ExternalResolution.Resolved "succeeded") "the completion resolved the run"

                let statusNow () =
                    runsOf companion scope jobId
                    |> List.find (fun run -> run.RunId = awaiting.RunId)
                    |> _.Status

                Expect.equal (statusNow ()) Succeeded "the run is terminal"
                Expect.equal dispatcher.PollCount 0 "with no poll"

                // A different outcome on the replay: applied, it would
                // overwrite the terminal status, so the row is the evidence.
                let! second = sink.ResolveExternal(handle, awaiting.RunId, ExternalOutcome.Cancelled)

                Expect.isTrue
                    (second = ExternalResolution.AlreadyResolved
                     || second = ExternalResolution.NoAwaitingRun)
                    $"the duplicate was refused (got %A{second})"

                Expect.equal (statusNow ()) Succeeded "and changed nothing"
            finally
                stopCompanion companion
        }

        testCaseAsync "a completion and a pass that both see one run apply its outcome once"
        <| async {
            let channel = RecordingChannel()
            let dispatcher, companion, sink, _ = adoptPushing channel
            let scope = "team-race-" + uniqueSuffix ()

            try
                let! jobId, awaiting = handOffOnce companion dispatcher scope
                let handle = awaiting.ExternalHandle.Value

                // A terminal failure dead-letters and notifies, so a second
                // application would publish a second notification.
                let failure =
                    ExternalOutcome.Failed(ExternalComputeError.terminal "the backend gave up")

                dispatcher.Resolve(handle.HandleId, failure)

                let! outcomes =
                    Async.Parallel [
                        async {
                            let! resolution = sink.ResolveExternal(handle, awaiting.RunId, failure)
                            return Some resolution
                        }
                        async {
                            do! companion.ReconcileAwaitingExternal()
                            return None
                        }
                    ]

                Expect.isTrue
                    (waitUntil (fun () ->
                        runsOf companion scope jobId
                        |> List.exists (fun run -> run.RunId = awaiting.RunId && run.Status = DeadLettered)))
                    $"the run was dead-lettered (the completion answered %A{outcomes[0]})"

                let notified = channel.Published |> List.filter (fun (s, _) -> s = scope)
                Expect.hasLength notified 1 "one dead-letter notification: the outcome was applied once"
            finally
                stopCompanion companion
        }

        testCaseAsync "a push completion finds its run behind more awaiting runs in the scope than a pass's cap"
        <| async {
            let dispatcher, companion, sink, _ = adoptPushing silentChannel
            let scope = "team-busy-" + uniqueSuffix ()
            let store = companion.JobStore :> IJobStore
            let cap = JobScheduler.ReconciliationPolicy.defaults.PerScopeCap

            try
                let! jobId, target = handOffOnce companion dispatcher scope

                // `cap` newer awaiting runs of other jobs, so the target is
                // the oldest of `cap + 1` and outside every capped read.
                for i in 1..cap do
                    let handle = {
                        target.ExternalHandle.Value with
                            HandleId = Guid.NewGuid()
                            NativeRef = $"newer-{i}"
                    }

                    let! written =
                        store.RecordRun {
                            target with
                                RunId = Guid.NewGuid()
                                JobId = Guid.NewGuid()
                                StartedAt = target.StartedAt.AddSeconds(float i)
                                ExternalHandle = Some handle
                        }

                    match written with
                    | Ok() -> ()
                    | Error e -> failtestf "seeding an awaiting run: %A" e

                let! capped = store.AwaitingExternalRuns(scope, cap)

                Expect.isFalse
                    (capped |> List.exists (fun run -> run.RunId = target.RunId))
                    "the target is past the first PerScopeCap awaiting runs"

                let! resolution =
                    sink.ResolveExternal(
                        target.ExternalHandle.Value,
                        target.RunId,
                        ExternalOutcome.Succeeded "s3://out"
                    )

                Expect.equal resolution (ExternalResolution.Resolved "succeeded") "the completion found its run"

                Expect.isTrue
                    (runsOf companion scope jobId
                     |> List.exists (fun run -> run.RunId = target.RunId && run.Status = Succeeded))
                    "and resolved it"
            finally
                stopCompanion companion
        }
    ]

/// The pack-level teardown. It is a test case rather than a silent
/// `finally` so that the shutdown is ASSERTED: a companion that refused
/// to stop is a leak this file is responsible for, and a leak nothing
/// reports is the state the pack was already in.
let private teardownTests =
    testList "QuartzJobScheduler — teardown" [
        testCaseAsync "every companion this file composed is shut down"
        <| async {
            let all = composed.ToArray()

            Expect.isNonEmpty
                all
                "nothing was composed, so this case proved nothing — the registry or the factories have drifted apart"

            for companion in all do
                do!
                    (companion :> Microsoft.Extensions.Hosting.IHostedService).StopAsync CancellationToken.None
                    |> Async.AwaitTask

            let mutable stillLive = 0

            for companion in all do
                let! status = companion.QuartzScheduler.GetStatus().AsTask() |> Async.AwaitTask

                if status <> SchedulerStatus.Shutdown then
                    stillLive <- stillLive + 1

            Expect.equal stillLive 0 $"%d{stillLive} of %d{all.Length} Quartz schedulers refused to shut down"

            for root in roots.ToArray() do
                (root :> IDisposable).Dispose()
        }
    ]

// `testSequenced` is load-bearing, not decoration: the teardown case
// above shuts down every companion in the bag, so it must not overlap a
// case still using one. The pack's runner passes `Sequenced` by default
// (see `Program.fs`), but a run with `--parallel` would otherwise
// reintroduce exactly the race this file is meant to close.
let tests =
    testSequenced
    <| testList "QuartzJobScheduler — all" [
        schedulerContractTests
        storeContractTests
        storeRestartTests
        schedulerRestartTests
        projectionTests
        zonedTests
        rangeAndNameTests
        dispatchTests
        probeTests
        handOffTests
        pushCompletionTests
        teardownTests
    ]