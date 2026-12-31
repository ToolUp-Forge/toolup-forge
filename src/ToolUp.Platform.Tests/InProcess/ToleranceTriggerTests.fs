// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ToleranceTriggerTests

// The tolerance trigger, through the real writer and the real fact store:
//
//   1. A move beyond a tolerance enqueues the run once, naming the subjects that
//      moved; a move within it enqueues nothing and records no refusal.
//   2. Absolute, relative and zero-comparison tolerances mean what the profile says.
//   3. `PreviousDelivery` is the latest earlier period the table holds, `DaysBefore`
//      is exactly that many days back, and a first delivery has nothing to compare.
//   4. A recorded gap at either period is not a move and never reads as zero; a
//      figure summed to a level is the sum of the cells that state one.
//   5. The same moves are not enqueued twice, whichever facts state them.
//   6. Every refusal is logged with the run key and the table, and reaches no commit.
//   7. An undeclared table or metric refuses at compose.
//   8. The run a move enqueued is handed the move by its facts, each read as it
//      stands when the run starts: a superseded fact is named, never handed over.
//   9. A trigger reads its facts from the periods its delivery touched on, and the
//      period it compares against, so the history a table holds does not raise the
//      count; a run that replaced the whole table still reads every period. Whether
//      a change was already said reads the run's own jobs, never the scope's.

open System
open System.Collections.Concurrent
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.FSharp.Reflection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Facts.Presentation
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── Fixtures ─────────────────────────────────────────────────────────

[<Literal>]
let private Readings = "sensor.reading"

[<Literal>]
let private Humidities = "sensor.humidity"

[<Literal>]
let private Bands = "sensor.band"

[<Literal>]
let private Pressures = "sensor.pressure"

[<Literal>]
let private Temperature = "temperature"

[<Literal>]
let private Pressure = "pressure"

[<Literal>]
let private Humidity = "humidity"

[<Literal>]
let private Band = "band"

[<Literal>]
let private Change = "reading-change"

[<Literal>]
let private Sales = "site.sales"

[<Literal>]
let private Revenue = "revenue"

[<Literal>]
let private Visits = "visits"

[<Literal>]
let private Score = "score"

[<Literal>]
let private SalesChange = "sales-change"

let private metric (id: string) : MetricDefinition = {
    ToolUp.Platform.Tests.KernelFixtures.metric id id "1" "unit" "" with
        Direction = HigherIsBetter
}

let private additive (id: string) : MetricDefinition = {
    metric id with
        RollUp = Some(RollUp.Additive(DecimalText.ofDecimal 0m))
}

let private registry: IMetricRegistry =
    MetricRegistry.build
        ([
            yield! [ Temperature; Humidity; Band; Pressure; Score ] |> List.map metric
            additive Revenue
            additive Visits
         ]
         |> List.map (fun definition -> {
             MetricRegistration.Module = "sensors"
             Definition = definition
         }))
        [
            {
                SubjectRegistration.Module = "sensors"
                Definition = {
                    Id = "sensors"
                    Name = "Sensors"
                    Levels = [ "sensor" ]
                    Calendar = None
                }
            }
            {
                SubjectRegistration.Module = "sensors"
                Definition = {
                    Id = "sites"
                    Name = "Sites"
                    Levels = [ "region"; "site" ]
                    Calendar = None
                }
            }
        ]

let private table (id: string) (column: string) (shape: FactTableValueShape) : FactTableDefinition = {
    Id = id
    SchemaVersion = 1
    Hierarchy = "sensors"
    Level = "sensor"
    Columns = [ FactTableDefinition.column column shape ]
    PeriodGrain = FactTablePeriodGrain.Day
    ProducingOperation = "sensor-load"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = FactTableHistoryMode.AppendByRun
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

let private tables: IFactTableRegistry =
    FactTableRegistry.build
        ([
            table Readings Temperature FactTableValueShape.Scalar
            table Humidities Humidity FactTableValueShape.Scalar
            table Bands Band FactTableValueShape.Interval
            {
                table Pressures Pressure FactTableValueShape.Scalar with
                    HistoryMode = FactTableHistoryMode.Replace
            }
            {
                table Sales Revenue FactTableValueShape.Scalar with
                    Hierarchy = "sites"
                    Level = "site"
                    Columns =
                        [ Revenue; Visits; Score ]
                        |> List.map (fun column -> FactTableDefinition.column column FactTableValueShape.Scalar)
            }
         ]
         |> List.map (fun definition -> {
             FactTableRegistration.Module = "sensors"
             Definition = definition
         }))
        [ BindAllFactTables DefaultFactTableWriter.Destination ]

let private trigger (tolerance: Tolerance) : ToleranceTrigger = {
    RunKey = Change
    Table = Readings
    Metric = Temperature
    Figure = ToleranceFigure.Cell
    Subjects = None
    Comparison = ToleranceComparison.PreviousDelivery
    Tolerance = tolerance
}

/// A trigger over the sales table's revenue, read as `figure`.
let private salesTrigger (figure: ToleranceFigure) (tolerance: Tolerance) : ToleranceTrigger = {
    RunKey = SalesChange
    Table = Sales
    Metric = Revenue
    Figure = figure
    Subjects = None
    Comparison = ToleranceComparison.PreviousDelivery
    Tolerance = tolerance
}

/// The `n`th day from 1 September 2026, the first.
let private day (n: int) : TemporalExtent =
    let from = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float (n - 1))

    {
        From = Instant.ofDateTime from
        To = Instant.ofDateTime (from.AddDays 1.0)
        Label = Some(from.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture))
    }

let private cell (n: int) (subject: string) (column: string) (value: FactValue) : FactTableRow = {
    Subject = [ subject ]
    Period = day n
    Values = Map.ofList [ column, value ]
}

let private row (n: int) (subject: string) (value: decimal) =
    cell n subject Temperature (Scalar(DecimalText.ofDecimal value))

/// A logger that keeps what it is told.
type private ToleranceLogger() =
    let warnings = ConcurrentQueue<string>()
    let infos = ConcurrentQueue<string>()
    member _.Warnings = warnings |> List.ofSeq
    member _.Infos = infos |> List.ofSeq

    interface ILogger with
        member _.Debug _ = ()
        member _.Info message = infos.Enqueue message
        member _.Warn message = warnings.Enqueue message
        member _.Error(_, _) = ()

/// A scheduler that honours an idempotency key and lists what it scheduled, as
/// the platform's does: the scope's jobs whole, or one handler's under one key.
type private ToleranceScheduler() =
    let keys = ConcurrentDictionary<string, JobId>()
    let jobs = ConcurrentDictionary<JobId, ResolvedScope * JobRegistration * DateTime>()
    let fired = ConcurrentQueue<ResolvedScope * JobRegistration>()
    let mutable clock = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
    let mutable listed = 0
    let mutable underKey = 0

    let definitions (scopeId: string) (keep: JobRegistration -> bool) = [
        for KeyValue(id, (scope, registration, createdAt)) in jobs do
            if scope.ScopeId = scopeId && keep registration then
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

    member _.Fired = fired |> List.ofSeq
    /// How many job definitions every `ListJobs` has returned.
    member _.Listed = listed
    /// How many job definitions every `ListJobsUnderKey` has returned.
    member _.ReadUnderKey = underKey

    /// Hold `count` jobs no tolerance asked for: a shop's restocks, each under
    /// its own sku, and every tenth a narrative job of another run.
    member _.Hold(scope: ResolvedScope, count: int) =
        for n in 1..count do
            let other = n % 10 = 0

            jobs[Guid.NewGuid()] <-
                (scope,
                 {
                     ScopeId = scope.ScopeId
                     Handler =
                         if other then
                             GroundedNarrativeTrigger.HandlerName
                         else
                             "shop.restock"
                     Payload =
                         if other then
                             GroundedNarrativeTrigger.payloadFor (sprintf "other-run-%d" n) Set.empty
                         else
                             "{}"
                     Trigger = Trigger.Manual
                     Idempotency = None
                     RetryPolicy = JobRetryPolicy.defaults
                     ShardKey =
                         Some(
                             if other then
                                 sprintf "other-run-%d" n
                             else
                                 sprintf "sku-%d" n
                         )
                     Precision = JobPrecision.Minute
                     CreatedBy = "shop"
                     Tags = Map.empty
                 },
                 DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))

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
            let all = definitions scopeId (fun _ -> true)
            Threading.Interlocked.Add(&listed, all.Length) |> ignore
            return all
        }

        member _.ListJobsUnderKey(scopeId, handler, shardKey) = async {
            let held =
                definitions scopeId (fun registration ->
                    registration.Handler = handler && registration.ShardKey = Some shardKey)

            Threading.Interlocked.Add(&underKey, held.Length) |> ignore
            return held
        }

        member _.GetRecentRuns(_, _, _) = async { return [] }

        member _.TriggerOnce(_, jobId, _) = async {
            let scope, registration, _ = jobs[jobId]
            fired.Enqueue((scope, registration))
            return Ok()
        }

        member _.NotifyEventWritten(_, _, _) = async { return () }

/// A store whose reads fail.
let private faulting (inner: IFactStore) : IFactStore =
    { new IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)

        member _.Query(_, _) =
            async.Return(Error(StorageFault("query", "the store is down")))

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)
    }

/// A store that counts the queries asked of it and the facts they return.
type private CountingQueries(inner: IFactStore) =
    let mutable queries = 0
    let mutable returned = 0
    member _.Queries = queries
    member _.Returned = returned

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)

        member _.Query(scope, query) = async {
            Threading.Interlocked.Increment(&queries) |> ignore
            let! answer = inner.Query(scope, query)

            match answer with
            | Ok facts -> Threading.Interlocked.Add(&returned, facts.Length) |> ignore
            | Error _ -> ()

            return answer
        }

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

/// The real writer, decorated, over one scheduler.
type private World(triggers: ToleranceTrigger list, ?withScheduler: bool, ?storeFaults: bool) =
    let blobs = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let facts = BlobFactStore.create blobs events
    let logger = ToleranceLogger()
    let scheduler = ToleranceScheduler()
    let asked = CountingQueries facts

    let writer =
        ToleranceTrigger.decorate
            triggers
            (fun () -> Some tables)
            (fun () -> Some registry)
            (fun () ->
                Some(
                    if defaultArg storeFaults false then
                        faulting facts
                    else
                        asked :> IFactStore
                ))
            (fun () ->
                if defaultArg withScheduler true then
                    Some(scheduler :> IJobScheduler)
                else
                    None)
            (fun () -> None)
            logger
            (DefaultFactTableWriter.create facts blobs events tables (Some registry))

    member _.Writer = writer
    member _.Facts = facts
    member _.Warnings = logger.Warnings
    member _.Infos = logger.Infos
    member _.Fired = scheduler.Fired
    member _.Queries = asked.Queries
    member _.Returned = asked.Returned
    member _.Listed = scheduler.Listed
    member _.ReadUnderKey = scheduler.ReadUnderKey
    member _.Scheduler = scheduler

    /// Publish `rows` as one run of `tableId` replacing the slice of day `n`; or,
    /// `unsliced`, replacing the whole table.
    member _.Publish
        (
            scope: ResolvedScope,
            tableId: string,
            n: int,
            input: char,
            rows: FactTableRow list,
            ?history: bool,
            ?unsliced: bool
        ) =
        async {
            let options =
                FactTableRunOptions.none
                |> FactTableRunOptions.withInputs [ "sha256:" + String(input, 64) ]
                |> if defaultArg unsliced false then
                       id
                   else
                       FactTableRunOptions.forSlice (day n)
                |> if defaultArg history false then
                       FactTableRunOptions.asHistory
                   else
                       id

            let! opened = writer.OpenRun(scope, tableId, options = options)

            let run =
                match opened with
                | Ok run -> run
                | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

            match! writer.WriteRows(scope, run.RunId, rows) with
            | Ok _ -> ()
            | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)

            match! writer.Commit(scope, run.RunId) with
            | Ok _ -> ()
            | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
        }

let private scopeId = "team-sensors"

let private jobContext (scope: ResolvedScope) (payload: string) (trigger: Trigger) : JobContext = {
    JobId = Guid.NewGuid()
    ScopeId = scope.ScopeId
    AccessContext = AccessContexts.forSubject (AuthenticatedUser "worker")
    Attempt = 1
    Trigger = trigger
    Scope = scope
    TriggerSource = ScheduledManually(UserId "worker")
    ScheduledAt = DateTime.UtcNow
    RunningAt = DateTime.UtcNow
    Payload = payload
    DeadLetterDestination = None
}

/// One unit of work: a job attempt, which completes when `body` returns.
let private inUnit (jobScope: ResolvedScope) (body: unit -> Async<unit>) = async {
    let handler =
        { new IJobHandler with
            member _.Execute _ = async {
                do! body ()
                return Success
            }
        }

    let! result = (DeliveryCompleted.aroundJob "load" handler).Execute(jobContext jobScope "" Trigger.Manual)
    Expect.equal result Success "the attempt succeeded"
}

/// A delivery of one period of readings, as one unit of work.
let private deliver (world: World) (n: int) (input: char) (rows: (string * decimal) list) =
    let scope = TestScope.resolved scopeId

    inUnit scope (fun () ->
        world.Publish(scope, Readings, n, input, rows |> List.map (fun (subject, value) -> row n subject value)))

let private entries (registration: JobRegistration) =
    (GroundedNarrativeTrigger.tryParsePayload registration.Payload).Value.InvalidatedInputs

let private moved (registration: JobRegistration) =
    entries registration
    |> List.filter _.StartsWith(GroundedNarrativeTrigger.MovePrefix, StringComparison.Ordinal)

let private namesSubject (subject: string) (entry: string) =
    entry.StartsWith(sprintf "move:%s:%s:%s:" Readings Temperature subject, StringComparison.Ordinal)

/// A delivery of one period of the sales table, as one unit of work: each row a
/// site's path and its cells.
let private deliverSales (world: World) (n: int) (input: char) (rows: (string list * (string * FactValue) list) list) =
    let scope = TestScope.resolved scopeId

    inUnit scope (fun () ->
        world.Publish(
            scope,
            Sales,
            n,
            input,
            rows
            |> List.map (fun (path, values) -> {
                Subject = path
                Period = day n
                Values = Map.ofList values
            })
        ))

let private figure (value: decimal) = Scalar(DecimalText.ofDecimal value)

/// A site's revenue and visits.
let private site (region: string) (name: string) (revenue: decimal) (visits: decimal) =
    [ region; name ], [ Revenue, figure revenue; Visits, figure visits; Score, figure 1m ]

/// A site whose revenue is a recorded gap, its visits stated.
let private closed (region: string) (name: string) (visits: decimal) =
    [ region; name ], [ Revenue, Absent "closed"; Visits, figure visits; Score, figure 1m ]

/// The mark a derived move names a period by.
let private periodMark (n: int) =
    "@" + (Instant.toDateTime (day n).From).ToString("yyyyMMdd'T'HHmmss.fffffff'Z'")

// ─── The firing rule ──────────────────────────────────────────────────

let private firingTests =
    testList "the firing rule" [

        testCaseAsync "a move beyond an absolute tolerance enqueues once, naming the subject that moved"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m; "south", 10m ]
            do! deliver world 2 'b' [ "north", 16m; "south", 11m ]

            match world.Fired with
            | [ scope, registration ] ->
                Expect.equal scope.ScopeId scopeId "under the unit's resolved scope"
                Expect.isFalse scope.IsAnonymous "resolved, not anonymous"
                let named = moved registration
                Expect.hasLength named 1 "one subject moved"
                Expect.isTrue (namesSubject "north" named.Head) (sprintf "north is named: %s" named.Head)

                Expect.exists
                    (entries registration)
                    (fun e -> e = "period:" + (Instant.toDateTime (day 2).From).ToString "o")
                    "at the newest period"
            | fired -> failtestf "expected one firing, got %d" fired.Length

            Expect.isEmpty world.Warnings "no refusal"
        }

        testCaseAsync "a move within tolerance enqueues nothing and is not recorded as a refusal"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 14m ]
            Expect.isEmpty world.Fired "within tolerance"
            Expect.isEmpty world.Warnings "not a refusal"
        }

        test "a move exactly at the tolerance is not beyond it, and either direction counts" {
            Expect.isFalse (ToleranceTrigger.beyond (Tolerance.Absolute 5m) 10m 15m) "at the limit"
            Expect.isTrue (ToleranceTrigger.beyond (Tolerance.Absolute 5m) 10m 15.01m) "past it"
            Expect.isTrue (ToleranceTrigger.beyond (Tolerance.Absolute 5m) 10m 4m) "downwards"
            Expect.isFalse (ToleranceTrigger.beyond (Tolerance.Absolute 0m) 10m 10m) "zero, unmoved"
            Expect.isTrue (ToleranceTrigger.beyond (Tolerance.Absolute 0m) 10m 10.01m) "zero admits any move"
        }

        test "a relative tolerance is over the comparison's magnitude" {
            let tenPercent = Tolerance.Relative 0.1m
            Expect.isFalse (ToleranceTrigger.beyond tenPercent 100m 110m) "at the limit"
            Expect.isTrue (ToleranceTrigger.beyond tenPercent 100m 111m) "past it"
            Expect.isTrue (ToleranceTrigger.beyond tenPercent -100m -111m) "a negative comparison's magnitude"
            Expect.isFalse (ToleranceTrigger.beyond tenPercent -100m -105m) "within it, negative"
        }

        test "a relative tolerance over a zero comparison: any move is beyond it, zero to zero is not" {
            let huge = Tolerance.Relative 1000m
            Expect.isTrue (ToleranceTrigger.beyond huge 0m 0.01m) "any move from zero"
            Expect.isTrue (ToleranceTrigger.beyond huge 0m -5m) "downwards too"
            Expect.isFalse (ToleranceTrigger.beyond huge 0m 0m) "no move"
        }

        testCaseAsync "a relative tolerance fires through the writer, and a zero comparison does not raise"
        <| async {
            let world = World [ trigger (Tolerance.Relative 0.1m) ]
            do! deliver world 1 'a' [ "north", 100m; "south", 0m; "east", 100m ]
            do! deliver world 2 'b' [ "north", 105m; "south", 3m; "east", 120m ]

            match world.Fired with
            | [ _, registration ] ->
                let named = moved registration
                Expect.hasLength named 2 "east and south moved"
                Expect.exists named (namesSubject "east") "ten per cent passed"
                Expect.exists named (namesSubject "south") "a move from zero"
            | fired -> failtestf "expected one firing, got %d" fired.Length

            Expect.isEmpty world.Warnings "nothing raised"
        }

        testCaseAsync "selected subjects: only they are asked about"
        <| async {
            let world =
                World [
                    {
                        trigger (Tolerance.Absolute 1m) with
                            Subjects = Some [ "south" ]
                    }
                ]

            do! deliver world 1 'a' [ "north", 10m; "south", 10m ]
            do! deliver world 2 'b' [ "north", 50m; "south", 10m ]
            Expect.isEmpty world.Fired "the subject that moved is not selected"
            do! deliver world 3 'c' [ "north", 50m; "south", 20m ]

            match world.Fired with
            | [ _, registration ] ->
                let named = moved registration
                Expect.hasLength named 1 "one selected subject"
                Expect.isTrue (namesSubject "south" named.Head) "south"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }
    ]

// ─── The comparison ───────────────────────────────────────────────────

let private comparisonTests =
    let weekBack = {
        trigger (Tolerance.Absolute 5m) with
            Comparison = ToleranceComparison.DaysBefore 7
    }

    testList "the comparison" [

        testCaseAsync "a first delivery has nothing to compare: nothing fires, and the log says so"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 0m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            Expect.isEmpty world.Fired "no comparison, no fire"
            Expect.isEmpty world.Warnings "not a refusal"

            Expect.exists
                world.Infos
                (fun i -> i.Contains Change && i.Contains Readings && i.Contains "nothing to compare")
                "logged"
        }

        testCaseAsync "the previous delivery is the latest earlier period the table holds, across a gap in days"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 5 'b' [ "north", 30m ]
            do! deliver world 9 'c' [ "north", 31m ]
            Expect.hasLength world.Fired 1 "day 5 against day 1 moved; day 9 against day 5 did not"
        }

        testCaseAsync "a subject the previous delivery did not state did not move"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 10m; "south", 99m ]
            Expect.isEmpty world.Fired "south has no comparison, and the walk does not go further back"
        }

        testCaseAsync "days back compares that day, not the previous delivery"
        <| async {
            let world = World [ weekBack ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 7 'b' [ "north", 90m ]
            do! deliver world 8 'c' [ "north", 11m ]
            Expect.isEmpty world.Fired "day 8 against day 1 is within tolerance, though day 7 was far off"
            do! deliver world 9 'd' [ "north", 11m ]
            Expect.isEmpty world.Fired "day 2 holds nothing to compare"
            Expect.exists world.Infos (fun i -> i.Contains "nothing to compare") "and the log says so"
            do! deliver world 14 'e' [ "north", 11m ]
            Expect.hasLength world.Fired 1 "day 14 against day 7 moved"
        }
    ]

// ─── Recorded gaps ────────────────────────────────────────────────────

let private gapTests =
    let scope () = TestScope.resolved scopeId

    let publishGap (world: World) (n: int) (input: char) (subject: string) =
        let scope = scope ()

        inUnit scope (fun () ->
            world.Publish(scope, Readings, n, input, [ cell n subject Temperature (Absent "not measured") ]))

    testList "a recorded gap" [

        testCaseAsync "a gap in the newest period is not a move and never a zero"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 1m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! publishGap world 2 'b' "north"
            Expect.isEmpty world.Fired "a coerced zero would have moved by ten"
            Expect.isEmpty world.Warnings "not a refusal"
        }

        testCaseAsync "a gap in the compared period is not a move and never a zero"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 1m) ]
            do! publishGap world 1 'a' "north"
            do! deliver world 2 'b' [ "north", 10m ]
            Expect.isEmpty world.Fired "a coerced zero would have moved by ten"
            Expect.hasLength world.Infos 1 "only the first delivery had nothing to compare"
        }
    ]

// ─── Once ─────────────────────────────────────────────────────────────

let private onceTests =
    testList "once" [

        testCaseAsync "a re-delivery of the same figures enqueues nothing"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 20m ]
            do! deliver world 2 'c' [ "north", 20m ]
            Expect.hasLength world.Fired 1 "the same figures say nothing new"
            Expect.isEmpty world.Warnings "not a refusal"
        }

        testCaseAsync "a commit that moves its table and leaves the moves as they were enqueues nothing"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 10m ]
            do! deliver world 3 'c' [ "north", 20m ]
            Expect.hasLength world.Fired 1 "the move"
            do! deliver world 1 'd' [ "north", 11m ]
            Expect.hasLength world.Fired 1 "a restatement of an earlier period changes neither figure compared"
        }

        testCaseAsync "a correction of the newest figure enqueues again, and so does one returning to the first"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 20m ]
            do! deliver world 2 'c' [ "north", 30m ]
            Expect.hasLength world.Fired 2 "a new figure is news"
            do! deliver world 2 'd' [ "north", 20m ]
            Expect.hasLength world.Fired 3 "the report on file says thirty"
        }

        testCaseAsync "a correction returning to a figure on a table whose facts are the same ones enqueues too"
        <| async {
            let world =
                World [
                    {
                        trigger (Tolerance.Absolute 5m) with
                            Table = Pressures
                            Metric = Pressure
                    }
                ]

            let scope = TestScope.resolved scopeId

            let publish (n: int) (input: char) (value: decimal) =
                inUnit scope (fun () ->
                    world.Publish(
                        scope,
                        Pressures,
                        n,
                        input,
                        [ cell n "north" Pressure (Scalar(DecimalText.ofDecimal value)) ]
                    ))

            do! publish 1 'a' 10m
            do! publish 2 'b' 20m
            do! publish 2 'c' 30m
            do! publish 2 'd' 20m
            Expect.hasLength world.Fired 3 "it does not coalesce onto the first figure's job"
        }

        testCaseAsync "a commit that changed nothing is not asked, even with moves no job has named"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            let scope = TestScope.resolved scopeId
            do! world.Publish(scope, Readings, 1, 'a', [ row 1 "north" 10m ])
            do! world.Publish(scope, Readings, 2, 'b', [ row 2 "north" 20m ])
            Expect.isEmpty world.Fired "off any unit, nothing could carry them"
            do! deliver world 2 'c' [ "north", 20m ]
            Expect.isEmpty world.Fired "an unchanged re-delivery brought no news"
        }

        testCaseAsync "two triggers of one run, over two tables of one unit, enqueue it once naming both"
        <| async {
            let humid = {
                trigger (Tolerance.Absolute 1m) with
                    Table = Humidities
                    Metric = Humidity
            }

            let world = World [ trigger (Tolerance.Absolute 1m); humid ]
            let scope = TestScope.resolved scopeId

            let both (n: int) (input: char) (value: decimal) =
                inUnit scope (fun () -> async {
                    do! world.Publish(scope, Readings, n, input, [ row n "north" value ])

                    do!
                        world.Publish(
                            scope,
                            Humidities,
                            n,
                            input,
                            [ cell n "north" Humidity (Scalar(DecimalText.ofDecimal value)) ]
                        )

                    Expect.isEmpty world.Fired "nothing fires until the unit completes"
                })

            do! both 1 'a' 10m
            do! both 2 'b' 20m

            match world.Fired with
            | [ _, registration ] ->
                let named = moved registration
                Expect.hasLength named 2 "both metrics"
                Expect.exists named (fun e -> e.Contains Temperature) "temperature"
                Expect.exists named (fun e -> e.Contains Humidity) "humidity"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "two runs on one table each enqueue, and a table no trigger names is read no further"
        <| async {
            let other = {
                trigger (Tolerance.Absolute 1m) with
                    RunKey = "other-run"
            }

            let world = World [ trigger (Tolerance.Absolute 1m); other ]
            let scope = TestScope.resolved scopeId
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 20m ]

            let runs =
                world.Fired
                |> List.map (fun (_, r) -> (GroundedNarrativeTrigger.tryParsePayload r.Payload).Value.RunKey)
                |> List.sort

            Expect.equal runs [ "other-run"; Change ] "one job each"

            do!
                inUnit scope (fun () ->
                    world.Publish(
                        scope,
                        Humidities,
                        1,
                        'a',
                        [ cell 1 "north" Humidity (Scalar(DecimalText.ofDecimal 1m)) ]
                    ))

            Expect.hasLength world.Fired 2 "not watched"
            Expect.hasLength world.Infos 2 "only the two first-delivery lines"
        }

        testCaseAsync "a job's recorded trigger names the tolerance only when its change names a move"
        <| async {
            let scope = TestScope.resolved scopeId
            let narratives = GroundedNarrativeRegistry()

            narratives.Register(
                GroundedNarrativeDefinition.create Change "Change" "sensors" "narrator" "Change" "Say what moved." []
            )
            |> ignore

            let recorded = ConcurrentQueue<string>()

            let run =
                { new IGroundedNarrativeRun with
                    member _.Run request = async {
                        recorded.Enqueue request.Trigger
                        return GroundedNarrativeFailed "not run in this test"
                    }
                }

            let world =
                BlobFactStore.create (InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

            let handler =
                GroundedNarrativeTrigger.GroundedNarrativeJobHandler(world, None, narratives, run) :> IJobHandler

            let execute (change: Set<string>) (job: Trigger) =
                handler.Execute(jobContext scope (GroundedNarrativeTrigger.payloadFor Change change) job)

            let! _ = execute (Set.singleton "move:t:m:s:a->b") Trigger.Manual
            let! _ = execute (Set.singleton "delivery:x") Trigger.Manual
            let! _ = execute (Set.singleton "move:t:m:s:a->b") (Trigger.CronTrigger "0 7 * * 1")

            Expect.equal
                (List.ofSeq recorded)
                [
                    GroundedNarrativeTrigger.ToleranceTriggerName
                    GroundedNarrativeTrigger.TriggerName
                    "cadence"
                ]
                "named for what enqueued the job"
        }
    ]

// ─── What the run is told moved ───────────────────────────────────────

/// The request the job of `registration` hands the run, read from the facts
/// as they stand when the job runs.
let private handed (facts: IFactStore) (registration: JobRegistration) = async {
    let narratives = GroundedNarrativeRegistry()

    narratives.Register(
        GroundedNarrativeDefinition.create Change "Change" "sensors" "narrator" "Change" "Say what moved." []
    )
    |> ignore

    let requests = ConcurrentQueue<GroundedNarrativeRequest>()

    let run =
        { new IGroundedNarrativeRun with
            member _.Run request = async {
                requests.Enqueue request
                return GroundedNarrativeFailed "not run in this test"
            }
        }

    let handler =
        GroundedNarrativeTrigger.GroundedNarrativeJobHandler(facts, None, narratives, run) :> IJobHandler

    let! _ = handler.Execute(jobContext (TestScope.resolved scopeId) registration.Payload Trigger.Manual)
    return Seq.exactlyOne requests
}

/// The two fact ids a move entry names.
let private factsOf (entry: string) =
    match entry.Substring(entry.LastIndexOf ':' + 1).Split "->" with
    | [| from; current |] -> from, current
    | other -> failtestf "a move names two facts: %A" other

let private movesTests =
    testList "what the run is told moved" [

        testCaseAsync "the run a move enqueued is handed each subject that moved, by its two current facts"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m; "south", 10m ]
            do! deliver world 2 'b' [ "north", 16m; "south", 11m ]
            let registration = Seq.exactlyOne world.Fired |> snd
            let from, current = factsOf (Seq.exactlyOne (moved registration))
            let! request = handed world.Facts registration

            Expect.equal request.Trigger GroundedNarrativeTrigger.ToleranceTriggerName "a tolerance's run"

            Expect.equal
                request.Moves
                [
                    {
                        Table = Readings
                        Metric = Temperature
                        Subject = "north"
                        From = GroundedNarrativeMoveFact.Current from
                        To = GroundedNarrativeMoveFact.Current current
                    }
                ]
                "the subject that moved, by the facts the trigger compared"

            let scope = TestScope.resolved scopeId
            let! compared = world.Facts.Get(scope, from)
            let! newest = world.Facts.Get(scope, current)

            Expect.equal
                ((compared |> Result.toOption |> Option.flatten |> Option.get).Value,
                 (newest |> Result.toOption |> Option.flatten |> Option.get).Value)
                (Scalar(DecimalText.ofDecimal 10m), Scalar(DecimalText.ofDecimal 16m))
                "the facts state the figures it moved from and to"
        }

        testCaseAsync "a newest fact superseded before the run is named restated, with the fact that now states it"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 20m ]
            do! deliver world 2 'c' [ "north", 30m ]

            let first, correction =
                world.Fired |> List.map snd |> (fun fired -> fired[0], fired[1])

            let from, stale = factsOf (Seq.exactlyOne (moved first))
            let _, head = factsOf (Seq.exactlyOne (moved correction))
            Expect.notEqual stale head "the correction is a new fact"

            let! request = handed world.Facts first

            Expect.equal
                (request.Moves |> List.map (fun move -> move.From, move.To))
                [
                    GroundedNarrativeMoveFact.Current from, GroundedNarrativeMoveFact.Restated(stale, head)
                ]
                "the superseded fact is named, beside its head"

            let told = (ToolUp.AI.GroundedNarrativeRun.movesInstruction request.Moves).Value
            Expect.stringContains told (sprintf "fact %s (restated" head) "the run is told to read the head"
            Expect.isFalse (told.Contains(sprintf "fact %s " stale)) "and never handed the stale fact as the figure"

            Expect.equal
                (ToolUp.AI.GroundedNarrativeRun.overtaken request.Moves)
                [
                    sprintf "north (%s): fact %s was superseded by %s before the run" Temperature stale head
                ]
                "the run's row names it"
        }

        testCaseAsync "a fact no longer readable is named withdrawn, and a job naming no move hands over none"
        <| async {
            let facts =
                BlobFactStore.create (InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

            let job (change: string list) = {
                GroundedNarrativeTrigger.registrationFor scopeId Change (Set.ofList change) with
                    Trigger = Trigger.Manual
            }

            let! request = handed facts (job [ "move:t:m:a>b:c:x->y" ])

            Expect.equal
                request.Moves
                [
                    {
                        Table = "t"
                        Metric = "m"
                        Subject = "a>b:c"
                        From = GroundedNarrativeMoveFact.Withdrawn "x"
                        To = GroundedNarrativeMoveFact.Withdrawn "y"
                    }
                ]
                "the ids are read from the right, and the subject keeps its own colon"

            let! untouched = handed facts (job [ "delivery:x"; "move:malformed" ])
            Expect.isEmpty untouched.Moves "an entry that names no move is no move"
        }

        test "a run given no moves builds its instruction byte for byte as before; one given moves adds them after it" {
            let definition =
                GroundedNarrativeDefinition.create Change "Change" "sensors" "narrator" "Change" "Say what moved." []

            let tools = [ "query_facts" ]
            let declared = ToolUp.AI.GroundedNarrativeRun.systemPrompt definition tools

            let rendered moves =
                (ToolUp.AI.GroundedNarrativeRun.modelInput definition tools moves []
                 |> ToolUp.AI.ModelInput.render)
                    .SystemPrompt

            Expect.equal (rendered []) (Some declared) "no moves: the declared instruction, byte for byte"
            Expect.isNone (ToolUp.AI.GroundedNarrativeRun.movesInstruction []) "and no block of its own"

            let moves: GroundedNarrativeMove list = [
                {
                    Table = Readings
                    Metric = Temperature
                    Subject = "north"
                    From = GroundedNarrativeMoveFact.Current "f1"
                    To = GroundedNarrativeMoveFact.Current "f2"
                }
            ]

            let told = (ToolUp.AI.GroundedNarrativeRun.movesInstruction moves).Value
            Expect.equal (rendered moves) (Some(declared + "\n\n" + told)) "moves: the declaration, then what moved"

            Expect.stringContains
                told
                (sprintf "- north (%s, table %s): from fact f1 to fact f2" Temperature Readings)
                "each subject by its facts"
        }
    ]

// ─── Refusals ─────────────────────────────────────────────────────────

let private refusalTests =
    let refusesNaming (world: World) (reason: string) =
        Expect.exists
            world.Warnings
            (fun w -> w.Contains Change && w.Contains Readings && w.Contains reason)
            (sprintf "logged, with the run and the table: %s; %A" reason world.Warnings)

    testList "refusals" [

        testCaseAsync "no scheduler composed is logged and the commit succeeds"
        <| async {
            let world = World([ trigger (Tolerance.Absolute 1m) ], withScheduler = false)
            do! deliver world 1 'a' [ "north", 10m ]
            do! deliver world 2 'b' [ "north", 20m ]
            refusesNaming world "no IJobScheduler"
        }

        testCaseAsync "a fault reading the facts is logged, never read as nothing having moved"
        <| async {
            let world = World([ trigger (Tolerance.Absolute 1m) ], storeFaults = true)
            do! deliver world 1 'a' [ "north", 10m ]
            Expect.isEmpty world.Fired "nothing to enqueue over"
            refusesNaming world "could not be read"
        }

        testCaseAsync "a commit off the request path and any delivery is logged and succeeds"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 1m) ]
            do! world.Publish(TestScope.resolved scopeId, Readings, 1, 'a', [ row 1 "north" 10m ])
            Expect.isEmpty world.Fired "nothing can carry the run"
            refusesNaming world "off the request path"
        }

        testCaseAsync "a unit that resolved another scope, or none, enqueues nothing and says so"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 1m) ]
            let commitScope = TestScope.resolved scopeId

            do!
                inUnit (TestScope.resolved "team-other") (fun () ->
                    world.Publish(commitScope, Readings, 1, 'a', [ row 1 "north" 10m ]))

            refusesNaming world "the delivery resolved 'team-other'"

            do!
                inUnit ResolvedScope.anonymous (fun () ->
                    world.Publish(commitScope, Readings, 2, 'b', [ row 2 "north" 20m ]))

            refusesNaming world "resolved no scope"
            Expect.isEmpty world.Fired "nothing fired"
        }
    ]

// ─── Derived figures ──────────────────────────────────────────────────

let private derivedTests =
    let byRegion = ToleranceFigure.RollUp "region"
    let perVisit = ToleranceFigure.Ratio(Visits, Some "region")

    testList "derived figures" [

        testCaseAsync "a roll-up fires when the sum moves beyond the tolerance, naming the subject at its level"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m) ]

            do!
                deliverSales world 1 'a' [
                    site "north" "leeds" 10m 1m
                    site "north" "york" 10m 1m
                    site "south" "hull" 10m 1m
                ]

            do!
                deliverSales world 2 'b' [
                    site "north" "leeds" 14m 1m
                    site "north" "york" 13m 1m
                    site "south" "hull" 14m 1m
                ]

            match world.Fired with
            | [ _, registration ] ->
                Expect.equal
                    (moved registration)
                    [
                        sprintf "move:%s:revenue summed to region:north:%s->%s" Sales (periodMark 1) (periodMark 2)
                    ]
                    "north's total moved by seven; south's by four, within the tolerance"
            | fired -> failtestf "expected one firing, got %d" fired.Length

            Expect.isEmpty world.Warnings "no refusal"
        }

        testCaseAsync "a roll-up does not fire when two cells move in opposite directions; a cell trigger does"
        <| async {
            let cells = {
                salesTrigger ToleranceFigure.Cell (Tolerance.Absolute 5m) with
                    RunKey = "cell-change"
            }

            let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m); cells ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; site "north" "york" 10m 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 20m 1m; site "north" "york" 0m 1m ]

            Expect.equal
                (world.Fired
                 |> List.map (fun (_, r) -> (GroundedNarrativeTrigger.tryParsePayload r.Payload).Value.RunKey))
                [ "cell-change" ]
                "the total did not move, so only the cell question fired"
        }

        testCaseAsync "a ratio fires on its own move, and not when its numerator and denominator move together"
        <| async {
            let world = World [ salesTrigger perVisit (Tolerance.Relative 0.1m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 60m 6m; site "north" "york" 40m 4m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 120m 12m; site "north" "york" 80m 8m ]
            Expect.isEmpty world.Fired "revenue doubled and so did visits: ten a visit both times"

            do! deliverSales world 3 'c' [ site "north" "leeds" 180m 12m; site "north" "york" 120m 8m ]

            match world.Fired with
            | [ _, registration ] ->
                Expect.equal
                    (moved registration)
                    [
                        sprintf
                            "move:%s:revenue over visits, each summed to region:north:%s->%s"
                            Sales
                            (periodMark 2)
                            (periodMark 3)
                    ]
                    "ten a visit to fifteen"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "a ratio cell by cell compares each subject's own ratio"
        <| async {
            let world =
                World [ salesTrigger (ToleranceFigure.Ratio(Visits, None)) (Tolerance.Absolute 1m) ]

            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 2m; site "north" "york" 10m 2m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 10m 1m; site "north" "york" 11m 2m ]

            match world.Fired with
            | [ _, registration ] ->
                Expect.equal
                    (moved registration)
                    [
                        sprintf "move:%s:revenue over visits:north>leeds:%s->%s" Sales (periodMark 1) (periodMark 2)
                    ]
                    "leeds went from five a visit to ten; york from five to five and a half"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "a zero denominator is no move, and the reading says so, never a division"
        <| async {
            let world = World [ salesTrigger perVisit (Tolerance.Absolute 0m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 2m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 30m 0m ]

            Expect.isEmpty world.Fired "an undefined figure did not move"
            Expect.isEmpty world.Warnings "not a refusal"

            Expect.exists
                world.Infos
                (fun line -> line.Contains SalesChange && line.Contains "north" && line.Contains "zero")
                (sprintf "the log says the denominator is zero: %A" world.Infos)
        }

        testCaseAsync "an absent denominator is no move, and the reading says so"
        <| async {
            let world = World [ salesTrigger perVisit (Tolerance.Absolute 0m) ]

            do!
                deliverSales world 1 'a' [
                    [ "north"; "leeds" ], [ Revenue, figure 10m; Visits, Absent "not counted"; Score, figure 1m ]
                ]

            do! deliverSales world 2 'b' [ site "north" "leeds" 30m 2m ]

            Expect.isEmpty world.Fired "an undefined figure did not move"
            Expect.isEmpty world.Warnings "not a refusal"

            Expect.exists
                world.Infos
                (fun line -> line.Contains "north" && line.Contains "absent")
                (sprintf "the log says the denominator is absent: %A" world.Infos)
        }

        testCaseAsync "the run a derived move enqueued is told the figure, its subject and the two periods"
        <| async {
            let world =
                World [
                    {
                        salesTrigger byRegion (Tolerance.Absolute 5m) with
                            RunKey = Change
                    }
                ]

            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 20m 1m ]
            let registration = Seq.exactlyOne world.Fired |> snd
            let! request = handed world.Facts registration

            Expect.equal
                request.Moves
                [
                    {
                        Table = Sales
                        Metric = "revenue summed to region"
                        Subject = "north"
                        From = GroundedNarrativeMoveFact.Derived(Instant.toDateTime (day 1).From)
                        To = GroundedNarrativeMoveFact.Derived(Instant.toDateTime (day 2).From)
                    }
                ]
                "the figure, by its periods: no one fact states it"

            let told = (ToolUp.AI.GroundedNarrativeRun.movesInstruction request.Moves).Value
            Expect.stringContains told "- north (revenue summed to region, table site.sales): from the figure" "named"
            Expect.isEmpty (ToolUp.AI.GroundedNarrativeRun.overtaken request.Moves) "nothing to be overtaken"
        }

        testCaseAsync "a cell move's entry is the one it always was"
        <| async {
            let world = World [ salesTrigger ToleranceFigure.Cell (Tolerance.Absolute 5m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 20m 1m ]
            let entry = Seq.exactlyOne (moved (Seq.exactlyOne world.Fired |> snd))
            let from, current = factsOf entry
            Expect.equal entry (sprintf "move:%s:%s:north>leeds:%s->%s" Sales Revenue from current) "two facts"
            Expect.isFalse (from.StartsWith "@" || current.StartsWith "@") "named by fact, never by period"
        }
    ]

// ─── A sum over recorded gaps ─────────────────────────────────────────

let private sparseTests =
    let byRegion = ToleranceFigure.RollUp "region"
    let perVisit = ToleranceFigure.Ratio(Visits, Some "region")

    let firedOnce (world: World) (figure: string) (why: string) =
        match world.Fired with
        | [ _, registration ] ->
            Expect.equal
                (moved registration)
                [ sprintf "move:%s:%s:north:%s->%s" Sales figure (periodMark 1) (periodMark 2) ]
                why
        | fired -> failtestf "expected one firing, got %d" fired.Length

    let undefinedFor (world: World) (reason: string) (n: int) =
        Expect.isEmpty world.Fired "an undefined figure did not move"
        Expect.isEmpty world.Warnings "not a refusal"
        let at = (Instant.toDateTime (day n).From).ToString "o"

        Expect.exists
            world.Infos
            (fun line -> line.Contains(sprintf "north did not move: %s at %s" reason at))
            (sprintf "the log says why, and at which period: %A" world.Infos)

    /// The current revenue facts of two days: leeds from ten to thirty, york a gap.
    let heads () = async {
        let world = World []
        do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; closed "north" "york" 1m ]
        do! deliverSales world 2 'b' [ site "north" "leeds" 30m 1m; closed "north" "york" 1m ]

        match!
            world.Facts.Query(
                TestScope.resolved scopeId,
                {
                    FactQuery.all with
                        Metric = Some(MetricRef Revenue)
                }
            )
        with
        | Ok facts -> return facts
        | Error fault -> return failtestf "the facts could not be read: %s" (FactStoreError.describe fault)
    }

    let levels = [ "region"; "site" ]

    testList "a sum over recorded gaps" [

        testCaseAsync "a roll-up fires on the move of the cells that state a figure, beside one that records a gap"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; closed "north" "york" 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 20m 1m; closed "north" "york" 1m ]
            firedOnce world "revenue summed to region" "leeds moved by ten, and york states nothing at either"
            Expect.hasLength world.Infos 1 "only the first delivery had nothing to compare"
        }

        testCaseAsync "a roll-up within its tolerance does not fire beside a gap"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; closed "north" "york" 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 14m 1m; closed "north" "york" 1m ]
            Expect.isEmpty world.Fired "a move of four"
        }

        testCaseAsync "a roll-up does not fire when the cells beside a gap move in opposite directions"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m) ]

            do!
                deliverSales world 1 'a' [
                    site "north" "leeds" 10m 1m
                    site "north" "hull" 20m 1m
                    closed "north" "york" 1m
                ]

            do!
                deliverSales world 2 'b' [
                    site "north" "leeds" 20m 1m
                    site "north" "hull" 10m 1m
                    closed "north" "york" 1m
                ]

            Expect.isEmpty world.Fired "the total did not move"
            Expect.isEmpty world.Warnings "not a refusal"
        }

        testCaseAsync "a cell that turns into a gap leaves the sum as a cell with no fact does"
        <| async {
            let fired (second: (string list * (string * FactValue) list) list) = async {
                let world = World [ salesTrigger byRegion (Tolerance.Absolute 5m) ]
                do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; site "north" "york" 10m 1m ]
                do! deliverSales world 2 'b' second
                firedOnce world "revenue summed to region" "the sum of what is stated went from twenty to ten"
            }

            do! fired [ site "north" "leeds" 10m 1m; closed "north" "york" 1m ]
            do! fired [ site "north" "leeds" 10m 1m ]
        }

        testCaseAsync
            "a roll-up whose every cell records a gap at the newest period is no move, and the reading says so"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 0m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 1m; site "north" "york" 10m 1m ]
            do! deliverSales world 2 'b' [ closed "north" "leeds" 1m; closed "north" "york" 1m ]
            undefinedFor world "its metric 'revenue' is absent (a gap is recorded)" 2
        }

        testCaseAsync
            "a roll-up whose every cell records a gap at the compared period is no move, and the reading says so"
        <| async {
            let world = World [ salesTrigger byRegion (Tolerance.Absolute 0m) ]
            do! deliverSales world 1 'a' [ closed "north" "leeds" 1m; closed "north" "york" 1m ]
            do! deliverSales world 2 'b' [ site "north" "leeds" 10m 1m; site "north" "york" 10m 1m ]
            undefinedFor world "its metric 'revenue' is absent (a gap is recorded)" 1
        }

        testCaseAsync "a ratio of sums divides the cells that state each, beside gaps in either"
        <| async {
            let uncounted (name: string) (revenue: decimal) =
                [ "north"; name ], [ Revenue, figure revenue; Visits, Absent "not counted"; Score, figure 1m ]

            let world = World [ salesTrigger perVisit (Tolerance.Absolute 1m) ]

            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 2m; closed "north" "york" 2m; uncounted "hull" 10m ]

            do! deliverSales world 2 'b' [ site "north" "leeds" 30m 2m; closed "north" "york" 2m; uncounted "hull" 10m ]

            firedOnce world "revenue over visits, each summed to region" "twenty over four to forty over four"
        }

        testCaseAsync "a ratio whose numerator no cell states is no move, and the reading says so"
        <| async {
            let world = World [ salesTrigger perVisit (Tolerance.Absolute 0m) ]
            do! deliverSales world 1 'a' [ site "north" "leeds" 10m 2m ]
            do! deliverSales world 2 'b' [ closed "north" "leeds" 2m ]
            undefinedFor world "its metric 'revenue' is absent (a gap is recorded)" 2
        }

        testCaseAsync "a move over a sum names the facts it sums, and none that records a gap"
        <| async {
            let! heads = heads ()

            match ToleranceTrigger.read (salesTrigger byRegion (Tolerance.Absolute 5m)) levels heads with
            | ToleranceReading.Compared([ move ], []) ->
                Expect.equal (move.FromValue, move.ToValue) (10m, 30m) "leeds alone"

                Expect.equal
                    (move.From @ move.To |> List.map _.Subject.Path)
                    [ [ "north"; "leeds" ]; [ "north"; "leeds" ] ]
                    "york states nothing, so it is not read from"
            | reading -> failtestf "expected one move, got %A" reading
        }

        testCaseAsync "a sum over a value that is neither a number nor a gap is no figure, and the reading says so"
        <| async {
            let! heads = heads ()

            let ranged =
                heads
                |> List.map (fun fact ->
                    if fact.Value.IsAbsent then
                        {
                            fact with
                                Value = Interval(DecimalText.ofDecimal 1m, DecimalText.ofDecimal 2m)
                        }
                    else
                        fact)

            match ToleranceTrigger.read (salesTrigger byRegion (Tolerance.Absolute 5m)) levels ranged with
            | ToleranceReading.Compared([], undefined) ->
                Expect.hasLength undefined 2 "at each period"
                Expect.all undefined _.Contains("is not a single number in every cell") "why"
            | reading -> failtestf "expected no move, got %A" reading
        }
    ]

// ─── Composition ──────────────────────────────────────────────────────

let private factApp () : ServerApp =
    {
        ServerApp.empty with
            Config = {
                ServerConfig.defaults with
                    Surfaces = [ SurfaceProfile.individual ]
                    Stores = {
                        ServerConfig.defaults.Stores with
                            FactStore = FeatureMode.Enabled
                    }
            }
    }
    |> FactsCompose.withOptions FactsComposeOptions.defaults

let private composed (app: ServerApp) (services: IServiceCollection) : IServiceCollection =
    match ServerApp.serviceConfig app with
    | Some configure -> configure services
    | None -> services

let private compositionTests =
    let validate (triggers: ToleranceTrigger list) (services: IServiceCollection) =
        let app =
            factApp ()
            |> FactsCompose.withOptions {
                FactsComposeOptions.defaults with
                    FactTableWriter = true
                    ToleranceTriggers = triggers
            }

        composed app services
        |> Seq.choose (fun d ->
            match d.ImplementationInstance with
            | :? ConfigValidation.IConfigValidator as v when v.Name = "fact-tolerance-triggers" -> Some v
            | _ -> None)
        |> Seq.exactlyOne
        |> fun v -> v.Validate() |> Async.RunSynchronously

    let declared () =
        ServiceCollection().AddSingleton<IFactTableRegistry>(tables)

    let withMetrics () =
        declared().AddSingleton<IMetricRegistry>(registry)

    let refusedNaming (fragment: string) (result: ConfigValidation.ValidationResult) =
        match result with
        | ConfigValidation.ValidationResult.Error message ->
            Expect.stringContains message "FactsComposeOptions.ToleranceTriggers" "names the field"
            Expect.stringContains message fragment "names what is wrong"
        | other -> failtestf "expected a refusal naming %s, got %A" fragment other

    testList "composition" [

        testCaseAsync "one line composes it: the resolved writer fires, and the sweep still passes through"
        <| async {
            let scheduler = ToleranceScheduler()
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let services =
                ServiceCollection()
                    .AddSingleton<IBlobStorage>(blobs)
                    .AddSingleton<IEventStore>(events)
                    .AddSingleton<IFactStore>(BlobFactStore.create blobs events)
                    .AddSingleton<ILogger>(ToleranceLogger())
                    .AddSingleton<IJobScheduler>(scheduler)
                    .AddSingleton<IFactTableRegistry>(tables)
                    .AddSingleton<IMetricRegistry>(registry)
                    .AddSingleton<IHttpContextAccessor>(HttpContextAccessor())

            let app =
                factApp ()
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        FactTableWriter = true
                        ToleranceTriggers = [ trigger (Tolerance.Absolute 1m) ]
                }

            use provider = (composed app services).BuildServiceProvider()
            let writer = provider.GetRequiredService<IFactTableWriter>()
            let scope = TestScope.resolved scopeId

            let publish (n: int) (input: char) (value: decimal) =
                inUnit scope (fun () -> async {
                    let options =
                        FactTableRunOptions.none
                        |> FactTableRunOptions.withInputs [ "sha256:" + String(input, 64) ]
                        |> FactTableRunOptions.forSlice (day n)

                    let! opened = writer.OpenRun(scope, Readings, options = options)

                    match opened with
                    | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
                    | Ok run ->
                        let! _ = writer.WriteRows(scope, run.RunId, [ row n "north" value ])
                        let! _ = writer.Commit(scope, run.RunId)
                        return ()
                })

            do! publish 1 'a' 10m
            do! publish 2 'b' 20m
            Expect.hasLength scheduler.Fired 1 "the composed writer fired"
            Expect.isTrue (writer :? IFactTableOrphanSweep) "the sweep passes through"
        }

        test "with no table writer the options are refused once, naming the field" {
            Expect.throwsC
                (fun () ->
                    factApp ()
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            ToleranceTriggers = [ trigger (Tolerance.Absolute 1m) ]
                    }
                    |> ignore)
                (fun ex ->
                    Expect.stringContains
                        ex.Message
                        "FactsComposeOptions.ToleranceTriggers"
                        "refused, naming the field")
        }

        test "with the fact store disabled the app is unchanged" {
            let app =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        ToleranceTriggers = [ trigger (Tolerance.Absolute 1m) ]
                }

            Expect.isEmpty app.Contributions "nothing composed"
        }

        test "declared table and metric pass" {
            match validate [ trigger (Tolerance.Absolute 1m) ] (declared ()) with
            | ConfigValidation.ValidationResult.Ok -> ()
            | other -> failtestf "expected Ok, got %A" other
        }

        test "an undeclared table refuses at compose" {
            validate
                [
                    {
                        trigger (Tolerance.Absolute 1m) with
                            Table = "sensor.calibration"
                    }
                ]
                (declared ())
            |> refusedNaming "sensor.calibration"
        }

        test "no table declared at all refuses at compose" {
            validate [ trigger (Tolerance.Absolute 1m) ] (ServiceCollection())
            |> refusedNaming Readings
        }

        test "a metric the table does not carry refuses at compose" {
            validate
                [
                    {
                        trigger (Tolerance.Absolute 1m) with
                            Metric = Humidity
                    }
                ]
                (declared ())
            |> refusedNaming Humidity
        }

        test "a column with no figure to compare refuses at compose" {
            validate
                [
                    {
                        trigger (Tolerance.Absolute 1m) with
                            Table = Bands
                            Metric = Band
                    }
                ]
                (declared ())
            |> refusedNaming "as a scalar"
        }

        test "a declared roll-up and ratio pass" {
            let declaredFigures = [
                salesTrigger (ToleranceFigure.RollUp "region") (Tolerance.Absolute 1m)
                {
                    salesTrigger (ToleranceFigure.Ratio(Visits, Some "region")) (Tolerance.Absolute 1m) with
                        RunKey = "per-visit"
                }
                {
                    salesTrigger (ToleranceFigure.Ratio(Score, None)) (Tolerance.Absolute 1m) with
                        RunKey = "per-score"
                }
            ]

            match validate declaredFigures (withMetrics ()) with
            | ConfigValidation.ValidationResult.Ok -> ()
            | other -> failtestf "expected Ok, got %A" other
        }

        test "a derived figure naming what its table or hierarchy does not declare refuses at compose" {
            for figure, fragment in
                [
                    ToleranceFigure.RollUp "country", "level 'country'"
                    ToleranceFigure.RollUp "site", "the table's own level"
                    ToleranceFigure.Ratio(Humidity, None), "denominator 'humidity'"
                    ToleranceFigure.Ratio(Visits, Some "site"), "the table's own level"
                ] do
                validate [ salesTrigger figure (Tolerance.Absolute 1m) ] (withMetrics ())
                |> refusedNaming fragment
        }

        test "summing a metric not declared additive refuses at compose, numerator or denominator" {
            validate
                [
                    {
                        salesTrigger (ToleranceFigure.RollUp "region") (Tolerance.Absolute 1m) with
                            Metric = Score
                    }
                ]
                (withMetrics ())
            |> refusedNaming "'score', which is not declared additive"

            validate
                [
                    salesTrigger (ToleranceFigure.Ratio(Score, Some "region")) (Tolerance.Absolute 1m)
                ]
                (withMetrics ())
            |> refusedNaming "'score', which is not declared additive"
        }

        test "a level with no metric registry composed refuses at compose" {
            validate [ salesTrigger (ToleranceFigure.RollUp "region") (Tolerance.Absolute 1m) ] (declared ())
            |> refusedNaming "no metric registry"
        }

        test "a trigger written wrongly refuses at the call, each for its reason" {
            let base' = trigger (Tolerance.Absolute 1m)

            for wrong, fragment in
                [
                    { base' with RunKey = " " }, "names no run"
                    { base' with Table = "" }, "names no table"
                    { base' with Metric = "" }, "names no metric"
                    { base' with Subjects = Some [] }, "selects no subject"
                    { base' with Subjects = Some [ " " ] }, "a blank subject"
                    {
                        base' with
                            Subjects = Some [ "a"; "a" ]
                    },
                    "a subject twice"
                    {
                        base' with
                            Comparison = ToleranceComparison.DaysBefore 0
                    },
                    "from 1 to"
                    {
                        base' with
                            Comparison = ToleranceComparison.DaysBefore 3661
                    },
                    "from 1 to"
                    {
                        base' with
                            Tolerance = Tolerance.Absolute -1m
                    },
                    "negative"
                    {
                        base' with
                            Tolerance = Tolerance.Relative -0.1m
                    },
                    "negative"
                    {
                        base' with
                            Figure = ToleranceFigure.RollUp " "
                    },
                    "names no level"
                    {
                        base' with
                            Figure = ToleranceFigure.Ratio("", None)
                    },
                    "names no denominator"
                    {
                        base' with
                            Figure = ToleranceFigure.Ratio(Humidity, Some "")
                    },
                    "names no level"
                    {
                        base' with
                            Figure = ToleranceFigure.Ratio(Temperature, None)
                    },
                    "by itself"
                ] do
                Expect.throwsC
                    (fun () ->
                        factApp ()
                        |> FactsCompose.withOptions {
                            FactsComposeOptions.defaults with
                                ToleranceTriggers = [ wrong ]
                        }
                        |> ignore)
                    (fun ex -> Expect.stringContains ex.Message fragment "names the reason")
        }

        test "the comparison keeps a presented comparison's vocabulary" {
            let names (t: Type) =
                FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray

            Expect.equal
                (names typeof<ToleranceComparison>)
                (names typeof<PresentationCompareTo>)
                "the same cases: a seam below the presentation tier cannot name its type"

            Expect.equal ToleranceTrigger.MaxDaysBefore PresentationCompareTo.MaxDaysBefore "the same bound"
        }
    ]

// ─── A history load ───────────────────────────────────────────────────

let private historyTests =
    testList "a history load" [

        testCaseAsync "a history delivered in date order, unmarked, asks after every day that moved"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            let days = 12

            for n in 1..days do
                do! deliver world n "0123456789ab".[n - 1] [ "north", decimal (10 * n) ]

            Expect.hasLength world.Fired (days - 1) "each day after the first moved beyond the tolerance"
        }

        testCaseAsync
            "a history loaded in date order asks nothing, reads no fact and says why, and the day delivered after it asks"
        <| async {
            let world = World [ trigger (Tolerance.Absolute 5m) ]
            let scope = TestScope.resolved scopeId
            let days = 12

            for n in 1..days do
                do!
                    inUnit scope (fun () ->
                        world.Publish(
                            scope,
                            Readings,
                            n,
                            "0123456789ab".[n - 1],
                            [ row n "north" (decimal (10 * n)) ],
                            history = true
                        ))

            Expect.isEmpty world.Fired "no loaded day enqueued a run"
            Expect.equal world.Queries 0 "and none read the facts"

            let saidHistory (lines: string list) =
                lines
                |> List.filter (fun w -> w.Contains Change && w.Contains Readings && w.Contains "history load")

            Expect.hasLength (saidHistory world.Warnings) 1 "the load warns once, however many days it brings"
            Expect.hasLength (saidHistory world.Infos) days "each loaded day says at Information why nothing was asked"

            do! deliver world (days + 1) 'c' [ "north", decimal (10 * (days + 1)) ]

            match world.Fired with
            | [ _, registration ] ->
                let named = moved registration
                Expect.hasLength named 1 "the delivered day moved against the last loaded day"
                Expect.isTrue (namesSubject "north" named.Head) (sprintf "north is named: %s" named.Head)
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "a unit mixing a loaded commit with a delivered one asks only about the delivered table"
        <| async {
            let humid = {
                trigger (Tolerance.Absolute 1m) with
                    Table = Humidities
                    Metric = Humidity
            }

            let world = World [ trigger (Tolerance.Absolute 1m); humid ]
            let scope = TestScope.resolved scopeId

            let both (n: int) (input: char) (value: decimal) (readingsLoaded: bool) =
                inUnit scope (fun () -> async {
                    do! world.Publish(scope, Readings, n, input, [ row n "north" value ], history = readingsLoaded)

                    do!
                        world.Publish(
                            scope,
                            Humidities,
                            n,
                            input,
                            [ cell n "north" Humidity (Scalar(DecimalText.ofDecimal value)) ]
                        )
                })

            do! both 1 'a' 10m false
            do! both 2 'b' 20m true

            match world.Fired with
            | [ _, registration ] ->
                let named = moved registration
                Expect.hasLength named 1 "one move"
                Expect.stringContains named.Head Humidity "the delivered table's"
            | fired -> failtestf "expected one firing, got %d" fired.Length

            Expect.exists
                world.Warnings
                (fun w -> w.Contains Readings && w.Contains "history load")
                (sprintf "the loaded table says why it was not asked: %A" world.Warnings)
        }
    ]

// ─── What a trigger reads ─────────────────────────────────────────────

/// The sensors the long histories below hold.
let private sensors = [ "north"; "south"; "east" ]

/// Load `rows` into `tableId` as one history run replacing the whole table: it
/// asks nothing and reads nothing, so what is counted after it is the delivery's.
let private loadHistory (world: World) (tableId: string) (rows: FactTableRow list) =
    let scope = TestScope.resolved scopeId
    inUnit scope (fun () -> world.Publish(scope, tableId, 1, 'f', rows, history = true, unsliced = true))

/// A world holding `held` days of each sensor's readings, the `n`th day `n`.
let private holding (held: int) (triggers: ToleranceTrigger list) = async {
    let world = World triggers

    do!
        loadHistory world Readings [
            for n in 1..held do
                for sensor in sensors -> row n sensor (decimal n)
        ]

    return world
}

/// What `delivery` read of the facts: the queries asked, and the facts returned.
let private reads (world: World) (delivery: Async<unit>) = async {
    let queries, returned = world.Queries, world.Returned
    do! delivery
    return world.Queries - queries, world.Returned - returned
}

/// The day after `held`, each sensor at `held + 100`: every sensor moves.
let private dayAfter (world: World) (held: int) =
    deliver world (held + 1) 'e' [ for sensor in sensors -> sensor, decimal (held + 100) ]

let private readTests =
    testList "what a trigger reads" [

        testCaseAsync
            "a trigger over a long history reads the facts of the two periods it compares, however many it holds"
        <| async {
            let read (held: int) = async {
                let! world = holding held [ trigger (Tolerance.Absolute 5m) ]
                let! read = reads world (dayAfter world held)

                match world.Fired with
                | [ _, registration ] -> Expect.hasLength (moved registration) sensors.Length "every sensor moved"
                | fired -> failtestf "expected one firing over %d days, got %d" held fired.Length

                return read
            }

            let! month = read 30
            let! year = read 365
            Expect.equal year month "a year held reads what a month held reads"
            Expect.equal (snd year) (2 * sensors.Length) "each sensor's fact at the newest day and at the day before"
        }

        testCaseAsync "a comparison some days back reads that day, not the days between"
        <| async {
            let weekBack = {
                trigger (Tolerance.Absolute 5m) with
                    Comparison = ToleranceComparison.DaysBefore 7
            }

            let! world = holding 365 [ weekBack ]
            let! _, returned = reads world (dayAfter world 365)
            Expect.equal returned (2 * sensors.Length) "the newest day and the day a week before it"

            match world.Fired with
            | [ _, registration ] ->
                Expect.hasLength (moved registration) sensors.Length "every sensor moved against a week before"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "the previous delivery is found below a gap in days by reads that follow the gap, not the history"
        <| async {
            let read (held: int) = async {
                let! world = holding held [ trigger (Tolerance.Absolute 5m) ]
                let! read = reads world (deliver world (held + 35) 'e' [ for sensor in sensors -> sensor, 5000m ])

                match world.Fired with
                | [ _, registration ] ->
                    Expect.hasLength (moved registration) sensors.Length "every sensor moved against the last day held"
                | fired -> failtestf "expected one firing over %d days, got %d" held fired.Length

                return read
            }

            let! shorter = read 100
            let! longer = read 365
            Expect.equal longer shorter "the same gap reads the same, whatever lies beneath it"
            Expect.isLessThanOrEqual (fst longer) 8 "a handful of widening reads, not one per day of the gap"
        }

        testCaseAsync "a restatement of a day the trigger does not compare enqueues nothing, and reads from that day on"
        <| async {
            let! world = holding 365 [ trigger (Tolerance.Absolute 5m) ]
            do! dayAfter world 365
            Expect.hasLength world.Fired 1 "the newest day moved"

            let! _, returned = reads world (deliver world 360 'd' [ for sensor in sensors -> sensor, 1000m ])
            Expect.hasLength world.Fired 1 "the days compared are as they were, so nothing new is said"
            Expect.equal returned (7 * sensors.Length) "the facts of the restated day and of each day after it"
        }

        testCaseAsync "a run that replaced the whole table reads every period, as before"
        <| async {
            let! world = holding 30 [ trigger (Tolerance.Absolute 5m) ]
            let scope = TestScope.resolved scopeId

            let! _, returned =
                reads
                    world
                    (inUnit scope (fun () ->
                        world.Publish(
                            scope,
                            Readings,
                            31,
                            'c',
                            [
                                for n in 1..31 do
                                    for sensor in sensors -> row n sensor (if n = 31 then 500m else decimal n)
                            ],
                            unsliced = true
                        )))

            Expect.equal returned (31 * sensors.Length) "a whole-table run states every period, so every period is read"
            Expect.hasLength world.Fired 1 "and the newest still moved"
        }

        testCaseAsync "a ratio summed to a level reads its two metrics at the two periods, however many it holds"
        <| async {
            let read (held: int) = async {
                let world =
                    World [
                        salesTrigger (ToleranceFigure.Ratio(Visits, Some "region")) (Tolerance.Relative 0.1m)
                    ]

                let siteRows (n: int) (revenue: decimal) = [
                    for path, values in [ site "north" "leeds" revenue 10m; site "north" "york" revenue 10m ] ->
                        {
                            Subject = path
                            Period = day n
                            Values = Map.ofList values
                        }
                ]

                do!
                    loadHistory world Sales [
                        for n in 1..held do
                            yield! siteRows n 100m
                    ]

                let! read =
                    reads
                        world
                        (deliverSales world (held + 1) 'e' [
                            site "north" "leeds" 300m 10m
                            site "north" "york" 300m 10m
                        ])

                Expect.hasLength world.Fired 1 (sprintf "the ratio moved over %d days" held)
                return read
            }

            let! month = read 30
            let! year = read 365
            Expect.equal year month "a year held reads what a month held reads"
            Expect.equal (snd year) (2 * 2 * 2) "two sites' revenue and visits, at the newest day and the day before"
        }

        testCaseAsync
            "a ratio restated across the two days before the newest compares the newest with the later of them"
        <| async {
            let world =
                World [
                    salesTrigger (ToleranceFigure.Ratio(Visits, Some "region")) (Tolerance.Relative 0.1m)
                ]

            let scope = TestScope.resolved scopeId
            let sites (revenue: decimal) = [ site "north" "leeds" revenue 10m; site "north" "york" revenue 10m ]

            let rowsOf (n: int) (revenue: decimal) = [
                for path, values in sites revenue ->
                    {
                        Subject = path
                        Period = day n
                        Values = Map.ofList values
                    }
            ]

            do!
                loadHistory world Sales [
                    for n in 1..30 do
                        yield! rowsOf n 100m
                ]

            do! deliverSales world 31 'e' (sites 100m)
            Expect.isEmpty world.Fired "ten a visit both days"

            let! _, returned =
                reads
                    world
                    (inUnit scope (fun () -> async {
                        do! world.Publish(scope, Sales, 29, 'd', rowsOf 29 150m)
                        do! world.Publish(scope, Sales, 30, 'c', rowsOf 30 300m)
                    }))

            match world.Fired with
            | [ _, registration ] ->
                Expect.equal
                    (moved registration)
                    [
                        sprintf
                            "move:%s:revenue over visits, each summed to region:north:%s->%s"
                            Sales
                            (periodMark 30)
                            (periodMark 31)
                    ]
                    "thirty a visit on the day before the newest, ten on the newest"
            | fired -> failtestf "expected one firing, got %d" fired.Length

            Expect.equal returned (3 * 2 + 2 * 2) "revenue from the restated days on, and visits at the two compared"
        }

        testCaseAsync "a roll-up over a long history reads the cells of the two periods it sums"
        <| async {
            let world =
                World [ salesTrigger (ToleranceFigure.RollUp "region") (Tolerance.Absolute 5m) ]

            do!
                loadHistory world Sales [
                    for n in 1..365 do
                        for path, values in [ site "north" "leeds" 100m 10m; site "south" "bath" 50m 5m ] ->
                            {
                                Subject = path
                                Period = day n
                                Values = Map.ofList values
                            }
                ]

            let! _, returned =
                reads world (deliverSales world 366 'e' [ site "north" "leeds" 200m 10m; site "south" "bath" 50m 5m ])

            Expect.equal returned (2 * 2) "each site's revenue at the newest day and the day before"

            match world.Fired with
            | [ _, registration ] ->
                Expect.equal
                    (moved registration)
                    [
                        sprintf "move:%s:revenue summed to region:north:%s->%s" Sales (periodMark 365) (periodMark 366)
                    ]
                    "north's sum moved; south's did not"
            | fired -> failtestf "expected one firing, got %d" fired.Length
        }

        testCaseAsync "whether a change was already said reads the run's own jobs, however many the scope holds"
        <| async {
            let asked (held: int) = async {
                let world = World [ trigger (Tolerance.Absolute 5m) ]
                world.Scheduler.Hold(TestScope.resolved scopeId, held)
                do! deliver world 1 'a' [ "north", 10m ]
                do! deliver world 2 'b' [ "north", 10m ]
                do! deliver world 3 'c' [ "north", 20m ]
                do! deliver world 1 'd' [ "north", 11m ]
                return world.Fired.Length, world.Listed, world.ReadUnderKey
            }

            let! few = asked 10
            let! many = asked 10000
            Expect.equal few (1, 0, 1) "the move fired once; the restatement read the run's one job and no other"
            Expect.equal many few "ten thousand other jobs, a thousand of them other runs' narratives, read as ten"
        }
    ]

[<Tests>]
let tests =
    testList "ToleranceTrigger" [
        firingTests
        comparisonTests
        gapTests
        onceTests
        movesTests
        refusalTests
        derivedTests
        sparseTests
        compositionTests
        historyTests
        readTests
    ]