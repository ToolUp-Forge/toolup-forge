// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DelegateCompactionJobTests

// Delegated tables compacted on the schedule a composition declares, each
// through the fact tier `FactsCompose.withOptions` composes:
//
//   1. Under an after-commit schedule a year's series read of a table loaded a
//      day at a time stays within a stated number of storage operations, and
//      at most one compaction of a scope is pending.
//   2. A compaction that fails, or that could not be asked for, leaves the
//      commit landed and readable, and is reported.
//   3. A tick with nothing new to copy writes nothing, at a stated cost.
//   4. With nothing declared nothing is compacted and the composition is told;
//      each of the three declarations quiets it.

open System
open System.Collections.Concurrent
open System.Threading
open Expecto
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.InProcess.DelegateHistoryHarness
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── A scheduler the test drives ─────────────────────────────────────

/// A scheduler that honours an idempotency key and queues what it fires, so a
/// test says when a run happens. `Drain` runs what is queued, one attempt each.
type private QueuedScheduler() =
    let handlers = ConcurrentDictionary<string, IJobHandler>()
    let keys = ConcurrentDictionary<string, JobId>()

    let jobs = ConcurrentDictionary<JobId, ResolvedScope * JobRegistration>()

    let queued = ConcurrentQueue<JobId>()

    let run (attempt: int) (jobId: JobId) =
        let scope, registration = jobs[jobId]

        handlers[registration.Handler].Execute {
            jobContext scope registration.Payload with
                JobId = jobId
                Attempt = attempt
                Trigger = registration.Trigger
        }
        |> Async.RunSynchronously

    member val RefuseTriggers = false with get, set
    member val Throws = false with get, set
    member _.Handlers = List.ofSeq handlers.Keys
    member _.Jobs = [ for KeyValue(id, (scope, registration)) in jobs -> id, scope, registration ]
    member _.Queued = queued.Count

    /// Run one job now, as `attempt`.
    member _.Run(jobId: JobId, ?attempt: int) = run (defaultArg attempt 1) jobId

    /// Run everything queued, in order.
    member _.Drain() : JobResult list = [
        while not queued.IsEmpty do
            match queued.TryDequeue() with
            | true, jobId -> run 1 jobId
            | _ -> ()
    ]

    interface IJobScheduler with
        member _.RegisterHandler(name, handler) = handlers[name] <- handler

        member _.RegisterHandlerAsync(name, handler) = async {
            handlers[name] <- handler
            return Ok()
        }

        member _.Schedule(scope: ResolvedScope, registration: JobRegistration) = async {
            let key = registration.ScopeId + "|" + (Option.get registration.Idempotency).Key
            let id = Guid.NewGuid()

            if keys.TryAdd(key, id) then
                jobs[id] <- (scope, registration)
                return Ok(Scheduled id)
            else
                return Ok(Coalesced keys[key])
        }

        // The jobs the fact tier declares for itself at start: never queued here.
        member _.Schedule(_: JobRegistration) = async { return Ok(Scheduled(Guid.NewGuid())) }

        member this.TriggerOnce(_, jobId, _) = async {
            if this.Throws then
                failwith "scheduler down"

            if this.RefuseTriggers then
                return Error TriggerError.SchedulerStopping
            else
                queued.Enqueue jobId
                return Ok()
        }

        member _.Cancel(_, _) = async { return Ok() }
        member _.Disable(_, _) = async { return Ok() }
        member _.Enable(_, _) = async { return Ok() }
        member _.Get(_, _) = async { return None }
        member _.ListJobs _ = async { return [] }
        member _.ListJobsUnderKey(_, _, _) = async { return [] }
        member _.GetRecentRuns(_, _, _) = async { return [] }
        member _.NotifyEventWritten(_, _, _) = async { return () }

// ─── The composition ─────────────────────────────────────────────────

type private Composed = {
    Services: IServiceProvider
    Writer: IFactTableWriter
    Scope: ResolvedScope
    Events: IEventStore
}

let private enabled = {
    ServerApp.empty with
        Config = {
            ServerConfig.defaults with
                Stores = {
                    ServerConfig.defaults.Stores with
                        FactStore = FeatureMode.Enabled
                }
        }
}

let private delegating: FactsComposeOptions = {
    FactsComposeOptions.defaults with
        DelegateFacts = [ TableId ]
}

/// The fact tier `options` composes over `storage`, its hosted services
/// started as a host starts them, with `extra` registered beside it.
let private composeWith
    (extra: IServiceCollection -> unit)
    (storage: IBlobStorage)
    (scheduler: IJobScheduler option)
    (logger: ILogger)
    (options: FactsComposeOptions)
    : Composed =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let services =
        (ServiceCollection() :> IServiceCollection)
            .AddSingleton<IBlobStorage>(storage)
            .AddSingleton<IEventStore>(events)
            .AddSingleton<IMetricRegistry>(registry)
            .AddSingleton<IFactTableRegistry>(tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination)
            .AddSingleton<ILogger>(logger)

    match scheduler with
    | Some scheduler -> services.AddSingleton<IJobScheduler>(scheduler) |> ignore
    | None -> ()

    extra services

    match ServerApp.serviceConfig (FactsCompose.withOptions options enabled) with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composition registers nothing"

    let sp = services.BuildServiceProvider()

    for hosted in sp.GetServices<IHostedService>() do
        hosted.StartAsync(CancellationToken.None).Wait()

    {
        Services = sp
        Writer = sp.GetRequiredService<IFactTableWriter>()
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString "N")
        Events = events
    }

let private compose = composeWith ignore

/// Commit day `n` of the table, outside any delivery or request.
let private commitDay (c: Composed) (n: int) : FactTableCommit =
    let ok label (result: Result<'T, FactTableWriteError>) =
        match result with
        | Ok value -> value
        | Error e -> failtestf "%s day %d: %s" label n (FactTableWriteError.describe e)

    let options =
        FactTableRunOptions.none
        |> FactTableRunOptions.withInputs [ inputOf n "a" ]
        |> FactTableRunOptions.forSlice (day n)

    let run =
        c.Writer.OpenRun(c.Scope, TableId, options = options)
        |> Async.RunSynchronously
        |> ok "open"

    c.Writer.WriteRows(c.Scope, run.RunId, rowsOf n 0m)
    |> Async.RunSynchronously
    |> ok "write"
    |> ignore

    c.Writer.Commit(c.Scope, run.RunId) |> Async.RunSynchronously |> ok "commit"

/// The watched shop's sales from day `from` to day `until`, read by a new
/// instance over `storage`, so nothing the loading instance cached answers it.
let private series (storage: IBlobStorage) (scope: ResolvedScope) (from: int) (until: int) : Fact list =
    let reader = compose storage None quiet delegating

    reader.Services
        .GetRequiredService<IFactStore>()
        .Query(
            scope,
            {
                FactQuery.all with
                    Metric = Some(MetricRef Sales)
                    SubjectBranch =
                        Some {
                            Hierarchy = "sites"
                            PathPrefix = Some watched
                            Level = None
                        }
                    PeriodOverlaps = Some(period (dayStart from) (dayStart (until + 1)) None)
            }
        )
    |> TestScope.ok
    |> Async.RunSynchronously

/// `delegating`, with its tables compacted on `schedule`.
let private declaring (schedule: DelegateCompactionSchedule) : FactsComposeOptions = {
    delegating with
        DelegateCompaction = Some schedule
}

let private afterCommit = declaring DelegateCompactionSchedule.AfterCommit

/// Every blob the maintenance call wrote in the scope.
let private blocksOf (storage: IBlobStorage) (scope: ResolvedScope) : string list =
    storage.List(scope.ScopeId, DelegateRoot + "blocks/") |> Async.RunSynchronously

/// The reports the job recorded in the scope, oldest first.
let private recorded (c: Composed) : DelegateTablesCompactedEvent list =
    c.Events.ReadByType(c.Scope.ScopeId, DelegateCompactionJob.CompactedType)
    |> Async.RunSynchronously
    |> List.sortBy _.OccurredAt
    |> List.map (fun e ->
        System.Text.Json.JsonSerializer.Deserialize<DelegateTablesCompactedEvent>(
            e.Payload,
            ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
        ))

/// A logger that keeps its warnings.
type private Warnings() =
    let kept = ConcurrentQueue<string>()
    member _.All = List.ofSeq kept

    interface ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn message = kept.Enqueue message
        member _.Error(message, _) = kept.Enqueue message

// ─── 1. After each commit ────────────────────────────────────────────

/// The operations a cold 364-day series read may cost: the head, the period
/// index root and one block for each 64-day range the year meets.
[<Literal>]
let private SeriesOperations = 9

let private afterCommitTests =
    testList "after a commit" [
        test "a 364-day series read stays within nine storage operations as daily commits arrive" {
            let storage = CountingStorage(InMemoryBlobStorage())
            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet afterCommit
            let reads = ResizeArray<int * int * Traffic>()

            for n in 1..376 do
                commitDay c n |> ignore

                for result in scheduler.Drain() do
                    Expect.equal result JobResult.Success (sprintf "the compaction day %d asked for" n)

                if n >= 364 then
                    let mark = storage.Now
                    let read = series storage c.Scope (n - 363) n
                    reads.Add((n, read.Length, Split.Since(storage.Now, mark).Table))

            for n, days, cost in reads do
                printfn "a cold 364-day series after %d daily commits: %O" n cost
                Expect.equal days 364 "every day the shop has"

                Expect.isLessThanOrEqual
                    cost.Operations
                    SeriesOperations
                    (sprintf "day %d: the head, the period index root and one block a range" n)

            Expect.hasLength scheduler.Jobs 1 "one job, reused by every commit"
        }

        test "commits that land while a compaction is pending ask for no second one, and it copies them all" {
            for storage in
                [
                    // With conditional writes, and without them.
                    InMemoryBlobStorage() :> IBlobStorage
                    CountingStorage(InMemoryBlobStorage())
                ] do
                let scheduler = QueuedScheduler()
                let c = compose storage (Some scheduler) quiet afterCommit

                for n in 1..5 do
                    commitDay c n |> ignore

                Expect.equal scheduler.Queued 1 "one run pending for five commits"
                Expect.equal (scheduler.Drain()) [ JobResult.Success ] "it runs once"

                Expect.equal
                    (recorded c |> List.map (_.Report >> _.Ranges))
                    [ 1 ]
                    "and copied the range all five are in"

                let blocks = blocksOf storage c.Scope
                Expect.isNonEmpty blocks "its blocks"

                commitDay c 6 |> ignore
                Expect.equal scheduler.Queued 1 "the next commit asks again"
                scheduler.Drain() |> ignore

                Expect.isEmpty
                    (Set.intersect (Set.ofList blocks) (Set.ofList (blocksOf storage c.Scope)))
                    "and its run replaced the range's blocks"
        }

        test "a commit that lands once a run has begun reading asks for the next one" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet afterCommit
            let queuedMeanwhile = ref 0

            let report: DelegateCompactionReport = {
                Tables = 1
                Ranges = 0
                Written = 0
                Removed = 0
                Skipped = []
            }

            // The registered handler's own steps, with a commit landing while
            // the call is under way.
            let overlapped =
                DelegateCompactionJob.handler
                    DelegateCompactionSchedule.AfterCommit
                    storage
                    c.Events
                    (fun _ -> async {
                        commitDay c 2 |> ignore
                        queuedMeanwhile.Value <- scheduler.Queued
                        return report
                    })
                    (fun () -> DateTime.UtcNow)
                    quiet

            commitDay c 1 |> ignore
            Expect.equal scheduler.Queued 1 "the first commit's run is pending"

            overlapped.Execute(jobContext c.Scope "")
            |> Async.RunSynchronously
            |> fun result -> Expect.equal result JobResult.Success "the overlapped run"

            Expect.equal queuedMeanwhile.Value 2 "the commit the run may not have read asked for another"
        }

        test "a commit answered again asks again, so a process that stopped before asking is made good" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet afterCommit
            let commit = commitDay c 1
            scheduler.Drain() |> ignore

            let runId =
                match c.Writer.Runs(c.Scope, TableId) |> Async.RunSynchronously with
                | Ok [ run ] -> run.RunId
                | other -> failtestf "expected one run, got %A" other

            Expect.equal
                (c.Writer.Commit(c.Scope, runId) |> Async.RunSynchronously)
                (Ok commit)
                "the same commit answers"

            Expect.equal scheduler.Queued 1 "and a run for it"
        }

        test "a run a stopped process never began is asked for again once its request lapses" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scope = "team-lapse"
            let now = ref (DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc))

            let claim () =
                DelegateCompactionRequest.claim storage (fun () -> now.Value) scope
                |> Async.RunSynchronously

            Expect.isTrue (claim ()) "the first ask"
            now.Value <- now.Value.AddMinutes 59.0
            Expect.isFalse (claim ()) "stands for an hour"
            now.Value <- now.Value.AddMinutes 2.0
            Expect.isTrue (claim ()) "then lapses"
            Expect.isFalse (claim ()) "and the new one stands"

            storage.Upload(scope, DelegateCompactionRequest.Name, "damaged"B)
            |> Async.RunSynchronously
            |> ignore

            Expect.isTrue (claim ()) "a request that does not read bounds nothing"
        }

        test "a delivery's commits ask once, when the delivery completes" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet afterCommit
            let during = ref -1

            let load =
                { new IJobHandler with
                    member _.Execute _ = async {
                        for n in 1..3 do
                            commitDay c n |> ignore

                        during.Value <- scheduler.Queued
                        return JobResult.Success
                    }
                }

            (DeliveryCompleted.aroundJob "load" load).Execute(jobContext c.Scope "")
            |> Async.RunSynchronously
            |> ignore

            Expect.equal during.Value 0 "nothing asked for while the delivery runs"
            Expect.equal scheduler.Queued 1 "one run once it completed"
        }
    ]

// ─── 2. A compaction that fails ──────────────────────────────────────

let private failureTests =
    testList "a compaction that fails" [
        test "the commit has landed and reads, and the job reports the range and the reason" {
            let held = InMemoryBlobStorage()
            let refusing = ref true

            let storage =
                WriteRefusingBlobStorage(held, fun name -> refusing.Value && name.StartsWith(DelegateRoot + "blocks/"))
                :> IBlobStorage

            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet afterCommit
            let commit = commitDay c 1
            Expect.equal commit.Watermark.Sequence 1L "the commit answers as it landed"

            match scheduler.Drain() with
            | [ JobResult.TransientFailure reason ] ->
                Expect.stringContains reason TableId "the job names the table"
                Expect.stringContains reason WriteRefusingBlobStorage.Reason "and why"
            | other -> failtestf "expected the job to fail, got %A" other

            match recorded c with
            | [ failed ] -> Expect.hasLength failed.Report.Skipped 1 "the range it could not copy is on record"
            | other -> failtestf "expected one record, got %A" other

            Expect.hasLength (series storage c.Scope 1 1) 1 "the day the commit brought reads"

            // The retry, once the storage answers.
            refusing.Value <- false
            let jobId, _, _ = List.exactlyOne scheduler.Jobs
            Expect.equal (scheduler.Run(jobId, 2)) JobResult.Success "the retry copies what was missing"
            Expect.isNonEmpty (blocksOf storage c.Scope) "into its blocks"
        }

        test "the platform's scheduler records the failure on the job, and the commit had already answered" {
            let storage =
                WriteRefusingBlobStorage(
                    InMemoryBlobStorage(),
                    fun name -> name.StartsWith(DelegateRoot + "blocks/", StringComparison.Ordinal)
                )
                :> IBlobStorage

            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let scheduler =
                JobScheduler.create
                    ({
                        Store = JobStore.create storage events
                        EventStore = events
                        NotificationChannel = NotificationChannel.InMemoryNotificationChannel(None)
                        Config = ServerConfig.defaults
                        Logger = quiet
                        ActivitySink = Tracing.NoOpActivitySink()
                    }
                    : JobScheduler.SchedulerDeps)
                    JobScheduler.SchedulerOptions.defaults
                :> IJobScheduler

            (scheduler :?> IScopeCarrierBinding).BindScopeCarrier(ScopeCarrier.ephemeral ())

            let c = compose storage (Some scheduler) quiet afterCommit
            commitDay c 1 |> ignore

            let failedRun () =
                scheduler.ListJobs c.Scope.ScopeId
                |> Async.RunSynchronously
                |> List.filter (fun job -> job.Handler = DelegateCompactionJob.HandlerName)
                |> List.collect (fun job ->
                    scheduler.GetRecentRuns(c.Scope.ScopeId, job.JobId, 5) |> Async.RunSynchronously)
                |> List.tryPick _.Error

            // The dispatch is the scheduler's own; wait for its record.
            let deadline = DateTime.UtcNow.AddSeconds 30.0

            while (failedRun ()).IsNone && DateTime.UtcNow < deadline do
                Thread.Sleep 25

            match failedRun () with
            | Some error -> Expect.stringContains error TableId "the run's error names the table"
            | None -> failtest "the scheduler recorded no failed run"

            Expect.hasLength (series storage c.Scope 1 1) 1 "the commit stands"
        }

        test "an ask the scheduler refuses, or that throws, never reaches the commit, and the next commit asks again" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler(RefuseTriggers = true)
            let warnings = Warnings()
            let c = compose storage (Some scheduler) warnings afterCommit

            Expect.equal (commitDay c 1).Watermark.Sequence 1L "landed"
            Expect.exists warnings.All (_.Contains("trigger was refused")) "the refusal is logged"

            scheduler.RefuseTriggers <- false
            commitDay c 2 |> ignore
            Expect.equal scheduler.Queued 1 "the refused ask left nothing in the way"

            scheduler.Drain() |> ignore
            scheduler.Throws <- true
            Expect.equal (commitDay c 3).Watermark.Sequence 3L "landed"
            Expect.exists warnings.All (_.Contains("scheduler down")) "and the throw is logged"
        }

        test "a store that throws at the ask never reaches the commit" {
            let storage =
                WriteRefusingBlobStorage(
                    InMemoryBlobStorage(),
                    fun name ->
                        if name = DelegateCompactionRequest.Name then
                            failwith "storage down"

                        false
                )
                :> IBlobStorage

            let warnings = Warnings()
            let c = compose storage (Some(QueuedScheduler())) warnings afterCommit

            Expect.equal (commitDay c 1).Watermark.Sequence 1L "landed"
            Expect.exists warnings.All (_.Contains("storage down")) "and the throw is logged"
            Expect.hasLength (series storage c.Scope 1 1) 1 "the day reads"
        }
    ]

// ─── 3. On a cadence ─────────────────────────────────────────────────

let private nightly = CronTrigger "0 3 * * *"

let private principal: DeclaredPrincipal = {
    Name = "compaction"
    UserId = UserId "compaction"
    DisplayName = "Compaction"
}

let private cadenceTests =
    testList "on a cadence" [
        test "a run with nothing new to copy writes nothing, and costs at most three storage operations a table" {
            let storage = CountingStorage(InMemoryBlobStorage())
            let c = compose storage None quiet delegating

            for n in 1..130 do
                commitDay c n |> ignore

            /// The job of a new instance, so nothing an earlier one cached
            /// answers it, with the events it records.
            let instance () =
                let ticking = compose storage None quiet delegating

                DelegateCompactionJob.handler
                    (DelegateCompactionSchedule.OnCadence(nightly, [ principal ]))
                    storage
                    ticking.Events
                    (ticking.Services.GetRequiredService<DelegatedFactStore>().Compact)
                    (fun () -> DateTime.UtcNow)
                    quiet,
                { ticking with Scope = c.Scope }

            let tick (job: IJobHandler) (scope: ResolvedScope) =
                let mark = storage.Now

                let result =
                    job.Execute {
                        jobContext scope "" with
                            Trigger = nightly
                    }
                    |> Async.RunSynchronously

                Expect.equal result JobResult.Success "the tick"
                Split.Since(storage.Now, mark)

            let first, copied = instance ()
            tick first c.Scope |> ignore
            Expect.equal (recorded copied).Head.Report.Ranges 3 "the first tick copied the history"

            let second, idle = instance ()
            let cold = tick second c.Scope
            let warm = tick second c.Scope
            printfn "a tick with nothing new to copy: cold %O; warm %O" cold.Table warm.Table

            for cost in [ cold; warm ] do
                Expect.equal cost.Table.Writes 0 "no block written"
                Expect.equal cost.Table.Others 0 "none removed"
                Expect.equal cost.Tier.Operations 0 "and nothing outside the table"

            Expect.equal cold.Table.Operations 3 "the head, the period index root and one listing"
            Expect.equal warm.Table.Operations 2 "the same instance holds the root"
            Expect.isEmpty (recorded idle) "nor recorded"

            let empty = tick second (TestScope.resolved "team-with-no-table")
            printfn "a tick over a scope the table never committed in: %O" empty.Table
            Expect.equal empty.Table.Writes 0 "a scope with no table writes nothing either"
        }

        test
            "the job is scheduled on the declared cadence in the scope each principal resolves to, and asks at no commit" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler()
            let key = ScopeKey.Team(TeamId("a" + Guid.NewGuid().ToString "N"))

            let resolver =
                DeclaredPrincipalResolver(
                    ToolUp.Platform.Testing.Fakes.TestSubjectResolver(Subject.AuthenticatedUser "declared"),
                    fun _ -> Some(StorageScope.ofKey true key)
                )

            let c =
                composeWith
                    (fun services -> services.AddSingleton<DeclaredPrincipalResolver> resolver |> ignore)
                    storage
                    (Some scheduler)
                    quiet
                    (declaring (DelegateCompactionSchedule.OnCadence(nightly, [ principal ])))

            match scheduler.Jobs with
            | [ jobId, scope, registration ] ->
                Expect.equal scope.Key (Some key) "the scope the deployment resolves"
                Expect.equal registration.Handler DelegateCompactionJob.HandlerName "the job"
                Expect.equal registration.Trigger nightly "on the cadence"

                commitDay c 1 |> ignore
                Expect.equal scheduler.Queued 0 "a commit asks for nothing"
                Expect.equal (scheduler.Run jobId) JobResult.Success "a tick runs"
            | other -> failtestf "expected one job, got %d" other.Length

            let warnings = Warnings()

            compose
                storage
                (Some(QueuedScheduler()))
                warnings
                (declaring (DelegateCompactionSchedule.OnCadence(nightly, [ principal ])))
            |> ignore

            Expect.exists warnings.All (_.Contains("not scheduled")) "a principal that does not resolve is logged"
        }

        test "a job on a cadence no longer declared compacts nothing and says so" {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            for schedule in
                [
                    DelegateCompactionSchedule.OnCadence(CronTrigger "0 4 * * *", [ principal ])
                    DelegateCompactionSchedule.AfterCommit
                ] do
                let ran = ref false

                let job =
                    DelegateCompactionJob.handler
                        schedule
                        storage
                        (InMemoryEventStore.InMemoryEventStore())
                        (fun _ ->
                            ran.Value <- true
                            failwith "not to be called")
                        (fun () -> DateTime.UtcNow)
                        quiet

                match
                    job.Execute {
                        jobContext (TestScope.resolved "team-old") "" with
                            Trigger = nightly
                    }
                    |> Async.RunSynchronously
                with
                | JobResult.SuccessWithWarning warning -> Expect.stringContains warning "0 3 * * *" "names the cadence"
                | other -> failtestf "expected a warning, got %A" other

                Expect.isFalse ran.Value "nothing compacted"

            Expect.notEqual
                (DelegateCompactionJob.cadenceRegistration "s" nightly).Idempotency
                (DelegateCompactionJob.cadenceRegistration "s" (CronTrigger "0 4 * * *")).Idempotency
                "a changed cadence is a job of its own"
        }

        test "a job that carries no resolved scope is refused" {
            let job =
                DelegateCompactionJob.handler
                    DelegateCompactionSchedule.AfterCommit
                    (InMemoryBlobStorage())
                    (InMemoryEventStore.InMemoryEventStore())
                    (fun _ -> failwith "not to be called")
                    (fun () -> DateTime.UtcNow)
                    quiet

            match
                job.Execute {
                    jobContext ResolvedScope.anonymous "" with
                        ScopeId = "team-bare"
                }
                |> Async.RunSynchronously
            with
            | JobResult.PermanentFailure reason -> Expect.stringContains reason "team-bare" "names the shard"
            | other -> failtestf "expected a refusal, got %A" other

            Expect.contains
                FactJobReissue.handlers
                DelegateCompactionJob.HandlerName
                "and the re-issue task re-mints its scope"
        }
    ]

// ─── 4. The declaration ──────────────────────────────────────────────

/// What the composition's startup check of the declaration answers.
let private finding (scheduler: IJobScheduler option) (app: ServerApp) : ConfigValidation.ValidationResult =
    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage()) |> ignore

    match scheduler with
    | Some scheduler -> services.AddSingleton<IJobScheduler>(scheduler) |> ignore
    | None -> ()

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composition registers nothing"

    RegisteredInstances.all<ConfigValidation.IConfigValidator> services
    |> List.filter (fun v -> v.Name = "fact-delegate-compaction")
    |> function
        | [ check ] -> check.Validate() |> Async.RunSynchronously
        | other -> failtestf "expected one check, got %d" other.Length

let private withOptions options app = FactsCompose.withOptions options app

let private declarationTests =
    testList "the declaration" [
        test "with nothing declared nothing is scheduled, no commit asks, and the composition is told by name" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let scheduler = QueuedScheduler()
            let c = compose storage (Some scheduler) quiet delegating
            commitDay c 1 |> ignore

            Expect.equal scheduler.Queued 0 "no run"
            Expect.isEmpty scheduler.Jobs "no job"

            Expect.isFalse
                (scheduler.Handlers |> List.contains DelegateCompactionJob.HandlerName)
                "no handler registered"

            Expect.isEmpty (blocksOf storage c.Scope) "nothing compacted"

            Expect.isEmpty
                (storage.List(c.Scope.ScopeId, DelegateRoot + "compaction/")
                 |> Async.RunSynchronously)
                "and nothing asked for"

            match finding (Some scheduler) (withOptions delegating enabled) with
            | ConfigValidation.ValidationResult.Warning message ->
                Expect.stringContains message TableId "the finding names the table"
                Expect.stringContains message "DelegateCompaction" "and the field to declare"
            | other -> failtestf "expected a warning, got %A" other
        }

        test "any of the three declarations quiets the finding, made in the same call or a later one" {
            let scheduler = Some(QueuedScheduler() :> IJobScheduler)

            for schedule in
                [
                    DelegateCompactionSchedule.AfterCommit
                    DelegateCompactionSchedule.OnCadence(nightly, [ principal ])
                    DelegateCompactionSchedule.NotScheduled "the host compacts after its nightly load"
                ] do
                Expect.equal
                    (finding scheduler (withOptions (declaring schedule) enabled))
                    ConfigValidation.ValidationResult.Ok
                    (sprintf "%A" schedule)

                Expect.equal
                    (enabled
                     |> withOptions delegating
                     |> withOptions {
                         FactsComposeOptions.defaults with
                             DelegateCompaction = Some schedule
                     }
                     |> finding scheduler)
                    ConfigValidation.ValidationResult.Ok
                    (sprintf "%A, in a later call" schedule)
        }

        test "a schedule with no job scheduler to run on is told so, and one declared as not scheduled is not" {
            match finding None (withOptions afterCommit enabled) with
            | ConfigValidation.ValidationResult.Warning message ->
                Expect.stringContains message "IJobScheduler" "names what is missing"
            | other -> failtestf "expected a warning, got %A" other

            Expect.equal
                (finding
                    None
                    (withOptions (declaring (DelegateCompactionSchedule.NotScheduled "no series is read")) enabled))
                ConfigValidation.ValidationResult.Ok
                "nothing to run"
        }

        test "a declaration that could never compact is refused by the field's name" {
            let refused (options: FactsComposeOptions) (expected: string) =
                match FactsComposeOptions.refusals options with
                | refusal :: _ ->
                    let text = sprintf "%A" refusal
                    Expect.stringContains text "FactsComposeOptions.DelegateCompaction" "the field"
                    Expect.stringContains text expected "the reason"
                | [] -> failtestf "expected a refusal naming %s" expected

            refused { afterCommit with DelegateFacts = [] } "DelegateFacts"
            refused (declaring (DelegateCompactionSchedule.NotScheduled " ")) "reason"
            refused (declaring (DelegateCompactionSchedule.OnCadence(nightly, []))) "principal"
            refused (declaring (DelegateCompactionSchedule.OnCadence(Trigger.Manual, [ principal ]))) "AfterCommit"
            refused (declaring (DelegateCompactionSchedule.OnCadence(CronTrigger "nightly", [ principal ]))) "nightly"

            Expect.throwsC
                (fun () ->
                    finding None (enabled |> withOptions afterCommit |> withOptions afterCommit)
                    |> ignore)
                (fun ex -> Expect.stringContains (sprintf "%O" ex) "DelegateCompaction" "a second declaration")
        }
    ]

[<Tests>]
let tests =
    testList "Delegate compaction" [ afterCommitTests; failureTests; cadenceTests; declarationTests ]