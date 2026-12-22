// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DelegateHistoryHarness

open System
open System.Collections.Concurrent
open System.Security.Cryptography
open System.Text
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
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// A delegated table of daily history and the reads made of it, for the core cases
// and for a fact store companion's own.

// ─── The table and its year ──────────────────────────────────────────

[<Literal>]
let TableId = "shop-daily"

[<Literal>]
let Sales = "sales"

[<Literal>]
let Visits = "visits"

/// The narrative run a delivery of the table enqueues.
[<Literal>]
let Report = "daily-report"

/// The narrative run a move of the watched shop's sales enqueues.
[<Literal>]
let SalesMove = "sales-move"

/// The layout root the delegate writer keeps its tables under.
[<Literal>]
let DelegateRoot = "_delegate-tables/"

let Days = 365

/// The early and the late day every figure is taken on.
let Early = 10

let Late = 360

let shops = [
    [ "north"; "north-1" ]
    [ "north"; "north-2" ]
    [ "south"; "south-1" ]
    [ "south"; "south-2" ]
]

/// The shop whose sales step past the tolerance on the measured days.
let watched = List.head shops

let watchedKey = String.concat ">" watched

let registry: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "shops"
            Definition = {
                metric Sales Sales "count" "count" "" with
                    Direction = HigherIsBetter
                    RollUp = Some(Additive(DecimalText.ofDecimal 0.01m))
            }
        }
        {
            MetricRegistration.Module = "shops"
            Definition = {
                metric Visits Visits "count" "count" "" with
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

let table (history: FactTableHistoryMode) : FactTableDefinition = {
    Id = TableId
    SchemaVersion = 1
    Hierarchy = "sites"
    Level = "shop"
    Columns = [
        FactTableDefinition.column Sales FactTableValueShape.Scalar
        FactTableDefinition.column Visits FactTableValueShape.Scalar
    ]
    PeriodGrain = FactTablePeriodGrain.Day
    ProducingOperation = "shop-load"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = history
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

let tablesOf (definition: FactTableDefinition) (destination: string) : IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "shops"
            Definition = definition
        }
    ] [ BindFactTable(definition.Id, destination) ]

let tablesFor (history: FactTableHistoryMode) (destination: string) : IFactTableRegistry =
    tablesOf (table history) destination

let dayStart (n: int) =
    DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float (n - 1))

let day (n: int) : TemporalExtent =
    period (dayStart n) (dayStart (n + 1)) (Some((dayStart n).ToString "yyyy-MM-dd"))

/// The days the watched shop's sales step up by 50: the measured days, and
/// the day after each, so a move is there to find on each.
let steps = [ Early; Early + 1; Late; Late + 1 ]

/// The earlier day a measured day's restatement restates.
let restatedOf (n: int) = n - 5

let salesOn (shop: int) (n: int) : decimal =
    let stepped =
        if shop = 0 then
            50m * decimal (steps |> List.filter (fun s -> s <= n) |> List.length)
        else
            0m

    100m + decimal (shop * 10) + stepped

/// The day's rows, each shop's sales raised by `restatement`.
let rowsOf (n: int) (restatement: decimal) : FactTableRow list = [
    for i, path in List.indexed shops ->
        {
            Subject = path
            Period = day n
            Values =
                Map.ofList [
                    Sales, scalar (salesOn i n + restatement)
                    Visits, scalar (decimal (20 + i + n % 7))
                ]
        }
]

/// A delivery's input: the content hash of the file it was computed from.
let inputOf (n: int) (variant: string) =
    "sha256:"
    + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sprintf "%d/%s" n variant))).ToLowerInvariant()

// ─── Counting ────────────────────────────────────────────────────────

/// Storage traffic: operations by kind, and bytes.
type Traffic = {
    Reads: int
    Writes: int
    Lists: int
    Others: int
    BytesRead: int64
    BytesWritten: int64
} with

    member t.Operations = t.Reads + t.Writes + t.Lists + t.Others

    static member Zero = {
        Reads = 0
        Writes = 0
        Lists = 0
        Others = 0
        BytesRead = 0L
        BytesWritten = 0L
    }

    /// What `a` counts beyond `b`.
    static member Since(a: Traffic, b: Traffic) = {
        Reads = a.Reads - b.Reads
        Writes = a.Writes - b.Writes
        Lists = a.Lists - b.Lists
        Others = a.Others - b.Others
        BytesRead = a.BytesRead - b.BytesRead
        BytesWritten = a.BytesWritten - b.BytesWritten
    }

    override t.ToString() =
        sprintf
            "%d ops (%d reads, %d writes, %d lists), %d B read, %d B written"
            t.Operations
            t.Reads
            t.Writes
            t.Lists
            t.BytesRead
            t.BytesWritten

/// Traffic under the delegate layout (`Table`) and everywhere else, which is
/// the fact tier (`Tier`).
type Split = {
    Table: Traffic
    Tier: Traffic
} with

    /// What `a` counts beyond `b`.
    static member Since(a: Split, b: Split) = {
        Table = Traffic.Since(a.Table, b.Table)
        Tier = Traffic.Since(a.Tier, b.Tier)
    }

/// An `IBlobStorage` decorator counting every operation and byte, split by
/// whether the blob is under the delegate layout, and keeping the size of
/// every blob it holds.
type CountingStorage(inner: IBlobStorage) =
    let gate = obj ()
    let mutable table = Traffic.Zero
    let mutable tier = Traffic.Zero
    let sizes = ConcurrentDictionary<string, int64>()

    let bump (name: string) (f: Traffic -> Traffic) =
        lock gate (fun () ->
            if name.StartsWith(DelegateRoot, StringComparison.Ordinal) then
                table <- f table
            else
                tier <- f tier)

    member _.Now = lock gate (fun () -> { Table = table; Tier = tier })

    /// The bytes held under `prefix`, every container together.
    member _.Held(prefix: string) =
        sizes
        |> Seq.filter (fun kv -> kv.Key.Split('|', 2).[1].StartsWith(prefix, StringComparison.Ordinal))
        |> Seq.sumBy _.Value

    /// The size of the newest blob under `prefix`, by name order.
    member _.Newest(prefix: string) =
        sizes
        |> Seq.filter (fun kv -> kv.Key.Split('|', 2).[1].StartsWith(prefix, StringComparison.Ordinal))
        |> Seq.sortByDescending _.Key
        |> Seq.tryHead
        |> Option.map _.Value
        |> Option.defaultValue 0L

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) = async {
            bump blobName (fun t -> {
                t with
                    Writes = t.Writes + 1
                    BytesWritten = t.BytesWritten + int64 content.Length
            })

            let! result = inner.Upload(container, blobName, content)

            match result with
            | Ok _ -> sizes[container + "|" + blobName] <- int64 content.Length
            | Error _ -> ()

            return result
        }

        member _.Download(container, blobName) = async {
            let! result = inner.Download(container, blobName)

            let bytes =
                match result with
                | Ok bytes -> int64 bytes.Length
                | Error _ -> 0L

            bump blobName (fun t -> {
                t with
                    Reads = t.Reads + 1
                    BytesRead = t.BytesRead + bytes
            })

            return result
        }

        member _.Delete(container, blobName) =
            bump blobName (fun t -> { t with Others = t.Others + 1 })
            sizes.TryRemove(container + "|" + blobName) |> ignore
            inner.Delete(container, blobName)

        member _.List(container, prefix) =
            bump prefix (fun t -> { t with Lists = t.Lists + 1 })
            inner.List(container, prefix)

        member _.Exists(container, blobName) =
            bump blobName (fun t -> { t with Others = t.Others + 1 })
            inner.Exists(container, blobName)

        member _.GetMetadata(container, blobName) =
            bump blobName (fun t -> { t with Others = t.Others + 1 })
            inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            bump blobName (fun t -> { t with Reads = t.Reads + 1 })
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            bump prefix (fun t -> { t with Others = t.Others + 1 })
            inner.Erase(container, prefix, policy, dryRun)

/// The fact store under the delegate, counting what is asserted into it and
/// which of those assertions named a fact it had not seen asserted before.
type MintCounter(inner: IFactStore) =
    let gate = obj ()
    let mutable asserts = 0
    let seen = Collections.Generic.HashSet<string>()
    let mutable fresh = 0

    let saw (fact: Fact) =
        lock gate (fun () ->
            asserts <- asserts + 1

            if seen.Add fact.FactId then
                fresh <- fresh + 1)

    member _.Counts = lock gate (fun () -> asserts, fresh)

    interface IFactStore with
        member _.Assert(scope, draft) = async {
            let! result = inner.Assert(scope, draft)

            match result with
            | Ok fact -> saw fact
            | Error _ -> ()

            return result
        }

        member _.AssertBatch(scope, drafts) = async {
            let! result = inner.AssertBatch(scope, drafts)

            match result with
            | Ok receipt ->
                lock gate (fun () ->
                    asserts <- asserts + receipt.DraftCount
                    fresh <- fresh + receipt.AssertedCount + receipt.SupersedingCount

                    for id in receipt.AssertedFactIds @ receipt.SupersedingFactIds do
                        seen.Add id |> ignore)
            | Error _ -> ()

            return result
        }

        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, query) = inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

/// What one piece of work cost: its storage traffic, the facts asserted and
/// the facts minted that had never been asserted before.
type Measure = {
    Traffic: Split
    Asserts: int
    Minted: int
}

let measured (storage: CountingStorage) (mints: MintCounter) (work: Async<'T>) : Async<'T * Measure> = async {
    let traffic = storage.Now
    let asserts, minted = mints.Counts
    let! result = work
    let asserts', minted' = mints.Counts

    return
        result,
        {
            Traffic = Split.Since(storage.Now, traffic)
            Asserts = asserts' - asserts
            Minted = minted' - minted
        }
}

/// A writer decorator recording what its last `Commit` cost, and what its
/// last read of a run cost, `Runs` or the narrower observation, with how many
/// run records that read returned. It forwards the observation as the
/// platform's decorators do, so a trigger above it reads what it would read
/// over the writer itself.
type WriterProbe(inner: IFactTableWriter, storage: CountingStorage, mints: MintCounter) =
    let mutable lastCommit: Measure option = None
    let mutable lastRead: (Measure * int) option = None

    member _.Reset() =
        lastCommit <- None
        lastRead <- None

    member _.LastCommit = lastCommit
    member _.LastRead = lastRead

    interface IFactTableRunObservation with
        member _.Observe(scope, tableId, runId) = async {
            let! result, cost = measured storage mints (FactTableRunObservation.observe inner scope tableId runId)

            lastRead <-
                Some(
                    cost,
                    match result with
                    | Ok(Some _) -> 1
                    | Ok None -> 0
                    | Error _ -> -1
                )

            return result
        }

        member _.RunKeys(scope, tableId) =
            FactTableRunObservation.keys inner scope tableId

        member _.RunRecords(scope, tableId, runIds) =
            FactTableRunObservation.records inner scope tableId runIds

    interface IFactTableWriter with
        member _.OpenRun(scope, tableId, ?provenance, ?options) =
            inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

        member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)

        member _.Commit(scope, runId) = async {
            let! result, cost = measured storage mints (inner.Commit(scope, runId))
            lastCommit <- Some cost
            return result
        }

        member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)

        member _.Runs(scope, tableId) = async {
            let! result, cost = measured storage mints (inner.Runs(scope, tableId))

            lastRead <-
                Some(
                    cost,
                    match result with
                    | Ok records -> records.Length
                    | Error _ -> -1
                )

            return result
        }

        member _.Status(scope, tableId) = inner.Status(scope, tableId)

/// A fact-store decorator recording each `Query` it answers: what was asked,
/// the heads it returned, and what answering cost.
type ReadProbe(inner: IFactStore, storage: CountingStorage, mints: MintCounter) =
    let asked = ConcurrentQueue<FactQuery * Fact list * Measure>()

    member _.Reset() = asked.Clear()
    member _.Asked = List.ofSeq asked
    member _.Reads = asked |> Seq.map (fun (_, heads, cost) -> heads, cost) |> List.ofSeq

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)

        member _.Query(scope, query) = async {
            let! result, cost = measured storage mints (inner.Query(scope, query))

            match result with
            | Ok heads -> asked.Enqueue((query, heads, cost))
            | Error _ -> ()

            return result
        }

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

/// A logger that keeps nothing: the pack reads what the triggers did, not
/// what they said.
let quiet =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// A scheduler that honours an idempotency key and lists what it scheduled,
/// as the platform's does, and keeps the run keys it fired.
type RecordingScheduler() =
    let keys = ConcurrentDictionary<string, JobId>()
    let jobs = ConcurrentDictionary<JobId, ResolvedScope * JobRegistration * DateTime>()
    let fired = ConcurrentQueue<JobRegistration>()
    let mutable clock = DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    member _.Fired = List.ofSeq fired

    interface IJobScheduler with
        member _.RegisterHandler(_, _) = ()
        member _.RegisterHandlerAsync(_, _) = async { return Ok() }

        member _.Schedule(scope: ResolvedScope, registration: JobRegistration) = async {
            let id = Guid.NewGuid()
            let key = registration.Idempotency |> Option.map _.Key |> Option.get

            if keys.TryAdd(key, id) then
                clock <- clock.AddMinutes 1.0
                jobs[id] <- (scope, registration, clock)
                return Ok(Scheduled id)
            else
                return Ok(Coalesced keys[key])
        }

        member _.Schedule(_: JobRegistration) = async { return failwith "only the resolved overload is used" }
        member _.Cancel(_, _) = async { return Ok() }
        member _.Disable(_, _) = async { return Ok() }
        member _.Enable(_, _) = async { return Ok() }
        member _.Get(_, _) = async { return None }

        member _.ListJobs scopeId = async {
            return [
                for KeyValue(id, (scope, registration, createdAt)) in jobs do
                    if scope.ScopeId = scopeId then
                        {
                            JobId = id
                            ScopeId = scopeId
                            Handler = registration.Handler
                            Payload = registration.Payload
                            Trigger = registration.Trigger
                            Idempotency = registration.Idempotency
                            RetryPolicy = registration.RetryPolicy
                            ShardKey = registration.ShardKey
                            Precision = registration.Precision
                            Status = JobStatus.Active
                            CreatedAt = createdAt
                            CreatedBy = registration.CreatedBy
                            NextRunAt = None
                            LastRunAt = None
                            LastRunStatus = None
                            LastRunError = None
                            ConsecutiveFailures = 0
                            Tags = registration.Tags
                            LastRunWarning = None
                        }
            ]
        }

        member this.ListJobsUnderKey(scopeId, handler, shardKey) = async {
            let! listed = (this :> IJobScheduler).ListJobs scopeId

            return
                listed
                |> List.filter (fun j -> j.Handler = handler && j.ShardKey = Some shardKey)
        }

        member _.GetRecentRuns(_, _, _) = async { return [] }

        member _.TriggerOnce(_, jobId, _) = async {
            let _, registration, _ = jobs[jobId]
            fired.Enqueue registration
            return Ok()
        }

        member _.NotifyEventWritten(_, _, _) = async { return () }

let runKeyOf (registration: JobRegistration) =
    (GroundedNarrativeTrigger.tryParsePayload registration.Payload).Value.RunKey

/// A disclosure gate admitting every fact: the series read is measured, not
/// its gate.
type AdmitAll() =
    interface IFactDisclosureGate with
        member _.Check(_: ResolvedScope, _: string, _: FactEgressSurface, factIds: string list) =
            factIds
            |> List.map (fun id -> id, FactDisclosable)
            |> Map.ofList
            |> async.Return

// ─── The world ───────────────────────────────────────────────────────

/// A table writer decorated by a delivery trigger and a tolerance trigger in
/// the order the facts composition applies them (the delivery trigger over
/// the writer, the tolerance trigger over both), over counting storage, with
/// a probe at each seam a figure is read at.
type World = {
    Storage: CountingStorage
    Mints: MintCounter
    /// The composed fact store: the delegated decorator, or the plain store.
    Store: IFactStore
    /// The writer a module resolves: both triggers over the table's writer.
    Writer: IFactTableWriter
    /// Directly over the table's writer, under the delivery trigger: what its
    /// commit costs, and what the trigger's observation of the commit reads.
    Commits: WriterProbe
    /// The store the tolerance trigger reads.
    ToleranceReads: ReadProbe
    Scheduler: RecordingScheduler
    Tables: IFactTableRegistry
    Scope: ResolvedScope
}

let watchedSales: ToleranceTrigger = {
    RunKey = SalesMove
    Table = TableId
    Metric = Sales
    Subjects = Some [ watchedKey ]
    Comparison = ToleranceComparison.PreviousDelivery
    Tolerance = Tolerance.Absolute 20m
    Figure = ToleranceFigure.Cell
}

/// The world over the table `definition` declares in each history mode, with
/// `between` decorating the table's writer under the delivery trigger, as a
/// composition's other writer decorators do.
let worldOver
    (definition: FactTableHistoryMode -> FactTableDefinition)
    (between: IFactTableWriter -> IFactTableWriter)
    (history: FactTableHistoryMode)
    (delegated: bool)
    : World =
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(float ticks.Value)

    let storage = CountingStorage(InMemoryBlobStorage())
    let blobs = storage :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let mints =
        MintCounter(BlobFactStore.createWithRegistryAndClock blobs events (Some registry) clock)

    let store, tables, writer =
        if delegated then
            let tables = tablesOf (definition history) DelegateFact.Destination

            let delegates =
                match DelegateFacts.resolve tables (Some registry) [ TableId ] with
                | Ok ds -> ds
                | Error e -> failtestf "resolve: %s" e

            let store =
                DelegatedFactStore.create mints blobs delegates (Some registry) clock :> IFactStore

            store,
            tables,
            DelegatedFactStore.writer None blobs events tables (Some registry) delegates (fun () -> Some store) clock
        else
            let tables = tablesOf (definition history) DefaultFactTableWriter.Destination
            let store = mints :> IFactStore
            store, tables, DefaultFactTableWriter.createWithClock store blobs events tables (Some registry) clock

    let scheduler = RecordingScheduler()
    let commits = WriterProbe(writer, storage, mints)
    let toleranceReads = ReadProbe(store, storage, mints)

    let delivery =
        DeliveryTrigger.decorate
            (fun tableId -> if tableId = TableId then [ Report ] else [])
            (fun () -> Some(scheduler :> IJobScheduler))
            (fun () -> None)
            quiet
            (between commits)

    {
        Storage = storage
        Mints = mints
        Store = store
        Writer =
            ToleranceTrigger.decorate
                [ watchedSales ]
                (fun () -> Some tables)
                (fun () -> Some registry)
                (fun () -> Some(toleranceReads :> IFactStore))
                (fun () -> Some(scheduler :> IJobScheduler))
                (fun () -> None)
                quiet
                delivery
        Commits = commits
        ToleranceReads = toleranceReads
        Scheduler = scheduler
        Tables = tables
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))
    }

let worldWith = worldOver table

let worldOf = worldWith id

let jobContext (scope: ResolvedScope) (payload: string) : JobContext = {
    JobId = Guid.NewGuid()
    ScopeId = scope.ScopeId
    AccessContext = AccessContexts.forSubject (AuthenticatedUser "worker")
    Attempt = 1
    Trigger = Trigger.Manual
    Scope = scope
    TriggerSource = ScheduledManually(UserId "worker")
    ScheduledAt = DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    RunningAt = DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    Payload = payload
    DeadLetterDestination = None
}

/// What one delivery of one day did.
type Delivery = {
    /// The table writer's commit alone, its refresh of the fact tier included.
    Commit: Measure
    /// The delivery trigger's observation: what it read, and the run records
    /// that read returned.
    Observation: Measure * int
    /// The tolerance trigger's read, when it asked: the heads it was handed
    /// to decide on, and what reading them cost.
    Tolerance: (Fact list * Measure) option
    /// Every read the tolerance trigger made: what it asked, the heads it was
    /// answered with, and what each cost.
    ToleranceAsked: (FactQuery * Fact list * Measure) list
    /// The run keys the delivery enqueued, and their jobs.
    Fired: JobRegistration list
    /// The whole delivery: open, write, commit and the unit's completion.
    Whole: Measure
}

/// Deliver day `n` as one job attempt: a run of the day's slice, naming the
/// day's input, holding `rows`.
let deliver (w: World) (n: int) (variant: string) (rows: FactTableRow list) : Delivery =
    w.Commits.Reset()
    w.ToleranceReads.Reset()
    let before = w.Scheduler.Fired.Length

    let body = async {
        let options =
            FactTableRunOptions.none
            |> FactTableRunOptions.withInputs [ inputOf n variant ]
            |> FactTableRunOptions.forSlice (day n)

        let! opened = w.Writer.OpenRun(w.Scope, TableId, options = options)

        let run =
            match opened with
            | Ok run -> run
            | Error e -> failtestf "open day %d: %s" n (FactTableWriteError.describe e)

        match! w.Writer.WriteRows(w.Scope, run.RunId, rows) with
        | Ok _ -> ()
        | Error e -> failtestf "write day %d: %s" n (FactTableWriteError.describe e)

        match! w.Writer.Commit(w.Scope, run.RunId) with
        | Ok _ -> ()
        | Error e -> failtestf "commit day %d: %s" n (FactTableWriteError.describe e)
    }

    let handler =
        { new IJobHandler with
            member _.Execute _ = async {
                do! body
                return Success
            }
        }

    let result, whole =
        measured w.Storage w.Mints ((DeliveryCompleted.aroundJob "load" handler).Execute(jobContext w.Scope ""))
        |> Async.RunSynchronously

    Expect.equal result Success (sprintf "the delivery of day %d succeeded" n)

    {
        Commit =
            w.Commits.LastCommit
            |> Option.defaultWith (fun () -> failtestf "day %d: no commit was seen" n)
        Observation =
            w.Commits.LastRead
            |> Option.defaultWith (fun () -> failtestf "day %d: the delivery trigger read no run" n)
        Tolerance =
            match w.ToleranceReads.Reads with
            | [] -> None
            | reads -> Some(List.last reads)
        ToleranceAsked = w.ToleranceReads.Asked
        Fired = w.Scheduler.Fired |> List.skip before
        Whole = whole
    }

/// A point read of the watched shop's sales on day `n`: a chart's tooltip,
/// a quoted figure. It mints the fact.
let quote (w: World) (n: int) : Async<Fact list> =
    w.Store.Query(
        w.Scope,
        {
            FactQuery.forSubjectMetric { Hierarchy = "sites"; Path = watched } (MetricRef Sales) with
                PeriodOverlaps = Some(day n)
        }
    )
    |> TestScope.ok

/// What a triggered narrative job read before its run: the heads its reads
/// returned, the moves it was handed, and what reading cost.
type NarrativeRead = {
    Heads: int
    Queries: int
    Moves: GroundedNarrativeMove list
    Cost: Measure
}

/// The narrative runs a delivery and a move enqueue, each grounded on the
/// shops' sales.
let narratives () =
    let narratives = GroundedNarrativeRegistry()

    for key in [ Report; SalesMove ] do
        GroundedNarrativeDefinition.create key key "shops" "narrator" key "Say what moved." []
        |> GroundedNarrativeDefinition.dependingOn [ Sales ]
        |> narratives.Register
        |> ignore

    narratives

/// Run the narrative job `registration` names, over a run that records what
/// it was handed and runs nothing.
let narrate (w: World) (registration: JobRegistration) : NarrativeRead =
    let requests = ConcurrentQueue<GroundedNarrativeRequest>()

    let run =
        { new IGroundedNarrativeRun with
            member _.Run request = async {
                requests.Enqueue request
                return GroundedNarrativeFailed "measured, not run"
            }
        }

    let reads = ReadProbe(w.Store, w.Storage, w.Mints)

    let handler =
        GroundedNarrativeTrigger.GroundedNarrativeJobHandler(reads, Some registry, narratives (), run) :> IJobHandler

    let _, cost =
        measured w.Storage w.Mints (handler.Execute(jobContext w.Scope registration.Payload))
        |> Async.RunSynchronously

    {
        Heads = reads.Reads |> List.sumBy (fst >> List.length)
        Queries = reads.Reads.Length
        Moves = requests |> Seq.collect _.Moves |> List.ofSeq
        Cost = cost
    }

/// The registry a narrative job reads recompute policies from, with the
/// shops' sales recomputed eagerly.
let eagerSales: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "shops"
            Definition = {
                metric Sales Sales "count" "count" "" with
                    Direction = HigherIsBetter
                    RecomputePolicy = Some RecomputePolicy.Eager
            }
        }
        {
            MetricRegistration.Module = "shops"
            Definition = {
                metric Visits Visits "count" "count" "" with
                    Direction = HigherIsBetter
                    RecomputePolicy = Some RecomputePolicy.Eager
            }
        }
    ] []

/// How many recomputes a report job over `invalidated` waits for, with the
/// shops' sales recomputed eagerly; beside it, how many the whole-scope
/// invalidation read finds of the metrics the run depends on, as the job
/// counted them before it read only those metrics.
let racing (w: World) (invalidated: Set<string>) : int * int =
    let run =
        { new IGroundedNarrativeRun with
            member _.Run _ = async { return GroundedNarrativeFailed "measured, not run" }
        }

    let handler =
        GroundedNarrativeTrigger.GroundedNarrativeJobHandler(w.Store, Some eagerSales, narratives (), run)
        :> IJobHandler

    let waited =
        match
            handler.Execute(jobContext w.Scope (GroundedNarrativeTrigger.payloadFor Report invalidated))
            |> Async.RunSynchronously
        with
        | TransientFailure reason when reason.StartsWith("waiting for ", StringComparison.Ordinal) ->
            int (reason.Split(' ').[2])
        | _ -> 0

    let whole =
        FactInvalidation.invalidatedHeads w.Store w.Scope invalidated
        |> TestScope.ok
        |> Async.RunSynchronously
        |> List.filter (fun fact ->
            fact.Metric.Value = Sales
            && FactInvalidation.policyFor (Some eagerSales) fact = RecomputePolicy.Eager)
        |> List.length

    waited, whole

/// What the series read a chart uses returned and cost.
type SeriesRead = {
    Points: int
    /// Each point's day and value, in order.
    Values: (DateTime * decimal option) list
    Cost: Measure
}

/// The watched shop's sales from day `from` to day `n`, through the series
/// read a chart uses.
let series (w: World) (from: int) (n: int) : SeriesRead =
    let deps: FactBrowseHandler.FactBrowseDeps = {
        Tables = w.Tables
        Writer = Some w.Writer
        Store = w.Store
        Gate = FactDisclosureGate.held (AdmitAll())
        Registry = Some registry
        Clock = fun () -> DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        Views = None
    }

    let request: FactSeriesQuery = {
        TableId = TableId
        Metric = Sales
        SubjectPrefix = watched
        SubjectLevel = None
        PeriodFrom = dayStart from
        PeriodTo = dayStart (n + 1)
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = None
        Grain = None
    }

    let answer, cost =
        measured w.Storage w.Mints (FactBrowseHandler.querySeries deps w.Scope "reader" request)
        |> Async.RunSynchronously

    match answer with
    | Ok s -> {
        Points = s.Points.Length
        Values = s.Points |> List.map (fun p -> p.PeriodFrom, p.Value)
        Cost = cost
      }
    | Error e -> failtestf "series from day %d to day %d: %s" from n e

/// Everything measured on one measured day.
type Measured = {
    /// The day's own delivery, with nothing quoted before it.
    Delivered: Delivery
    /// The next day's delivery, with the measured day's figure quoted first:
    /// the tolerance trigger's comparison period.
    NextDelivered: Delivery
    /// The quote of the day's figure before the next day: the facts it
    /// returned, and what it cost.
    Quoted: int * Measure
    /// A re-delivery of the day that changed nothing.
    Redelivered: Delivery
    /// A restatement of the day five days earlier.
    Restated: Delivery
    /// The narrative job the day's delivery enqueued.
    Narrative: NarrativeRead
    /// The narrative job the watched shop's move enqueued on the day, if it
    /// moved.
    MoveNarrative: NarrativeRead option
    /// The series read from day 1 to the day, twice.
    Series: SeriesRead * SeriesRead
    /// The series read of the ten days to the day, twice.
    Window: SeriesRead * SeriesRead
    /// Over the quoted day's own inputs: the recomputes a report job waits
    /// for, and the whole-scope invalidation read's count of them.
    Racing: int * int
}

/// One year of the table, delivered a day at a time.
type Year = {
    History: FactTableHistoryMode
    At: Map<int, Measured>
    /// Bytes held at the year's end by what keeps the table's rows: its
    /// chunks, and any whole images.
    HeldRows: int64
    /// Bytes of the commit records an `AsOf` read walks, which hold no rows.
    CommitRecords: int64
    /// Bytes of the table's current rows, written out once.
    RowsOnce: int64
}

let reportJob (delivery: Delivery) =
    delivery.Fired |> List.tryFind (fun job -> runKeyOf job = Report)

/// Deliver the measured day `n` and take every reading of it. The day after
/// is delivered here too, with `n` quoted before it.
let measureDay (w: World) (n: int) : Measured =
    let delivered = deliver w n "a" (rowsOf n 0m)

    let narrative =
        match reportJob delivered with
        | Some job -> narrate w job
        | None -> failtestf "day %d's delivery enqueued no report, so no narrative read was measured" n

    let moveNarrative =
        delivered.Fired
        |> List.tryFind (fun job -> runKeyOf job = SalesMove)
        |> Option.map (narrate w)

    let first = series w 1 n
    let second = series w 1 n
    let window = series w (n - 9) n
    let windowAgain = series w (n - 9) n
    let redelivered = deliver w n "b" (rowsOf n 0m)
    let restated = deliver w (restatedOf n) "c" (rowsOf (restatedOf n) 1m)

    let quoted, quoteCost =
        measured w.Storage w.Mints (quote w n) |> Async.RunSynchronously

    let racing = racing w (quoted |> List.collect _.Evidence.InputHashes |> Set.ofList)

    let next = deliver w (n + 1) "a" (rowsOf (n + 1) 0m)

    {
        Delivered = delivered
        NextDelivered = next
        Quoted = List.length quoted, quoteCost
        Redelivered = redelivered
        Restated = restated
        Narrative = narrative
        MoveNarrative = moveNarrative
        Series = first, second
        Window = window, windowAgain
        Racing = racing
    }

let yearOf (history: FactTableHistoryMode) (delegated: bool) (days: int) : Year =
    let w = worldOf history delegated
    let mutable at = Map.empty
    let mutable n = 1

    while n <= days do
        if n = Early || n = Late then
            at <- at.Add(n, measureDay w n)
            n <- n + 2
        else
            deliver w n "a" (rowsOf n 0m) |> ignore
            n <- n + 1

    let once =
        if delegated then
            let tables = DelegateTableStore(w.Storage)

            let rows =
                async {
                    match! tables.Current(w.Scope.ScopeId, TableId) with
                    | Ok(Some state) ->
                        match! tables.Written(w.Scope.ScopeId, state, None) with
                        | Ok rows -> return rows |> Array.map fst |> List.ofArray
                        | Error e -> return failtestf "the table's rows: %s" e
                    | Ok None -> return failtest "the table never committed"
                    | Error e -> return failtestf "the table's state: %s" e
                }
                |> Async.RunSynchronously

            int64 (Encoding.UTF8.GetByteCount(FactTableBlobIo.serialize rows))
        else
            0L

    {
        History = history
        At = at
        HeldRows =
            [ "chunks/"; "rows/" ]
            |> List.sumBy (fun prefix -> w.Storage.Held(DelegateRoot + prefix))
        CommitRecords = w.Storage.Held(DelegateRoot + "commits/")
        RowsOnce = once
    }

/// Each year is built once and shared by every reading of it.
let appendYear = lazy (yearOf FactTableHistoryMode.AppendByRun true Days)

let replaceYear = lazy (yearOf FactTableHistoryMode.Replace true Days)

let years () = [ appendYear.Force(); replaceYear.Force() ]

/// The shop-daily table's delegates, as a composition resolves them.
let shopDelegates (tables: IFactTableRegistry) =
    match DelegateFacts.resolve tables (Some registry) [ TableId ] with
    | Ok delegates -> delegates
    | Error e -> failtestf "resolve: %s" e

let seriesRowsOf (store: obj) : IFactSeriesRowRead =
    match store with
    | :? IFactSeriesRowRead as rows -> rows
    | _ -> failtest "the delegated store does not offer the series row read"

let sliceRowsOf (store: obj) : IFactSliceRowRead =
    match store with
    | :? IFactSliceRowRead as rows -> rows
    | _ -> failtest "the delegated store does not offer the slice row read"

/// A store decorator offering both row reads, forwarding each to `inner`
/// when `inner` offers it, and counting every read it is asked.
type SeamSpy(inner: IFactStore) =
    let mutable queries = 0
    let mutable series = 0
    let mutable slices = 0

    /// Fact queries, series row reads and slice row reads asked.
    member _.Counts = queries, series, slices

    interface IFactSeriesRowRead with
        member _.QuerySeriesRows(scope, query) =
            series <- series + 1

            match inner with
            | :? IFactSeriesRowRead as rows -> rows.QuerySeriesRows(scope, query)
            | _ -> async.Return None

    interface IFactSliceRowRead with
        member _.QuerySliceRows(scope, query, metrics) =
            slices <- slices + 1

            match inner with
            | :? IFactSliceRowRead as rows -> rows.QuerySliceRows(scope, query, metrics)
            | _ -> async.Return None

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)

        member _.Query(scope, query) =
            queries <- queries + 1
            inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

/// The delegated decorator over `inner`, its delegates the shop-daily table's.
let delegatedOver (inner: IFactStore) : DelegatedFactStore =
    DelegatedFactStore.create
        inner
        (InMemoryBlobStorage())
        (shopDelegates (tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination))
        (Some registry)
        (fun () -> DateTime.UtcNow)

let freshScope () =
    TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))

let weeklyGrouping = {
    FactBucketGrouping.none with
        Grain = FactPeriodGrain.IsoWeek
}

// ─── A weekly read of a table of three years of days (measured) ──────
//
// Recorded only where `TOOLUP_TEST_FACT_DELEGATE_SHOPS` names how many shops
// the table holds. The decorator wraps the PostgreSQL store where
// `TOOLUP_TEST_POSTGRES` names one, and the blob store otherwise; a read of
// the delegated table reaches neither. The table is written in one run and compacted outside the
// timed section; each read is then made through the browse twice: over the
// decorator offering only its row reads (the engine path, which sums every
// head it reads) and over the decorator itself.

/// The measured table's first day, a Monday.
let measuredStart = DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)

/// Shop `s` of the measured table, ten shops to a region.
let measuredShop (s: int) = [ sprintf "r%02d" (s / 10); sprintf "r%02d-s%03d" (s / 10) s ]

/// The median elapsed milliseconds and allocated megabytes of `runs` timed
/// calls of `read`, after `warm` untimed ones.
let medianOf (warm: int) (runs: int) (read: unit -> unit) : float * float =
    for _ in 1..warm do
        read ()

    let samples = [
        for _ in 1..runs ->
            let allocated = GC.GetTotalAllocatedBytes true
            let sw = Diagnostics.Stopwatch.StartNew()
            read ()
            sw.Elapsed.TotalMilliseconds, float (GC.GetTotalAllocatedBytes true - allocated) / 1048576.0
    ]

    let median (xs: float list) = (List.sort xs)[xs.Length / 2]
    median (List.map fst samples), median (List.map snd samples)