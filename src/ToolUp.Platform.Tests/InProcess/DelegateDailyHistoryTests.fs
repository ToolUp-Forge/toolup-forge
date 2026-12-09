// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DelegateDailyHistoryTests

// ─── A delegated day-grain table over a year of daily deliveries ─────
//
// A measurement pack. A table bound to delegate facts is delivered one day
// at a time for a year, once per history mode, over a storage that counts
// its operations and bytes and a fact store that counts what is asserted.
// Each figure is taken on an early day and a late day of that one year:
//
//   1. what a one-day sliced commit reads and writes;
//   2. what a delivery trigger's observation reads, and whether it fires as
//      it does over the default writer;
//   3. what a tolerance trigger reads to decide, with nothing quoted and with
//      the comparison period quoted;
//   4. what a triggered narrative job reads before its run;
//   5. what the series read a chart uses returns, mints and costs.
//
// A figure that is flat and right is a passing test that fails if it grows.
// A figure that grows with the history, or an answer that is wrong, is a
// pending test whose name states the gap: its body is the assertion the
// delegated table should meet, and its failure message carries the figures.
// Costs are counted, never timed.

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

// ─── The table and its year ──────────────────────────────────────────

[<Literal>]
let private TableId = "shop-daily"

[<Literal>]
let private Sales = "sales"

[<Literal>]
let private Visits = "visits"

/// The narrative run a delivery of the table enqueues.
[<Literal>]
let private Report = "daily-report"

/// The narrative run a move of the watched shop's sales enqueues.
[<Literal>]
let private SalesMove = "sales-move"

/// The layout root the delegate writer keeps its tables under.
[<Literal>]
let private DelegateRoot = "_delegate-tables/"

let private Days = 365

/// The early and the late day every figure is taken on.
let private Early = 10

let private Late = 360

let private shops = [
    [ "north"; "north-1" ]
    [ "north"; "north-2" ]
    [ "south"; "south-1" ]
    [ "south"; "south-2" ]
]

/// The shop whose sales step past the tolerance on the measured days.
let private watched = List.head shops

let private watchedKey = String.concat ">" watched

let private registry: IMetricRegistry =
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

let private table (history: FactTableHistoryMode) : FactTableDefinition = {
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

let private tablesFor (history: FactTableHistoryMode) (destination: string) : IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "shops"
            Definition = table history
        }
    ] [ BindFactTable(TableId, destination) ]

let private dayStart (n: int) =
    DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float (n - 1))

let private day (n: int) : TemporalExtent =
    period (dayStart n) (dayStart (n + 1)) (Some((dayStart n).ToString "yyyy-MM-dd"))

/// The days the watched shop's sales step up by 50: the measured days, and
/// the day after each, so a move is there to find on each.
let private steps = [ Early; Early + 1; Late; Late + 1 ]

/// The earlier day a measured day's restatement restates.
let private restatedOf (n: int) = n - 5

let private salesOn (shop: int) (n: int) : decimal =
    let stepped =
        if shop = 0 then
            50m * decimal (steps |> List.filter (fun s -> s <= n) |> List.length)
        else
            0m

    100m + decimal (shop * 10) + stepped

/// The day's rows, each shop's sales raised by `restatement`.
let private rowsOf (n: int) (restatement: decimal) : FactTableRow list = [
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
let private inputOf (n: int) (variant: string) =
    "sha256:"
    + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sprintf "%d/%s" n variant))).ToLowerInvariant()

// ─── Counting ────────────────────────────────────────────────────────

/// Storage traffic: operations by kind, and bytes.
type private Traffic = {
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
type private Split = {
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
type private CountingStorage(inner: IBlobStorage) =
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
type private MintCounter(inner: IFactStore) =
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
type private Measure = {
    Traffic: Split
    Asserts: int
    Minted: int
}

let private measured (storage: CountingStorage) (mints: MintCounter) (work: Async<'T>) : Async<'T * Measure> = async {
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
type private WriterProbe(inner: IFactTableWriter, storage: CountingStorage, mints: MintCounter) =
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

/// A fact-store decorator recording each `Query` it answers: the heads it
/// returned, and what answering cost.
type private ReadProbe(inner: IFactStore, storage: CountingStorage, mints: MintCounter) =
    let reads = ConcurrentQueue<Fact list * Measure>()

    member _.Reset() = reads.Clear()
    member _.Reads = List.ofSeq reads

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)

        member _.Query(scope, query) = async {
            let! result, cost = measured storage mints (inner.Query(scope, query))

            match result with
            | Ok heads -> reads.Enqueue((heads, cost))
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
let private quiet =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// A scheduler that honours an idempotency key and lists what it scheduled,
/// as the platform's does, and keeps the run keys it fired.
type private RecordingScheduler() =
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

        member _.GetRecentRuns(_, _, _) = async { return [] }

        member _.TriggerOnce(_, jobId, _) = async {
            let _, registration, _ = jobs[jobId]
            fired.Enqueue registration
            return Ok()
        }

        member _.NotifyEventWritten(_, _, _) = async { return () }

let private runKeyOf (registration: JobRegistration) =
    (GroundedNarrativeTrigger.tryParsePayload registration.Payload).Value.RunKey

/// A disclosure gate admitting every fact: the series read is measured, not
/// its gate.
type private AdmitAll() =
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
type private World = {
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

let private watchedSales: ToleranceTrigger = {
    RunKey = SalesMove
    Table = TableId
    Metric = Sales
    Subjects = Some [ watchedKey ]
    Comparison = ToleranceComparison.PreviousDelivery
    Tolerance = Tolerance.Absolute 20m
    Figure = ToleranceFigure.Cell
}

let private worldOf (history: FactTableHistoryMode) (delegated: bool) : World =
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
            let tables = tablesFor history DelegateFact.Destination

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
            let tables = tablesFor history DefaultFactTableWriter.Destination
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
            commits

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

let private jobContext (scope: ResolvedScope) (payload: string) : JobContext = {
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
type private Delivery = {
    /// The table writer's commit alone, its refresh of the fact tier included.
    Commit: Measure
    /// The delivery trigger's observation: what it read, and the run records
    /// that read returned.
    Observation: Measure * int
    /// The tolerance trigger's read, when it asked: the heads it was handed
    /// to decide on, and what reading them cost.
    Tolerance: (Fact list * Measure) option
    /// The run keys the delivery enqueued, and their jobs.
    Fired: JobRegistration list
    /// The whole delivery: open, write, commit and the unit's completion.
    Whole: Measure
}

/// Deliver day `n` as one job attempt: a run of the day's slice, naming the
/// day's input, holding `rows`.
let private deliver (w: World) (n: int) (variant: string) (rows: FactTableRow list) : Delivery =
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
        Fired = w.Scheduler.Fired |> List.skip before
        Whole = whole
    }

/// A point read of the watched shop's sales on day `n`: a chart's tooltip,
/// a quoted figure. It mints the fact.
let private quote (w: World) (n: int) : Async<Fact list> =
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
type private NarrativeRead = {
    Heads: int
    Queries: int
    Moves: int
    Cost: Measure
}

/// Run the narrative job `registration` names, over a run that records what
/// it was handed and runs nothing.
let private narrate (w: World) (registration: JobRegistration) : NarrativeRead =
    let narratives = GroundedNarrativeRegistry()

    for key in [ Report; SalesMove ] do
        narratives.Register(GroundedNarrativeDefinition.create key key "shops" "narrator" key "Say what moved." [])
        |> ignore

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
        GroundedNarrativeTrigger.GroundedNarrativeJobHandler(reads, Some registry, narratives, run) :> IJobHandler

    let _, cost =
        measured w.Storage w.Mints (handler.Execute(jobContext w.Scope registration.Payload))
        |> Async.RunSynchronously

    {
        Heads = reads.Reads |> List.sumBy (fst >> List.length)
        Queries = reads.Reads.Length
        Moves = requests |> Seq.sumBy _.Moves.Length
        Cost = cost
    }

/// What the series read a chart uses returned and cost.
type private SeriesRead = { Points: int; Cost: Measure }

/// The watched shop's sales from day 1 to day `n`, through the series read
/// a chart uses.
let private series (w: World) (n: int) : SeriesRead =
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
        PeriodFrom = dayStart 1
        PeriodTo = dayStart (n + 1)
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = None
    }

    let answer, cost =
        measured w.Storage w.Mints (FactBrowseHandler.querySeries deps w.Scope "reader" request)
        |> Async.RunSynchronously

    match answer with
    | Ok s -> {
        Points = s.Points.Length
        Cost = cost
      }
    | Error e -> failtestf "series to day %d: %s" n e

/// Everything measured on one measured day.
type private Measured = {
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
    /// The series read from day 1 to the day, twice.
    Series: SeriesRead * SeriesRead
}

/// One year of the table, delivered a day at a time.
type private Year = {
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

let private reportJob (delivery: Delivery) =
    delivery.Fired |> List.tryFind (fun job -> runKeyOf job = Report)

/// Deliver the measured day `n` and take every reading of it. The day after
/// is delivered here too, with `n` quoted before it.
let private measureDay (w: World) (n: int) : Measured =
    let delivered = deliver w n "a" (rowsOf n 0m)

    let narrative =
        match reportJob delivered with
        | Some job -> narrate w job
        | None -> failtestf "day %d's delivery enqueued no report, so no narrative read was measured" n

    let first = series w n
    let second = series w n
    let redelivered = deliver w n "b" (rowsOf n 0m)
    let restated = deliver w (restatedOf n) "c" (rowsOf (restatedOf n) 1m)

    let quoted, quoteCost =
        measured w.Storage w.Mints (quote w n) |> Async.RunSynchronously

    let next = deliver w (n + 1) "a" (rowsOf (n + 1) 0m)

    {
        Delivered = delivered
        NextDelivered = next
        Quoted = List.length quoted, quoteCost
        Redelivered = redelivered
        Restated = restated
        Narrative = narrative
        Series = first, second
    }

let private yearOf (history: FactTableHistoryMode) (delegated: bool) (days: int) : Year =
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
let private appendYear = lazy (yearOf FactTableHistoryMode.AppendByRun true Days)

let private replaceYear = lazy (yearOf FactTableHistoryMode.Replace true Days)

/// The default writer, under the same deliveries, to the early day's
/// readings: what the delivery trigger does over it.
let private defaultYear =
    lazy (yearOf FactTableHistoryMode.AppendByRun false (Early + 1))

let private years () = [ appendYear.Force(); replaceYear.Force() ]


let private modes = [ "append-by-run", appendYear; "replace", replaceYear ]

// ─── The record ──────────────────────────────────────────────────────

let private fires (runKey: string) (delivery: Delivery) =
    delivery.Fired |> List.exists (fun job -> runKeyOf job = runKey)

/// The delivery trigger's answers on a measured day: the newest day, an
/// unchanged re-delivery of it, and a restatement of an earlier day.
let private firings (m: Measured) =
    fires Report m.Delivered, fires Report m.Redelivered, fires Report m.Restated

let private costText (cost: Measure) =
    sprintf
        "table %O; fact tier %O; asserted %d, minted %d"
        cost.Traffic.Table
        cost.Traffic.Tier
        cost.Asserts
        cost.Minted

let private toleranceText (delivery: Delivery) =
    match delivery.Tolerance with
    | None -> "did not ask"
    | Some(heads, cost) ->
        let periods =
            heads
            |> List.map (fun f -> (Instant.toDateTime f.Period.From).ToString "yyyy-MM-dd")
            |> List.distinct
            |> String.concat ", "

        sprintf
            "read %d head(s) at periods [%s], fired %b; %s"
            heads.Length
            periods
            (fires SalesMove delivery)
            (costText cost)

let private recordLines (mode: string) (year: Year) = [
    for n in [ Early; Late ] do
        let m = year.At[n]
        let d = m.Delivered
        let observed, records = d.Observation
        let quoted, quoteCost = m.Quoted
        let first, second = m.Series
        let newest, redelivered, restated = firings m

        sprintf "%s day %d sliced commit: %s" mode n (costText d.Commit)
        sprintf "%s day %d whole delivery: %s" mode n (costText d.Whole)
        sprintf "%s day %d delivery trigger's observation: %d run record(s); %s" mode n records (costText observed)

        sprintf
            "%s day %d delivery trigger fires: newest day %b, unchanged re-delivery %b, restatement of day %d %b"
            mode
            n
            newest
            redelivered
            (restatedOf n)
            restated

        sprintf "%s day %d tolerance trigger, nothing quoted: %s" mode n (toleranceText d)
        sprintf "%s day %d point read of the watched shop: %d fact(s); %s" mode n quoted (costText quoteCost)
        sprintf "%s day %d tolerance trigger, day %d quoted: %s" mode (n + 1) n (toleranceText m.NextDelivered)

        sprintf
            "%s day %d narrative job's reads: %d query, %d head(s), %d move(s); %s"
            mode
            n
            m.Narrative.Queries
            m.Narrative.Heads
            m.Narrative.Moves
            (costText m.Narrative.Cost)

        sprintf "%s day %d series to day %d: %d point(s); first %s" mode n n first.Points (costText first.Cost)
        sprintf "%s day %d series to day %d again: %d point(s); %s" mode n n second.Points (costText second.Cost)

    sprintf
        "%s rows held at day %d: %d B; the table's rows once %d B; commit records %d B"
        mode
        Days
        year.HeldRows
        year.RowsOnce
        year.CommitRecords
]

let private defaultLines (year: Year) = [
    let m = year.At[Early]
    let newest, redelivered, restated = firings m
    let first, _ = m.Series

    sprintf
        "default writer day %d delivery trigger fires: newest day %b, unchanged re-delivery %b, restatement of day %d %b"
        Early
        newest
        redelivered
        (restatedOf Early)
        restated

    sprintf "default writer day %d sliced commit: %s" Early (costText m.Delivered.Commit)
    sprintf "default writer day %d tolerance trigger, nothing quoted: %s" Early (toleranceText m.Delivered)

    sprintf
        "default writer day %d narrative job's reads: %d head(s); %s"
        Early
        m.Narrative.Heads
        (costText m.Narrative.Cost)

    sprintf "default writer day %d series to day %d: %d point(s); %s" Early Early first.Points (costText first.Cost)
]

// ─── Tests ───────────────────────────────────────────────────────────

/// How many times day 10's operations day 360's may make: none more.
[<Literal>]
let private OperationsMultiple = 1

/// How many times the table's rows written once its storage may hold: the
/// current rows, and the rows replaced since that an `AsOf` read needs.
[<Literal>]
let private HeldMultiple = 2L

/// The bytes a day's cost may add for each day the table held in between,
/// as the default writer's slice-cost law allows: the table's head names
/// each period it holds, with that period's digest.
let private allowance =
    int64 (Late - Early)
    * ToolUp.Platform.Tests.Contracts.IFactTableWriterContract.SliceCostBytesPerHeldPeriod

let private notGrown (what: string) (early: Traffic) (late: Traffic) =
    let figures =
        sprintf "%s: day %d %O; day %d %O; allowance %d B for the days between" what Early early Late late allowance

    Expect.isLessThanOrEqual late.BytesRead (early.BytesRead + allowance) ("bytes read — " + figures)
    Expect.isLessThanOrEqual late.BytesWritten (early.BytesWritten + allowance) ("bytes written — " + figures)

    Expect.isLessThanOrEqual
        late.Operations
        (OperationsMultiple * early.Operations)
        (sprintf "operations, within %dx day %d's — %s" OperationsMultiple Early figures)

let private costTests (mode: string) (year: Lazy<Year>) = [

    test $"a sliced commit costs its slice, not the history the table holds ({mode})" {
        let early = year.Force().At[Early].Delivered.Commit
        let late = year.Force().At[Late].Delivered.Commit
        notGrown "the commit under the delegate layout" early.Traffic.Table late.Traffic.Table
        notGrown "the commit in the fact tier" early.Traffic.Tier late.Traffic.Tier
    }

    test $"a table holds each committed row once, not once in every later image ({mode})" {
        let y = year.Force()

        Expect.isGreaterThan y.RowsOnce 0L "the table's rows were read back"

        Expect.isLessThanOrEqual
            y.HeldRows
            (HeldMultiple * y.RowsOnce)
            (sprintf
                "rows held at day %d: %d B, within %dx the table's rows written once: %d B"
                Days
                y.HeldRows
                HeldMultiple
                y.RowsOnce)
    }

    test $"a delivery trigger's observation reads the run it observes, not every run of the table ({mode})" {
        let earlyCost, earlyRecords = year.Force().At[Early].Delivered.Observation
        let lateCost, lateRecords = year.Force().At[Late].Delivered.Observation

        Expect.equal
            (earlyRecords, lateRecords)
            (1, 1)
            (sprintf "run records read: day %d %d, day %d %d" Early earlyRecords Late lateRecords)

        notGrown "the observation" earlyCost.Traffic.Table lateCost.Traffic.Table
    }

    test $"a point read of one day costs the same on day {Late} as on day {Early} ({mode})" {
        let _, early = year.Force().At[Early].Quoted
        let _, late = year.Force().At[Late].Quoted
        notGrown "the point read under the delegate layout" early.Traffic.Table late.Traffic.Table
        notGrown "the point read in the fact tier" early.Traffic.Tier late.Traffic.Tier
    }

    ptestCase $"a triggered narrative job's grounding read costs the same on day {Late} as on day {Early} ({mode})"
    <| fun () ->
        let early = year.Force().At[Early].Narrative.Cost
        let late = year.Force().At[Late].Narrative.Cost
        notGrown "the narrative job's reads in the fact tier" early.Traffic.Tier late.Traffic.Tier

    test $"a series read mints nothing, and neither it nor a second identical read grows with the days ({mode})" {
        for n in [ Early; Late ] do
            let first, second = year.Force().At[n].Series
            Expect.equal first.Cost.Minted 0 (sprintf "day %d: the series read minted %d" n first.Cost.Minted)
            Expect.equal second.Cost.Minted 0 (sprintf "day %d: the second read minted %d" n second.Cost.Minted)

            Expect.isLessThanOrEqual
                second.Cost.Traffic.Tier.Operations
                first.Cost.Traffic.Tier.Operations
                (sprintf "day %d: first %O, second %O" n first.Cost.Traffic.Tier second.Cost.Traffic.Tier)

        let early, _ = year.Force().At[Early].Series
        let late, _ = year.Force().At[Late].Series
        notGrown "the series read in the fact tier" early.Cost.Traffic.Tier late.Cost.Traffic.Tier
        notGrown "the series read under the delegate layout" early.Cost.Traffic.Table late.Cost.Traffic.Table
    }
]

let private answerTests (mode: string) (year: Lazy<Year>) = [

    test
        $"a delivery trigger fires for the newest day and not for an unchanged re-delivery or a restatement, on day {Early} and day {Late}, as over the default writer ({mode})" {
        let expected = firings (defaultYear.Force().At[Early])
        Expect.equal expected (true, false, false) "over the default writer: the newest day only"

        for n in [ Early; Late ] do
            Expect.equal
                (firings (year.Force().At[n]))
                expected
                (sprintf "day %d: (newest day, unchanged re-delivery, restatement) over the delegate writer" n)
    }

    ptestCase $"a tolerance trigger finds a move past its tolerance with nothing quoted ({mode})"
    <| fun () ->
        for n in [ Early; Late ] do
            let delivered = year.Force().At[n].Delivered
            Expect.isTrue (fires SalesMove delivered) (sprintf "day %d: %s" n (toleranceText delivered))

    ptestCase $"a tolerance trigger finds a move past its tolerance with the comparison period quoted ({mode})"
    <| fun () ->
        for n in [ Early; Late ] do
            let next = year.Force().At[n].NextDelivered
            Expect.isTrue (fires SalesMove next) (sprintf "day %d, day %d quoted: %s" (n + 1) n (toleranceText next))

    ptestCase $"a series read returns every day the table holds ({mode})"
    <| fun () ->
        for n in [ Early; Late ] do
            let first, _ = year.Force().At[n].Series
            Expect.equal first.Points n (sprintf "the watched shop's sales from day 1 to day %d" n)
]

let tests =
    testSequenced
    <| testList "Phase 1542 — a delegated day-grain table over a year of daily deliveries" [

        test "the record: every reading, both history modes, the early and the late day, and the default writer" {
            let lines =
                (modes |> List.collect (fun (mode, year) -> recordLines mode (year.Force())))
                @ defaultLines (defaultYear.Force())

            for line in lines do
                printfn "[DelegateDailyHistory] %s" line

            for _, year in modes do
                let y = year.Force()

                // Its chunk, the subject tally, the head, the run record and
                // the table's standing; an append-by-run table also records
                // what the commit replaced.
                let writes, what =
                    match y.History with
                    | FactTableHistoryMode.AppendByRun -> 6, "its chunk, its commit record, "
                    | FactTableHistoryMode.Replace -> 5, "its chunk, "

                for n in [ Early; Late ] do
                    Expect.equal
                        y.At[n].Delivered.Commit.Traffic.Table.Writes
                        writes
                        (sprintf
                            "%A day %d: the commit wrote %sthe subject tally, the head, the run record and the table's standing"
                            y.History
                            n
                            what)
        }

        for mode, year in modes do
            testList mode (costTests mode year @ answerTests mode year)
    ]