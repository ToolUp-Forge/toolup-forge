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
//      the comparison period quoted, and whether it fires as it does over
//      the default writer;
//   4. what a triggered narrative job reads before its run, and the move a
//      tolerance trigger's job is handed;
//   5. what the series read a chart uses returns, mints and costs.
//
// Each answer is compared with the default writer's on the same deliveries,
// and each cost is a passing test that fails if it grows with the history.
// The figures every test reads are printed by the record test. Costs are
// counted, never timed.

open System
open System.Collections.Concurrent
open System.Security.Cryptography
open System.Text
open Expecto
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.FactStores.Postgres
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

let private tablesOf (definition: FactTableDefinition) (destination: string) : IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "shops"
            Definition = definition
        }
    ] [ BindFactTable(definition.Id, destination) ]

let private tablesFor (history: FactTableHistoryMode) (destination: string) : IFactTableRegistry =
    tablesOf (table history) destination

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
type private ReadProbe(inner: IFactStore, storage: CountingStorage, mints: MintCounter) =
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

/// The world over the table `definition` declares in each history mode, with
/// `between` decorating the table's writer under the delivery trigger, as a
/// composition's other writer decorators do.
let private worldOver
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

let private worldWith = worldOver table

let private worldOf = worldWith id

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
        ToleranceAsked = w.ToleranceReads.Asked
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
    Moves: GroundedNarrativeMove list
    Cost: Measure
}

/// The narrative runs a delivery and a move enqueue, each grounded on the
/// shops' sales.
let private narratives () =
    let narratives = GroundedNarrativeRegistry()

    for key in [ Report; SalesMove ] do
        GroundedNarrativeDefinition.create key key "shops" "narrator" key "Say what moved." []
        |> GroundedNarrativeDefinition.dependingOn [ Sales ]
        |> narratives.Register
        |> ignore

    narratives

/// Run the narrative job `registration` names, over a run that records what
/// it was handed and runs nothing.
let private narrate (w: World) (registration: JobRegistration) : NarrativeRead =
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
let private eagerSales: IMetricRegistry =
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
let private racing (w: World) (invalidated: Set<string>) : int * int =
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
type private SeriesRead = {
    Points: int
    /// Each point's day and value, in order.
    Values: (DateTime * decimal option) list
    Cost: Measure
}

/// The watched shop's sales from day `from` to day `n`, through the series
/// read a chart uses.
let private series (w: World) (from: int) (n: int) : SeriesRead =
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
            m.Narrative.Moves.Length
            (costText m.Narrative.Cost)

        match m.MoveNarrative with
        | None -> sprintf "%s day %d the watched shop's move enqueued no narrative" mode n
        | Some read ->
            sprintf
                "%s day %d move narrative's reads: %d query, %d head(s), moves %A; %s"
                mode
                n
                read.Queries
                read.Heads
                read.Moves
                (costText read.Cost)

        sprintf "%s day %d series to day %d: %d point(s); first %s" mode n n first.Points (costText first.Cost)
        sprintf "%s day %d series to day %d again: %d point(s); %s" mode n n second.Points (costText second.Cost)
        let window, windowAgain = m.Window
        sprintf "%s day %d series of days %d-%d: %d point(s); %s" mode n (n - 9) n window.Points (costText window.Cost)

        sprintf
            "%s day %d series of days %d-%d again: %d point(s); %s"
            mode
            n
            (n - 9)
            n
            windowAgain.Points
            (costText windowAgain.Cost)

        sprintf
            "%s day %d report job waits for %d recompute(s); the whole-scope read finds %d"
            mode
            n
            (fst m.Racing)
            (snd m.Racing)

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

    sprintf
        "default writer day %d report job waits for %d recompute(s); the whole-scope read finds %d"
        Early
        (fst m.Racing)
        (snd m.Racing)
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

    test $"a triggered narrative job's grounding read costs the same on day {Late} as on day {Early} ({mode})" {
        let early = year.Force().At[Early].Narrative.Cost
        let late = year.Force().At[Late].Narrative.Cost
        notGrown "the narrative job's reads in the fact tier" early.Traffic.Tier late.Traffic.Tier
        notGrown "the narrative job's reads under the delegate layout" early.Traffic.Table late.Traffic.Table
    }

    test
        $"a series read mints nothing, a second identical read costs no more, and ten days cost the same on day {Late} as on day {Early} ({mode})" {
        for n in [ Early; Late ] do
            let m = year.Force().At[n]

            for name, (first, second) in [ "the series from day 1", m.Series; "the series of ten days", m.Window ] do
                for read in [ first; second ] do
                    Expect.equal
                        (read.Cost.Asserts, read.Cost.Minted)
                        (0, 0)
                        (sprintf "day %d, %s: asserted %d, minted %d" n name read.Cost.Asserts read.Cost.Minted)

                Expect.isLessThanOrEqual
                    second.Cost.Traffic.Tier.Operations
                    first.Cost.Traffic.Tier.Operations
                    (sprintf
                        "day %d, %s, fact tier: first %O, second %O"
                        n
                        name
                        first.Cost.Traffic.Tier
                        second.Cost.Traffic.Tier)

                Expect.isLessThanOrEqual
                    second.Cost.Traffic.Table.Operations
                    first.Cost.Traffic.Table.Operations
                    (sprintf
                        "day %d, %s, delegate layout: first %O, second %O"
                        n
                        name
                        first.Cost.Traffic.Table
                        second.Cost.Traffic.Table)

        let early, _ = year.Force().At[Early].Window
        let late, _ = year.Force().At[Late].Window
        notGrown "ten days of the series in the fact tier" early.Cost.Traffic.Tier late.Cost.Traffic.Tier
        notGrown "ten days of the series under the delegate layout" early.Cost.Traffic.Table late.Cost.Traffic.Table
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

    test $"a tolerance trigger finds a move past its tolerance with nothing quoted, as over the default writer ({mode})" {
        let expected = fires SalesMove (defaultYear.Force().At[Early].Delivered)
        Expect.isTrue expected "over the default writer, the step on the early day fires"

        for n in [ Early; Late ] do
            let delivered = year.Force().At[n].Delivered
            Expect.equal (fires SalesMove delivered) expected (sprintf "day %d: %s" n (toleranceText delivered))
    }

    test
        $"a tolerance trigger finds a move past its tolerance with the comparison period quoted, as over the default writer ({mode})" {
        let expected = fires SalesMove (defaultYear.Force().At[Early].NextDelivered)
        Expect.isTrue expected "over the default writer, the step on the day after the early day fires"

        for n in [ Early; Late ] do
            let next = year.Force().At[n].NextDelivered

            Expect.equal
                (fires SalesMove next)
                expected
                (sprintf "day %d, day %d quoted: %s" (n + 1) n (toleranceText next))
    }

    test $"a tolerance trigger's reads store nothing but the facts its move names ({mode})" {
        let check (label: string) (delivery: Delivery) =
            let unnamed, named =
                delivery.ToleranceAsked
                |> List.partition (fun (query, _, _) -> query.Subject.IsNone)

            for query, heads, cost in unnamed do
                Expect.equal
                    (cost.Asserts, cost.Minted)
                    (0, 0)
                    (sprintf
                        "%s: a read naming no subject (period %A) answered %d head(s) and asserted %d, minted %d"
                        label
                        query.PeriodOverlaps
                        heads.Length
                        cost.Asserts
                        cost.Minted)

            // A move names the watched shop's figure on each side: at most
            // those two facts are quoted, one point read each.
            Expect.isLessThanOrEqual named.Length 2 (sprintf "%s: %d point read(s)" label named.Length)

            for query, _, _ in named do
                Expect.equal
                    (query.Subject |> Option.map _.Path)
                    (Some watched)
                    (sprintf "%s: a quote names the watched shop" label)

            let minted = named |> List.sumBy (fun (_, _, cost) -> cost.Minted)

            Expect.isLessThanOrEqual
                minted
                (if fires SalesMove delivery then 2 else 0)
                (sprintf "%s: minted %d" label minted)

        for n in [ Early; Late ] do
            let m = year.Force().At[n]
            check (sprintf "day %d" n) m.Delivered
            check (sprintf "day %d, day %d quoted" (n + 1) n) m.NextDelivered
            check (sprintf "day %d restated" (restatedOf n)) m.Restated
    }

    test $"a tolerance trigger's narrative job reads its move as over the default writer, storing nothing ({mode})" {
        let shape (read: NarrativeRead option) =
            read
            |> Option.map (fun r ->
                r.Moves
                |> List.map (fun move ->
                    let standing =
                        function
                        | GroundedNarrativeMoveFact.Current _ -> "current"
                        | GroundedNarrativeMoveFact.Restated _ -> "restated"
                        | GroundedNarrativeMoveFact.Withdrawn _ -> "withdrawn"
                        | GroundedNarrativeMoveFact.Derived _ -> "derived"

                    move.Metric, move.Subject, standing move.From, standing move.To))

        let expected = shape (defaultYear.Force().At[Early].MoveNarrative)

        Expect.equal
            expected
            (Some [ Sales, watchedKey, "current", "current" ])
            "over the default writer: one move of the watched shop's sales, both facts standing"

        for n in [ Early; Late ] do
            let read = year.Force().At[n].MoveNarrative
            Expect.equal (shape read) expected (sprintf "day %d: %A" n read)

            let cost = read.Value.Cost

            Expect.equal
                (cost.Asserts, cost.Minted)
                (0, 0)
                (sprintf "day %d: the job asserted %d, minted %d" n cost.Asserts cost.Minted)
    }

    test $"a triggered narrative job waits for the recomputes the whole-scope invalidation read finds ({mode})" {
        let defaultWaited, defaultWhole = defaultYear.Force().At[Early].Racing
        Expect.isGreaterThan defaultWhole 0 "over the default writer the quoted day's inputs invalidate its sales"
        Expect.equal defaultWaited defaultWhole "over the default writer"

        for n in [ Early; Late ] do
            let waited, whole = year.Force().At[n].Racing
            Expect.isGreaterThan whole 0 (sprintf "day %d: the quoted day's inputs invalidate its quoted sales" n)
            Expect.equal waited whole (sprintf "day %d: waited for %d, the whole-scope read finds %d" n waited whole)
    }

    test $"a series read returns every day the table holds, as the default writer does ({mode})" {
        let expected, _ = defaultYear.Force().At[Early].Series
        Expect.equal expected.Points Early "over the default writer: every day to the early day"

        for n in [ Early; Late ] do
            let first, _ = year.Force().At[n].Series
            Expect.equal first.Points n (sprintf "the watched shop's sales from day 1 to day %d" n)

        let early, _ = year.Force().At[Early].Series
        Expect.equal early.Values expected.Values "the early day's series, point by point, over the default writer"
    }
]

/// A notification channel that delivers nothing.
let private silent =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()
    }

/// The writer decorators a composition may put between the delivery trigger
/// and the table's writer.
let private decorators: (string * (IFactTableWriter -> IFactTableWriter)) list = [
    "the tolerance trigger",
    ToleranceTrigger.decorate
        []
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        quiet
    "the slice-vintage job", FactSliceVintageJob.decorate [] (fun () -> None) (fun () -> None) quiet
    "the fact-browse notice", FactBrowseHandler.notifyingWriter silent
]

let private forwardingTests = [
    for name, decorate in decorators do
        test $"a delivery trigger over {name} reads the run it observes, not every run of the table" {
            let w = worldWith decorate FactTableHistoryMode.AppendByRun true

            for n in 1..2 do
                deliver w n "a" (rowsOf n 0m) |> ignore

            let _, records = (deliver w 3 "a" (rowsOf 3 0m)).Observation
            Expect.equal records 1 (sprintf "run records the observation read on the third delivery, through %s" name)
        }
]

// ─── The orphan sweep at the end of a run ────────────────────────────

/// A blob store that logs every operation under the delegate layout as
/// (kind, name, names listed), and refuses deletes on demand.
type private SweepLog(inner: IBlobStorage) =
    let log = ConcurrentQueue<string * string * int>()
    let note kind (name: string) listed = log.Enqueue((kind, name, listed))

    /// While true, every `Delete` is refused.
    member val Refusing = false with get, set

    /// How many operations have been logged; `Since` reads from here on.
    member _.Mark = log.Count

    /// The operations logged since `mark`.
    member _.Since(mark: int) = log |> Seq.skip mark |> List.ofSeq

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            note "write" blobName 0
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) =
            note "read" blobName 0
            inner.Download(container, blobName)

        member this.Delete(container, blobName) =
            note "delete" blobName 0

            if this.Refusing then
                async { return Error(sprintf "refused: %s" blobName) }
            else
                inner.Delete(container, blobName)

        member _.List(container, prefix) = async {
            let! names = inner.List(container, prefix)
            note "list" prefix names.Length
            return names
        }

        member _.Exists(container, blobName) =
            note "exists" blobName 0
            inner.Exists(container, blobName)

        member _.GetMetadata(container, blobName) =
            note "metadata" blobName 0
            inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            note "read" blobName 0
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

/// What a run's end read of the runs before it.
type private SweepCost = {
    /// Run records read or probed, the ending run's own excepted.
    EarlierRecords: int
    /// Names returned by listings of the kept provenance and methods.
    KeptNamesListed: int
}

/// The delegate writer alone over a logging store: the table, in replace
/// mode, one day committed a run.
type private SweepWorld = {
    Log: SweepLog
    Writer: IFactTableWriter
    Scope: ResolvedScope
}

let private sweepWorld () : SweepWorld =
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(float ticks.Value)

    let log = SweepLog(InMemoryBlobStorage())
    let blobs = log :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let tables = tablesFor FactTableHistoryMode.Replace DelegateFact.Destination

    let delegates =
        match DelegateFacts.resolve tables (Some registry) [ TableId ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let store =
        DelegatedFactStore.create
            (BlobFactStore.createWithRegistryAndClock blobs events (Some registry) clock)
            blobs
            delegates
            (Some registry)
            clock
        :> IFactStore

    {
        Log = log
        Writer =
            DelegatedFactStore.writer None blobs events tables (Some registry) delegates (fun () -> Some store) clock
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))
    }

let private sweepMethod = DeclaredMethod.create "shop.load" "v1"

let private sweepOk label (r: Async<Result<'T, FactTableWriteError>>) : 'T =
    match Async.RunSynchronously r with
    | Ok v -> v
    | Error e -> failtestf "%s: %s" label (FactTableWriteError.describe e)

/// Open day `n`'s run, with the method when `declared`, and stage its rows.
let private openDay (w: SweepWorld) (declared: bool) (n: int) : FactTableRunRecord =
    let options =
        FactTableRunOptions.none
        |> FactTableRunOptions.forSlice (day n)
        |> fun o ->
            if declared then
                FactTableRunOptions.withMethod sweepMethod o
            else
                o

    let run =
        sweepOk (sprintf "open day %d" n) (w.Writer.OpenRun(w.Scope, TableId, options = options))

    sweepOk (sprintf "write day %d" n) (w.Writer.WriteRows(w.Scope, run.RunId, rowsOf n 0m))
    |> ignore

    run

/// What `ended` cost of the runs before `runId`.
let private sweepCostOf (w: SweepWorld) (mark: int) (runId: string) : SweepCost =
    let ops = w.Log.Since mark

    {
        EarlierRecords =
            ops
            |> List.filter (fun (kind, name, _) ->
                (kind = "read" || kind = "exists")
                && name.StartsWith(DelegateRoot + "runs/", StringComparison.Ordinal)
                && not (name.Contains runId))
            |> List.length
        KeptNamesListed =
            ops
            |> List.filter (fun (kind, name, _) ->
                kind = "list"
                && (name.StartsWith(DelegateRoot + "methods/", StringComparison.Ordinal)
                    || name.StartsWith(DelegateRoot + "provenance/", StringComparison.Ordinal)))
            |> List.sumBy (fun (_, _, listed) -> listed)
    }

/// Commit day `n`, and what its end read of the runs before it.
let private commitDay (w: SweepWorld) (declared: bool) (n: int) : SweepCost =
    let run = openDay w declared n
    let mark = w.Log.Mark

    sweepOk (sprintf "commit day %d" n) (w.Writer.Commit(w.Scope, run.RunId))
    |> ignore

    sweepCostOf w mark run.RunId

/// Abandon day `n`'s run, and what its end read of the runs before it.
let private abandonDay (w: SweepWorld) (declared: bool) (n: int) : SweepCost =
    let run = openDay w declared n
    let mark = w.Log.Mark

    sweepOk (sprintf "abandon day %d" n) (w.Writer.Abandon(w.Scope, run.RunId, "ended"))
    |> ignore

    sweepCostOf w mark run.RunId

/// The blobs at rest under the delegate layout's `area`.
let private atRestUnder (w: SweepWorld) (area: string) =
    (w.Log :> IBlobStorage).List(w.Scope.ScopeId, DelegateRoot + area)
    |> Async.RunSynchronously

/// The run counts the end of a run is measured after.
let private sweepCounts = [ 5; 50; 500 ]

/// Commit runs until each count in `sweepCounts` is committed, and measure
/// the end of the run after each.
let private sweepCurve (declared: bool) : (int * SweepCost) list =
    let w = sweepWorld ()
    let last = List.max sweepCounts

    [
        for n in 1 .. last + 1 do
            let cost = commitDay w declared n

            if sweepCounts |> List.contains (n - 1) then
                yield n - 1, cost
    ]

let private sweepCurves =
    lazy
        [
            "with a declared method", sweepCurve true
            "without a method", sweepCurve false
        ]

let private sweepTests = [
    test "the record: what a run's end reads of the runs before it, at 5, 50 and 500 committed runs" {
        for name, curve in sweepCurves.Force() do
            for committed, cost in curve do
                printfn
                    "[DelegateDailyHistory] sweep, %s, after %d committed runs: %d earlier run records read or probed, %d kept names listed"
                    name
                    committed
                    cost.EarlierRecords
                    cost.KeptNamesListed
    }

    test "a run's end reads as many earlier run records after 500 committed runs as after 5 (1573)" {
        for name, curve in sweepCurves.Force() do
            let first = snd curve.Head

            for committed, cost in curve do
                Expect.equal cost first (sprintf "%s: the end of a run after %d committed runs" name committed)
    }

    test "a run whose leftovers the store refused is reclaimed by a later run's end, at the same cost (1573)" {
        let w = sweepWorld ()

        for n in 1..3 do
            commitDay w true n |> ignore

        let settled = commitDay w true 4
        w.Log.Refusing <- true
        let refused = abandonDay w true 5
        w.Log.Refusing <- false
        Expect.isNonEmpty (atRestUnder w "methods/") "the abandoned run's method is at rest"

        Expect.hasLength (atRestUnder w "staged/") 1 "and so is its staged batch"

        let retried = commitDay w true 6
        let abandoned = (atRestUnder w "runs/").Length

        Expect.isEmpty (atRestUnder w "staged/") "the later run's end reclaimed the staged batch"

        Expect.equal (atRestUnder w "methods/").Length 5 "and the abandoned run's method, keeping every committed run's"

        Expect.equal abandoned 6 "every run's record stays"
        Expect.equal refused.KeptNamesListed 0 "the refused end listed no kept provenance"
        Expect.equal retried.KeptNamesListed 0 "nor did the end that reclaimed it"

        Expect.isLessThanOrEqual
            retried.EarlierRecords
            (settled.EarlierRecords + 2)
            "the reclaiming end probed and read the refused run's record and no other earlier run's"

        let after = commitDay w true 7
        Expect.equal after settled "once reclaimed, a run's end costs what it did before"
    }

    test "a scope an earlier release wrote is walked once, by the first run's end, and never again (1573)" {
        let w = sweepWorld ()

        for n in 1..5 do
            commitDay w true n |> ignore

        // An earlier release's leftovers: an abandoned run's staged batch and
        // method, which a refused delete left, and no record of the sweep.
        w.Log.Refusing <- true
        abandonDay w true 6 |> ignore
        w.Log.Refusing <- false

        for name in
            (w.Log :> IBlobStorage).List(w.Scope.ScopeId, DelegateRoot + "sweep")
            |> Async.RunSynchronously do
            (w.Log :> IBlobStorage).Delete(w.Scope.ScopeId, name)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "forget the sweep: %s" e)

        let walked = commitDay w true 7
        Expect.isGreaterThan walked.KeptNamesListed 0 "the first run's end walked the kept provenance"
        Expect.isEmpty (atRestUnder w "staged/") "and reclaimed the earlier release's staged batch"
        Expect.equal (atRestUnder w "methods/").Length 6 "and its method, keeping every committed run's"

        let next = commitDay w true 8
        Expect.equal next.KeptNamesListed 0 "the next run's end walks nothing"
        let later = commitDay w true 9
        Expect.equal later next "and neither does any after it"
    }
]

// ─── The period index ────────────────────────────────────────────────

/// A delegated table's head as the release before the period index stored
/// it: every period in the head.
type private EarlierPeriodHead = {
    Current: DelegateTableCommit
    Periods: FactTablePeriodEntry list
}

let private awaited (label: string) (work: Async<Result<'T, 'E>>) : 'T =
    match Async.RunSynchronously work with
    | Ok value -> value
    | Error e -> failtestf "%s: %A" label e

/// The table's indexed state, and every period it holds.
let private indexedOf (tables: DelegateTableStore) (scope: string) =
    match awaited "the table's state" (tables.State(scope, TableId)) with
    | Some({
               Image = DelegateImage.Indexed indexed
           } as state) -> state, indexed, awaited "its periods" (tables.IndexedEntries(scope, TableId, indexed, None))
    | other -> failtestf "expected a table in a period index, got %A" other

/// The values a point read of day `n` answers.
let private valuesOn (w: World) (n: int) =
    quote w n
    |> Async.RunSynchronously
    |> List.map (fun f -> sprintf "%A" f.Value)
    |> List.sort

let private indexTests = [
    test "a table the release before the period index wrote is read as it is, and its first commit leaves it indexed" {
        let w = worldOf FactTableHistoryMode.Replace true
        let scope = w.Scope.ScopeId
        let blobs = w.Storage :> IBlobStorage
        let tables = DelegateTableStore(blobs)

        for n in 1..3 do
            deliver w n "a" (rowsOf n 0m) |> ignore

        let before = [ for n in 1..3 -> valuesOn w n ]
        let _, _, periods = indexedOf tables scope
        let current = awaited "the commit" (tables.Committed(scope, TableId)) |> Option.get

        // The layout the release before wrote: every period in the head, and
        // no index.
        awaited
            "the earlier head"
            (FactTableBlobIo.put blobs scope (tables.PeriodHeadName TableId) { Current = current; Periods = periods })

        for name in blobs.List(scope, tables.IndexPrefix TableId) |> Async.RunSynchronously do
            blobs.Delete(scope, name) |> Async.RunSynchronously |> ignore

        Expect.equal [ for n in 1..3 -> valuesOn w n ] before "read as it is"

        deliver w 4 "a" (rowsOf 4 0m) |> ignore

        let head = awaited "the head" (tables.PeriodHead(scope, TableId)) |> Option.get
        Expect.isNone head.Periods "the head holds no period now"
        Expect.isSome head.Index "it names the table's period index"

        let _, _, indexed = indexedOf (DelegateTableStore(blobs)) scope

        Expect.equal
            (indexed |> List.map (fun e -> e.From, e.Rows, e.Digest))
            ((periods |> List.map (fun e -> e.From, e.Rows, e.Digest))
             @ [
                 let added = List.last indexed
                 added.From, added.Rows, added.Digest
             ])
            "every period carried into the index as it was, and the new day beside them"

        Expect.equal [ for n in 1..3 -> valuesOn w n ] before "the carried days read as they did"
        Expect.isNonEmpty (valuesOn w 4) "and the new day reads"

        // The release before reads a head this release writes as no table it
        // can extend: it finds no periods there.
        match
            FactTableBlobIo.tryGet<EarlierPeriodHead> blobs scope (tables.PeriodHeadName TableId)
            |> Async.RunSynchronously
        with
        | Error _ -> ()
        | Ok(Some earlier) when isNull (box earlier.Periods) -> ()
        | other -> failtestf "the release before read this head as %A" other
    }

    test "a read of a part of the period index that was changed fails: it never reads as a smaller table" {
        let w = worldOf FactTableHistoryMode.Replace true
        let scope = w.Scope.ScopeId
        let blobs = w.Storage :> IBlobStorage

        for n in 1..3 do
            deliver w n "a" (rowsOf n 0m) |> ignore

        let tables = DelegateTableStore(blobs)
        let state, indexed, _ = indexedOf tables scope

        let root =
            awaited "the root" (tables.IndexRoot(scope, TableId, indexed.Root, indexed.Digest))

        let name = FactTablePeriodIndex.partOf (tables.IndexPrefix TableId) root.Ranges.Head

        let part =
            awaited "the part" (FactTableBlobIo.tryGet<FactTableIndexPart> blobs scope name)
            |> Option.get

        awaited
            "the tamper"
            (FactTableBlobIo.put blobs scope name {
                part with
                    Entries = List.tail part.Entries
            })

        match DelegateTableStore(blobs).Written(scope, state, None) |> Async.RunSynchronously with
        | Error e -> Expect.stringContains e "period index" "the read fails, naming the index"
        | Ok rows -> failtestf "a tampered index read as %d rows" rows.Length
    }
]

// ─── Blocks: what a series read reads after the maintenance call ─────

/// The watched shop's sales from day `from` to day `until`, as the branch
/// read a series asks answers them, as of `asOf` when given.
let private branchRead (store: IFactStore) (scope: ResolvedScope) (from: int) (until: int) (asOf: DateTime option) =
    store.Query(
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
                AsOf = asOf
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously

/// The facts the fact tier holds in the world's scope.
let private factsHeld (w: World) =
    (w.Mints :> IFactStore).Query(w.Scope, FactQuery.all)
    |> TestScope.ok
    |> Async.RunSynchronously
    |> List.length

let private compact (w: World) =
    (w.Store :?> DelegatedFactStore).Compact(w.Scope) |> Async.RunSynchronously

/// The blobs the maintenance call writes.
let private BlocksRoot = DelegateRoot + "blocks/"

/// An imported run of day `n`'s rows, its origin the watched shop's region.
let private deliverImported (w: World) (n: int) =
    let imported =
        ImportedRun [
            {
                RootMember = List.head watched
                CertificateRef = "cert:north"
                TriggerRef = "import:north"
                Withdrawal = None
                Cells = [
                    {
                        Subject = watched
                        Metric = Sales
                        From = dayStart n
                        To = dayStart (n + 1)
                        Disclosure = Internal
                    }
                ]
            }
        ]

    let options =
        FactTableRunOptions.none
        |> FactTableRunOptions.withInputs [ inputOf n "imported" ]
        |> FactTableRunOptions.forSlice (day n)

    let ok label (r: Async<Result<'T, FactTableWriteError>>) =
        match Async.RunSynchronously r with
        | Ok v -> v
        | Error e -> failtestf "%s: %s" label (FactTableWriteError.describe e)

    let run =
        ok "open" (w.Writer.OpenRun(w.Scope, TableId, provenance = imported, options = options))

    ok "write" (w.Writer.WriteRows(w.Scope, run.RunId, rowsOf n 7m)) |> ignore
    ok "commit" (w.Writer.Commit(w.Scope, run.RunId)) |> ignore

/// A history with a replaced day, carried-over days and an imported run,
/// over two ranges of the period index.
let private mixedHistory () =
    let w = worldOf FactTableHistoryMode.AppendByRun true

    for n in [ 1; 2; 3; 70; 71 ] do
        deliver w n "a" (rowsOf n 0m) |> ignore

    deliver w 2 "b" (rowsOf 2 3m) |> ignore
    deliverImported w 72
    w

/// A storage that refuses every block write after the first `allowed`: a
/// maintenance call that stops part-way.
let private refusingBlocks (inner: IBlobStorage) (allowed: int) : IBlobStorage =
    let written = ref 0

    { new IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom
        member _.ComposeFrom(c, t, s) = inner.ComposeFrom(c, t, s)

        member _.Upload(container, blobName, content) =
            if blobName.StartsWith(BlocksRoot, StringComparison.Ordinal) then
                written.Value <- written.Value + 1

                if written.Value > allowed then
                    async.Return(Error "stopped")
                else
                    inner.Upload(container, blobName, content)
            else
                inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)
    }

/// The blobs a table written by forge 0.49.0 at main `31848cd11` holds, and
/// the watched shop's sales as that release read them: written by that
/// release's delegate writer (three days, the second restated, the third
/// under a declared method, and a day of a later range by an imported run),
/// never by this one. Each blob is its name, a tab and its content; then
/// `--`; then each fact's id, period start, value and disclosure.
let private writtenByMain =
    "H4sIAAAAAAACCu1bWW8byRF+ln9FwNfo6PvQwwKxdjcxYq8D21kDMYRFH9XS7FJDZTi0Yxj676kZipd4zAwp0RJWgg2Jw2bX0VVf"
    + "f1Xd/C1CHy5cCUel830YnoTLUf7H8GR4Obg+ii7rfz2hR+T49+EgP/jWezfKh73TT996H6rBr2LvtDcb2Dus3q8fCsYYF4Zrn5xw"
    + "RnvJE3HUuiC8jszh0I8os7hyxR+907XTvYf/jiAPgM//SvH12eDqKitLiH8r8REjTB8R1I5+IOS0+seOyfjnP/XgvIS8/DG7gGE1"
    + "3DFPwDkdhPTEEwmMKMIg4BPLKOGaBZ9QRW90AK1MVGBE8F4q6USStneD9g2+nA1GOU7HUbuR/x1COXuA6l27ojLl5dezQX90lVe2"
    + "DR26tX7/czbMyupPnOlfUGSD+HMxuBpbohYtIfOWjMd+GMyPZCtG3pzXGo5X6FY7/LuXD4ryEuepfx/R3vlkykq9dio0Cz/svXYe"
    + "+gtTVS771fVHlf1TR6BqwfVd0TulhN7MvDJ7zugNPv9YVEudv/zaJp5uDjdYzB6PxXSNxWxXi4eDUW1x/fsxrTFbYzHvbvH5zYvf"
    + "muGKdYcrHxIQBYpwb4RiyvMQgWjqo+GMcLEFXLEWcGU2wRU3mnOdBPEMEgSvuCdEMOl9EilSwwUqSHWKYAm1XnOllAcKnqioCcRF"
    + "uFJd4UrNFk3dA1zxh4Ir1iKUebtQZo1wxVomb2M87QJX+7SYspbJ29XiTnC1T4vZGotFd4vbwRXvDlfKuqhVikkFJlzgznJPE+dU"
    + "EuOY1FvAFW+GKyo2wZVljghBhUieK6MMcOeIdahbkMZpa1i0JHAtlfMxxYqMqWhE4tEFzT0swpXtCld2tmj2HuBKPBRc8RahLNqF"
    + "Mm+EK94yeRvjaRe42qfFlLdM3q4Wd4KrfVrM1lgsu1vcDq7EFsVgpFIbnbCykgKkdYQoysFTiUyPBLUFXIlmuGJkE1ypCq+T1Dox"
    + "GRWlKtgEXDGiBQ/ehBiDMM6k5KNyUluNijNApb1ElWP4k8DVXtmVblsaNcXTk2FXum1p1NHix8uudEuAbra4HVzJ7nAF4GjkGjtA"
    + "WIdWRVUkQjJrDJOJaGm2gCvZAq7UJrjCzhRHNbiIJHJpwQUZeDQp6ESp5EKASYpaZpTGyjAlid0sZ4mPgBW15mYRrijrilfVJybL"
    + "VtcEOyGWOKL0QRALJyZN0bxG+N1orqZqiGZGyMpopozcDefGmNoasvZsMl1nMt3V5PaYtWeT2TqTWXeTV4JWDQwLqEWWf+gcjG1A"
    + "necG/HdtwKOCcN13Adtvp5/Op9FRI9r9NWHHIIn2TF0LgWrKhXcyeKSxFH0ng1GW8qiDQz+aZABjkwRsIirvA+OAJbllGArUp4qC"
    + "n1V7J06FUneJU9YtTp87r9+l89olTrfnh8txikhIaGBYd2KqC8aD9FiC4TorSZipstw4pYMh+E8EdGliCVtKETFVEQ9pLk7ZbnHK"
    + "u8Xpc8vtu9SwXeJ0+7bLcpwGQpziCnefaAW1OhlilQ88SaZZDNgYAKlosBrhAF8n0N5inYLRCk67pOfilO8Wp6Ljvv/ca/nucfrE"
    + "IHR/6B8UIMvzHHdUpCpKe5IwKiPnijhrtOUOHAaLlUnzaB14YZPAONCCaseYmFNd7JZVsltWPbcEvldLoPUGsFNRuByqxFKmMMl8"
    + "EGBtMtwqF2yERDEItMRtVUQsX7igCpFNmmCRxvIQtHbCRA5zoSrXheoluDgfqJOYPBsVBVRL8Byejz88x06qBD9xF6NDf3ahHE4z"
    + "jFQh7PILqOz5Bb6MfV4/ifW7/87D3Kt3cDX4fPv3a1dUOr7BB0XVzjtHSS9dGS6nuktuQHKpvfGGamtpgsSplgG7AxwpAWAxiPVf"
    + "dCZGpkNy1tkohfVIbr1IqPt0SVFAPur3D3uv8gj/w7mXEi2r3mi1I/RWpGmbT89YWuWQcQfzn/C1pvnU4tr9HXIoXJmhiCmlmrh9"
    + "gdv85Ip+NvZRQ5C+Rh0Xx61ht5VKs6LBR6q995QSFRSWCTF5SghSWaS8VAcMD1L9DzUn4xLZhNO4NpC0U7gfV0F86YoxHtcdWyiz"
    + "8cvtHD8uxHDa7T59gv4dz3C+7dpNpzi4s2g/5WWR3a7mU+reHD4tGnf49Gu59gjz58OIw5mZjC6ZKWdm0jvb0ZKZazneHTPX87wF"
    + "M2nEC8hJJSsxi5yWVgJNQqpAgiOYk9gvsRQEtqSxh8KFw0KacHSGlBo3pweAQrEbkMkTdPBdIKtdvhbIniBr7tdrvYI2j4OgAyd+"
    + "e42RuI55yXlLX7ohLLZEVimW5eDQEUuqfeoFKMrT8Zne+fIHr6C8RBpz0tRjnBj6ph4/JZfH/YGLqOT48a/IuMap9Zmu0nKARq9w"
    + "Xge3nfVddtXGbyukXxdICXOHbjxpkjTR7NXVNToOYl0KYfy+GwzKN3DlAc/gpuekZ+jgLGUBRb3DFsfpvMcxmIvs4gKK8TtZPd/0"
    + "vY9ZeRkL98X1JzTyDPr9NmfQ6O8iC9Ui1BXH4T1m1o/ZMPQHw1FRRdsrZP1FjvphOqxKiGKUHy3BQ5gUFieYYJYLLo0g7FbE8arj"
    + "xblxdP04ctx0sniwi4ZmvWQ2r6HeZEnTmdIuGlKxXjKf0xC3ig2WNGX6Lhoysl6ymNfQbrKkqY+8k4ZqvWQ5pyE2OjdY0oQfbTWs"
    + "AXHfwX9X6F7i+Y7Q/YToXaF7ibo7Qh8ikIYnTbEw2cB2v6nxPlzClZvu7HQzdamwfD11IdV8JfKUOKVv+LIc1Xdbpu2obfpZj+9+"
    + "yFPrZ729rqqieiVe5dejqnWJ96IuMd3UKdnpB285IWN5388C7OP7gGMqOiFU/8iG5aDAciS5/hDqln4YFDOmym7WZVgDHLTNsOYz"
    + "0W4Zhu2iDRnGHyzDHtlJbIsMI3MZxrtk2Ldlej1l4z3s6mOI1FT8hwkhn90WnL+OjE8L+JwNKufj1/cOZ2creN0ceTb0S9c7lVWP"
    + "opM81kYeXZBHu8qrL0L+MLkO2UIeW5DH5uU9OcBiciNg3fed9XsCrLYV/O6XjToCFt8EWOzBAOuRXXF6pgTzbHszJbjvL7FNMqxT"
    + "+2qHVGwqmlqmYov7qR3Zud6UivTBUvGR3Yp9TsX5zY48xc2ubQN398sr3TKsqXX/UBn2fJ/jsWZY1dJbn2EP8HWi3TNsWLo8ZvnF"
    + "iqMaXLra5/dnxs04ByC2+xYTrj0Ms3ivtOFmlQ++AFxPrH775facdXlc6frVOfEKV91Nz9sSq83pzhgdRPP38lYPXPFttslANOHo"
    + "6IWy2hiN7SuBxALzO4JDdm+YCMxUpD9ZJPrc4Y4rrWBJuiiwoekxowTeSzDuYFPz5mD8JbW/4Pn2wftRkfD+ZOWqFyEhdgQAb/F4"
    + "22OrUUSFswdtJaYooxTFWmwIKKTcKQTjvCTJgSGGAd4qlgeb9qSZUL0g1FEjqYrCEMWQthOULAIwQQnyiGQRNhiLxkvDIwSrtNbM"
    + "RjyIx9ZD8laZg03BNRPKF4TKxCXBRipDcwzCamIOj6KpD1ZoEwIVBq98AEIpgBBaqOqGKcOjaLxcI4m04WBTUk2E4lHLweR07v9/"
    + "pVP3SE8AAA=="

/// The blobs of `writtenByMain`, by name, and the facts that release read.
let private mainFixture =
    lazy
        (use input =
            new IO.Compression.GZipStream(
                new IO.MemoryStream(Convert.FromBase64String writtenByMain),
                IO.Compression.CompressionMode.Decompress
            )

         use reader = new IO.StreamReader(input, Encoding.UTF8)
         let lines = reader.ReadToEnd().Split('\n') |> List.ofArray
         let cut = lines |> List.findIndex ((=) "--")

         let blobs =
             lines
             |> List.take cut
             |> List.map (fun line ->
                 let tab = line.IndexOf '\t'
                 line.Substring(0, tab), line.Substring(tab + 1))

         blobs, List.skip (cut + 1) lines)

/// A fact as the fixture records it.
let private fixtureLine (f: Fact) =
    sprintf "%s\t%s\t%A\t%A" f.FactId ((Instant.toDateTime f.Period.From).ToString "o") f.Value f.Disclosure

let private blockTests = [
    test "a series read reads the same facts after the maintenance call, ids, lineage and provenance, and stores none" {
        let w = mixedHistory ()
        let asserts, _ = w.Mints.Counts
        let held = factsHeld w
        let before = branchRead w.Store w.Scope 1 72 None
        Expect.equal before.Length 6 "every day the watched shop has"

        let report = compact w
        Expect.isEmpty report.Skipped "nothing skipped"
        Expect.equal report.Ranges 2 "both ranges copied"
        Expect.isGreaterThan (w.Storage.Held BlocksRoot) 0L "blocks are held"

        let mark = w.Storage.Now
        let after = branchRead w.Store w.Scope 1 72 None
        let traffic = Split.Since(w.Storage.Now, mark)

        Expect.equal after before "the same facts, point for point: id, value, period, method, evidence, disclosure"

        Expect.equal
            (after
             |> List.map (fun f -> f.Method, f.Evidence.TriggerRef, f.Evidence.InputHashes, f.AsOf))
            (before
             |> List.map (fun f -> f.Method, f.Evidence.TriggerRef, f.Evidence.InputHashes, f.AsOf))
            "each under its own run: the imported day under its certificate, the replaced day under its restatement"

        Expect.isTrue
            (after |> List.exists (fun f -> f.Method = Imported "cert:north"))
            "the imported day is in the certificate's lineage"

        Expect.isLessThanOrEqual traffic.Table.Reads 4 "the head, the root and a block a range"
        Expect.equal (factsHeld w) held "the fact tier holds what it held"
        Expect.equal (fst w.Mints.Counts) asserts "nothing was asserted"
    }

    test "the maintenance call writes nothing a commit reads, and a commit after it costs what it did" {
        let plain = mixedHistory ()
        let compacted = mixedHistory ()
        compact compacted |> ignore

        let costOf (w: World) =
            (deliver w 73 "a" (rowsOf 73 0m)).Commit.Traffic.Table

        let a, b = costOf plain, costOf compacted

        Expect.equal
            (b.Reads, b.Writes, b.Lists, b.Others, b.BytesWritten)
            (a.Reads, a.Writes, a.Lists, a.Others, a.BytesWritten)
            "the same operations and bytes written"
    }

    test "a range committed into after the call reads as before until the next call, which removes its stale blocks" {
        let w = mixedHistory ()
        compact w |> ignore
        deliver w 3 "c" (rowsOf 3 9m) |> ignore

        Expect.equal
            (branchRead w.Store w.Scope 3 3 None |> List.map _.Value)
            [ scalar (salesOn 0 3 + 9m) ]
            "the restated day reads its restatement"

        let before = branchRead w.Store w.Scope 1 72 None
        let report = compact w
        Expect.equal report.Ranges 1 "only the range committed into is copied again"
        Expect.isGreaterThan report.Removed 0 "its stale blocks are removed"
        Expect.equal (branchRead w.Store w.Scope 1 72 None) before "and the read is the same"
    }

    test "a maintenance call that stops part-way leaves the table reading as it was, and the next one finishes" {
        let w = mixedHistory ()
        let before = branchRead w.Store w.Scope 1 72 None

        let stopped =
            match
                DelegateFacts.resolve
                    (tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination)
                    (Some registry)
                    [ TableId ]
            with
            | Ok delegates ->
                DelegatedFactStore.create
                    (w.Mints :> IFactStore)
                    (refusingBlocks (w.Storage :> IBlobStorage) 1)
                    delegates
                    (Some registry)
                    (fun () -> DateTime.UtcNow)
            | Error e -> failtestf "resolve: %s" e

        let report = stopped.Compact(w.Scope) |> Async.RunSynchronously
        Expect.isNonEmpty report.Skipped "the call names the range it could not copy"
        Expect.equal (branchRead w.Store w.Scope 1 72 None) before "the table reads as it was"

        let finished = compact w
        Expect.isEmpty finished.Skipped "the next call copies the rest"
        Expect.equal (branchRead w.Store w.Scope 1 72 None) before "and the table reads as it was"
    }

    test "an AsOf read after the call reads the history as it was, from the commits" {
        let w = mixedHistory ()

        let asOf =
            (awaited "the state" (DelegateTableStore(w.Storage).Committed(w.Scope.ScopeId, TableId)))
            |> Option.get
            |> fun c -> c.Run.Watermark.CommittedAt.AddSeconds -10.0

        let before = branchRead w.Store w.Scope 1 72 (Some asOf)
        compact w |> ignore
        Expect.equal (branchRead w.Store w.Scope 1 72 (Some asOf)) before "the same exact history"
    }

    test "a table forge 0.49.0 wrote at main 31848cd11 reads as that release read it, before and after the call" {
        let w = worldOf FactTableHistoryMode.AppendByRun true
        let blobs, expected = mainFixture.Force()

        for name, content in blobs do
            (w.Storage :> IBlobStorage).Upload(w.Scope.ScopeId, name, Encoding.UTF8.GetBytes content)
            |> Async.RunSynchronously
            |> Result.mapError (failtestf "upload %s: %s" name)
            |> ignore

        let read () =
            branchRead w.Store w.Scope 1 100 None |> List.map fixtureLine

        Expect.equal (read ()) expected "read with no migration as that release read it"

        let report = compact w
        Expect.isEmpty report.Skipped "the call copies it"
        Expect.equal report.Ranges 2 "both its ranges"
        Expect.equal (read ()) expected "and it reads the same from its blocks"

        for name in
            (w.Storage :> IBlobStorage).List(w.Scope.ScopeId, DelegateRoot + "chunks/")
            |> Async.RunSynchronously do
            (w.Storage :> IBlobStorage).Delete(w.Scope.ScopeId, name)
            |> Async.RunSynchronously
            |> ignore

        Expect.equal (read ()) expected "from its blocks alone"
    }

    test "a table the release before the period index wrote is not walked by the call, and reads as it is" {
        let w = worldOf FactTableHistoryMode.Replace true
        let scope = w.Scope.ScopeId
        let blobs = w.Storage :> IBlobStorage
        let tables = DelegateTableStore(blobs)

        for n in 1..3 do
            deliver w n "a" (rowsOf n 0m) |> ignore

        let before = branchRead w.Store w.Scope 1 3 None
        let _, _, periods = indexedOf tables scope
        let current = awaited "the commit" (tables.Committed(scope, TableId)) |> Option.get

        awaited
            "the earlier head"
            (FactTableBlobIo.put blobs scope (tables.PeriodHeadName TableId) { Current = current; Periods = periods })

        for name in blobs.List(scope, tables.IndexPrefix TableId) |> Async.RunSynchronously do
            blobs.Delete(scope, name) |> Async.RunSynchronously |> ignore

        let report = compact w
        Expect.equal (report.Tables, report.Written) (0, 0) "no period index, nothing walked"
        Expect.equal (branchRead w.Store w.Scope 1 3 None) before "read as it is"
    }
]

// ─── The row read: the browse's series and slice reads as rows ───────

/// The table with its visits column restricted: a column the platform's gate
/// withholds at the browse.
let private guarded (history: FactTableHistoryMode) : FactTableDefinition = {
    table history with
        Columns = [
            FactTableDefinition.column Sales FactTableValueShape.Scalar
            {
                FactTableDefinition.column Visits FactTableValueShape.Scalar with
                    Disclosure = Some(FactTableDisclosure.Restricted "board-only")
            }
        ]
}

/// Day `n`'s rows with the second shop's visits absent, and on day 70 no
/// row for the last shop: a cell that holds no value, and a cell the table
/// does not hold.
let private gappedRowsOf (n: int) (restatement: decimal) : FactTableRow list =
    rowsOf n restatement
    |> List.mapi (fun i row ->
        if i = 1 then
            {
                row with
                    Values = Map.add Visits (Absent "not counted") row.Values
            }
        else
            row)
    |> List.filter (fun row -> not (n = 70 && row.Subject = List.last shops))

/// A history of the guarded table over two ranges of the period index: days
/// carried over, a restated day, a gap in a column and an imported run.
let private guardedHistory () =
    let w = worldOver guarded id FactTableHistoryMode.AppendByRun true

    for n in [ 1; 2; 3; 70; 71 ] do
        deliver w n "a" (gappedRowsOf n 0m) |> ignore

    deliver w 2 "b" (gappedRowsOf 2 3m) |> ignore
    deliverImported w 72
    w

let private rowClock () =
    DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc)

/// The shop-daily table's delegates, as a composition resolves them.
let private shopDelegates (tables: IFactTableRegistry) =
    match DelegateFacts.resolve tables (Some registry) [ TableId ] with
    | Ok delegates -> delegates
    | Error e -> failtestf "resolve: %s" e

/// A fresh decorator over the world's tables and fact tier: nothing it reads
/// is cached, so what it reads is counted.
let private freshOver (w: World) : DelegatedFactStore =
    DelegatedFactStore.create w.Mints w.Storage (shopDelegates w.Tables) (Some registry) rowClock

let private seriesRowsOf (store: obj) : IFactSeriesRowRead =
    match store with
    | :? IFactSeriesRowRead as rows -> rows
    | _ -> failtest "the delegated store does not offer the series row read"

let private sliceRowsOf (store: obj) : IFactSliceRowRead =
    match store with
    | :? IFactSliceRowRead as rows -> rows
    | _ -> failtest "the delegated store does not offer the slice row read"

/// A store decorator offering both row reads, forwarding each to `inner`
/// when `inner` offers it, and counting every read it is asked.
type private SeamSpy(inner: IFactStore) =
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

/// `inner` with only its fact reads: a store that offers no row read.
let private factsOnly (inner: IFactStore) : IFactStore =
    { new IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, query) = inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)
    }

/// The blob store with a metric surface at every size: a store whose row
/// reads answer.
let private surfaced () : IFactStore =
    BlobFactStore.createWithSurface
        (InMemoryBlobStorage())
        (InMemoryEventStore.InMemoryEventStore())
        None
        (fun () -> DateTime.UtcNow)
        FactSurfaceOptions.always

/// The delegated decorator over `inner`, its delegates the shop-daily table's.
let private delegatedOver (inner: IFactStore) : DelegatedFactStore =
    DelegatedFactStore.create
        inner
        (InMemoryBlobStorage())
        (shopDelegates (tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination))
        (Some registry)
        (fun () -> DateTime.UtcNow)

let private freshScope () =
    TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))

/// The browse's head query of the guarded table: a branch, the table's
/// lineage, a window of days. `query.Metric` is set per metric.
let private headQueryOf (prefix: string list) (from: int) (until: int) : FactQuery = {
    FactQuery.all with
        SubjectBranch =
            Some {
                Hierarchy = "sites"
                PathPrefix = if List.isEmpty prefix then None else Some prefix
                Level = None
            }
        Method = Some(FactBrowseHandler.tableMethod (guarded FactTableHistoryMode.AppendByRun))
        PeriodOverlaps = Some(period (dayStart from) (dayStart (until + 1)) None)
}

/// `store`'s `Query` for `metric` under `query`, as rows.
let private queriedRows (store: IFactStore) (scope: ResolvedScope) (query: FactQuery) (metric: string) =
    store.Query(
        scope,
        {
            query with
                Metric = Some(MetricRef metric)
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously
    |> List.map FactSurfaceRow.ofFact

/// The browse over `store`, judged by the platform's gate.
let private browseOver (w: World) (store: IFactStore) =
    let gate = FactDisclosureGate(store, InMemoryEventStore.InMemoryEventStore())

    FactBrowseHandler.api
        {
            Tables = w.Tables
            Writer = Some w.Writer
            Store = store
            Gate = gate :> IHeldFactDisclosureGate
            Registry = Some registry
            Clock = rowClock
            Views = None
        }
        w.Scope
        "reader"

let private sliceOf (api: IFactBrowseApi) (prefix: string list) (from: int) (until: int) =
    match
        api.QuerySlice {
            TableId = TableId
            PeriodFrom = dayStart from
            PeriodTo = dayStart (until + 1)
            SubjectPrefix = prefix
            Metrics = []
        }
        |> Async.RunSynchronously
    with
    | Ok slice -> slice
    | Error e -> failtestf "slice: %s" e

/// The north region's `metric` over `[from, until)`, at `grain`.
let private seriesOf (api: IFactBrowseApi) (metric: string) (grain: string option) (from: DateTime) (until: DateTime) =
    match
        api.QuerySeries {
            TableId = TableId
            Metric = metric
            SubjectPrefix = [ "north" ]
            SubjectLevel = None
            PeriodFrom = from
            PeriodTo = until
            MaxPoints = FactBrowseApi.MaxSeriesPoints
            View = None
            Grain = grain
        }
        |> Async.RunSynchronously
    with
    | Ok series -> series
    | Error e -> failtestf "series of %s: %s" metric e

let private rowReadTests = [
    // The packs every row read binds, over a store whose metrics the
    // decorator does not delegate: each is answered by the inner store's own
    // row read, forwarded.
    Contracts.IFactSeriesRowReadContract.tests "DelegatedFactStore over the blob store's surface" (fun () ->
        let store = delegatedOver (surfaced ())

        ({
            Store = store
            Rows = seriesRowsOf store
            Scope = freshScope ()
        }
        : Contracts.IFactSeriesRowReadContract.SeriesRowHarness))

    Contracts.IFactSliceRowReadContract.tests "DelegatedFactStore over the blob store's surface" (fun () ->
        let store = delegatedOver (surfaced ())

        ({
            Store = store
            Rows = sliceRowsOf store
            Scope = freshScope ()
        }
        : Contracts.IFactSliceRowReadContract.SliceRowHarness))

    test
        "the decorator offers the inner store's row reads, forwards a read it does not delegate, and declines over a store that offers none" {
        let spy = SeamSpy(surfaced ())
        let store = delegatedOver spy
        let scope = freshScope ()
        let revenue = MetricRef "revenue"

        let draft (sku: string) (m: int) : FactDraft = {
            Subject = {
                Hierarchy = "products"
                Path = [ "acme"; sku ]
            }
            Metric = revenue
            Value = scalar (decimal m)
            Period =
                period
                    (DateTime(2026, m, 1, 0, 0, 0, DateTimeKind.Utc))
                    (DateTime(2026, m + 1, 1, 0, 0, 0, DateTimeKind.Utc))
                    None
            Method = Computed("rollup", "1", "p0")
            Evidence = {
                ResultRef = None
                InputHashes = [ sprintf "input-%s-%d" sku m ]
                TriggerRef = None
            }
            Confidence = None
            Disclosure = Surfaceable
        }

        for sku in [ "a1"; "a2" ] do
            for m in 1..3 do
                (store :> IFactStore).Assert(scope, draft sku m)
                |> TestScope.ok
                |> Async.RunSynchronously
                |> ignore

        let query = {
            FactQuery.all with
                Metric = Some revenue
                Method = Some(Computed("rollup", "1", "p0"))
        }

        let expected =
            (store :> IFactStore).Query(scope, query)
            |> TestScope.ok
            |> Async.RunSynchronously
            |> List.map FactSurfaceRow.ofFact

        let _, seriesBefore, slicesBefore = spy.Counts

        Expect.equal
            ((seriesRowsOf store).QuerySeriesRows(scope, query) |> Async.RunSynchronously)
            (Some expected)
            "the series row read is the inner store's, Query's facts as rows"

        Expect.equal
            ((sliceRowsOf store).QuerySliceRows(scope, query, [ revenue; MetricRef "units" ])
             |> Async.RunSynchronously)
            (Some [ revenue, expected; MetricRef "units", [] ])
            "the slice row read is the inner store's"

        let _, series, slices = spy.Counts

        Expect.equal
            (series - seriesBefore, slices - slicesBefore)
            (1, 1)
            "each read reached the inner store once, in its own form"

        let bare = delegatedOver (factsOnly (surfaced ()))

        Expect.isNone
            ((seriesRowsOf bare).QuerySeriesRows(scope, query) |> Async.RunSynchronously)
            "a store with no row read: declined"

        Expect.isNone
            ((sliceRowsOf bare).QuerySliceRows(scope, query, [ revenue ])
             |> Async.RunSynchronously)
            "a store with no row read: the slice declined"
    }

    test
        "a delegated table's rows are Query's facts, cell for cell, for one metric and for several, and nothing is asserted" {
        let w = guardedHistory ()
        let asserts, _ = w.Mints.Counts
        let held = factsHeld w

        for prefix in [ []; [ "north" ]; watched ] do
            for from, until in [ 1, 72; 2, 3; 70, 72 ] do
                let query = headQueryOf prefix from until
                let what = sprintf "prefix %A, days %d to %d" prefix from until

                let expected =
                    [ Sales; Visits ]
                    |> List.map (fun m -> MetricRef m, queriedRows w.Store w.Scope query m)

                Expect.isNonEmpty (snd expected.Head) (sprintf "%s: the table holds sales" what)

                Expect.equal
                    ((sliceRowsOf w.Store).QuerySliceRows(w.Scope, query, [ MetricRef Sales; MetricRef Visits ])
                     |> Async.RunSynchronously)
                    (Some expected)
                    (sprintf "%s: the slice row read" what)

                for metric, rows in expected do
                    Expect.equal
                        ((seriesRowsOf w.Store).QuerySeriesRows(w.Scope, { query with Metric = Some metric })
                         |> Async.RunSynchronously)
                        (Some rows)
                        (sprintf "%s: the series row read of %s" what metric.Value)

        let all = headQueryOf [] 1 72
        let sales = queriedRows w.Store w.Scope all Sales
        let visits = queriedRows w.Store w.Scope all Visits

        Expect.isTrue (visits |> List.exists (fun r -> r.Value = Absent "not counted")) "an absent visits cell is a row"

        Expect.isFalse
            (sales
             |> List.exists (fun r -> r.Member.Subject.Path = List.last shops && r.Member.PeriodFrom = dayStart 70))
            "a shop with no row on a day has no cell"

        Expect.contains
            (visits |> List.map _.Disclosure)
            (Disclosure.toString (Restricted "board-only"))
            "the visits cells carry their column's classification"

        Expect.isTrue
            (sales |> List.exists (fun r -> r.Value = scalar (salesOn 0 2 + 3m)))
            "the restated day reads its restatement"

        Expect.isTrue
            (sales
             |> List.exists (fun r -> r.Member.MethodIdentity = Fact.methodIdentity (Imported "cert:north")))
            "the imported day is in its certificate's lineage"

        Expect.equal (fst w.Mints.Counts) asserts "nothing was asserted into the inner store"
        Expect.equal (factsHeld w) held "the fact tier holds what it held"
    }

    test "the browse reads a delegated table as rows, and its slices, series and withheld cells are the fact read's" {
        let w = guardedHistory ()
        let spy = SeamSpy(w.Store)
        let rows = browseOver w spy
        let facts = browseOver w (factsOnly w.Store)

        for prefix in [ []; [ "north" ]; watched ] do
            let slice = sliceOf rows prefix 1 72
            Expect.equal slice (sliceOf facts prefix 1 72) (sprintf "prefix %A: the slice, cell for cell" prefix)

            if List.isEmpty prefix then
                Expect.isGreaterThan slice.WithheldCount 0 "the restricted column is withheld"

        for metric in [ Sales; Visits ] do
            Expect.equal
                (seriesOf rows metric None (dayStart 1) (dayStart 73))
                (seriesOf facts metric None (dayStart 1) (dayStart 73))
                (sprintf "the %s series" metric)

        // Whole ISO weeks around the history, summed after the gate.
        let monday (y: int) (m: int) (d: int) =
            DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc)

        Expect.equal
            (seriesOf rows Sales (Some FactPeriodGrain.IsoWeek) (monday 2025 12 29) (monday 2026 3 16))
            (seriesOf facts Sales (Some FactPeriodGrain.IsoWeek) (monday 2025 12 29) (monday 2026 3 16))
            "the sales series by week"

        let queries, _, slices = spy.Counts
        Expect.equal queries 0 "no fact was read: every head was a row"
        Expect.isGreaterThan slices 0 "the slices were read in the slice form"
    }

    test "a slice of several delegated metrics reads the table once, as a read of one metric does" {
        let w = guardedHistory ()
        compact w |> ignore
        let asserts, _ = w.Mints.Counts

        let tableReads (read: DelegatedFactStore -> unit) =
            let mark = w.Storage.Now
            read (freshOver w)
            (Split.Since(w.Storage.Now, mark)).Table.Reads

        for prefix in [ watched; [] ] do
            let query = headQueryOf prefix 1 72
            let what = sprintf "prefix %A" prefix

            let one =
                tableReads (fun store ->
                    (seriesRowsOf store)
                        .QuerySeriesRows(
                            w.Scope,
                            {
                                query with
                                    Metric = Some(MetricRef Sales)
                            }
                        )
                    |> Async.RunSynchronously
                    |> ignore)

            let both =
                tableReads (fun store ->
                    (sliceRowsOf store).QuerySliceRows(w.Scope, query, [ MetricRef Sales; MetricRef Visits ])
                    |> Async.RunSynchronously
                    |> ignore)

            let perMetric =
                tableReads (fun store ->
                    for metric in [ Sales; Visits ] do
                        queriedRows store w.Scope query metric |> ignore)

            Expect.isGreaterThan one 0 (sprintf "%s: the read reads the table" what)
            Expect.equal both one (sprintf "%s: two metrics read what one does" what)
            Expect.isGreaterThan perMetric one (sprintf "%s: a fact read a metric reads more" what)

        Expect.equal (fst w.Mints.Counts) asserts "nothing was asserted into the inner store"
    }
]

/// A store offering the bucketed read, answering every call with `answer`
/// and counting the calls.
type private BucketSpy(inner: IFactStore, answer: (MetricRef * FactBucketRow list) list option) =
    let mutable calls = 0

    /// The bucketed reads asked.
    member _.Calls = calls

    interface IFactBucketRowRead with
        member _.QueryBucketRows(_, _, _, _) =
            calls <- calls + 1
            async.Return answer

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, query) = inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

/// `store` offering its row reads and a bucketed read that declines every
/// call.
let private decliningBuckets (store: IFactStore) : IFactStore =
    { new IFactStore with
        member _.Assert(scope, draft) = store.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = store.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = store.Get(scope, factId)
        member _.Query(scope, query) = store.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            store.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            store.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = store.QueryPopulation(scope, query)
      interface IFactSliceRowRead with
          member _.QuerySeriesRows(scope, query) =
              (store :?> IFactSeriesRowRead).QuerySeriesRows(scope, query)

          member _.QuerySliceRows(scope, query, metrics) =
              (store :?> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)
      interface IFactBucketRowRead with
          member _.QueryBucketRows(_, _, _, _) = async.Return None
    }

let private bucketsOf (store: obj) : IFactBucketRowRead =
    match store with
    | :? IFactBucketRowRead as buckets -> buckets
    | _ -> failtest "the delegated store does not offer the bucketed read"

let private weeklyGrouping = {
    FactBucketGrouping.none with
        Grain = FactPeriodGrain.IsoWeek
}

let private bucketReadTests = [
    test "a bucketed read of a delegated table asserts nothing, writes nothing, and sums the row read's heads" {
        let w = guardedHistory ()
        compact w |> ignore
        let asserts, _ = w.Mints.Counts
        let held = factsHeld w
        let mark = w.Storage.Now
        let query = headQueryOf [] 1 72

        let answer =
            (bucketsOf w.Store).QueryBucketRows(w.Scope, query, [ MetricRef Sales ], weeklyGrouping)
            |> Async.RunSynchronously

        let traffic = Split.Since(w.Storage.Now, mark)

        let buckets =
            match answer with
            | Some [ _, buckets ] -> buckets
            | other -> failtestf "the weekly read of sales is answered: %A" other

        let heads = queriedRows w.Store w.Scope query Sales

        Expect.equal
            (buckets |> List.collect _.Contributors |> List.map _.FactId |> List.sort)
            (heads |> List.map _.Member.FactId |> List.sort)
            "every head of the row read is a contributor of one bucket"

        Expect.equal
            (buckets |> List.sumBy (fun b -> Option.defaultValue 0m b.Sum))
            (heads |> List.sumBy (fun r -> Option.defaultValue 0m r.Member.Magnitude))
            "and the buckets sum what the heads hold"

        Expect.contains
            (buckets |> List.collect _.Contributors |> List.map _.Disclosure)
            (Disclosure.toString Internal)
            "the imported day's classification travels with its contributor"

        Expect.equal (fst w.Mints.Counts) asserts "nothing was asserted into the inner store"
        Expect.equal (factsHeld w) held "the fact tier holds what it held"
        Expect.equal (traffic.Table.Writes + traffic.Tier.Writes) 0 "and nothing was written"
    }

    test
        "the decorator forwards a bucketed read it does not delegate to the inner store, and declines over a store that offers none" {
        let canned = Some [ MetricRef "revenue", [] ]
        let spy = BucketSpy(surfaced (), canned)
        let store = delegatedOver spy
        let scope = freshScope ()

        let query = {
            FactQuery.all with
                SubjectBranch =
                    Some {
                        Hierarchy = "products"
                        PathPrefix = None
                        Level = None
                    }
                Method = Some(Computed("rollup", "1", "p0"))
        }

        Expect.equal
            ((bucketsOf store).QueryBucketRows(scope, query, [ MetricRef "revenue" ], FactBucketGrouping.none)
             |> Async.RunSynchronously)
            canned
            "the inner store's buckets"

        Expect.equal spy.Calls 1 "asked of the inner store once"

        Expect.isNone
            ((bucketsOf (delegatedOver (surfaced ())))
                .QueryBucketRows(scope, query, [ MetricRef "revenue" ], FactBucketGrouping.none)
             |> Async.RunSynchronously)
            "an inner store with no bucketed read: declined"
    }

    test
        "a read the decorator declines is answered by the engine path, and what the engine path refuses is refused the same" {
        let w = guardedHistory ()
        let engine = browseOver w (SeamSpy(w.Store))
        let bucketed = browseOver w w.Store
        let declined = browseOver w (decliningBuckets w.Store)

        // Whole ISO weeks around the history.
        let from = DateTime(2025, 12, 29, 0, 0, 0, DateTimeKind.Utc)
        let until = DateTime(2026, 3, 16, 0, 0, 0, DateTimeKind.Utc)
        let weekly = seriesOf engine Sales (Some FactPeriodGrain.IsoWeek) from until
        Expect.isNonEmpty weekly.Points "the engine path serves the weekly sales"

        Expect.isSome
            ((bucketsOf w.Store)
                .QueryBucketRows(
                    w.Scope,
                    {
                        headQueryOf [ "north" ] 1 72 with
                            PeriodOverlaps = Some(period from until None)
                    },
                    [ MetricRef Sales ],
                    weeklyGrouping
                )
             |> Async.RunSynchronously)
            "the decorator sums the weekly sales itself"

        Expect.equal
            (seriesOf bucketed Sales (Some FactPeriodGrain.IsoWeek) from until)
            weekly
            "the bucketed path serves the same"

        Expect.equal
            (seriesOf declined Sales (Some FactPeriodGrain.IsoWeek) from until)
            weekly
            "a store that declines is answered by the engine path"

        Expect.isNone
            ((bucketsOf w.Store).QueryBucketRows(w.Scope, headQueryOf [] 1 72, [ MetricRef Visits ], weeklyGrouping)
             |> Async.RunSynchronously)
            "a metric not declared additive is declined"

        let visits (api: IFactBrowseApi) =
            api.QuerySeries {
                TableId = TableId
                Metric = Visits
                SubjectPrefix = [ "north" ]
                SubjectLevel = None
                PeriodFrom = from
                PeriodTo = until
                MaxPoints = FactBrowseApi.MaxSeriesPoints
                View = None
                Grain = Some FactPeriodGrain.IsoWeek
            }
            |> Async.RunSynchronously

        Expect.isError (visits engine) "the engine path refuses to sum a metric not declared additive"
        Expect.equal (visits bucketed) (visits engine) "and the bucketed path refuses it the same"
    }

    // The bucketed read's pack, over the guarded table's history: the
    // decorator's own sums of a delegated table.
    Contracts.IFactBucketRowReadContract.tests "DelegatedFactStore over a delegated table" (fun () ->
        let w = guardedHistory ()

        ({
            Rows = sliceRowsOf w.Store
            Buckets = bucketsOf w.Store
            Scope = w.Scope
            Query = headQueryOf [] 1 72
            Additive = [ MetricRef Sales ]
            NotAdditive = [ MetricRef Visits ]
            Grain = FactPeriodGrain.IsoWeek
            SubjectDepth = 1
        }
        : Contracts.IFactBucketRowReadContract.BucketRowHarness))
]

/// The row read packs over the PostgreSQL store under the decorator: the
/// store's own row reads, forwarded. One Pending case without
/// `TOOLUP_TEST_POSTGRES`, never Failed.
let private liveRowReadTests =
    let name = "the row read over the PostgreSQL store (live)"

    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" -> testList name [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
    | conn ->
        let dataSource = NpgsqlDataSource.Create conn

        let options = {
            PostgresFactStoreOptions.defaults with
                Table = "toolup_facts_delegated_rows"
        }

        let postgres () : IFactStore =
            PostgresFactStore.createWithDataSource
                dataSource
                options
                (InMemoryEventStore.InMemoryEventStore())
                None
                (fun () -> DateTime.UtcNow)
            :> IFactStore

        testList name [
            Contracts.IFactSeriesRowReadContract.tests "DelegatedFactStore over PostgresFactStore" (fun () ->
                let store = delegatedOver (postgres ())

                ({
                    Store = store
                    Rows = seriesRowsOf store
                    Scope = freshScope ()
                }
                : Contracts.IFactSeriesRowReadContract.SeriesRowHarness))

            Contracts.IFactSliceRowReadContract.tests "DelegatedFactStore over PostgresFactStore" (fun () ->
                let store = delegatedOver (postgres ())

                ({
                    Store = store
                    Rows = sliceRowsOf store
                    Scope = freshScope ()
                }
                : Contracts.IFactSliceRowReadContract.SliceRowHarness))
        ]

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
let private measuredStart = DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)

/// The measured table's length: 156 ISO weeks, three years of days.
[<Literal>]
let private MeasuredWeeks = 156

let private measuredDay (i: int) : TemporalExtent =
    let from = measuredStart.AddDays(float i)
    period from (from.AddDays 1.0) (Some(from.ToString "yyyy-MM-dd"))

/// Shop `s` of the measured table, ten shops to a region.
let private measuredShop (s: int) = [ sprintf "r%02d" (s / 10); sprintf "r%02d-s%03d" (s / 10) s ]

/// The median elapsed milliseconds and allocated megabytes of `runs` timed
/// calls of `read`, after `warm` untimed ones.
let private medianOf (warm: int) (runs: int) (read: unit -> unit) : float * float =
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

let private weeklyMeasured (conn: string option) (shops: int) =
    testList "a weekly read of a delegated table of three years of days (measured)" [
        testCaseAsync "a weekly series of one metric, by one shop, one region and the whole table (recorded)"
        <| async {
            let clock () =
                DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc)

            let storage = CountingStorage(InMemoryBlobStorage())
            let blobs = storage :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let inner =
                match conn with
                | Some conn ->
                    PostgresFactStore.createWithDataSource
                        (NpgsqlDataSource.Create conn)
                        {
                            PostgresFactStoreOptions.defaults with
                                Table = "toolup_facts_delegated_rows"
                        }
                        events
                        (Some registry)
                        clock
                    :> IFactStore
                | None -> BlobFactStore.createWithRegistryAndClock blobs events (Some registry) clock

            let tables = tablesFor FactTableHistoryMode.Replace DelegateFact.Destination
            let delegates = shopDelegates tables

            let decorate () =
                DelegatedFactStore.create inner blobs delegates (Some registry) clock

            let store = decorate ()

            let writer =
                DelegatedFactStore.writer
                    None
                    blobs
                    events
                    tables
                    (Some registry)
                    delegates
                    (fun () -> Some(store :> IFactStore))
                    clock

            let scope = freshScope ()
            let days = 7 * MeasuredWeeks
            let writing = Diagnostics.Stopwatch.StartNew()

            let written label (r: Async<Result<'T, FactTableWriteError>>) = async {
                match! r with
                | Ok v -> return v
                | Error e -> return failtestf "%s: %s" label (FactTableWriteError.describe e)
            }

            let! run = written "open" (writer.OpenRun(scope, TableId))

            for batch in
                List.chunkBySize 20_000 [
                    for s in 0 .. shops - 1 do
                        for i in 0 .. days - 1 ->
                            {
                                Subject = measuredShop s
                                Period = measuredDay i
                                Values =
                                    Map.ofList [
                                        Sales, scalar (decimal (100 + s + i % 7) + 0.25m)
                                        Visits, scalar (decimal (20 + i % 5))
                                    ]
                            }
                ] do
                let! _ = written "write" (writer.WriteRows(scope, run.RunId, batch))
                ()

            let! _ = written "commit" (writer.Commit(scope, run.RunId))
            let! report = store.Compact scope
            Expect.isEmpty report.Skipped "the maintenance call kept every range in blocks"

            printfn
                "Delegated weekly read measurement (over the %s store): wrote %d rows of %d shops over %d days in %.1f s"
                (if conn.IsSome then "PostgreSQL" else "blob")
                (shops * days)
                shops
                days
                writing.Elapsed.TotalSeconds

            let depsOver (over: IFactStore) : FactBrowseHandler.FactBrowseDeps = {
                Tables = tables
                Writer = Some writer
                Store = over
                Gate = FactDisclosureGate(over, events) :> IHeldFactDisclosureGate
                Registry = Some registry
                Clock = clock
                Views = None
            }

            let until = measuredStart.AddDays(float days)

            let weekly (prefix: string list) : FactSeriesQuery = {
                TableId = TableId
                Metric = Sales
                SubjectPrefix = prefix
                SubjectLevel = None
                PeriodFrom = measuredStart
                PeriodTo = until
                MaxPoints = FactBrowseApi.MaxSeriesPoints
                View = None
                Grain = Some FactPeriodGrain.IsoWeek
            }

            let wholeTable: FactViewTableRead = {
                Slice = {
                    TableId = TableId
                    PeriodFrom = measuredStart
                    PeriodTo = until
                    SubjectPrefix = []
                    Metrics = [ Sales ]
                }
                Ranked = []
                Grain = FactPeriodGrain.IsoWeek
                RowsOnly = false
            }

            // The head query the browse asks the store, as rows and as buckets.
            let headQuery (prefix: string list) : FactQuery = {
                FactQuery.all with
                    SubjectBranch =
                        Some {
                            Hierarchy = "sites"
                            PathPrefix = if List.isEmpty prefix then None else Some prefix
                            Level = None
                        }
                    Method = Some(FactBrowseHandler.tableMethod (table FactTableHistoryMode.Replace))
                    PeriodOverlaps = Some(period measuredStart until None)
            }

            let sales = [ MetricRef Sales ]


            for name, prefix, read in
                [
                    "one shop", measuredShop 0, Choice1Of2(weekly (measuredShop 0))
                    "one region", [ "r00" ], Choice1Of2(weekly [ "r00" ])
                    "the whole table", [], Choice2Of2 wholeTable
                ] do
                // What a cold decorator reads and returns for the read: the
                // table's blobs, the heads of the row read and the buckets of
                // the bucketed read, where it offers one.
                let cold = decorate ()
                let mark = storage.Now

                let! heads = (cold :> IFactSliceRowRead).QuerySliceRows(scope, headQuery prefix, sales)
                let headReads = (Split.Since(storage.Now, mark)).Table.Reads

                let heads =
                    heads |> Option.map (List.sumBy (snd >> List.length)) |> Option.defaultValue -1

                let! buckets = async {
                    match box (decorate ()) with
                    | :? IFactBucketRowRead as bucketed ->
                        let mark = storage.Now
                        let! answer = bucketed.QueryBucketRows(scope, headQuery prefix, sales, weeklyGrouping)

                        return
                            answer
                            |> Option.map (fun groups ->
                                let rows = groups |> List.collect snd

                                sprintf
                                    "%d buckets (%d contributors) after %d table reads"
                                    rows.Length
                                    (rows |> List.sumBy _.Contributors.Length)
                                    (Split.Since(storage.Now, mark)).Table.Reads)
                            |> Option.defaultValue "declined"
                    | _ -> return "not offered"
                }

                // The store's own reads, timed without the browse: where the
                // read's time goes before the gate and the browse see it.
                let alone (what: string) (read: unit -> Async<'T>) =
                    let ms, mb = medianOf 2 5 (fun () -> read () |> Async.RunSynchronously |> ignore)

                    printfn
                        "Delegated weekly read measurement, %s, %s alone: a median %.1f ms and %.1f MB allocated"
                        name
                        what
                        ms
                        mb

                alone "the row read" (fun () ->
                    (store :> IFactSliceRowRead).QuerySliceRows(scope, headQuery prefix, sales))

                match box store with
                | :? IFactBucketRowRead as bucketed ->
                    alone "the bucketed read" (fun () ->
                        bucketed.QueryBucketRows(scope, headQuery prefix, sales, weeklyGrouping))
                | _ -> ()

                for path, over in
                    [
                        "engine path", SeamSpy(store :> IFactStore) :> IFactStore
                        "bucketed path", store :> IFactStore
                    ] do
                    let deps = depsOver over

                    let readOnce () =
                        match read with
                        | Choice1Of2 request ->
                            match
                                FactBrowseHandler.querySeries deps scope "reader" request
                                |> Async.RunSynchronously
                            with
                            | Ok s -> s.Points.Length
                            | Error e -> failtestf "%s series: %s" name e
                        | Choice2Of2 request ->
                            match
                                (FactBrowseHandler.viewInputs deps scope "reader").Read request
                                |> Async.RunSynchronously
                            with
                            | Ok s -> s.CellCount
                            | Error e -> failtestf "%s view read: %s" name e

                    let points = readOnce ()
                    let ms, mb = medianOf 2 5 (readOnce >> ignore)

                    printfn
                        "Delegated weekly read measurement, %s, %s: %d points; the row read returns %d heads after %d table reads; the bucketed read: %s; a median %.1f ms and %.1f MB allocated"
                        name
                        path
                        points
                        heads
                        headReads
                        buckets
                        ms
                        mb
        }
    ]

let private weeklyMeasureTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_FACT_DELEGATE_SHOPS" with
    | null
    | "" ->
        testList "a weekly read of a delegated table of three years of days (measured)" [
            ptestCase "skipped — TOOLUP_TEST_FACT_DELEGATE_SHOPS not set" <| fun _ -> ()
        ]
    | shops ->
        weeklyMeasured
            (Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES"
             |> Option.ofObj
             |> Option.filter ((<>) ""))
            (int shops)

// ─── The decoded-block cache ─────────────────────────────────────────

/// An `IBlobStorage` decorator keeping the bytes of every block a read
/// downloads, and counting the downloads: a block downloaded is a block
/// decoded, since the store decodes only what it did not hold.
type private BlockDownloads(inner: IBlobStorage) =
    let downloads = ref 0
    let held = ConcurrentDictionary<string, byte[]>()

    member _.Count = downloads.Value

    /// The bytes of each distinct block downloaded so far.
    member _.Held = held.Values |> List.ofSeq

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            let! result = inner.Download(container, blobName)

            match result with
            | Ok bytes when blobName.StartsWith(BlocksRoot, StringComparison.Ordinal) ->
                Threading.Interlocked.Increment downloads |> ignore
                held[blobName] <- bytes
            | _ -> ()

            return result
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

/// A replace-mode table of `days` daily rows for `shops` shops, written in
/// one run and kept in blocks, read through one decorator.
type private BlockHistory = {
    Store: DelegatedFactStore
    Blocks: BlockDownloads
    Scope: ResolvedScope
    Until: DateTime
}

let private blockHistory (days: int) (shops: int) (label: int -> int -> string) : BlockHistory =
    let clock () =
        DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    let blocks = BlockDownloads(InMemoryBlobStorage())
    let blobs = blocks :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let inner =
        BlobFactStore.createWithRegistryAndClock blobs events (Some registry) clock

    let tables = tablesFor FactTableHistoryMode.Replace DelegateFact.Destination
    let delegates = shopDelegates tables
    let store = DelegatedFactStore.create inner blobs delegates (Some registry) clock

    let writer =
        DelegatedFactStore.writer
            None
            blobs
            events
            tables
            (Some registry)
            delegates
            (fun () -> Some(store :> IFactStore))
            clock

    let ok label (r: Async<Result<'T, FactTableWriteError>>) =
        match Async.RunSynchronously r with
        | Ok v -> v
        | Error e -> failtestf "%s: %s" label (FactTableWriteError.describe e)

    let scope = freshScope ()
    let run = ok "open" (writer.OpenRun(scope, TableId))

    for batch in
        List.chunkBySize 20_000 [
            for s in 0 .. shops - 1 do
                for i in 0 .. days - 1 ->
                    let from = measuredStart.AddDays(float i)

                    {
                        Subject = measuredShop s
                        Period = period from (from.AddDays 1.0) (Some(label s i))
                        Values =
                            Map.ofList [
                                Sales, scalar (decimal (100 + s + i % 7) + 0.25m)
                                Visits, scalar (decimal (20 + i % 5))
                            ]
                    }
        ] do
        ok "write" (writer.WriteRows(scope, run.RunId, batch)) |> ignore

    ok "commit" (writer.Commit(scope, run.RunId)) |> ignore
    let report = store.Compact scope |> Async.RunSynchronously
    Expect.isEmpty report.Skipped "the maintenance call kept every range in blocks"

    {
        Store = store
        Blocks = blocks
        Scope = scope
        Until = measuredStart.AddDays(float days)
    }

/// The day's date: few distinct texts, one per day.
let private dayLabel (_: int) (i: int) =
    measuredStart.AddDays(float i).ToString "yyyy-MM-dd"

/// A long text of its own on every row: many distinct texts.
let private rowLabel (s: int) (i: int) =
    sprintf "%s delivered by shop %03d, row %06d of the history" (dayLabel s i) s i

/// One shop's sales over the whole history, as the row read answers it.
let private wholeHistoryOf (h: BlockHistory) : int =
    let query = {
        FactQuery.all with
            SubjectBranch =
                Some {
                    Hierarchy = "sites"
                    PathPrefix = Some(measuredShop 0)
                    Level = None
                }
            Method = Some(FactBrowseHandler.tableMethod (table FactTableHistoryMode.Replace))
            PeriodOverlaps = Some(period measuredStart h.Until None)
    }

    match
        (h.Store :> IFactSliceRowRead).QuerySliceRows(h.Scope, query, [ MetricRef Sales ])
        |> Async.RunSynchronously
    with
    | Some [ _, rows ] -> rows.Length
    | other -> failtestf "the row read answered %A" other

/// The blocks a whole-history read of one shop decodes, cold then warm, and
/// the warm read's median milliseconds.
let private blockReadsOver (days: int) : int * int * float =
    let h = blockHistory days 8 dayLabel
    let before = h.Blocks.Count
    Expect.equal (wholeHistoryOf h) days "every day of the shop's history"
    let cold = h.Blocks.Count - before
    Expect.equal (wholeHistoryOf h) days "every day again"
    let warm = h.Blocks.Count - before - cold
    let ms, _ = medianOf 1 5 (fun () -> wholeHistoryOf h |> ignore)
    cold, warm, ms

/// The memory the blocks a whole-history read meets occupy once decoded,
/// against their stored bytes: the ratio of each block, and of them all.
let private decodedWeight (label: int -> int -> string) : int64 * int64 * float list =
    let h = blockHistory 1827 8 label
    wholeHistoryOf h |> ignore
    let blobs = h.Blocks.Held
    let stored = blobs |> List.sumBy (fun b -> int64 b.Length)

    let decode (bytes: byte[]) =
        match FactTableBlobIo.deserialize<DelegateBlock> "block" bytes with
        | Ok block -> block
        | Error e -> failtestf "decode: %A" e

    let each =
        blobs
        |> List.map (fun bytes ->
            let before = GC.GetTotalMemory true
            let block = decode bytes
            let after = GC.GetTotalMemory true
            GC.KeepAlive block
            float (after - before) / float bytes.Length)

    let before = GC.GetTotalMemory true
    let all = blobs |> List.map decode
    let after = GC.GetTotalMemory true
    GC.KeepAlive all
    stored, after - before, each

let private blockCacheTests = [
    test "a second read over five years of one shop decodes no block" {
        let cold, warm, ms = blockReadsOver 1827

        printfn
            "[DelegateDailyHistory] five years of days, one shop: the first read decodes %d blocks, the second %d (a warm median %.1f ms)"
            cold
            warm
            ms

        Expect.isGreaterThan cold 16 "the history meets more blocks than the cache held by count"
        Expect.equal warm 0 "the second read decodes no block"
    }

    test "a second read over three and a half years of one shop decodes no block" {
        let cold, warm, ms = blockReadsOver 1278

        printfn
            "[DelegateDailyHistory] three and a half years of days, one shop: the first read decodes %d blocks, the second %d (a warm median %.1f ms)"
            cold
            warm
            ms

        Expect.equal warm 0 "the second read decodes no block"
    }

    test "a decoded block's memory against its stored bytes, with few distinct texts and with many (recorded)" {
        for name, label in [ "few distinct texts", dayLabel; "many distinct texts", rowLabel ] do
            let stored, decoded, each = decodedWeight label
            let ratio = float decoded / float stored

            printfn
                "[DelegateDailyHistory] decoded blocks, %s: %d blocks, %d B stored, %d B decoded, a ratio of %.2f (each from %.2f to %.2f)"
                name
                each.Length
                stored
                decoded
                ratio
                (List.min each)
                (List.max each)

            Expect.isLessThan
                ratio
                DelegateTableStore.DecodedPerStoredByte
                (sprintf "%s: a decoded block weighs less than the cache counts it at" name)
    }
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

                // Its chunk, the subject tally, its range's part of the
                // period index and the index's root, the head, the run
                // record, the run's key and the table's standing; an
                // append-by-run table also records what the commit replaced.
                let writes, what =
                    match y.History with
                    | FactTableHistoryMode.AppendByRun -> 9, "its chunk, its commit record, "
                    | FactTableHistoryMode.Replace -> 8, "its chunk, "

                for n in [ Early; Late ] do
                    Expect.equal
                        y.At[n].Delivered.Commit.Traffic.Table.Writes
                        writes
                        (sprintf
                            "%A day %d: the commit wrote %sthe subject tally, the index's part and root, the head, the run record, the run's key and the table's standing"
                            y.History
                            n
                            what)
        }

        for mode, year in modes do
            testList mode (costTests mode year @ answerTests mode year)

        testList "writer decorators forward the run observation" forwardingTests

        testList "the orphan sweep at the end of a run" sweepTests

        testList "the period index" indexTests

        testList "blocks a series read reads after the maintenance call" blockTests

        testList "the row read" rowReadTests

        testList "the bucketed read" bucketReadTests

        liveRowReadTests

        weeklyMeasureTests

        testList "the decoded-block cache" blockCacheTests
    ]