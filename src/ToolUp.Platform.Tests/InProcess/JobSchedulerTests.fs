module ToolUp.Platform.Tests.InProcess.JobSchedulerTests

open System
open System.IO
open System.Text
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── InProcessJobScheduler — IJobScheduler contract binding ──────
//
// Binds the `IJobScheduler` contract pack to the in-process
// scheduler over `BlobJobStore` rooted in a fresh temp directory per
// factory call. Cross-test isolation is structural — each factory
// call gets its own filesystem subtree, and two scope ids are GUID-
// suffixed.
//
// The contract pack only exercises the IJobScheduler interface
// methods (Schedule, Cancel, Disable, Enable, TriggerOnce, Get,
// ListJobs). The BackgroundService dispatch loop is NOT started —
// `BackgroundService.ExecuteAsync` is only invoked by ASP.NET Core
// hosting, and this binding never calls `StartAsync`. All the
// portability rules are about the interface shape, not the dispatch
// runtime.

/// Stub `INotificationChannel` that swallows publishes — the
/// scheduler only publishes a `SystemMessage` on dead-letter, which
/// the contract pack does not exercise.
let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async { return () }

        member _.Subscribe(_, _) = async { return Guid.NewGuid() }

        member _.Unsubscribe(_) = async { return () }
    }

/// A scheduler over a job store rooted in `dir`; the caller owns `dir`.
let private buildScheduler (dir: TempDir) =
    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let jobStore = JobStore.create storage eventStore
    let config = ServerConfig.defaults

    JobScheduler.create
        ({
            Store = jobStore
            EventStore = eventStore
            NotificationChannel = silentChannel
            Config = config
            Logger = Logger.silent
            ActivitySink = (NoOpActivitySink() :> IActivitySink)
        }
        : JobScheduler.SchedulerDeps)
        JobScheduler.SchedulerOptions.defaults

// Telemetry interface tests. Drift detection itself lives
// in the BackgroundService loop and uses `DateTime.UtcNow` directly,
// so the missed-tick edge is exercised manually per the recipe in
// `technical-guide/06-jobs-ingestion-and-diagnostics.md`. These tests
// pin the read-side contract: a fresh scheduler reports zero, the
// snapshot's `GeneratedAt` advances per call, and the
// `IJobSchedulerTelemetry` upcast succeeds (so DI registrations against
// the interface resolve at runtime).
let private telemetryTests =
    testList "InProcessJobScheduler — IJobSchedulerTelemetry" [
        test "fresh scheduler reports zero missed ticks and no last-drift" {
            let dir = TempDir.forRun "jobsched-tests"
            let scheduler = buildScheduler dir :> IJobSchedulerTelemetry
            let snap = scheduler.Snapshot()

            Expect.equal snap.TickMissedCount60Min 0 "no missed ticks at start"
            Expect.isNone snap.LastDriftMs "no last drift recorded"
            Expect.isNone snap.LastTickMissedAt "no last miss recorded"
        }

        test "consecutive snapshots advance GeneratedAt" {
            let dir = TempDir.forRun "jobsched-tests"
            let scheduler = buildScheduler dir :> IJobSchedulerTelemetry
            let first = scheduler.Snapshot()
            Clock.system.Delay(TimeSpan.FromMilliseconds 5.0) |> Async.RunSynchronously
            let second = scheduler.Snapshot()

            Expect.isGreaterThanOrEqual second.GeneratedAt first.GeneratedAt "GeneratedAt monotonic across calls"
        }

        test "InProcessJobScheduler upcasts to IJobSchedulerTelemetry" {
            let dir = TempDir.forRun "jobsched-tests"
            let scheduler = buildScheduler dir

            match (scheduler :> obj) with
            | :? IJobSchedulerTelemetry -> ()
            | _ -> failtest "scheduler does not implement IJobSchedulerTelemetry"
        }
    ]

// ─── Event-trigger catch-up watermark ────────────────────────────
//
// Exercises `RunCatchUpScan` directly (the hosted-service loop only
// wraps it in cadence) plus the `JobTriggerWatermark` cursor
// semantics. The "restart" in these tests is a fresh watermark over
// the same `LocalFileStorage` root — the cursor blob is the only
// state that survives a real process death.

type private RecordingHandler() =
    let executed = System.Collections.Concurrent.ConcurrentQueue<JobContext>()

    member _.Executed = executed |> List.ofSeq

    interface IJobHandler with
        member _.Execute ctx = async {
            executed.Enqueue ctx
            return Success
        }

// ─── Synchronisation, not timing ──────────────────────────────────────
//
// Dispatch is `Async.Start` fire-and-forget (`TriggerOnce`, the tick
// loop, catch-up replay, the external-retry continuation), so nothing
// is guaranteed durable at the moment a trigger call returns — the
// `Running` row, the handler execution, the terminal row, the
// `LastRunStatus` definition update, and the lease release land in
// that order, each strictly later than the last. One rule governs
// every assertion downstream of a dispatch (shared with
// `RoundOrchestratorTests.fs`, which lost the same bet in forge CI
// first): wait on the production path's own observable state — the run
// row, the definition, the lease — never on a wall-clock guess about
// how far the dispatch async has got. The timeout on such a wait is a
// FAILURE PATH, not a schedule: a green run never spends it, so making
// it generous costs nothing, and a run that exhausts it has genuinely
// lost the signal rather than merely been slow.

/// How often a wait re-reads the production path's state.
let private pollEvery = TimeSpan.FromMilliseconds 25.0

/// Wait until `predicate` holds over the production path's own state. The
/// wait ends the moment it holds; the backstop (`Recording.defaultBackstop`)
/// is a hang guard a loaded machine never reaches, not a schedule.
let private waitFor (predicate: unit -> bool) : bool =
    Clock.waitUntil Clock.system pollEvery Recording.defaultBackstop predicate
    |> Async.RunSynchronously

/// A negative assertion needs a window: `true` when `predicate` stayed
/// false for the whole of `window`.
let private staysFalseFor (window: TimeSpan) (predicate: unit -> bool) : bool =
    not (
        Clock.waitUntil Clock.system pollEvery window predicate
        |> Async.RunSynchronously
    )

/// Let the dispatch path settle for `window` before asserting that nothing
/// more happened (a quiet-period read, never a wait for a positive event).
let private settle (window: TimeSpan) =
    Clock.system.Delay window |> Async.RunSynchronously

/// Stop `scheduler`, waiting for every dispatch still in flight. A fixture
/// does this before it deletes the directory the scheduler's store writes
/// into: a dispatch outlives the case that started it (the case waits for
/// the handler or the run row, and the dispatch then folds the outcome into
/// the definition), and a write landing after the delete creates the
/// directory again. The stop cancels the dispatches first, so they end at
/// their next bind; the window (`Recording.defaultBackstop`) is a hang guard,
/// as a host's shutdown window is, never a schedule.
let private stopScheduler (scheduler: JobScheduler.InProcessJobScheduler) =
    use window = new Threading.CancellationTokenSource(Recording.defaultBackstop)

    scheduler.StopAsync window.Token |> Async.AwaitTask |> Async.RunSynchronously

/// The catch-up fixture: a scheduler over a store rooted in a directory the
/// fixture owns. Disposing it stops the scheduler (`stopScheduler`), then
/// deletes the directory.
type private CatchUpFixture = {
    Dir: TempDir
    Storage: IBlobStorage
    EventStore: IEventStore
    Scheduler: JobScheduler.InProcessJobScheduler
    Watermark: JobTriggerWatermark.JobTriggerWatermark
} with

    interface IDisposable with
        member fixture.Dispose() =
            try
                stopScheduler fixture.Scheduler
            finally
                (fixture.Dir :> IDisposable).Dispose()

/// A catch-up fixture over a fresh directory; dispose it to stop the
/// scheduler and delete the directory.
let private catchUpFixture () : CatchUpFixture =
    let dir = TempDir.create "jobsched-catchup"
    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let jobStore = JobStore.create storage eventStore

    let config = {
        ServerConfig.defaults with
            JobScheduler = InProcessJobScheduler
            EventTriggerCatchUp = true
    }

    let watermark = JobTriggerWatermark.JobTriggerWatermark(storage, Logger.silent)

    let scheduler =
        JobScheduler.create
            ({
                Store = jobStore
                EventStore = eventStore
                NotificationChannel = silentChannel
                Config = config
                Logger = Logger.silent
                ActivitySink = (NoOpActivitySink() :> IActivitySink)
            }
            : JobScheduler.SchedulerDeps)
            {
                JobScheduler.SchedulerOptions.defaults with
                    TriggerWatermark = Some watermark
            }

    {
        Dir = dir
        Storage = storage
        EventStore = eventStore
        Scheduler = scheduler
        Watermark = watermark
    }

let private scheduleOnEventJob
    (scheduler: IJobScheduler)
    (handler: IJobHandler)
    (scope: string)
    (eventType: string)
    : unit =
    scheduler.RegisterHandler("catchup-test-handler", handler)

    let registration: JobRegistration = {
        ScopeId = scope
        Handler = "catchup-test-handler"
        Payload = ""
        Trigger = OnEvent eventType
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = Minute
        CreatedBy = "test"
        Tags = Map.empty
    }

    match scheduler.Schedule registration |> Async.RunSynchronously with
    | Ok _ -> ()
    | Error e -> failtestf "schedule failed: %A" e

let private eventAt (scope: string) (eventType: string) (occurredAt: DateTime) : ModuleEvent = {
    Events.create scope "test.module" eventType "{}" with
        OccurredAt = occurredAt
}

let private freshScope () =
    "catchup-" + Guid.NewGuid().ToString("N").Substring(0, 8)

let private catchUpTests =
    testList "InProcessJobScheduler — event-trigger catch-up (Phase 598)" [
        test "cursor isAfter orders by OccurredAt with Id tie-break" {
            let t = DateTime.UtcNow
            let cursorId = Guid.NewGuid()

            let cursor: JobTriggerWatermark.JobTriggerCursor = {
                LastDispatchedAt = t
                LastDispatchedEventId = cursorId
            }

            let older = eventAt "s" "e" (t.AddSeconds -1.0)
            let newer = eventAt "s" "e" (t.AddSeconds 1.0)
            let cursorOwn = { eventAt "s" "e" t with Id = cursorId }

            Expect.isFalse (JobTriggerWatermark.JobTriggerCursor.isAfter cursor older) "older event is not after"
            Expect.isTrue (JobTriggerWatermark.JobTriggerCursor.isAfter cursor newer) "newer event is after"

            Expect.isFalse
                (JobTriggerWatermark.JobTriggerCursor.isAfter cursor cursorOwn)
                "cursor's own event is not after"
        }

        test "watermark advance is monotonic and round-trips through flush + load" {
            use fixture = catchUpFixture ()

            let storage, _, _, watermark =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()
            let newer = eventAt scope "e" DateTime.UtcNow
            let older = eventAt scope "e" (DateTime.UtcNow.AddMinutes -5.0)

            watermark.Advance newer
            watermark.Advance older

            match watermark.TryGet scope with
            | Some c -> Expect.equal c.LastDispatchedEventId newer.Id "kept the max under out-of-order advance"
            | None -> failtest "cursor missing after advance"

            watermark.FlushDirty() |> Async.RunSynchronously

            // Fresh instance over the same storage = restarted process.
            let reloaded = JobTriggerWatermark.JobTriggerWatermark(storage, Logger.silent)

            match reloaded.LoadPersisted scope |> Async.RunSynchronously with
            | JobTriggerWatermark.Loaded c -> Expect.equal c.LastDispatchedEventId newer.Id "cursor round-tripped"
            | other -> failtestf "expected Loaded, got %A" other
        }

        test "corrupt cursor blob loads as Unreadable, never Missing" {
            use fixture = catchUpFixture ()

            let storage, _, _, watermark =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()

            storage.Upload("_platform", $"job-triggers/{scope}.cursor", Encoding.UTF8.GetBytes "not-json{")
            |> Async.RunSynchronously
            |> ignore

            match watermark.LoadPersisted scope |> Async.RunSynchronously with
            | JobTriggerWatermark.Unreadable _ -> ()
            | other -> failtestf "expected Unreadable, got %A" other
        }

        test "startup scan dispatches the actual missed event past the persisted cursor" {
            use fixture = catchUpFixture ()

            let _, eventStore, scheduler, watermark =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()
            let handler = RecordingHandler()
            scheduleOnEventJob (scheduler :> IJobScheduler) handler scope "inventory.moved"

            // A prior session's cursor, 10 minutes back.
            watermark.Advance(eventAt scope "seed" (DateTime.UtcNow.AddMinutes -10.0))
            watermark.FlushDirty() |> Async.RunSynchronously

            // Durably written, never notified — the crash window.
            let missed = eventAt scope "inventory.moved" (DateTime.UtcNow.AddMinutes -2.0)
            EventStore.writeOrRaise eventStore missed |> Async.RunSynchronously

            scheduler.RunCatchUpScan true |> Async.RunSynchronously

            Expect.isTrue (waitFor (fun () -> handler.Executed.Length >= 1)) "missed trigger dispatched"

            match (handler.Executed |> List.head).TriggerSource with
            | ScheduledByEvent(et, id) ->
                Expect.equal et "inventory.moved" "replay carries the real event type"
                Expect.equal id missed.Id "replay carries the real event id"
            | other -> failtestf "expected ScheduledByEvent, got %A" other
        }

        test "first enable seeds the cursor to now and replays no history" {
            use fixture = catchUpFixture ()

            let storage, eventStore, scheduler, _ =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()
            let handler = RecordingHandler()
            scheduleOnEventJob (scheduler :> IJobScheduler) handler scope "inventory.moved"

            // Pre-feature history that already fired live (or never will).
            EventStore.writeOrRaise eventStore (eventAt scope "inventory.moved" (DateTime.UtcNow.AddMinutes -10.0))
            |> Async.RunSynchronously

            scheduler.RunCatchUpScan true |> Async.RunSynchronously

            Expect.isTrue
                (staysFalseFor (TimeSpan.FromMilliseconds 1500.0) (fun () -> handler.Executed.Length >= 1))
                "history not replayed"

            let reloaded = JobTriggerWatermark.JobTriggerWatermark(storage, Logger.silent)

            match reloaded.LoadPersisted scope |> Async.RunSynchronously with
            | JobTriggerWatermark.Loaded c ->
                Expect.isGreaterThan
                    c.LastDispatchedAt
                    (DateTime.UtcNow.AddMinutes -1.0)
                    "seed cursor persisted at (approximately) now"
            | other -> failtestf "expected a persisted seed cursor, got %A" other
        }

        test "events behind the cursor beyond the overlap window are not replayed" {
            use fixture = catchUpFixture ()

            let _, eventStore, scheduler, watermark =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()
            let handler = RecordingHandler()
            scheduleOnEventJob (scheduler :> IJobScheduler) handler scope "inventory.moved"

            // Already-dispatched event 10 minutes back; cursor advanced
            // 5 minutes back — the event sits well past the 30s overlap.
            EventStore.writeOrRaise eventStore (eventAt scope "inventory.moved" (DateTime.UtcNow.AddMinutes -10.0))
            |> Async.RunSynchronously

            watermark.Advance(eventAt scope "seed" (DateTime.UtcNow.AddMinutes -5.0))
            watermark.FlushDirty() |> Async.RunSynchronously

            scheduler.RunCatchUpScan true |> Async.RunSynchronously

            Expect.isTrue
                (staysFalseFor (TimeSpan.FromMilliseconds 1500.0) (fun () -> handler.Executed.Length >= 1))
                "already-dispatched event not replayed"
        }

        test "sweep dispatches settled events past the in-memory cursor and skips fresh ones" {
            use fixture = catchUpFixture ()

            let _, eventStore, scheduler, watermark =
                fixture.Storage, fixture.EventStore, fixture.Scheduler, fixture.Watermark

            let scope = freshScope ()
            let handler = RecordingHandler()
            scheduleOnEventJob (scheduler :> IJobScheduler) handler scope "sweep.event"

            watermark.Seed(scope, JobTriggerWatermark.JobTriggerCursor.at (DateTime.UtcNow.AddMinutes -10.0), false)

            // Dropped by the live hook, older than the settle window.
            let settled = eventAt scope "sweep.event" (DateTime.UtcNow.AddMinutes -2.0)
            EventStore.writeOrRaise eventStore settled |> Async.RunSynchronously

            // Too fresh — its notify may still be in flight.
            let fresh = eventAt scope "sweep.event" (DateTime.UtcNow.AddSeconds -5.0)
            EventStore.writeOrRaise eventStore fresh |> Async.RunSynchronously

            scheduler.RunCatchUpScan false |> Async.RunSynchronously

            Expect.isTrue (waitFor (fun () -> handler.Executed.Length >= 1)) "settled event dispatched"
            settle (TimeSpan.FromMilliseconds 500.0)

            let dispatchedIds =
                handler.Executed
                |> List.map (fun ctx ->
                    match ctx.TriggerSource with
                    | ScheduledByEvent(_, id) -> id
                    | other -> failtestf "expected ScheduledByEvent, got %A" other)

            Expect.equal dispatchedIds [ settled.Id ] "exactly the settled event, not the fresh one"
        }

        test "a fixture disposed while its dispatch still runs leaves no directory behind" {
            let started = new Threading.ManualResetEventSlim(false)

            let slow =
                { new IJobHandler with
                    member _.Execute _ = async {
                        started.Set()
                        do! Async.Sleep 500
                        return Success
                    }
                }

            let fixture = catchUpFixture ()
            let path = fixture.Dir.Path
            let scheduler = fixture.Scheduler :> IJobScheduler
            let scope = freshScope ()
            scheduler.RegisterHandler("catchup-slow-handler", slow)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "catchup-slow-handler"
                Payload = ""
                Trigger = Manual
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "test"
                Tags = Map.empty
            }

            let jobId =
                match scheduler.Schedule registration |> Async.RunSynchronously with
                | Ok outcome -> ScheduleOutcome.jobId outcome
                | Error e -> failtestf "schedule failed: %A" e

            match scheduler.TriggerOnce(scope, jobId, UserId "test") |> Async.RunSynchronously with
            | Ok() -> ()
            | Error e -> failtestf "TriggerOnce: %A" e

            Expect.isTrue (started.Wait(TimeSpan.FromSeconds 60.0)) "the dispatch reached the handler"
            (fixture :> IDisposable).Dispose()

            // The handler would have returned, and its dispatch written the
            // run, well inside this window.
            Expect.isTrue
                (staysFalseFor (TimeSpan.FromMilliseconds 1500.0) (fun () -> Directory.Exists path))
                "nothing wrote into the directory after the fixture deleted it"
        }
    ]

// ─── External hand-off + reconciliation ──────────────────────────
//
// `JobResult.HandedOff` and the reconciliation pass that owns the run
// afterwards. The "restart" here is the same device the catch-up tests
// use — a fresh scheduler instance over the same `LocalFileStorage`
// root — because the persisted run row and its `ExternalHandle` are the
// only state that survives a real process death, and that is exactly
// what 319.D is about.
//
// Reconciliation is driven through `ReconcileAwaitingExternal()` rather
// than the tick loop, for the same reason the catch-up tests call
// `RunCatchUpScan` directly: `BackgroundService.ExecuteAsync` is only
// started by ASP.NET Core hosting, and waiting for a wall-clock minute
// boundary per assertion is not a test.

/// A programmable `IExternalComputeDispatcher`. Counts `Submit` calls,
/// hands out a fresh handle each time, and reports whatever outcome the
/// test last set.
///
/// **It deliberately does NOT deduplicate by idempotency key.** The
/// 319.E guard under test is the *scheduler's*: it must refuse to
/// re-enter a handler whose hand-off is still outstanding. A fake that
/// deduped would return the existing handle and make the submit count 1
/// whether or not the guard exists — the test would pass against a
/// scheduler with no guard at all. The dispatcher's own dedup is the
/// separate second line of defence, exercised by its own test below.
type private FakeExternalDispatcher(backend: string) =
    let submits = System.Collections.Concurrent.ConcurrentQueue<ExternalWorkSpec>()
    let mutable polls = 0
    let mutable outcome = ExternalOutcome.Pending

    member _.SubmitCount = submits.Count
    member _.Submitted = submits |> List.ofSeq
    member _.PollCount = polls

    /// What the next `Poll` reports. Terminal outcomes drive
    /// reconciliation; `Pending` / `Running` leave the run awaiting.
    member _.SetOutcome(o: ExternalOutcome) = outcome <- o

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = backend

        member _.Submit(_scopeId: string, spec: ExternalWorkSpec) = async {
            submits.Enqueue spec

            return
                Ok {
                    HandleId = Guid.NewGuid()
                    Backend = backend
                    ScopeId = _scopeId
                    NativeRef = $"native-{submits.Count}"
                    SubmittedAt = DateTime.UtcNow
                }
        }

        member _.Poll(_handle: ExternalHandle) = async {
            polls <- polls + 1
            return outcome
        }

        member _.Cancel(_handle: ExternalHandle) = async { return () }

/// A dispatcher that honours `ExternalWorkSpec.Idempotency` the way the
/// dispatcher contract says a backend SHOULD — returning the existing
/// handle rather than starting the work twice.
type private DedupingExternalDispatcher() =
    let byKey =
        System.Collections.Concurrent.ConcurrentDictionary<string, ExternalHandle>()

    let mutable submitCalls = 0

    member _.SubmitCallCount = submitCalls
    member _.DistinctHandles = byKey.Count

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = "deduping"

        member _.Submit(scopeId: string, spec: ExternalWorkSpec) = async {
            submitCalls <- submitCalls + 1

            let mint () = {
                HandleId = Guid.NewGuid()
                Backend = "deduping"
                ScopeId = scopeId
                NativeRef = Guid.NewGuid().ToString("N")
                SubmittedAt = DateTime.UtcNow
            }

            match spec.Idempotency with
            | None -> return Ok(mint ())
            | Some key -> return Ok(byKey.GetOrAdd(key, (fun _ -> mint ())))
        }

        member _.Poll(_handle) = async { return ExternalOutcome.Pending }
        member _.Cancel(_handle) = async { return () }

/// A handler that submits to the dispatcher and hands off — the whole
/// shape the external hand-off exists to make viable. Records the `Attempt` of every
/// invocation, which is how the tests prove attempts are not
/// double-counted.
type private HandOffHandler(dispatcher: IExternalComputeDispatcher, idempotencyKey: string option) =
    let attempts = Recording<int>()

    member _.Attempts = attempts.Snapshot()

    /// Block until the handler has been entered `count` times: a wait on the
    /// dispatch itself, which wakes at the attempt that satisfies it.
    member _.WaitForAttempts(count: int) = Recording.waitForCount count attempts

    interface IJobHandler with
        member _.Execute ctx = async {
            attempts.Add ctx.Attempt

            // Built through the smart constructor, never a record
            // literal — the spec gains fields over time and a literal
            // here would break on the next one.
            let spec =
                let base' = ExternalWorkSpec.create "train-forecast" ctx.Payload

                match idempotencyKey with
                | Some k -> ExternalWorkSpec.withIdempotency k base'
                | None -> base'

            match! dispatcher.Submit(ctx.ScopeId, spec) with
            | Ok handle -> return HandedOff handle
            | Error e when e.Retriable -> return TransientFailure e.Message
            | Error e -> return PermanentFailure e.Message
        }

/// Captures `SystemMessage` publishes so the dead-letter notification
/// can be asserted present (a failure) or absent (a cancellation).
type private RecordingChannel() =
    let published =
        System.Collections.Concurrent.ConcurrentQueue<string * Notification>()

    member _.Published = published |> List.ofSeq

    interface INotificationChannel with
        member _.Publish(scope, notification) = async { published.Enqueue((scope, notification)) }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }

/// Disposing the fixture stops its scheduler (`stopScheduler`), then deletes
/// its directory. Two fixtures built over one directory (the restart device)
/// share it, and disposing either deletes it.
type private HandoffFixture = {
    Dir: TempDir
    Store: IJobStore
    EventStore: IEventStore
    Channel: RecordingChannel
    Lock: IDistributedLock
    Scheduler: JobScheduler.InProcessJobScheduler
} with

    interface IDisposable with
        member fixture.Dispose() =
            try
                stopScheduler fixture.Scheduler
            finally
                (fixture.Dir :> IDisposable).Dispose()

/// Construct a scheduler wired to `dispatcher` over `dir`. Passing an
/// explicit `IDistributedLock` (rather than letting the scheduler default
/// to the process-wide `InProcessDistributedLock.shared`) keeps the lease
/// assertions below about THIS scheduler and nothing else in the pack.
let private buildHandoffAt (dir: TempDir) (dispatcher: IExternalComputeDispatcher) : HandoffFixture =
    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let jobStore = JobStore.create storage eventStore
    let channel = RecordingChannel()
    let lck = InProcessDistributedLock.create ()

    let scheduler =
        JobScheduler.create
            ({
                Store = jobStore
                EventStore = eventStore
                NotificationChannel = channel
                Config = ServerConfig.defaults
                Logger = Logger.silent
                ActivitySink = NoOpActivitySink() :> IActivitySink
            }
            : JobScheduler.SchedulerDeps)
            {
                JobScheduler.SchedulerOptions.defaults with
                    DistributedLock = Some lck
                    ExternalDispatcher = Some dispatcher
            }

    {
        Dir = dir
        Store = jobStore
        EventStore = eventStore
        Channel = channel
        Lock = lck
        Scheduler = scheduler
    }

let private buildHandoff (dispatcher: IExternalComputeDispatcher) : HandoffFixture =
    buildHandoffAt (TempDir.forRun "jobsched-handoff") dispatcher

/// Register `handler` and schedule a `Manual` job, so dispatch happens
/// exactly when the test calls `TriggerOnce` — no wall-clock dependency.
/// Zero backoff so a retry sequence does not sleep through the run.
let private scheduleManualJob (fixture: HandoffFixture) (handler: IJobHandler) (maxAttempts: int) : string * JobId =
    let scheduler = fixture.Scheduler :> IJobScheduler
    let scope = "handoff-" + Guid.NewGuid().ToString("N").Substring(0, 8)
    scheduler.RegisterHandler("handoff-handler", handler)

    let registration: JobRegistration = {
        ScopeId = scope
        Handler = "handoff-handler"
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
        CreatedBy = "test"
        Tags = Map.empty
    }

    match scheduler.Schedule registration |> Async.RunSynchronously with
    | Ok(Scheduled jobId | Coalesced jobId) -> scope, jobId
    | Error e -> failtestf "schedule failed: %A" e

let private triggerOnce (fixture: HandoffFixture) (scope: string) (jobId: JobId) =
    match
        (fixture.Scheduler :> IJobScheduler).TriggerOnce(scope, jobId, UserId "test")
        |> Async.RunSynchronously
    with
    | Ok() -> ()
    | Error e -> failtestf "TriggerOnce failed: %A" e

/// The newest run row for a job, or `None`.
let private latestRun (fixture: HandoffFixture) (scope: string) (jobId: JobId) : JobRun option =
    fixture.Store.GetRecentRuns(scope, jobId, 20)
    |> Async.RunSynchronously
    |> List.tryHead

let private runStatusIs (fixture: HandoffFixture) scope jobId (status: JobRunStatus) () =
    match latestRun fixture scope jobId with
    | Some r -> r.Status = status
    | None -> false

/// The newest run is awaiting AND listed by `AwaitingExternalRuns`, the
/// index `ReconcileAwaitingExternal` reads. The awaiting row is written
/// before the index, so a reconcile synchronised only on the row can find
/// nothing to poll and dispatch nothing: wait on what the reconcile reads.
let private awaitingIndexed (fixture: HandoffFixture) scope jobId () =
    match latestRun fixture scope jobId with
    | Some run when run.Status = AwaitingExternal ->
        fixture.Store.AwaitingExternalRuns(scope, 50)
        |> Async.RunSynchronously
        |> List.exists (fun awaiting -> awaiting.RunId = run.RunId)
    | _ -> false

let private eventTypes (fixture: HandoffFixture) (scope: string) =
    fixture.EventStore.ReadAll scope
    |> Async.RunSynchronously
    |> List.map _.EventType

/// Hand off and settle: trigger the job, wait for the run to reach
/// `AwaitingExternal`, wait for the dispatch async to finish its tail,
/// and return the awaiting run.
///
/// The second wait is load-bearing: the awaiting ROW is the dispatch
/// async's FIRST durable write in the `HandedOff` arm, and the handle
/// registration, the `JobExternalHandedOff` event, and the
/// `LastRunStatus` definition update all land after it — so a caller
/// synchronised only on the row races everything else it might assert
/// on. The definition update is the dispatch's last store write;
/// observing it means every earlier write is durable too.
let private handOffAndSettle (fixture: HandoffFixture) scope jobId : JobRun =
    triggerOnce fixture scope jobId

    Expect.isTrue (waitFor (runStatusIs fixture scope jobId AwaitingExternal)) "the run reached AwaitingExternal"

    Expect.isTrue
        (waitFor (fun () ->
            fixture.Store.Get(scope, jobId)
            |> Async.RunSynchronously
            |> Option.exists (fun j -> j.LastRunStatus = Some AwaitingExternal)))
        "the dispatch finished settling the hand-off (definition updated)"

    Expect.isTrue (waitFor (awaitingIndexed fixture scope jobId)) "the awaiting run is listed for reconciliation"

    (latestRun fixture scope jobId).Value

let private reconcile (fixture: HandoffFixture) =
    fixture.Scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously

let private handoffTests =
    testList "InProcessJobScheduler — external hand-off (Phase 319)" [

        test "319.A/B — HandedOff parks the run in AwaitingExternal with the handle persisted" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let scope, jobId = scheduleManualJob fixture handler 3

            let run = handOffAndSettle fixture scope jobId

            Expect.equal run.Status AwaitingExternal "run status"
            Expect.equal run.Attempt 1 "first attempt"

            // Open, not completed. A duration stamped here would read as
            // a finished attempt that took as long as `Submit`.
            Expect.isNone run.CompletedAt "an awaiting run has not completed"
            Expect.isNone run.DurationMs "an awaiting run has no duration yet"
            Expect.isNone run.Error "a hand-off is not a failure"

            match run.ExternalHandle with
            | None -> failtest "the handle was not persisted on the run"
            | Some h ->
                Expect.equal h.Backend "gpu-pool" "handle records the accepting backend"
                Expect.equal h.ScopeId scope "handle carries the submitting scope (GP 4)"
                Expect.equal h.NativeRef "native-1" "handle carries the backend's opaque token"

            // The definition reflects the awaiting state without
            // counting it as a failure.
            let job = fixture.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.LastRunStatus (Some AwaitingExternal) "definition records AwaitingExternal"
            Expect.equal job.ConsecutiveFailures 0 "a hand-off does not consume the failure budget"

            let events = eventTypes fixture scope

            Expect.contains events "JobExternalHandedOff" "the hand-off event was emitted"

            // Controls: a hand-off is neither a completion nor a
            // failure, and must not present as one.
            Expect.isFalse (events |> List.contains "JobCompleted") "no premature JobCompleted"
            Expect.isFalse (events |> List.contains "JobFailed") "no JobFailed"
            Expect.isFalse (events |> List.contains "JobDeadLettered") "no JobDeadLettered"
            Expect.isEmpty fixture.Channel.Published "no notification for a hand-off"
        }

        test "319.B — the hand-off releases the dispatch lease immediately (the slot is freed)" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let scope, jobId = scheduleManualJob fixture handler 3

            handOffAndSettle fixture scope jobId |> ignore

            // This is the acceptance criterion made observable. The
            // scheduler's occupancy for a job IS its per-JobId dispatch
            // lease, held across the whole retry loop — so a handler that
            // blocked-and-polled (the pre-319 workaround) would hold this
            // lock for the entire remote duration. That the lock is free
            // while the run is still AwaitingExternal is precisely what
            // "frees its scheduler slot immediately" means here.
            let lockId = sprintf "toolup:job-dispatch:%O" jobId

            // The dispatch async releases the lease in its `finally`,
            // strictly AFTER the definition update `handOffAndSettle`
            // synchronised on — so a one-shot `TryAcquire` here is a
            // wall-clock bet on the last sliver of the dispatch tail.
            // Poll instead: a green run acquires within a tick or two,
            // while the defect this test exists for (a scheduler
            // holding the lease across the whole external await, the
            // pre-319 blocked-and-polled shape) never releases it and
            // spends the full failure timeout.
            let mutable acquired: Lease option = None

            Expect.isTrue
                (waitFor (fun () ->
                    acquired <-
                        fixture.Lock.TryAcquire(lockId, TimeSpan.FromSeconds 5.0)
                        |> Async.RunSynchronously

                    acquired.IsSome))
                "the dispatch lease frees once the hand-off settles"

            match acquired with
            | Some lease ->
                fixture.Lock.Release lease |> Async.RunSynchronously

                // ...and the run really is still awaiting, so the free
                // lease is not just "the work finished".
                Expect.equal
                    (latestRun fixture scope jobId |> Option.map _.Status)
                    (Some AwaitingExternal)
                    "the run is still awaiting while its slot is free"
            | None -> failtest "the dispatch lease is still held while the run awaits external compute"
        }

        test "319.C — Succeeded reconciles to JobCompleted, identically to an in-process success" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let scope, jobId = scheduleManualJob fixture handler 3

            let awaiting = handOffAndSettle fixture scope jobId

            dispatcher.SetOutcome(ExternalOutcome.Succeeded "s3://results/run-1.parquet")
            reconcile fixture

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.RunId awaiting.RunId "the SAME run went terminal — not a new row"
            Expect.equal run.Status Succeeded "run succeeded"
            Expect.isSome run.CompletedAt "terminal run is stamped completed"
            Expect.isSome run.DurationMs "terminal run has a duration"
            Expect.isNone run.Error "success carries no error"

            Expect.equal
                (run.ExternalHandle |> Option.map _.NativeRef)
                (Some "native-1")
                "the handle is retained on the terminal row for audit"

            let job = fixture.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.LastRunStatus (Some Succeeded) "definition records success"
            Expect.equal job.ConsecutiveFailures 0 "failure budget reset"
            Expect.isNone job.LastRunError "no error recorded"

            let events = eventTypes fixture scope
            Expect.contains events "JobCompleted" "the standard completion event fired"

            Expect.contains
                events
                "JobExternalReconciled"
                "the external companion event fired alongside it (carrying the result ref)"

            Expect.isEmpty fixture.Channel.Published "success publishes no notification"

            // The run left the awaiting set, so it is not re-polled
            // forever. Without this the scheduler would poll a finished
            // handle on every tick for the life of the deployment.
            let stillAwaiting =
                fixture.Store.AwaitingExternalRuns(scope, 100) |> Async.RunSynchronously

            Expect.isEmpty stillAwaiting "the reconciled run left the awaiting set"

            let pollsAfterFirst = dispatcher.PollCount
            reconcile fixture
            Expect.equal dispatcher.PollCount pollsAfterFirst "a second pass does not re-poll a resolved handle"
        }

        test "319.C — Pending/Running leaves the run awaiting and writes nothing" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let scope, jobId = scheduleManualJob fixture handler 3

            let awaiting = handOffAndSettle fixture scope jobId

            // Default outcome is Pending; then explicitly Running.
            reconcile fixture
            dispatcher.SetOutcome(ExternalOutcome.Running(Some 0.4))
            reconcile fixture

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.Status AwaitingExternal "still awaiting after two non-terminal polls"
            Expect.equal run.RunId awaiting.RunId "same run"
            Expect.isNone run.CompletedAt "not completed"

            Expect.isTrue (dispatcher.PollCount >= 2) "the handle was actually polled (the probe is live)"

            let events = eventTypes fixture scope

            Expect.isFalse
                (events |> List.contains "JobExternalReconciled")
                "a non-terminal poll emits no reconciliation event"

            Expect.equal
                (fixture.Store.AwaitingExternalRuns(scope, 100)
                 |> Async.RunSynchronously
                 |> List.length)
                1
                "the run remains in the awaiting set for the next tick"
        }

        test "319.C — a non-retriable Failed dead-letters immediately, skipping remaining attempts" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            // Three attempts available — none of which may be used.
            let scope, jobId = scheduleManualJob fixture handler 3

            handOffAndSettle fixture scope jobId |> ignore

            dispatcher.SetOutcome(ExternalOutcome.Failed(ExternalComputeError.terminal "malformed payload"))

            reconcile fixture

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.Status DeadLettered "terminal backend failure dead-letters"
            Expect.equal run.Attempt 1 "on the first attempt — remaining retries are SKIPPED, not exhausted"

            Expect.equal
                (run.Error |> Option.map (fun e -> e.Contains "malformed payload"))
                (Some true)
                "the backend's message is preserved"

            let job = fixture.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.LastRunStatus (Some DeadLettered) "definition records the dead-letter"
            Expect.equal job.ConsecutiveFailures 1 "the failure budget was consumed once, not three times"

            let events = eventTypes fixture scope
            Expect.contains events "JobDeadLettered" "the standard dead-letter event fired"

            // The `Warning` notification is part of "identical to an
            // in-process failure".
            match fixture.Channel.Published with
            | [ (s, SystemMessage(level, text)) ] ->
                Expect.equal s scope "notification published to the job's scope"
                Expect.equal level SystemMessageLevel.Warning "dead-letter notifies at Warning"
                Expect.stringContains text "handoff-handler" "the notification names the handler"
            | other -> failtestf "expected exactly one Warning SystemMessage, got %A" other

            // Control: the handler was entered ONCE. A dead-letter that
            // re-dispatched would show two.
            Expect.equal handler.Attempts [ 1 ] "the handler was not re-entered"
            Expect.equal dispatcher.SubmitCount 1 "and nothing was re-submitted"
        }

        test "319.C — a retriable Failed continues the SAME retry sequence, then dead-letters" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let maxAttempts = 3
            let scope, jobId = scheduleManualJob fixture handler maxAttempts

            handOffAndSettle fixture scope jobId |> ignore
            Expect.equal handler.Attempts [ 1 ] "attempt 1 handed off"

            dispatcher.SetOutcome(ExternalOutcome.Failed(ExternalComputeError.retriable "backend saturated"))

            // Round 1: attempt 1 failed retriably → attempt 2 dispatched
            // and hands off again.
            reconcile fixture

            Expect.isTrue (handler.WaitForAttempts 2) "the retriable failure re-dispatched the job"

            Expect.isTrue (waitFor (awaitingIndexed fixture scope jobId)) "attempt 2 handed off in turn"

            Expect.equal handler.Attempts [ 1; 2 ] "attempt NUMBER advanced — the counter continued, it did not reset"

            // Round 2: attempt 2 fails retriably → attempt 3.
            reconcile fixture
            Expect.isTrue (handler.WaitForAttempts 3) "attempt 3 dispatched"

            Expect.isTrue (waitFor (awaitingIndexed fixture scope jobId)) "attempt 3 handed off"

            Expect.equal handler.Attempts [ 1; 2; 3 ] "three attempts, numbered 1..3"

            // Round 3: attempt 3 == MaxAttempts, so the budget is spent
            // and a retriable failure now dead-letters.
            reconcile fixture

            Expect.isTrue
                (waitFor (runStatusIs fixture scope jobId DeadLettered))
                "the retry budget is spent — dead-letter"

            settle (TimeSpan.FromMilliseconds 400.0)

            // THE assertion of this test. A reconciliation that restarted
            // the retry loop at attempt 1 would keep re-submitting
            // forever and never reach a dead-letter: MaxAttempts² and
            // rising. Exactly `maxAttempts` submissions is the proof that
            // attempts are not double-counted.
            Expect.equal
                handler.Attempts
                [ 1; 2; 3 ]
                "the handler was entered exactly MaxAttempts times across the whole external retry sequence"

            Expect.equal dispatcher.SubmitCount maxAttempts "one external submission per attempt — no more"

            let job = fixture.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.ConsecutiveFailures 1 "one dead-letter, so one consecutive failure"

            Expect.isEmpty
                (fixture.Store.AwaitingExternalRuns(scope, 100) |> Async.RunSynchronously)
                "nothing left awaiting"
        }

        test "319.C — a retriable Failed with no attempts left dead-letters rather than retrying" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            // One attempt only: the hand-off consumed it.
            let scope, jobId = scheduleManualJob fixture handler 1

            handOffAndSettle fixture scope jobId |> ignore

            dispatcher.SetOutcome(ExternalOutcome.Failed(ExternalComputeError.retriable "still saturated"))
            reconcile fixture

            Expect.isTrue (waitFor (runStatusIs fixture scope jobId DeadLettered)) "retriable + no budget = dead-letter"

            settle (TimeSpan.FromMilliseconds 400.0)
            Expect.equal handler.Attempts [ 1 ] "no re-dispatch beyond MaxAttempts"
            Expect.equal dispatcher.SubmitCount 1 "no second submission"
        }

        test "319.C — Cancelled is terminal but not a failure" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, None)
            let scope, jobId = scheduleManualJob fixture handler 3

            handOffAndSettle fixture scope jobId |> ignore

            dispatcher.SetOutcome ExternalOutcome.Cancelled
            reconcile fixture

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.Status ExternallyCancelled "the attempt is externally cancelled"
            Expect.isSome run.CompletedAt "terminal"
            Expect.isNone run.Error "a cancellation is not an error"

            let job = fixture.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.LastRunStatus (Some ExternallyCancelled) "definition records the cancellation"

            // The distinction that matters: a cancel must not push the
            // job toward an auto-disable threshold, and must not page
            // anyone.
            Expect.equal job.ConsecutiveFailures 0 "a cancellation does NOT bump ConsecutiveFailures"
            Expect.isEmpty fixture.Channel.Published "a cancellation raises no dead-letter notification"

            let events = eventTypes fixture scope
            Expect.contains events "JobExternalReconciled" "the reconciliation event fired"
            Expect.isFalse (events |> List.contains "JobDeadLettered") "no dead-letter event"
            Expect.isFalse (events |> List.contains "JobCompleted") "and no completion event"

            Expect.isEmpty
                (fixture.Store.AwaitingExternalRuns(scope, 100) |> Async.RunSynchronously)
                "the cancelled run left the awaiting set"
        }

        test "319.D — a handle persisted before a restart is polled to completion after it" {
            let dir = TempDir.forRun "jobsched-restart"

            // ─── Instance 1: submit and hand off. ───
            let dispatcher1 = FakeExternalDispatcher("gpu-pool")
            let first = buildHandoffAt dir dispatcher1
            let handler1 = HandOffHandler(dispatcher1, None)
            let scope, jobId = scheduleManualJob first handler1 3
            let awaiting = handOffAndSettle first scope jobId
            let handleId = awaiting.ExternalHandle.Value.HandleId

            // ─── The restart. A brand-new scheduler, a brand-new
            // dispatcher instance, a brand-new job store — sharing only
            // the blob root, which is all a real process death leaves
            // behind. Nothing is carried over in memory: instance 1's
            // handler is never registered on instance 2, so if the
            // handle were not durable there would be nothing at all to
            // resume from. ───
            let dispatcher2 = FakeExternalDispatcher("gpu-pool")
            let second = buildHandoffAt dir dispatcher2

            // The store on the new instance can see the awaiting run and
            // its handle — the precondition reconciliation depends on.
            let recovered =
                second.Store.AwaitingExternalRuns(scope, 100) |> Async.RunSynchronously

            Expect.equal recovered.Length 1 "the restarted instance finds the awaiting run"

            Expect.equal
                (recovered.Head.ExternalHandle |> Option.map _.HandleId)
                (Some handleId)
                "and the persisted handle survived the restart intact"

            dispatcher2.SetOutcome(ExternalOutcome.Succeeded "s3://results/after-restart.parquet")
            reconcile second

            Expect.isTrue (dispatcher2.PollCount >= 1) "the restarted instance actually polled the recovered handle"

            let run = (latestRun second scope jobId).Value
            Expect.equal run.RunId awaiting.RunId "the pre-restart run is the one that completed"
            Expect.equal run.Status Succeeded "resumed mid-await and reached Succeeded"

            let job = second.Store.Get(scope, jobId) |> Async.RunSynchronously |> Option.get
            Expect.equal job.LastRunStatus (Some Succeeded) "the definition reflects the completion"

            // Control: the restarted instance did NOT re-run the work. A
            // recovery implemented as "re-dispatch the handler" would
            // show a submission here — and would have launched a second
            // GPU job.
            Expect.equal dispatcher2.SubmitCount 0 "recovery polled the existing handle; it re-submitted nothing"
        }

        test "319.E — a dispatch while a hand-off is outstanding does not submit twice" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let handler = HandOffHandler(dispatcher, Some "daily-fit")
            let scope, jobId = scheduleManualJob fixture handler 3

            handOffAndSettle fixture scope jobId |> ignore
            Expect.equal dispatcher.SubmitCount 1 "one submission so far"

            // The window this guard exists for: the job is triggered
            // again (a cron interval elapsing, a restart's recovery
            // re-queue, an admin re-trigger) while the external work is
            // still running. Note the fake dispatcher does NOT dedup, so
            // a second entry into the handler WOULD produce a second
            // submission — this asserts the scheduler refused to enter it.
            triggerOnce fixture scope jobId
            triggerOnce fixture scope jobId
            settle (TimeSpan.FromMilliseconds 800.0)

            Expect.equal dispatcher.SubmitCount 1 "still exactly one external submission"
            Expect.equal handler.Attempts [ 1 ] "the handler was not re-entered while awaiting"

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.Status AwaitingExternal "the original run is untouched"
            Expect.equal run.Attempt 1 "and its attempt number did not move"

            Expect.equal
                (fixture.Store.AwaitingExternalRuns(scope, 100)
                 |> Async.RunSynchronously
                 |> List.length)
                1
                "exactly one outstanding hand-off, not two"

            // Falsifiable control: once the hand-off RESOLVES, the guard
            // must stop blocking — otherwise it would be indistinguishable
            // from a scheduler that had simply stopped dispatching this
            // job at all, and the test above would pass for the wrong
            // reason.
            dispatcher.SetOutcome(ExternalOutcome.Succeeded "done")
            reconcile fixture
            Expect.isTrue (waitFor (runStatusIs fixture scope jobId Succeeded)) "the hand-off resolved"

            triggerOnce fixture scope jobId

            Expect.isTrue
                (waitFor (fun () -> dispatcher.SubmitCount >= 2))
                "with nothing outstanding, the job dispatches and submits again"
        }

        test "319.E — the dispatcher's own idempotency key is the second line of defence" {
            // The scheduler guard cannot cover every case: a handler
            // re-entered after its run row was lost, or a handler that
            // submits more than once itself, is only protected by the
            // key. The dispatcher contract says a backend SHOULD return the existing
            // handle for a repeated key — this pins that the contract is
            // the one the guard leans on.
            let dispatcher = DedupingExternalDispatcher()

            let spec =
                ExternalWorkSpec.create "train-forecast" "{}"
                |> ExternalWorkSpec.withIdempotency "same-key"

            let submit () =
                match
                    (dispatcher :> IExternalComputeDispatcher).Submit("scope-1", spec)
                    |> Async.RunSynchronously
                with
                | Ok h -> h
                | Error e -> failtestf "submit failed: %A" e

            let h1 = submit ()
            let h2 = submit ()

            Expect.equal h2.HandleId h1.HandleId "the repeated key returned the EXISTING handle"
            Expect.equal dispatcher.SubmitCallCount 2 "both calls reached the backend (the probe is live)"
            Expect.equal dispatcher.DistinctHandles 1 "but only one unit of work was ever started"

            // Control: no key means no dedup, so the assertion above is
            // about the key and not about the fake collapsing everything.
            let keyless = ExternalWorkSpec.create "train-forecast" "{}"

            let a =
                match
                    (dispatcher :> IExternalComputeDispatcher).Submit("scope-1", keyless)
                    |> Async.RunSynchronously
                with
                | Ok h -> h
                | Error e -> failtestf "submit failed: %A" e

            let b =
                match
                    (dispatcher :> IExternalComputeDispatcher).Submit("scope-1", keyless)
                    |> Async.RunSynchronously
                with
                | Ok h -> h
                | Error e -> failtestf "submit failed: %A" e

            Expect.notEqual b.HandleId a.HandleId "without a key, every submit is a fresh submission"
        }

        test "319 GP 11/13 — a scheduler with no external dispatcher reconciles nothing" {
            // The default for every existing deployment. Reconciliation
            // must be entirely inert: no store query, no behaviour change,
            // and an ordinary handler unaffected.
            use dir = TempDir.create "jobsched-nodispatcher"
            let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let jobStore = JobStore.create storage eventStore

            // No `externalDispatcher` argument at all — the pre-319 shape.
            let scheduler =
                JobScheduler.create
                    ({
                        Store = jobStore
                        EventStore = eventStore
                        NotificationChannel = silentChannel
                        Config = ServerConfig.defaults
                        Logger = Logger.silent
                        ActivitySink = (NoOpActivitySink() :> IActivitySink)
                    }
                    : JobScheduler.SchedulerDeps)
                    JobScheduler.SchedulerOptions.defaults

            // Disposed before `dir`: the scheduler stops before its directory goes.
            use _stopped =
                { new IDisposable with
                    member _.Dispose() = stopScheduler scheduler
                }

            let handler = RecordingHandler()
            let iface = scheduler :> IJobScheduler
            iface.RegisterHandler("plain", handler)
            let scope = "plain-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "plain"
                Payload = ""
                Trigger = Manual
                Idempotency = None
                RetryPolicy = JobRetryPolicy.defaults
                ShardKey = None
                Precision = Minute
                CreatedBy = "test"
                Tags = Map.empty
            }

            let jobId =
                match iface.Schedule registration |> Async.RunSynchronously with
                | Ok(Scheduled id | Coalesced id) -> id
                | Error e -> failtestf "schedule failed: %A" e

            // Reconciliation is a no-op, and safe to call.
            scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously

            // An ordinary handler still behaves exactly as before (GP 11).
            match iface.TriggerOnce(scope, jobId, UserId "test") |> Async.RunSynchronously with
            | Ok() -> ()
            | Error e -> failtestf "TriggerOnce failed: %A" e

            Expect.isTrue (waitFor (fun () -> handler.Executed.Length >= 1)) "the in-process handler ran"

            // "The handler ran" is NOT "the run is terminal": the
            // `Succeeded` row is written by the fire-and-forget dispatch
            // async AFTER the handler returns, so asserting on the store
            // straight after the handler's own signal is a wall-clock
            // bet — the one forge CI lost (observed: `Some Running`).
            // Wait on the terminal row itself.
            let latestStatus () =
                jobStore.GetRecentRuns(scope, jobId, 10)
                |> Async.RunSynchronously
                |> List.tryHead
                |> Option.map _.Status

            Expect.isTrue (waitFor (fun () -> latestStatus () = Some Succeeded)) "and succeeded, unchanged by Phase 319"

            let runs = jobStore.GetRecentRuns(scope, jobId, 10) |> Async.RunSynchronously

            Expect.isTrue (runs |> List.forall (fun r -> r.ExternalHandle = None)) "no in-process run acquires a handle"
        }

        test "319 GP 11 — a JobRun blob written before Phase 319 deserialises with ExternalHandle = None" {
            // The additive-field hazard, pinned rather than assumed.
            // `FableConverters` has bitten this estate in both
            // directions — a missing list field arriving as `null` where
            // `[]` was assumed, and `Fable.SimpleJson` throwing outright
            // on the client — so "F# None is null, therefore an absent
            // field reads as None" is exactly the kind of reasoning that
            // deserves a test rather than a comment.
            let options = ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options

            let modern: JobRun = {
                RunId = Guid.NewGuid()
                JobId = Guid.NewGuid()
                ScopeId = "legacy-scope"
                Attempt = 2
                StartedAt = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                CompletedAt = Some(DateTime(2026, 1, 2, 3, 9, 5, DateTimeKind.Utc))
                Status = Failed
                Error = Some "upstream timeout"
                DurationMs = Some 300_000L
                ExternalHandle = None
                Warning = None
            }

            // Build a genuine pre-319 blob by serialising and stripping
            // the property, rather than hand-writing JSON that might not
            // match the converter's actual shape.
            let node =
                System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(modern, options))

            let obj = node.AsObject()

            Expect.isTrue
                (obj.Remove "ExternalHandle")
                "the property exists to be removed (if this fails the field was renamed and this test is measuring nothing)"

            let legacyJson = obj.ToJsonString()

            Expect.isFalse (legacyJson.Contains "ExternalHandle") "the legacy blob genuinely lacks the field"

            let revived =
                System.Text.Json.JsonSerializer.Deserialize<JobRun>(legacyJson, options)

            Expect.isNone revived.ExternalHandle "an absent field reads as None, not a crash and not a stub handle"

            // And the rest of the record is untouched — a converter that
            // silently reset the whole record would also produce
            // `None` here.
            Expect.equal revived.RunId modern.RunId "RunId preserved"
            Expect.equal revived.Attempt 2 "Attempt preserved"
            Expect.equal revived.Status Failed "Status preserved"
            Expect.equal revived.Error (Some "upstream timeout") "Error preserved"
            Expect.equal revived.DurationMs (Some 300_000L) "DurationMs preserved"
        }

        test "319 — the new JobRunStatus cases are appended, so historical tags do not shift" {
            // `JobRunStatus` is persisted. If a representation keys on
            // tag ordinal rather than case name, inserting a case
            // mid-union silently re-reads every historical row as its
            // neighbour. This pins the ordinals of the five pre-319
            // cases.
            let tagOf (s: JobRunStatus) =
                let case, _ =
                    Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(s, typeof<JobRunStatus>)

                case.Tag

            Expect.equal (tagOf Pending) 0 "Pending is still tag 0"
            Expect.equal (tagOf Running) 1 "Running is still tag 1"
            Expect.equal (tagOf Succeeded) 2 "Succeeded is still tag 2"
            Expect.equal (tagOf Failed) 3 "Failed is still tag 3"
            Expect.equal (tagOf DeadLettered) 4 "DeadLettered is still tag 4"
            Expect.equal (tagOf AwaitingExternal) 5 "AwaitingExternal appended at 5"
            Expect.equal (tagOf ExternallyCancelled) 6 "ExternallyCancelled appended at 6"
        }

        test "a push completion finds its run behind more awaiting runs in the scope than a pass's cap" {
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            use fixture = buildHandoff dispatcher
            let scope, jobId = scheduleManualJob fixture (HandOffHandler(dispatcher, None)) 1
            let target = handOffAndSettle fixture scope jobId
            let cap = JobScheduler.ReconciliationPolicy.defaults.PerScopeCap

            // `cap` newer awaiting runs of other jobs, so the target is the
            // oldest of `cap + 1` and outside every capped read.
            for i in 1..cap do
                let handle = {
                    target.ExternalHandle.Value with
                        HandleId = Guid.NewGuid()
                        NativeRef = $"newer-{i}"
                }

                let newer = {
                    target with
                        RunId = Guid.NewGuid()
                        JobId = Guid.NewGuid()
                        StartedAt = target.StartedAt.AddSeconds(float i)
                        ExternalHandle = Some handle
                }

                match fixture.Store.RecordRun newer |> Async.RunSynchronously with
                | Ok() -> ()
                | Error e -> failtestf "seeding an awaiting run: %A" e

            Expect.isFalse
                (fixture.Store.AwaitingExternalRuns(scope, cap)
                 |> Async.RunSynchronously
                 |> List.exists (fun run -> run.RunId = target.RunId))
                "the target is past the first PerScopeCap awaiting runs"

            let resolution =
                (fixture.Scheduler :> IExternalCompletionSink)
                    .ResolveExternal(target.ExternalHandle.Value, target.RunId, ExternalOutcome.Succeeded "s3://out")
                |> Async.RunSynchronously

            Expect.equal resolution (ExternalResolution.Resolved "succeeded") "the completion found its run"
            Expect.equal (latestRun fixture scope jobId).Value.Status Succeeded "and resolved it"
            Expect.equal dispatcher.PollCount 0 "with no poll"
        }
    ]

// ─── Three scheduler defects, each pinned red first ──────────────

/// A job store that fails `RecordRun` exactly once after `Arm`, and
/// delegates everything else. Models the process death (or the storage
/// blip) between an external outcome's handle claim and its row write.
type private FailOnceRunStore(inner: IJobStore) =
    let mutable armed = 0

    member _.Arm() = Threading.Volatile.Write(&armed, 1)

    interface IJobStore with
        member _.Save d = inner.Save d
        member _.Get(scope, jobId) = inner.Get(scope, jobId)

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            inner.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.EventTriggeredJobs(scopeId, eventType) =
            inner.EventTriggeredJobs(scopeId, eventType)

        member _.ListJobs scope = inner.ListJobs scope
        member _.Update d = inner.Update d

        member _.FindByIdempotencyKey(scope, key, ttl, now) =
            inner.FindByIdempotencyKey(scope, key, ttl, now)

        member _.RecordRun run = async {
            if Threading.Interlocked.Exchange(&armed, 0) = 1 then
                return raise (IOException "Phase 1064 fake: the run store blipped")
            else
                return! inner.RecordRun run
        }

        member _.GetRecentRuns(scope, jobId, count) =
            inner.GetRecentRuns(scope, jobId, count)

        member _.DueJobs(scope, now) = inner.DueJobs(scope, now)

        member _.AwaitingExternalRuns(scope, limit) =
            inner.AwaitingExternalRuns(scope, limit)

        member _.ListScopesWithJobs() = inner.ListScopesWithJobs()

/// A handler that always fails transiently, so its dispatch sleeps the
/// retry backoff between attempts — holding the per-job lease throughout.
type private AlwaysTransient() =
    let mutable attempts = 0
    member _.Attempts = Threading.Volatile.Read(&attempts)

    interface IJobHandler with
        member _.Execute _ = async {
            Threading.Interlocked.Increment(&attempts) |> ignore
            return TransientFailure "Phase 1064 fake: try again later"
        }

let private defect1064Tests =
    testList "InProcessJobScheduler — Phase 1064 defects" [

        test "defect 5 — an outcome whose claim succeeded and whose row write did not is completed by the next poll" {
            let dir = TempDir.create "jobsched-1064"
            let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = FailOnceRunStore(JobStore.create storage eventStore)
            let channel = RecordingChannel()
            let lck = InProcessDistributedLock.create ()
            let dispatcher = FakeExternalDispatcher("gpu-pool")
            let handleStore = InMemoryExternalHandleStore() :> IExternalHandleStore

            let scheduler =
                JobScheduler.create
                    ({
                        Store = store
                        EventStore = eventStore
                        NotificationChannel = channel
                        Config = ServerConfig.defaults
                        Logger = Logger.silent
                        ActivitySink = NoOpActivitySink() :> IActivitySink
                    }
                    : JobScheduler.SchedulerDeps)
                    {
                        JobScheduler.SchedulerOptions.defaults with
                            DistributedLock = Some lck
                            ExternalDispatcher = Some dispatcher
                            ExternalHandleStore = Some handleStore
                    }

            use fixture = {
                Dir = dir
                Store = store
                EventStore = eventStore
                Channel = channel
                Lock = lck
                Scheduler = scheduler
            }

            let scope, jobId = scheduleManualJob fixture (HandOffHandler(dispatcher, None)) 3
            let awaiting = handOffAndSettle fixture scope jobId

            dispatcher.SetOutcome(ExternalOutcome.Succeeded "s3://results/run-1064.parquet")
            store.Arm()

            // The first poll's row write fails. Whatever it claimed, the run
            // must still be resolvable.
            reconcile fixture

            // The next poll completes it.
            reconcile fixture

            let run = (latestRun fixture scope jobId).Value
            Expect.equal run.RunId awaiting.RunId "the SAME run went terminal"

            Expect.equal
                run.Status
                Succeeded
                "the next poll completed the run instead of reporting AlreadyResolved forever"

            let completions =
                eventTypes fixture scope
                |> List.filter (fun t -> t = "JobCompleted")
                |> List.length

            Expect.equal completions 1 "the completion was emitted exactly once"
        }

        test "defect 6 — Cancel on a job sleeping in its retry backoff returns inside the ceiling, refused as busy" {
            use fixture = buildHandoff (FakeExternalDispatcher("unused"))
            let ijs = fixture.Scheduler :> IJobScheduler
            let handler = AlwaysTransient()
            ijs.RegisterHandler("backoff-handler", handler)
            let scope = "backoff-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let registration: JobRegistration = {
                ScopeId = scope
                Handler = "backoff-handler"
                Payload = "{}"
                Trigger = Manual
                Idempotency = None
                RetryPolicy = {
                    JobRetryPolicy.defaults with
                        MaxAttempts = 2
                        InitialBackoff = TimeSpan.FromMinutes 2.0
                        MaxBackoff = TimeSpan.FromMinutes 2.0
                }
                ShardKey = None
                Precision = Minute
                CreatedBy = "test"
                Tags = Map.empty
            }

            let jobId =
                match ijs.Schedule registration |> Async.RunSynchronously with
                | Ok(Scheduled id | Coalesced id) -> id
                | Error e -> failtestf "schedule failed: %A" e

            triggerOnce fixture scope jobId

            // The first attempt failed and recorded its row; the dispatch is
            // now asleep in a two-minute backoff, holding the job's lease.
            Expect.isTrue (waitFor (runStatusIs fixture scope jobId Failed)) "the first attempt failed"

            let sw = Diagnostics.Stopwatch.StartNew()
            let outcome = Async.Catch(ijs.Cancel(scope, jobId)) |> Async.StartAsTask
            let returned = outcome.Wait(TimeSpan.FromSeconds 20.0)
            sw.Stop()

            Expect.isTrue returned $"Cancel returned inside the ceiling (waited %d{sw.ElapsedMilliseconds} ms)"

            match outcome.Result with
            | Choice1Of2(Error(JobTransitionError.Busy(busyScope, busyJob, _))) ->
                Expect.equal busyScope scope "the refusal names the scope"
                Expect.equal busyJob jobId "the refusal names the job"
            | other -> failtestf "expected a typed busy refusal, got %A" other

            Expect.equal handler.Attempts 1 "the backoff was not cut short"
        }

        test "defect 7 — registerProviderOAuth composes beside keyed registrations of the types it probes" {
            let services = ServiceCollection() :> IServiceCollection

            // Keyed FIRST, so a probe that does not skip keyed descriptors
            // reaches one before any instance — reading
            // `ImplementationInstance` on a keyed descriptor throws.
            services.AddKeyedSingleton<Providers.IProviderProfile>(
                "tenant-a",
                Func<IServiceProvider, obj, Providers.IProviderProfile>(fun _ _ -> failwith "never resolved at compose")
            )
            |> ignore

            services.AddKeyedSingleton<IOAuthCredentialFlow>(
                "tenant-a",
                Func<IServiceProvider, obj, IOAuthCredentialFlow>(fun _ _ -> failwith "never resolved at compose")
            )
            |> ignore

            services.AddSingleton<Providers.IProviderProfile>(
                BlobProviderProfile.create (InMemoryBlobStorage.InMemoryBlobStorage())
            )
            |> ignore

            let secretStore =
                { new Secrets.ISecretStore with
                    member _.GetSecret(_, _) = async.Return None
                    member _.SetSecret(_, _, _) = async.Return(Ok())
                    member _.DeleteSecret(_, _) = async.Return(Ok())
                    member _.ListKeys _ = async.Return []
                }

            let auditLog =
                { new IAuditLog with
                    member _.Record(AuditScope.StreamKey _, _actor, _) = async.Return(Ok())
                    member _.GetAuditTrail(AuditScope.StreamKey _, _, _) = async.Return []
                }

            ComposeJobs.registerProviderOAuth services None secretStore auditLog Logger.silent
        }
    ]

/// The rule-4 restart arm. One temp directory is the
/// durable substrate; every `Open` builds a brand-new scheduler over a
/// brand-new `BlobJobStore` over a brand-new `LocalFileStorage` rooted
/// there, sharing no handler registry, no dispatch state and no run
/// history in memory with the instance before it.
///
/// `Close` disposes: `InProcessJobScheduler` is a `BackgroundService`,
/// and this binding never starts the hosted service — `TriggerOnce`
/// dispatches directly — so disposal is the whole of the teardown.
let private restartBindingWith (bindRing: bool) =
    let factory () =
        // Run-owned: the contract pack opens and closes schedulers over
        // this binding and has no teardown for the binding itself.
        let dir = TempDir.forRun "jobsched-restart"

        let binding: IJobSchedulerContract.RestartableScheduler = {
            Open =
                fun () ->
                    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
                    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                    let jobStore = JobStore.create storage eventStore

                    let scheduler =
                        JobScheduler.create
                            ({
                                Store = jobStore
                                EventStore = eventStore
                                NotificationChannel = silentChannel
                                Config = ServerConfig.defaults
                                Logger = Logger.silent
                                ActivitySink = (NoOpActivitySink() :> IActivitySink)
                            }
                            : JobScheduler.SchedulerDeps)
                            JobScheduler.SchedulerOptions.defaults

                    // What compose does: bind a carrier over the
                    // key ring the root's storage persists, so a restart
                    // (a fresh carrier over the same ring) redeems.
                    if bindRing then
                        (scheduler :> IScopeCarrierBinding)
                            .BindScopeCarrier(ScopeCarrier.ofKeyRepository (BlobXmlRepository(storage)))

                    scheduler :> IJobScheduler
            Close =
                fun scheduler ->
                    match box scheduler with
                    | :? IDisposable as disposable -> disposable.Dispose()
                    | _ -> ()
            ScopeId = "team-restart-" + Guid.NewGuid().ToString("N").Substring(0, 8)
        }

        binding

    factory ()

let private restartBinding () = restartBindingWith true

let private restartContractTests =
    IJobSchedulerContract.restartTests "InProcessJobScheduler" restartBinding

/// The platform's own scheduler RE-MINTS a
/// resolver-minted scope for the job's handler, over the same restartable
/// binding.
let private carriedScopeContractTests =
    IJobSchedulerContract.carriedScopeTests "InProcessJobScheduler" restartBinding

let private pinJobId (outcome: ScheduleOutcome) = ScheduleOutcome.jobId outcome

/// Captured from the tree before the eleven terminal sites moved onto
/// `JobLifecycle.transition`; regenerate only for a deliberate behaviour change.
let private approvedTransitionPin =
    """== completed
job <g1>
event JobCompleted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=Succeeded error=None completed=true duration=true handle=false
definition status=Active lastRunStatus=Some Succeeded lastRunError=None failures=0 lastRunAt=true nextRunAt=false
== retriable, then completed
job <g1>
event JobCompleted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"TriggerSource":{"ScheduledManually":"test"}}
event JobFailed {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"Error":"transient boom","DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g3> attempt=1 status=Failed error=Some "transient boom" completed=true duration=true handle=false
row <g2> attempt=2 status=Succeeded error=None completed=true duration=true handle=false
definition status=Active lastRunStatus=Some Succeeded lastRunError=Some "transient boom" failures=0 lastRunAt=true nextRunAt=false
== retriable until exhausted
job <g1>
event JobDeadLettered {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Error":"transient boom","Attempts":2}
event JobFailed {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"Error":"transient boom","DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"TriggerSource":{"ScheduledManually":"test"}}
event JobFailed {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"Error":"transient boom","DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g3> attempt=1 status=Failed error=Some "transient boom" completed=true duration=true handle=false
row <g2> attempt=2 status=Failed error=Some "transient boom" completed=true duration=true handle=false
row <g4> attempt=2 status=DeadLettered error=Some "transient boom" completed=true duration=true handle=false
definition status=Active lastRunStatus=Some DeadLettered lastRunError=Some "transient boom" failures=1 lastRunAt=true nextRunAt=false
notify SystemMessage
  (Warning,
   "Job pin-handler failed permanently after 2 attempts: transient boom")
== terminal
job <g1>
event JobDeadLettered {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Error":"permanent boom","Attempts":1}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=DeadLettered error=Some "permanent boom" completed=true duration=true handle=false
definition status=Active lastRunStatus=Some DeadLettered lastRunError=Some "permanent boom" failures=1 lastRunAt=true nextRunAt=false
notify SystemMessage
  (Warning,
   "Job pin-handler failed permanently after 3 attempts: permanent boom")
== handed off
job <g1>
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=AwaitingExternal error=None completed=false duration=false handle=true
definition status=Active lastRunStatus=Some AwaitingExternal lastRunError=None failures=0 lastRunAt=true nextRunAt=false
== external succeeded
job <g1>
event JobExternalReconciled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","Outcome":"succeeded","ResultRef":"s3://pin/result","Error":null,"Retriable":null,"AwaitedMs":<n>}
event JobCompleted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"DurationMs":<n>}
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=Succeeded error=None completed=true duration=true handle=true
definition status=Active lastRunStatus=Some Succeeded lastRunError=None failures=0 lastRunAt=true nextRunAt=false
== external retriable, attempts remain
job <g1>
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-2","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2,"TriggerSource":{"ScheduledByEvent":["_external-retry","<g4>"]}}
event JobFailed {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g4>","Attempt":1,"Error":"backend blip","DurationMs":<n>}
event JobExternalReconciled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g4>","Attempt":1,"HandleId":"<g5>","Backend":"gpu-pool","NativeRef":"native-1","Outcome":"failed","ResultRef":null,"Error":"backend blip","Retriable":true,"AwaitedMs":<n>}
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g4>","Attempt":1,"HandleId":"<g5>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g4>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g4> attempt=1 status=Failed error=Some "backend blip" completed=true duration=true handle=true
row <g2> attempt=2 status=AwaitingExternal error=None completed=false duration=false handle=true
definition status=Active lastRunStatus=Some AwaitingExternal lastRunError=None failures=0 lastRunAt=true nextRunAt=false
== external retriable, attempts spent
job <g1>
event JobDeadLettered {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Error":"backend blip","Attempts":1}
event JobExternalReconciled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","Outcome":"failed","ResultRef":null,"Error":"backend blip","Retriable":true,"AwaitedMs":<n>}
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=DeadLettered error=Some "backend blip" completed=true duration=true handle=true
definition status=Active lastRunStatus=Some DeadLettered lastRunError=Some "backend blip" failures=1 lastRunAt=true nextRunAt=false
notify SystemMessage
  (Warning, "Job pin-handler failed permanently after 1 attempts: backend blip")
== external terminal failure
job <g1>
event JobDeadLettered {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Error":"backend refused","Attempts":1}
event JobExternalReconciled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","Outcome":"failed","ResultRef":null,"Error":"backend refused","Retriable":false,"AwaitedMs":<n>}
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=DeadLettered error=Some "backend refused" completed=true duration=true handle=true
definition status=Active lastRunStatus=Some DeadLettered lastRunError=Some "backend refused" failures=1 lastRunAt=true nextRunAt=false
notify SystemMessage
  (Warning,
   "Job pin-handler failed permanently after 3 attempts: backend refused")
== external cancelled
job <g1>
event JobExternalReconciled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","Outcome":"cancelled","ResultRef":null,"Error":null,"Retriable":null,"AwaitedMs":<n>}
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=ExternallyCancelled error=None completed=true duration=true handle=true
definition status=Active lastRunStatus=Some ExternallyCancelled lastRunError=None failures=0 lastRunAt=true nextRunAt=false
== reconciliation: definition gone
job <g1>
event JobExternalHandedOff {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"HandleId":"<g3>","Backend":"gpu-pool","NativeRef":"native-1","SubmittedAt":"<t>"}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g2> attempt=1 status=DeadLettered error=Some "job definition no longer exists; external hand-off abandoned" completed=true duration=true handle=true
definition <none>
== reconciliation: handle missing
job <g1>
event JobDeadLettered {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Error":"external hand-off recorded no handle; the run cannot be polled","Attempts":2}
event JobExternalHandleMissing {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g2>","Attempt":2}
event JobCompleted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"DurationMs":<n>}
event JobStarted {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","RunId":"<g3>","Attempt":1,"TriggerSource":{"ScheduledManually":"test"}}
event JobScheduled {"JobId":"<g1>","ScopeId":"<scope>","Handler":"pin-handler","Trigger":"Manual","CreatedBy":"test","NextRunAt":null}
row <g3> attempt=1 status=Succeeded error=None completed=true duration=true handle=false
row <g2> attempt=2 status=DeadLettered error=Some "external hand-off recorded no handle; the run cannot be polled" completed=true duration=true handle=false
definition status=Active lastRunStatus=Some DeadLettered lastRunError=Some "external hand-off recorded no handle; the run cannot be polled" failures=1 lastRunAt=true nextRunAt=false
notify SystemMessage
  (Warning,
   "Job pin-handler failed permanently after 3 attempts: external hand-off recorded no handle; the run cannot be polled")"""

// ─── The transition pin ──────────────────────────────────────────────
//
// Every way a run ends (the four handler results, the exhausted promotion,
// the three external outcomes with the retriable one's two exits, and the two
// reconciliation abandonments) driven through the REAL scheduler, with the
// events, rows, definition fold and notification each leaves rendered as
// normalised text. `approvedTransitionPin` was captured from the tree before
// those sites moved onto `JobLifecycle.transition`, so the refactor is pinned
// by this test staying green: "identical to an in-process failure" and
// "identical whether by push or by poll" as a test rather than a comment.
//
// Normalisation keeps only what a deployment observes and neither the clock
// nor the GUID generator decides: GUIDs become first-appearance tokens,
// durations and timestamps placeholders, the scope id `<scope>`.

/// Answers `Get` with `None` for a hidden job — a definition deleted while
/// its external work ran (the reconciliation orphan).
type private HidingJobStore(inner: IJobStore) =
    let hidden = System.Collections.Concurrent.ConcurrentDictionary<JobId, bool>()

    member _.Hide(jobId: JobId) = hidden[jobId] <- true

    interface IJobStore with
        member _.Save d = inner.Save d

        member _.Get(scope, jobId) =
            if hidden.ContainsKey jobId then
                async.Return None
            else
                inner.Get(scope, jobId)

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            inner.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.EventTriggeredJobs(scopeId, eventType) =
            inner.EventTriggeredJobs(scopeId, eventType)

        member _.ListJobs scope = inner.ListJobs scope
        member _.Update d = inner.Update d

        member _.FindByIdempotencyKey(scope, key, ttl, now) =
            inner.FindByIdempotencyKey(scope, key, ttl, now)

        member _.RecordRun run = inner.RecordRun run

        member _.GetRecentRuns(scope, jobId, count) =
            inner.GetRecentRuns(scope, jobId, count)

        member _.DueJobs(scope, now) = inner.DueJobs(scope, now)

        member _.AwaitingExternalRuns(scope, limit) =
            inner.AwaitingExternalRuns(scope, limit)

        member _.ListScopesWithJobs() = inner.ListScopesWithJobs()

type private PinFixture = {
    Dir: TempDir
    Store: HidingJobStore
    EventStore: IEventStore
    Channel: RecordingChannel
    Dispatcher: FakeExternalDispatcher
    Scheduler: JobScheduler.InProcessJobScheduler
} with

    interface IDisposable with
        member fixture.Dispose() =
            try
                stopScheduler fixture.Scheduler
            finally
                (fixture.Dir :> IDisposable).Dispose()

let private pinStore (fixture: PinFixture) = fixture.Store :> IJobStore

let private buildPin () : PinFixture =
    let dir = TempDir.create "jobsched-pin"
    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = HidingJobStore(JobStore.create storage eventStore)
    let channel = RecordingChannel()
    let dispatcher = FakeExternalDispatcher("gpu-pool")

    let scheduler =
        JobScheduler.create
            ({
                Store = store
                EventStore = eventStore
                NotificationChannel = channel
                Config = ServerConfig.defaults
                Logger = Logger.silent
                ActivitySink = NoOpActivitySink() :> IActivitySink
            }
            : JobScheduler.SchedulerDeps)
            {
                JobScheduler.SchedulerOptions.defaults with
                    DistributedLock = Some(InProcessDistributedLock.create ())
                    ExternalDispatcher = Some dispatcher
            }

    {
        Dir = dir
        Store = store
        EventStore = eventStore
        Channel = channel
        Dispatcher = dispatcher
        Scheduler = scheduler
    }

let private pinRender (fixture: PinFixture) (scope: string) (jobId: JobId) : string =
    let tokens = System.Collections.Generic.Dictionary<string, string>()

    let normalise (text: string) =
        let text = text.Replace(scope, "<scope>")

        let text =
            RegularExpressions.Regex.Replace(
                text,
                "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
                fun m ->
                    let key = m.Value.ToLowerInvariant()

                    match tokens.TryGetValue key with
                    | true, t -> t
                    | _ ->
                        let t = sprintf "<g%d>" (tokens.Count + 1)
                        tokens[key] <- t
                        t
            )

        let text =
            RegularExpressions.Regex.Replace(text, "\"(DurationMs|AwaitedMs)\":\"?[+-]?\\d+\"?", "\"$1\":<n>")

        RegularExpressions.Regex.Replace(text, "\\d{4}-\\d{2}-\\d{2}T[0-9:.]+Z?", "<t>")

    let store = pinStore fixture
    let lines = ResizeArray<string>()
    lines.Add(normalise (sprintf "job %O" jobId))

    for e in fixture.EventStore.ReadAll scope |> Async.RunSynchronously do
        lines.Add(normalise (sprintf "event %s %s" e.EventType e.Payload))

    let runs =
        store.GetRecentRuns(scope, jobId, 50)
        |> Async.RunSynchronously
        |> List.sortBy (fun r -> r.StartedAt, r.Attempt)

    for r in runs do
        lines.Add(
            normalise (
                sprintf
                    "row %O attempt=%d status=%A error=%A completed=%b duration=%b handle=%b"
                    r.RunId
                    r.Attempt
                    r.Status
                    r.Error
                    r.CompletedAt.IsSome
                    r.DurationMs.IsSome
                    r.ExternalHandle.IsSome
            )
        )

    match store.Get(scope, jobId) |> Async.RunSynchronously with
    | None -> lines.Add "definition <none>"
    | Some j ->
        lines.Add(
            sprintf
                "definition status=%A lastRunStatus=%A lastRunError=%A failures=%d lastRunAt=%b nextRunAt=%b"
                j.Status
                j.LastRunStatus
                j.LastRunError
                j.ConsecutiveFailures
                j.LastRunAt.IsSome
                j.NextRunAt.IsSome
        )

    for (_, n) in fixture.Channel.Published do
        lines.Add(normalise (sprintf "notify %A" n))

    String.Join("\n", lines)

let private settledAt (fixture: PinFixture) scope jobId (status: JobRunStatus) =
    Expect.isTrue
        (waitFor (fun () ->
            (pinStore fixture).Get(scope, jobId)
            |> Async.RunSynchronously
            |> Option.exists (fun j -> j.LastRunStatus = Some status)))
        (sprintf "the run settled at %A" status)

    // The fold is the last write; give the lease release its tail.
    settle (TimeSpan.FromMilliseconds 50.0)

/// Schedule a manual job whose attempts answer `script` (the last entry
/// repeating), trigger it, and wait until its definition records `settled`.
let private pinRun
    (fixture: PinFixture)
    (maxAttempts: int)
    (script: (JobContext -> Async<JobResult>) list)
    (settled: JobRunStatus)
    : string * JobId =
    let scheduler = fixture.Scheduler :> IJobScheduler
    let scope = "pin-" + Guid.NewGuid().ToString("N").Substring(0, 8)

    let handler =
        { new IJobHandler with
            member _.Execute ctx =
                (script |> List.item (min (ctx.Attempt - 1) (List.length script - 1))) ctx
        }

    scheduler.RegisterHandler("pin-handler", handler)

    let registration: JobRegistration = {
        ScopeId = scope
        Handler = "pin-handler"
        Payload = "{}"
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
        CreatedBy = "test"
        Tags = Map.empty
    }

    let jobId =
        match scheduler.Schedule registration |> Async.RunSynchronously with
        | Ok outcome -> pinJobId outcome
        | Error e -> failtestf "schedule failed: %A" e

    match scheduler.TriggerOnce(scope, jobId, UserId "test") |> Async.RunSynchronously with
    | Ok() -> ()
    | Error e -> failtestf "TriggerOnce failed: %A" e

    settledAt fixture scope jobId settled
    scope, jobId

let private handOff (fixture: PinFixture) : JobContext -> Async<JobResult> =
    fun ctx -> async {
        let dispatcher = fixture.Dispatcher :> IExternalComputeDispatcher

        match! dispatcher.Submit(ctx.ScopeId, ExternalWorkSpec.create "pin" ctx.Payload) with
        | Ok handle -> return HandedOff handle
        | Error e -> return PermanentFailure e.Message
    }

let private pinScenario (name: string) (drive: PinFixture -> string * JobId) : string =
    use fixture = buildPin ()
    let scope, jobId = drive fixture
    sprintf "== %s\n%s" name (pinRender fixture scope jobId)

let private backendFailure (retriable: bool) (message: string) =
    ExternalOutcome.Failed {
        Message = message
        Retriable = retriable
    }

let private pinCapture () : string =
    let succeed (_: JobContext) = async.Return Success

    let transient (_: JobContext) =
        async.Return(TransientFailure "transient boom")

    let permanent (_: JobContext) =
        async.Return(PermanentFailure "permanent boom")

    let reconciled (outcome: ExternalOutcome) (settled: JobRunStatus) (maxAttempts: int) (fixture: PinFixture) =
        let scope, jobId = pinRun fixture maxAttempts [ handOff fixture ] AwaitingExternal
        fixture.Dispatcher.SetOutcome outcome
        fixture.Scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously
        settledAt fixture scope jobId settled
        scope, jobId

    [
        pinScenario "completed" (fun f -> pinRun f 3 [ succeed ] Succeeded)
        pinScenario "retriable, then completed" (fun f -> pinRun f 3 [ transient; succeed ] Succeeded)
        pinScenario "retriable until exhausted" (fun f -> pinRun f 2 [ transient ] DeadLettered)
        pinScenario "terminal" (fun f -> pinRun f 3 [ permanent ] DeadLettered)
        pinScenario "handed off" (fun f -> pinRun f 3 [ handOff f ] AwaitingExternal)
        pinScenario "external succeeded" (reconciled (ExternalOutcome.Succeeded "s3://pin/result") Succeeded 3)
        pinScenario "external retriable, attempts remain" (fun f ->
            // The continuation re-dispatches at attempt 2, which hands off
            // again, so the definition passes `Failed` and settles awaiting.
            let scope, jobId = pinRun f 3 [ handOff f ] AwaitingExternal
            f.Dispatcher.SetOutcome(backendFailure true "backend blip")
            f.Scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously
            f.Dispatcher.SetOutcome ExternalOutcome.Pending

            Expect.isTrue
                (waitFor (fun () ->
                    (pinStore f).GetRecentRuns(scope, jobId, 10)
                    |> Async.RunSynchronously
                    |> List.exists (fun r -> r.Attempt = 2 && r.Status = AwaitingExternal)))
                "the retry continuation handed off again at attempt 2"

            settledAt f scope jobId AwaitingExternal
            scope, jobId)
        pinScenario
            "external retriable, attempts spent"
            (reconciled (backendFailure true "backend blip") DeadLettered 1)
        pinScenario "external terminal failure" (reconciled (backendFailure false "backend refused") DeadLettered 3)
        pinScenario "external cancelled" (reconciled ExternalOutcome.Cancelled ExternallyCancelled 3)
        pinScenario "reconciliation: definition gone" (fun f ->
            let scope, jobId = pinRun f 3 [ handOff f ] AwaitingExternal
            f.Store.Hide jobId
            f.Scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously
            scope, jobId)
        pinScenario "reconciliation: handle missing" (fun f ->
            let scope, jobId = pinRun f 3 [ succeed ] Succeeded

            // An awaiting row that carries no handle: hand-edited state, or
            // a store that lost the field on a round-trip.
            JobStoreWrite.orRaise
            <| (pinStore f).RecordRun {
                RunId = Guid.NewGuid()
                JobId = jobId
                ScopeId = scope
                Attempt = 2
                StartedAt = DateTime.UtcNow
                CompletedAt = None
                Status = AwaitingExternal
                Error = None
                DurationMs = None
                ExternalHandle = None
                Warning = None
            }
            |> Async.RunSynchronously

            f.Scheduler.ReconcileAwaitingExternal() |> Async.RunSynchronously
            scope, jobId)
    ]
    |> String.concat "\n"

let private pinTests =
    testList "Phase 1066 — the transition pin" [
        test "every way a run ends emits the events, rows, fold and notification it emitted before Phase 1066" {
            let actual = pinCapture ()

            match Environment.GetEnvironmentVariable "TOOLUP_TRANSITION_PIN_OUT" with
            | null
            | "" -> ()
            | path -> File.WriteAllText(path, actual)

            Expect.equal actual approvedTransitionPin "the transition pin moved"
        }
    ]

// ─── JobLifecycle — one transition, one apply ────────────────────────
//
// The pin above holds the scheduler to what it did before; these hold the
// function itself to the properties the pin cannot name: an outcome ends the
// same way whoever reports it, only the dispatch loop re-advances
// `NextRunAt`, and `apply` performs a transition in one order.

let private lifecycleNow = DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc)

let private lifecycleJob: JobDefinition = {
    JobId = Guid.Parse "11111111-1111-1111-1111-111111111111"
    ScopeId = "team-lifecycle"
    Handler = "lifecycle-handler"
    Payload = "{}"
    Trigger = CronTrigger "0 * * * *"
    Idempotency = None
    RetryPolicy = {
        JobRetryPolicy.defaults with
            MaxAttempts = 3
    }
    ShardKey = None
    Precision = Minute
    Status = Active
    CreatedAt = lifecycleNow.AddDays -1.0
    CreatedBy = "test"
    NextRunAt = Some(lifecycleNow.AddMinutes -1.0)
    LastRunAt = None
    LastRunStatus = None
    LastRunError = None
    ConsecutiveFailures = 2
    Tags = Map.empty
    LastRunWarning = None
}

let private lifecycleHandle: ExternalHandle = {
    HandleId = Guid.Parse "22222222-2222-2222-2222-222222222222"
    Backend = "gpu-pool"
    ScopeId = "team-lifecycle"
    NativeRef = "native-1"
    SubmittedAt = lifecycleNow.AddMinutes -10.0
}

let private lifecycleRun (attempt: int) : JobRun = {
    RunId = Guid.Parse "33333333-3333-3333-3333-333333333333"
    JobId = lifecycleJob.JobId
    ScopeId = lifecycleJob.ScopeId
    Attempt = attempt
    StartedAt = lifecycleNow.AddMinutes -10.0
    CompletedAt = None
    Status = Running
    Error = None
    DurationMs = None
    ExternalHandle = None
    Warning = None
}

let private ended (origin: JobLifecycle.TransitionOrigin) (attempt: int) (outcome: JobLifecycle.RunOutcome) =
    JobLifecycle.transition origin (Some lifecycleJob) (lifecycleRun attempt) lifecycleNow outcome

let private externally (outcome: ExternalOutcome) =
    JobLifecycle.External(lifecycleHandle, outcome)

let private eventsOf (eventType: string) (t: JobLifecycle.Transition) =
    t.Events |> List.filter (fun e -> e.EventType = eventType)

let private lifecycleTests =
    testList "JobLifecycle — one transition, one apply" [

        test "a backend's terminal failure dead-letters with the bytes an in-process one does" {
            let inProcess =
                ended (JobLifecycle.Loop(600_000L, None)) 1 (JobLifecycle.Terminal "boom")

            let external =
                ended
                    (externally (ExternalOutcome.Failed { Message = "boom"; Retriable = false }))
                    1
                    (JobLifecycle.Terminal "boom")

            Expect.equal
                (eventsOf "JobDeadLettered" external)
                (eventsOf "JobDeadLettered" inProcess)
                "the JobDeadLettered payload is byte-identical"

            Expect.equal external.Notify inProcess.Notify "the same notification"
            Expect.equal external.Row inProcess.Row "the same row (the awaited time equals the attempt's duration here)"

            Expect.equal
                (external.Events |> List.map _.EventType)
                [ "JobExternalReconciled"; "JobDeadLettered" ]
                "the external companion event rides beside it, never instead of it"
        }

        test "a backend's success completes with the bytes an in-process success does" {
            let inProcess = ended (JobLifecycle.Loop(600_000L, None)) 2 JobLifecycle.Completed

            let external =
                ended (externally (ExternalOutcome.Succeeded "s3://result")) 2 JobLifecycle.Completed

            Expect.equal (eventsOf "JobCompleted" external) (eventsOf "JobCompleted" inProcess) "JobCompleted"
            Expect.equal external.Definition.Value.ConsecutiveFailures 0 "success resets the failure budget"
        }

        test "only the dispatch loop re-advances NextRunAt; a reconciliation never does" {
            let loop = ended (JobLifecycle.Loop(5L, None)) 1 JobLifecycle.Completed

            let external =
                ended (externally (ExternalOutcome.Succeeded "s3://result")) 1 JobLifecycle.Completed

            Expect.equal
                loop.Definition.Value.NextRunAt
                (SchedulerPolicy.computeNextRunAt lifecycleJob.Trigger lifecycleNow)
                "the loop computes the next occurrence"

            Expect.equal external.Definition.Value.NextRunAt lifecycleJob.NextRunAt "the reconciliation leaves it"
        }

        test "a retriable failure retries in the loop without folding, and folds and retries outside it" {
            let loop = ended (JobLifecycle.Loop(5L, None)) 1 (JobLifecycle.Retriable "blip")
            Expect.equal loop.Continue (JobLifecycle.RetryAt 2) "the loop retries at the next attempt"
            Expect.isNone loop.Definition "and folds nothing until it ends"

            let external =
                ended
                    (externally (ExternalOutcome.Failed { Message = "blip"; Retriable = true }))
                    1
                    (JobLifecycle.Retriable "blip")

            Expect.equal external.Continue (JobLifecycle.RetryAt 2) "an external retriable failure starts attempt 2"

            Expect.equal
                (external.Definition |> Option.map _.LastRunStatus)
                (Some(Some Failed))
                "and records the failed attempt"
        }

        test "the retry budget decides between a retry and a dead letter" {
            let loop = ended (JobLifecycle.Loop(5L, None)) 3 (JobLifecycle.Retriable "blip")
            Expect.equal loop.Continue JobLifecycle.Exhausted "the loop's last attempt is promoted"

            let external =
                ended
                    (externally (ExternalOutcome.Failed { Message = "blip"; Retriable = true }))
                    3
                    (JobLifecycle.Retriable "blip")

            Expect.equal external.Continue JobLifecycle.Stop "a backend's spent attempt is the run's end"
            Expect.equal (external.Row |> Option.map _.Status) (Some DeadLettered) "dead-lettered"
            Expect.equal external.Definition.Value.ConsecutiveFailures 3 "and counted"
        }

        test "a definition that no longer exists abandons the run whatever the outcome" {
            for outcome in
                [
                    JobLifecycle.Completed
                    JobLifecycle.Terminal "boom"
                    JobLifecycle.ExternallyCancelled
                ] do
                let t =
                    JobLifecycle.transition JobLifecycle.Reconciliation None (lifecycleRun 1) lifecycleNow outcome

                Expect.equal (t.Row |> Option.map _.Status) (Some DeadLettered) "the run leaves AwaitingExternal"
                Expect.isEmpty t.Events "with nothing to announce"
                Expect.isNone t.Definition "and nothing to fold"
        }

        testAsync "apply writes the row, the gate, the events, the notification and the definition, in that order" {
            let log = ResizeArray<string>()

            let effects: JobLifecycle.LifecycleEffects = {
                RecordRun = fun _ -> async { log.Add "row" }
                Emit = fun _ e -> async { log.Add("event " + e.EventType) }
                Notify = fun _ _ -> async { log.Add "notify" }
                Update = fun _ -> async { log.Add "definition" }
            }

            let t =
                ended
                    (externally (ExternalOutcome.Failed { Message = "boom"; Retriable = false }))
                    1
                    (JobLifecycle.Terminal "boom")

            let! announced =
                JobLifecycle.apply
                    effects
                    (async {
                        log.Add "gate"
                        return true
                    })
                    t

            Expect.isTrue announced "an open gate lets the rest through"

            Expect.equal
                (List.ofSeq log)
                [
                    "row"
                    "gate"
                    "event JobExternalReconciled"
                    "event JobDeadLettered"
                    "notify"
                    "definition"
                ]
                "row, gate, events, notification, definition"

            log.Clear()
            let! refused = JobLifecycle.apply effects (async { return false }) t
            Expect.isFalse refused "a closed gate is reported"
            Expect.equal (List.ofSeq log) [ "row" ] "and stops everything after the row"
        }
    ]

// ─── A zoned cron trigger, on the in-process scheduler ───────────────
//
// The dispatch loop advances a cron job by `JobLifecycle.transition` at the
// instant it fires, so walking that function from fire to fire is the loop's
// schedule, on a fixed clock. Europe/London's clocks change at 01:00 UTC on
// 29 March and 25 October 2026.

let private zonedRegistration (scope: string) (trigger: Trigger) : JobRegistration = {
    ScopeId = scope
    Handler = "zoned-handler"
    Payload = "{}"
    Trigger = trigger
    Idempotency = None
    RetryPolicy = JobRetryPolicy.defaults
    ShardKey = None
    Precision = Minute
    CreatedBy = "alice"
    Tags = Map.empty
}

let private londonZone =
    match CronExpression.tryScheduleZone "Europe/London" with
    | Ok zone -> zone
    | Error reason -> failwith reason

/// The loop's fires for `job` from `first`: each is the instant the one
/// before advanced the definition to, for `count` fires.
let private loopFires (job: JobDefinition) (first: DateTime) (count: int) : DateTime list =
    List.unfold
        (fun (job: JobDefinition, left) ->
            match left, job.NextRunAt with
            | 0, _
            | _, None -> None
            | _, Some fire ->
                let run = {
                    lifecycleRun 1 with
                        JobId = job.JobId
                        StartedAt = fire
                }

                let advanced =
                    JobLifecycle.transition (JobLifecycle.Loop(5L, None)) (Some job) run fire JobLifecycle.Completed

                Some(fire, (advanced.Definition |> Option.defaultValue { job with NextRunAt = None }, left - 1)))
        ({ job with NextRunAt = Some first }, count)

let private utcAt (y: int) (mo: int) (d: int) (h: int) (mi: int) =
    DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc)

let private zonedTests =
    testList "InProcessJobScheduler — a zoned cron trigger" [

        test "0 7 * * * in Europe/London fires at 07:00 local on every day of 2026" {
            let job = {
                lifecycleJob with
                    Trigger = ZonedCronTrigger("0 7 * * *", "Europe/London")
            }

            let fires = loopFires job (utcAt 2026 1 1 7 0) 365

            Expect.equal (List.length fires) 365 "one fire a day"

            fires
            |> List.iteri (fun i fire ->
                let local =
                    TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(fire, DateTimeKind.Utc), londonZone)

                let day = DateTime(2026, 1, 1).AddDays(float i)
                let date = day.ToString "yyyy-MM-dd"
                Expect.equal (local.Date, local.Hour, local.Minute) (day, 7, 0) $"fire {i} is 07:00 on {date}")

            Expect.contains fires (utcAt 2026 3 29 6 0) "07:00 BST on the day the clocks go forward"
            Expect.contains fires (utcAt 2026 10 25 7 0) "07:00 GMT on the day they go back"
        }

        test "each local occurrence fires once across both changes" {
            let job = {
                lifecycleJob with
                    Trigger = ZonedCronTrigger("*/30 1 * * *", "Europe/London")
            }

            Expect.equal
                (loopFires job (utcAt 2026 3 28 1 0) 5)
                [
                    utcAt 2026 3 28 1 0
                    utcAt 2026 3 28 1 30
                    utcAt 2026 3 29 1 0
                    utcAt 2026 3 30 0 0
                    utcAt 2026 3 30 0 30
                ]
                "the skipped 01:00 and 01:30 of 29 March fire once, at 02:00 BST"

            Expect.equal
                (loopFires job (utcAt 2026 10 25 0 0) 3)
                [ utcAt 2026 10 25 0 0; utcAt 2026 10 25 0 30; utcAt 2026 10 26 1 0 ]
                "the repeated 01:00 and 01:30 of 25 October fire once each"
        }

        test "a job naming no zone stays UTC across the changes" {
            Expect.equal
                (loopFires lifecycleJob (utcAt 2026 3 29 0 0) 3)
                [ utcAt 2026 3 29 0 0; utcAt 2026 3 29 1 0; utcAt 2026 3 29 2 0 ]
                "0 * * * * keeps firing on the UTC hour"

            Expect.equal
                (Trigger.cron None "0 7 * * *")
                (CronTrigger "0 7 * * *")
                "no zone is the CronTrigger a job always had"

            let registration = zonedRegistration "team-a" (Trigger.cron None "0 7 * * *")

            Expect.equal
                (SchedulerPolicy.definitionFor lifecycleJob.JobId registration lifecycleNow)
                (SchedulerPolicy.definitionFor
                    lifecycleJob.JobId
                    {
                        registration with
                            Trigger = CronTrigger "0 7 * * *"
                    }
                    lifecycleNow)
                "and registers as it did"
        }

        test "firesAt names the occurrences computeNextRunAt does, and only those" {
            let trigger = ZonedCronTrigger("*/30 1 * * *", "Europe/London")

            Expect.isTrue (SchedulerPolicy.firesAt trigger (utcAt 2026 10 25 0 30)) "the first 01:30"
            Expect.isFalse (SchedulerPolicy.firesAt trigger (utcAt 2026 10 25 1 30)) "not the second"
            Expect.isTrue (SchedulerPolicy.firesAt trigger (utcAt 2026 3 29 1 0)) "the end of the spring gap"
            Expect.isFalse (SchedulerPolicy.firesAt (OnEvent "x") (utcAt 2026 3 29 1 0)) "never an event trigger"
        }

        testAsync "Schedule refuses an unknown zone as InvalidCron, naming the zone" {
            let dir = TempDir.forRun "jobsched-zoned"
            let scheduler = buildScheduler dir :> IJobScheduler

            scheduler.RegisterHandler(
                "zoned-handler",
                { new IJobHandler with
                    member _.Execute(_) = async { return JobResult.Success }
                }
            )

            let scope = "team-zoned-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            for zone in [ "Mars/Olympus_Mons"; "GMT Standard Time" ] do
                match! scheduler.Schedule(zonedRegistration scope (ZonedCronTrigger("0 7 * * *", zone))) with
                | Error(InvalidCron(expression, reason)) ->
                    Expect.equal expression "0 7 * * *" "the expression"
                    Expect.stringContains reason zone "the reason names the zone"
                | other -> failtestf "'%s' is refused at Schedule, got %A" zone other

            let! jobs = scheduler.ListJobs scope
            Expect.isEmpty jobs "nothing was persisted"
        }

        testAsync "a zoned job is persisted with its zone and its next 07:00 local" {
            let dir = TempDir.forRun "jobsched-zoned"
            let scheduler = buildScheduler dir :> IJobScheduler

            scheduler.RegisterHandler(
                "zoned-handler",
                { new IJobHandler with
                    member _.Execute(_) = async { return JobResult.Success }
                }
            )

            let scope = "team-zoned-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let trigger = Trigger.cron (Some "Europe/London") "0 7 * * *"

            match! scheduler.Schedule(zonedRegistration scope trigger) with
            | Ok(Scheduled jobId) ->
                let! stored = scheduler.Get(scope, jobId)
                let stored = stored |> Option.defaultWith (fun () -> failtest "the job is stored")
                Expect.equal stored.Trigger trigger "the zone is kept"

                let next =
                    stored.NextRunAt
                    |> Option.defaultWith (fun () -> failtest "a cron job has a next run")

                let local =
                    TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(next, DateTimeKind.Utc), londonZone)

                Expect.equal (local.Hour, local.Minute) (7, 0) "07:00 on London's wall clock"
            | other -> failtestf "Schedule: %A" other
        }

        testAsync "a definition stored before zones existed reads back unchanged, and a zoned one round-trips" {
            let dir = TempDir.forRun "jobsched-zoned"
            let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage

            let store =
                JobStore.create storage (InMemoryEventStore.InMemoryEventStore() :> IEventStore)

            let jobId = Guid.Parse "44444444-4444-4444-4444-444444444444"

            // The bytes a definition was stored as before a trigger could
            // name a zone.
            let storedBefore =
                """{"JobId":"44444444-4444-4444-4444-444444444444","ScopeId":"team-stored","Handler":"h","Payload":"{}","Trigger":{"CronTrigger":"0 7 * * *"},"Idempotency":null,"RetryPolicy":{"MaxAttempts":3,"InitialBackoff":30000.0,"MaxBackoff":1800000.0,"DeadLetterDestination":null},"ShardKey":null,"Precision":"Minute","Status":"Active","CreatedAt":"2026-03-01T09:00:00.0000000Z","CreatedBy":"alice","NextRunAt":"2026-03-01T07:00:00.0000000Z","LastRunAt":null,"LastRunStatus":null,"LastRunError":null,"ConsecutiveFailures":0,"Tags":{},"LastRunWarning":null}"""

            let! uploaded =
                storage.Upload(
                    ScopeKey.PlatformContainer,
                    $"jobs/team-stored/definitions/{jobId:N}.json",
                    Encoding.UTF8.GetBytes storedBefore
                )

            Expect.isOk uploaded "the fixture is written"

            let! read = store.Get("team-stored", jobId)

            let read =
                read |> Option.defaultWith (fun () -> failtest "the stored definition reads")

            Expect.equal read.Trigger (CronTrigger "0 7 * * *") "a stored cron trigger is still a UTC cron trigger"

            let zoned = {
                read with
                    Trigger = ZonedCronTrigger("0 7 * * *", "Europe/London")
            }

            let! saved = store.Update zoned
            Expect.isOk saved "the zoned definition is written"
            let! back = store.Get("team-stored", jobId)
            Expect.equal back (Some zoned) "and reads back with its zone"
        }
    ]

// ─── the composed lock and the replica pin ───────────────────────────
//
// `compose` resolves the deployment's lock before it builds the scheduler
// (`ServerApp.withDistributedLock`), so a shared lock reaches the cron-tick
// election, and the in-process scheduler's ReplicaCount pin lifts for it.

let private replicaConfig: ServerConfig = {
    ServerConfig.defaults with
        JobScheduler = InProcessJobScheduler
        MultiInstance = {
            ServerConfig.defaults.MultiInstance with
                ReplicaCount = 3
        }
}

let private validate (services: IServiceCollection option) =
    let validator =
        match services with
        | Some services ->
            JobSchedulerInstanceValidator.JobSchedulerInstanceValidator(replicaConfig, services = services)
        | None -> JobSchedulerInstanceValidator.JobSchedulerInstanceValidator(replicaConfig)

    (validator :> ConfigValidation.IConfigValidator).Validate()
    |> Async.RunSynchronously

let sharedLockTests =
    testList "the composed lock" [
        test "the in-process lock keeps the replica pin" {
            let services = ServiceCollection() :> IServiceCollection

            services.AddSingleton<IDistributedLock>(InProcessDistributedLock.shared)
            |> ignore

            match validate (Some services) with
            | ConfigValidation.Error _ -> ()
            | _ -> failtest "three replicas over the in-process lock each run every due job"
        }

        test "a shared lock lifts the replica pin for the scheduler" {
            let services = ServiceCollection() :> IServiceCollection

            services.AddSingleton<IDistributedLock>(InProcessDistributedLock.shared)
            |> ignore

            services.AddSingleton<IDistributedLock>(InProcessDistributedLock.create ())
            |> ignore

            match validate (Some services) with
            | ConfigValidation.Error e ->
                failtestf "a shared lock makes the cron tick an election, so the pin lifts: %s" e
            | _ -> ()
        }

        test "with no composition to read, the pin stands" {
            match validate None with
            | ConfigValidation.Error _ -> ()
            | _ -> failtest "a validator with no composition cannot see a shared lock"
        }

        test "SchedulerOptions.defaults is the single-instance scheduler" {
            let o = JobScheduler.SchedulerOptions.defaults
            Expect.isNone o.DistributedLock "no lock: the in-process default"
            Expect.isNone o.ExternalDispatcher "no backend: the reconciliation pass is off"
            Expect.isNone o.ProgressSink "no progress sink unless asked"
            Expect.isNone o.ScopeCarrier "the scheduler's own carrier"
        }

        test "progressSinkFor builds a sink only under FeatureMode.Enabled" {
            let deps (progress: FeatureMode) : JobScheduler.SchedulerDeps = {
                Store = Unchecked.defaultof<IJobStore>
                EventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                NotificationChannel = silentChannel
                Config = {
                    ServerConfig.defaults with
                        JobProgress = progress
                }
                Logger = Logger.silent
                ActivitySink = NoOpActivitySink() :> IActivitySink
            }

            Expect.isNone
                (JobScheduler.progressSinkFor (deps FeatureMode.Disabled))
                "nothing under FeatureMode.Disabled (GP 13)"

            Expect.isSome (JobScheduler.progressSinkFor (deps FeatureMode.Enabled)) "the fan-out sink when asked"
        }
    ]

// ─── One idempotency key, one job ────────────────────────────────────
//
// `Schedule` claims the key on the scheduler's lock across the lookup and
// the save, so concurrent callers (or two instances sharing a lock) leave one
// job; and a recurring job's key outlives its TTL while the job is live, so a
// restart a year on recovers the job rather than minting a second one.

/// A job store whose idempotency lookup is slow, so concurrent `Schedule`
/// calls all reach the lookup before any of them saves.
type private SlowLookupStore(inner: IJobStore) =
    interface IJobStore with
        member _.Save d = inner.Save d
        member _.Get(scope, jobId) = inner.Get(scope, jobId)

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            inner.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.EventTriggeredJobs(scopeId, eventType) =
            inner.EventTriggeredJobs(scopeId, eventType)

        member _.ListJobs scope = inner.ListJobs scope
        member _.Update d = inner.Update d

        member _.FindByIdempotencyKey(scope, key, ttl, now) = async {
            do! Async.Sleep 50
            return! inner.FindByIdempotencyKey(scope, key, ttl, now)
        }

        member _.RecordRun run = inner.RecordRun run

        member _.GetRecentRuns(scope, jobId, count) =
            inner.GetRecentRuns(scope, jobId, count)

        member _.DueJobs(scope, now) = inner.DueJobs(scope, now)

        member _.AwaitingExternalRuns(scope, limit) =
            inner.AwaitingExternalRuns(scope, limit)

        member _.ListScopesWithJobs() = inner.ListScopesWithJobs()

/// A scheduler over `store`, with `lock` as its lease primitive, and the
/// `keyed` handler registered.
let private keyedScheduler (store: IJobStore) (lock: IDistributedLock option) : IJobScheduler =
    let scheduler =
        JobScheduler.create
            ({
                Store = store
                EventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                NotificationChannel = silentChannel
                Config = ServerConfig.defaults
                Logger = Logger.silent
                ActivitySink = (NoOpActivitySink() :> IActivitySink)
            }
            : JobScheduler.SchedulerDeps)
            {
                JobScheduler.SchedulerOptions.defaults with
                    DistributedLock = lock
            }
        :> IJobScheduler

    scheduler.RegisterHandler(
        "keyed",
        { new IJobHandler with
            member _.Execute(_) = async { return JobResult.Success }
        }
    )

    scheduler

let private OneYear = 60 * 60 * 24 * 365

let private keyedRegistration (scope: string) (trigger: Trigger) : JobRegistration = {
    zonedRegistration scope trigger with
        Handler = "keyed"
        Idempotency =
            Some {
                Key = "daily-report"
                TtlSeconds = OneYear
            }
}

/// A job carrying `registration`'s key, created two years ago, in `status`.
let private agedJob (registration: JobRegistration) (status: JobStatus) : JobDefinition = {
    SchedulerPolicy.definitionFor (Guid.NewGuid()) registration (DateTime.UtcNow.AddYears -2) with
        Status = status
}

let private blobStore (dir: TempDir) =
    JobStore.create
        (LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage)
        (InMemoryEventStore.InMemoryEventStore() :> IEventStore)

let private scheduleAll (schedulers: IJobScheduler list) (registration: JobRegistration) =
    schedulers
    |> List.map (fun scheduler -> scheduler.Schedule registration)
    |> Async.Parallel
    |> Async.RunSynchronously

let private jobId (result: Result<ScheduleOutcome, ScheduleError>) =
    match result with
    | Ok outcome -> ScheduleOutcome.jobId outcome
    | Error e -> failtestf "Schedule refused: %A" e

let private idempotencyClaimTests =
    testList "InProcessJobScheduler — one idempotency key, one job" [
        test "concurrent Schedule calls with one key leave one job" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = SlowLookupStore(blobStore dir) :> IJobStore
            let scheduler = keyedScheduler store None
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let registration = keyedRegistration scope (CronTrigger "0 7 * * *")

            let results = scheduleAll (List.replicate 8 scheduler) registration
            let ids = results |> Array.map jobId |> Array.distinct
            let jobs = store.ListJobs scope |> Async.RunSynchronously

            Expect.equal jobs.Length 1 "eight concurrent calls with one key persist one job"
            Expect.equal ids [| jobs.Head.JobId |] "every caller is answered with that job"
        }

        test "two schedulers sharing a lock leave one job" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = SlowLookupStore(blobStore dir) :> IJobStore
            let shared = InProcessDistributedLock.create ()
            let first = keyedScheduler store (Some shared)
            let second = keyedScheduler store (Some shared)
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let registration = keyedRegistration scope (CronTrigger "0 7 * * *")

            scheduleAll [ first; second; first; second ] registration |> ignore
            let jobs = store.ListJobs scope |> Async.RunSynchronously

            Expect.equal jobs.Length 1 "two instances booting together persist one job"
        }

        test "a recurring job past its key's TTL is found, not re-minted" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = blobStore dir
            let scheduler = keyedScheduler store None
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let registration = keyedRegistration scope (CronTrigger "0 7 * * *")
            let live = agedJob registration Active
            store.Save live |> Async.RunSynchronously |> Result.defaultWith (failtestf "%A")

            let result = scheduler.Schedule registration |> Async.RunSynchronously
            let jobs = store.ListJobs scope |> Async.RunSynchronously

            Expect.equal result (Ok(Coalesced live.JobId)) "the live job is recovered by its key"
            Expect.equal jobs.Length 1 "no second cron job beside the live one"
        }

        test "a disabled recurring job past its key's TTL is found, not re-minted" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = blobStore dir
            let scheduler = keyedScheduler store None
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let registration =
                keyedRegistration scope (ZonedCronTrigger("0 7 * * *", "Europe/London"))

            let disabled = agedJob registration Disabled

            store.Save disabled
            |> Async.RunSynchronously
            |> Result.defaultWith (failtestf "%A")

            let result = scheduler.Schedule registration |> Async.RunSynchronously

            Expect.equal result (Ok(Coalesced disabled.JobId)) "a disable is not undone by a re-registration"
        }

        test "a cancelled recurring job past its key's TTL is replaced" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = blobStore dir
            let scheduler = keyedScheduler store None
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let registration = keyedRegistration scope (CronTrigger "0 7 * * *")
            let cancelled = agedJob registration Cancelled

            store.Save cancelled
            |> Async.RunSynchronously
            |> Result.defaultWith (failtestf "%A")

            match scheduler.Schedule registration |> Async.RunSynchronously with
            | Ok(Scheduled fresh) -> Expect.notEqual fresh cancelled.JobId "a fresh job, not the cancelled one"
            | other -> failtestf "expected a fresh job, got %A" other
        }

        test "a one-off job's key still lapses at its TTL" {
            let dir = TempDir.forRun "jobsched-tests"
            let store = blobStore dir
            let scheduler = keyedScheduler store None
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let registration = keyedRegistration scope Manual
            let aged = agedJob registration Active
            store.Save aged |> Async.RunSynchronously |> Result.defaultWith (failtestf "%A")

            match scheduler.Schedule registration |> Async.RunSynchronously with
            | Ok(Scheduled fresh) -> Expect.notEqual fresh aged.JobId "past its TTL the key admits a new job"
            | other -> failtestf "expected a fresh job, got %A" other
        }
    ]

/// The external compute hand-off arms, bound to this scheduler: a pass is
/// `ReconcileAwaitingExternal` with the arm's cap.
let private handOffContractTests =
    IJobSchedulerContract.handOffTests "InProcessJobScheduler" (fun dispatcher ->
        let fixture = buildHandoff dispatcher

        {
            Scheduler = fixture.Scheduler :> IJobScheduler
            ScopeId = "handoff-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            Reconcile = fun perScopeCap -> fixture.Scheduler.ReconcileAwaitingExternal perScopeCap
            Close = fun () -> (fixture :> IDisposable).Dispose()
        })

// ─── The event lookup ────────────────────────────────────────────

/// A blob storage counting the operations that pass through it.
type private CountingStorage(inner: IBlobStorage) =
    let mutable operations = 0

    let counted (call: 'T) : 'T =
        Threading.Interlocked.Increment(&operations) |> ignore
        call

    /// Every operation so far.
    member _.Operations = Threading.Volatile.Read(&operations)

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            counted (inner.ComposeFrom(container, blobName, parts))

        member _.Upload(container, blobName, content) =
            counted (inner.Upload(container, blobName, content))

        member _.Download(container, blobName) =
            counted (inner.Download(container, blobName))

        member _.Delete(container, blobName) =
            counted (inner.Delete(container, blobName))

        member _.List(container, prefix) = counted (inner.List(container, prefix))

        member _.Exists(container, blobName) =
            counted (inner.Exists(container, blobName))

        member _.GetMetadata(container, blobName) =
            counted (inner.GetMetadata(container, blobName))

        member _.DownloadRange(container, blobName, offset, length) =
            counted (inner.DownloadRange(container, blobName, offset, length))

        member _.Erase(container, prefix, policy, dryRun) =
            counted (inner.Erase(container, prefix, policy, dryRun))

/// The event the lookup tests write, and the two jobs a scope holds for it.
[<Literal>]
let private Restocked = "shop.restocked"

/// `held` stored jobs of one scope: two triggered by `Restocked`, and the
/// rest cron jobs, manual jobs and jobs triggered by events no test writes.
let private heldJobs (scopeId: string) (held: int) : JobDefinition list = [
    for i in 1..held ->
        {
            JobId = Guid.NewGuid()
            ScopeId = scopeId
            Handler = "shop.job"
            Payload = sprintf "{\"n\":%d}" i
            Trigger =
                if i <= 2 then OnEvent Restocked
                elif i % 3 = 0 then CronTrigger "0 6 * * *"
                elif i % 3 = 1 then Manual
                else OnEvent(sprintf "shop.sold-%d" i)
            Idempotency = None
            RetryPolicy = JobRetryPolicy.defaults
            ShardKey = None
            Precision = Minute
            Status = Active
            CreatedAt = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(float i)
            CreatedBy = "shop"
            NextRunAt = None
            LastRunAt = None
            LastRunStatus = None
            LastRunError = None
            ConsecutiveFailures = 0
            Tags = Map.empty
            LastRunWarning = None
        }
]

/// A store and a scheduler over `storage`, as one replica of a host has them.
let private replicaOver (storage: IBlobStorage) : IJobStore * JobScheduler.InProcessJobScheduler =
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = JobStore.create storage eventStore

    store,
    JobScheduler.create
        ({
            Store = store
            EventStore = eventStore
            NotificationChannel = silentChannel
            Config = ServerConfig.defaults
            Logger = Logger.silent
            ActivitySink = (NoOpActivitySink() :> IActivitySink)
        }
        : JobScheduler.SchedulerDeps)
        JobScheduler.SchedulerOptions.defaults

let private lookupScope () =
    "shop-" + Guid.NewGuid().ToString("N").Substring(0, 8)

let private restocked (scheduler: JobScheduler.InProcessJobScheduler) (scope: string) =
    (scheduler :> IJobScheduler).NotifyEventWritten(scope, Restocked, Guid.NewGuid())
    |> Async.RunSynchronously

/// The storage operations one `Restocked` event costs a stopped scheduler
/// (it looks its jobs up and dispatches nothing) over a scope holding
/// `held` jobs, once the scope has seen an event, and the jobs the store
/// answers for the event.
let private eventCost (held: int) : int * int =
    let counting = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage())
    let store, scheduler = replicaOver counting
    stopScheduler scheduler
    let scope = lookupScope ()

    for job in heldJobs scope held do
        store.Save job |> Async.RunSynchronously |> Result.defaultWith (failtestf "%A")

    restocked scheduler scope
    let before = counting.Operations
    restocked scheduler scope
    let cost = counting.Operations - before
    let triggered = store.EventTriggeredJobs(scope, Restocked) |> Async.RunSynchronously
    cost, triggered.Length

/// A handler counting its runs.
type private CountingHandler() =
    let mutable runs = 0

    member _.Runs = Threading.Volatile.Read(&runs)

    interface IJobHandler with
        member _.Execute _ = async {
            Threading.Interlocked.Increment(&runs) |> ignore
            return JobResult.Success
        }

let private onRestocked (scope: string) : JobRegistration = {
    ScopeId = scope
    Handler = "shop.restock-report"
    Payload = ""
    Trigger = OnEvent Restocked
    Idempotency = None
    RetryPolicy = JobRetryPolicy.defaults
    ShardKey = None
    Precision = Minute
    CreatedBy = "shop"
    Tags = Map.empty
}

let private eventLookupTests =
    testList "InProcessJobScheduler — the event lookup" [
        test "an event costs the scheduler the same storage operations with ten jobs as with ten thousand" {
            let few, many = eventCost 10, eventCost 10000
            printfn "[EventLookup] storage operations per event: 10 jobs %A, 10000 jobs %A" few many
            Expect.equal (snd few) 2 "the event's two jobs are found among ten"
            Expect.equal many few "ten thousand jobs cost an event what ten do, and the same two are found"
        }

        test "a job saved through one replica fires on the next event written through another" {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let _, writer = replicaOver storage
            let _, reader = replicaOver storage
            let handler = CountingHandler()
            (reader :> IJobScheduler).RegisterHandler("shop.restock-report", handler)
            (writer :> IJobScheduler).RegisterHandler("shop.restock-report", handler)
            let scope = lookupScope ()

            try
                // The reader has answered an event before the job exists.
                restocked reader scope
                Expect.equal handler.Runs 0 "nothing is triggered yet"

                match (writer :> IJobScheduler).Schedule(onRestocked scope) |> Async.RunSynchronously with
                | Ok(Scheduled _) -> ()
                | other -> failtestf "expected a scheduled job, got %A" other

                restocked reader scope
                Expect.isTrue (waitFor (fun () -> handler.Runs = 1)) "the other replica's next event fired the job"
            finally
                stopScheduler writer
                stopScheduler reader
        }

        test "a store an earlier release wrote, with no on-event index, fires its jobs with no migration step" {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = lookupScope ()
            let earlier, _ = replicaOver storage

            for job in heldJobs scope 30 do
                earlier.Save job
                |> Async.RunSynchronously
                |> Result.defaultWith (failtestf "%A")

            // What an earlier release left: the definitions, and no on-event
            // index or marker.
            let indexBlobs =
                storage.List("_platform", $"jobs/{scope}/_on-event") |> Async.RunSynchronously

            Expect.isNonEmpty indexBlobs "this release indexed the jobs as it saved them"

            for name in indexBlobs do
                storage.Delete("_platform", name) |> Async.RunSynchronously |> ignore

            let counting = CountingStorage(storage)
            let _, upgraded = replicaOver counting
            let handler = CountingHandler()
            (upgraded :> IJobScheduler).RegisterHandler("shop.job", handler)

            restocked upgraded scope
            Expect.isTrue (waitFor (fun () -> handler.Runs = 2)) "the first event fired both jobs the store held"
            stopScheduler upgraded

            let cost (replica: JobScheduler.InProcessJobScheduler) =
                let before = counting.Operations
                restocked replica scope
                counting.Operations - before

            let indexed = cost upgraded
            let _, other = replicaOver counting
            stopScheduler other
            let first, later = cost other, cost other
            let written, _ = eventCost 10

            Expect.equal
                indexed
                written
                "after its first event the scope costs an event what a scope this release wrote does"

            Expect.equal later indexed "another replica reads the same index"
            Expect.equal first (later + 1) "another replica asks once whether the scope is indexed"
        }
    ]

let tests =
    let factory () =
        let scheduler = buildScheduler (TempDir.forRun "jobsched-tests") :> IJobScheduler
        let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
        scheduler, "team-a-" + suffix, "team-b-" + suffix

    testList "InProcessJobScheduler" [
        IJobSchedulerContract.tests "InProcessJobScheduler" factory
        IJobSchedulerContract.failingStoreTests "InProcessJobScheduler" (fun decorate handler ->
            let dir = TempDir.forRun "jobsched-tests"
            let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let scheduler =
                JobScheduler.create
                    ({
                        Store = decorate (JobStore.create storage eventStore)
                        EventStore = eventStore
                        NotificationChannel = silentChannel
                        Config = ServerConfig.defaults
                        Logger = Logger.silent
                        ActivitySink = (NoOpActivitySink() :> IActivitySink)
                    }
                    : JobScheduler.SchedulerDeps)
                    JobScheduler.SchedulerOptions.defaults
                :> IJobScheduler

            scheduler.RegisterHandler(
                handler,
                { new IJobHandler with
                    member _.Execute(_) = async { return JobResult.Success }
                }
            )

            scheduler, "team-" + Guid.NewGuid().ToString("N").Substring(0, 8))
        restartContractTests
        carriedScopeContractTests
        // The carrier binding, over schedulers nothing has bound.
        IScopeCarrierBindingContract.tests "InProcessJobScheduler" (fun () -> restartBindingWith false)
        telemetryTests
        catchUpTests
        handoffTests
        handOffContractTests
        defect1064Tests
        pinTests
        lifecycleTests
        zonedTests
        sharedLockTests
        idempotencyClaimTests
        eventLookupTests
    ]