// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ComposedHistoryLoadTests

// ─── A daily history loaded through the writer a host composes ──────
//
// A measurement pack. Six day-grain tables of a shop estate are loaded a
// day at a time, two days to a request (twelve commits), through the
// `IFactTableWriter` a host resolves, not through a writer built by hand:
//
//   * the fact tier is composed by `FactsCompose.withOptions` with the
//     default writer, or with every table delegated, the delivery trigger,
//     a tolerance trigger per metric and a slice-vintage binding, and
//     `FactBrowseHandler.withFactBrowse` over it, so whatever decorators
//     those compose functions apply are in the chain, in their order;
//   * the event store is the persistent one, under the job-notify
//     decorator, as `ComposeJobs.applyEventStoreDecorators` stacks them;
//   * the scheduler and its blob job store are the in-process ones
//     `ComposeJobs.registerJobScheduler` builds, holding fifty stored job
//     definitions, ten of them triggered by events;
//   * everything sits on one blob storage that counts each operation by
//     kind and by area, the names each listing returns and the bytes, and
//     the composed blob fact store is counted by call.
//
// Two things are not as a deployment has them, by name:
//
//   * the scheduler is stopped before the load. Its store, its event
//     lookup and `Schedule` run as they do in a host; it dispatches
//     nothing, so a triggered job's own reads (a narrative run's) are not
//     billed to the load, and every count is the same on every run;
//   * the disclosure gate a series read passes is the composed one, and
//     the blob storage is in memory, so the counts predict a deployment's
//     storage transactions and say nothing about its latency.
//
// Each figure is read for an early request and the last request of the
// load. A cost that is flat is a passing test; a cost that grows is a
// pending test named for what grows and for the phase that will pass it.
// The series read is made by a second composition over the same storage,
// as another instance of the host would make it, so no cache the loading
// instance warmed answers it.
//
// The default run is short: 8 days of 600 rows, and a series of 240 daily
// points. It shows every growth the long run shows, at a smaller size.
// `TOOLUP_COMPOSED_HISTORY_DAYS` lengthens the load (400 is the long run),
// `TOOLUP_COMPOSED_HISTORY_ROWS` sets the rows a day across the six tables
// (3000 is the long run), `TOOLUP_COMPOSED_HISTORY_SERIES_DAYS` the daily
// points of the series read (1200 is the long run), and
// `TOOLUP_COMPOSED_HISTORY_WRITERS` (`default` or `delegated`) runs one
// writer's loads alone.

open System
open System.Collections.Generic
open System.Threading
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── Sizes ───────────────────────────────────────────────────────────

let private sized (variable: string) (fallback: int) =
    match Environment.GetEnvironmentVariable variable with
    | null
    | "" -> fallback
    | text ->
        match Int32.TryParse text with
        | true, n when n > 0 -> n
        | _ -> failwithf "%s must be a positive whole number, not '%s'" variable text

/// Days loaded, in requests of two days.
let private Days = sized "TOOLUP_COMPOSED_HISTORY_DAYS" 8

/// Rows a day across the six tables.
let private RowsPerDay = sized "TOOLUP_COMPOSED_HISTORY_ROWS" 600

/// Daily points the series read returns.
let private SeriesDays = sized "TOOLUP_COMPOSED_HISTORY_SERIES_DAYS" 240

/// The writers whose loads run: the default writer (`false`), every table
/// delegated (`true`), or both.
let private Writers =
    match Environment.GetEnvironmentVariable "TOOLUP_COMPOSED_HISTORY_WRITERS" with
    | null
    | "" -> [ false; true ]
    | "default" -> [ false ]
    | "delegated" -> [ true ]
    | text -> failwithf "TOOLUP_COMPOSED_HISTORY_WRITERS must be 'default' or 'delegated', not '%s'" text

[<Literal>]
let private DaysPerRequest = 2

[<Literal>]
let private JobDefinitions = 50

[<Literal>]
let private EventJobs = 10

/// The request every early figure is read on: the second, so the first
/// commit of each table is behind it.
[<Literal>]
let private EarlyRequest = 2

let private Requests = max (EarlyRequest + 1) (Days / DaysPerRequest)

// ─── The estate ──────────────────────────────────────────────────────

let private tableIds = [ for t in 1..6 -> sprintf "shop-t%d" t ]

let private salesOf (table: string) = table + "-sales"
let private unitsOf (table: string) = table + "-units"

let private shopsPerTable = max 1 (RowsPerDay / tableIds.Length)

let private shopPath (i: int) = [ sprintf "r%d" (i % 10); sprintf "s%04d" i ]

/// The shop every tolerance trigger watches.
let private watched = shopPath 0

let private watchedKey = String.concat ">" watched

let private registryOf (tables: string list) : IMetricRegistry =
    MetricRegistry.build [
        for table in tables do
            for id in [ salesOf table; unitsOf table ] ->
                {
                    MetricRegistration.Module = "shops"
                    Definition = {
                        metric id id "count" "count" "" with
                            Direction = HigherIsBetter
                    }
                }
    ] [
        {
            SubjectRegistration.Module = "shops"
            Definition = {
                Id = "sites"
                Name = "Sites"
                Levels = [ "region"; "shop" ]
                Calendar = None
            }
        }
    ]

let private tableOf (id: string) : FactTableDefinition = {
    Id = id
    SchemaVersion = 1
    Hierarchy = "sites"
    Level = "shop"
    Columns = [
        FactTableDefinition.column (salesOf id) FactTableValueShape.Scalar
        FactTableDefinition.column (unitsOf id) FactTableValueShape.Scalar
    ]
    PeriodGrain = FactTablePeriodGrain.Day
    ProducingOperation = "shop-load"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = FactTableHistoryMode.AppendByRun
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

let private dayStart (n: int) =
    DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float (n - 1))

let private day (n: int) : TemporalExtent =
    period (dayStart n) (dayStart (n + 1)) (Some((dayStart n).ToString "yyyy-MM-dd"))

let private rowsOf (table: string) (shops: int) (n: int) : FactTableRow list = [
    for i in 0 .. shops - 1 ->
        {
            Subject = shopPath i
            Period = day n
            Values =
                Map.ofList [
                    salesOf table, scalar (decimal (100 + i + n % 13))
                    unitsOf table, scalar (decimal (10 + (i + n) % 7))
                ]
        }
]

let private inputOf (table: string) (n: int) =
    "sha256:"
    + Convert
        .ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(sprintf "%s/%d" table n)))
        .ToLowerInvariant()

// ─── Counting ────────────────────────────────────────────────────────

/// Every storage operation and fact-store call, by kind and area: a count,
/// the bytes it moved and, for a listing, the names it returned.
type private Tally() =
    let gate = obj ()
    let counts = Dictionary<string * string, int64[]>()

    member _.Add (kind: string) (area: string) (bytes: int64) (names: int64) =
        lock gate (fun () ->
            let key = kind, area

            let slot =
                match counts.TryGetValue key with
                | true, slot -> slot
                | _ ->
                    let slot = Array.zeroCreate 3
                    counts[key] <- slot
                    slot

            slot[0] <- slot[0] + 1L
            slot[1] <- slot[1] + bytes
            slot[2] <- slot[2] + names)

    member _.Snapshot() : Map<string * string, int64 * int64 * int64> =
        lock gate (fun () ->
            counts
            |> Seq.map (fun kv -> kv.Key, (kv.Value[0], kv.Value[1], kv.Value[2]))
            |> Map.ofSeq)

/// A segment that names one thing among many (a scope, a run, a job, an
/// index range), not a place: folded out of an area.
let private idLike (segment: string) =
    segment.Length >= 16
    && segment |> Seq.exists Char.IsDigit
    && segment |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '-' || c = '_')

/// A blob's area: the first two folders of its name that are not ids.
let private areaOf (name: string) =
    let segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries)

    let folders =
        if name.EndsWith "/" then
            segments
        else
            Array.truncate (max 0 (segments.Length - 1)) segments

    match folders |> Array.filter (idLike >> not) |> Array.truncate 2 with
    | [||] -> "(root)"
    | kept -> String.Join("/", kept)

/// Whether a write is a stored event: the persistent store's canonical
/// blob, not one of its index refs.
let private isEvent (name: string) =
    name.StartsWith("events/", StringComparison.Ordinal)
    && name.EndsWith(".json", StringComparison.Ordinal)
    && not (name.Contains "/_by-type/")
    && not (name.Contains "/_by-source/")

/// A blob storage counting what passes through it, conditional writes
/// included.
type private CountingBlobs(inner: InMemoryBlobStorage, tally: Tally) =
    let blobs = inner :> IBlobStorage
    let conditional = inner :> IConditionalBlobStorage

    // The writer blobs whose last download failed, so an existence check
    // that follows one is told apart from a check made before a download.
    let missed = Collections.Concurrent.ConcurrentDictionary<string * string, unit>()

    let isWriterBlob (name: string) =
        name.StartsWith("_fact-tables/", StringComparison.Ordinal)
        || name.StartsWith("_delegate-tables/", StringComparison.Ordinal)

    let read (container: string) (name: string) (result: Result<byte[], string>) =
        match result with
        | Ok bytes ->
            missed.TryRemove((container, name)) |> ignore
            tally.Add "read" (areaOf name) (int64 bytes.Length) 0L
        | Error _ ->
            if isWriterBlob name then
                missed[(container, name)] <- ()

            tally.Add "read-miss" (areaOf name) 0L 0L

    let written (container: string) (name: string) (bytes: int64) =
        missed.TryRemove((container, name)) |> ignore
        tally.Add "write" (areaOf name) bytes 0L

        if isEvent name then
            tally.Add "event" "events" 0L 0L

    interface IBlobStorage with
        member _.Upload(container, name, content) =
            written container name (int64 content.Length)
            blobs.Upload(container, name, content)

        member _.Download(container, name) = async {
            let! result = blobs.Download(container, name)
            read container name result
            return result
        }

        member _.Delete(container, name) =
            tally.Add "delete" (areaOf name) 0L 0L
            blobs.Delete(container, name)

        member _.List(container, prefix) = async {
            let! names = blobs.List(container, prefix)
            tally.Add "list" (areaOf prefix) 0L (int64 names.Length)
            return names
        }

        member _.Exists(container, name) =
            tally.Add "exists" (areaOf name) 0L 0L

            if missed.TryRemove((container, name)) |> fst then
                tally.Add "exists-after-miss" (areaOf name) 0L 0L

            blobs.Exists(container, name)

        member _.GetMetadata(container, name) =
            tally.Add "metadata" (areaOf name) 0L 0L
            blobs.GetMetadata(container, name)

        member _.DownloadRange(container, name, offset, length) = async {
            let! result = blobs.DownloadRange(container, name, offset, length)
            read container name result
            return result
        }

        member _.CanComposeFrom = blobs.CanComposeFrom

        member _.ComposeFrom(container, target, sources) =
            tally.Add "compose" (areaOf target) 0L (int64 sources.Length)
            blobs.ComposeFrom(container, target, sources)

        member _.Erase(container, prefix, policy, dryRun) =
            tally.Add "erase" (areaOf prefix) 0L 0L
            blobs.Erase(container, prefix, policy, dryRun)

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, name) = async {
            let! result = conditional.DownloadWithETag(container, name)
            read container name (result |> Result.map fst)
            return result
        }

        member _.UploadWithETag(container, name, content, condition) =
            written container name (int64 content.Length)
            conditional.UploadWithETag(container, name, content, condition)

/// The composed blob fact store, counting each call by member. It carries
/// the store's optional reads, so a reader that asks for them is answered
/// as over the store itself.
type private CountingFacts(inner: BlobFactStore, tally: Tally) =
    let store = inner :> IFactStore

    let call (name: string) (work: Async<'T>) =
        tally.Add "fact-call" name 0L 0L
        work

    interface IFactSeriesRowRead with
        member _.QuerySeriesRows(scope, query) =
            call "QuerySeriesRows" ((inner :> IFactSeriesRowRead).QuerySeriesRows(scope, query))

    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex scope =
            call "ReadTaintIndex" ((inner :> IDisclosureTaintIndexSource).ReadTaintIndex scope)

    interface IFactStore with
        member _.Assert(scope, draft) =
            call "Assert" (store.Assert(scope, draft))

        member _.AssertBatch(scope, drafts) =
            call "AssertBatch" (store.AssertBatch(scope, drafts))

        member _.Get(scope, factId) = call "Get" (store.Get(scope, factId))

        member _.Query(scope, query) =
            call "Query" (store.Query(scope, query))

        member _.QueryWithCompetition(scope, query) =
            call "QueryWithCompetition" (store.QueryWithCompetition(scope, query))

        member _.QuerySupersessionChain(scope, factId) =
            call "QuerySupersessionChain" (store.QuerySupersessionChain(scope, factId))

        member _.QueryPopulation(scope, query) =
            call "QueryPopulation" (store.QueryPopulation(scope, query))

/// What one piece of work cost: every count it moved, by kind and area.
type private Cost = {
    Counts: Map<string * string, int64 * int64 * int64>
} with

    static member Between(before: Map<_, _>, after: Map<_, int64 * int64 * int64>) = {
        Counts =
            after
            |> Map.toList
            |> List.choose (fun (key, (n, b, names)) ->
                let n0, b0, names0 = before |> Map.tryFind key |> Option.defaultValue (0L, 0L, 0L)

                if n = n0 && b = b0 && names = names0 then
                    None
                else
                    Some(key, (n - n0, b - b0, names - names0)))
            |> Map.ofList
    }

    member c.Sum (pick: string * string -> bool) (field: int64 * int64 * int64 -> int64) =
        c.Counts |> Map.toSeq |> Seq.filter (fst >> pick) |> Seq.sumBy (snd >> field)

    /// Operations of `kind`, every area.
    member c.Ops(kind: string) =
        c.Sum (fun (k, _) -> k = kind) (fun (n, _, _) -> n)

    /// Operations of `kind` under areas starting `prefix`.
    member c.OpsUnder (kind: string) (prefix: string) =
        c.Sum (fun (k, a) -> k = kind && a.StartsWith(prefix, StringComparison.Ordinal)) (fun (n, _, _) -> n)

    /// Bytes moved by operations of `kind` under areas starting `prefix`.
    member c.BytesUnder (kind: string) (prefix: string) =
        c.Sum (fun (k, a) -> k = kind && a.StartsWith(prefix, StringComparison.Ordinal)) (fun (_, b, _) -> b)

    /// Names the listings under areas starting `prefix` returned.
    member c.NamesListedUnder(prefix: string) =
        c.Sum (fun (k, a) -> k = "list" && a.StartsWith(prefix, StringComparison.Ordinal)) (fun (_, _, names) -> names)

    member c.StorageOps =
        c.Sum (fun (k, _) -> k <> "fact-call" && k <> "event" && k <> "exists-after-miss") (fun (n, _, _) -> n)

    member c.BytesRead = c.Sum (fun (k, _) -> k = "read") (fun (_, b, _) -> b)
    member c.BytesWritten = c.Sum (fun (k, _) -> k = "write") (fun (_, b, _) -> b)
    member c.FactCalls = c.Ops "fact-call"
    member c.Events = c.Ops "event"

    /// The scheduler's storage traffic: everything under `jobs/`.
    member c.SchedulerOps =
        c.Sum
            (fun (k, a) ->
                k <> "fact-call"
                && k <> "event"
                && a.StartsWith("jobs", StringComparison.Ordinal))
            (fun (n, _, _) -> n)

// ─── The composition ─────────────────────────────────────────────────

/// A logger that keeps nothing: the pack reads what was done, not what was
/// said.
let private quiet =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// The narrative run a delivery of any table enqueues.
[<Literal>]
let private Report = "daily-report"

/// One tolerance trigger per metric of every table, on the watched shop.
let private triggersFor (tables: string list) : ToleranceTrigger list = [
    for table in tables do
        for metric in [ salesOf table; unitsOf table ] ->
            {
                RunKey = metric + "-move"
                Table = table
                Metric = metric
                Subjects = Some [ watchedKey ]
                Comparison = ToleranceComparison.PreviousDelivery
                Tolerance = Tolerance.Absolute 20m
                Figure = ToleranceFigure.Cell
            }
]

/// One slice-vintage binding, on the first table's sales.
let private vintageOf (table: string) : FactSliceVintageBinding = {
    DatasetId = table + "-sales-vintage"
    Spec = {
        Metric = salesOf table
        Subjects = SubjectBranch.ofHierarchy "sites"
        PeriodFrom = dayStart 1
        PeriodTo = dayStart 2000
        Method = None
        AsOf = FactSliceAsOf.Current
    }
}

/// The stored job definitions a deployment's scheduler holds: cron jobs,
/// manual jobs and jobs triggered by events no load writes.
let private definitionsFor (scopeId: string) : JobDefinition list = [
    for i in 1..JobDefinitions ->
        {
            JobId = Guid.NewGuid()
            ScopeId = scopeId
            Handler = sprintf "estate.job-%02d" i
            Payload = sprintf "{\"n\":%d}" i
            Trigger =
                if i <= EventJobs then
                    OnEvent(sprintf "estate.restocked-%d" i)
                elif i % 2 = 0 then
                    CronTrigger "0 6 * * *"
                else
                    Trigger.Manual
            Idempotency = None
            RetryPolicy = JobRetryPolicy.defaults
            ShardKey = None
            Precision = JobPrecision.Minute
            Status = JobStatus.Active
            CreatedAt = DateTime(2023, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(float i)
            CreatedBy = "estate"
            NextRunAt = None
            LastRunAt = None
            LastRunStatus = None
            LastRunError = None
            ConsecutiveFailures = 0
            Tags = Map.empty
            LastRunWarning = None
        }
]

/// A host's composition of the fact tier over counted storage.
type private Composed = {
    Tally: Tally
    Provider: ServiceProvider
    /// The writer a module resolves.
    Writer: IFactTableWriter
    Scope: ResolvedScope
}

let private compose
    (delegated: bool)
    (tables: string list)
    (storage: InMemoryBlobStorage)
    (scope: ResolvedScope)
    : Composed =
    let tally = Tally()
    let blobs = CountingBlobs(storage, tally) :> IBlobStorage
    let registry = registryOf tables

    let destination =
        if delegated then
            DelegateFact.Destination
        else
            DefaultFactTableWriter.Destination

    let tableRegistry =
        FactTableRegistry.build [
            for id in tables ->
                {
                    FactTableRegistration.Module = "shops"
                    Definition = tableOf id
                }
        ] [ for id in tables -> BindFactTable(id, destination) ]

    let config = {
        ServerConfig.defaults with
            Surfaces = [ SurfaceProfile.individual ]
            JobScheduler = InProcessJobScheduler
            Stores = {
                ServerConfig.defaults.Stores with
                    FactStore = FeatureMode.Enabled
            }
    }

    let services = ServiceCollection() :> IServiceCollection

    let channel =
        NotificationChannel.InMemoryNotificationChannel(None) :> INotificationChannel

    let slot = LateBound<IJobScheduler option>("job scheduler", None)

    // The host's event store: the persistent store, under the job-notify
    // decorator that asks the scheduler which jobs each event triggers.
    let events =
        ComposeJobs.applyEventStoreDecorators
            config
            (PersistentEventStore.PersistentEventStore(blobs, EventRetentionPolicy.unlimited))
            None
            (fun () -> slot.Current)
            None

    ComposeJobs.registerJobScheduler
        services
        config
        blobs
        events
        channel
        quiet
        (Tracing.NoOpActivitySink() :> Tracing.IActivitySink)
        None
        slot
        None
        InProcessDistributedLock.shared
    |> ignore

    services
        .AddSingleton<IBlobStorage>(blobs)
        .AddSingleton<IEventStore>(events)
        .AddSingleton<INotificationChannel>(channel)
        .AddSingleton<ILogger>(quiet)
        .AddSingleton<IHttpContextAccessor>(HttpContextAccessor())
        .AddSingleton<IFactTableRegistry>(tableRegistry)
        .AddSingleton<IMetricRegistry>(registry)
    |> ignore

    let app =
        { ServerApp.empty with Config = config }
        |> FactsCompose.withOptions {
            FactsComposeOptions.defaults with
                StoreImplementation =
                    Some(
                        FactStoreReplacement.create "counted-blob" (fun sp ->
                            CountingFacts(sp.GetRequiredService<BlobFactStore>(), tally) :> IFactStore)
                    )
                FactTableWriter = true
                DelegateFacts = if delegated then tables else []
                DeliveryTrigger = Some(fun _ -> [ Report ])
                ToleranceTriggers = triggersFor tables
                FactSliceVintages = [ vintageOf (List.head tables) ]
        }
        |> FactBrowseHandler.withFactBrowse

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composed fact tier registers its services"

    let provider = services.BuildServiceProvider()

    let scheduler = provider.GetRequiredService<JobScheduler.InProcessJobScheduler>()

    // The handlers a host registers at start for the jobs the triggers
    // schedule, so `Schedule` admits them. They are never run.
    for handler in [ GroundedNarrativeTrigger.HandlerName; FactSliceVintageJob.HandlerName ] do
        (scheduler :> IJobScheduler)
            .RegisterHandler(
                handler,
                { new IJobHandler with
                    member _.Execute _ = async.Return Success
                }
            )

    // Stopped before the load: it answers its event lookup and schedules,
    // and it starts no dispatch.
    scheduler.StopAsync(CancellationToken.None).Wait()

    let jobs = provider.GetRequiredService<IJobStore>()

    if (jobs.ListJobs scope.ScopeId |> Async.RunSynchronously).IsEmpty then
        for definition in definitionsFor scope.ScopeId do
            jobs.Save definition |> Async.RunSynchronously |> ignore

    {
        Tally = tally
        Provider = provider
        Writer = provider.GetRequiredService<IFactTableWriter>()
        Scope = scope
    }

// ─── The load ────────────────────────────────────────────────────────

let private newScope () =
    TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))

let private jobContext (scope: ResolvedScope) : JobContext = {
    JobId = Guid.NewGuid()
    ScopeId = scope.ScopeId
    AccessContext = AccessContexts.forSubject (AuthenticatedUser "loader")
    Attempt = 1
    Trigger = Trigger.Manual
    Scope = scope
    TriggerSource = ScheduledManually(UserId "loader")
    ScheduledAt = DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    RunningAt = DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    Payload = ""
    DeadLetterDestination = None
}

/// The method every run of the load declares.
let private method = DeclaredMethod.create "shop.derive" "v1"

/// How a load commits its days.
type private LoadKind =
    /// Past periods: every run says so, and no trigger fires for it.
    | History
    /// News, a day at a time: the triggers fire as they would.
    | Deliveries

/// Commit `days` of every table in `tables`, one run a table a day, as one
/// request: one delivery unit, which is when the triggers enqueue.
let private request (c: Composed) (kind: LoadKind) (tables: string list) (shops: int) (days: int list) : Cost =
    let body = async {
        for n in days do
            for table in tables do
                let options =
                    FactTableRunOptions.none
                    |> FactTableRunOptions.withInputs [ inputOf table n ]
                    |> FactTableRunOptions.forSlice (day n)
                    |> FactTableRunOptions.withMethod method
                    |> (if kind = History then FactTableRunOptions.asHistory else id)

                let! opened = c.Writer.OpenRun(c.Scope, table, options = options)

                let run =
                    match opened with
                    | Ok run -> run
                    | Error e -> failtestf "open %s day %d: %s" table n (FactTableWriteError.describe e)

                match! c.Writer.WriteRows(c.Scope, run.RunId, rowsOf table shops n) with
                | Ok _ -> ()
                | Error e -> failtestf "write %s day %d: %s" table n (FactTableWriteError.describe e)

                match! c.Writer.Commit(c.Scope, run.RunId) with
                | Ok _ -> ()
                | Error e -> failtestf "commit %s day %d: %s" table n (FactTableWriteError.describe e)
    }

    let handler =
        { new IJobHandler with
            member _.Execute _ = async {
                do! body
                return Success
            }
        }

    let before = c.Tally.Snapshot()

    let result =
        (DeliveryCompleted.aroundJob "load" handler).Execute(jobContext c.Scope)
        |> Async.RunSynchronously

    Expect.equal result Success (sprintf "the request of days %A succeeded" days)
    Cost.Between(before, c.Tally.Snapshot())

/// One load: every request's cost, in order.
type private Load = {
    Name: string
    Delegated: bool
    Requests: Cost list
    Elapsed: TimeSpan
    /// Whether the composed writer carries the narrow run reads.
    Observes: bool
}

let private load (kind: LoadKind) (delegated: bool) : Load =
    let watch = Diagnostics.Stopwatch.StartNew()
    let c = compose delegated tableIds (InMemoryBlobStorage()) (newScope ())

    let costs = [
        for r in 1..Requests ->
            let first = (r - 1) * DaysPerRequest + 1
            request c kind tableIds shopsPerTable [ first .. first + DaysPerRequest - 1 ]
    ]

    let observes =
        match box c.Writer with
        | :? IFactTableRunObservation -> true
        | _ -> false

    c.Provider.Dispose()

    {
        Name =
            sprintf
                "%s, %s"
                (if delegated then "delegated tables" else "default writer")
                (match kind with
                 | History -> "history load"
                 | Deliveries -> "deliveries")
        Delegated = delegated
        Requests = costs
        Elapsed = watch.Elapsed
        Observes = observes
    }

let private loads =
    lazy
        [
            for delegated in Writers do
                for kind in [ History; Deliveries ] -> load kind delegated
        ]

let private early (l: Load) = l.Requests[EarlyRequest - 1]
let private late (l: Load) = List.last l.Requests

// ─── The series read ─────────────────────────────────────────────────

[<Literal>]
let private SeriesTable = "shop-series"

/// What a series of daily points cost to read, and what loading it cost.
type private SeriesRead = {
    Name: string
    Points: int
    Read: Cost
    LoadElapsed: TimeSpan
}

/// A one-shop table loaded a day at a time for `SeriesDays` days through the
/// same composition, then read back as one series of daily points by a
/// second composition over the same storage.
let private seriesOver (delegated: bool) : SeriesRead =
    let watch = Diagnostics.Stopwatch.StartNew()
    let storage = InMemoryBlobStorage()
    let scope = newScope ()
    let loader = compose delegated [ SeriesTable ] storage scope

    for first in 1..DaysPerRequest..SeriesDays do
        request loader History [ SeriesTable ] 1 [ first .. min SeriesDays (first + DaysPerRequest - 1) ]
        |> ignore

    loader.Provider.Dispose()
    let loaded = watch.Elapsed
    let c = compose delegated [ SeriesTable ] storage scope
    let context = DefaultHttpContext(RequestServices = c.Provider)

    let deps =
        match FactBrowseHandler.factBrowseDeps context with
        | Some deps -> deps
        | None -> failtest "the composition holds the browse dependencies"

    let query: FactSeriesQuery = {
        TableId = SeriesTable
        Metric = salesOf SeriesTable
        SubjectPrefix = shopPath 0
        SubjectLevel = None
        PeriodFrom = dayStart 1
        PeriodTo = dayStart (SeriesDays + 1)
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = None
        Grain = None
    }

    let before = c.Tally.Snapshot()

    let answer =
        FactBrowseHandler.querySeries deps c.Scope "reader" query
        |> Async.RunSynchronously

    let read = Cost.Between(before, c.Tally.Snapshot())
    c.Provider.Dispose()

    match answer with
    | Ok series -> {
        Name = if delegated then "delegated table" else "default writer"
        Points = series.Points.Length
        Read = read
        LoadElapsed = loaded
      }
    | Error e -> failtestf "the series of %d days: %s" SeriesDays e

let private seriesReads = lazy [ for delegated in Writers -> seriesOver delegated ]

// ─── The delegated series read, by size ──────────────────────────────

/// Shops a day of the wide delegated table.
[<Literal>]
let private WideSubjects = 500

/// How many times the one-shop table's bytes a one-shop read of the wide
/// table may download.
[<Literal>]
let private WideBytesMultiple = 8L

/// One series of the watched shop over a delegated table: its cost on a new
/// instance before the maintenance call, and after it on a new instance and
/// again on the same instance.
type private DelegatedSeriesRead = {
    Subjects: int
    Span: int
    Points: int
    Before: Cost
    Cold: Cost
    Warm: Cost
    /// Whether the points after the call are the points before it, fact ids
    /// and all.
    Same: bool
}

/// What the maintenance call did over one delegated table, and what it cost.
type private Compaction = {
    Subjects: int
    Report: DelegateCompactionReport
    Cost: Cost
}

/// A delegated table of `subjects` shops, loaded a day at a time for
/// `SeriesDays` days through the composition.
let private loadDelegated (table: string) (subjects: int) =
    let storage = InMemoryBlobStorage()
    let scope = newScope ()
    let loader = compose true [ table ] storage scope

    for first in 1..DaysPerRequest..SeriesDays do
        request loader History [ table ] subjects [ first .. min SeriesDays (first + DaysPerRequest - 1) ]
        |> ignore

    loader.Provider.Dispose()
    storage, scope

/// The maintenance call over a loaded table, by a new instance.
let private compactDelegated (table: string) (subjects: int) (storage: InMemoryBlobStorage) (scope: ResolvedScope) =
    let c = compose true [ table ] storage scope
    let before = c.Tally.Snapshot()

    let report =
        c.Provider.GetRequiredService<DelegatedFactStore>().Compact(c.Scope)
        |> Async.RunSynchronously

    let cost = Cost.Between(before, c.Tally.Snapshot())
    c.Provider.Dispose()

    {
        Subjects = subjects
        Report = report
        Cost = cost
    }

/// The watched shop's series over the last `span` days of the table, read
/// twice by a new instance over the same storage.
let private readDelegated (table: string) (storage: InMemoryBlobStorage) (scope: ResolvedScope) (span: int) =
    let c = compose true [ table ] storage scope
    let context = DefaultHttpContext(RequestServices = c.Provider)

    let deps =
        match FactBrowseHandler.factBrowseDeps context with
        | Some deps -> deps
        | None -> failtest "the composition holds the browse dependencies"

    let query: FactSeriesQuery = {
        TableId = table
        Metric = salesOf table
        SubjectPrefix = watched
        SubjectLevel = None
        PeriodFrom = dayStart (SeriesDays - span + 1)
        PeriodTo = dayStart (SeriesDays + 1)
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = None
        Grain = None
    }

    let once () =
        let before = c.Tally.Snapshot()

        match
            FactBrowseHandler.querySeries deps c.Scope "reader" query
            |> Async.RunSynchronously
        with
        | Ok series -> series.Points, Cost.Between(before, c.Tally.Snapshot())
        | Error e -> failtestf "the series of %d days over %s: %s" span table e

    let points, cold = once ()
    let _, warm = once ()
    c.Provider.Dispose()
    points, cold, warm

/// The spans read: a month, a year and the whole series, as the load holds
/// them.
let private spans =
    [ 30; 365; SeriesDays ]
    |> List.filter (fun s -> s <= SeriesDays)
    |> List.distinct

/// Each table loaded, its series read before the maintenance call, the call
/// made, and the series read again.
let private delegatedLoads =
    lazy
        [
            for subjects in [ 1; WideSubjects ] do
                let table = sprintf "shop-%d" subjects
                let storage, scope = loadDelegated table subjects
                let before = spans |> List.map (readDelegated table storage scope)
                let compaction = compactDelegated table subjects storage scope

                let reads = [
                    for span, (points, uncompacted, _) in List.zip spans before ->
                        let after, cold, warm = readDelegated table storage scope span

                        {
                            Subjects = subjects
                            Span = span
                            Points = after.Length
                            Before = uncompacted
                            Cold = cold
                            Warm = warm
                            Same = (after = points)
                        }
                ]

                compaction, reads
        ]

let private delegatedSeries = lazy (delegatedLoads.Force() |> List.collect snd)

/// The 64-day ranges of the period index the last `span` days of the series
/// meet.
let private rangesMet (span: int) =
    let epoch = DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    [ SeriesDays - span + 1 .. SeriesDays ]
    |> List.map (fun n -> int ((dayStart n - epoch).TotalDays) / 64)
    |> List.distinct
    |> List.length

let private seriesLines (name: string) (c: Cost) = [
    for KeyValue((kind, area), (n, bytes, names)) in c.Counts do
        sprintf "%s | %s %s | %d (%d B, %d names)" name kind area n bytes names
]

// ─── The record ──────────────────────────────────────────────────────

let private commitsPerRequest = DaysPerRequest * tableIds.Length

/// Listings of either writer's run ledger.
let private runLedgerLists (c: Cost) =
    c.OpsUnder "list" "_fact-tables/runs"
    + c.OpsUnder "list" "_delegate-tables/runs"

/// The scheduler's reads and existence probes of job definitions.
let private definitionReads (c: Cost) =
    c.OpsUnder "read" "jobs/definitions" + c.OpsUnder "exists" "jobs/definitions"

/// Existence probes of either writer's own blobs.
let private writerProbes (c: Cost) =
    c.OpsUnder "exists" "_fact-tables" + c.OpsUnder "exists" "_delegate-tables"

/// Bytes of either writer's table heads moved by operations of `kind`.
let private headBytes (kind: string) (c: Cost) =
    c.BytesUnder kind "_fact-tables/head"
    + c.BytesUnder kind "_delegate-tables/head"

/// The bytes a table head may gain each time it is read or written, late in a
/// long history: the decimal digits its sequence and counts gained (one a
/// number at each power of ten), never an entry for a period the table holds.
[<Literal>]
let private HeadDigitBytes = 32L

/// The delegate writer's reads and existence probes of its run records.
let private delegateRunReads (c: Cost) =
    c.OpsUnder "read" "_delegate-tables/runs"
    + c.OpsUnder "exists" "_delegate-tables/runs"

/// The storage requests on the writer's own blobs of the late request of each
/// load, as the release before made them, measured with that release's
/// writers over this pack. The delegated writer makes the same now.
[<Literal>]
let private DefaultHistoryRequests = 504L

[<Literal>]
let private DefaultDeliveryRequests = 504L

[<Literal>]
let private DelegatedHistoryRequests = 576L

[<Literal>]
let private DelegatedDeliveryRequests = 648L

let private perCommit (requestFigure: int64) =
    float requestFigure / float commitsPerRequest

/// The figures one request moved, the record's columns.
let private figures (c: Cost) = [
    "storage operations", c.StorageOps
    "lists", c.Ops "list"
    "names listed", c.NamesListedUnder ""
    "reads", c.Ops "read"
    "read misses", c.Ops "read-miss"
    "exists", c.Ops "exists"
    "writes", c.Ops "write"
    "deletes", c.Ops "delete"
    "bytes read", c.BytesRead
    "bytes written", c.BytesWritten
    "fact-store calls", c.FactCalls
    "events written", c.Events
    "scheduler operations (jobs/)", c.SchedulerOps
    "job definitions read or probed", definitionReads c
    "head bytes read", headBytes "read" c
    "head bytes written", headBytes "write" c
    "writer existence probes", writerProbes c
    "delegate run records read or probed", delegateRunReads c
    "run-ledger lists", runLedgerLists c
]

let private recordLines (l: Load) = [
    let e, z = early l, late l
    let lastRequest = l.Requests.Length

    sprintf
        "%s: %d requests of %d days, %d rows a day over %d tables, %.1f s"
        l.Name
        lastRequest
        DaysPerRequest
        (shopsPerTable * tableIds.Length)
        tableIds.Length
        l.Elapsed.TotalSeconds

    sprintf
        "%s | figure | request %d (days %d-%d) | request %d (days %d-%d) | per commit, early | per commit, late"
        l.Name
        EarlyRequest
        ((EarlyRequest - 1) * DaysPerRequest + 1)
        (EarlyRequest * DaysPerRequest)
        lastRequest
        ((lastRequest - 1) * DaysPerRequest + 1)
        (lastRequest * DaysPerRequest)

    for (name, a), (_, b) in List.zip (figures e) (figures z) do
        sprintf "%s | %s | %d | %d | %.1f | %.1f" l.Name name a b (perCommit a) (perCommit b)

    for area in Seq.append (Map.keys e.Counts) (Map.keys z.Counts) |> Seq.distinct |> Seq.sort do
        let get (c: Cost) =
            c.Counts |> Map.tryFind area |> Option.defaultValue (0L, 0L, 0L)

        let (n0, b0, names0), (n1, b1, names1) = get e, get z
        let kind, where = area

        sprintf "%s | %s %s | %d (%d B, %d names) | %d (%d B, %d names)" l.Name kind where n0 b0 names0 n1 b1 names1
]

// ─── Tests ───────────────────────────────────────────────────────────

let private flat (what: string) (pick: Cost -> int64) (l: Load) =
    let a, b = pick (early l), pick (late l)

    Expect.isLessThanOrEqual
        b
        a
        (sprintf "%s: %s, request %d %d, request %d %d" l.Name what EarlyRequest a l.Requests.Length b)

let private eachLoad (check: Load -> unit) =
    for l in loads.Force() do
        check l

let tests =
    testSequenced
    <| testList "Phase 1568 — a daily history loaded through the composed writer" [

        test "the record: every figure of an early and the late request, every load, and the series reads" {
            for l in loads.Force() do
                for line in recordLines l do
                    printfn "[ComposedHistoryLoad] %s" line

            for s in seriesReads.Force() do
                printfn
                    "[ComposedHistoryLoad] series of %d daily points over the %s (loaded in %.1f s): %d storage operations (%d lists, %d reads, %d exists), %d B read, %d fact-store calls"
                    s.Points
                    s.Name
                    s.LoadElapsed.TotalSeconds
                    s.Read.StorageOps
                    (s.Read.Ops "list")
                    (s.Read.Ops "read")
                    (s.Read.Ops "exists")
                    s.Read.BytesRead
                    s.Read.FactCalls

            for l in loads.Force() do
                Expect.equal l.Requests.Length Requests (sprintf "%s: every request ran" l.Name)
        }

        test "the composed writer carries the narrow run reads, so no trigger reads the run ledger (1569)" {
            eachLoad (fun l ->
                Expect.isTrue l.Observes (sprintf "%s: the composed writer implements the run observation" l.Name)

                // The first commit of a scope lists the ledger once, to build
                // the index of latest runs that every later read uses.
                Expect.isLessThanOrEqual
                    (runLedgerLists l.Requests.Head)
                    1L
                    (sprintf "%s: the first request listed the run ledger more than once" l.Name)

                for r, c in List.indexed l.Requests.Tail do
                    Expect.equal (runLedgerLists c) 0L (sprintf "%s: request %d listed the run ledger" l.Name (r + 2)))
        }

        test "an event costs the scheduler the same job-definition reads late as early (1570)" {
            eachLoad (fun l -> flat "job definitions read or probed per request" definitionReads l)
        }

        test
            "no writer blob is probed before its download, the probes left are flat, and a commit's second head read is the concurrency check (1571)" {
            eachLoad (fun l ->
                // Every existence check on a writer blob follows a download
                // of the same name that failed (the seam answers a missing
                // blob and a failed read alike, so a miss is told from a
                // failure by the check), or is the delegated refresh marker,
                // which is an existence question with no download.
                for r, c in List.indexed l.Requests do
                    let afterMiss =
                        c.OpsUnder "exists-after-miss" "_fact-tables"
                        + c.OpsUnder "exists-after-miss" "_delegate-tables"

                    let marker = c.OpsUnder "exists" "_delegate-tables/refresh"

                    Expect.equal
                        (writerProbes c)
                        (afterMiss + marker)
                        (sprintf "%s: request %d probed a writer blob before downloading it" l.Name (r + 1))

                flat "writer existence probes per request" writerProbes l

                // What remains a commit, from the second request (the first
                // commit of each table is behind it): the default writer's
                // computed-run provenance, which is never kept, so its read
                // misses; and the delegated writer's lineages before any
                // import, its provenance (twice in a delivery) and its
                // refresh marker.
                let bound =
                    match l.Delegated, l.Name.EndsWith "deliveries" with
                    | false, _ -> 1
                    | true, false -> 3
                    | true, true -> 4

                for r, c in List.indexed l.Requests |> List.skip (EarlyRequest - 1) do
                    Expect.isLessThanOrEqual
                        (writerProbes c)
                        (int64 (bound * commitsPerRequest))
                        (sprintf "%s: request %d probed more than %d writer blobs a commit" l.Name (r + 1) bound)

                // The default writer reads a head twice a commit: at open,
                // for the run's base sequence, and again at commit. The
                // second read is what detects a writer the claim did not
                // keep out (a run past its cadence, a store without
                // conditional writes); a conditional head write, guarded by
                // the read at open, could remove it.
                if not l.Delegated then
                    let headReads (c: Cost) = c.OpsUnder "read" "_fact-tables/head"

                    flat "head reads per request" headReads l

                    for r, c in List.indexed l.Requests |> List.skip (EarlyRequest - 1) do
                        Expect.equal
                            (headReads c)
                            (int64 (2 * commitsPerRequest))
                            (sprintf "%s: request %d read a head other than twice a commit" l.Name (r + 1)))
        }

        test
            "a commit in the normal flow costs the default writer at most four storage requests more than the release before" {
            // The storage requests on either writer's own blobs in the late
            // request: its runs' opens, staging and commits, and the reads that
            // observe them. Between the releases only the commit's changed.
            // `before` is what the release before made of the same load: the
            // default writer may add four a commit (the record of the run the
            // head names, the intent read and written, the fence), and the
            // delegated writer what it makes now, nothing added.
            let writerRequests (c: Cost) =
                c.Sum
                    (fun (k, a) ->
                        k <> "fact-call"
                        && k <> "event"
                        && k <> "exists-after-miss"
                        && (a.StartsWith("_fact-tables", StringComparison.Ordinal)
                            || a.StartsWith("_delegate-tables", StringComparison.Ordinal)))
                    (fun (n, _, _) -> n)

            let over = Collections.Generic.List<string>()

            eachLoad (fun l ->
                let before, added =
                    match l.Delegated, l.Name.EndsWith "deliveries" with
                    | false, false -> DefaultHistoryRequests, 4L
                    | false, true -> DefaultDeliveryRequests, 4L
                    | true, false -> DelegatedHistoryRequests, 0L
                    | true, true -> DelegatedDeliveryRequests, 0L

                let late = writerRequests (late l)

                printfn
                    "[ComposedHistoryLoad] %s: %d storage requests on the writer's blobs in request %d, %d before"
                    l.Name
                    late
                    l.Requests.Length
                    before

                if late > before + added * int64 commitsPerRequest then
                    over.Add(
                        sprintf
                            "%s: request %d made %d storage requests on the writer's blobs (%.2f a commit); the release before made %d"
                            l.Name
                            l.Requests.Length
                            late
                            (perCommit late)
                            before
                    ))

            Expect.isEmpty over "no load's commits cost more than the bound"
        }

        test "a commit's head bytes do not grow with the periods the table holds (1572)" {
            // A head holds the commit, whose sequence and counts are written
            // as decimal numbers: each read or write of it may cost the digits
            // they gained over the history, and nothing a period.
            let headOps (kind: string) (c: Cost) =
                c.OpsUnder kind "_fact-tables/head" + c.OpsUnder kind "_delegate-tables/head"

            let flatButDigits (what: string) (kind: string) (l: Load) =
                let a, b = headBytes kind (early l), headBytes kind (late l)
                let allowance = HeadDigitBytes * headOps kind (late l)

                Expect.isLessThanOrEqual
                    b
                    (a + allowance)
                    (sprintf
                        "%s: %s, request %d %d, request %d %d, allowance %d for the digits of %d head transfers"
                        l.Name
                        what
                        EarlyRequest
                        a
                        l.Requests.Length
                        b
                        allowance
                        (headOps kind (late l)))

            eachLoad (fun l ->
                flatButDigits "head bytes read per request" "read" l
                flatButDigits "head bytes written per request" "write" l)
        }

        test "ending a run on a delegated table reads the same run records late as early (1573)" {
            eachLoad (fun l ->
                if l.Delegated then
                    flat "run records read or probed per request" delegateRunReads l
                    flat "method names listed per request" (fun c -> c.NamesListedUnder "_delegate-tables/methods") l)
        }

        test "a series read returns every daily point it was asked for, for both writers" {
            for s in seriesReads.Force() do
                Expect.equal s.Points SeriesDays (sprintf "%s: the series of %d days" s.Name SeriesDays)
        }

        test "the record of the delegated series reads, by shops a day and span, before and after the maintenance call" {
            for c, _ in delegatedLoads.Force() do
                printfn
                    "[DelegatedSeries] maintenance call, %d shop(s) a day over %d days: %d ranges, %d blocks written, %d removed, %d skipped; %d storage operations (%d reads, %d writes, %d lists), %d B read, %d B written"
                    c.Subjects
                    SeriesDays
                    c.Report.Ranges
                    c.Report.Written
                    c.Report.Removed
                    c.Report.Skipped.Length
                    c.Cost.StorageOps
                    (c.Cost.Ops "read")
                    (c.Cost.Ops "write")
                    (c.Cost.Ops "list")
                    c.Cost.BytesRead
                    c.Cost.BytesWritten

            for s in delegatedSeries.Force() do
                let name =
                    sprintf "delegated series, %d shop(s) a day, last %d of %d days" s.Subjects s.Span SeriesDays

                printfn
                    "[DelegatedSeries] %s: %d points; before the call, cold %d storage operations, %d B read; after it, cold %d storage operations (%d reads, %d read misses, %d exists, %d lists), %d B read; warm %d storage operations, %d B read"
                    name
                    s.Points
                    s.Before.StorageOps
                    s.Before.BytesRead
                    s.Cold.StorageOps
                    (s.Cold.Ops "read")
                    (s.Cold.Ops "read-miss")
                    (s.Cold.Ops "exists")
                    (s.Cold.Ops "list")
                    s.Cold.BytesRead
                    s.Warm.StorageOps
                    s.Warm.BytesRead

                for line in
                    seriesLines (name + ", before the call") s.Before
                    @ seriesLines (name + ", cold") s.Cold
                    @ seriesLines (name + ", warm") s.Warm do
                    printfn "[DelegatedSeries] %s" line

                Expect.equal s.Points s.Span (sprintf "%s: every daily point" name)
        }

        test "the maintenance call copies every range of a delegated table, skipping none" {
            for c, _ in delegatedLoads.Force() do
                Expect.isEmpty c.Report.Skipped (sprintf "%d shop(s) a day: nothing skipped" c.Subjects)
                Expect.isGreaterThan c.Report.Written 0 (sprintf "%d shop(s) a day: blocks written" c.Subjects)
        }

        test "a delegated series reads the same points, fact ids and all, before and after the maintenance call" {
            for s in delegatedSeries.Force() do
                Expect.isTrue s.Same (sprintf "%d shop(s) a day, the last %d days" s.Subjects s.Span)
        }

        test
            "a cold delegated series read after the maintenance call costs its head, its index root and a block a range, whatever its points or shops" {
            for s in delegatedSeries.Force() do
                let bound = int64 (2 + rangesMet s.Span)

                Expect.isLessThanOrEqual
                    s.Cold.StorageOps
                    bound
                    (sprintf
                        "%d shop(s) a day, the last %d days: %d storage operations, over %d for %d ranges"
                        s.Subjects
                        s.Span
                        s.Cold.StorageOps
                        bound
                        (rangesMet s.Span))

                if s.Span >= 1200 then
                    Expect.isLessThanOrEqual
                        s.Cold.StorageOps
                        50L
                        (sprintf "%d shop(s) a day, %d points: over 50 storage operations" s.Subjects s.Span)
        }

        test
            "a delegated series read before the maintenance call costs what it did, and a read miss and its check a range" {
            for s in delegatedSeries.Force() do
                let ranges = int64 (rangesMet s.Span)
                let bound = 4L * int64 s.Span + 2L + 3L * ranges

                Expect.isLessThanOrEqual
                    s.Before.StorageOps
                    bound
                    (sprintf "%d shop(s) a day, the last %d days" s.Subjects s.Span)
        }

        test "a one-shop read of the wide table downloads a small multiple of the one-shop table's bytes" {
            let reads = delegatedSeries.Force()

            for span in spans do
                let one = reads |> List.find (fun s -> s.Subjects = 1 && s.Span = span)
                let wide = reads |> List.find (fun s -> s.Subjects = WideSubjects && s.Span = span)

                Expect.isLessThanOrEqual
                    wide.Cold.BytesRead
                    (WideBytesMultiple * one.Cold.BytesRead)
                    (sprintf
                        "the last %d days: %d shops a day read %d B, one shop a day %d B"
                        span
                        WideSubjects
                        wide.Cold.BytesRead
                        one.Cold.BytesRead)
        }
    ]