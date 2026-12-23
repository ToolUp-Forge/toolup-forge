module ToolUp.Platform.Tests.Contracts.IFactTableWriterContract

// One open run per table over every implementer; run inputs and period
// slices over every writer that takes them; and the cost of a sliced
// commit, which follows its slice, over every writer bound to that pack.

open System
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── IFactTableWriter contract pack ──────────────────────────────────
//
// Parametrised tests for any `IFactTableWriter`. A binding supplies a
// factory that, given a clock, the declared tables and the metric
// registry, hands back a fresh fixture: the writer, the `IFactStore` its
// facts are readable through, and two isolated scopes. The default writer
// over `BlobFactStore` is bound below; a table-store companion binds the
// same pack a second time.
//
// Coverage: open → write → commit; the all-or-nothing commit (one bad row
// writes nothing and the refusal names the row); every row defect the
// declaration implies; the watermark sequence; the change summary against
// the previous run (new / changed / unchanged / removed / movers); removed
// rows superseded by absences; `AppendByRun` vs `Replace`; the commit
// conflict; abandon + the Required/Optional outcome; overdue runs and
// staleness through the cadence; undeclared tables; scope isolation.
//
// After the pack: the default writer's audit (one run record per run), its
// binding refusal, where it keeps a run's provenance, a
// 10,000-subject run answered by the population read, and the compose-time
// fact-table preflight.
//
// **Run provenance is part of the contract.** `provenanceTests`
// binds to every implementer — the default writer, the delegate writer and
// the notifying decorator over each — and asks only what a producer can see
// through a point read: a computed run writes exactly what an unmarked run
// writes (GP 11), and an imported run's rows are `Imported`, floored and
// withdrawn per origin. `decoratorTests` binds to every decorator and pins
// that the provenance it is handed reaches the writer it decorates
// untouched, an omitted one staying omitted.
//
// **So is the declared method**, in the same pack and so bound
// to the same implementers: a run that declares a method names it on every
// fact it writes, absences included; a run that declares none writes exactly
// what an unmarked run writes; and a run by another method supersedes the
// table's facts as one table — the method is evidence, never identity.

/// What a binding hands the pack.
type FactTableWriterFixture = {
    Writer: IFactTableWriter
    Facts: IFactStore
    ScopeA: string
    ScopeB: string
}

/// A binding's factory: clock → declared tables → metric registry → fixture.
type FactTableWriterFactory =
    (unit -> DateTime) -> FactTableDefinition list -> IMetricRegistry -> FactTableWriterFixture

let private t0 = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)

let private metric id : MetricDefinition = {
    KernelFixtures.metric id id "count" "count" "" with
        Direction = HigherIsBetter
}

let private products: SubjectDefinition = {
    Id = "products"
    Name = "Products"
    Levels = [ "brand"; "sku" ]
    Calendar = None
}

let private registry: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "sales"
            Definition = metric "revenue"
        }
        {
            MetricRegistration.Module = "sales"
            Definition = metric "segment"
        }
    ] [
        {
            SubjectRegistration.Module = "sales"
            Definition = products
        }
    ]

/// A two-column table at the `sku` level (depth 2).
let private skuTable
    (id: string)
    (history: FactTableHistoryMode)
    (requirement: FactTableRequirement)
    : FactTableDefinition =
    {
        Id = id
        SchemaVersion = 1
        Hierarchy = "products"
        Level = "sku"
        Columns = [
            FactTableDefinition.column "revenue" FactTableValueShape.Scalar
            {
                (FactTableDefinition.column "segment" FactTableValueShape.Categorical) with
                    Disclosure = Some FactTableDisclosure.Internal
            }
        ]
        PeriodGrain = FactTablePeriodGrain.Month
        ProducingOperation = "sales-rollup"
        RefreshCadence = TimeSpan.FromDays 1.0
        HistoryMode = history
        Disclosure = FactTableDisclosure.Surfaceable
        Requirement = requirement
    }

let private september: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-09")

let private row (brand: string) (sku: string) (revenue: decimal) (segment: string) : FactTableRow = {
    Subject = [ brand; sku ]
    Period = september
    Values = Map.ofList [ "revenue", KernelFixtures.scalar revenue; "segment", Categorical segment ]
}

let private ok label (r: Async<Result<'T, FactTableWriteError>>) : 'T =
    match Async.RunSynchronously r with
    | Ok v -> v
    | Error e -> failtestf "%s: expected Ok, got %s" label (FactTableWriteError.describe e)

let private refused label (r: Async<Result<'T, FactTableWriteError>>) : FactTableWriteError =
    match Async.RunSynchronously r with
    | Ok _ -> failtestf "%s: expected a refusal, got Ok" label
    | Error e -> e

/// Open, stage the rows (in the given batches) and commit.
let private runOf (writer: IFactTableWriter) (scope: string) (tableId: string) (batches: FactTableRow list list) =
    let run = ok "open" (writer.OpenRun(TestScope.resolved scope, tableId))

    for batch in batches do
        ok "write" (writer.WriteRows(TestScope.resolved scope, run.RunId, batch))
        |> ignore

    run, writer.Commit(TestScope.resolved scope, run.RunId) |> Async.RunSynchronously

let private committed label (_, result: Result<FactTableCommit, FactTableWriteError>) : FactTableCommit =
    match result with
    | Ok commit -> commit
    | Error e -> failtestf "%s: expected a commit, got %s" label (FactTableWriteError.describe e)

let private tableFacts (facts: IFactStore) (scope: string) (metricId: string) : Fact list =
    facts.Query(
        TestScope.resolved scope,
        {
            FactQuery.all with
                Metric = Some(MetricRef metricId)
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously

let private valueAt (facts: IFactStore) (scope: string) (metricId: string) (path: string list) : FactValue option =
    tableFacts facts scope metricId
    |> List.tryFind (fun f -> f.Subject.Path = path)
    |> Option.map _.Value

/// The contract pack.
let tests (name: string) (factory: FactTableWriterFactory) =
    let fixtureWith (clock: unit -> DateTime) (tables: FactTableDefinition list) = factory clock tables registry

    let fixture (tables: FactTableDefinition list) = fixtureWith (fun () -> t0) tables

    testList $"IFactTableWriter contract — {name}" [

        test "a committed run is the table's current content: watermark, facts, status" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]

            let commit =
                runOf f.Writer f.ScopeA table.Id [
                    [ row "acme" "a1" 10m "core"; row "acme" "a2" 20m "core" ]
                    [ row "zeta" "z1" 5m "edge" ]
                ]
                |> committed "first run"

            Expect.equal commit.Watermark.Sequence 1L "the first commit is sequence 1"
            Expect.equal commit.Watermark.TableId table.Id "the watermark names the table"
            Expect.equal commit.RowCount 3 "every staged row across both batches is committed"
            Expect.equal commit.FactsWritten 6 "one fact per cell"
            Expect.equal commit.Change.New 3 "every row is new against no previous run"
            Expect.equal (commit.Change.Changed + commit.Change.Unchanged + commit.Change.Removed) 0 "nothing else"
            Expect.isNonEmpty commit.Watermark.ContentDigest "the content digest is minted"

            let revenue = tableFacts f.Facts f.ScopeA "revenue"
            Expect.hasLength revenue 3 "the revenue column is readable as facts"

            for fact in revenue do
                Expect.equal fact.Method (Computed("sales-rollup", "v1", table.Id)) "the table's own lineage"
                Expect.equal fact.Disclosure Disclosure.Surfaceable "the table default disclosure"

            for fact in tableFacts f.Facts f.ScopeA "segment" do
                Expect.equal fact.Disclosure Disclosure.Internal "the column's own disclosure wins"

            let status = ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))
            Expect.equal status.LastCommit (Some commit) "status reports the last commit"
            Expect.equal status.Freshness (FactTableFreshness.Fresh commit.Watermark.CommittedAt) "fresh"
            Expect.equal status.LatestRunOutcome (Some FactTableRunOutcome.Succeeded) "the latest run succeeded"
        }

        test "one invalid row rejects the whole run, writes nothing, and names the row" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]

            let bad = {
                (row "acme" "a2" 20m "core") with
                    Subject = [ "acme" ]
            }

            let run, result =
                runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 10m "core"; bad; row "zeta" "z1" 5m "edge" ] ]

            match result with
            | Error(FactTableRowsRejected(runId, defects)) ->
                Expect.equal runId run.RunId "the refusal names the run"
                Expect.equal (defects |> List.map _.Position) [ 1 ] "exactly the bad row, by position"
                Expect.stringContains defects.Head.Subject "acme" "the refusal names the row's subject"
                Expect.stringContains defects.Head.Problem "depth 2" "the refusal says what is wrong"
            | other -> failtestf "expected FactTableRowsRejected, got %A" other

            Expect.isEmpty (tableFacts f.Facts f.ScopeA "revenue") "nothing was written"

            let runs = ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))

            match runs |> List.map _.Status with
            | [ FactTableRunStatus.Rejected reason ] ->
                Expect.stringContains reason "row 1" "the record keeps the reason"
            | other -> failtestf "expected one rejected run, got %A" other

            match
                refused
                    "write after reject"
                    (f.Writer.WriteRows(TestScope.resolved f.ScopeA, run.RunId, [ row "a" "b" 1m "c" ]))
            with
            | FactTableRunClosed _ -> ()
            | other -> failtestf "expected FactTableRunClosed, got %A" other

            let status = ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))
            Expect.equal status.Freshness FactTableFreshness.NeverRefreshed "a rejected run refreshes nothing"

            match status.LatestRunOutcome with
            | Some(FactTableRunOutcome.Failed _) -> ()
            | other -> failtestf "a rejected run of a Required table is a failed run, got %A" other
        }

        test "every row defect the declaration implies is reported" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let f = fixture [ table ]

            let rows = [
                row "acme" "a1" 10m "core" // 0: valid
                {
                    (row "acme" "a2" 1m "core") with
                        Values = Map.ofList [ "revenue", KernelFixtures.scalar 1m ]
                } // 1: missing column
                {
                    (row "acme" "a3" 1m "core") with
                        Values = Map.ofList [ "revenue", Categorical "x"; "segment", Categorical "core" ]
                } // 2: wrong shape
                {
                    (row "acme" "a4" 1m "core") with
                        Values =
                            (row "acme" "a4" 1m "core").Values
                            |> Map.add "margin" (KernelFixtures.scalar 1m)
                } // 3: undeclared column
                row "acme" "a1" 11m "core" // 4: duplicate key of row 0
                {
                    (row "acme" "a5" 1m "core") with
                        Period = { september with To = september.From }
                } // 5: not half-open
                {
                    (row "acme" "" 1m "core") with
                        Subject = [ "acme"; "" ]
                } // 6: empty member
                {
                    (row "acme" "a7" 1m "core") with
                        Values = Map.ofList [ "revenue", Absent "not computed"; "segment", Absent "not computed" ]
                } // 7: absences are valid in any column
            ]

            match runOf f.Writer f.ScopeA table.Id [ rows ] |> snd with
            | Error(FactTableRowsRejected(_, defects)) ->
                Expect.equal
                    (defects |> List.map _.Position |> List.distinct)
                    [ 1; 2; 3; 4; 5; 6 ]
                    "rows 1–6 and only them"

                let text = defects |> List.map _.Problem |> String.concat " | "
                Expect.stringContains text "no value for column 'segment'" "missing column"
                Expect.stringContains text "declared Scalar" "shape mismatch"
                Expect.stringContains text "'margin' is not a column" "undeclared column"
                Expect.stringContains text "subject-and-period key of row 0" "duplicate key names the first row"
                Expect.stringContains text "half-open" "bad period"
                Expect.stringContains text "empty member" "empty member id"
            | other -> failtestf "expected FactTableRowsRejected, got %A" other
        }

        test "a second run is summarised against the first; a removed row is superseded by an absence" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]

            runOf f.Writer f.ScopeA table.Id [
                [
                    row "acme" "a1" 10m "core"
                    row "acme" "a2" 20m "core"
                    row "acme" "a3" 30m "core"
                ]
            ]
            |> committed "first"
            |> ignore

            let second =
                runOf f.Writer f.ScopeA table.Id [
                    [
                        row "acme" "a1" 10m "core"
                        row "acme" "a2" 50m "core"
                        row "acme" "a4" 1m "new"
                    ]
                ]
                |> committed "second"

            Expect.equal second.Watermark.Sequence 2L "the sequence advances"
            Expect.equal second.Change.New 1 "a4 is new"
            Expect.equal second.Change.Changed 1 "a2 changed"
            Expect.equal second.Change.Unchanged 1 "a1 unchanged"
            Expect.equal second.Change.Removed 1 "a3 was removed"

            match second.Change.LargestMovers with
            | [ mover ] ->
                Expect.equal
                    (mover.Metric, mover.Previous, mover.Current, mover.Delta)
                    ("revenue", 20m, 50m, 30m)
                    "the mover"

                Expect.stringContains mover.Subject "acme>a2" "the mover names its subject"
            | other -> failtestf "expected one mover, got %A" other

            // Replace: an unchanged cell is an idempotent skip.
            Expect.equal second.FactsWritten (1 + 2 + 2) "a2's revenue, a4's two cells, a3's two absences"

            match valueAt f.Facts f.ScopeA "revenue" [ "acme"; "a3" ] with
            | Some(Absent reason) -> Expect.stringContains reason "removed by fact-table run" "the absence says why"
            | other -> failtestf "a removed row's current value is an absence, got %A" other

            Expect.equal
                (valueAt f.Facts f.ScopeA "revenue" [ "acme"; "a2" ])
                (Some(KernelFixtures.scalar 50m))
                "the new value is current"
        }

        test "AppendByRun attributes every cell to its run; an unchanged re-run still writes" {
            let table =
                skuTable "sku-history" FactTableHistoryMode.AppendByRun FactTableRequirement.Optional

            let f = fixture [ table ]
            let rows = [ row "acme" "a1" 10m "core"; row "acme" "a2" 20m "core" ]

            let first = runOf f.Writer f.ScopeA table.Id [ rows ] |> committed "first"
            let second = runOf f.Writer f.ScopeA table.Id [ rows ] |> committed "second"

            Expect.equal first.FactsWritten 4 "every cell"
            Expect.equal second.FactsWritten 4 "every cell again — each run is a complete snapshot"
            Expect.equal second.Change.Unchanged 2 "yet the summary says nothing moved"
            Expect.equal first.Watermark.ContentDigest second.Watermark.ContentDigest "same rows, same digest"

            for fact in tableFacts f.Facts f.ScopeA "revenue" do
                Expect.equal
                    fact.Evidence.ResultRef
                    (Some(FactTableWatermark.render second.Watermark))
                    "current facts name the run that wrote them"
        }

        test "an abandoned run fails a Required table and is discarded for an Optional one" {
            let required =
                skuTable "required-table" FactTableHistoryMode.Replace FactTableRequirement.Required

            let optional =
                skuTable "optional-table" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let f = fixture [ required; optional ]

            for table in [ required; optional ] do
                let run = ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

                ok "abandon" (f.Writer.Abandon(TestScope.resolved f.ScopeA, run.RunId, "upstream data missing"))
                |> ignore

            match
                (ok "required status" (f.Writer.Status(TestScope.resolved f.ScopeA, required.Id))).LatestRunOutcome
            with
            | Some(FactTableRunOutcome.Failed reason) ->
                Expect.stringContains reason "upstream data missing" "reason kept"
            | other -> failtestf "expected Failed, got %A" other

            match
                (ok "optional status" (f.Writer.Status(TestScope.resolved f.ScopeA, optional.Id))).LatestRunOutcome
            with
            | Some(FactTableRunOutcome.Discarded _) -> ()
            | other -> failtestf "expected Discarded, got %A" other
        }

        test "an open run past the cadence reads as failed, and a missed refresh reads as stale" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let now = ref t0
            let f = fixtureWith (fun () -> now.Value) [ table ]

            let commit =
                runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 1m "core" ] ]
                |> committed "first"

            ok "open a second" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            |> ignore

            now.Value <- t0.AddHours 12.0
            let halfway = ok "halfway" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))
            Expect.equal halfway.LatestRunOutcome (Some FactTableRunOutcome.InProgress) "within the cadence"
            Expect.equal halfway.Freshness (FactTableFreshness.Fresh commit.Watermark.CommittedAt) "still fresh"

            now.Value <- t0.AddDays 3.0
            let late = ok "late" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))

            match late.LatestRunOutcome with
            | Some(FactTableRunOutcome.Failed reason) -> Expect.stringContains reason "refresh cadence" "overdue"
            | other -> failtestf "expected Failed, got %A" other

            match late.Freshness with
            | FactTableFreshness.Stale(at, overdueBy) ->
                Expect.equal at commit.Watermark.CommittedAt "stale since the last commit"
                Expect.equal overdueBy (TimeSpan.FromDays 2.0) "overdue by age minus cadence"
            | other -> failtestf "expected Stale, got %A" other
        }

        test "an undeclared table is refused by name" {
            let f =
                fixture [
                    skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional
                ]

            match refused "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, "ghost")) with
            | FactTableUndeclared "ghost" -> ()
            | other -> failtestf "expected FactTableUndeclared, got %A" other

            match refused "commit unknown" (f.Writer.Commit(TestScope.resolved f.ScopeA, "no-such-run")) with
            | FactTableRunUnknown "no-such-run" -> ()
            | other -> failtestf "expected FactTableRunUnknown, got %A" other
        }

        test "runs, tables and facts are isolated per scope" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let f = fixture [ table ]

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 1m "core" ] ]
            |> committed "scope A"
            |> ignore

            Expect.isEmpty (tableFacts f.Facts f.ScopeB "revenue") "no facts leak"
            Expect.isEmpty (ok "runs B" (f.Writer.Runs(TestScope.resolved f.ScopeB, table.Id))) "no runs leak"

            let status = ok "status B" (f.Writer.Status(TestScope.resolved f.ScopeB, table.Id))
            Expect.equal status.Freshness FactTableFreshness.NeverRefreshed "scope B never refreshed"

            let firstB =
                runOf f.Writer f.ScopeB table.Id [ [ row "acme" "a1" 1m "core" ] ]
                |> committed "scope B"

            Expect.equal firstB.Watermark.Sequence 1L "each scope keeps its own sequence"
        }
    ]

// ─── Binding: the default writer over BlobFactStore ──────────────────

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

type private DefaultWorld = {
    Fixture: FactTableWriterFixture
    Events: IEventStore
    Storage: IBlobStorage
}

let private defaultWorldOver
    (storage: IBlobStorage)
    (clock: unit -> DateTime)
    (tables: FactTableDefinition list)
    (metrics: IMetricRegistry)
    (bindings: FactTableBinding list)
    : DefaultWorld =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let facts = BlobFactStore.createWithRegistry storage events (Some metrics)

    let tableRegistry =
        FactTableRegistry.build
            (tables
             |> List.map (fun t -> {
                 FactTableRegistration.Module = "sales"
                 Definition = t
             }))
            bindings

    {
        Fixture = {
            Writer = DefaultFactTableWriter.createWithClock facts storage events tableRegistry (Some metrics) clock
            Facts = facts
            ScopeA = newScope ()
            ScopeB = newScope ()
        }
        Events = events
        Storage = storage
    }

let private defaultWorld (clock: unit -> DateTime) (tables: FactTableDefinition list) (metrics: IMetricRegistry) =
    defaultWorldOver (InMemoryBlobStorage.InMemoryBlobStorage()) clock tables metrics

let private bindAll = [ BindAllFactTables DefaultFactTableWriter.Destination ]

/// The default writer over `storage`, binding every declared table.
let defaultWriterOn (storage: IBlobStorage) : FactTableWriterFactory =
    fun clock tables metrics -> (defaultWorldOver storage clock tables metrics bindAll).Fixture

/// The default writer as a contract-pack factory, binding every declared table.
/// The pack itself is bound from the test runner, by its qualified name.
let defaultWriterFactory: FactTableWriterFactory =
    fun clock tables metrics -> (defaultWorld clock tables metrics bindAll).Fixture

/// The default writer over a fact store the binding builds — how a fact
/// store companion binds the writer packs: `store` takes the
/// metric registry and the store's clock, and the writer keeps its runs in a
/// fresh in-memory blob store beside it.
///
/// The packs freeze the writer's clock; the store is handed the wall clock,
/// as `defaultWriterFactory` leaves its blob store on it. A store on the
/// frozen clock stamps a second write one tick past the first and, reading
/// at the frozen instant, rightly does not see it.
let defaultWriterOver (store: IMetricRegistry -> (unit -> DateTime) -> IFactStore) : FactTableWriterFactory =
    fun clock tables metrics ->
        let storage = InMemoryBlobStorage.InMemoryBlobStorage()
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let facts = store metrics (fun () -> DateTime.UtcNow)

        let tableRegistry =
            FactTableRegistry.build
                (tables
                 |> List.map (fun t -> {
                     FactTableRegistration.Module = "sales"
                     Definition = t
                 }))
                bindAll

        {
            Writer = DefaultFactTableWriter.createWithClock facts storage events tableRegistry (Some metrics) clock
            Facts = facts
            ScopeA = newScope ()
            ScopeB = newScope ()
        }

/// `defaultWriterOver` bound over a blob store the binding builds on the
/// clock the helper hands it, as a fact store companion binds it.
let defaultWriterOverBlobFactory: FactTableWriterFactory =
    defaultWriterOver (fun metrics clock ->
        BlobFactStore.createWithRegistryAndClock
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            (Some metrics)
            clock)

let private runEvents (events: IEventStore) (scope: string) : ModuleEvent list =
    events.ReadBySource(scope, FactEvents.SourceModule) |> Async.RunSynchronously

/// The default writer's own obligations: audit, binding, scale.
let defaultWriterObligationTests =
    testList "DefaultFactTableWriter — audit, binding, scale" [

        test "a run writes one run record to the audit trail, never one per row" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let world = defaultWorld (fun () -> t0) [ table ] registry bindAll
            let f = world.Fixture

            let commit =
                runOf f.Writer f.ScopeA table.Id [
                    [ for i in 1..50 -> row "acme" (sprintf "s%d" i) (decimal i) "core" ]
                ]
                |> committed "run"

            let events = runEvents world.Events f.ScopeA

            let runRecords =
                events |> List.filter (fun e -> e.EventType = FactTableEvents.RunCommittedType)

            Expect.hasLength runRecords 1 "one run record"

            Expect.stringContains
                runRecords.Head.Payload
                commit.Watermark.ContentDigest
                "the record carries the watermark"

            Expect.isEmpty
                (events |> List.filter (fun e -> e.EventType = FactEvents.AssertedType))
                "no per-fact assertion rows"

            Expect.hasLength
                (events |> List.filter (fun e -> e.EventType = FactEvents.BatchAssertedType))
                1
                "the fact store's own write receipt is one summarised row, which the run record cites by digest"

            Expect.stringContains runRecords.Head.Payload commit.BatchDigest "the run record cites the batch digest"
        }

        test "a rejected or abandoned run is audited once too" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let world = defaultWorld (fun () -> t0) [ table ] registry bindAll
            let f = world.Fixture

            runOf f.Writer f.ScopeA table.Id [
                [
                    {
                        (row "a" "b" 1m "c") with
                            Subject = [ "a" ]
                    }
                ]
            ]
            |> ignore

            let open' = ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            ok "abandon" (f.Writer.Abandon(TestScope.resolved f.ScopeA, open'.RunId, "cancelled"))
            |> ignore

            let types = runEvents world.Events f.ScopeA |> List.map _.EventType |> List.sort

            Expect.equal
                types
                [ FactTableEvents.RunAbandonedType; FactTableEvents.RunRejectedType ]
                "one record per ended run, and no fact rows"
        }

        test "a table bound elsewhere is refused by the default writer, naming the binding" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let world =
                defaultWorld (fun () -> t0) [ table ] registry [ BindFactTable(table.Id, "warehouse") ]

            match refused "open" (world.Fixture.Writer.OpenRun(TestScope.resolved world.Fixture.ScopeA, table.Id)) with
            | FactTableNotBoundHere(id, Some "warehouse", writer) ->
                Expect.equal (id, writer) (table.Id, DefaultFactTableWriter.Destination) "names table and writer"
            | other -> failtestf "expected FactTableNotBoundHere, got %A" other
        }

        // ── Where the default writer keeps a run's provenance ──

        test "provenance: a computed run keeps nothing beside the run (GP 11)" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let world = defaultWorld (fun () -> t0) [ table ] registry bindAll
            let f = world.Fixture

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 10m "core" ] ]
            |> committed "unmarked"
            |> ignore

            let run =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeB, table.Id, ComputedRun))

            Expect.isEmpty
                (world.Storage.List(f.ScopeB, "_fact-tables/provenance/")
                 |> Async.RunSynchronously)
                "a computed run keeps no provenance, even while open"

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeB, run.RunId, [ row "acme" "a1" 10m "core" ]))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeB, run.RunId)) |> ignore

            for scope in [ f.ScopeA; f.ScopeB ] do
                Expect.isEmpty
                    (world.Storage.List(scope, "_fact-tables/provenance/") |> Async.RunSynchronously)
                    "and leaves none behind"
        }

        test "provenance: an imported run's provenance is kept while it is open and goes with it however it ends" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let world = defaultWorld (fun () -> t0) [ table ] registry bindAll
            let f = world.Fixture
            let imported = ImportedRun []

            let kept () =
                world.Storage.List(f.ScopeA, "_fact-tables/provenance/")
                |> Async.RunSynchronously

            let committedRun =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, imported))

            Expect.hasLength (kept ()) 1 "kept beside the open run (the probes below are not vacuous)"

            ok
                "write"
                (f.Writer.WriteRows(TestScope.resolved f.ScopeA, committedRun.RunId, [ row "acme" "a1" 10m "core" ]))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, committedRun.RunId))
            |> ignore

            Expect.isEmpty (kept ()) "a committed run's provenance goes with its staging"

            let abandoned =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, imported))

            Expect.hasLength (kept ()) 1 "kept again"

            ok "abandon" (f.Writer.Abandon(TestScope.resolved f.ScopeA, abandoned.RunId, "changed my mind"))
            |> ignore

            Expect.isEmpty (kept ()) "an abandoned run's provenance goes with it"

            let rejected =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, imported))

            ok
                "write"
                (f.Writer.WriteRows(
                    TestScope.resolved f.ScopeA,
                    rejected.RunId,
                    [
                        {
                            (row "a" "b" 1m "c") with
                                Subject = [ "a" ]
                        }
                    ]
                ))
            |> ignore

            refused "reject" (f.Writer.Commit(TestScope.resolved f.ScopeA, rejected.RunId))
            |> ignore

            Expect.isEmpty (kept ()) "and so does a rejected run's"
        }

        test "a 10,000-subject run commits once and the population read answers over it" {
            let table = {
                (skuTable "sku-population" FactTableHistoryMode.Replace FactTableRequirement.Required) with
                    Columns = [ FactTableDefinition.column "revenue" FactTableValueShape.Scalar ]
            }

            let world = defaultWorld (fun () -> t0) [ table ] registry bindAll
            let f = world.Fixture

            let rows = [
                for i in 1..10_000 ->
                    {
                        Subject = [ sprintf "b%d" (i % 100); sprintf "s%d" i ]
                        Period = september
                        Values = Map.ofList [ "revenue", KernelFixtures.scalar (decimal i) ]
                    }
            ]

            let commit =
                runOf f.Writer f.ScopeA table.Id (rows |> List.chunkBySize 2_500)
                |> committed "population run"

            Expect.equal commit.RowCount 10_000 "every row committed"
            Expect.equal commit.FactsWritten 10_000 "one fact per subject"

            let population =
                f.Facts.QueryPopulation(
                    TestScope.resolved f.ScopeA,
                    {
                        (PopulationQuery.create (MetricRef "revenue") "products") with
                            Level = Some 2
                            Ordering = Descending
                            TopK = 3
                    }
                )
                |> Async.RunSynchronously

            match population with
            | Ok result ->
                Expect.equal result.Stats.SubjectCount 10_000 "the population is the table"

                Expect.equal
                    (result.Ranked |> List.map _.Value)
                    [
                        KernelFixtures.scalar 10_000m
                        KernelFixtures.scalar 9_999m
                        KernelFixtures.scalar 9_998m
                    ]
                    "ranked"
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)

            let runRecords =
                runEvents world.Events f.ScopeA
                |> List.filter (fun e -> e.EventType = FactTableEvents.RunCommittedType)

            Expect.hasLength runRecords 1 "one audit record for the run"
        }
    ]

// ─── Run provenance, bound to every implementer ──────────────────────

/// The current facts of one cell, asked by a point read — the read every
/// implementer answers, whether it wrote facts or holds rows.
let private cellFacts (facts: IFactStore) (scope: string) (metricId: string) (path: string list) : Fact list =
    facts.Query(
        TestScope.resolved scope,
        FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef metricId)
    )
    |> TestScope.ok
    |> Async.RunSynchronously

let private importedCell (brand: string) (sku: string) (metricId: string) (d: Disclosure) : FactTableImportedCell = {
    Subject = [ brand; sku ]
    Metric = metricId
    From = Instant.toDateTime september.From
    To = Instant.toDateTime september.To
    Disclosure = d
}

let private importOrigin (brand: string) (withdrawal: string option) (cells: FactTableImportedCell list) = {
    RootMember = brand
    CertificateRef = "cert:" + brand
    TriggerRef = "import:" + brand
    Withdrawal = withdrawal
    Cells = cells
}

/// The run-provenance pack: what a producer sees of a computed and an
/// imported run through a point read.
let provenanceTests (name: string) (factory: FactTableWriterFactory) =
    let fixture (tables: FactTableDefinition list) = factory (fun () -> t0) tables registry

    let openWith
        (f: FactTableWriterFixture)
        (scope: string)
        (tableId: string)
        (provenance: FactTableRunProvenance option)
        =
        match provenance with
        | None -> ok "open" (f.Writer.OpenRun(TestScope.resolved scope, tableId))
        | Some p -> ok "open" (f.Writer.OpenRun(TestScope.resolved scope, tableId, p))

    let commitWith f scope tableId provenance (rows: FactTableRow list) =
        let run = openWith f scope tableId provenance

        ok "write" (f.Writer.WriteRows(TestScope.resolved scope, run.RunId, rows))
        |> ignore

        ok "commit" (f.Writer.Commit(TestScope.resolved scope, run.RunId))

    let commitWithMethod (f: FactTableWriterFixture) scope tableId (method: DeclaredMethod) (rows: FactTableRow list) =
        let options = FactTableRunOptions.none |> FactTableRunOptions.withMethod method
        let run = ok "open" (f.Writer.OpenRun(scope, tableId, options = options))
        ok "write" (f.Writer.WriteRows(scope, run.RunId, rows)) |> ignore
        ok "commit" (f.Writer.Commit(scope, run.RunId))

    let oneCurrent (f: FactTableWriterFixture) scope metricId path =
        match cellFacts f.Facts scope metricId path with
        | [ fact ] -> fact
        | other -> failtestf "expected one current %s fact at %A, got %d" metricId path other.Length

    testList $"IFactTableWriter run provenance — {name}" [

        test "a computed run writes exactly what an unmarked run writes (GP 11)" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]
            let rows = [ row "acme" "a1" 10m "core"; row "zeta" "z1" 5m "edge" ]

            commitWith f f.ScopeA table.Id None rows |> ignore
            commitWith f f.ScopeB table.Id (Some ComputedRun) rows |> ignore

            let written (scope: string) = [
                for metricId in [ "revenue"; "segment" ] do
                    for path in [ [ "acme"; "a1" ]; [ "zeta"; "z1" ] ] do
                        for fact in cellFacts f.Facts scope metricId path ->
                            fact.FactId,
                            fact.Value,
                            fact.Method,
                            fact.Disclosure,
                            fact.Evidence.ResultRef,
                            fact.Evidence.InputHashes
            ]

            let unmarked = written f.ScopeA
            Expect.hasLength unmarked 4 "one fact per cell (the comparison below is not vacuous)"
            Expect.equal (written f.ScopeB) unmarked "fact for fact, id for id"

            for _, _, method, _, _, _ in unmarked do
                Expect.equal method (Computed("sales-rollup", "v1", table.Id)) "the table's own lineage"
        }

        test "an imported run's rows are Imported per origin, floored, and a withdrawal is named" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]
            let restricted = Disclosure.Restricted "pricing"

            let acme =
                importOrigin "acme" None [
                    importedCell "acme" "a1" "revenue" restricted
                    importedCell "acme" "a2" "revenue" Disclosure.Surfaceable
                ]

            let cells = [
                "revenue", [ "acme"; "a1" ]
                "revenue", [ "acme"; "a2" ]
                "segment", [ "acme"; "a1" ]
                "revenue", [ "zeta"; "z1" ]
                "revenue", [ "beta"; "b1" ]
            ]

            commitWith
                f
                f.ScopeA
                table.Id
                (Some(
                    ImportedRun [
                        acme
                        importOrigin "beta" None [ importedCell "beta" "b1" "revenue" Disclosure.Surfaceable ]
                    ]
                ))
                [
                    row "acme" "a1" 10m "core"
                    row "acme" "a2" 20m "core"
                    row "zeta" "z1" 5m "edge"
                    row "beta" "b1" 7m "edge"
                ]
            |> ignore

            // Read every cell once, so a writer that mints on read has quoted
            // what the withdrawal below must retire.
            for metricId, path in cells do
                Expect.hasLength (cellFacts f.Facts f.ScopeA metricId path) 1 (sprintf "%s at %A is read" metricId path)

            let b1Before = cellFacts f.Facts f.ScopeA "revenue" [ "beta"; "b1" ] |> List.head
            Expect.equal b1Before.Method (Imported "cert:beta") "before the withdrawal, beta's row is Imported"

            commitWith
                f
                f.ScopeA
                table.Id
                (Some(ImportedRun [ acme; importOrigin "beta" (Some "withdrawn: beta left") [] ]))
                [
                    row "acme" "a1" 10m "core"
                    row "acme" "a2" 20m "core"
                    row "zeta" "z1" 5m "edge"
                ]
            |> ignore

            let factAt (metricId: string) (path: string list) =
                match cellFacts f.Facts f.ScopeA metricId path with
                | [ fact ] -> fact
                | other -> failtestf "expected one current %s fact at %A, got %d" metricId path other.Length

            let a1 = factAt "revenue" [ "acme"; "a1" ]
            Expect.equal a1.Value (KernelFixtures.scalar 10m) "the row's value"
            Expect.equal a1.Method (Imported "cert:acme") "an origin's row is Imported, naming its certificate"
            Expect.equal a1.Evidence.TriggerRef (Some "import:acme") "and its evidence names the origin"

            Expect.equal
                a1.Disclosure
                (Disclosure.floor restricted Disclosure.Surfaceable)
                "no wider than the origin published it"

            Expect.equal
                (factAt "revenue" [ "acme"; "a2" ]).Disclosure
                Disclosure.Surfaceable
                "and no narrower than the floor"

            Expect.equal
                (factAt "segment" [ "acme"; "a1" ]).Disclosure
                Disclosure.Internal
                "a cell the origin did not place is narrowed to the bottom"

            Expect.equal
                (factAt "revenue" [ "zeta"; "z1" ]).Method
                (Computed("sales-rollup", "v1", table.Id))
                "a row under no origin keeps the table's own lineage"

            let b1 = factAt "revenue" [ "beta"; "b1" ]
            Expect.equal b1.Value (Absent "withdrawn: beta left") "a withdrawn origin's removal names the withdrawal"
            Expect.equal b1.Method (Imported "cert:beta") "in the origin's own lineage"
        }

        // ── The declared method ─────────────────────────

        test "a run that declares a method names it on every fact it writes, absences included" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]
            let derive = DeclaredMethod.create "sales.derive" "v1"

            let first =
                commitWithMethod f (TestScope.resolved f.ScopeA) table.Id derive [
                    row "acme" "a1" 10m "core"
                    row "zeta" "z1" 5m "edge"
                ]

            Expect.equal first.RowCount 2 "the run committed both rows"

            for metricId in [ "revenue"; "segment" ] do
                for path in [ [ "acme"; "a1" ]; [ "zeta"; "z1" ] ] do
                    let fact = oneCurrent f f.ScopeA metricId path
                    Expect.equal (DeclaredMethod.ofEvidence fact.Evidence) (Some derive) "the fact names the method"

                    Expect.equal
                        fact.Method
                        (Computed("sales-rollup", "v1", table.Id))
                        "and stays in the table's own lineage"

            // zeta is dropped: its withdrawal is written by the run too.
            commitWithMethod f (TestScope.resolved f.ScopeA) table.Id derive [ row "acme" "a1" 10m "core" ]
            |> ignore

            let z1 = oneCurrent f f.ScopeA "revenue" [ "zeta"; "z1" ]

            match z1.Value with
            | Absent _ -> ()
            | other -> failtestf "expected zeta withdrawn, got %A" other

            Expect.equal (DeclaredMethod.ofEvidence z1.Evidence) (Some derive) "the absence names the method"
            Expect.isEmpty (InputHash.named z1.Evidence) "and the method is never read as an input"
        }

        test "a run that declares no method writes exactly what an unmarked run writes, and names none (GP 11)" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]
            let rows = [ row "acme" "a1" 10m "core"; row "zeta" "z1" 5m "edge" ]

            commitWith f f.ScopeA table.Id None rows |> ignore

            let opened =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeB, table.Id, options = FactTableRunOptions.none))

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeB, opened.RunId, rows))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeB, opened.RunId))
            |> ignore

            let written (scope: string) = [
                for metricId in [ "revenue"; "segment" ] do
                    for path in [ [ "acme"; "a1" ]; [ "zeta"; "z1" ] ] do
                        // The trigger names the run, whose id differs by construction.
                        for fact in cellFacts f.Facts scope metricId path ->
                            fact.FactId, fact.Method, fact.Evidence.ResultRef, fact.Evidence.InputHashes
            ]

            let unmarked = written f.ScopeA
            Expect.hasLength unmarked 4 "one fact per cell (the comparison below is not vacuous)"
            Expect.equal (written f.ScopeB) unmarked "fact for fact, id for id, evidence for evidence"

            for _, _, _, inputHashes in unmarked do
                Expect.isNone
                    (DeclaredMethod.ofEvidence {
                        ResultRef = None
                        InputHashes = inputHashes
                        TriggerRef = None
                    })
                    "a run that declared none names none"
        }

        test "a run by another method supersedes the table's facts as one table: the method is evidence, not identity" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]
            let m1 = DeclaredMethod.create "sales.derive" "v1"
            let m2 = DeclaredMethod.create "sales.rederive" "v2"

            commitWithMethod f (TestScope.resolved f.ScopeA) table.Id m1 [
                row "acme" "a1" 10m "core"
                row "zeta" "z1" 5m "edge"
            ]
            |> ignore

            let before = oneCurrent f f.ScopeA "revenue" [ "acme"; "a1" ]
            let zetaBefore = oneCurrent f f.ScopeA "revenue" [ "zeta"; "z1" ]
            Expect.equal (DeclaredMethod.ofEvidence before.Evidence) (Some m1) "M1 wrote the first run"

            // M2 re-derives the same subject and period: a1 unchanged, z1 changed.
            commitWithMethod f (TestScope.resolved f.ScopeA) table.Id m2 [
                row "acme" "a1" 10m "core"
                row "zeta" "z1" 6m "edge"
            ]
            |> ignore

            let after = oneCurrent f f.ScopeA "revenue" [ "acme"; "a1" ]
            let zetaAfter = oneCurrent f f.ScopeA "revenue" [ "zeta"; "z1" ]

            Expect.equal after.Value (KernelFixtures.scalar 10m) "the unchanged value"
            Expect.equal (DeclaredMethod.ofEvidence after.Evidence) (Some m2) "is now M2's fact"
            Expect.notEqual after.FactId before.FactId "a new fact, not an idempotent skip"
            Expect.equal after.Supersedes (Some before.FactId) "superseding M1's within one lineage"
            Expect.equal after.Method before.Method "the lineage is the table's, whatever method wrote it"

            Expect.equal zetaAfter.Value (KernelFixtures.scalar 6m) "the changed value"
            Expect.equal (DeclaredMethod.ofEvidence zetaAfter.Evidence) (Some m2) "names M2"
            Expect.equal zetaAfter.Supersedes (Some zetaBefore.FactId) "and supersedes M1's"

            // And exactly as a same-method run: M2 again, z1 changed again.
            commitWithMethod f (TestScope.resolved f.ScopeA) table.Id m2 [
                row "acme" "a1" 10m "core"
                row "zeta" "z1" 7m "edge"
            ]
            |> ignore

            let zetaAgain = oneCurrent f f.ScopeA "revenue" [ "zeta"; "z1" ]
            Expect.equal zetaAgain.Supersedes (Some zetaAfter.FactId) "a same-method run supersedes the same way"
        }

        test "a declared method that cannot be named is refused and holds nothing" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]

            for bad in
                [
                    DeclaredMethod.create "" "v1"
                    DeclaredMethod.create "a@b" "v1"
                    DeclaredMethod.create "derive" " "
                ] do
                let options = FactTableRunOptions.none |> FactTableRunOptions.withMethod bad

                match refused "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = options)) with
                | FactTableRunOptionsRefused(tableId, _) -> Expect.equal tableId table.Id "names the table"
                | e -> failtestf "expected FactTableRunOptionsRefused, got %s" (FactTableWriteError.describe e)

            ok "the table is not held" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            |> ignore
        }
    ]

// ─── Run options and exclusivity, bound to every implementer ─────────────

/// An input hash in the content-hash form: `sha256:` + 64 copies of `c`.
let private inputHash (c: char) : string = "sha256:" + String(c, 64)

/// Day `n` of September 2026, as a one-day half-open extent.
let private day (n: int) : TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 9, n, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 9, n + 1, 0, 0, 0, DateTimeKind.Utc))
        (Some(sprintf "2026-09-%02d" n))

/// A two-column table at the `sku` level whose rows are days.
let private dailyTable (id: string) (history: FactTableHistoryMode) : FactTableDefinition = {
    skuTable id history FactTableRequirement.Required with
        PeriodGrain = FactTablePeriodGrain.Day
}

let private dayRow (n: int) (brand: string) (sku: string) (revenue: decimal) : FactTableRow = {
    row brand sku revenue "core" with
        Period = day n
}

/// The current facts of one cell at one period.
let private cellAt (facts: IFactStore) (scope: string) (metricId: string) (path: string list) (period: TemporalExtent) =
    cellFacts facts scope metricId path
    |> List.filter (fun f -> f.Period.From = period.From && f.Period.To = period.To)

/// The one current fact of a cell at a period.
let private oneAt (facts: IFactStore) (scope: string) (metricId: string) (path: string list) (period: TemporalExtent) =
    match cellAt facts scope metricId path period with
    | [ fact ] -> fact
    | other -> failtestf "expected one current %s fact at %A %A, got %d" metricId path period.Label other.Length

/// The exclusivity pack: a table takes one open run per scope, whatever
/// writer holds it.
let exclusivityTests (name: string) (factory: FactTableWriterFactory) =
    let fixtureWith (clock: unit -> DateTime) (tables: FactTableDefinition list) = factory clock tables registry

    testList $"IFactTableWriter one open run per table — {name}" [

        test "a second open of a table with an open run is refused, naming the open run" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let other =
                skuTable "sku-stock" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixtureWith (fun () -> t0) [ table; other ]

            let first = ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            match refused "second open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id)) with
            | FactTableRunInProgress(tableId, openRunId) ->
                Expect.equal (tableId, openRunId) (table.Id, first.RunId) "names the table and the open run"
            | e -> failtestf "expected FactTableRunInProgress, got %s" (FactTableWriteError.describe e)

            ok "another table is not held" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, other.Id))
            |> ignore

            ok "another scope is not held" (f.Writer.OpenRun(TestScope.resolved f.ScopeB, table.Id))
            |> ignore

            Expect.hasLength
                (ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id)))
                1
                "the refused open left no run behind"
        }

        test "a run that ends — committed, abandoned or rejected — releases the table" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixtureWith (fun () -> t0) [ table ]

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 1m "core" ] ]
            |> committed "committed"
            |> ignore

            let abandoned =
                ok "open after a commit" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            ok "abandon" (f.Writer.Abandon(TestScope.resolved f.ScopeA, abandoned.RunId, "cancelled"))
            |> ignore

            let rejected =
                ok "open after an abandon" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            ok
                "stage a bad row"
                (f.Writer.WriteRows(
                    TestScope.resolved f.ScopeA,
                    rejected.RunId,
                    [
                        {
                            (row "a" "b" 1m "c") with
                                Subject = [ "a" ]
                        }
                    ]
                ))
            |> ignore

            refused "reject" (f.Writer.Commit(TestScope.resolved f.ScopeA, rejected.RunId))
            |> ignore

            ok "open after a rejection" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            |> ignore
        }

        test "a run opened before another commit is refused rather than summarised against the wrong base" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let now = ref t0
            let f = fixtureWith (fun () -> now.Value) [ table ]

            let early =
                ok "open early" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            ok
                "stage early"
                (f.Writer.WriteRows(TestScope.resolved f.ScopeA, early.RunId, [ row "acme" "a1" 1m "core" ]))
            |> ignore

            // Past the cadence the early run no longer holds the table, so
            // another run opens and commits before it.
            now.Value <- t0.AddDays 2.0

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 2m "core" ] ]
            |> committed "the other run"
            |> ignore

            match refused "stale commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, early.RunId)) with
            | FactTableCommitConflict(_, openedAgainst, current) ->
                Expect.equal (openedAgainst, current) (0L, 1L) "the conflict names both sequences"
            | other -> failtestf "expected FactTableCommitConflict, got %A" other

            Expect.equal
                (cellFacts f.Facts f.ScopeA "revenue" [ "acme"; "a1" ] |> List.map _.Value)
                [ KernelFixtures.scalar 2m ]
                "the stale run wrote nothing"
        }

        test "a run open past the table's cadence no longer holds it" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let now = ref t0
            let f = fixtureWith (fun () -> now.Value) [ table ]

            let stale = ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            now.Value <- t0.AddHours 23.0

            refused "within the cadence" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            |> ignore

            now.Value <- t0.AddDays 2.0

            let fresh =
                ok "past the cadence" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))

            Expect.notEqual fresh.RunId stale.RunId "a new run holds the table"

            match refused "and holds it" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id)) with
            | FactTableRunInProgress(_, holder) -> Expect.equal holder fresh.RunId "the new run, not the stale one"
            | e -> failtestf "expected FactTableRunInProgress, got %s" (FactTableWriteError.describe e)
        }

        test "concurrent opens of one table admit exactly one run" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixtureWith (fun () -> t0) [ table ]

            let outcomes =
                List.init 8 (fun _ -> f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
                |> Async.Parallel
                |> Async.RunSynchronously
                |> List.ofArray

            let opened =
                outcomes
                |> List.choose (function
                    | Ok run -> Some run
                    | Error _ -> None)

            Expect.hasLength opened 1 "one open run"

            for outcome in outcomes do
                match outcome with
                | Ok _ -> ()
                | Error(FactTableRunInProgress(_, holder)) ->
                    Expect.equal holder opened.Head.RunId "every refusal names the run that won"
                | Error e -> failtestf "expected FactTableRunInProgress, got %s" (FactTableWriteError.describe e)

            Expect.hasLength (ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))) 1 "and one run recorded"
        }
    ]

/// The run-options pack: a run names the inputs it was computed from and
/// can replace one period slice, read back through point reads. Bound to
/// every writer that takes run options.
let runOptionsTests (name: string) (factory: FactTableWriterFactory) =
    let fixture (tables: FactTableDefinition list) = factory (fun () -> t0) tables registry

    let openWith (f: FactTableWriterFixture) (scope: string) (tableId: string) (options: FactTableRunOptions) =
        ok "open" (f.Writer.OpenRun(TestScope.resolved scope, tableId, options = options))

    let publish (f: FactTableWriterFixture) (scope: string) (tableId: string) options (rows: FactTableRow list) =
        let run = openWith f scope tableId options

        ok "write" (f.Writer.WriteRows(TestScope.resolved scope, run.RunId, rows))
        |> ignore

        ok "commit" (f.Writer.Commit(TestScope.resolved scope, run.RunId))

    let daily (n: int) (input: char) =
        FactTableRunOptions.none
        |> FactTableRunOptions.withInputs [ inputHash input ]
        |> FactTableRunOptions.forSlice (day n)

    testList $"IFactTableWriter run inputs and period slices — {name}" [

        test "a daily producer publishes one day per run: earlier days survive, and every fact names its input" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.AppendByRun
            let f = fixture [ table ]

            let first =
                publish f f.ScopeA table.Id (daily 1 'a') [ dayRow 1 "acme" "a1" 10m; dayRow 1 "zeta" "z1" 5m ]

            let second = publish f f.ScopeA table.Id (daily 2 'b') [ dayRow 2 "acme" "a1" 11m ]

            let third =
                publish f f.ScopeA table.Id (daily 3 'c') [ dayRow 3 "acme" "a1" 12m; dayRow 3 "zeta" "z1" 6m ]

            Expect.equal
                [ first.RowCount; second.RowCount; third.RowCount ]
                [ 2; 1; 2 ]
                "each run carries its own day only"

            // Earlier days stand, each naming the input it was computed from.
            for n, path, value, input in
                [
                    1, [ "acme"; "a1" ], 10m, 'a'
                    1, [ "zeta"; "z1" ], 5m, 'a'
                    2, [ "acme"; "a1" ], 11m, 'b'
                    3, [ "acme"; "a1" ], 12m, 'c'
                    3, [ "zeta"; "z1" ], 6m, 'c'
                ] do
                let fact = oneAt f.Facts f.ScopeA "revenue" path (day n)
                Expect.equal fact.Value (KernelFixtures.scalar value) (sprintf "day %d at %A stands" n path)

                Expect.equal
                    (InputHash.named fact.Evidence)
                    [ inputHash input ]
                    (sprintf "day %d at %A names its input" n path)

            Expect.isEmpty
                (cellAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 2))
                "a day a run did not carry is not invented"

            Expect.equal third.Change.Removed 0 "a later day withdraws nothing from an earlier one"
            Expect.equal third.Watermark.Sequence 3L "one commit per day"

            // A concurrent second run of the table is refused, never interleaved.
            let fourth = openWith f f.ScopeA table.Id (daily 4 'd')

            match
                refused
                    "a concurrent run"
                    (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = daily 4 'e'))
            with
            | FactTableRunInProgress(_, holder) -> Expect.equal holder fourth.RunId "names the open run"
            | e -> failtestf "expected FactTableRunInProgress, got %s" (FactTableWriteError.describe e)
        }

        test "within its slice a run replaces: a row it no longer carries is withdrawn, and the days outside stand" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = fixture [ table ]

            publish f f.ScopeA table.Id (daily 1 'a') [ dayRow 1 "acme" "a1" 10m; dayRow 1 "zeta" "z1" 5m ]
            |> ignore

            publish f f.ScopeA table.Id (daily 2 'b') [ dayRow 2 "acme" "a1" 11m; dayRow 2 "zeta" "z1" 7m ]
            |> ignore

            // Read before the redelivery, so every writer holds a fact for
            // the run to withdraw (a delegate holds only what was quoted).
            Expect.equal
                (oneAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 1)).Value
                (KernelFixtures.scalar 5m)
                "day one's zeta before the redelivery"

            // Day one re-delivered without zeta.
            let redelivered =
                publish f f.ScopeA table.Id (daily 1 'c') [ dayRow 1 "acme" "a1" 10m ]

            Expect.equal redelivered.Change.Removed 1 "the slice's dropped row is removed"
            Expect.equal redelivered.Change.Unchanged 1 "and its kept row is unchanged"
            Expect.equal redelivered.Change.New 0 "counted over the slice only"

            match (oneAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 1)).Value with
            | Absent reason -> Expect.stringContains reason "removed by fact-table run" "withdrawn by the run"
            | other -> failtestf "expected day one's zeta withdrawn, got %A" other

            Expect.equal
                (oneAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 2)).Value
                (KernelFixtures.scalar 7m)
                "the day outside the slice stands"

            let a1 = oneAt f.Facts f.ScopeA "revenue" [ "acme"; "a1" ] (day 1)
            Expect.equal a1.Value (KernelFixtures.scalar 10m) "the kept row's value"

            Expect.equal
                (InputHash.named a1.Evidence)
                [ inputHash 'c' ]
                "re-derived from the new delivery, it names that delivery"
        }

        test "no options, or none, writes exactly what an unmarked run writes (GP 11)" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.AppendByRun FactTableRequirement.Required

            let f = fixture [ table ]
            let rows = [ row "acme" "a1" 10m "core"; row "zeta" "z1" 5m "edge" ]

            runOf f.Writer f.ScopeA table.Id [ rows ] |> committed "unmarked" |> ignore
            publish f f.ScopeB table.Id FactTableRunOptions.none rows |> ignore

            let written (scope: string) = [
                for metricId in [ "revenue"; "segment" ] do
                    for path in [ [ "acme"; "a1" ]; [ "zeta"; "z1" ] ] do
                        for fact in cellFacts f.Facts scope metricId path ->
                            fact.Value, fact.Method, fact.Evidence.InputHashes.Length
            ]

            let unmarked = written f.ScopeA
            Expect.hasLength unmarked 4 "one fact per cell (the comparison below is not vacuous)"
            Expect.equal (written f.ScopeB) unmarked "the same facts, naming no input"

            for _, _, hashes in unmarked do
                Expect.equal hashes 2 "a value hash and the run's watermark, and nothing else"
        }

        test "a row outside the run's slice rejects the run, naming the row, and writes nothing" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = fixture [ table ]

            let run = openWith f f.ScopeA table.Id (daily 1 'a')

            ok
                "write"
                (f.Writer.WriteRows(
                    TestScope.resolved f.ScopeA,
                    run.RunId,
                    [ dayRow 1 "acme" "a1" 1m; dayRow 2 "acme" "a1" 2m ]
                ))
            |> ignore

            match refused "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, run.RunId)) with
            | FactTableRowsRejected(_, [ defect ]) ->
                Expect.equal defect.Position 1 "the second row"
                Expect.stringContains defect.Problem "outside the run's slice" "says why"
            | e -> failtestf "expected one rejected row, got %s" (FactTableWriteError.describe e)

            Expect.isEmpty (cellFacts f.Facts f.ScopeA "revenue" [ "acme"; "a1" ]) "nothing written"
        }

        test "a slice that would split a committed row refuses the run and leaves the table as it was" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let f = fixture [ table ]

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 10m "core" ] ]
            |> committed "a monthly row"
            |> ignore

            let run =
                openWith f f.ScopeA table.Id (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 3))

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, run.RunId, [ dayRow 3 "acme" "a1" 1m ]))
            |> ignore

            match refused "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, run.RunId)) with
            | FactTableRunOptionsRefused(tableId, reason) ->
                Expect.equal tableId table.Id "names the table"
                Expect.stringContains reason "splits 1 committed row" "says why"
            | e -> failtestf "expected FactTableRunOptionsRefused, got %s" (FactTableWriteError.describe e)

            Expect.equal
                (cellFacts f.Facts f.ScopeA "revenue" [ "acme"; "a1" ] |> List.map _.Value)
                [ KernelFixtures.scalar 10m ]
                "the committed row stands"

            ok "the refused run released the table" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            |> ignore
        }

        test "options a writer cannot honour are refused at open, and the table is not held" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = fixture [ table ]

            let refusedWith (options: FactTableRunOptions) (expected: string) =
                match refused "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = options)) with
                | FactTableRunOptionsRefused(tableId, reason) ->
                    Expect.equal tableId table.Id "names the table"
                    Expect.stringContains reason expected "says why"
                | e -> failtestf "expected FactTableRunOptionsRefused, got %s" (FactTableWriteError.describe e)

            refusedWith
                (FactTableRunOptions.none |> FactTableRunOptions.withInputs [ String('a', 64) ])
                "not a content hash"

            refusedWith
                (FactTableRunOptions.none |> FactTableRunOptions.withInputs [ "sha256:XYZ" ])
                "not a content hash"

            refusedWith
                (FactTableRunOptions.none
                 |> FactTableRunOptions.forSlice { day 2 with To = (day 2).From })
                "not a half-open extent"

            refusedWith (daily 1 'a' |> FactTableRunOptions.withDelivery " ") "the delivery is blank"

            refusedWith
                (daily 1 'a' |> FactTableRunOptions.withDelivery "daily\nreport")
                "the delivery carries a control character"

            Expect.isEmpty (ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))) "no run was opened"

            ok "the table is free" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = daily 1 'a'))
            |> ignore
        }

        test "a declared delivery rides the run's record through its commit, and enters no fact" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = fixture [ table ]
            let named = daily 1 'a' |> FactTableRunOptions.withDelivery "daily"

            let opened = openWith f f.ScopeA table.Id named
            Expect.equal opened.Options.Delivery (Some "daily") "OpenRun returns the record with the delivery"

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, opened.RunId, [ dayRow 1 "acme" "a1" 10m ]))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, opened.RunId))
            |> ignore

            let recorded =
                ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))
                |> List.exactlyOne

            Expect.equal recorded.Options.Delivery (Some "daily") "a commit observer reads it from the record"

            Expect.equal
                (FactTableRunOptions.ofRun recorded.Options)
                (match FactTableRunOptions.normalise named with
                 | Ok kept -> kept
                 | Error reason -> failtestf "normalise: %s" reason)
                "and the fact tier reads back the options as declared"

            publish f f.ScopeB table.Id (daily 1 'a') [ dayRow 1 "acme" "a1" 10m ] |> ignore

            let evidence scope =
                cellFacts f.Facts scope "revenue" [ "acme"; "a1" ]
                |> List.map (fun fact -> fact.Value, fact.Evidence.InputHashes)

            Expect.equal (evidence f.ScopeA) (evidence f.ScopeB) "the same facts as the run without it"
        }
    ]

/// The run-record pack: what a run declared when it was opened rides its
/// RECORD, so a commit observer reads a run's inputs and method from `Runs`
/// or `Status` alone. Bound to every writer, the delegate writer included (a
/// period slice is pinned on every writer in `runOptionsTests`).
let runRecordTests (name: string) (factory: FactTableWriterFactory) =
    let declared =
        FactTableRunOptions.none
        |> FactTableRunOptions.withInputs [ inputHash 'b'; inputHash 'a'; inputHash 'b' ]
        |> FactTableRunOptions.withMethod (DeclaredMethod.create "sales.derive" "v1")

    // What the record keeps: the inputs once each, in ordinal order.
    let kept: RunOptions = {
        RunOptions.Inputs = [ inputHash 'a'; inputHash 'b' ]
        RunOptions.Slice = None
        RunOptions.Method =
            Some {
                RunMethod.MethodId = "sales.derive"
                RunMethod.MethodVersion = "v1"
            }
        RunOptions.History = false
        RunOptions.Delivery = None
    }

    testList $"IFactTableWriter run record carries its options — {name}" [

        test "a run opened as a history load commits as any other, and its record keeps the mark" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = factory (fun () -> t0) [ table ] registry

            let loaded =
                FactTableRunOptions.none
                |> FactTableRunOptions.forSlice (day 1)
                |> FactTableRunOptions.asHistory

            let opened =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = loaded))

            Expect.isTrue opened.Options.History "OpenRun returns the record with the mark"

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, opened.RunId, [ dayRow 1 "acme" "a1" 10m ]))
            |> ignore

            let commit =
                ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, opened.RunId))

            Expect.equal commit.RowCount 1 "committed as any other run"

            let recorded =
                ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))
                |> List.exactlyOne

            Expect.isTrue recorded.Options.History "a commit observer reads the mark from the record"
            Expect.isTrue (FactTableRunOptions.ofRun recorded.Options).History "and the fact tier reads it back"
        }


        test "OpenRun, Runs and Status return the options the run was opened with, before and after the commit" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = factory (fun () -> t0) [ table ] registry

            let opened =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = declared))

            Expect.equal opened.Options kept "OpenRun returns the record with its options"
            Expect.equal opened.RecordVersion FactTableRunRecord.CurrentVersion "in the current record format"

            let open' =
                ok "runs while open" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))
                |> List.exactlyOne

            Expect.equal open'.Options kept "the open run's record carries them"

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, opened.RunId, [ dayRow 1 "acme" "a1" 10m ]))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, opened.RunId))
            |> ignore

            let committedRun =
                ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))
                |> List.exactlyOne

            match committedRun.Status with
            | FactTableRunStatus.Committed _ -> ()
            | other -> failtestf "expected a committed run, got %A" other

            Expect.equal committedRun.Options kept "a commit observer reads the options from the record"

            let status = ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))

            Expect.equal
                (status.LatestRun |> Option.map _.Options)
                (Some kept)
                "and the table's status carries them on its latest run"
        }

        test "a run opened with no options records RunOptions.empty" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = factory (fun () -> t0) [ table ] registry

            let opened = ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id))
            Expect.equal opened.Options RunOptions.empty "no options"

            let recorded =
                ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, table.Id))
                |> List.exactlyOne

            Expect.equal recorded.Options RunOptions.empty "and the record says so"
        }

        test "every fact the run commits names the inputs and the method its record carries" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = factory (fun () -> t0) [ table ] registry

            let opened =
                ok "open" (f.Writer.OpenRun(TestScope.resolved f.ScopeA, table.Id, options = declared))

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, opened.RunId, [ dayRow 1 "acme" "a1" 10m ]))
            |> ignore

            ok "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, opened.RunId))
            |> ignore

            let fact =
                f.Facts.Query(
                    TestScope.resolved f.ScopeA,
                    {
                        FactQuery.all with
                            Metric = Some(MetricRef "revenue")
                            Subject =
                                Some {
                                    Hierarchy = "products"
                                    Path = [ "acme"; "a1" ]
                                }
                    }
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.exactlyOne

            for input in kept.Inputs do
                Expect.contains (InputHash.named fact.Evidence) input "the fact names every declared input"

            Expect.equal
                (DeclaredMethod.ofEvidence fact.Evidence)
                (Some(DeclaredMethod.create "sales.derive" "v1"))
                "the fact names the declared method"
        }
    ]



/// A writer that records the provenance each `OpenRun` is handed — what a
/// decorator is bound over.
type private RecordingWriter() =
    let seen =
        System.Collections.Concurrent.ConcurrentQueue<FactTableRunProvenance option>()

    let seenOptions =
        System.Collections.Concurrent.ConcurrentQueue<FactTableRunOptions option>()

    let unused () =
        async.Return(Error(FactTableStorageFailure "the recording writer answers OpenRun only"))

    member _.Seen = List.ofSeq seen
    member _.SeenOptions = List.ofSeq seenOptions

    interface IFactTableWriter with
        member _.OpenRun(_, tableId, ?provenance, ?options) = async {
            seen.Enqueue provenance
            seenOptions.Enqueue options

            return Ok(FactTableRun.opened tableId "recorded" 1 t0 0L RunOptions.empty)
        }

        member _.WriteRows(_, _, _) = unused ()
        member _.Commit(_, _) = unused ()
        member _.Abandon(_, _, _) = unused ()
        member _.Runs(_, _) = unused ()
        member _.Status(_, _) = unused ()

/// The decorator pack: a decorator hands the writer it decorates the
/// provenance it was handed, untouched.
let decoratorTests (name: string) (decorate: IFactTableWriter -> IFactTableWriter) =
    testList $"IFactTableWriter decorator — {name}" [

        test "a decorator passes the provenance through untouched" {
            let recorder = RecordingWriter()
            let writer = decorate recorder

            let imported =
                ImportedRun [
                    importOrigin "acme" (Some "withdrawn: acme left") [
                        importedCell "acme" "a1" "revenue" (Disclosure.Restricted "pricing")
                    ]
                ]

            ok "unmarked" (writer.OpenRun(TestScope.resolved "scope", "sku-sales"))
            |> ignore

            ok "computed" (writer.OpenRun(TestScope.resolved "scope", "sku-sales", ComputedRun))
            |> ignore

            ok "imported" (writer.OpenRun(TestScope.resolved "scope", "sku-sales", imported))
            |> ignore

            Expect.equal
                recorder.Seen
                [ None; Some ComputedRun; Some imported ]
                "each provenance reached the inner writer as it was handed over; an omitted one stayed omitted"
        }

        test "a decorator passes the run options through untouched (Phases 994 and 1040)" {
            let recorder = RecordingWriter()
            let writer = decorate recorder

            let options =
                FactTableRunOptions.none
                |> FactTableRunOptions.withInputs [ inputHash 'a' ]
                |> FactTableRunOptions.forSlice (day 1)
                |> FactTableRunOptions.withMethod (DeclaredMethod.create "sales.derive" "v1")

            ok "unmarked" (writer.OpenRun(TestScope.resolved "scope", "sku-sales"))
            |> ignore

            ok "none" (writer.OpenRun(TestScope.resolved "scope", "sku-sales", options = FactTableRunOptions.none))
            |> ignore

            ok "declared" (writer.OpenRun(TestScope.resolved "scope", "sku-sales", ComputedRun, options))
            |> ignore

            Expect.equal
                recorder.SeenOptions
                [ None; Some FactTableRunOptions.none; Some options ]
                "each option set reached the inner writer as it was handed over; an omitted one stayed omitted"

            Expect.equal recorder.Seen [ None; None; Some ComputedRun ] "and the provenance beside it"
        }
    ]

/// A notification channel that drops everything — what the notifying
/// decorator is bound over when nothing reads its notices.
type private NullChannel() =
    interface INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()

/// The browse notice decorator (`FactBrowseHandler.notifyingWriter`), over a
/// channel nobody reads.
let notifying: IFactTableWriter -> IFactTableWriter =
    FactBrowseHandler.notifyingWriter (NullChannel())

/// The notifying decorator over the default writer, as a factory.
let notifyingWriterFactory: FactTableWriterFactory =
    fun clock tables metrics ->
        let fixture = defaultWriterFactory clock tables metrics

        {
            fixture with
                Writer = notifying fixture.Writer
        }

/// The delegate writer holding every declared table over `storage`, read
/// through the delegated store over `inner`, auditing to `events`.
let private delegateWorldWith
    (storage: IBlobStorage)
    (inner: IFactStore)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (tables: FactTableDefinition list)
    (metrics: IMetricRegistry)
    =
    let tableRegistry =
        FactTableRegistry.build
            (tables
             |> List.map (fun t -> {
                 FactTableRegistration.Module = "sales"
                 Definition = t
             }))
            [ BindAllFactTables DelegateFact.Destination ]

    let delegates =
        match DelegateFacts.resolve tableRegistry (Some metrics) (tables |> List.map _.Id) with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let store =
        DelegatedFactStore.create inner storage delegates (Some metrics) clock :> IFactStore

    let fixture = {
        Writer =
            DelegatedFactStore.writer
                None
                storage
                events
                tableRegistry
                (Some metrics)
                delegates
                (fun () -> Some store)
                clock
        Facts = store
        ScopeA = newScope ()
        ScopeB = newScope ()
    }

    fixture

/// The delegate writer holding every declared table over `storage`, read
/// through the delegated store over a `BlobFactStore` on `innerStorage`,
/// auditing to `events`; and that inner store.
let private delegateWorldOver
    (storage: IBlobStorage)
    (innerStorage: IBlobStorage)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (tables: FactTableDefinition list)
    (metrics: IMetricRegistry)
    =
    let inner = BlobFactStore.createWithRegistry innerStorage events (Some metrics)
    delegateWorldWith storage inner events clock tables metrics, inner

/// The delegate writer holding every declared table over `storage`, read
/// through the delegated store over a `BlobFactStore` on the same storage,
/// and that inner store.
let private delegateWorldOn
    (storage: IBlobStorage)
    (clock: unit -> DateTime)
    (tables: FactTableDefinition list)
    (metrics: IMetricRegistry)
    =
    delegateWorldOver storage storage (InMemoryEventStore.InMemoryEventStore()) clock tables metrics

/// The delegate writer holding every declared table over `storage`, read
/// through the delegated store over a `BlobFactStore`.
let delegateWriterOn (storage: IBlobStorage) : FactTableWriterFactory =
    fun clock tables metrics -> delegateWorldOn storage clock tables metrics |> fst

/// The delegate writer holding every declared table, read through the
/// delegated store over a `BlobFactStore`.
let delegateWriterFactory: FactTableWriterFactory =
    fun clock tables metrics -> delegateWriterOn (InMemoryBlobStorage.InMemoryBlobStorage()) clock tables metrics

/// The notifying decorator over the delegate writer, as a factory.
let notifyingDelegateWriterFactory: FactTableWriterFactory =
    fun clock tables metrics ->
        let fixture = delegateWriterFactory clock tables metrics

        {
            fixture with
                Writer = notifying fixture.Writer
        }

/// The delegate writer as a decorator: a table it does not hold is handed
/// to the writer it decorates.
let delegatePassThrough (inner: IFactTableWriter) : IFactTableWriter =
    DelegatedFactStore.writer
        (Some inner)
        (InMemoryBlobStorage.InMemoryBlobStorage())
        (InMemoryEventStore.InMemoryEventStore())
        FactTableRegistry.empty
        None
        []
        (fun () -> None)
        (fun () -> t0)

// ─── Two writers, one delegated table ────────────────────────────────
//
// Two writer instances, each with its own caches, over ONE blob store: two
// replicas of a host. A run past its table's cadence no longer holds the
// table, so a second run opens beside it, and the two commits race. The
// race is made deterministic by a storage decorator in front of the first
// writer only: its first write the test picks waits there until the second
// writer's whole commit is done. Bound to every in-process binding that
// offers a conditional write.

/// The storage one writer reaches through: the first write whose name
/// `pauseAt` picks waits, before it reaches `inner`, until `Release`.
type private PausingStorage(inner: IBlobStorage, pauseAt: string -> bool) =
    let conditional = inner :?> IConditionalBlobStorage
    let gate = obj ()
    let mutable armed = true

    let reached =
        Threading.Tasks.TaskCompletionSource<unit>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        Threading.Tasks.TaskCompletionSource<unit>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

    let hold (name: string) = async {
        let first =
            lock gate (fun () ->
                if armed && pauseAt name then
                    armed <- false
                    true
                else
                    false)

        if first then
            reached.TrySetResult() |> ignore
            do! Async.AwaitTask release.Task
    }

    /// Completes when the paused write has been reached.
    member _.Reached = reached.Task :> Threading.Tasks.Task
    member _.Release() = release.TrySetResult() |> ignore

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            conditional.DownloadWithETag(container, blobName)

        member _.UploadWithETag(container, blobName, content, condition) = async {
            do! hold blobName
            return! conditional.UploadWithETag(container, blobName, content, condition)
        }

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            do! hold blobName
            return! inner.Upload(container, blobName, content)
        }

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// What a scripted store does with one call.
type private Scripted =
    /// Passes the call on.
    | Pass
    /// Fails it, and applies nothing.
    | Fail
    /// Applies a write, then answers that its precondition failed: a retried
    /// request after a timeout the store had already applied.
    | AppliedThenMismatch
    /// Applies a write, then answers a failure: a timeout after the store
    /// applied it.
    | AppliedThenFailed

/// The storage one writer reaches through, with chosen calls failed:
/// `script` is asked with the call ("read", "write", "delete") and the name.
type private ScriptedStorage(inner: IBlobStorage, script: string -> string -> Scripted) =
    let conditional = inner :?> IConditionalBlobStorage

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            match script "read" blobName with
            | Pass -> conditional.DownloadWithETag(container, blobName)
            | _ -> async.Return(Error "scripted read failure")

        member _.UploadWithETag(container, blobName, content, condition) = async {
            match script "write" blobName with
            | Pass -> return! conditional.UploadWithETag(container, blobName, content, condition)
            | Fail -> return Error(ConditionalWriteFailure "scripted write failure")
            | AppliedThenMismatch ->
                let! _ = conditional.UploadWithETag(container, blobName, content, condition)
                return Error(ETagMismatch None)
            | AppliedThenFailed ->
                let! _ = conditional.UploadWithETag(container, blobName, content, condition)
                return Error(ConditionalWriteFailure "scripted timeout")
        }

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            match script "write" blobName with
            | Pass -> return! inner.Upload(container, blobName, content)
            | Fail -> return Error "scripted write failure"
            | _ ->
                let! _ = inner.Upload(container, blobName, content)
                return Error "scripted timeout"
        }

        member _.Download(container, blobName) =
            match script "read" blobName with
            | Pass -> inner.Download(container, blobName)
            | _ -> async.Return(Error "scripted read failure")

        member _.Delete(container, blobName) =
            match script "delete" blobName with
            | Pass -> inner.Delete(container, blobName)
            | _ -> async.Return(Error "scripted delete failure")

        member _.List(container, listPrefix) = inner.List(container, listPrefix)

        // A failed existence check answers false, as the cloud bindings do.
        member _.Exists(container, blobName) =
            match script "exists" blobName with
            | Pass -> inner.Exists(container, blobName)
            | _ -> async.Return false

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// A store without conditional writes, with chosen calls failed: `script` is
/// asked with the call ("read", "exists", "write") and the name. Counts the
/// writes issued under each name.
type private PlainScriptedStorage(inner: IBlobStorage, script: string -> string -> Scripted) =
    let writes = Collections.Concurrent.ConcurrentDictionary<string, int>()

    /// The writes issued under `name`, answered or not.
    member _.Writes(name: string) =
        match writes.TryGetValue name with
        | true, n -> n
        | _ -> 0

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            writes.AddOrUpdate(blobName, 1, (fun _ n -> n + 1)) |> ignore

            match script "write" blobName with
            | Pass -> return! inner.Upload(container, blobName, content)
            | Fail -> return Error "scripted write failure"
            | _ ->
                let! _ = inner.Upload(container, blobName, content)
                return Error "scripted timeout"
        }

        member _.Download(container, blobName) =
            match script "read" blobName with
            | Pass -> inner.Download(container, blobName)
            | _ -> async.Return(Error "scripted read failure")

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)

        member _.Exists(container, blobName) =
            match script "exists" blobName with
            | Pass -> inner.Exists(container, blobName)
            | _ -> async.Return false

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// A decorator a writer reaches a store through, counting the calls that
/// reach its conditional members, and saying what the store it wraps says
/// about conditional writes.
type private ConditionalCallCount(inner: IBlobStorage) =
    let mutable calls = 0

    let conditional () =
        Threading.Interlocked.Increment(&calls) |> ignore
        inner :?> IConditionalBlobStorage

    /// The calls that reached the conditional members.
    member _.Calls = calls

    interface IConditionalWriteCapability with
        member _.HonoursConditionalWrites = (ConditionalBlobStorage.tryOf inner).IsSome

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            conditional().DownloadWithETag(container, blobName)

        member _.UploadWithETag(container, blobName, content, condition) =
            conditional().UploadWithETag(container, blobName, content, condition)

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// The resilient decorator over `inner`, retrying nothing.
let private resilient (inner: IBlobStorage) =
    ResilientBlobStorage.ResilientBlobStorage(inner, TransientFault.TransientFaultPolicy.identity) :> IBlobStorage

/// The encrypting decorator over `inner`, with one key for every scope.
let private encrypting (inner: IBlobStorage) =
    let key: EncryptionTypes.EncryptionKey = {
        KeyId = "shop/v1"
        Material = Array.init 32 byte
    }

    let resolver =
        { new BlobEncryption.IBlobEncryptionKeyResolver with
            member _.ResolveKey _ = async.Return key

            member _.ResolveKeyById keyId =
                async.Return(
                    if keyId = key.KeyId then
                        Ok key
                    else
                        Error(EncryptionTypes.KeyResolutionError.KeyNotFound keyId)
                )
        }

    EncryptedBlobStorage.EncryptedBlobStorage(inner, resolver) :> IBlobStorage

/// A store without conditional writes.
let private plainStore () =
    PlainScriptedStorage(InMemoryBlobStorage.InMemoryBlobStorage(), (fun _ _ -> Pass)) :> IBlobStorage

/// Whether the stores a host builds take conditional writes, as the writers
/// and the run claim ask it.
let conditionalWriteCapabilityTests =
    let inMemory () =
        InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage

    testList "IFactTableWriter — whether a store takes conditional writes" [
        for name, storeOf, honours in
            [
                "the in-memory store", inMemory, true
                "a store without conditional writes", plainStore, false
                "the resilient decorator over the in-memory store", (inMemory >> resilient), true
                "the resilient decorator over a store without them", (plainStore >> resilient), false
                "the encrypting decorator over the in-memory store", (inMemory >> encrypting), true
                "the encrypting decorator over a store without them", (plainStore >> encrypting), false
                "the encrypting decorator over the resilient one over a store without them",
                (plainStore >> resilient >> encrypting),
                false
                "a store that offers them and says nothing more",
                (fun () -> ScriptedStorage(inMemory (), (fun _ _ -> Pass)) :> IBlobStorage),
                true
            ] do
            test (sprintf "%s %s" name (if honours then "takes them" else "takes none")) {
                Expect.equal
                    (ConditionalBlobStorage.tryOf (storeOf ())).IsSome
                    honours
                    "the one answer the writers and the run claim take"
            }
    ]

/// The storage one writer reaches through: the first write whose name `pick`
/// chooses is applied, then held until `Release`, then answered as failed:
/// a write the store applied whose answer reaches the writer late.
type private HoldingStorage(inner: IBlobStorage, pick: string -> bool) =
    let conditional = inner :?> IConditionalBlobStorage
    let gate = obj ()
    let mutable armed = true

    let reached =
        Threading.Tasks.TaskCompletionSource<unit>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        Threading.Tasks.TaskCompletionSource<unit>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

    let take (name: string) =
        lock gate (fun () ->
            if armed && pick name then
                armed <- false
                true
            else
                false)

    let held () = async {
        reached.TrySetResult() |> ignore
        do! Async.AwaitTask release.Task
    }

    /// Completes when the held write has been applied.
    member _.Reached = reached.Task :> Threading.Tasks.Task
    member _.Release() = release.TrySetResult() |> ignore

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            conditional.DownloadWithETag(container, blobName)

        member _.UploadWithETag(container, blobName, content, condition) = async {
            if take blobName then
                let! _ = conditional.UploadWithETag(container, blobName, content, condition)
                do! held ()
                return Error(ConditionalWriteFailure "the answer was lost")
            else
                return! conditional.UploadWithETag(container, blobName, content, condition)
        }

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            if take blobName then
                let! _ = inner.Upload(container, blobName, content)
                do! held ()
                return Error "the answer was lost"
            else
                return! inner.Upload(container, blobName, content)
        }

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// The storage one writer reaches through: the first plain write whose name
/// `pick` chooses is answered as failed now and reaches the store only at
/// `ApplyLate`: a request a retry layer sends again after its timeout.
type private LateStorage(inner: IBlobStorage, pick: string -> bool) =
    let conditional = inner :?> IConditionalBlobStorage
    let gate = obj ()
    let mutable armed = true
    let late = ResizeArray<unit -> unit>()

    /// The writes held back.
    member _.Held = lock gate (fun () -> late.Count)

    /// Apply every write held back.
    member _.ApplyLate() =
        let pending = lock gate (fun () -> List.ofSeq late)

        for apply in pending do
            apply ()

        lock gate late.Clear

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            conditional.DownloadWithETag(container, blobName)

        member _.UploadWithETag(container, blobName, content, condition) =
            conditional.UploadWithETag(container, blobName, content, condition)

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            let delayed =
                lock gate (fun () ->
                    if armed && pick blobName then
                        armed <- false

                        late.Add(fun () ->
                            inner.Upload(container, blobName, Array.copy content)
                            |> Async.RunSynchronously
                            |> ignore)

                        true
                    else
                        false)

            if delayed then
                return Error "the request timed out"
            else
                return! inner.Upload(container, blobName, content)
        }

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// The first `n` calls `pick` chooses answered `scripted`, every other call
/// passed on.
let private scriptedFirst (n: int) (pick: string -> string -> bool) (scripted: Scripted) =
    let gate = obj ()
    let mutable left = n

    fun (call: string) (name: string) ->
        lock gate (fun () ->
            if left > 0 && pick call name then
                left <- left - 1
                scripted
            else
                Pass)

/// The in-process blob bindings that offer a conditional write.
let private conditionalBindings: (string * (unit -> IBlobStorage * (unit -> unit))) list = [
    "in-memory", (fun () -> InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage, ignore)
    "local file",
    (fun () ->
        let dir = ToolUp.Platform.Testing.TempDir.create "race"
        LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage, (fun () -> (dir :> IDisposable).Dispose()))
]

// ─── The schedule explorer ───────────────────────────────────────────
//
// Writer calls on one delegated table, each an actor, against one store that
// parks every call an actor makes until the explorer grants it. The explorer
// chooses the parked call that goes next, and how the store answers it, from
// a seeded random source, so a seed replays exactly: an actor has at most one
// call parked at a time (the scenario keeps every parallel read of a commit
// to one element, and a second parked call fails the schedule), and after a
// grant the explorer waits for that actor to park again or finish before it
// chooses again. A failing schedule names its seed and prints its trace.

/// How the explorer's store mints an etag.
type private EtagMinting =
    /// From the content, as the in-memory, local-file and S3 bindings do: a
    /// write of the same bytes keeps the etag.
    | ContentHash
    /// A new etag on every write, as the Azure and GCS bindings do.
    | EveryWrite

/// How the explorer's store answers one parked call.
type private Answer =
    /// As the store does.
    | Go
    /// Applies a write, then answers a failure: a timeout after the store
    /// applied it.
    | AppliedButFailed
    /// Fails, and applies nothing.
    | Failed
    /// Answers a failure now; the write may still be applied at a later step
    /// (a conditional one only if its condition holds then), or never.
    | Late
    /// Throws.
    | Thrown
    /// Cancels the actor: its handlers do not run.
    | Cancelled
    /// Never answers: the actor stops there.
    | Stopped

/// The faults a write may meet, and a read.
let private writeFaults = [| AppliedButFailed; Failed; Late; Thrown; Cancelled; Stopped |]

let private readFaults = [| Failed; Thrown; Cancelled; Stopped |]

/// Faults the explorer injects into one schedule, at most.
[<Literal>]
let private ExploreFaults = 3

/// The steps a schedule's faults are drawn from, uniformly: a fault falls
/// on a call late in a schedule as often as on one early, and a schedule
/// shorter than this meets fewer faults, or none.
[<Literal>]
let private ExploreFaultSpan = 90

/// Steps a schedule may take before it is failed as not finishing.
[<Literal>]
let private ExploreSteps = 4000

/// What the race tests read of a table's head, whichever writer wrote it.
type private RaceHead = {
    RunId: string
    Sequence: int64
    Commit: FactTableCommit
    /// Unique to each write of the head; `null` where the writer keeps none.
    Stamp: string
    SettledFrom: int64 option
}

/// Where a writer keeps what the race tests look at, by name.
type private RaceLayout = {
    /// A table's head.
    HeadName: string -> string
    /// A run's record.
    RecordName: string -> string
    /// A table's commit intent.
    IntentName: string -> string
    /// Where a run's staged rows sit.
    StagedPrefix: string -> string
    /// The prefix of the blobs a commit writes first, under its sequence.
    ChunkPrefix: string
    /// The areas under `<root><area>/<table>/` whose names lead with the
    /// sequence that wrote them.
    Areas: string list
    /// The head, from its bytes.
    HeadOf: byte[] -> RaceHead option
}

/// The default writer's head as stored, as far as the race tests read it.
type private DefaultHeadView = {
    Sequence: int64
    RunId: string
    Commit: FactTableCommit
    Stamp: string
    SettledFrom: int64 option
}

let private defaultRaceLayout: RaceLayout =
    let root = "_fact-tables/"

    {
        HeadName = sprintf "%shead/%s.json" root
        RecordName = sprintf "%sruns/%s.json" root
        IntentName = sprintf "%scommitting/%s.json" root
        StagedPrefix = sprintf "%srows/%s/" root
        ChunkPrefix = root + "periods/"
        Areas = [ "periods"; "index" ]
        HeadOf =
            fun bytes ->
                match FactTableBlobIo.deserialize<DefaultHeadView> "head" bytes with
                | Ok head when not (isNull (box head)) ->
                    Some {
                        RunId = head.RunId
                        Sequence = head.Sequence
                        Commit = head.Commit
                        Stamp = head.Stamp
                        SettledFrom = head.SettledFrom
                    }
                | _ -> None
    }

let private delegatedRaceLayout: RaceLayout =
    let root = "_delegate-tables/"

    {
        HeadName = sprintf "%sheads/%s.json" root
        RecordName = sprintf "%sruns/%s.json" root
        IntentName = sprintf "%scommitting/%s.json" root
        StagedPrefix = sprintf "%sstaged/%s/" root
        ChunkPrefix = root + "chunks/"
        Areas = [ "chunks"; "index"; "commits" ]
        HeadOf =
            fun bytes ->
                match FactTableBlobIo.deserialize<DelegatePeriodHead> "head" bytes with
                | Ok head when not (isNull (box head)) ->
                    Some {
                        RunId = head.Current.Run.RunId
                        Sequence = head.Current.Commit.Watermark.Sequence
                        Commit = head.Current.Commit
                        Stamp = head.Stamp
                        SettledFrom = head.SettledFrom
                    }
                | _ -> None
    }

/// A writer the race tests run: where it keeps its tables, and a world of it
/// over a storage, read through a `BlobFactStore` on the same storage (`On`)
/// or on another (`Over`), each answering that store too, or read through a
/// given fact store (`With`). The cases that read what only the delegated
/// writer keeps run where `Delegated` is set.
type private RaceWriter = {
    Name: string
    Delegated: bool
    Layout: RaceLayout
    Root: string
    On:
        IBlobStorage
            -> (unit -> DateTime)
            -> FactTableDefinition list
            -> IMetricRegistry
            -> FactTableWriterFixture * IFactStore
    Over:
        IBlobStorage
            -> IBlobStorage
            -> IEventStore
            -> (unit -> DateTime)
            -> FactTableDefinition list
            -> IMetricRegistry
            -> FactTableWriterFixture * IFactStore
    With:
        IBlobStorage
            -> IFactStore
            -> IEventStore
            -> (unit -> DateTime)
            -> FactTableDefinition list
            -> IMetricRegistry
            -> FactTableWriterFixture
}

/// The delegated writer, as the race tests run it.
let private delegatedRaceWriter = {
    Name = "DelegateTableWriter"
    Delegated = true
    Layout = delegatedRaceLayout
    Root = "_delegate-tables/"
    On = delegateWorldOn
    Over = delegateWorldOver
    With = delegateWorldWith
}

/// The default writer holding every declared table over `storage`, its
/// facts in `facts`, auditing to `events`.
let private defaultWorldWith
    (storage: IBlobStorage)
    (facts: IFactStore)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (tables: FactTableDefinition list)
    (metrics: IMetricRegistry)
    : FactTableWriterFixture =
    let tableRegistry =
        FactTableRegistry.build
            (tables
             |> List.map (fun t -> {
                 FactTableRegistration.Module = "sales"
                 Definition = t
             }))
            bindAll

    {
        Writer = DefaultFactTableWriter.createWithClock facts storage events tableRegistry (Some metrics) clock
        Facts = facts
        ScopeA = newScope ()
        ScopeB = newScope ()
    }

/// The default writer, as the race tests run it: its facts in a
/// `BlobFactStore`, which is also the store the tests read.
let private defaultRaceWriter = {
    Name = "DefaultFactTableWriter"
    Delegated = false
    Layout = defaultRaceLayout
    Root = "_fact-tables/"
    On =
        fun storage clock tables metrics ->
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let facts = BlobFactStore.createWithRegistry storage events (Some metrics)
            defaultWorldWith storage facts events clock tables metrics, facts
    Over =
        fun storage innerStorage events clock tables metrics ->
            let facts = BlobFactStore.createWithRegistry innerStorage events (Some metrics)
            defaultWorldWith storage facts events clock tables metrics, facts
    With = defaultWorldWith
}

/// How long an actor may run without parking or finishing.
let private ExploreWatchdog = TimeSpan.FromSeconds 10.0

/// The store the explorer schedules, and the scheduler. A call made outside
/// any actor (the set-up, the recovery, the checks) is never parked.
type private Explorer(seed: int, minting: EtagMinting, layout: RaceLayout, tableRoot: string, tableId: string) =
    let rng = Random(seed)
    let gate = obj ()
    let blobs = Collections.Generic.Dictionary<string, byte[] * string>()
    let mutable written = 0L
    let actor = Threading.AsyncLocal<string>()
    let running = Collections.Generic.HashSet<string>()

    // The steps whose granted call meets a fault.
    let faultSteps =
        Set.ofList [ for _ in 1..ExploreFaults -> 1 + rng.Next ExploreFaultSpan ]

    let parked =
        Collections.Generic.SortedDictionary<string, string * string * Threading.Tasks.TaskCompletionSource<Answer>>(
            StringComparer.Ordinal
        )

    let cancels =
        Collections.Generic.Dictionary<string, Threading.CancellationTokenSource>()

    let late = ResizeArray<string * (unit -> unit)>()
    let trace = ResizeArray<string>()
    let violations = ResizeArray<string>()
    let mutable faults = 0
    let mutable lateInPlay = false
    let mutable stoppedOrCancelled = false
    let mutable reclaimFaulted = false
    let mutable sealedSequences: Set<int64> = Set.empty
    let mutable headSequence: int64 option = None
    let applied = ResizeArray<string * int64>()

    let key (container: string) (name: string) = container + "\n" + name
    let headName = layout.HeadName tableId

    /// The sequence a name of the table's commit areas is written at.
    let sequenceOf (name: string) =
        layout.Areas
        |> List.tryPick (fun area ->
            let prefix = sprintf "%s%s/%s/" tableRoot area tableId

            if name.StartsWith(prefix, StringComparison.Ordinal) then
                let digits =
                    name.Substring(prefix.Length)
                    |> Seq.takeWhile Char.IsDigit
                    |> Array.ofSeq
                    |> String

                match Int64.TryParse digits with
                | true, n -> Some n
                | _ -> None
            else
                None)

    /// Whether a name, or a listing prefix, is under the table's commit areas:
    /// what the leak count counts.
    let inAreas (name: string) =
        layout.Areas
        |> List.exists (fun area ->
            name.StartsWith(sprintf "%s%s/%s/" tableRoot area tableId, StringComparison.Ordinal))

    /// Whether a name is an index root: a commit's tidy reads its base's root
    /// to find what to delete.
    let isIndexRoot (name: string) =
        let prefix = sprintf "%sindex/%s/" tableRoot tableId

        name.StartsWith(prefix, StringComparison.Ordinal)
        && not (name.Substring(prefix.Length).Contains "/")

    let headOf (bytes: byte[]) = layout.HeadOf bytes

    let recordStatus (container: string) (runId: string) =
        match blobs.TryGetValue(key container (layout.RecordName runId)) with
        | true, (bytes, _) ->
            match FactTableBlobIo.deserialize<FactTableRunRecord> "record" bytes with
            | Ok record -> Some record.Status
            | Error _ -> None
        | _ -> None

    // Called under the gate, before a write is applied: the checks made on
    // every write the store applies.
    let checkWrite (container: string) (name: string) (bytes: byte[]) =
        if name = headName then
            match headOf bytes with
            | Some next ->
                let before =
                    match blobs.TryGetValue(key container name) with
                    | true, (old, _) -> headOf old
                    | _ -> None

                match before with
                | Some previous when previous.RunId <> next.RunId || previous.Sequence <> next.Sequence ->
                    match recordStatus container previous.RunId with
                    | Some(FactTableRunStatus.Committed _) -> ()
                    | status ->
                        violations.Add(
                            sprintf
                                "INV-S: the head moved from run %s at %d to run %s at %d while the run it named reads %A"
                                previous.RunId
                                previous.Sequence
                                next.RunId
                                next.Sequence
                                status
                        )
                | _ -> ()

                sealedSequences <- sealedSequences.Add next.Sequence
                headSequence <- Some next.Sequence

                // A re-stamp writes the head again, naming the same commit.
                let named = next.RunId, next.Sequence

                if not (applied.Contains named) then
                    applied.Add named
            | None -> violations.Add "the head written does not parse"
        else
            match sequenceOf name with
            | Some k when sealedSequences.Contains k ->
                match blobs.TryGetValue(key container name) with
                | true, (old, _) when old <> bytes ->
                    violations.Add(sprintf "sealed: '%s', of a sequence a head has named, was overwritten" name)
                | _ -> ()
            | _ -> ()

    let checkDelete (name: string) =
        match sequenceOf name, headSequence with
        | Some k, Some current when k = current ->
            violations.Add(sprintf "sealed: '%s', of the sequence the head names, was deleted" name)
        | _ -> ()

    let etagOf (bytes: byte[]) =
        match minting with
        | ContentHash -> Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)
        | EveryWrite ->
            written <- written + 1L
            sprintf "w%d" written

    let applyPut (container: string) (name: string) (bytes: byte[]) =
        lock gate (fun () ->
            checkWrite container name bytes
            let etag = etagOf bytes
            blobs[key container name] <- (Array.copy bytes, etag)
            etag)

    let applyConditional (container: string) (name: string) (bytes: byte[]) (condition: ETagCondition) =
        lock gate (fun () ->
            let current =
                match blobs.TryGetValue(key container name) with
                | true, (_, etag) -> Some etag
                | _ -> None

            let holds =
                match condition, current with
                | IfAbsent, None -> true
                | IfMatch expected, Some etag -> expected = etag
                | _ -> false

            if holds then
                checkWrite container name bytes
                let etag = etagOf bytes
                blobs[key container name] <- (Array.copy bytes, etag)
                Ok etag
            else
                Error(ETagMismatch current))

    let applyDelete (container: string) (name: string) =
        lock gate (fun () ->
            if blobs.ContainsKey(key container name) then
                checkDelete name
                blobs.Remove(key container name) |> ignore)

    /// Wait for the explorer's grant of a call; a call outside any actor
    /// goes at once.
    let park (op: string) (name: string) : Async<Answer> =
        match actor.Value with
        | null -> async.Return Go
        | who ->
            let waiting =
                lock gate (fun () ->
                    if parked.ContainsKey who then
                        violations.Add(
                            sprintf
                                "actor %s had two calls parked at once (%s '%s'): the schedule cannot replay"
                                who
                                op
                                name
                        )

                        None
                    else
                        let tcs =
                            Threading.Tasks.TaskCompletionSource<Answer>(
                                Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        parked[who] <- (op, name, tcs)
                        running.Remove who |> ignore
                        Threading.Monitor.PulseAll gate
                        Some tcs)

            match waiting with
            | None -> async.Return Go
            | Some tcs -> Async.AwaitTask tcs.Task

    /// The answer's effect on the actor, once the store has acted on it.
    let cancelled () : Async<'T> = async {
        do! Async.Sleep 1
        return failwith "the explorer cancelled this actor"
    }

    let fault (answer: Answer) : Async<'T> =
        match answer with
        | Thrown -> async { return raise (IO.IOException "the explorer threw") }
        | Cancelled -> cancelled ()
        | _ -> async { return failwith "not a thrown fault" }

    let read (op: string) (name: string) (onGo: unit -> 'T) (onFail: unit -> 'T) : Async<'T> = async {
        match! park op name with
        | Go -> return lock gate onGo
        | Thrown
        | Cancelled as answer -> return! fault answer
        | _ -> return onFail ()
    }

    let write
        (op: string)
        (name: string)
        (apply: unit -> 'T)
        (afterApplied: 'T -> 'R)
        (failed: unit -> 'R)
        : Async<'R> =
        async {
            match! park op name with
            | Go -> return afterApplied (apply ())
            | AppliedButFailed ->
                apply () |> ignore
                return failed ()
            | Late ->
                lock gate (fun () ->
                    lateInPlay <- true
                    late.Add((sprintf "%s '%s'" op name, (fun () -> apply () |> ignore))))

                return failed ()
            | Thrown
            | Cancelled as answer -> return! fault answer
            | _ -> return failed ()
        }

    member _.Seed = seed
    member _.Draw(n: int) = rng.Next n
    member _.Chance(p: float) = rng.NextDouble() < p
    member _.Violations = List.ofSeq violations
    member _.Trace = List.ofSeq trace
    member _.Faults = faults
    member _.LateInPlay = lateInPlay
    member _.StoppedOrCancelled = stoppedOrCancelled

    /// Whether a delete, or a listing of what to delete, met a fault.
    member _.ReclaimFaulted = reclaimFaulted

    /// Every commit a head the store applied has named, as (run, sequence),
    /// in the order applied.
    member _.AppliedHeads = lock gate (fun () -> List.ofSeq applied)
    member _.Note(line: string) = lock gate (fun () -> trace.Add line)

    member _.Fail(line: string) =
        lock gate (fun () -> violations.Add line)

    /// Every blob, name and bytes, in name order.
    member _.Snapshot() =
        lock gate (fun () ->
            blobs
            |> Seq.map (fun kv -> kv.Key, Convert.ToBase64String(fst kv.Value))
            |> Seq.sortBy fst
            |> List.ofSeq)

    /// Start an actor: `work` runs with every store call it makes parked.
    member _.Start(name: string, work: Async<string>) : Threading.Tasks.Task<string> =
        let cts = new Threading.CancellationTokenSource()

        lock gate (fun () ->
            running.Add name |> ignore
            cancels[name] <- cts)

        let wrapped = async {
            try
                return! work
            finally
                lock gate (fun () ->
                    running.Remove name |> ignore
                    Threading.Monitor.PulseAll gate)
        }

        let start () =
            actor.Value <- name
            Async.StartAsTask(wrapped, cancellationToken = cts.Token)

        Threading.Tasks.Task.Run<string>(Func<Threading.Tasks.Task<string>> start)

    /// Drive the actors started until each has finished or stopped.
    member _.Run(advanceClock: unit -> unit) =
        let mutable steps = 0
        let mutable clockMoves = 0
        let mutable going = true

        while going do
            let choice =
                lock gate (fun () ->
                    let clock = Diagnostics.Stopwatch.StartNew()

                    while running.Count > 0 && clock.Elapsed < ExploreWatchdog do
                        Threading.Monitor.Wait(gate, TimeSpan.FromMilliseconds 200.0) |> ignore

                    if running.Count > 0 then
                        violations.Add(
                            sprintf "watchdog: %s made no progress for %O" (String.Join(", ", running)) ExploreWatchdog
                        )

                        None
                    elif parked.Count = 0 then
                        None
                    else
                        Some(List.ofSeq parked.Keys))

            match choice with
            | None -> going <- false
            | Some actors ->
                steps <- steps + 1

                if steps > ExploreSteps then
                    violations.Add(sprintf "the schedule did not finish in %d steps" ExploreSteps)
                    going <- false
                else
                    let roll = rng.NextDouble()

                    if late.Count > 0 && roll < 0.08 then
                        let i = rng.Next late.Count
                        let label, apply = late[i]
                        late.RemoveAt i
                        apply ()
                        trace.Add(sprintf "%d: late %s applied" steps label)
                    elif clockMoves < 2 && roll < 0.11 then
                        clockMoves <- clockMoves + 1
                        advanceClock ()
                        trace.Add(sprintf "%d: the clock moves two days on" steps)
                    else
                        let who = actors[rng.Next actors.Length]
                        let op, name, tcs = lock gate (fun () -> parked[who])

                        let faults' =
                            if op = "read" || op = "exists" || op = "list" then
                                readFaults
                            else
                                writeFaults

                        let answer =
                            if faultSteps.Contains steps then
                                faults <- faults + 1
                                faults'[rng.Next faults'.Length]
                            else
                                Go

                        trace.Add(sprintf "%d: %s %s '%s' -> %A" steps who op name answer)

                        // A delete that did not happen, a listing that finds what
                        // to delete and did not answer, or a read of the root a
                        // tidy deletes from that did not answer, leaves blobs
                        // behind.
                        if
                            answer <> Go
                            && answer <> AppliedButFailed
                            && (((op = "delete" || op = "list") && inAreas name)
                                || ((op = "read" || op = "exists") && isIndexRoot name))
                        then
                            reclaimFaulted <- true

                        lock gate (fun () ->
                            parked.Remove who |> ignore

                            match answer with
                            | Stopped -> stoppedOrCancelled <- true
                            | Cancelled ->
                                stoppedOrCancelled <- true
                                running.Add who |> ignore
                                cancels[who].Cancel()
                            | _ -> running.Add who |> ignore)

                        if answer <> Stopped then
                            tcs.SetResult answer

    /// The late writes not yet applied: each applied now, or dropped.
    member _.SettleLate() =
        for label, apply in List.ofSeq late do
            if rng.NextDouble() < 0.5 then
                apply ()
                trace.Add(sprintf "recovery: late %s applied" label)
            else
                trace.Add(sprintf "recovery: late %s dropped" label)

        late.Clear()

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            read
                "read"
                blobName
                (fun () ->
                    match blobs.TryGetValue(key container blobName) with
                    | true, (bytes, etag) -> Ok(Array.copy bytes, etag)
                    | _ -> Error "absent")
                (fun () -> Error "the explorer failed the read")

        member _.UploadWithETag(container, blobName, content, condition) =
            write "write" blobName (fun () -> applyConditional container blobName content condition) id (fun () ->
                Error(ConditionalWriteFailure "the explorer failed the write"))

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) = async { return Error(ComposeRefusal.NotSupported "the explorer's store") }

        member _.Upload(container, blobName, content) =
            write "write" blobName (fun () -> applyPut container blobName content) (fun _ -> Ok blobName) (fun () ->
                Error "the explorer failed the write")

        member _.Download(container, blobName) =
            read
                "read"
                blobName
                (fun () ->
                    match blobs.TryGetValue(key container blobName) with
                    | true, (bytes, _) -> Ok(Array.copy bytes)
                    | _ -> Error "absent")
                (fun () -> Error "the explorer failed the read")

        member _.Delete(container, blobName) =
            write "delete" blobName (fun () -> applyDelete container blobName) Ok (fun () ->
                Error "the explorer failed the delete")

        member _.List(container, listPrefix) = async {
            match! park "list" listPrefix with
            | Go ->
                return
                    lock gate (fun () ->
                        blobs.Keys
                        |> Seq.choose (fun k ->
                            let parts = k.Split('\n')

                            if
                                parts[0] = container
                                && parts[1].StartsWith(listPrefix, StringComparison.Ordinal)
                            then
                                Some parts[1]
                            else
                                None)
                        |> Seq.sort
                        |> List.ofSeq)
            | Cancelled as answer -> return! fault answer
            | _ -> return raise (IO.IOException "the explorer failed the list")
        }

        member _.Exists(container, blobName) =
            read "exists" blobName (fun () -> blobs.ContainsKey(key container blobName)) (fun () -> false)

        member _.GetMetadata(container, blobName) =
            read
                "read"
                blobName
                (fun () ->
                    match blobs.TryGetValue(key container blobName) with
                    | true, (bytes, _) ->
                        Ok {
                            Size = int64 bytes.Length
                            LastModified = t0
                            ContentType = None
                        }
                    | _ -> Error "absent")
                (fun () -> Error "the explorer failed the read")

        member _.DownloadRange(container, blobName, offset, length) =
            read
                "read"
                blobName
                (fun () ->
                    match blobs.TryGetValue(key container blobName) with
                    | true, (bytes, _) ->
                        let start = int (min offset (int64 bytes.Length))
                        let count = min length (bytes.Length - start)
                        Ok(Array.sub bytes start count)
                    | _ -> Error "absent")
                (fun () -> Error "the explorer failed the read")

        member _.Erase(_, _, _, _) =
            failwith "the explorer's store does not erase"

/// What one explored schedule found.
type private Explored = {
    Seed: int
    Minting: EtagMinting
    Failures: string list
    Leaks: int
    Trace: string list
}

/// Explore one schedule: set the table up, run the actors the seed draws
/// under the explorer, check the table, recover it, and check it again. Each
/// run writes its own day, so a run whose rows are lost cannot hide behind
/// another's.
let private exploreOne (writer: RaceWriter) (minting: EtagMinting) (seed: int) : Explored =
    let root = writer.Root
    let x = Explorer(seed, minting, writer.Layout, root, "sku-daily")

    let history =
        if x.Draw 2 = 0 then
            FactTableHistoryMode.Replace
        else
            FactTableHistoryMode.AppendByRun

    // Some worlds start from a table no run has committed.
    let empty = x.Chance 0.25
    let table = dailyTable "sku-daily" history
    let now = ref t0
    let clock () = now.Value
    let innerStorage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let worldOf () =
        writer.Over (x :> IBlobStorage) innerStorage events clock [ table ] registry

    let first, _ = worldOf ()
    let second, _ = worldOf ()
    let third, _ = worldOf ()
    let scope = TestScope.resolved (newScope ())
    let revenueOf = Collections.Generic.Dictionary<string, decimal>()
    let dayOf = Collections.Generic.Dictionary<string, int>()

    let note (runId: string) (n: int) (revenue: decimal) =
        lock revenueOf (fun () ->
            revenueOf[runId] <- revenue
            dayOf[runId] <- n)

    let staged (w: FactTableWriterFixture) (n: int) (revenue: decimal) =
        let run =
            ok
                "open"
                (w.Writer.OpenRun(
                    scope,
                    table.Id,
                    options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day n))
                ))

        ok "stage" (w.Writer.WriteRows(scope, run.RunId, [ dayRow n "acme" "a1" revenue ]))
        |> ignore

        note run.RunId n revenue
        run.RunId

    let failures = ResizeArray<string>()
    let failWith (line: string) = failures.Add line

    let attempt (label: string) (f: unit -> unit) =
        try
            f ()
        with ex ->
            failWith (sprintf "%s: %s" label ex.Message)

    // The set-up, unscheduled: day 1 committed, unless the table starts
    // empty; a run opened at t0 and left past its cadence; a second opened
    // two days on.
    let dayOne =
        if empty then
            None
        else
            let run = staged second 1 1m
            ok "commit day 1" (second.Writer.Commit(scope, run)) |> ignore
            Some run

    let a = staged first 2 10m
    now.Value <- t0.AddDays 2.0
    let b = staged second 3 20m
    let e = ref None

    let commitOf (w: FactTableWriterFixture) (run: string) = async {
        match! w.Writer.Commit(scope, run) with
        | Ok commit -> return sprintf "commit %s: landed at %d" run commit.Watermark.Sequence
        | Error err -> return sprintf "commit %s: %s" run (FactTableWriteError.describe err)
    }

    let abandonOf (w: FactTableWriterFixture) (run: string) = async {
        match! w.Writer.Abandon(scope, run, "the explorer") with
        | Ok record -> return sprintf "abandon %s: %A" run record.Status
        | Error err -> return sprintf "abandon %s: %s" run (FactTableWriteError.describe err)
    }

    let another = async {
        match!
            third.Writer.OpenRun(
                scope,
                table.Id,
                options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 4))
            )
        with
        | Error err -> return sprintf "open E: %s" (FactTableWriteError.describe err)
        | Ok run ->
            note run.RunId 4 30m
            e.Value <- Some run.RunId

            match! third.Writer.WriteRows(scope, run.RunId, [ dayRow 4 "acme" "a1" 30m ]) with
            | Error err -> return sprintf "stage E: %s" (FactTableWriteError.describe err)
            | Ok _ -> return! commitOf third run.RunId
    }

    let actors = [
        "a1", commitOf first a
        if x.Chance 0.5 then
            "a2", commitOf (if x.Chance 0.5 then first else second) a
        if x.Chance 0.4 then
            "ab", abandonOf second a
        if x.Chance 0.6 then
            "b", commitOf second b
        if x.Chance 0.4 then
            "e", another
    ]

    x.Note(
        sprintf
            "seed %d, %A, %A, %s, actors %A"
            seed
            minting
            history
            (if empty then "empty" else "day 1 committed")
            (actors |> List.map fst)
    )

    let tasks = actors |> List.map (fun (name, work) -> name, x.Start(name, work))
    x.Run(fun () -> now.Value <- now.Value.AddDays 2.0)

    for name, task in tasks do
        if task.IsCompletedSuccessfully then
            x.Note(sprintf "%s: %s" name task.Result)
        elif task.IsCanceled then
            x.Note(sprintf "%s: cancelled" name)
        elif task.IsFaulted then
            x.Note(sprintf "%s: threw %s" name task.Exception.InnerException.Message)
        else
            x.Note(sprintf "%s: stopped" name)

    let tables = DelegateTableStore(x)

    let statusOf (runId: string) =
        match
            FactTableRunRecordIo.tryGet x scope.ScopeId (writer.Layout.RecordName runId)
            |> Async.RunSynchronously
        with
        | Ok(Some record) -> Some record.Status
        | _ -> None

    let isCommitted (runId: string) =
        match statusOf runId with
        | Some(FactTableRunStatus.Committed _) -> true
        | _ -> false

    let valuesOn (facts: IFactStore) (n: int) =
        cellAt facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day n)
        |> List.map _.Value

    let headRun () : RaceHead option =
        match
            FactTableBlobIo.tryDownload x scope.ScopeId (writer.Layout.HeadName table.Id)
            |> Async.RunSynchronously
        with
        | Ok(Some bytes) ->
            match writer.Layout.HeadOf bytes with
            | Some head -> Some head
            | None -> failwith "the head does not parse"
        | Ok None -> None
        | Error e -> failwithf "the head: %s" (FactTableWriteError.describe e)

    let recordFacts () =
        let _, inner = worldOf ()

        inner.Query(
            scope,
            {
                FactQuery.all with
                    Metric = Some(MetricRef "revenue")
            }
        )
        |> TestScope.ok
        |> Async.RunSynchronously
        |> List.filter (fun f -> List.isEmpty f.Subject.Path)
        |> List.map _.Evidence.ResultRef

    let missedMarked () =
        match
            FactTableBlobIo.tryGet<FactTableCommitIntent> x scope.ScopeId (writer.Layout.IntentName table.Id)
            |> Async.RunSynchronously
        with
        | Ok(Some intent) -> intent.Missed
        | _ -> false

    let runs () =
        Option.toList dayOne @ [ a; b ] @ Option.toList e.Value

    // Each run's day reads its row, once, exactly when `holds` says the
    // table holds the run's rows; otherwise it reads nothing.
    let readsExactly (label: string) (holds: string -> bool) (extra: string list) =
        let reader, _ = worldOf ()

        for run in runs () @ extra do
            let n = dayOf[run]

            let expected =
                if holds run then
                    [ KernelFixtures.scalar revenueOf[run] ]
                else
                    []

            let read = valuesOn reader.Facts n

            if read <> expected then
                failwithf
                    "%s: day %d reads %A; run %s, which reads %A, wrote %A"
                    label
                    n
                    read
                    run
                    (statusOf run)
                    expected

    // I1, before any recovery: the table holds the rows of every run a head
    // the store applied named, and of no other.
    attempt "I1 before recovery" (fun () ->
        let landed = x.AppliedHeads |> List.map fst |> Set.ofList

        if writer.Delegated then
            match headRun (), tables.Current(scope.ScopeId, table.Id) |> Async.RunSynchronously with
            | Some _, Ok(Some _)
            | None, Ok None -> ()
            | current, other -> failwithf "the head names %A, and the table's state reads %A" current other

        readsExactly "before recovery" landed.Contains [])

    // The fact tier, before any recovery, in a schedule with no fault: every
    // refresh was tried and none failed, so it names the head's commit and
    // no missed refresh is marked.
    if writer.Delegated && x.Faults = 0 then
        attempt "the fact tier names the head's commit before recovery" (fun () ->
            match headRun () with
            | Some current when isCommitted current.RunId ->
                let records = recordFacts ()

                if records <> [ Some(FactTableWatermark.render current.Commit.Watermark) ] then
                    failwithf
                        "the record facts name %A, the head %s"
                        records
                        (FactTableWatermark.render current.Commit.Watermark)
            | Some current -> failwithf "the head names run %s, which reads %A" current.RunId (statusOf current.RunId)
            | None -> ()

            if missedMarked () then
                failwith "a missed refresh is marked in a schedule where no refresh failed")

    // The recovery, unscheduled and with no faults: the late writes settle,
    // every run left open is abandoned, a new run commits, and the sweep runs.
    // Half the schedules commit the new run first, over whatever head the
    // schedule left, before any end has settled the run that head names.
    x.SettleLate()
    let commitFirst = x.Chance 0.5

    x.Note(
        if commitFirst then
            "recovery: a new run commits, then the open runs are ended"
        else
            "recovery: the open runs are ended, then a new run commits"
    )

    now.Value <- now.Value.AddDays 10.0
    let healer, _ = worldOf ()
    let opened = [ a; b ] @ Option.toList e.Value

    // Every end answers the run's end: `Abandoned`, or the refusal that names
    // the status its record reads. Not strict, on a table with no head: a run
    // a call of which still holds its fence then stays open, and is ended
    // once a commit of another run proves it.
    let ends (strict: bool) =
        for run in opened do
            let answer = healer.Writer.Abandon(scope, run, "recovery") |> Async.RunSynchronously

            match answer, statusOf run with
            | Ok {
                     Status = FactTableRunStatus.Abandoned _
                 },
              Some(FactTableRunStatus.Abandoned _) -> ()
            | Error(FactTableRunClosed(closed, status)), Some recorded when
                closed = run && status = FactTableRun.statusName recorded
                ->
                ()
            | Error(FactTableStorageFailure _), Some FactTableRunStatus.Open when not strict -> ()
            | answer, recorded -> failwithf "the end of run %s answered %A, and the run reads %A" run answer recorded

        match healer.Writer with
        | :? IFactTableOrphanSweep as sweep -> sweep.SweepOrphans scope |> Async.RunSynchronously |> ignore
        | _ -> ()

    let r = ref None

    let commit () =
        attempt "I4: the table takes a commit after recovery" (fun () ->
            let run = staged healer 5 40m
            r.Value <- Some run
            ok "commit after recovery" (healer.Writer.Commit(scope, run)) |> ignore)

    if commitFirst then
        commit ()
        attempt "recovery" (fun () -> ends true)
    else
        let headless =
            try
                (headRun ()).IsNone
            with _ ->
                false

        attempt "recovery" (fun () -> ends (not headless))
        commit ()

        if headless then
            attempt "recovery after the table's first commit" (fun () -> ends true)

    let everyRun () = runs () @ Option.toList r.Value

    attempt "I1 after recovery" (fun () ->
        match headRun () with
        | Some current when Some current.RunId = r.Value -> ()
        | other -> failwithf "the head names %A, not the recovery's run" (other |> Option.map _.RunId)

        readsExactly "after recovery" isCommitted (Option.toList r.Value))

    attempt "every run ends, and a run a head named ends committed" (fun () ->
        let landed = x.AppliedHeads |> List.map fst |> Set.ofList

        for run in everyRun () do
            match statusOf run with
            | Some(FactTableRunStatus.Committed _) -> ()
            | Some(FactTableRunStatus.Rejected _)
            | Some(FactTableRunStatus.Abandoned _) when not (landed.Contains run) -> ()
            | status ->
                failwithf "run %s reads %A after recovery; a head named it: %b" run status (landed.Contains run))

    // INV-C: a run recorded committed at N is the run a head named at N, and
    // no sequence was named for two runs.
    attempt "INV-C: one applied head a committed run, one run a sequence" (fun () ->
        let heads = x.AppliedHeads

        for run in everyRun () do
            match statusOf run with
            | Some(FactTableRunStatus.Committed c) when not (List.contains (run, c.Watermark.Sequence) heads) ->
                failwithf "run %s reads committed at %d, and no head named it there: %A" run c.Watermark.Sequence heads
            | _ -> ()

        for sequence, named in heads |> List.groupBy snd do
            if (named |> List.map fst |> List.distinct).Length > 1 then
                failwithf "sequence %d was named for runs %A" sequence (named |> List.map fst))

    // I3: as of each commit of an append-by-run table, the table names a
    // committed run at that commit or after it.
    if writer.Delegated && history = FactTableHistoryMode.AppendByRun then
        attempt "I3: the table as of a commit names a committed run" (fun () ->
            for run in everyRun () do
                match statusOf run with
                | Some(FactTableRunStatus.Committed c) ->
                    match
                        tables.At(scope.ScopeId, table.Id, c.Watermark.CommittedAt)
                        |> Async.RunSynchronously
                    with
                    | Ok(Some state) when
                        isCommitted state.Run.RunId
                        && state.Run.Watermark.Sequence >= c.Watermark.Sequence
                        ->
                        ()
                    | Ok other ->
                        failwithf
                            "the table as of %O (run %s at %d) names %A"
                            c.Watermark.CommittedAt
                            run
                            c.Watermark.Sequence
                            (other
                             |> Option.map (fun s -> s.Run.RunId, s.Run.Watermark.Sequence, statusOf s.Run.RunId))
                    | Error err -> failwithf "the table as of %O does not read: %s" c.Watermark.CommittedAt err
                | _ -> ())

    if writer.Delegated then
        attempt "the fact tier names the head's commit" (fun () ->
            let current = headRun () |> Option.get
            let records = recordFacts ()

            if records <> [ Some(FactTableWatermark.render current.Commit.Watermark) ] then
                failwithf
                    "the record facts name %A, the head %s"
                    records
                    (FactTableWatermark.render current.Commit.Watermark))

    // I6: every run is audited as its record reads: once in a schedule with
    // no fault, at least once otherwise.
    attempt "I6: each run's terminal audits match its record" (fun () ->
        let audits = runEvents events scope.ScopeId

        for run in everyRun () do
            let terminal =
                audits
                |> List.filter (fun ev ->
                    (ev.EventType = FactTableEvents.RunCommittedType
                     || ev.EventType = FactTableEvents.RunRejectedType
                     || ev.EventType = FactTableEvents.RunAbandonedType)
                    && ev.Payload.Contains run)
                |> List.map _.EventType

            let expected =
                match statusOf run with
                | Some(FactTableRunStatus.Committed _) -> FactTableEvents.RunCommittedType
                | Some(FactTableRunStatus.Rejected _) -> FactTableEvents.RunRejectedType
                | Some(FactTableRunStatus.Abandoned _) -> FactTableEvents.RunAbandonedType
                | status -> failwithf "run %s reads %A" run status

            let fits =
                not terminal.IsEmpty
                && terminal |> List.forall ((=) expected)
                && (x.Faults > 0 || terminal.Length = 1)

            if not fits then
                failwithf "run %s has audits %A and reads %A" run terminal (statusOf run))

    attempt "I5: a second recovery changes nothing" (fun () ->
        let before = x.Snapshot()
        ends true
        let after = x.Snapshot()

        if before <> after then
            let changed = Set.ofList after - Set.ofList before |> Set.map fst |> List.ofSeq
            let gone = Set.ofList before - Set.ofList after |> Set.map fst |> List.ofSeq
            failwithf "the second recovery changed %A and removed %A" changed gone)

    // Leaks: blobs of a sequence no committed run holds.
    let held =
        everyRun ()
        |> List.choose (fun run ->
            match statusOf run with
            | Some(FactTableRunStatus.Committed c) -> Some c.Watermark.Sequence
            | _ -> None)
        |> Set.ofList

    let leaks =
        writer.Layout.Areas
        |> List.sumBy (fun area ->
            let prefix = sprintf "%s%s/%s/" root area table.Id

            (x :> IBlobStorage).List(scope.ScopeId, prefix)
            |> Async.RunSynchronously
            |> List.filter (fun name ->
                let digits =
                    name.Substring(prefix.Length)
                    |> Seq.takeWhile Char.IsDigit
                    |> Array.ofSeq
                    |> String

                match Int64.TryParse digits with
                | true, n -> not (held.Contains n)
                | _ -> false)
            |> List.length)

    // Asserted only where every leftover is reclaimed: no late write, no stop,
    // no cancellation, and no delete (or listing of what to delete) that met
    // a fault.
    if
        leaks > 0
        && not x.LateInPlay
        && not x.StoppedOrCancelled
        && not x.ReclaimFaulted
    then
        failWith (
            sprintf
                "leaks: %d blob(s) of a sequence no committed run holds, with no late write, stop, cancel or faulted reclaim"
                leaks
        )

    {
        Seed = seed
        Minting = minting
        Failures = x.Violations @ List.ofSeq failures
        Leaks = leaks
        Trace = x.Trace
    }

/// Seeds the explorer runs for each way of minting an etag. A long run
/// raises this in a local edit.
[<Literal>]
let private ExploreSeeds = 100

/// Every seed under both ways of minting an etag: each schedule's failures,
/// with its seed and trace, for the first few that fail.
let private explorerTests (writer: RaceWriter) =
    testList $"{writer.Name} — explored schedules" [
        for minting in [ ContentHash; EveryWrite ] do
            test $"every schedule of commits, ends and faults leaves a table that reads ({minting})" {
                let explored = [ for seed in 1..ExploreSeeds -> exploreOne writer minting seed ]
                let failed = explored |> List.filter (fun e -> not e.Failures.IsEmpty)

                // How many schedules each check failed in, by its label.
                let tally =
                    explored
                    |> List.collect (fun e ->
                        e.Failures
                        |> List.map (fun f ->
                            match f.IndexOf ':' with
                            | i when i > 0 -> f.Substring(0, i)
                            | _ -> f)
                        |> List.distinct)
                    |> List.countBy id
                    |> List.map (fun (check, n) -> sprintf "%s %d" check n)

                printfn
                    "explorer %A: %d schedule(s), %d failed, %d leaked blob(s) in all; failed checks: %s"
                    minting
                    explored.Length
                    failed.Length
                    (explored |> List.sumBy _.Leaks)
                    (if tally.IsEmpty then "none" else String.Join(", ", tally))

                if not failed.IsEmpty then
                    let report =
                        failed
                        |> List.truncate 4
                        |> List.map (fun e ->
                            sprintf
                                "seed %d:\n  %s\n  trace:\n    %s"
                                e.Seed
                                (String.Join("\n  ", e.Failures))
                                (String.Join("\n    ", e.Trace)))

                    failtestf
                        "%d of %d schedule(s) failed (seeds %A)\n%s"
                        failed.Length
                        explored.Length
                        (failed |> List.map _.Seed)
                        (String.Join("\n", report))
            }
    ]

/// A delegated table's head as the release before the period index wrote it:
/// every period in the head.
type private EarlierPeriodHead = {
    Current: DelegateTableCommit
    Periods: FactTablePeriodEntry list
}

/// A delegated table's head as a release that keeps neither its stamp nor
/// the sequence it settles from writes it.
type private EarlierIndexedHead = {
    Current: DelegateTableCommit
    Periods: FactTablePeriodEntry list option
    Index: string option
}

/// A table on a store without conditional writes: a writer that
/// cannot guard a write touches no other run's record and issues no head
/// write twice.
let private plainStoreTests (writer: RaceWriter) =
    let root = writer.Root

    // `decorate`: the decorator the writer reaches the store through, if
    // any. No call may reach its conditional members.
    let worldOver (decorate: (IBlobStorage -> IBlobStorage) option) (script: string -> string -> Scripted) =
        let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
        let plain = PlainScriptedStorage(storage, script)
        let reached = decorate |> Option.map (fun d -> ConditionalCallCount(d plain))

        let over =
            match reached with
            | Some counted -> counted :> IBlobStorage
            | None -> plain :> IBlobStorage

        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let now = ref t0
        let table = dailyTable "sku-daily" FactTableHistoryMode.Replace

        let w, _ = writer.Over over storage events (fun () -> now.Value) [ table ] registry

        let scope = TestScope.resolved w.ScopeA

        let staged (n: int) (revenue: decimal) =
            let run =
                ok
                    "open"
                    (w.Writer.OpenRun(
                        scope,
                        table.Id,
                        options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day n))
                    ))

            ok "stage" (w.Writer.WriteRows(scope, run.RunId, [ dayRow n "acme" "a1" revenue ]))
            |> ignore

            run

        let dayOne = staged 1 1m
        ok "commit day 1" (w.Writer.Commit(scope, dayOne.RunId)) |> ignore
        over, plain, reached, events, now, table, w, scope, staged

    let recordName = writer.Layout.RecordName

    let noConditionalCall (reached: ConditionalCallCount option) =
        reached
        |> Option.iter (fun counted ->
            Expect.equal counted.Calls 0 "no call reached the decorator's conditional members")

    let cases (decorate: (IBlobStorage -> IBlobStorage) option) = [

        test "a commit over a run whose record cannot be read never writes that record or audits that run" {
            let failing = ref (fun (_: string) (_: string) -> Pass)

            let storage, _, reached, events, now, _, w, scope, staged =
                worldOver decorate (fun call name -> failing.Value call name)

            let first = staged 2 10m
            now.Value <- t0.AddDays 2.0

            // The first run's head lands, and its record write fails.
            failing.Value <-
                fun call name ->
                    if call = "write" && name = recordName first.RunId then
                        Fail
                    else
                        Pass

            Expect.isError (w.Writer.Commit(scope, first.RunId) |> Async.RunSynchronously) "its record write fails"

            // A run past its cadence commits over it while every read of the
            // first run's record fails, and so does its check.
            let next = staged 3 30m

            failing.Value <-
                fun call name ->
                    if name = recordName first.RunId && (call = "read" || call = "exists") then
                        Fail
                    else
                        Pass

            ok "the commit over it" (w.Writer.Commit(scope, next.RunId)) |> ignore
            failing.Value <- fun _ _ -> Pass

            match
                FactTableRunRecordIo.tryGet storage scope.ScopeId (recordName first.RunId)
                |> Async.RunSynchronously
            with
            | Ok(Some record) ->
                Expect.equal record.Status FactTableRunStatus.Open "the first run's record was not written over"

                Expect.equal
                    ((FactTableRunOptions.ofRun record.Options).Slice
                     |> Option.map (fun s -> s.From, s.To))
                    (Some((day 2).From, (day 2).To))
                    "and keeps what the run declared"
            | other -> failtestf "the first run's record: %A" other

            Expect.isEmpty
                (runEvents events scope.ScopeId
                 |> List.filter (fun ev ->
                     ev.EventType = FactTableEvents.RunCommittedType
                     && ev.Payload.Contains first.RunId))
                "the commit over it audits nothing of the first run"

            noConditionalCall reached
        }

        test "a head write that fails is not issued again" {
            let failing = ref (fun (_: string) (_: string) -> Pass)

            let storage, plain, reached, _, _, table, w, scope, staged =
                worldOver decorate (fun call name -> failing.Value call name)

            let head = writer.Layout.HeadName table.Id
            let run = staged 2 20m
            let before = plain.Writes head
            failing.Value <- fun call name -> if call = "write" && name = head then Fail else Pass

            match w.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
            | Error(FactTableStorageFailure _) -> ()
            | other -> failtestf "the commit whose head write failed: %A" other

            Expect.equal (plain.Writes head - before) 1 "the head write was issued once"
            failing.Value <- fun _ _ -> Pass

            match
                FactTableRunRecordIo.tryGet storage scope.ScopeId (recordName run.RunId)
                |> Async.RunSynchronously
            with
            | Ok(Some record) -> Expect.equal record.Status FactTableRunStatus.Open "the run is left open"
            | other -> failtestf "the run's record: %A" other

            let retried = ok "the retry" (w.Writer.Commit(scope, run.RunId))
            Expect.equal retried.Watermark.Sequence 2L "the retry lands"
            noConditionalCall reached
        }
    ]

    testList $"{writer.Name} — a store without conditional writes" [
        yield! cases None
        testList "behind the resilient decorator" (cases (Some resilient))
        testList "behind the encrypting decorator" (cases (Some encrypting))
    ]

/// Two commits to one table, from two writers of it over one store, race
/// for its head.
let private raceTests (writer: RaceWriter) =
    let root = writer.Root
    let layout = writer.Layout
    let delegated = writer.Delegated

    let race (binding: string) (storageOf: unit -> IBlobStorage * (unit -> unit)) =
        let table history = dailyTable "sku-daily" history

        // The world of a race: a table with day 1 committed, a stale run
        // opened at t0 on the first writer, a fresh one opened two days on
        // (past the one-day cadence) on the second, each staging day 2.
        // `withDayOne` false: a table no run has committed yet.
        let worldFrom (history: FactTableHistoryMode) (pauseAt: string -> bool) (withDayOne: bool) =
            let storage, cleanup = storageOf ()
            let pausing = PausingStorage(storage, pauseAt)
            let now = ref t0
            let clock () = now.Value
            let table = table history
            let first, _ = writer.On pausing clock [ table ] registry
            let second, inner = writer.On storage clock [ table ] registry
            let scope = TestScope.resolved first.ScopeA

            let opened (writer: IFactTableWriter) (revenue: decimal) =
                let run =
                    ok
                        "open"
                        (writer.OpenRun(
                            scope,
                            table.Id,
                            options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 2))
                        ))

                ok "stage" (writer.WriteRows(scope, run.RunId, [ dayRow 2 "acme" "a1" revenue ]))
                |> ignore

                run

            if withDayOne then
                let dayOne = ok "open day 1" (second.Writer.OpenRun(scope, table.Id))

                ok "stage day 1" (second.Writer.WriteRows(scope, dayOne.RunId, [ dayRow 1 "acme" "a1" 1m ]))
                |> ignore

                ok "commit day 1" (second.Writer.Commit(scope, dayOne.RunId)) |> ignore

            let stale = opened first.Writer 10m
            now.Value <- t0.AddDays 2.0
            let fresh = opened second.Writer 20m
            storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh

        let world (history: FactTableHistoryMode) (pauseAt: string -> bool) = worldFrom history pauseAt true

        // A world whose writers share one event store and one clock: a writer
        // over the store itself, and one over any decorator of it, each with
        // its own caches, every fact tier on the store itself. Day 1 is
        // committed.
        let sharedWorld (history: FactTableHistoryMode) =
            let storage, cleanup = storageOf ()
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let now = ref t0
            let clock () = now.Value
            let table = table history

            let writerOn (over: IBlobStorage) =
                writer.Over over storage events clock [ table ] registry

            let main, inner = writerOn storage
            let scope = TestScope.resolved main.ScopeA

            let dayOne = ok "open day 1" (main.Writer.OpenRun(scope, table.Id))

            ok "stage day 1" (main.Writer.WriteRows(scope, dayOne.RunId, [ dayRow 1 "acme" "a1" 1m ]))
            |> ignore

            ok "commit day 1" (main.Writer.Commit(scope, dayOne.RunId)) |> ignore
            storage, cleanup, events, now, table, writerOn, main, inner, scope

        // Open a run of day `n` on `writer` and stage its one row.
        let stagedOn (writer: IFactTableWriter) (scope: ResolvedScope) (table: FactTableDefinition) (n: int) revenue =
            let run =
                ok
                    "open"
                    (writer.OpenRun(
                        scope,
                        table.Id,
                        options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day n))
                    ))

            ok "stage" (writer.WriteRows(scope, run.RunId, [ dayRow n "acme" "a1" revenue ]))
            |> ignore

            run

        // The terminal audits of a run.
        let terminalAudits (events: IEventStore) (scope: ResolvedScope) (runId: string) =
            runEvents events scope.ScopeId
            |> List.filter (fun ev ->
                (ev.EventType = FactTableEvents.RunCommittedType
                 || ev.EventType = FactTableEvents.RunRejectedType
                 || ev.EventType = FactTableEvents.RunAbandonedType)
                && ev.Payload.Contains runId)
            |> List.map _.EventType

        // A run's record as stored.
        let recordOf (storage: IBlobStorage) (scope: ResolvedScope) (runId: string) =
            match
                FactTableRunRecordIo.tryGet storage scope.ScopeId (layout.RecordName runId)
                |> Async.RunSynchronously
            with
            | Ok(Some record) -> record
            | other -> failtestf "the record of run %s: %A" runId other

        // The record facts of the table's fact tier, by the commit they name.
        let recordFacts (inner: IFactStore) (scope: ResolvedScope) =
            inner.Query(
                scope,
                {
                    FactQuery.all with
                        Metric = Some(MetricRef "revenue")
                }
            )
            |> TestScope.ok
            |> Async.RunSynchronously
            |> List.filter (fun f -> List.isEmpty f.Subject.Path)
            |> List.map _.Evidence.ResultRef

        // The table's head as stored.
        let storedHead (storage: IBlobStorage) (scope: ResolvedScope) (table: FactTableDefinition) : RaceHead =
            match
                FactTableBlobIo.tryDownload storage scope.ScopeId (layout.HeadName table.Id)
                |> Async.RunSynchronously
            with
            | Ok(Some bytes) ->
                match layout.HeadOf bytes with
                | Some head -> head
                | None -> failtest "the head does not parse"
            | other -> failtestf "the head: %A" other

        // Commit `paused` through the writer whose storage pauses, run the
        // other commit whole while it waits, then let it on.
        let raced
            (pausing: PausingStorage)
            (pausedCommit: Async<Result<FactTableCommit, FactTableWriteError>>)
            (otherCommit: Async<Result<FactTableCommit, FactTableWriteError>>)
            =
            let pending = Async.StartAsTask pausedCommit

            if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                failtest "the paused commit never reached the write it pauses at"

            let other = Async.RunSynchronously otherCommit
            pausing.Release()

            if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                failtest "the paused commit did not finish"

            pending.Result, other

        // What every race leaves: one commit, the other refused as a commit
        // conflict; the head naming the winner; one committed run a sequence,
        // the newest the head's; the winner's rows read; the record facts
        // naming the winner; and no blob under a sequence no committed run
        // holds.
        let settled
            (storage: IBlobStorage)
            (writer: IFactTableWriter)
            (facts: IFactStore)
            (inner: IFactStore)
            (scope: ResolvedScope)
            (table: FactTableDefinition)
            (outcomes: (string * decimal * Result<FactTableCommit, FactTableWriteError>) list)
            =
            let won =
                outcomes
                |> List.choose (fun (run, revenue, outcome) ->
                    match outcome with
                    | Ok commit -> Some(run, revenue, commit)
                    | Error _ -> None)

            let winner, revenue, commit =
                match won with
                | [ one ] -> one
                | _ ->
                    // What the table reads after both landed, for the report.
                    let reads =
                        try
                            sprintf
                                "%A"
                                (cellAt facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)
                                 |> List.map _.Value)
                        with ex ->
                            ex.Message

                    failtestf
                        "%s: expected exactly one commit to land, %d did, at sequences %A; the head is %A; day 2 reads %s"
                        binding
                        won.Length
                        (won |> List.map (fun (_, _, c) -> c.Watermark.Sequence))
                        ((ok "status" (writer.Status(scope, table.Id))).LastCommit
                         |> Option.map _.Watermark.Sequence)
                        reads

            for run, _, outcome in outcomes do
                match outcome with
                | Ok _ -> ()
                | Error(FactTableCommitConflict(conflicted, _, _)) ->
                    Expect.equal conflicted run (sprintf "%s: the conflict names the losing run" binding)
                | Error e ->
                    failtestf "%s: expected FactTableCommitConflict, got %s" binding (FactTableWriteError.describe e)

            let head = (ok "status" (writer.Status(scope, table.Id))).LastCommit

            Expect.equal
                (head |> Option.map _.Watermark)
                (Some commit.Watermark)
                (sprintf "%s: the head is the winner's commit" binding)

            let runs = ok "runs" (writer.Runs(scope, table.Id))

            let committedAt =
                runs
                |> List.choose (fun r ->
                    match r.Status with
                    | FactTableRunStatus.Committed c -> Some(c.Watermark.Sequence, r.RunId)
                    | _ -> None)

            Expect.equal
                (committedAt |> List.map fst |> List.distinct |> List.length)
                committedAt.Length
                (sprintf "%s: one committed run a sequence, no fork: %A" binding committedAt)

            Expect.equal
                (committedAt |> List.maxBy fst |> snd)
                winner
                (sprintf "%s: the newest committed run is the winner" binding)

            for run, _, outcome in outcomes do
                if Result.isError outcome then
                    match runs |> List.tryFind (fun r -> r.RunId = run) |> Option.map _.Status with
                    | Some(FactTableRunStatus.Rejected _) -> ()
                    | other -> failtestf "%s: the losing run ends rejected, got %A" binding other

            Expect.equal
                (oneAt facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)).Value
                (KernelFixtures.scalar revenue)
                (sprintf "%s: the table reads the winner's rows" binding)

            if delegated then
                Expect.equal
                    (recordFacts inner scope)
                    [ Some(FactTableWatermark.render commit.Watermark) ]
                    (sprintf "%s: the record fact names the winner's commit" binding)

            let sequences = committedAt |> List.map fst |> Set.ofList

            let sequenceOf (prefix: string) (name: string) =
                let rest = name.Substring(prefix.Length)
                let digits = rest |> Seq.takeWhile Char.IsDigit |> Array.ofSeq |> String

                match Int64.TryParse digits with
                | true, n -> Some n
                | _ -> None

            for area in layout.Areas do
                let prefix = sprintf "%s%s/%s/" root area table.Id

                for name in storage.List(scope.ScopeId, prefix) |> Async.RunSynchronously do
                    match sequenceOf prefix name with
                    | Some n when not (sequences.Contains n) ->
                        failtestf "%s: '%s' is a blob of sequence %d, which no committed run holds" binding name n
                    | _ -> ()

            for run, _, _ in outcomes do
                Expect.isEmpty
                    (storage.List(scope.ScopeId, layout.StagedPrefix run) |> Async.RunSynchronously)
                    (sprintf "%s: no staged rows of run %s are left" binding run)

        let headName (table: FactTableDefinition) = layout.HeadName table.Id

        testList $"{writer.Name} — two writers, one table — {binding}" [

            test "a commit paused at its head swap while another commits leaves one head, the winner's" {
                let storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh =
                    world FactTableHistoryMode.Replace (fun name ->
                        name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))

                try
                    let pausedOutcome, otherOutcome =
                        raced
                            pausing
                            (first.Writer.Commit(scope, stale.RunId))
                            (second.Writer.Commit(scope, fresh.RunId))

                    settled storage second.Writer second.Facts inner scope table [
                        stale.RunId, 10m, pausedOutcome
                        fresh.RunId, 20m, otherOutcome
                    ]

                    // A maintenance call of the delegated store after the race
                    // copies the winner's rows, and the read after it is the
                    // winner's.
                    match second.Facts with
                    | :? DelegatedFactStore as store ->
                        store.Compact scope |> Async.RunSynchronously |> ignore

                        let winner =
                            match pausedOutcome with
                            | Ok _ -> 10m
                            | Error _ -> 20m

                        Expect.equal
                            (oneAt second.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)).Value
                            (KernelFixtures.scalar winner)
                            "after the maintenance call too"
                    | _ -> ()
                finally
                    cleanup ()
            }

            test "a commit paused before its first write while another commits writes over nothing the winner wrote" {
                let pauseAt (name: string) =
                    name.StartsWith(layout.ChunkPrefix, StringComparison.Ordinal)
                    || name = layout.IntentName "sku-daily"

                let storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh =
                    world FactTableHistoryMode.Replace pauseAt

                try
                    let pausedOutcome, otherOutcome =
                        raced
                            pausing
                            (first.Writer.Commit(scope, stale.RunId))
                            (second.Writer.Commit(scope, fresh.RunId))

                    settled storage second.Writer second.Facts inner scope table [
                        stale.RunId, 10m, pausedOutcome
                        fresh.RunId, 20m, otherOutcome
                    ]
                finally
                    cleanup ()
            }

            test "an append-by-run table raced at its head swap keeps one commit record a committed sequence" {
                let storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh =
                    world FactTableHistoryMode.AppendByRun (fun name ->
                        name = headName (dailyTable "sku-daily" FactTableHistoryMode.AppendByRun))

                try
                    let pausedOutcome, otherOutcome =
                        raced
                            pausing
                            (first.Writer.Commit(scope, stale.RunId))
                            (second.Writer.Commit(scope, fresh.RunId))

                    settled storage second.Writer second.Facts inner scope table [
                        stale.RunId, 10m, pausedOutcome
                        fresh.RunId, 20m, otherOutcome
                    ]

                    if writer.Delegated then
                        // The stale commit was passed over: the commit that landed
                        // took the sequence after it. A record the stale commit
                        // leaves there (one whose delete the store refused) is not
                        // read as history: a read as of a time before the landed
                        // commit answers the commit before it, never the stale run.
                        let tables = DelegateTableStore(storage)

                        let landed =
                            match tables.Committed(scope.ScopeId, table.Id) |> Async.RunSynchronously with
                            | Ok(Some c) -> c
                            | other -> failtestf "the head: %A" other

                        let dayOne =
                            match tables.At(scope.ScopeId, table.Id, t0.AddHours 1.0) |> Async.RunSynchronously with
                            | Ok(Some state) -> state.Run
                            | other -> failtestf "the first commit: %A" other

                        if landed.Run.Watermark.Sequence > 2L then
                            let left: DelegateCommitRecord = {
                                Run = {
                                    landed.Run with
                                        RunId = stale.RunId
                                        Watermark = {
                                            landed.Run.Watermark with
                                                Sequence = 2L
                                                CommittedAt = t0.AddDays 1.0
                                        }
                                }
                                Replaced = []
                                Written = []
                                Base = Some 1L
                            }

                            storage.Upload(
                                scope.ScopeId,
                                tables.CommitName table.Id 2L,
                                Text.Encoding.UTF8.GetBytes(FactTableBlobIo.serialize left)
                            )
                            |> Async.RunSynchronously
                            |> Result.mapError failtest
                            |> ignore

                            match tables.At(scope.ScopeId, table.Id, t0.AddDays 1.5) |> Async.RunSynchronously with
                            | Ok(Some state) ->
                                Expect.equal state.Run.RunId dayOne.RunId "the commit before the landed one"
                            | other -> failtestf "the commit before the landed one: %A" other
                        else
                            failtestf
                                "%s: the landed commit took sequence %d, not one past the stale commit's"
                                binding
                                landed.Run.Watermark.Sequence
                finally
                    cleanup ()
            }

            test "a fresh commit paused at its head swap holds the table against a stale one, which writes nothing" {
                // The fresh run is paused; the stale run commits beside it.
                let storage, cleanup, _, first, second, inner, scope, table, stale, fresh =
                    world FactTableHistoryMode.Replace (fun _ -> false)

                let pausing = PausingStorage(storage, (fun name -> name = headName table))

                let paused, _ = writer.On pausing (fun () -> t0.AddDays 2.0) [ table ] registry

                try
                    let pausedOutcome, otherOutcome =
                        raced
                            pausing
                            (paused.Writer.Commit(scope, fresh.RunId))
                            (first.Writer.Commit(scope, stale.RunId))

                    settled storage second.Writer second.Facts inner scope table [
                        fresh.RunId, 20m, pausedOutcome
                        stale.RunId, 10m, otherOutcome
                    ]
                finally
                    cleanup ()
            }

            // ─── A head write answered wrongly, and the paths after the intent ──

            for answer, scripted in
                [
                    "a precondition failure", AppliedThenMismatch
                    "a failure", AppliedThenFailed
                ] do
                test $"a head write the store applied but answered with {answer} is the commit's own, and lands" {
                    let storage, cleanup, _, _, second, inner, scope, table, _, fresh =
                        world FactTableHistoryMode.Replace (fun _ -> false)

                    let answered =
                        ScriptedStorage(
                            storage,
                            scriptedFirst 1 (fun call name -> call = "write" && name = headName table) scripted
                        )

                    let replica, _ = writer.On answered (fun () -> t0.AddDays 2.0) [ table ] registry

                    try
                        let outcome = replica.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously

                        settled storage second.Writer second.Facts inner scope table [ fresh.RunId, 20m, outcome ]
                    finally
                        cleanup ()
                }

            test "a commit that fails after taking its sequence never shares it: the next commit takes the one after" {
                // A chunk write fails, after the intent is taken: the attempt
                // never issued its head write, so it is discarded and its
                // sequence burned.
                let storage, cleanup, _, _, second, inner, scope, table, _, fresh =
                    world FactTableHistoryMode.Replace (fun _ -> false)

                let chunks = layout.ChunkPrefix

                let failing =
                    ScriptedStorage(
                        storage,
                        scriptedFirst
                            1
                            (fun call name -> call = "write" && name.StartsWith(chunks, StringComparison.Ordinal))
                            Fail
                    )

                let replica, _ = writer.On failing (fun () -> t0.AddDays 2.0) [ table ] registry

                try
                    match replica.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously with
                    | Ok _ -> failtest "the chunk write was to fail"
                    | Error _ -> ()

                    match
                        FactTableBlobIo.tryGet<FactTableCommitIntent> storage scope.ScopeId (layout.IntentName table.Id)
                        |> Async.RunSynchronously
                    with
                    | Ok(Some intent) ->
                        Expect.equal (intent.Sequence, intent.Released) (2L, true) "the failed commit burned sequence 2"
                    | other -> failtestf "the intent: %A" other

                    let retried = second.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously

                    match retried with
                    | Ok c ->
                        Expect.equal c.Watermark.Sequence 3L "the sequence the failed commit took is never taken again"
                    | Error e -> failtestf "the retry: %s" (FactTableWriteError.describe e)

                    settled storage second.Writer second.Facts inner scope table [ fresh.RunId, 20m, retried ]
                finally
                    cleanup ()
            }

            test "a commit that stopped holding its sequence holds the table no longer than its run does" {
                // The chunk write fails and so does the give-back: what a process
                // that stops after taking its sequence leaves.
                let storage, cleanup, _, _, second, inner, scope, table, _, fresh =
                    world FactTableHistoryMode.Replace (fun _ -> false)

                let intent = layout.IntentName table.Id
                let chunks = layout.ChunkPrefix
                let intentWrites = ref 0

                let stopping =
                    ScriptedStorage(
                        storage,
                        fun call name ->
                            if call = "write" && name.StartsWith(chunks, StringComparison.Ordinal) then
                                Fail
                            elif call = "write" && name = intent then
                                intentWrites.Value <- intentWrites.Value + 1
                                if intentWrites.Value > 1 then Fail else Pass
                            else
                                Pass
                    )

                let replica, _ = writer.On stopping (fun () -> t0.AddDays 2.0) [ table ] registry

                try
                    match replica.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously with
                    | Ok _ -> failtest "the chunk write was to fail"
                    | Error _ -> ()

                    // The run's own retry passes the held sequence over.
                    let retried = second.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously
                    settled storage second.Writer second.Facts inner scope table [ fresh.RunId, 20m, retried ]
                finally
                    cleanup ()
            }

            test
                "two calls committing one run, one of them failing after it took a sequence, leave the table open to the next run" {
                let storage, cleanup, pausing, first, second, inner, scope, table, _, fresh =
                    world FactTableHistoryMode.Replace (fun name ->
                        name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))

                let intent = layout.IntentName table.Id
                let chunks = layout.ChunkPrefix
                let intentWrites = ref 0

                // The second call fails at its chunks and cannot give its
                // sequence back.
                let failing =
                    ScriptedStorage(
                        storage,
                        fun call name ->
                            if call = "write" && name.StartsWith(chunks, StringComparison.Ordinal) then
                                Fail
                            elif call = "write" && name = intent then
                                intentWrites.Value <- intentWrites.Value + 1
                                if intentWrites.Value > 1 then Fail else Pass
                            else
                                Pass
                    )

                let replica, _ = writer.On failing (fun () -> t0.AddDays 2.0) [ table ] registry

                try
                    let firstCall, secondCall =
                        raced
                            pausing
                            (first.Writer.Commit(scope, fresh.RunId))
                            (replica.Writer.Commit(scope, fresh.RunId))

                    Expect.isOk firstCall "the first call lands"
                    Expect.isError secondCall "the second call failed"

                    let next =
                        ok
                            "open the next run"
                            (second.Writer.OpenRun(
                                scope,
                                table.Id,
                                options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 2))
                            ))

                    ok "stage" (second.Writer.WriteRows(scope, next.RunId, [ dayRow 2 "acme" "a1" 30m ]))
                    |> ignore

                    let landed = second.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously

                    settled storage second.Writer second.Facts inner scope table [ next.RunId, 30m, landed ]
                finally
                    cleanup ()
            }

            test "a stalled second call of a run that has committed never rejects it" {
                let storage, cleanup, pausing, first, second, inner, scope, table, _, fresh =
                    world FactTableHistoryMode.Replace (fun name ->
                        name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))

                try
                    let mutable later = None

                    let firstCall, secondCall =
                        raced
                            pausing
                            (first.Writer.Commit(scope, fresh.RunId))
                            (async {
                                let! landed = second.Writer.Commit(scope, fresh.RunId)

                                // Another run opens and lands while the first call
                                // is stalled.
                                let next =
                                    ok
                                        "open the next run"
                                        (second.Writer.OpenRun(
                                            scope,
                                            table.Id,
                                            options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 2))
                                        ))

                                ok "stage" (second.Writer.WriteRows(scope, next.RunId, [ dayRow 2 "acme" "a1" 30m ]))
                                |> ignore

                                let! nextLanded = second.Writer.Commit(scope, next.RunId)
                                later <- Some(next.RunId, nextLanded)
                                return landed
                            })

                    let landed =
                        match secondCall with
                        | Ok c -> c
                        | Error e -> failtestf "the second call: %s" (FactTableWriteError.describe e)

                    match firstCall with
                    | Ok c ->
                        Expect.equal c.Watermark landed.Watermark "the stalled call answers the commit that landed"
                    | Error(FactTableCommitConflict _) -> ()
                    | Error e -> failtestf "the stalled call: %s" (FactTableWriteError.describe e)

                    match
                        ok "runs" (second.Writer.Runs(scope, table.Id))
                        |> List.tryFind (fun r -> r.RunId = fresh.RunId)
                        |> Option.map _.Status
                    with
                    | Some(FactTableRunStatus.Committed c) ->
                        Expect.equal c.Watermark landed.Watermark "the run's record is its commit"
                    | other -> failtestf "the committed run's record: %A" other

                    let nextRun, nextLanded = later.Value

                    settled storage second.Writer second.Facts inner scope table [ nextRun, 30m, nextLanded ]
                finally
                    cleanup ()
            }

            if writer.Delegated then
                test "a winner stalled after its head swap does not move the fact tier back past a later commit" {
                    let storage, cleanup = storageOf ()
                    let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
                    let tally = sprintf "%stallies/%s.json" root table.Id
                    let pausing = PausingStorage(storage, (fun name -> name = tally))
                    let now = ref t0
                    let clock () = now.Value
                    let first, _ = writer.On pausing clock [ table ] registry
                    let second, inner = writer.On storage clock [ table ] registry
                    let scope = TestScope.resolved first.ScopeA

                    let staged (writer: IFactTableWriter) (revenue: decimal) =
                        let run =
                            ok
                                "open"
                                (writer.OpenRun(
                                    scope,
                                    table.Id,
                                    options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 2))
                                ))

                        ok "stage" (writer.WriteRows(scope, run.RunId, [ dayRow 2 "acme" "a1" revenue ]))
                        |> ignore

                        run

                    try
                        let dayOne = ok "open day 1" (second.Writer.OpenRun(scope, table.Id))

                        ok "stage day 1" (second.Writer.WriteRows(scope, dayOne.RunId, [ dayRow 1 "acme" "a1" 1m ]))
                        |> ignore

                        ok "commit day 1" (second.Writer.Commit(scope, dayOne.RunId)) |> ignore
                        // The tally write the pause waits at is the next commit's,
                        // after its head swap.
                        let late = staged first.Writer 10m
                        now.Value <- t0.AddDays 2.0
                        let mutable later = None

                        let stalled, _ =
                            raced
                                pausing
                                (first.Writer.Commit(scope, late.RunId))
                                (async {
                                    // The stalled run is past its cadence, so a run
                                    // opens over its head and lands.
                                    let next = staged second.Writer 20m
                                    let! landed = second.Writer.Commit(scope, next.RunId)
                                    later <- Some(next.RunId, landed)
                                    return landed
                                })

                        Expect.isOk stalled "the stalled run landed first"
                        let next, landed = later.Value

                        let commit =
                            match landed with
                            | Ok c -> c
                            | Error e -> failtestf "the later run: %s" (FactTableWriteError.describe e)

                        let records =
                            inner.Query(
                                scope,
                                {
                                    FactQuery.all with
                                        Metric = Some(MetricRef "revenue")
                                }
                            )
                            |> TestScope.ok
                            |> Async.RunSynchronously
                            |> List.filter (fun f -> List.isEmpty f.Subject.Path)

                        Expect.equal
                            (records |> List.map _.Evidence.ResultRef)
                            [ Some(FactTableWatermark.render commit.Watermark) ]
                            (sprintf "%s: the record fact names the later commit, run %s" binding next)

                        Expect.equal
                            (oneAt second.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)).Value
                            (KernelFixtures.scalar 20m)
                            "the table reads the later commit"
                    finally
                        cleanup ()
                }

            test "three commits racing for one table leave one head" {
                let storage, cleanup = storageOf ()
                let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
                let head = headName table
                let pausingA = PausingStorage(storage, (fun name -> name = head))
                let pausingB = PausingStorage(storage, (fun name -> name = head))
                let now = ref t0
                let clock () = now.Value
                let a, _ = writer.On pausingA clock [ table ] registry
                let b, _ = writer.On pausingB clock [ table ] registry
                let c, inner = writer.On storage clock [ table ] registry
                let scope = TestScope.resolved a.ScopeA

                let staged (writer: IFactTableWriter) (revenue: decimal) =
                    let run =
                        ok
                            "open"
                            (writer.OpenRun(
                                scope,
                                table.Id,
                                options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 2))
                            ))

                    ok "stage" (writer.WriteRows(scope, run.RunId, [ dayRow 2 "acme" "a1" revenue ]))
                    |> ignore

                    run

                try
                    let dayOne = ok "open day 1" (c.Writer.OpenRun(scope, table.Id))

                    ok "stage day 1" (c.Writer.WriteRows(scope, dayOne.RunId, [ dayRow 1 "acme" "a1" 1m ]))
                    |> ignore

                    ok "commit day 1" (c.Writer.Commit(scope, dayOne.RunId)) |> ignore

                    // Each run opens once the one before is past its cadence.
                    let runA = staged a.Writer 10m
                    now.Value <- t0.AddDays 2.0
                    let runB = staged b.Writer 20m
                    now.Value <- t0.AddDays 4.0
                    let runC = staged c.Writer 30m

                    let pendingA = Async.StartAsTask(a.Writer.Commit(scope, runA.RunId))

                    if not (pausingA.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the first commit never reached its head write"

                    let pendingB = Async.StartAsTask(b.Writer.Commit(scope, runB.RunId))

                    if not (pausingB.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the second commit never reached its head write"

                    let outcomeC = c.Writer.Commit(scope, runC.RunId) |> Async.RunSynchronously
                    pausingA.Release()
                    pausingB.Release()

                    if
                        not (
                            pendingA.Wait(TimeSpan.FromSeconds 30.0)
                            && pendingB.Wait(TimeSpan.FromSeconds 30.0)
                        )
                    then
                        failtest "a paused commit did not finish"

                    settled storage c.Writer c.Facts inner scope table [
                        runA.RunId, 10m, pendingA.Result
                        runB.RunId, 20m, pendingB.Result
                        runC.RunId, 30m, outcomeC
                    ]
                finally
                    cleanup ()
            }

            // ─── Sequences burned, ends that re-stamp, first commits ──────

            test "a burned sequence is never taken again, so a late write of the burned attempt never reaches the table" {
                let storage, cleanup, _, _, second, inner, scope, table, stale, fresh =
                    world FactTableHistoryMode.Replace (fun _ -> false)

                // The fresh run's first chunk write times out; its retry layer
                // sends it again later.
                let late =
                    LateStorage(storage, (fun name -> name.StartsWith(layout.ChunkPrefix, StringComparison.Ordinal)))

                let replica, _ = writer.On late (fun () -> t0.AddDays 2.0) [ table ] registry

                try
                    let burned = replica.Writer.Commit(scope, fresh.RunId) |> Async.RunSynchronously
                    Expect.isError burned "the commit whose chunk write timed out fails"
                    Expect.equal late.Held 1 "its chunk write is held back"

                    // Another run lands past the burned sequence.
                    let landed = ok "the other run's commit" (second.Writer.Commit(scope, stale.RunId))
                    Expect.equal landed.Watermark.Sequence 3L "the other run takes the sequence after the burned one"

                    late.ApplyLate()

                    Expect.equal
                        (oneAt second.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)).Value
                        (KernelFixtures.scalar 10m)
                        (sprintf "%s: the table reads the committed run's rows after the late write" binding)

                    let reader, _ = writer.On storage (fun () -> t0.AddDays 2.0) [ table ] registry

                    Expect.equal
                        (oneAt reader.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2)).Value
                        (KernelFixtures.scalar 10m)
                        "and so does a reader with no cache"

                    if writer.Delegated then
                        Expect.equal
                            (recordFacts inner scope)
                            [ Some(FactTableWatermark.render landed.Watermark) ]
                            "the record fact names the commit that landed"
                finally
                    cleanup ()
            }

            test "an end that re-stamps the head refuses a head write paused over it, and the run ends as the end said" {
                let storage, cleanup, pausing, first, second, inner, scope, table, stale, _ =
                    world FactTableHistoryMode.Replace (fun name ->
                        name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))

                try
                    let before = storedHead storage scope table
                    let pending = Async.StartAsTask(first.Writer.Commit(scope, stale.RunId))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit never reached its head write"

                    // The run is at its base: the end re-stamps the head.
                    match
                        second.Writer.Abandon(scope, stale.RunId, "the host gave up")
                        |> Async.RunSynchronously
                    with
                    | Ok record ->
                        match record.Status with
                        | FactTableRunStatus.Abandoned _ -> ()
                        | other -> failtestf "the end: %A" other
                    | Error e -> failtestf "the end: %s" (FactTableWriteError.describe e)

                    let restamped = storedHead storage scope table

                    Expect.equal
                        (restamped.RunId, restamped.Sequence)
                        (before.RunId, before.Sequence)
                        "the re-stamp names the same commit"

                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the paused commit did not finish"

                    match pending.Result with
                    | Error(FactTableStorageFailure message) ->
                        Expect.stringContains
                            message
                            "was written again at sequence"
                            "the paused head write is refused as written over by the re-stamp"
                    | other -> failtestf "%s: the paused head write is refused by the re-stamp: %A" binding other

                    Expect.equal
                        (let h = storedHead storage scope table in h.RunId, h.Sequence)
                        (before.RunId, before.Sequence)
                        (sprintf "%s: the head still names day 1" binding)

                    Expect.isEmpty
                        (cellAt second.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 2))
                        "the abandoned run's rows are not read"

                    match (recordOf storage scope stale.RunId).Status with
                    | FactTableRunStatus.Abandoned _ -> ()
                    | other -> failtestf "the run's record: %A" other

                    if writer.Delegated then
                        Expect.equal
                            (recordFacts inner scope)
                            [ Some(FactTableWatermark.render before.Commit.Watermark) ]
                            "the record fact names day 1"

                    Expect.notEqual restamped.Stamp before.Stamp "the re-stamp wrote a new stamp"
                finally
                    cleanup ()
            }

            test "two first commits of a table that has no head race for it, and one lands" {
                let storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh =
                    worldFrom
                        FactTableHistoryMode.Replace
                        (fun name -> name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))
                        false

                try
                    let pausedOutcome, otherOutcome =
                        raced
                            pausing
                            (first.Writer.Commit(scope, stale.RunId))
                            (second.Writer.Commit(scope, fresh.RunId))

                    settled storage second.Writer second.Facts inner scope table [
                        stale.RunId, 10m, pausedOutcome
                        fresh.RunId, 20m, otherOutcome
                    ]

                    Expect.equal
                        (storedHead storage scope table).SettledFrom
                        (Some 0L)
                        "the first head settles from the table's start"
                finally
                    cleanup ()
            }

            for layout in [ "a head holding every period"; "a head without its stamp and settling" ] do
                if writer.Delegated then
                    test $"a table whose head an earlier release wrote ({layout}) takes one of two racing commits" {
                        let storage, cleanup, pausing, first, second, inner, scope, table, stale, fresh =
                            world FactTableHistoryMode.Replace (fun name ->
                                name = headName (dailyTable "sku-daily" FactTableHistoryMode.Replace))

                        try
                            let tables = DelegateTableStore(storage)

                            let head =
                                match tables.PeriodHead(scope.ScopeId, table.Id) |> Async.RunSynchronously with
                                | Ok(Some head) -> head
                                | other -> failtestf "the head: %A" other

                            let put (value: 'T) =
                                match
                                    FactTableBlobIo.put storage scope.ScopeId (tables.PeriodHeadName table.Id) value
                                    |> Async.RunSynchronously
                                with
                                | Ok() -> ()
                                | Error e -> failtestf "the earlier head: %s" (FactTableWriteError.describe e)

                            if layout.StartsWith "a head holding" then
                                let periods =
                                    match tables.State(scope.ScopeId, table.Id) |> Async.RunSynchronously with
                                    | Ok(Some({
                                                  Image = DelegateImage.Indexed indexed
                                              })) ->
                                        match
                                            tables.IndexedEntries(scope.ScopeId, table.Id, indexed, None)
                                            |> Async.RunSynchronously
                                        with
                                        | Ok periods -> periods
                                        | Error e -> failtestf "the periods: %A" e
                                    | other -> failtestf "the state: %A" other

                                put {
                                    EarlierPeriodHead.Current = head.Current
                                    Periods = periods
                                }

                                for name in
                                    storage.List(scope.ScopeId, tables.IndexPrefix table.Id)
                                    |> Async.RunSynchronously do
                                    storage.Delete(scope.ScopeId, name) |> Async.RunSynchronously |> ignore
                            else
                                put {
                                    EarlierIndexedHead.Current = head.Current
                                    Periods = None
                                    Index = head.Index
                                }

                            let pausedOutcome, otherOutcome =
                                raced
                                    pausing
                                    (first.Writer.Commit(scope, stale.RunId))
                                    (second.Writer.Commit(scope, fresh.RunId))

                            settled storage second.Writer second.Facts inner scope table [
                                stale.RunId, 10m, pausedOutcome
                                fresh.RunId, 20m, otherOutcome
                            ]

                            Expect.equal
                                (oneAt second.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day 1)).Value
                                (KernelFixtures.scalar 1m)
                                "day 1 is carried"
                        finally
                            cleanup ()
                    }

            // ─── A commit's own head landed, then superseded ─────────────

            test "an attempt whose head landed and was superseded before it read the head again answers its commit" {
                let storage, cleanup, events, now, table, writerOn, main, inner, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let holding = HoldingStorage(storage, (fun name -> name = headName table))
                let held, _ = writerOn (holding :> IBlobStorage)

                try
                    let first = stagedOn main.Writer scope table 2 10m
                    now.Value <- t0.AddDays 2.0
                    let pending = Async.StartAsTask(held.Writer.Commit(scope, first.RunId))

                    if not (holding.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit never reached its head write"

                    // Its head has landed and its answer is held: another run,
                    // opened past its cadence, lands over it.
                    let next = stagedOn main.Writer scope table 3 30m
                    let over = ok "the commit over it" (main.Writer.Commit(scope, next.RunId))
                    Expect.equal over.Watermark.Sequence 3L "the next run lands over it"
                    holding.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the held commit did not finish"

                    match pending.Result with
                    | Ok commit -> Expect.equal commit.Watermark.Sequence 2L "the attempt answers its own commit"
                    | Error e -> failtestf "%s: the held commit: %s" binding (FactTableWriteError.describe e)

                    match (recordOf storage scope first.RunId).Status with
                    | FactTableRunStatus.Committed c -> Expect.equal c.Watermark.Sequence 2L "its record is its commit"
                    | other -> failtestf "its record: %A" other

                    let reader, _ = writerOn storage

                    for n, revenue in [ 1, 1m; 2, 10m; 3, 30m ] do
                        let read =
                            try
                                Ok (oneAt reader.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day n)).Value
                            with ex ->
                                Error ex.Message

                        match read with
                        | Ok value ->
                            Expect.equal
                                value
                                (KernelFixtures.scalar revenue)
                                (sprintf "%s: day %d reads its run's row" binding n)
                        | Error e ->
                            failtestf
                                "%s: day %d cannot be read; the superseded attempt deleted what the head names: %s"
                                binding
                                n
                                e

                    Expect.equal
                        (terminalAudits events scope first.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        "the run is audited once"
                finally
                    cleanup ()
            }

            // ─── What a landed run owes is never lost ────────────────────

            test "a commit whose record write was applied but answered as failed is completed by its retry" {
                let storage, cleanup, events, now, table, writerOn, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                try
                    let run = stagedOn main.Writer scope table 2 20m
                    now.Value <- t0.AddDays 1.0

                    let answered =
                        ScriptedStorage(
                            storage,
                            scriptedFirst
                                1
                                (fun call name -> call = "write" && name = layout.RecordName run.RunId)
                                AppliedThenFailed
                        )

                    let failing, _ = writerOn (answered :> IBlobStorage)

                    Expect.isError
                        (failing.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously)
                        "the commit fails"

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Committed _ -> ()
                    | other -> failtestf "the record write was applied: %A" other

                    match main.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Ok commit -> Expect.equal commit.Watermark.Sequence 2L "the retry answers the commit that landed"
                    | Error e -> failtestf "the retry: %s" (FactTableWriteError.describe e)

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        "the retry wrote the audit the failed call owed, once"

                    Expect.isEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "and reclaimed the run's staged rows"

                    ok "a second retry" (main.Writer.Commit(scope, run.RunId)) |> ignore

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        "a retry of a completed run audits nothing more"
                finally
                    cleanup ()
            }

            test "an end whose record write was applied but answered as failed is completed by the next end" {
                let storage, cleanup, events, _, table, writerOn, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                try
                    let run = stagedOn main.Writer scope table 2 20m

                    let answered =
                        ScriptedStorage(
                            storage,
                            scriptedFirst
                                1
                                (fun call name -> call = "write" && name = layout.RecordName run.RunId)
                                AppliedThenFailed
                        )

                    let failing, _ = writerOn (answered :> IBlobStorage)

                    Expect.isError
                        (failing.Writer.Abandon(scope, run.RunId, "the host gave up")
                         |> Async.RunSynchronously)
                        "the end fails"

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Abandoned _ -> ()
                    | other -> failtestf "the record write was applied: %A" other

                    match
                        main.Writer.Abandon(scope, run.RunId, "the host gave up")
                        |> Async.RunSynchronously
                    with
                    | Error(FactTableRunClosed _) -> ()
                    | other -> failtestf "the second end: %A" other

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunAbandonedType ]
                        "the second end wrote the audit the first owed, once"

                    Expect.isEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "and reclaimed the run's staged rows"
                finally
                    cleanup ()
            }

            test "a recovery that fails part-way is finished by the next, which audits the landed run once" {
                let storage, cleanup, events, now, table, writerOn, main, inner, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let head = headName table

                try
                    let run = stagedOn main.Writer scope table 2 20m
                    now.Value <- t0.AddDays 1.0

                    // The head write is applied and answered as failed, and the
                    // head cannot be read after it: the outcome is not known.
                    let headWritten = ref false

                    let unknown =
                        ScriptedStorage(
                            storage,
                            fun call name ->
                                if name <> head then
                                    Pass
                                elif call = "write" && not headWritten.Value then
                                    headWritten.Value <- true
                                    AppliedThenFailed
                                elif call = "read" && headWritten.Value then
                                    Fail
                                else
                                    Pass
                        )

                    let committing, _ = writerOn (unknown :> IBlobStorage)

                    match committing.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Error(FactTableStorageFailure why) ->
                        Expect.stringContains why "not known" "the outcome is not known"
                    | other -> failtestf "the commit: %A" other

                    // The first recovery's record write is applied and answered
                    // as failed.
                    let faulted =
                        ScriptedStorage(
                            storage,
                            scriptedFirst
                                1
                                (fun call name -> call = "write" && name = layout.RecordName run.RunId)
                                AppliedThenFailed
                        )

                    let recovering, _ = writerOn (faulted :> IBlobStorage)

                    Expect.isError
                        (recovering.Writer.Abandon(scope, run.RunId, "recovery")
                         |> Async.RunSynchronously)
                        "the first recovery fails"

                    match main.Writer.Abandon(scope, run.RunId, "recovery") |> Async.RunSynchronously with
                    | Error(FactTableRunClosed _) -> ()
                    | other -> failtestf "the second recovery: %A" other

                    let commit =
                        match (recordOf storage scope run.RunId).Status with
                        | FactTableRunStatus.Committed c -> c
                        | other -> failtestf "the run landed: %A" other

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        (sprintf "%s: the landed run is audited once" binding)

                    Expect.isEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "its staged rows are reclaimed"

                    if writer.Delegated then
                        Expect.equal
                            (recordFacts inner scope)
                            [ Some(FactTableWatermark.render commit.Watermark) ]
                            "the record fact names its commit"
                finally
                    cleanup ()
            }

            test "a run whose head landed and whose call stopped is refreshed by the end that settles it" {
                let storage, cleanup, events, now, table, _, main, inner, scope =
                    sharedWorld FactTableHistoryMode.Replace

                // The landing call stops at the fact tier's first write: after
                // its head write, before its refresh.
                let pausing =
                    PausingStorage(storage, (fun name -> not (name.StartsWith(root, StringComparison.Ordinal))))

                let stopped, _ =
                    writer.Over pausing pausing events (fun () -> now.Value) [ table ] registry

                try
                    let run = stagedOn main.Writer scope table 2 20m
                    now.Value <- t0.AddDays 1.0
                    let pending = Async.StartAsTask(stopped.Writer.Commit(scope, run.RunId))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit never reached its refresh"

                    let landed = storedHead storage scope table
                    Expect.equal landed.RunId run.RunId "the run's head landed"

                    match main.Writer.Abandon(scope, run.RunId, "recovery") |> Async.RunSynchronously with
                    | Error(FactTableRunClosed _) -> ()
                    | other -> failtestf "the end: %A" other

                    if writer.Delegated then
                        Expect.equal
                            (recordFacts inner scope)
                            [ Some(FactTableWatermark.render landed.Commit.Watermark) ]
                            (sprintf "%s: the end refreshed the fact tier to the landed commit" binding)

                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the stopped commit did not finish"

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        "the run is audited once"
                finally
                    cleanup ()
            }

            test
                "an abandon from a host that does not declare the table refuses a run whose head landed, and a declaring host settles it" {
                let storage, cleanup, events, now, table, _, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                // The landing call stops at the fact tier's first write: after
                // its head write, before its refresh.
                let pausing =
                    PausingStorage(storage, (fun name -> not (name.StartsWith(root, StringComparison.Ordinal))))

                let stopped, _ =
                    writer.Over pausing pausing events (fun () -> now.Value) [ table ] registry

                let undeclared, _ =
                    writer.Over storage storage events (fun () -> now.Value) [] registry

                try
                    let run = stagedOn main.Writer scope table 2 20m
                    now.Value <- t0.AddDays 1.0
                    let pending = Async.StartAsTask(stopped.Writer.Commit(scope, run.RunId))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit never reached its refresh"

                    Expect.equal (storedHead storage scope table).RunId run.RunId "the run's head landed"

                    match undeclared.Writer.Abandon(scope, run.RunId, "gone") |> Async.RunSynchronously with
                    | Error e ->
                        Expect.stringContains
                            (FactTableWriteError.describe e)
                            "A host that declares the table must finish the commit"
                            (sprintf "%s: the refusal says who finishes it" binding)
                    | Ok r -> failtestf "%s: the abandon: %A" binding r

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Open -> ()
                    | other -> failtestf "%s: the record is left open: %A" binding other

                    Expect.isNonEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "its staged rows stay"

                    match main.Writer.Abandon(scope, run.RunId, "recovery") |> Async.RunSynchronously with
                    | Error(FactTableRunClosed _) -> ()
                    | other -> failtestf "%s: the declaring host's end: %A" binding other

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Committed _ -> ()
                    | other -> failtestf "%s: the declaring host settles it: %A" binding other

                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the stopped commit did not finish"
                finally
                    cleanup ()
            }

            test
                "an abandon from a host that does not declare the table ends an open run whose head never landed, and sweeps it" {
                let storage, cleanup, events, now, table, _, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let undeclared, _ =
                    writer.Over storage storage events (fun () -> now.Value) [] registry

                try
                    let run = stagedOn main.Writer scope table 2 20m

                    match undeclared.Writer.Abandon(scope, run.RunId, "gone") |> Async.RunSynchronously with
                    | Ok({
                             Status = FactTableRunStatus.Abandoned _
                         }) -> ()
                    | other -> failtestf "%s: the abandon: %A" binding other

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Abandoned _ -> ()
                    | other -> failtestf "%s: the record: %A" binding other

                    Expect.isEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "its staged rows are swept"
                finally
                    cleanup ()
            }

            // ─── A head that cannot be read ends nothing ─────────────────

            for lingering in [ false; true ] do
                let label =
                    if lingering then
                        "beside a lingering head of the earlier layout"
                    else
                        "that reads absent"

                if writer.Delegated || not lingering then
                    test $"a commit whose head read fails ({label}) answers a retryable failure and leaves its run open" {
                        let storage, cleanup, _, now, table, writerOn, main, _, scope =
                            sharedWorld FactTableHistoryMode.Replace

                        let tables = DelegateTableStore(storage)
                        let head = headName table

                        try
                            if lingering then
                                // An earlier layout's head left behind, naming day 1,
                                // and a commit past it.
                                let dayOne =
                                    match tables.PeriodHead(scope.ScopeId, table.Id) |> Async.RunSynchronously with
                                    | Ok(Some head) -> head.Current
                                    | other -> failtestf "the head: %A" other

                                match
                                    FactTableBlobIo.put storage scope.ScopeId (tables.HeadName table.Id) {
                                        DelegateTableHead.Commits = [ dayOne ]
                                    }
                                    |> Async.RunSynchronously
                                with
                                | Ok() -> ()
                                | Error e -> failtestf "the earlier head: %s" (FactTableWriteError.describe e)

                                now.Value <- t0.AddDays 1.0
                                let two = stagedOn main.Writer scope table 2 2m
                                ok "day 2" (main.Writer.Commit(scope, two.RunId)) |> ignore

                            now.Value <- now.Value.AddDays 1.0
                            let run = stagedOn main.Writer scope table 3 30m
                            let based = run.BaseSequence

                            // Every read of the head fails, and so does its check.
                            let blind =
                                ScriptedStorage(
                                    storage,
                                    fun call name ->
                                        if name = head && (call = "read" || call = "exists") then
                                            Fail
                                        else
                                            Pass
                                )

                            let reading, _ = writerOn (blind :> IBlobStorage)

                            match reading.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                            | Error(FactTableStorageFailure _) -> ()
                            | other -> failtestf "%s: the commit over an unread head: %A" binding other

                            match (recordOf storage scope run.RunId).Status with
                            | FactTableRunStatus.Open -> ()
                            | other -> failtestf "the run is left open: %A" other

                            match main.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                            | Ok commit ->
                                Expect.isGreaterThan
                                    commit.Watermark.Sequence
                                    based
                                    "the retry lands past the run's base"
                            | Error e -> failtestf "the retry: %s" (FactTableWriteError.describe e)
                        finally
                            cleanup ()
                    }

            // ─── A warm read reads what it read once, once ───────────────

            if writer.Delegated then
                test "point reads of a table of computed runs read no provenance or lineages after the first" {
                    let storage, cleanup, _, now, table, writerOn, main, _, scope =
                        sharedWorld FactTableHistoryMode.Replace

                    let tables = DelegateTableStore(storage)
                    let lineages = tables.LineagesName table.Id
                    let reads = Collections.Concurrent.ConcurrentQueue<string>()

                    let watched =
                        ScriptedStorage(
                            storage,
                            fun call name ->
                                if
                                    (call = "read" || call = "exists")
                                    && (name = lineages
                                        || name.StartsWith(tables.ProvenanceRoot, StringComparison.Ordinal))
                                then
                                    reads.Enqueue(sprintf "%s %s" call name)

                                Pass
                        )

                    try
                        now.Value <- t0.AddDays 1.0
                        let two = stagedOn main.Writer scope table 2 2m
                        ok "day 2" (main.Writer.Commit(scope, two.RunId)) |> ignore
                        let reader, _ = writerOn (watched :> IBlobStorage)

                        let readBoth () =
                            for n, revenue in [ 1, 1m; 2, 2m ] do
                                Expect.equal
                                    (oneAt reader.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] (day n)).Value
                                    (KernelFixtures.scalar revenue)
                                    (sprintf "day %d reads its run's row" n)

                        readBoth ()
                        reads.Clear()

                        for _ in 1..5 do
                            readBoth ()

                        Expect.isEmpty
                            (List.ofSeq reads)
                            (sprintf
                                "%s: five more reads of each day read neither the provenance nor the lineages"
                                binding)
                    finally
                        cleanup ()
                }

            // ─── An audit that cannot be written loses nothing else ──────

            test
                "a commit whose audit write fails still keys its run as committed and reclaims its rows, and its retry audits it once" {
                let storage, cleanup, events, now, table, _, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let failNext = ref true

                let failing =
                    { new IEventStore with
                        member _.Write evt =
                            if failNext.Value && evt.EventType = FactTableEvents.RunCommittedType then
                                failNext.Value <- false

                                async.Return(
                                    Error(
                                        EventStoreError.WriteFailed(evt.ScopeId, evt.Id, "the log", "scripted failure")
                                    )
                                )
                            else
                                events.Write evt

                        member _.ReadAll scopeId = events.ReadAll scopeId
                        member _.ReadByType(scopeId, eventType) = events.ReadByType(scopeId, eventType)
                        member _.ReadBySource(scopeId, source) = events.ReadBySource(scopeId, source)
                        member _.ListScopes() = events.ListScopes()

                        member _.Erase(scopeId, subject, policy, dryRun) =
                            events.Erase(scopeId, subject, policy, dryRun)
                    }

                let auditless, _ =
                    writer.Over storage storage failing (fun () -> now.Value) [ table ] registry

                try
                    let run = stagedOn main.Writer scope table 2 20m
                    now.Value <- t0.AddDays 1.0

                    let answered =
                        try
                            Choice1Of3(auditless.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously)
                        with
                        | EventStoreWriteFailed error -> Choice2Of3 error
                        | ex -> Choice3Of3 ex.Message

                    match answered with
                    | Choice2Of3(EventStoreError.WriteFailed(_, _, _, "scripted failure")) -> ()
                    | other -> failtestf "%s: the commit answers the audit failure, not %A" binding other

                    match (recordOf storage scope run.RunId).Status with
                    | FactTableRunStatus.Committed _ -> ()
                    | other -> failtestf "the run's record: %A" other

                    // The run index keys a run as committed only from the
                    // record written after its commit; its open wrote the
                    // latest-run pointer already.
                    let committedKeys =
                        storage.List(scope.ScopeId, sprintf "%srun-index/%s/committed/" root table.Id)
                        |> Async.RunSynchronously

                    Expect.isTrue
                        (committedKeys |> List.exists _.EndsWith(run.RunId))
                        (sprintf "%s: the run index keys the run as committed: %A" binding committedKeys)

                    Expect.isEmpty
                        (storage.List(scope.ScopeId, layout.StagedPrefix run.RunId)
                         |> Async.RunSynchronously)
                        "the run's staged rows are reclaimed"

                    Expect.isEmpty (terminalAudits events scope run.RunId) "the audit was not written"

                    match main.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Ok commit -> Expect.equal commit.Watermark.Sequence 2L "the retry answers the commit"
                    | Error e -> failtestf "the retry: %s" (FactTableWriteError.describe e)

                    Expect.equal
                        (terminalAudits events scope run.RunId)
                        [ FactTableEvents.RunCommittedType ]
                        "the retry wrote the audit, once"
                finally
                    cleanup ()
            }

            // ─── A holder whose record is gone ───────────────────────────

            test
                "a commit over an intent whose holder has no record names the intent to remove, and lands once it is removed" {
                let storage, cleanup, _, now, table, _, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let intent = layout.IntentName table.Id

                try
                    // A run took sequence 2 and stopped, and its record was then
                    // removed by something other than the writer.
                    match
                        FactTableBlobIo.put storage scope.ScopeId intent {
                            FactTableCommitIntent.Run = "a-run-with-no-record"
                            Sequence = 2L
                            Released = false
                            Nonce = "planted"
                            Missed = false
                        }
                        |> Async.RunSynchronously
                    with
                    | Ok() -> ()
                    | Error e -> failtestf "the planted intent: %s" (FactTableWriteError.describe e)

                    now.Value <- t0.AddDays 1.0
                    let run = stagedOn main.Writer scope table 2 20m

                    match main.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Error(FactTableStorageFailure message) ->
                        Expect.stringContains message intent (sprintf "%s: the refusal names the intent" binding)
                        Expect.stringContains message "every writer" "and says when it is safe to remove"

                        Expect.stringContains
                            message
                            "has drained"
                            "and that a stopped commit's writes must have drained"
                    | other -> failtestf "the commit over the planted intent: %A" other

                    storage.Delete(scope.ScopeId, intent) |> Async.RunSynchronously |> ignore

                    match main.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Ok commit ->
                        Expect.equal commit.Watermark.Sequence 2L "the commit lands once the intent is removed"
                    | Error e -> failtestf "the commit after the removal: %s" (FactTableWriteError.describe e)
                finally
                    cleanup ()
            }

            // ─── A recreated record tidies nothing, in any settler ───────

            test "two settlers of a landed run whose record is gone tidy nothing from a guessed base" {
                let storage, cleanup, events, now, table, writerOn, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                let head = headName table

                let inAreas (name: string) =
                    layout.Areas
                    |> List.exists (fun area -> name.StartsWith(root + area + "/", StringComparison.Ordinal))

                // An attempt whose head write fails and whose deletes are
                // refused leaves its root at its sequence; a writer whose
                // deletes are refused leaves it there when it lands past it.
                let headless =
                    ScriptedStorage(
                        storage,
                        fun call name ->
                            if (call = "write" && name = head) || (call = "delete" && inAreas name) then
                                Fail
                            else
                                Pass
                    )

                let undeleting =
                    ScriptedStorage(storage, fun call name -> if call = "delete" && inAreas name then Fail else Pass)

                let failed, _ = writerOn (headless :> IBlobStorage)
                let keeping, _ = writerOn (undeleting :> IBlobStorage)

                // A day of December: another range of the period index than
                // September's.
                let december (d: int) =
                    KernelFixtures.period
                        (DateTime(2026, 12, d, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 12, d + 1, 0, 0, 0, DateTimeKind.Utc))
                        (Some(sprintf "2026-12-%02d" d))

                let stagedAt (period: TemporalExtent) (revenue: decimal) =
                    let run =
                        ok
                            "open"
                            (main.Writer.OpenRun(
                                scope,
                                table.Id,
                                options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice period)
                            ))

                    ok
                        "stage"
                        (main.Writer.WriteRows(
                            scope,
                            run.RunId,
                            [
                                {
                                    dayRow 1 "acme" "a1" revenue with
                                        Period = period
                                }
                            ]
                        ))
                    |> ignore

                    run

                try
                    // Day 1 again, at 2: it never lands, and its root, which
                    // retires September's range as 1 wrote it, stays.
                    let again = stagedOn main.Writer scope table 1 5m

                    Expect.isError
                        (failed.Writer.Commit(scope, again.RunId) |> Async.RunSynchronously)
                        "the attempt at 2 fails"

                    // December 1 lands at 3, over 1, so September's range is
                    // still read as 1 wrote it.
                    now.Value <- t0.AddDays 2.0
                    let landed = stagedAt (december 1) 20m
                    let commit = ok "December 1" (keeping.Writer.Commit(scope, landed.RunId))
                    Expect.equal commit.Watermark.Sequence 3L "December 1 lands past the burned sequence"

                    // Two runs settle it once its record is removed by
                    // something other than the writer. The first stops in its
                    // refresh, before it reads the record; the second
                    // recreates the record and lands December 5.
                    let first = stagedOn main.Writer scope table 3 30m
                    now.Value <- t0.AddDays 4.0
                    let second = stagedAt (december 5) 50m

                    storage.Delete(scope.ScopeId, layout.RecordName landed.RunId)
                    |> Async.RunSynchronously
                    |> ignore

                    // The first settler waits before it reads the record: the
                    // delegated writer at its first read of the fact tier (its
                    // refresh's query), the default writer at the read itself.
                    let beforeRecord (name: string) =
                        if writer.Delegated then
                            not (name.StartsWith(root, StringComparison.Ordinal))
                        else
                            name = layout.RecordName landed.RunId

                    let reached = new Threading.ManualResetEventSlim(false)
                    let release = new Threading.ManualResetEventSlim(false)
                    let armed = ref true

                    // Whether this is the first such read, taking it if so.
                    let take () =
                        lock armed (fun () ->
                            let first = armed.Value
                            armed.Value <- false
                            first)

                    let holding =
                        ScriptedStorage(
                            storage,
                            fun call name ->
                                if call = "read" && beforeRecord name && take () then
                                    reached.Set()
                                    release.Wait(TimeSpan.FromSeconds 30.0) |> ignore

                                Pass
                        )

                    let paused, _ =
                        writer.Over holding holding events (fun () -> now.Value) [ table ] registry

                    let pending = Async.StartAsTask(paused.Writer.Commit(scope, first.RunId))

                    if not (reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the first settler never reached its refresh"

                    ok "the second run" (main.Writer.Commit(scope, second.RunId)) |> ignore
                    release.Set()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the first settler did not finish"

                    let reader, _ = writerOn storage

                    for period, revenue in [ day 1, 1m; december 1, 20m; december 5, 50m ] do
                        let read =
                            try
                                Ok (oneAt reader.Facts scope.ScopeId "revenue" [ "acme"; "a1" ] period).Value
                            with ex ->
                                Error ex.Message

                        match read with
                        | Ok value ->
                            Expect.equal
                                value
                                (KernelFixtures.scalar revenue)
                                (sprintf "%A reads its run's row" period.Label)
                        | Error e ->
                            failtestf
                                "%s: %A cannot be read; a settler tidied from the recreated record's guessed base: %s"
                                binding
                                period.Label
                                e
                finally
                    cleanup ()
            }

            // ─── A refresh that throws is a refresh that failed ──────────

            for path in [ "the next commit"; "an end" ] do
                if writer.Delegated then
                    test $"a settle whose refresh throws marks the refresh missed and still ends the run ({path})" {
                        let storage, cleanup = storageOf ()
                        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                        let now = ref t0
                        let table = table FactTableHistoryMode.Replace
                        let blind = ref false

                        // The fact tier answers its next query with a fault once
                        // `blind` is set, and later queries as it is.
                        let blinded () =
                            lock blind (fun () ->
                                let now = blind.Value
                                blind.Value <- false
                                now)

                        let blob = BlobFactStore.createWithRegistry storage events (Some registry)

                        let tier =
                            { new IFactStore with
                                member _.Assert(scope, draft) = blob.Assert(scope, draft)
                                member _.AssertBatch(scope, drafts) = blob.AssertBatch(scope, drafts)
                                member _.Get(scope, factId) = blob.Get(scope, factId)

                                member _.Query(scope, query) =
                                    if blinded () then
                                        async.Return(
                                            Error(FactStoreError.StorageFault("query", "the fact tier is unreachable"))
                                        )
                                    else
                                        blob.Query(scope, query)

                                member _.QueryWithCompetition(scope, query) = blob.QueryWithCompetition(scope, query)

                                member _.QuerySupersessionChain(scope, factId) =
                                    blob.QuerySupersessionChain(scope, factId)

                                member _.QueryPopulation(scope, query) = blob.QueryPopulation(scope, query)
                            }

                        let writerOver (over: IBlobStorage) =
                            writer.With over tier events (fun () -> now.Value) [ table ] registry

                        let w = writerOver storage
                        let scope = TestScope.resolved w.ScopeA

                        try
                            let dayOne = stagedOn w.Writer scope table 1 1m
                            ok "day 1" (w.Writer.Commit(scope, dayOne.RunId)) |> ignore

                            // Day 2's head lands, and its record write fails: the
                            // run is left open under the head.
                            let run = stagedOn w.Writer scope table 2 20m

                            let recordless =
                                ScriptedStorage(
                                    storage,
                                    fun call name ->
                                        if call = "write" && name = layout.RecordName run.RunId then
                                            Fail
                                        else
                                            Pass
                                )

                            Expect.isError
                                ((writerOver recordless).Writer.Commit(scope, run.RunId)
                                 |> Async.RunSynchronously)
                                "the record write fails"

                            now.Value <- t0.AddDays 2.0

                            // The intent's mark as each read of it finds it: the
                            // next commit's own landing refreshes every period and
                            // clears the mark, so it is read on the way.
                            let marks = Collections.Concurrent.ConcurrentQueue<bool>()

                            let watching =
                                ScriptedStorage(
                                    storage,
                                    fun call name ->
                                        if call = "read" && name = layout.IntentName table.Id then
                                            match
                                                FactTableBlobIo.tryGet<FactTableCommitIntent> storage scope.ScopeId name
                                                |> Async.RunSynchronously
                                            with
                                            | Ok(Some intent) -> marks.Enqueue intent.Missed
                                            | _ -> ()

                                        Pass
                                )

                            let answered =
                                try
                                    if path = "an end" then
                                        blind.Value <- true

                                        w.Writer.Abandon(scope, run.RunId, "recovery")
                                        |> Async.RunSynchronously
                                        |> Result.map ignore
                                        |> Ok
                                    else
                                        let next = stagedOn w.Writer scope table 3 30m
                                        blind.Value <- true

                                        (writerOver watching).Writer.Commit(scope, next.RunId)
                                        |> Async.RunSynchronously
                                        |> Result.map ignore
                                        |> Ok
                                with ex ->
                                    Error ex.Message

                            match answered, path with
                            | Error raised, _ -> failtestf "%s: the settle raised: %s" binding raised
                            | Ok(Error(FactTableRunClosed _)), "an end" -> ()
                            | Ok(Ok()), "the next commit" -> ()
                            | Ok other, _ -> failtestf "%s: %A" path other

                            match (recordOf storage scope run.RunId).Status with
                            | FactTableRunStatus.Committed _ -> ()
                            | other -> failtestf "the landed run's record: %A" other

                            if path = "an end" then
                                match
                                    FactTableBlobIo.tryGet<FactTableCommitIntent>
                                        storage
                                        scope.ScopeId
                                        (layout.IntentName table.Id)
                                    |> Async.RunSynchronously
                                with
                                | Ok(Some intent) -> Expect.isTrue intent.Missed "the refresh is marked missed"
                                | other -> failtestf "the intent: %A" other
                            else
                                Expect.contains
                                    (List.ofSeq marks)
                                    true
                                    "the next commit reads the intent marked missed by its settle of the landed run"
                        finally
                            cleanup ()
                    }

            // ─── A decorated store keeps its conditional writes ──────────

            test "a commit behind a decorator over a store with conditional writes takes them" {
                let storage, cleanup, _, now, table, writerOn, main, _, scope =
                    sharedWorld FactTableHistoryMode.Replace

                try
                    let counted = ConditionalCallCount(resilient storage)
                    let decorated, _ = writerOn (counted :> IBlobStorage)
                    now.Value <- t0.AddDays 2.0
                    let run = stagedOn decorated.Writer scope table 2 20m
                    let landed = ok "the commit" (decorated.Writer.Commit(scope, run.RunId))
                    Expect.equal landed.Watermark.Sequence 2L (sprintf "%s: the commit lands" binding)

                    Expect.isGreaterThan
                        counted.Calls
                        0
                        (sprintf "%s: the commit wrote through the decorator's conditional members" binding)

                    Expect.equal
                        ((ok "status" (main.Writer.Status(scope, table.Id))).LastCommit
                         |> Option.map _.Watermark.Sequence)
                        (Some 2L)
                        (sprintf "%s: the other writer reads the head it wrote" binding)
                finally
                    cleanup ()
            }
        ]

    testList $"IFactTableWriter — {writer.Name} — a table under two writers" [
        for binding, storageOf in conditionalBindings do
            race binding storageOf
        plainStoreTests writer
        explorerTests writer
    ]

/// Two commits to one delegated table, from two writers over one store,
/// race for its head.
let delegatedRaceTests = raceTests delegatedRaceWriter

/// Two commits to one table of the default writer, from two writers over one
/// store, race for its head.
let defaultRaceTests = raceTests defaultRaceWriter

// ─── The default writer's commit path ────────────────────────────────
//
// What only the default writer keeps: a commit whose head lands before its
// facts are asserted, settled by whichever call meets it next. Every case
// runs two writers over one store, on each binding with conditional writes;
// a commit is left landed and unsettled by failing the fact tier's writes
// while its head lands.

/// The default writer's names, and a table rewritten as a release before
/// the period layout kept it.
module private DefaultLayout =
    let headName (tableId: string) = $"_fact-tables/head/{tableId}.json"

    let snapshotName (tableId: string) (sequence: int64) =
        sprintf "_fact-tables/snapshots/%s/%020d.json" tableId sequence

    let periodsPrefix (tableId: string) = $"_fact-tables/periods/{tableId}/"

    let storedHead (storage: IBlobStorage) (scope: string) (tableId: string) =
        match
            FactTableBlobIo.tryGet<FactTableStoredHead> storage scope (headName tableId)
            |> Async.RunSynchronously
        with
        | Ok(Some head) -> head
        | Ok None -> failtestf "table %s has no head" tableId
        | Error e -> failtestf "head: %s" (FactTableWriteError.describe e)

    let listed (storage: IBlobStorage) (scope: string) (prefix: string) =
        storage.List(scope, prefix) |> Async.RunSynchronously |> List.sort

    let exists (storage: IBlobStorage) (scope: string) (name: string) =
        storage.Exists(scope, name) |> Async.RunSynchronously

    let indexPrefix (tableId: string) = $"_fact-tables/index/{tableId}/"

    /// The table's committed periods, from the period index its head names.
    let periodsOf (storage: IBlobStorage) (scope: string) (tableId: string) =
        let head = storedHead storage scope tableId

        let index =
            match FactTableStoredHead.indexOf head with
            | Some index -> index
            | None -> failtestf "the head of %s names no period index" tableId

        let read = async {
            match! FactTablePeriodIndex.readRoot storage scope tableId index head.Commit.Watermark.ContentDigest with
            | Error e -> return Error e
            | Ok root ->
                return!
                    FactTablePeriodIndex.readParts
                        (FactTablePeriodIndex.readPart storage scope (indexPrefix tableId))
                        root.Ranges
        }

        match Async.RunSynchronously read with
        | Ok periods -> periods
        | Error e -> failtestf "the period index: %s" (FactTableWriteError.describe e)

    /// Rewrite a table's committed rows as a release before the period layout
    /// kept them: the public head, naming one whole-table snapshot.
    let toWholeTable (storage: IBlobStorage) (scope: string) (tableId: string) =
        let head = storedHead storage scope tableId

        let rows =
            match
                FactTablePeriodLayout.read
                    storage
                    scope
                    (fun chunk -> $"{periodsPrefix tableId}{chunk}.json")
                    (fun (r: FactTableSnapshotRow) -> r.From, r.To)
                    (periodsOf storage scope tableId)
                |> Async.RunSynchronously
            with
            | Ok rows -> rows |> List.sortBy (fun r -> r.Subject, r.From, r.To)
            | Error e -> failtestf "chunks: %s" (FactTableWriteError.describe e)

        let put name value =
            match FactTableBlobIo.put storage scope name value |> Async.RunSynchronously with
            | Ok() -> ()
            | Error e -> failtestf "put %s: %s" name (FactTableWriteError.describe e)

        put
            (snapshotName tableId head.Sequence)
            ({
                TableId = tableId
                Sequence = head.Sequence
                Rows = rows
            }
            : FactTableSnapshot)

        put (headName tableId) {
            FactTableHead.Sequence = head.Sequence
            RunId = head.RunId
            Commit = head.Commit
        }

        for blob in
            listed storage scope (periodsPrefix tableId)
            @ listed storage scope (indexPrefix tableId) do
            storage.Delete(scope, blob) |> Async.RunSynchronously |> ignore

open DefaultLayout

/// The default writer's head as the release before this one reads it.
[<RequireQualifiedAccess>]
type private IndexedReleaseHead = {
    Sequence: int64
    RunId: string
    Commit: FactTableCommit
    Periods: FactTablePeriodEntry list option
    Index: string option
}

/// The default writer's head as the release before the period index reads
/// it.
[<RequireQualifiedAccess>]
type private PeriodReleaseHead = {
    Sequence: int64
    RunId: string
    Commit: FactTableCommit
    Periods: FactTablePeriodEntry list option
}

/// The trace warnings a case raises, while it runs.
type private TraceWarnings() =
    inherit Diagnostics.TraceListener()
    let lines = Collections.Concurrent.ConcurrentQueue<string>()

    /// The lines written that name `text`.
    member _.Naming(text: string) =
        lines |> Seq.filter (fun line -> line.Contains text) |> List.ofSeq

    override _.Write(message: string) = lines.Enqueue message
    override _.WriteLine(message: string) = lines.Enqueue message

/// A commit that lands and is settled by whichever call meets it, on the
/// default writer.
let defaultCommitPathTests =
    let writer = defaultRaceWriter
    let layout = writer.Layout
    let root = writer.Root

    let cases (binding: string) (storageOf: unit -> IBlobStorage * (unit -> unit)) =
        // Two hosts declaring one table, one declaring none, and the fact
        // tier, over one store; `blocked` fails every write of the fact tier.
        let world (history: FactTableHistoryMode) =
            let storage, cleanup = storageOf ()
            let blocked = ref false

            let factStorage =
                ScriptedStorage(
                    storage,
                    fun call name ->
                        if
                            blocked.Value
                            && call = "write"
                            && not (name.StartsWith(root, StringComparison.Ordinal))
                        then
                            Fail
                        else
                            Pass
                )
                :> IBlobStorage

            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let now = ref t0
            let table = dailyTable "sku-daily" history

            let hostOn (over: IBlobStorage) (tables: FactTableDefinition list) =
                fst (writer.Over over factStorage events (fun () -> now.Value) tables registry)

            let first = hostOn storage [ table ]
            let scope = TestScope.resolved first.ScopeA
            storage, cleanup, blocked, now, table, hostOn, first, scope

        let staged (host: FactTableWriterFixture) (scope: ResolvedScope) (table: FactTableDefinition) rows (n: int) =
            let run =
                ok
                    "open"
                    (host.Writer.OpenRun(
                        scope,
                        table.Id,
                        options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day n))
                    ))

            ok "stage" (host.Writer.WriteRows(scope, run.RunId, rows)) |> ignore
            run

        let sliceOf (n: int) =
            FactTableRunOptions.none |> FactTableRunOptions.forSlice (day n)

        let stagedDay host scope table (n: int) (revenue: decimal) =
            staged host scope table [ dayRow n "acme" "a1" revenue ] n

        let recordOf (storage: IBlobStorage) (scope: ResolvedScope) (runId: string) =
            FactTableRunRecordIo.tryGet storage scope.ScopeId (layout.RecordName runId)
            |> Async.RunSynchronously

        let committedOf storage scope runId =
            match recordOf storage scope runId with
            | Ok(Some({
                          Status = FactTableRunStatus.Committed c
                      })) -> c
            | other -> failtestf "%s: the record of run %s: %A" binding runId other

        let isOpen storage scope runId =
            match recordOf storage scope runId with
            | Ok(Some({ Status = FactTableRunStatus.Open })) -> ()
            | other -> failtestf "%s: the run %s is left open: %A" binding runId other

        let headOf (storage: IBlobStorage) (scope: ResolvedScope) (table: FactTableDefinition) =
            match
                FactTableBlobIo.tryDownload storage scope.ScopeId (layout.HeadName table.Id)
                |> Async.RunSynchronously
            with
            | Ok(Some bytes) -> bytes, (layout.HeadOf bytes).Value
            | other -> failtestf "the head: %A" other

        let listed (storage: IBlobStorage) (scope: ResolvedScope) (prefix: string) =
            storage.List(scope.ScopeId, prefix) |> Async.RunSynchronously

        let revenueAt (host: FactTableWriterFixture) (scope: ResolvedScope) (sku: string) (n: int) =
            cellAt host.Facts scope.ScopeId "revenue" [ "acme"; sku ] (day n)
            |> List.map (fun f -> f.Value)

        // Every fact of the cells named, each a line, with the scope's run
        // ids (`runs`) named by their place.
        let factsIn (host: FactTableWriterFixture) (s: ResolvedScope) (runs: string list) (cells: (string * int) list) = [
            for sku, n in cells do
                for f in cellAt host.Facts s.ScopeId "revenue" [ "acme"; sku ] (day n) do
                    runs
                    |> List.indexed
                    |> List.fold
                        (fun (text: string) (i, id) -> text.Replace(id, $"run{i}"))
                        (sprintf
                            "%s day %d: %A %A %A %A %A %A"
                            sku
                            n
                            f.Value
                            f.Method
                            f.Disclosure
                            f.Evidence.ResultRef
                            f.Evidence.TriggerRef
                            f.Evidence.InputHashes)
        ]

        // The run's commit lands, and its facts are not written: the call
        // answers a failure to run again, and the run's record stays open.
        let landUnsettled (host: FactTableWriterFixture) scope (blocked: bool ref) (runId: string) =
            blocked.Value <- true

            let answered =
                try
                    host.Writer.Commit(scope, runId) |> Async.RunSynchronously
                finally
                    blocked.Value <- false

            match answered with
            | Error e ->
                let text = FactTableWriteError.describe e

                Expect.stringContains text "run the commit again" "a failure the next call retries"
                Expect.isFalse (text.Contains "repair") "not a refusal naming a repair"
            | Ok c -> failtestf "%s: the commit was to land unsettled: %A" binding c

        testList binding [

            test "a retry of a run whose own commit landed unsettled answers that commit and lands nothing again" {
                let storage, cleanup, blocked, _, table, _, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked run.RunId
                    let bytes, landed = headOf storage scope table
                    Expect.equal landed.RunId run.RunId "its head landed"

                    let intentOf () =
                        FactTableBlobIo.tryDownload storage scope.ScopeId (layout.IntentName table.Id)
                        |> Async.RunSynchronously
                        |> Result.map (Option.map Convert.ToBase64String)

                    let intent = intentOf ()

                    let commit = ok "the retry" (host.Writer.Commit(scope, run.RunId))

                    Expect.equal commit.Watermark.Sequence landed.Sequence "the landed commit is answered"
                    Expect.equal (fst (headOf storage scope table)) bytes "the head is not written again"
                    Expect.equal (intentOf ()) intent "no sequence is taken"
                    Expect.equal (committedOf storage scope run.RunId) commit "its record holds the commit"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts are written"
                finally
                    cleanup ()
            }

            test
                "a landed run whose record is lost before its rows are swept is settled by the next commit, and its record made again" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId

                    storage.Delete(scope.ScopeId, layout.RecordName landed.RunId)
                    |> Async.RunSynchronously
                    |> ignore

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m
                    let commit = ok "the next commit" (other.Writer.Commit(scope, next.RunId))

                    Expect.equal commit.Watermark.Sequence 2L "the next commit lands over it"
                    let settled = committedOf storage scope landed.RunId
                    Expect.isGreaterThan settled.FactsWritten 0 "the landed run's record holds what its facts wrote"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts, once"
                    Expect.equal (revenueAt host scope "a1" 2) [ KernelFixtures.scalar 20m ] "the next run's facts"
                finally
                    cleanup ()
            }

            test
                "a settled run whose record is lost once its rows were swept is recorded committed again, with nothing asserted and one warning" {
                let storage, cleanup, _, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                let warnings = new TraceWarnings()
                Diagnostics.Trace.Listeners.Add warnings |> ignore

                try
                    let landed = stagedDay host scope table 1 10m
                    let commit = ok "the first commit" (host.Writer.Commit(scope, landed.RunId))
                    Expect.isEmpty (listed storage scope (layout.StagedPrefix landed.RunId)) "its rows are swept"

                    storage.Delete(scope.ScopeId, layout.RecordName landed.RunId)
                    |> Async.RunSynchronously
                    |> ignore

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m
                    let second = ok "the next commit" (other.Writer.Commit(scope, next.RunId))

                    Expect.equal second.Watermark.Sequence 2L "the next commit lands over it"
                    let recreated = committedOf storage scope landed.RunId
                    Expect.equal recreated.Watermark commit.Watermark "the record names the landed commit"
                    Expect.equal recreated.FactsWritten 0 "with the receipt the head carries"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts stand"
                    Expect.equal (revenueAt host scope "a1" 2) [ KernelFixtures.scalar 20m ] "the next run's facts"

                    Expect.equal
                        (warnings.Naming landed.RunId
                         |> List.filter (fun line -> line.Contains "recreated"))
                            .Length
                        1
                        "one warning names the run"

                    let third = stagedDay other scope table 3 30m
                    ok "a later commit" (host.Writer.Commit(scope, third.RunId)) |> ignore
                finally
                    Diagnostics.Trace.Listeners.Remove warnings
                    cleanup ()
            }

            test
                "a landed run whose record reads open and whose staged batch is gone is refused by name, and stays open" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId

                    for name in listed storage scope (layout.StagedPrefix landed.RunId) do
                        storage.Delete(scope.ScopeId, name) |> Async.RunSynchronously |> ignore

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m

                    match other.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        let text = FactTableWriteError.describe e

                        Expect.stringContains
                            text
                            (layout.StagedPrefix landed.RunId + "0000000000.json")
                            "the failure names the batch"

                        Expect.stringContains
                            text
                            "write the table's head back"
                            "a gone batch still offers the hand undo"
                    | Ok c -> failtestf "%s: the commit over it: %A" binding c

                    isOpen storage scope landed.RunId
                    isOpen storage scope next.RunId
                    Expect.isEmpty (revenueAt host scope "a1" 1) "nothing is asserted"
                finally
                    cleanup ()
            }

            test "a host without conditional writes refuses a head of this release whose run is not settled" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId

                    let plain =
                        hostOn (PlainScriptedStorage(storage, (fun _ _ -> Pass)) :> IBlobStorage) [ table ]

                    now.Value <- t0.AddDays 2.0
                    let next = stagedDay plain scope table 2 20m

                    for call, answered in
                        [
                            "a commit",
                            plain.Writer.Commit(scope, next.RunId)
                            |> Async.RunSynchronously
                            |> Result.map ignore
                            "an abandon",
                            plain.Writer.Abandon(scope, landed.RunId, "gone")
                            |> Async.RunSynchronously
                            |> Result.map ignore
                        ] do
                        match answered with
                        | Error e ->
                            Expect.stringContains
                                (FactTableWriteError.describe e)
                                "Settle it from a host whose store honours conditional writes"
                                $"{call} is refused by name"
                        | Ok() -> failtestf "%s: %s over the unsettled head" binding call

                    isOpen storage scope landed.RunId
                    Expect.equal (snd (headOf storage scope table)).RunId landed.RunId "the head is unmoved"
                finally
                    cleanup ()
            }

            test "the status answers the last settled commit until the head's commit is settled, and that commit after" {
                let storage, cleanup, blocked, now, table, _, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let status () =
                        (ok "status" (host.Writer.Status(scope, table.Id))).LastCommit

                    // A table's first commit, landed and not settled: no
                    // commit yet.
                    let first = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked first.RunId
                    Expect.isNone (status ()) $"{binding}: a first commit not settled is no commit yet"
                    let based = ok "the first commit, settled" (host.Writer.Commit(scope, first.RunId))
                    Expect.equal (status ()) (Some based) "settled: the record's commit"

                    // The next commit, landed a day later and not settled:
                    // the one it replaced, with its receipt and its time.
                    now.Value <- t0.AddDays 1.0
                    let landed = stagedDay host scope table 2 20m
                    landUnsettled host scope blocked landed.RunId
                    let _, head = headOf storage scope table
                    Expect.equal head.Commit.FactsWritten 0 "the head carries no receipt"
                    Expect.equal (status ()) (Some based) "unsettled: the commit it replaced"

                    Expect.notEqual
                        head.Commit.Watermark.CommittedAt
                        based.Watermark.CommittedAt
                        "the two commits were made at different times"

                    Expect.equal
                        (ok "status" (host.Writer.Status(scope, table.Id))).Freshness
                        (FactTableFreshness.derive table.RefreshCadence now.Value (Some based.Watermark.CommittedAt))
                        "unsettled: the freshness of the commit it replaced"

                    // The root it names is missing: a failure naming it,
                    // never the head's commit.
                    let root =
                        match
                            FactTableBlobIo.tryGet<FactTableStoredHead> storage scope.ScopeId (layout.HeadName table.Id)
                            |> Async.RunSynchronously
                        with
                        | Ok(Some stored) -> Option.get (FactTableStoredHead.indexOf stored)
                        | other -> failtestf "the head: %A" other

                    let bytes =
                        match FactTableBlobIo.tryDownload storage scope.ScopeId root |> Async.RunSynchronously with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "the root: %A" other

                    storage.Delete(scope.ScopeId, root) |> Async.RunSynchronously |> ignore

                    let refused (what: string) (words: string) =
                        match host.Writer.Status(scope, table.Id) |> Async.RunSynchronously with
                        | Error e ->
                            let text = FactTableWriteError.describe e
                            Expect.stringContains text root $"{binding}: {what}: the root is named"
                            Expect.stringContains text words $"{binding}: {what}: what is wrong with it"
                        | Ok s -> failtestf "%s: a status over %s: %A" binding what s.LastCommit

                    refused "a missing root" "is missing"

                    let put (name: string) (value: byte[]) =
                        match storage.Upload(scope.ScopeId, name, value) |> Async.RunSynchronously with
                        | Ok _ -> ()
                        | Error e -> failtestf "%s: '%s': %s" binding name e

                    // A root that is not the one the head binds.
                    put root (Array.append bytes [| 32uy |])
                    refused "a root that fails its digest" "is not the one it commits to"

                    // A root the head binds that keeps no settlement.
                    let headName = layout.HeadName table.Id

                    let headBytes =
                        match
                            FactTableBlobIo.tryDownload storage scope.ScopeId headName
                            |> Async.RunSynchronously
                        with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "the head: %A" other

                    let unsettled =
                        Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString bytes).AsObject()

                    unsettled.Remove "Settlement" |> ignore
                    let unsettledBytes = Text.Encoding.UTF8.GetBytes(unsettled.ToJsonString())
                    put root unsettledBytes
                    let bound = Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString headBytes)

                    bound["RootDigest"] <- Text.Json.Nodes.JsonValue.Create(FactTableSettlement.sha256 unsettledBytes)

                    put headName (Text.Encoding.UTF8.GetBytes(bound.ToJsonString()))
                    refused "a root that keeps no settlement" "keeps no settlement"

                    put headName headBytes
                    put root bytes
                    Expect.equal (status ()) (Some based) "restored: the commit it replaced"
                    let commit = ok "the retry" (host.Writer.Commit(scope, landed.RunId))
                    Expect.isGreaterThan commit.FactsWritten 0 "the settled commit counts its facts"
                    Expect.equal (status ()) (Some commit) "settled: the record's commit"
                finally
                    cleanup ()
            }

            // The hand undo reads the head it writes back from the root, so a
            // settle refused over the root names its restore and no undo.
            test "a settle over a missing root, or one that fails its digest, names the restore and offers no hand undo" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId

                    let root =
                        match
                            FactTableBlobIo.tryGet<FactTableStoredHead> storage scope.ScopeId (layout.HeadName table.Id)
                            |> Async.RunSynchronously
                        with
                        | Ok(Some stored) -> Option.get (FactTableStoredHead.indexOf stored)
                        | other -> failtestf "the head: %A" other

                    let bytes =
                        match FactTableBlobIo.tryDownload storage scope.ScopeId root |> Async.RunSynchronously with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "the root: %A" other

                    let put (value: byte[]) =
                        match storage.Upload(scope.ScopeId, root, value) |> Async.RunSynchronously with
                        | Ok _ -> ()
                        | Error e -> failtestf "%s: '%s': %s" binding root e

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m

                    let refused (what: string) =
                        match other.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                        | Error e ->
                            let text = FactTableWriteError.describe e
                            Expect.stringContains text root $"{binding}: {what}: the root is named"

                            Expect.stringContains
                                text
                                "restore the index root as the commit wrote it"
                                $"{binding}: {what}: the restore is named"

                            Expect.isFalse
                                (text.Contains "write the table's head back")
                                $"{binding}: {what}: no hand undo is offered: {text}"
                        | Ok c -> failtestf "%s: the commit over %s: %A" binding what c

                    storage.Delete(scope.ScopeId, root) |> Async.RunSynchronously |> ignore
                    refused "a missing root"
                    put (Array.append bytes [| 32uy |])
                    refused "a root that fails its digest"

                    isOpen storage scope landed.RunId
                    Expect.isEmpty (revenueAt host scope "a1" 1) "nothing is asserted"

                    put bytes

                    ok "the commit over the restored root" (other.Writer.Commit(scope, next.RunId))
                    |> ignore

                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts are written"
                finally
                    cleanup ()
            }

            // The head moves while a status reads its root: commits settle and
            // land until the root read is retired, once or on every read.
            for always in [ false; true ] do
                let named =
                    if always then
                        "and fails, retryably, saying so when it moves again"
                    else
                        "and answers over the head as it then stands"

                test $"a status whose head moves while it reads the root reads once more {named}" {
                    let storage, cleanup, blocked, _, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    try
                        let first = stagedDay host scope table 1 10m
                        ok "the first commit" (host.Writer.Commit(scope, first.RunId)) |> ignore
                        let unsettled = ref (stagedDay host scope table 2 20m).RunId
                        landUnsettled host scope blocked unsettled.Value
                        let days = ref 2
                        let last = ref None

                        // Settle the head's commit, commit two more, and land
                        // one more unsettled.
                        let advance () =
                            ok "the head's commit" (host.Writer.Commit(scope, unsettled.Value)) |> ignore

                            for _ in 1..2 do
                                days.Value <- days.Value + 1
                                let run = stagedDay host scope table days.Value 30m
                                last.Value <- Some(ok "a later commit" (host.Writer.Commit(scope, run.RunId)))

                            days.Value <- days.Value + 1
                            unsettled.Value <- (stagedDay host scope table days.Value 40m).RunId
                            landUnsettled host scope blocked unsettled.Value

                        // An index root: the index's own blob, beside its
                        // parts' folders.
                        let indexes = sprintf "%sindex/%s/" root table.Id

                        let isRoot (name: string) =
                            name.StartsWith(indexes, StringComparison.Ordinal)
                            && not (name.Substring(indexes.Length).Contains "/")

                        let moves = ref 0
                        let retired = ref []

                        let watching =
                            hostOn
                                (ScriptedStorage(
                                    storage,
                                    fun call name ->
                                        if call = "read" && isRoot name && (always || moves.Value = 0) then
                                            moves.Value <- moves.Value + 1
                                            advance ()

                                            retired.Value <-
                                                (FactTableBlobIo.tryDownload storage scope.ScopeId name
                                                 |> Async.RunSynchronously
                                                 |> Result.map Option.isNone)
                                                :: retired.Value

                                        Pass
                                )
                                :> IBlobStorage)
                                [ table ]

                        let answered = watching.Writer.Status(scope, table.Id) |> Async.RunSynchronously
                        let expected = if always then 2 else 1
                        Expect.equal moves.Value expected $"{binding}: the head moved at each root read it was to"

                        Expect.equal
                            retired.Value
                            (List.replicate expected (Ok true))
                            "each root was retired as it was read"

                        match always, answered with
                        | false, Ok status ->
                            Expect.equal status.LastCommit last.Value "the commit the head as it then stands replaced"
                        | true, Error e ->
                            let text = FactTableWriteError.describe e
                            Expect.stringContains text "its head moved while its status was read" "said so"
                            Expect.isFalse (text.Contains "cannot be read") "never as damage"
                        | _, other -> failtestf "%s: the status: %A" binding other
                    finally
                        cleanup ()
                }

            // The same commits in two scopes: in the control the replacing
            // commit is settled by its own call, in the other by the next
            // commit. The base holds two days; the replacing run's slice is
            // the first, and it removes one of the day's rows.
            for variant, provenance, options, earlierBase, earlierRecord in
                [
                    "over an indexed base", None, sliceOf 1, false, false
                    "over a base an earlier release wrote whole", None, sliceOf 1, true, false
                    "of an imported run",
                    Some(
                        ImportedRun [
                            {
                                importOrigin "acme" None [] with
                                    Cells = [
                                        {
                                            importedCell "acme" "a1" "revenue" Disclosure.Internal with
                                                From = Instant.toDateTime (day 1).From
                                                To = Instant.toDateTime (day 1).To
                                        }
                                    ]
                            }
                        ]
                    ),
                    sliceOf 1,
                    false,
                    false
                    "with inputs and a method",
                    None,
                    sliceOf 1
                    |> FactTableRunOptions.withInputs [ inputHash 'a'; inputHash 'b' ]
                    |> FactTableRunOptions.withMethod (DeclaredMethod.create "sales.derive" "v1"),
                    false,
                    false
                    "of a run an earlier release opened",
                    None,
                    sliceOf 1 |> FactTableRunOptions.withInputs [ inputHash 'a' ],
                    false,
                    true
                ] do
                test $"a commit settled by another call asserts what the commit itself would have: {variant}" {
                    let storage, cleanup, blocked, now, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    let control = TestScope.resolved host.ScopeB

                    // The replacing run, opened as the variant says.
                    let replacing (s: ResolvedScope) =
                        let run =
                            ok "open" (host.Writer.OpenRun(s, table.Id, ?provenance = provenance, options = options))

                        if earlierRecord then
                            ok
                                "an earlier release's record"
                                (FactTableBlobIo.put storage s.ScopeId (layout.RecordName run.RunId) {
                                    run with
                                        RecordVersion = 0
                                        Options = RunOptions.empty
                                })

                            ok
                                "its staged options"
                                (FactTableBlobIo.put
                                    storage
                                    s.ScopeId
                                    (layout.StagedPrefix run.RunId + "options.json")
                                    options)

                        ok "stage" (host.Writer.WriteRows(s, run.RunId, [ dayRow 1 "acme" "a1" 12m ]))
                        |> ignore

                        run

                    try
                        let runs =
                            [ scope; control ]
                            |> List.map (fun s ->
                                let first =
                                    staged host s table [ dayRow 1 "acme" "a1" 10m; dayRow 1 "acme" "a2" 11m ] 1

                                ok "day 1" (host.Writer.Commit(s, first.RunId)) |> ignore
                                let second = staged host s table [ dayRow 2 "acme" "a1" 5m ] 2
                                ok "day 2" (host.Writer.Commit(s, second.RunId)) |> ignore

                                if earlierBase then
                                    toWholeTable storage s.ScopeId table.Id

                                s, [ first.RunId; second.RunId ])
                            |> Map.ofList

                        now.Value <- t0.AddDays 2.0
                        let settledHere = replacing control
                        ok "the control" (host.Writer.Commit(control, settledHere.RunId)) |> ignore
                        let landed = replacing scope
                        landUnsettled host scope blocked landed.RunId

                        now.Value <- t0.AddDays 4.0
                        let other = hostOn storage [ table ]
                        let next = stagedDay other scope table 3 30m
                        ok "the next commit" (other.Writer.Commit(scope, next.RunId)) |> ignore

                        let cells = [
                            for sku in [ "a1"; "a2" ] do
                                for n in [ 1; 2 ] -> sku, n
                        ]

                        let factsOf (s: ResolvedScope) (replaced: string) =
                            factsIn host s (runs[s] @ [ replaced ]) cells

                        let settled = factsOf scope landed.RunId

                        Expect.equal
                            settled
                            (factsOf control settledHere.RunId)
                            $"{binding}: the facts the control holds"

                        Expect.notEqual
                            (revenueAt host scope "a2" 1)
                            [ KernelFixtures.scalar 11m ]
                            "the removed row no longer reads as the base wrote it"

                        Expect.equal
                            (revenueAt host scope "a1" 2)
                            [ KernelFixtures.scalar 5m ]
                            "the day outside the slice is carried"

                        Expect.equal
                            (FactTableRunOptions.ofRun (
                                recordOf storage scope landed.RunId
                                |> function
                                    | Ok(Some r) -> r.Options
                                    | other -> failtestf "the record: %A" other
                            ))
                            (FactTableRunOptions.normalise options
                             |> function
                                 | Ok o -> o
                                 | Error e -> failtestf "the options: %A" e)
                            "its record keeps the options the commit honoured"
                    finally
                        cleanup ()
                }

            test
                "a fact store refusal after the swap is named by every call that meets it, and the commit is settled once the store is repaired" {
                let storage, cleanup, _, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let first = stagedDay host scope table 1 10m
                    ok "the base" (host.Writer.Commit(scope, first.RunId)) |> ignore

                    // Every stored fact damaged. The commit below changes the
                    // cell, so the store reads the fact it supersedes.
                    let stored =
                        listed storage scope "_facts/"
                        |> List.map (fun name ->
                            match storage.Download(scope.ScopeId, name) |> Async.RunSynchronously with
                            | Ok bytes -> name, bytes
                            | Error e -> failtestf "%s: %s" name e)

                    Expect.isNonEmpty stored "the base's facts are stored"

                    let putAll (bytesOf: byte[] -> byte[]) =
                        for name, bytes in stored do
                            storage.Upload(scope.ScopeId, name, bytesOf bytes)
                            |> Async.RunSynchronously
                            |> ignore

                    putAll (fun _ -> Text.Encoding.UTF8.GetBytes "{ damaged")

                    // A host whose fact store has read nothing yet, for each
                    // call: none holds the facts in hand.
                    let fresh () = hostOn storage [ table ]

                    now.Value <- t0.AddDays 2.0
                    let landed = stagedDay host scope table 1 12m

                    // Each refusal names the commit, the store's refusal and
                    // the repair.
                    let named (call: string) (answered: Result<'T, FactTableWriteError>) =
                        match answered with
                        | Error e ->
                            let text = FactTableWriteError.describe e

                            for part in
                                [
                                    $"the commit of run {landed.RunId} at sequence 2 has landed"
                                    "the fact store refuses its facts (the fact store holds fact"
                                    "repair what it names"
                                    "its commit or abandon of this run ends the run and removes its staged rows"
                                ] do
                                Expect.stringContains text part $"{binding}: {call} names the refusal"
                        | Ok value -> failtestf "%s: %s answered %A" binding call value

                    named
                        "the committing call"
                        ((fresh ()).Writer.Commit(scope, landed.RunId) |> Async.RunSynchronously)

                    Expect.equal (snd (headOf storage scope table)).RunId landed.RunId "its head landed"
                    named "a retry" ((fresh ()).Writer.Commit(scope, landed.RunId) |> Async.RunSynchronously)

                    named
                        "an abandon"
                        ((fresh ()).Writer.Abandon(scope, landed.RunId, "gone") |> Async.RunSynchronously)

                    now.Value <- t0.AddDays 4.0
                    let next = stagedDay host scope table 2 20m
                    named "the next commit" ((fresh ()).Writer.Commit(scope, next.RunId) |> Async.RunSynchronously)
                    isOpen storage scope landed.RunId

                    Expect.equal
                        (ok "the status" ((fresh ()).Writer.Status(scope, table.Id))).LastCommit
                        (Some(committedOf storage scope first.RunId))
                        "while the commit is refused, the status answers the commit it replaced"

                    // Repaired: the next call settles the commit, and the
                    // table carries on.
                    putAll id

                    ok "the next commit, once repaired" ((fresh ()).Writer.Commit(scope, next.RunId))
                    |> ignore

                    committedOf storage scope landed.RunId |> ignore
                    Expect.equal (revenueAt host scope "a1" 2) [ KernelFixtures.scalar 20m ] "the next run's facts"
                    now.Value <- t0.AddDays 6.0
                    let later = stagedDay host scope table 3 30m
                    ok "a later run" (host.Writer.Commit(scope, later.RunId)) |> ignore
                finally
                    cleanup ()
            }

            // The hand undo the fact-table documentation gives, performed on
            // the storage step by step: the head written back to the base
            // its root keeps, the run's fence removed, the run abandoned,
            // and the runs opened on it abandoned.
            for first in [ false; true ] do
                let named =
                    if first then
                        "a table's first commit, left unsettled"
                    else
                        "a commit the fact store refuses"

                test $"the hand undo writes the head back to the commit before it: {named}" {
                    let storage, cleanup, blocked, now, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    let fresh () = hostOn storage [ table ]

                    let raw (name: string) =
                        match FactTableBlobIo.tryDownload storage scope.ScopeId name |> Async.RunSynchronously with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "%s: '%s': %A" binding name other

                    let put (name: string) (bytes: byte[]) =
                        match storage.Upload(scope.ScopeId, name, bytes) |> Async.RunSynchronously with
                        | Ok _ -> ()
                        | Error e -> failtestf "%s: '%s': %s" binding name e

                    let stored = ref []

                    try
                        let based =
                            if first then
                                None
                            else
                                let run = stagedDay host scope table 1 10m
                                ok "the base" (host.Writer.Commit(scope, run.RunId)) |> ignore
                                Some run.RunId

                        // A run opened on the base, before the commit undone,
                        // of a cell whose stored facts are not damaged.
                        let before = staged host scope table [ dayRow 3 "zeta" "z1" 30m ] 3
                        now.Value <- t0.AddDays 2.0
                        let landed = stagedDay host scope table 1 12m

                        if first then
                            landUnsettled host scope blocked landed.RunId
                        else
                            // Every stored fact damaged: the commit changes the
                            // cell, so the fact store reads the fact it
                            // supersedes and refuses.
                            stored.Value <- listed storage scope "_facts/" |> List.map (fun name -> name, raw name)

                            for name, _ in stored.Value do
                                put name (Text.Encoding.UTF8.GetBytes "{ damaged")

                            match (fresh ()).Writer.Commit(scope, landed.RunId) |> Async.RunSynchronously with
                            | Error e ->
                                Expect.stringContains
                                    (FactTableWriteError.describe e)
                                    "the fact store refuses its facts"
                                    "the commit is refused by name"
                            | Ok c -> failtestf "%s: the commit was to be refused: %A" binding c

                        // A run opened on the commit undone.
                        now.Value <- t0.AddDays 4.0
                        let during = stagedDay host scope table 2 20m

                        if not first then
                            Expect.isError
                                ((fresh ()).Writer.Commit(scope, during.RunId) |> Async.RunSynchronously)
                                "a later commit is refused while the commit is not settled"

                        // Step 2: the head names the commit, and binds its root.
                        let sequence = if first then 1L else 2L

                        let head =
                            Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString(raw (layout.HeadName table.Id)))

                        Expect.equal
                            (int64 (head["Sequence"].ToString()))
                            sequence
                            "the head is at the commit's sequence"

                        Expect.equal (head["RunId"].GetValue<string>()) landed.RunId "the head names the run"
                        let digest = head["RootDigest"].GetValue<string>()

                        // Step 3: the root is the one the head binds.
                        let rootName = head["IndexRoot"].GetValue<string>()
                        let rootBytes = raw rootName

                        Expect.equal
                            (FactTableSettlement.sha256 rootBytes)
                            digest
                            "the root's bytes are the ones the head binds"

                        // Step 4: the head the commit replaced, with a new
                        // stamp; none for a table's first commit.
                        let settlement =
                            Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString rootBytes)["Settlement"]

                        match settlement["Base"] with
                        | null ->
                            Expect.isTrue first "only a first commit keeps no base"

                            match
                                storage.Delete(scope.ScopeId, layout.HeadName table.Id)
                                |> Async.RunSynchronously
                            with
                            | Ok _ -> ()
                            | Error e -> failtestf "%s: the head: %s" binding e
                        | kept ->
                            let restored = kept["Head"].DeepClone()
                            restored["Stamp"] <- Text.Json.Nodes.JsonValue.Create(Guid.NewGuid().ToString "N")
                            put (layout.HeadName table.Id) (Text.Encoding.UTF8.GetBytes(restored.ToJsonString()))

                        // Step 5: the run's fence.
                        match
                            storage.Delete(scope.ScopeId, sprintf "%sfences/%s.json" root landed.RunId)
                            |> Async.RunSynchronously
                        with
                        | Ok _ -> ()
                        | Error e -> failtestf "%s: the fence: %s" binding e

                        // Step 6: the run abandoned, from one host.
                        match
                            (fresh ()).Writer.Abandon(scope, landed.RunId, "undone by hand")
                            |> Async.RunSynchronously
                        with
                        | Ok({
                                 Status = FactTableRunStatus.Abandoned _
                             }) -> ()
                        | other -> failtestf "%s: the abandon: %A" binding other

                        // Step 7: the run opened on the commit undone. The
                        // head is below its base, so its commit fails,
                        // retryably, and the run stays open; its abandon ends
                        // it.
                        match (fresh ()).Writer.Commit(scope, during.RunId) |> Async.RunSynchronously with
                        | Error e ->
                            Expect.stringContains
                                (FactTableWriteError.describe e)
                                (sprintf "before run %s's base %d" during.RunId sequence)
                                $"{binding}: the run opened on the commit undone fails its commit"
                        | Ok c -> failtestf "%s: the run opened on the commit undone committed: %A" binding c

                        isOpen storage scope during.RunId

                        match
                            (fresh ()).Writer.Abandon(scope, during.RunId, "opened on the commit undone")
                            |> Async.RunSynchronously
                        with
                        | Ok({
                                 Status = FactTableRunStatus.Abandoned _
                             }) -> ()
                        | other -> failtestf "%s: the abandon of the run opened on the commit undone: %A" binding other

                        // Afterwards.
                        match (fresh ()).Writer.Commit(scope, landed.RunId) |> Async.RunSynchronously with
                        | Error(FactTableRunClosed _) -> ()
                        | other -> failtestf "%s: a retry of the run undone: %A" binding other

                        Expect.equal
                            (ok "the status" ((fresh ()).Writer.Status(scope, table.Id))).LastCommit
                            (based |> Option.map (committedOf storage scope))
                            "the status answers the commit before the one undone"

                        // The blob fact store reads a column's stored facts on
                        // every assertion of it, so the damage refuses the next
                        // commit of the column too, once its head lands, until
                        // the store is repaired; that commit is then settled.
                        if not first then
                            match (fresh ()).Writer.Commit(scope, before.RunId) |> Async.RunSynchronously with
                            | Error e ->
                                Expect.stringContains
                                    (FactTableWriteError.describe e)
                                    (sprintf "at sequence %d has landed, but the fact store refuses" (sequence + 1L))
                                    $"{binding}: the next commit meets the same refusal"
                            | Ok c -> failtestf "%s: a commit over the damaged store: %A" binding c

                            for name, bytes in stored.Value do
                                put name bytes

                        let commit =
                            ok "the run opened on the base" ((fresh ()).Writer.Commit(scope, before.RunId))

                        Expect.equal commit.Watermark.Sequence (sequence + 1L) "it passes over the sequence undone"

                        Expect.isEmpty
                            (listed storage scope (sprintf "%speriods/%s/%d-" root table.Id sequence)
                             @ listed storage scope (sprintf "%sindex/%s/%020d/" root table.Id sequence))
                            $"{binding}: the blobs of the commit undone are reclaimed"

                        Expect.isFalse
                            (storage.Exists(scope.ScopeId, rootName) |> Async.RunSynchronously)
                            "the root of the commit undone is reclaimed"

                        // A run opened once the runs on the commit undone are
                        // ended commits.
                        now.Value <- t0.AddDays 6.0
                        let after = stagedDay host scope table 2 25m

                        let next =
                            ok "a run opened after the undo" ((fresh ()).Writer.Commit(scope, after.RunId))

                        Expect.equal
                            next.Watermark.Sequence
                            (sequence + 2L)
                            "it commits after the run opened on the base"

                        Expect.equal
                            (revenueAt host scope "a1" 2)
                            [ KernelFixtures.scalar 25m ]
                            $"{binding}: the facts of the run opened after the undo"

                        // The facts read as the base and the run opened on it
                        // left them.
                        Expect.equal
                            (revenueAt host scope "a1" 1)
                            (if first then [] else [ KernelFixtures.scalar 10m ])
                            $"{binding}: the cell of the commit undone reads as the base left it"

                        Expect.equal
                            (cellAt host.Facts scope.ScopeId "revenue" [ "zeta"; "z1" ] (day 3)
                             |> List.map (fun f -> f.Value))
                            [ KernelFixtures.scalar 30m ]
                            "the run opened on the base"
                    finally
                        cleanup ()
                }

            for late, whole in [ false, false; true, false; false, true ] do
                let named =
                    match late, whole with
                    | true, _ -> "and a blob written under its sequence after it returned is reclaimed by the mover"
                    | _, true -> "over a base an earlier release wrote whole"
                    | _ -> "the head and its base untouched"

                test
                    $"a loser proved dead while the head that beat it is unsettled deletes only what its own attempt wrote: {named}" {
                    let storage, cleanup, blocked, now, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    let control = TestScope.resolved host.ScopeB
                    let pausing = PausingStorage(storage, (fun name -> name = layout.HeadName table.Id))
                    let paused = hostOn (pausing :> IBlobStorage) [ table ]

                    let headName = layout.HeadName table.Id

                    let inAreas (name: string) =
                        layout.Areas
                        |> List.exists (fun area -> name.StartsWith(root + area + "/", StringComparison.Ordinal))

                    let underTwo (name: string) =
                        name.Contains "/2-" || name.Contains "/00000000000000000002"

                    // Everything the writer keeps of the table and its runs.
                    let kept (s: ResolvedScope) =
                        [
                            "periods"
                            "index"
                            "rows"
                            "provenance"
                            "head"
                            "snapshots"
                            "runs"
                            "fences"
                            "committing"
                        ]
                        |> List.collect (fun area -> listed storage s (root + area + "/"))
                        |> Set.ofList

                    // The winner: an imported run, so it keeps provenance.
                    let winnerIn (s: ResolvedScope) =
                        let run =
                            ok
                                "open the winner"
                                (host.Writer.OpenRun(
                                    s,
                                    table.Id,
                                    provenance =
                                        ImportedRun [
                                            {
                                                importOrigin "acme" None [] with
                                                    Cells = [
                                                        {
                                                            importedCell "acme" "a1" "revenue" Disclosure.Internal with
                                                                From = Instant.toDateTime (day 3).From
                                                                To = Instant.toDateTime (day 3).To
                                                        }
                                                    ]
                                            }
                                        ],
                                    options = sliceOf 3
                                ))

                        ok "stage the winner" (host.Writer.WriteRows(s, run.RunId, [ dayRow 3 "acme" "a1" 30m ]))
                        |> ignore

                        run

                    try
                        let bases =
                            [ scope; control ]
                            |> List.map (fun s ->
                                let first = stagedDay host s table 1 10m
                                ok "the base" (host.Writer.Commit(s, first.RunId)) |> ignore

                                if whole then
                                    toWholeTable storage s.ScopeId table.Id

                                s, first.RunId)
                            |> Map.ofList

                        // The control: an attempt at 2 fails before its head
                        // write lands, and the winner commits whole at 3.
                        let headless =
                            hostOn
                                (ScriptedStorage(
                                    storage,
                                    fun call name -> if call = "write" && name = headName then Fail else Pass
                                )
                                :> IBlobStorage)
                                [ table ]

                        let failed = stagedDay host control table 2 20m

                        Expect.isError
                            (headless.Writer.Commit(control, failed.RunId) |> Async.RunSynchronously)
                            "it fails"

                        // The loser takes sequence 2 and waits at its head
                        // write; the winner, opened past the loser's cadence,
                        // passes it over and lands at 3, unsettled.
                        let loser = stagedDay paused scope table 2 20m
                        now.Value <- t0.AddDays 2.0
                        let controlWinner = winnerIn control

                        ok "the control's winner" (host.Writer.Commit(control, controlWinner.RunId))
                        |> ignore

                        let winner = winnerIn scope
                        let pending = Async.StartAsTask(paused.Writer.Commit(scope, loser.RunId))

                        if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the loser never reached its head write"

                        landUnsettled host scope blocked winner.RunId
                        let _, landed = headOf storage scope table
                        Expect.equal (landed.RunId, landed.Sequence) (winner.RunId, 3L) "the winner landed at 3"
                        let before = kept scope
                        pausing.Release()

                        if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the loser did not finish"

                        Expect.isError pending.Result "the loser does not land"
                        isOpen storage scope winner.RunId
                        let after = kept scope
                        let deleted = Set.difference before after

                        Expect.isNonEmpty deleted "the loser deleted what its attempt wrote"

                        // The loser's run ends rejected, so the sweep also
                        // reclaims its own staged rows.
                        let ownRun (name: string) =
                            name.StartsWith(layout.StagedPrefix loser.RunId, StringComparison.Ordinal)

                        Expect.isTrue
                            (deleted
                             |> Set.forall (fun name -> (inAreas name && underTwo name) || ownRun name))
                            $"{binding}: every name the loser deleted is under its own sequence or its own run: %A{deleted}"

                        Expect.isTrue
                            (before
                             |> Set.filter (fun name -> not (underTwo name || ownRun name))
                             |> Set.forall after.Contains)
                            "the head's blobs, its base's, and the winner's staged rows and provenance are all there"

                        Expect.isNonEmpty
                            (listed storage scope (layout.StagedPrefix winner.RunId))
                            "the winner's staged rows"

                        Expect.isNonEmpty
                            (listed storage scope (sprintf "%sprovenance/%s" root winner.RunId))
                            "the winner's provenance"

                        // A write of the loser's attempt that lands late.
                        let lateName = sprintf "%speriods/%s/2-9.json" root table.Id

                        if late then
                            storage.Upload(scope.ScopeId, lateName, Text.Encoding.UTF8.GetBytes "[]")
                            |> Async.RunSynchronously
                            |> ignore

                        // Another call settles the winner's commit.
                        now.Value <- t0.AddDays 4.0
                        let other = hostOn storage [ table ]
                        let next = stagedDay other scope table 4 40m
                        ok "the next commit" (other.Writer.Commit(scope, next.RunId)) |> ignore
                        committedOf storage scope winner.RunId |> ignore

                        let cells = [ "a1", 1; "a1", 2; "a1", 3 ]

                        Expect.equal
                            (factsIn host scope [ bases[scope]; winner.RunId ] cells)
                            (factsIn host control [ bases[control]; controlWinner.RunId ] cells)
                            $"{binding}: the settled commit's facts are the control's"

                        Expect.isFalse
                            (kept scope |> Set.exists (fun name -> inAreas name && underTwo name))
                            "nothing is left under the loser's sequence"
                    finally
                        cleanup ()
                }

            test "a settle whose rebuilt facts differ from the digest its commit kept is refused by name" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId
                    let batch = layout.StagedPrefix landed.RunId + "0000000000.json"

                    ok
                        "the altered batch"
                        (FactTableBlobIo.put storage scope.ScopeId batch [ dayRow 1 "acme" "a1" 99m ])

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m

                    match other.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        let text = FactTableWriteError.describe e

                        Expect.stringContains
                            text
                            "do not match the digest its settlement keeps"
                            "the refusal names the digest"

                        Expect.stringContains
                            text
                            "write the table's head back"
                            "a blob other than the root still offers the hand undo"
                    | Ok c -> failtestf "%s: the commit over it: %A" binding c

                    isOpen storage scope landed.RunId
                    Expect.isEmpty (revenueAt host scope "a1" 1) "nothing is asserted"
                finally
                    cleanup ()
            }

            test "a settle of a commit kept under another derivation is refused by name" {
                let storage, cleanup, blocked, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let landed = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked landed.RunId

                    // The root as a later release would keep it, and a head
                    // that commits to it.
                    let headBytes, _ = headOf storage scope table
                    let head = Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString headBytes)
                    let rootName = head["IndexRoot"].GetValue<string>()

                    let rootBytes =
                        match
                            FactTableBlobIo.tryDownload storage scope.ScopeId rootName
                            |> Async.RunSynchronously
                        with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "the root: %A" other

                    let rootNode =
                        Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString rootBytes)

                    rootNode["Settlement"]["DerivationVersion"] <- Text.Json.Nodes.JsonValue.Create 99
                    let later = Text.Encoding.UTF8.GetBytes(rootNode.ToJsonString())

                    storage.Upload(scope.ScopeId, rootName, later)
                    |> Async.RunSynchronously
                    |> ignore

                    head["RootDigest"] <- Text.Json.Nodes.JsonValue.Create(FactTableSettlement.sha256 later)

                    storage.Upload(
                        scope.ScopeId,
                        layout.HeadName table.Id,
                        Text.Encoding.UTF8.GetBytes(head.ToJsonString())
                    )
                    |> Async.RunSynchronously
                    |> ignore

                    now.Value <- t0.AddDays 2.0
                    let other = hostOn storage [ table ]
                    let next = stagedDay other scope table 2 20m

                    match other.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        Expect.stringContains (FactTableWriteError.describe e) "99" "the refusal names the derivation"
                    | Ok c -> failtestf "%s: the commit over it: %A" binding c

                    isOpen storage scope landed.RunId
                finally
                    cleanup ()
            }

            test "a retry of a run whose head an earlier release landed records it committed from that head" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m

                    let recordFails =
                        PlainScriptedStorage(
                            storage,
                            fun call name ->
                                if call = "write" && name = layout.RecordName run.RunId then
                                    Fail
                                else
                                    Pass
                        )
                        :> IBlobStorage

                    let plain = hostOn recordFails [ table ]

                    Expect.isError
                        (plain.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously)
                        "its record write fails"

                    let _, head = headOf storage scope table
                    Expect.equal head.RunId run.RunId "its head landed"
                    isOpen storage scope run.RunId

                    let commit = ok "the retry" (host.Writer.Commit(scope, run.RunId))
                    Expect.equal commit head.Commit "the head's commit is answered"

                    match recordOf storage scope run.RunId with
                    | Ok(Some record) ->
                        Expect.equal record.Status (FactTableRunStatus.Committed head.Commit) "committed from the head"
                        Expect.equal record.RecordVersion FactTableRunRecord.CurrentVersion "at this release's version"
                        Expect.equal record.Options run.Options "with the options it was opened with"
                    | other -> failtestf "the record: %A" other
                finally
                    cleanup ()
            }

            test
                "an abandon of a run whose head an earlier release landed records it committed from that head, and is refused" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m

                    let recordFails =
                        PlainScriptedStorage(
                            storage,
                            fun call name ->
                                if call = "write" && name = layout.RecordName run.RunId then
                                    Fail
                                else
                                    Pass
                        )
                        :> IBlobStorage

                    Expect.isError
                        ((hostOn recordFails [ table ]).Writer.Commit(scope, run.RunId)
                         |> Async.RunSynchronously)
                        "its record write fails"

                    let _, head = headOf storage scope table
                    Expect.equal head.RunId run.RunId "its head landed"
                    isOpen storage scope run.RunId

                    match
                        host.Writer.Abandon(scope, run.RunId, "no longer wanted")
                        |> Async.RunSynchronously
                    with
                    | Error(FactTableRunClosed(runId, status)) ->
                        Expect.equal (runId, status) (run.RunId, "committed") "refused as a committed run"
                    | other -> failtestf "%s: the abandon: %A" binding other

                    Expect.equal (committedOf storage scope run.RunId) head.Commit "committed from the head"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts stand"
                finally
                    cleanup ()
            }

            test "two calls that settle one commit answer the same commit, the receipt its record holds" {
                let storage, cleanup, blocked, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked run.RunId

                    // The first settler stops at its record write, after its
                    // facts are stored; the second settles the commit whole.
                    let pausing =
                        PausingStorage(storage, (fun name -> name = layout.RecordName run.RunId))

                    let first = hostOn (pausing :> IBlobStorage) [ table ]
                    let pending = Async.StartAsTask(first.Writer.Commit(scope, run.RunId))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the first settler never reached its record write"

                    let second =
                        ok "the second settler" ((hostOn storage [ table ]).Writer.Commit(scope, run.RunId))

                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the first settler did not finish"

                    match pending.Result with
                    | Ok answered ->
                        Expect.equal answered.BatchDigest second.BatchDigest $"{binding}: one batch digest"
                        Expect.equal answered second "one commit"
                    | Error e -> failtestf "the first settler: %s" (FactTableWriteError.describe e)

                    Expect.equal (committedOf storage scope run.RunId) second "the record holds the receipt it answered"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts stand"
                finally
                    cleanup ()
            }

            test "an append-by-run commit settled by another call holds the facts its own call would have" {
                let storage, cleanup, blocked, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.AppendByRun

                let control = TestScope.resolved host.ScopeB

                try
                    let baseOf (s: ResolvedScope) =
                        let first = stagedDay host s table 1 10m
                        ok "the base" (host.Writer.Commit(s, first.RunId)) |> ignore
                        first.RunId

                    // A run over the whole table, which withdraws the first day.
                    let wholeIn (s: ResolvedScope) =
                        let run = ok "open" (host.Writer.OpenRun(s, table.Id))

                        ok "stage" (host.Writer.WriteRows(s, run.RunId, [ dayRow 2 "acme" "a2" 20m ]))
                        |> ignore

                        run

                    let bases = Map [ scope, baseOf scope; control, baseOf control ]
                    let controlRun = wholeIn control

                    ok "the control's commit" (host.Writer.Commit(control, controlRun.RunId))
                    |> ignore

                    let run = wholeIn scope
                    landUnsettled host scope blocked run.RunId

                    ok "another call" ((hostOn storage [ table ]).Writer.Commit(scope, run.RunId))
                    |> ignore

                    committedOf storage scope run.RunId |> ignore

                    let cells = [ "a1", 1; "a2", 2 ]

                    Expect.equal
                        (factsIn host scope [ bases[scope]; run.RunId ] cells)
                        (factsIn host control [ bases[control]; controlRun.RunId ] cells)
                        $"{binding}: the facts the control holds"

                finally
                    cleanup ()
            }

            test
                "a commit settled by a host whose declaration changed since holds the facts of the declaration it committed under" {
                let storage, cleanup, blocked, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                let control = TestScope.resolved host.ScopeB

                let changed = {
                    table with
                        ProducingOperation = "sales-rollup-revised"
                        Columns =
                            table.Columns
                            |> List.map (fun c ->
                                if c.Metric = "revenue" then
                                    {
                                        c with
                                            Disclosure = Some FactTableDisclosure.Internal
                                    }
                                else
                                    c)
                }

                try
                    let runIn (s: ResolvedScope) = stagedDay host s table 1 10m
                    let controlRun = runIn control

                    ok "the control's commit" (host.Writer.Commit(control, controlRun.RunId))
                    |> ignore

                    let run = runIn scope
                    landUnsettled host scope blocked run.RunId

                    ok "the settle" ((hostOn storage [ changed ]).Writer.Commit(scope, run.RunId))
                    |> ignore

                    committedOf storage scope run.RunId |> ignore

                    Expect.equal
                        (factsIn host scope [ run.RunId ] [ "a1", 1 ])
                        (factsIn host control [ controlRun.RunId ] [ "a1", 1 ])
                        $"{binding}: the facts the control holds"
                finally
                    cleanup ()
            }

            for lands in [ false; true ] do
                let named =
                    if lands then
                        "the other run's commit lands the next head"
                    else
                        "the other run's commit stops before its head"

                test
                    $"rows staged while another run's commit settles the run are refused, and the run stays committed: {named}" {
                    let storage, cleanup, blocked, now, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    try
                        let run = stagedDay host scope table 1 10m
                        landUnsettled host scope blocked run.RunId

                        // The staging call reads the run open, and waits at
                        // its record write.
                        let pausing =
                            PausingStorage(storage, (fun name -> name = layout.RecordName run.RunId))

                        let staging = hostOn (pausing :> IBlobStorage) [ table ]

                        let pending =
                            Async.StartAsTask(staging.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ]))

                        if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the staging call never reached its record write"

                        // Another run's commit settles the run first.
                        now.Value <- t0.AddDays 2.0
                        let other = stagedDay host scope table 2 20m

                        let committing =
                            if lands then
                                host
                            else
                                hostOn
                                    (ScriptedStorage(
                                        storage,
                                        fun call name ->
                                            if call = "write" && name = layout.HeadName table.Id then
                                                Fail
                                            else
                                                Pass
                                    )
                                    :> IBlobStorage)
                                    [ table ]

                        let answered =
                            committing.Writer.Commit(scope, other.RunId) |> Async.RunSynchronously

                        Expect.equal (Result.isOk answered) lands $"{binding}: the other run's commit: %A{answered}"
                        let committed = committedOf storage scope run.RunId
                        pausing.Release()

                        if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the staging call did not finish"

                        match pending.Result with
                        | Error(FactTableRunClosed(runId, status)) ->
                            Expect.equal (runId, status) (run.RunId, "committed") "refused as a committed run"
                        | other -> failtestf "%s: the staging call: %A" binding other

                        Expect.equal (committedOf storage scope run.RunId) committed "the run stays committed"

                        // The table's next commit lands, past the run.
                        now.Value <- t0.AddDays 4.0
                        let next = stagedDay host scope table 3 30m
                        ok "the next commit" (host.Writer.Commit(scope, next.RunId)) |> ignore
                        Expect.equal (committedOf storage scope run.RunId) committed "and it is never rewritten"
                        Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "its facts stand"
                        Expect.isEmpty (revenueAt host scope "a2" 1) "the refused rows are not facts"
                    finally
                        cleanup ()
                }

            test "rows staged after a commit landed are not part of it, and its settle says so" {
                let storage, cleanup, blocked, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                let warnings = new TraceWarnings()
                Diagnostics.Trace.Listeners.Add warnings |> ignore

                try
                    let run = stagedDay host scope table 1 10m
                    landUnsettled host scope blocked run.RunId

                    ok
                        "rows staged after the commit landed"
                        (host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ]))
                    |> ignore

                    ok "another call" ((hostOn storage [ table ]).Writer.Commit(scope, run.RunId))
                    |> ignore

                    match recordOf storage scope run.RunId with
                    | Ok(Some record) -> Expect.equal record.StagedRows 1 "the record counts the rows the commit holds"
                    | other -> failtestf "the record: %A" other

                    match warnings.Naming run.RunId with
                    | [ line ] -> Expect.stringContains line "had staged 2 row(s)" "both counts are named"
                    | lines -> failtestf "%s: one warning naming the run, got %A" binding lines

                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "the commit's facts"
                    Expect.isEmpty (revenueAt host scope "a2" 1) "the later rows are not facts"
                finally
                    Diagnostics.Trace.Listeners.Remove warnings
                    cleanup ()
            }

            test
                "a staged batch that is listed and reads as absent fails the commit by name, and the commit then holds every row" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m

                    ok "a second batch" (host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ]))
                    |> ignore

                    let second =
                        listed storage scope (layout.StagedPrefix run.RunId)
                        |> List.filter (fun name -> name.EndsWith("0000000001.json", StringComparison.Ordinal))
                        |> List.exactlyOne

                    let lost =
                        hostOn
                            (ScriptedStorage(
                                storage,
                                fun call name ->
                                    if (call = "read" || call = "exists") && name = second then
                                        Fail
                                    else
                                        Pass
                            )
                            :> IBlobStorage)
                            [ table ]

                    match lost.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        let text = FactTableWriteError.describe e
                        Expect.stringContains text second "the batch is named"
                        Expect.stringContains text "commit the run again" "a failure the next call retries"
                    | Ok c -> failtestf "%s: a commit of fewer rows than staged: %A" binding c

                    isOpen storage scope run.RunId
                    let commit = ok "the commit" (host.Writer.Commit(scope, run.RunId))
                    Expect.equal commit.Change.New 2 "every staged row"
                    Expect.equal (revenueAt host scope "a2" 1) [ KernelFixtures.scalar 11m ] "the second batch's row"
                finally
                    cleanup ()
            }

            test
                "staged rows that run past the record's count fail the commit with both counts, and no retry is offered" {
                let storage, cleanup, _, _, table, _, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = stagedDay host scope table 1 10m

                    let batch =
                        listed storage scope (layout.StagedPrefix run.RunId)
                        |> List.filter (fun name -> name.EndsWith("0000000000.json", StringComparison.Ordinal))
                        |> List.exactlyOne

                    // The record counts one row; its one batch now holds two.
                    match
                        FactTableBlobIo.put storage scope.ScopeId batch [
                            dayRow 1 "acme" "a1" 10m
                            dayRow 1 "acme" "a2" 11m
                        ]
                        |> Async.RunSynchronously
                    with
                    | Ok() -> ()
                    | Error e -> failtestf "the batch: %s" (FactTableWriteError.describe e)

                    match host.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        let text = FactTableWriteError.describe e

                        Expect.stringContains
                            text
                            $"the staged rows of run {run.RunId} hold 2 row(s) up to its record's count, and its record counts 1"
                            $"{binding}: both counts are named"

                        Expect.stringContains text "more rows were read than the record counts" "what was found"
                        Expect.isFalse (text.Contains "commit the run again") "no retry is offered"
                        Expect.isFalse (text.Contains batch) "no batch is named"
                    | Ok c -> failtestf "%s: a commit of more rows than counted: %A" binding c

                    Expect.isEmpty (revenueAt host scope "a1" 1) "nothing is asserted"
                finally
                    cleanup ()
            }

            test
                "a staging call that failed after its batch landed is finished by the same rows, refused other rows, and its batch is never committed unrecorded" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = ok "open" (host.Writer.OpenRun(scope, table.Id, options = sliceOf 1))
                    let rows = [ dayRow 1 "acme" "a1" 10m ]

                    let failing =
                        hostOn
                            (ScriptedStorage(
                                storage,
                                fun call name ->
                                    if call = "write" && name = layout.RecordName run.RunId then
                                        Fail
                                    else
                                        Pass
                            )
                            :> IBlobStorage)
                            [ table ]

                    Expect.isError
                        (failing.Writer.WriteRows(scope, run.RunId, rows) |> Async.RunSynchronously)
                        "its record write fails after its batch landed"

                    match
                        host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a1" 99m ])
                        |> Async.RunSynchronously
                    with
                    | Error e ->
                        Expect.stringContains
                            (FactTableWriteError.describe e)
                            "was written by another call of WriteRows"
                            "other rows are refused, naming the batch"
                    | Ok r -> failtestf "%s: other rows staged over the batch: %A" binding r

                    let staged = ok "the same rows" (host.Writer.WriteRows(scope, run.RunId, rows))
                    Expect.equal staged.StagedRows 1 "the batch is recorded once"

                    Expect.isError
                        (failing.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ])
                         |> Async.RunSynchronously)
                        "a batch that lands and is not recorded"

                    ok "the commit" (host.Writer.Commit(scope, run.RunId)) |> ignore
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "the recorded batch"
                    Expect.isEmpty (revenueAt host scope "a2" 1) "the unrecorded batch is not committed"
                finally
                    cleanup ()
            }

            test "two staging calls that read the same count, one parked at its batch write, stage every row once" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = ok "open" (host.Writer.OpenRun(scope, table.Id, options = sliceOf 1))

                    let pausing =
                        PausingStorage(
                            storage,
                            (fun name -> name.StartsWith(layout.StagedPrefix run.RunId, StringComparison.Ordinal))
                        )

                    let parked = hostOn (pausing :> IBlobStorage) [ table ]

                    let pending =
                        Async.StartAsTask(parked.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a1" 10m ]))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the parked call never reached its batch write"

                    let first =
                        ok "the other call" (host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ]))

                    Expect.equal first.StagedRows 1 "the other call stages at the count both read"
                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the parked call did not finish"

                    match pending.Result with
                    | Ok record ->
                        Expect.equal record.StagedRows 2 $"{binding}: the parked call stages at the next count"
                    | Error e -> failtestf "%s: the parked call: %s" binding (FactTableWriteError.describe e)

                    Expect.equal
                        (listed storage scope (layout.StagedPrefix run.RunId)
                         |> List.filter (fun name -> not (name.EndsWith("options.json", StringComparison.Ordinal)))
                         |> List.length)
                        2
                        "two batches"

                    let commit = ok "the commit" (host.Writer.Commit(scope, run.RunId))
                    Expect.equal commit.Change.New 2 "every row, once"
                    Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "the parked call's row"
                    Expect.equal (revenueAt host scope "a2" 1) [ KernelFixtures.scalar 11m ] "the other call's row"
                finally
                    cleanup ()
            }

            // Two calls of one run with the same rows, interleaved: one batch,
            // counted once, and both answer it.
            for parkedAt in [ "record"; "batch" ] do
                let named =
                    if parkedAt = "record" then
                        "one parked at its record write after its batch landed"
                    else
                        "one parked at its batch write until the other recorded"

                test $"two staging calls of the same rows that read the same count stage them once: {named}" {
                    let storage, cleanup, _, _, table, hostOn, host, scope =
                        world FactTableHistoryMode.Replace

                    try
                        let run = ok "open" (host.Writer.OpenRun(scope, table.Id, options = sliceOf 1))
                        let rows = [ dayRow 1 "acme" "a1" 10m ]

                        let pausing =
                            PausingStorage(
                                storage,
                                (fun name ->
                                    if parkedAt = "record" then
                                        name = layout.RecordName run.RunId
                                    else
                                        name.StartsWith(layout.StagedPrefix run.RunId, StringComparison.Ordinal))
                            )

                        let parked = hostOn (pausing :> IBlobStorage) [ table ]
                        let pending = Async.StartAsTask(parked.Writer.WriteRows(scope, run.RunId, rows))

                        if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the parked call never reached its write"

                        let other = ok "the other call" (host.Writer.WriteRows(scope, run.RunId, rows))
                        Expect.equal other.StagedRows 1 $"{binding}: the other call counts the batch once"
                        pausing.Release()

                        if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                            failtest "the parked call did not finish"

                        match pending.Result with
                        | Ok record -> Expect.equal record.StagedRows 1 $"{binding}: the parked call answers the batch"
                        | Error e -> failtestf "%s: the parked call: %s" binding (FactTableWriteError.describe e)

                        Expect.equal
                            (listed storage scope (layout.StagedPrefix run.RunId)
                             |> List.filter (fun name -> not (name.EndsWith("options.json", StringComparison.Ordinal)))
                             |> List.length)
                            1
                            "one batch"

                        let commit = ok "the commit" (host.Writer.Commit(scope, run.RunId))
                        Expect.equal commit.Change.New 1 "the rows, once"
                    finally
                        cleanup ()
                }

            test "rows staged after a commit read its run's record, before its head landed, are not part of it" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                let warnings = new TraceWarnings()
                Diagnostics.Trace.Listeners.Add warnings |> ignore

                try
                    let run = stagedDay host scope table 1 10m

                    // The commit waits at its first write, the table's intent,
                    // after it read the run's record and its rows.
                    let pausing =
                        PausingStorage(storage, (fun name -> name = layout.IntentName table.Id))

                    let committing = hostOn (pausing :> IBlobStorage) [ table ]
                    let pending = Async.StartAsTask(committing.Writer.Commit(scope, run.RunId))

                    if not (pausing.Reached.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit never reached its intent"

                    let staged =
                        ok
                            "rows staged meanwhile"
                            (host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a2" 11m ]))

                    Expect.equal staged.StagedRows 2 "the staging call is answered"
                    pausing.Release()

                    if not (pending.Wait(TimeSpan.FromSeconds 30.0)) then
                        failtest "the commit did not finish"

                    match pending.Result with
                    | Ok commit -> Expect.equal commit.Change.New 1 $"{binding}: the commit holds the rows it read"
                    | Error e -> failtestf "%s: the commit: %s" binding (FactTableWriteError.describe e)

                    match warnings.Naming run.RunId with
                    | [ line ] ->
                        Expect.stringContains line "had staged 2 row(s)" "both counts are named"
                        Expect.stringContains line "after the commit read the run's record" "the window is named"
                    | lines -> failtestf "%s: one warning naming the run, got %A" binding lines

                    Expect.isEmpty (revenueAt host scope "a2" 1) "the later rows are not facts"
                finally
                    Diagnostics.Trace.Listeners.Remove warnings
                    cleanup ()
            }

            test "a staging call's retry with the same rows at another decimal scale is refused as other rows" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let run = ok "open" (host.Writer.OpenRun(scope, table.Id, options = sliceOf 1))

                    let failing =
                        hostOn
                            (ScriptedStorage(
                                storage,
                                fun call name ->
                                    if call = "write" && name = layout.RecordName run.RunId then
                                        Fail
                                    else
                                        Pass
                            )
                            :> IBlobStorage)
                            [ table ]

                    Expect.isError
                        (failing.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a1" 10m ])
                         |> Async.RunSynchronously)
                        "its record write fails after its batch landed"

                    match
                        host.Writer.WriteRows(scope, run.RunId, [ dayRow 1 "acme" "a1" 10.0m ])
                        |> Async.RunSynchronously
                    with
                    | Error e ->
                        Expect.stringContains
                            (FactTableWriteError.describe e)
                            "was written by another call of WriteRows"
                            $"{binding}: equal values written at another scale are other bytes"
                    | Ok r -> failtestf "%s: rows at another scale taken as the same call's: %A" binding r
                finally
                    cleanup ()
            }

            // Release 0.48 stores the head 0.49 does (sequence, run, commit and
            // periods), so one case reads both; 0.47 stores the public head.
            for release in [ "0.50"; "0.49 and 0.48"; "0.47" ] do
                test
                    $"a head written over conditional writes keeps its index where release {release} does not read it, so that release refuses the table's commits" {
                    let storage, cleanup, _, now, table, _, host, scope =
                        world FactTableHistoryMode.Replace

                    try
                        let first = stagedDay host scope table 1 10m
                        ok "the commit" (host.Writer.Commit(scope, first.RunId)) |> ignore
                        let bytes, _ = headOf storage scope table
                        let name = layout.HeadName table.Id

                        let put (value: 'T) =
                            ok
                                "the head as that release reads it"
                                (FactTableBlobIo.put storage scope.ScopeId name value)

                        // The head as the earlier release reads it, and
                        // writes it back.
                        match release with
                        | "0.50" ->
                            match FactTableBlobIo.deserialize<IndexedReleaseHead> "head" bytes with
                            | Ok head ->
                                Expect.equal
                                    (head.Index, head.Periods)
                                    (None, None)
                                    $"{binding}: release 0.50 sees no index"

                                put head
                            | Error e -> failtestf "%s" (FactTableWriteError.describe e)
                        | "0.49 and 0.48" ->
                            match FactTableBlobIo.deserialize<PeriodReleaseHead> "head" bytes with
                            | Ok head ->
                                Expect.isNone head.Periods "releases 0.49 and 0.48 see no periods"
                                put head
                            | Error e -> failtestf "%s" (FactTableWriteError.describe e)
                        | _ ->
                            match FactTableBlobIo.deserialize<FactTableHead> "head" bytes with
                            | Ok head -> put head
                            | Error e -> failtestf "%s" (FactTableWriteError.describe e)

                        // Its commit reads the table's rows as that release
                        // does: from neither member, so from the snapshot.
                        now.Value <- t0.AddDays 1.0
                        let next = stagedDay host scope table 2 20m

                        match host.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                        | Error e ->
                            let text = FactTableWriteError.describe e
                            Expect.stringContains text "the table's current snapshot" "the earlier release's words"
                            Expect.stringContains text "is missing" "the earlier release's words"
                        | Ok c -> failtestf "%s: release %s committed over the head: %A" binding release c

                        Expect.equal (revenueAt host scope "a1" 1) [ KernelFixtures.scalar 10m ] "nothing was changed"
                    finally
                        cleanup ()
                }

            test
                "the commit that carries a table an earlier release wrote whole into periods deletes a snapshot left at its sequence, so the fence holds" {
                let storage, cleanup, _, now, table, _, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let first = stagedDay host scope table 1 10m
                    ok "the commit" (host.Writer.Commit(scope, first.RunId)) |> ignore
                    toWholeTable storage scope.ScopeId table.Id

                    // What an earlier release leaves when its head write at 2
                    // fails: its snapshot at 2.
                    let left = snapshotName table.Id 2L

                    let snapshot =
                        match
                            FactTableBlobIo.tryDownload storage scope.ScopeId (snapshotName table.Id 1L)
                            |> Async.RunSynchronously
                        with
                        | Ok(Some bytes) -> bytes
                        | other -> failtestf "the snapshot: %A" other

                    match storage.Upload(scope.ScopeId, left, snapshot) |> Async.RunSynchronously with
                    | Ok _ -> ()
                    | Error e -> failtestf "%s" e

                    now.Value <- t0.AddDays 1.0
                    let carried = stagedDay host scope table 2 20m
                    let commit = ok "the commit into periods" (host.Writer.Commit(scope, carried.RunId))
                    Expect.equal commit.Watermark.Sequence 2L "it lands at 2"

                    Expect.equal
                        (FactTableBlobIo.tryDownload storage scope.ScopeId left |> Async.RunSynchronously)
                        (Ok None)
                        $"{binding}: the snapshot left at 2 is gone"

                    // The head as release 0.50 reads it, and writes it back.
                    let bytes, _ = headOf storage scope table

                    match FactTableBlobIo.deserialize<IndexedReleaseHead> "head" bytes with
                    | Ok head ->
                        ok
                            "the head as that release reads it"
                            (FactTableBlobIo.put storage scope.ScopeId (layout.HeadName table.Id) head)
                    | Error e -> failtestf "%s" (FactTableWriteError.describe e)

                    now.Value <- t0.AddDays 2.0
                    let next = stagedDay host scope table 3 30m

                    match host.Writer.Commit(scope, next.RunId) |> Async.RunSynchronously with
                    | Error e ->
                        let text = FactTableWriteError.describe e

                        Expect.stringContains
                            text
                            $"the table's current snapshot '{left}' is missing"
                            "the earlier release's words"
                    | Ok c -> failtestf "%s: release 0.50 committed over the head: %A" binding c
                finally
                    cleanup ()
            }

            test "this release reads a head's index member before its older index member, and reads the older one alone" {
                let storage, cleanup, _, now, table, _, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let name = layout.HeadName table.Id

                    let stored () =
                        match
                            FactTableBlobIo.tryGet<FactTableStoredHead> storage scope.ScopeId name
                            |> Async.RunSynchronously
                        with
                        | Ok(Some head) -> head
                        | other -> failtestf "the head: %A" other

                    let first = stagedDay host scope table 1 10m
                    ok "the first commit" (host.Writer.Commit(scope, first.RunId)) |> ignore
                    let head = stored ()
                    Expect.isNone head.Index "no older member over conditional writes"
                    let root = Option.get head.IndexRoot

                    // Both members: the index member is read.
                    ok
                        "both members"
                        (FactTableBlobIo.put storage scope.ScopeId name {
                            head with
                                Index = Some(root + ".absent")
                        })

                    now.Value <- t0.AddDays 1.0
                    let second = stagedDay host scope table 2 20m

                    ok $"{binding}: a commit over both members" (host.Writer.Commit(scope, second.RunId))
                    |> ignore

                    // The member moved back to the older one, as a rollback
                    // leaves it: this release reads it, and so would the
                    // release before.
                    let head = stored ()

                    ok
                        "the member moved back"
                        (FactTableBlobIo.put storage scope.ScopeId name {
                            head with
                                Index = head.IndexRoot
                                IndexRoot = None
                        })

                    match
                        FactTableBlobIo.tryDownload storage scope.ScopeId name
                        |> Async.RunSynchronously
                        |> Result.map (Option.map (FactTableBlobIo.deserialize<IndexedReleaseHead> "head"))
                    with
                    | Ok(Some(Ok earlier)) -> Expect.isSome earlier.Index "the release before reads it"
                    | other -> failtestf "the head as the release before reads it: %A" other

                    now.Value <- t0.AddDays 2.0
                    let third = stagedDay host scope table 3 30m

                    ok $"{binding}: a commit over the older member" (host.Writer.Commit(scope, third.RunId))
                    |> ignore

                    for n, value in [ 1, 10m; 2, 20m; 3, 30m ] do
                        Expect.equal (revenueAt host scope "a1" n) [ KernelFixtures.scalar value ] $"day {n}"
                finally
                    cleanup ()
            }

            test "a head written without conditional writes keeps its index where the release before reads it" {
                let storage, cleanup, _, _, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                try
                    let plain =
                        hostOn (PlainScriptedStorage(storage, (fun _ _ -> Pass)) :> IBlobStorage) [ table ]

                    let first = stagedDay host scope table 1 10m
                    ok "the plain commit" (plain.Writer.Commit(scope, first.RunId)) |> ignore
                    let bytes, _ = headOf storage scope table

                    match FactTableBlobIo.deserialize<IndexedReleaseHead> "head" bytes with
                    | Ok earlier -> Expect.isSome earlier.Index $"{binding}: the release before reads its index"
                    | Error e -> failtestf "%s" (FactTableWriteError.describe e)
                finally
                    cleanup ()
            }

            test "a later commit removes what an attempt it passed over left under its sequence" {
                let storage, cleanup, _, now, table, hostOn, host, scope =
                    world FactTableHistoryMode.Replace

                let headName = layout.HeadName table.Id

                let inAreas (name: string) =
                    layout.Areas
                    |> List.exists (fun area -> name.StartsWith(root + area + "/", StringComparison.Ordinal))

                try
                    let first = stagedDay host scope table 1 10m
                    ok "the first commit" (host.Writer.Commit(scope, first.RunId)) |> ignore

                    let headless =
                        hostOn
                            (ScriptedStorage(
                                storage,
                                fun call name ->
                                    if (call = "write" && name = headName) || (call = "delete" && inAreas name) then
                                        Fail
                                    else
                                        Pass
                            )
                            :> IBlobStorage)
                            [ table ]

                    now.Value <- t0.AddDays 2.0
                    let failed = stagedDay host scope table 2 20m
                    Expect.isError (headless.Writer.Commit(scope, failed.RunId) |> Async.RunSynchronously) "it fails"

                    let underTwo () =
                        layout.Areas
                        |> List.collect (fun area -> listed storage scope (sprintf "%s%s/%s/" root area table.Id))
                        |> List.filter (fun name -> name.Contains "/2-" || name.Contains "/00000000000000000002")

                    Expect.isNonEmpty (underTwo ()) "the attempt left blobs under sequence 2"

                    now.Value <- t0.AddDays 4.0
                    let next = stagedDay host scope table 3 30m
                    let commit = ok "the next commit" (host.Writer.Commit(scope, next.RunId))
                    Expect.equal commit.Watermark.Sequence 3L "it lands past the passed-over sequence"
                    Expect.isEmpty (underTwo ()) "and removes what was left under it"
                finally
                    cleanup ()
            }
        ]

    // The digest of the drafts this release derives from one fixed input,
    // by derivation version. A change to the derivation changes it, and is
    // refused here until the version is raised and its digest pinned.
    let pinned =
        Map [ 1, "e745f323076dbfae0da38cfb33931661bf2586e9a8c4bf990aa320aa52056a4f" ]

    let derivation = test "the drafts derived from fixed rows are pinned to the derivation version" {
        let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
        let first = day 1

        let watermark: FactTableWatermark = {
            TableId = table.Id
            Sequence = 3L
            CommittedAt = t0
            ContentDigest = String('c', 64)
        }

        let provenance =
            ImportedRun [
                {
                    importOrigin "acme" None [] with
                        Cells = [
                            {
                                importedCell "acme" "a1" "revenue" Disclosure.Internal with
                                    From = Instant.toDateTime first.From
                                    To = Instant.toDateTime first.To
                            }
                        ]
                }
            ]

        let options =
            FactTableRunOptions.none
            |> FactTableRunOptions.forSlice first
            |> FactTableRunOptions.withInputs [ inputHash 'a' ]
            |> FactTableRunOptions.withMethod (DeclaredMethod.create "sales.derive" "v1")

        let removed: FactTableSnapshotRow = {
            Subject = [ "acme"; "a2" ]
            From = Instant.toDateTime first.From
            To = Instant.toDateTime first.To
            Label = first.Label
            Cells = []
        }

        let digest =
            FactTableDerivation.drafts table "run-pinned" provenance options watermark [
                dayRow 1 "acme" "a1" 10m
                dayRow 1 "acme" "a3" 12m
            ] [ removed ]
            |> FactTableSettlement.draftsDigest

        match pinned.TryFind FactTableSettlement.DerivationVersion with
        | Some expected ->
            Expect.equal
                digest
                expected
                "the drafts for these rows changed: raise FactTableSettlement.DerivationVersion and pin the new digest under it"
        | None ->
            failtestf
                "derivation version %d has no pinned digest: pin %s under it"
                FactTableSettlement.DerivationVersion
                digest
    }

    testList
        "DefaultFactTableWriter — a commit that lands is settled by whichever call meets it"
        (derivation
         :: (conditionalBindings
             |> List.map (fun (binding, storageOf) -> cases binding storageOf)))

// ─── A decorator carries every capability of the writer it decorates ──
//
// The optional capabilities a writer offers beside `IFactTableWriter`: the
// orphan sweep, and the narrow run reads a trigger observes a commit
// through. A decorator that hides one costs nothing visible: its sweep
// reclaims nothing, and observing its commits reads the whole run ledger.
// So every shipped writer type is found by a scan and held to carrying both,
// and every shipped decorator is walked, alone and in the order a host
// composes them, over a writer that has both.

let private silent =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// The capability interfaces a decorator must carry.
let private capabilities = [ typeof<IFactTableOrphanSweep>; typeof<IFactTableRunObservation> ]

/// A writer with every capability, counting the calls each one takes and
/// the calls to `Runs`, the read a missing capability falls back to.
type private CapableWriter() =
    let calls = Collections.Concurrent.ConcurrentDictionary<string, int>()

    let call (name: string) =
        calls.AddOrUpdate(name, 1, fun _ n -> n + 1) |> ignore

    let unused () =
        async.Return(Error(FactTableStorageFailure "the capable writer answers its capabilities only"))

    member _.Calls(name: string) =
        match calls.TryGetValue name with
        | true, n -> n
        | false, _ -> 0

    member _.Reset() = calls.Clear()

    interface IFactTableWriter with
        member _.OpenRun(_, _, ?provenance, ?options) =
            ignore (provenance, options)
            unused ()

        member _.WriteRows(_, _, _) = unused ()
        member _.Commit(_, _) = unused ()
        member _.Abandon(_, _, _) = unused ()

        member _.Runs(_, _) =
            call "Runs"
            async.Return(Ok [])

        member _.Status(_, _) = unused ()

    interface IFactTableOrphanSweep with
        member _.SweepOrphans _ =
            call "SweepOrphans"
            async.Return(Ok FactTableOrphanSweepReport.empty)

    interface IFactTableRunObservation with
        member _.Observe(_, _, _) =
            call "Observe"
            async.Return(Ok None)

        member _.RunKeys(_, _) =
            call "RunKeys"
            async.Return(Ok [])

        member _.RunRecords(_, _, _) =
            call "RunRecords"
            async.Return(Ok [])

/// A decorator written directly over `IFactTableWriter`, as a host might
/// write one: it carries no capability of the writer it decorates.
let private hiding (inner: IFactTableWriter) : IFactTableWriter =
    { new IFactTableWriter with
        member _.OpenRun(scope, tableId, ?provenance, ?options) =
            inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

        member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)
        member _.Commit(scope, runId) = inner.Commit(scope, runId)
        member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)
        member _.Runs(scope, tableId) = inner.Runs(scope, tableId)
        member _.Status(scope, tableId) = inner.Status(scope, tableId)
    }

/// Every shipped decorator over a writer, in the order a host composes them:
/// `FactsCompose.withOptions` puts the change signal over the default writer,
/// then the delegate writer, the delivery trigger, the tolerance triggers and
/// the slice vintages, and the host's `FactBrowseHandler.withFactBrowse` puts
/// the browse notice outermost. The base decorator heads the list alone.
let private shippedDecorators: (string * (IFactTableWriter -> IFactTableWriter)) list = [
    "the base decorator", (fun inner -> FactTableWriterDecorator(inner) :> IFactTableWriter)
    "the change-signal decorator",
    FactTableChangeSignal.raisingWriter (FactTableChangeSignal.create None (fun () -> false))
    "the delegate writer handing a table on", delegatePassThrough
    "the delivery trigger", DeliveryTrigger.decorate (fun _ -> [ "narrative" ]) (fun () -> None) (fun () -> None) silent
    "the tolerance trigger",
    ToleranceTrigger.decorate
        []
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        (fun () -> None)
        silent
    "the slice-vintage job", FactSliceVintageJob.decorate [] (fun () -> None) (fun () -> None) silent
    "the browse notice", notifying
]

/// The types of an assembly, as many as load.
let private typesOf (assembly: Reflection.Assembly) : Type list =
    try
        List.ofArray (assembly.GetTypes())
    with :? Reflection.ReflectionTypeLoadException as e ->
        e.Types |> Array.filter (isNull >> not) |> List.ofArray

/// Every shipped `ToolUp.*` assembly beside this pack that is, or builds on,
/// the facts tier: a test assembly is not shipped.
let private shippedAssemblies () : Reflection.Assembly list =
    let facts = typeof<IFactTableWriter>.Assembly
    let factsName = facts.GetName().Name

    [
        for path in IO.Directory.GetFiles(AppContext.BaseDirectory, "ToolUp.*.dll") do
            let name = Reflection.AssemblyName.GetAssemblyName path

            if not (name.Name.Contains "Test") then
                match
                    (try
                        Some(Reflection.Assembly.Load name)
                     with _ ->
                         None)
                with
                | Some assembly when
                    assembly = facts
                    || assembly.GetReferencedAssemblies() |> Array.exists (fun r -> r.Name = factsName)
                    ->
                    assembly
                | _ -> ()
    ]

/// The writer types in `assemblies` and, for each that lacks one, the
/// capabilities it lacks.
let private writerTypes (assemblies: Reflection.Assembly list) : (Type * string list) list = [
    for assembly in assemblies do
        for t in typesOf assembly do
            if t.IsClass && not t.IsAbstract && typeof<IFactTableWriter>.IsAssignableFrom t then
                t,
                [
                    for c in capabilities do
                        if not (c.IsAssignableFrom t) then
                            c.Name
                ]
]

/// What a capable writer took through `writer`: observing a run, its table's
/// run keys and records, and a sweep. Every one should reach the capability,
/// and none the ledger.
let private reached (capable: CapableWriter) (writer: IFactTableWriter) =
    let scope = TestScope.resolved "scope"
    capable.Reset()

    ok "observe" (FactTableRunObservation.observe writer scope "sku-sales" "run-1")
    |> ignore

    ok "keys" (FactTableRunObservation.keys writer scope "sku-sales") |> ignore

    ok "records" (FactTableRunObservation.records writer scope "sku-sales" [ "run-1" ])
    |> ignore

    ok "sweep" (FactTableOrphanSweep.sweep writer scope) |> ignore

    [ "Observe"; "RunKeys"; "RunRecords"; "SweepOrphans"; "Runs" ]
    |> List.map (fun name -> name, capable.Calls name)

let private everyCapability = [ "Observe", 1; "RunKeys", 1; "RunRecords", 1; "SweepOrphans", 1; "Runs", 0 ]

/// A writer decorator cannot drop a capability.
let capabilityTests =
    testList "IFactTableWriter decorators carry every capability" [

        test "every shipped writer type carries the sweep and the narrow run reads" {
            let found = writerTypes (shippedAssemblies ())
            let names = found |> List.map (fst >> _.FullName)

            for expected in [ typeof<DefaultFactTableWriter>; typeof<FactTableWriterDecorator> ] do
                Expect.contains names expected.FullName $"the scan finds {expected.Name}"

            for t, missing in found do
                Expect.isEmpty missing $"{t.FullName} implements IFactTableWriter without {missing}"
        }

        test "the scan finds a decorator written directly over the writer" {
            let hider = (hiding (CapableWriter())).GetType()

            let found =
                writerTypes [ typeof<CapableWriter>.Assembly ]
                |> List.tryFind (fun (t, _) -> t = hider)

            Expect.equal
                (found |> Option.map snd)
                (Some [ "IFactTableOrphanSweep"; "IFactTableRunObservation" ])
                "the scan names both capabilities it hides"
        }

        test "each shipped decorator alone hands every capability to the writer it decorates" {
            for name, decorate in shippedDecorators do
                let capable = CapableWriter()
                let writer = decorate capable

                for c in capabilities do
                    Expect.isTrue (c.IsInstanceOfType writer) $"{name} implements {c.Name}"

                Expect.equal
                    (reached capable writer)
                    everyCapability
                    $"{name} reaches each capability, never the ledger"
        }

        test "the decorators composed in a host's order hand every capability to the writer beneath" {
            let capable = CapableWriter()

            let writer =
                shippedDecorators
                |> List.fold (fun (w: IFactTableWriter) (_, decorate) -> decorate w) (capable :> IFactTableWriter)

            for c in capabilities do
                Expect.isTrue (c.IsInstanceOfType writer) $"the composed writer implements {c.Name}"

            Expect.equal (reached capable writer) everyCapability "the chain reaches each capability, never the ledger"
        }

        test "every shipped decorator built on the base is walked" {
            let walked =
                shippedDecorators
                |> List.map (fun (_, decorate) -> (decorate (CapableWriter())).GetType())

            for t, _ in writerTypes (shippedAssemblies ()) do
                if t.IsSubclassOf typeof<FactTableWriterDecorator> then
                    Expect.isTrue (List.contains t walked) $"{t.FullName} is a shipped decorator the walk does not take"
        }

        test "a writer that hides the narrow run reads is warned about once a process, by its type" {
            let said = Collections.Concurrent.ConcurrentQueue<string>()
            let prior = FactTableRunObservation.warn
            FactTableRunObservation.warn <- said.Enqueue

            try
                let capable = CapableWriter()
                let inner = capable :> IFactTableWriter

                // A host's own decorator, of a type nothing else reads through.
                let host =
                    { new IFactTableWriter with
                        member _.OpenRun(scope, tableId, ?provenance, ?options) =
                            inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

                        member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)
                        member _.Commit(scope, runId) = inner.Commit(scope, runId)
                        member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)
                        member _.Runs(scope, tableId) = inner.Runs(scope, tableId)
                        member _.Status(scope, tableId) = inner.Status(scope, tableId)
                    }

                // Under a platform decorator, as a host composes its own.
                let composed =
                    FactTableChangeSignal.raisingWriter (FactTableChangeSignal.create None (fun () -> false)) host

                for _ in 1..2 do
                    reached capable composed |> ignore

                Expect.equal said.Count 1 "one warning, however often it is read"
                Expect.stringContains (Seq.head said) (host.GetType().FullName) "naming the type that hid it"
                Expect.equal (capable.Calls "Runs") 3 "and the reads went through the ledger"

                let other =
                    { new FactTableWriterDecorator(capable) with
                        override _.Commit(scope, runId) = inner.Commit(scope, runId)
                    }

                reached capable other |> ignore
                Expect.equal said.Count 1 "a decorator on the base hides nothing, and is not warned about"

                let another =
                    { new IFactTableWriter with
                        member _.OpenRun(scope, tableId, ?provenance, ?options) =
                            host.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

                        member _.WriteRows(scope, runId, rows) = host.WriteRows(scope, runId, rows)
                        member _.Commit(scope, runId) = host.Commit(scope, runId)
                        member _.Abandon(scope, runId, reason) = host.Abandon(scope, runId, reason)
                        member _.Runs(scope, tableId) = host.Runs(scope, tableId)
                        member _.Status(scope, tableId) = host.Status(scope, tableId)
                    }

                reached capable another |> ignore
                Expect.equal said.Count 2 "another hiding type is warned about on its own"
                Expect.stringContains (Seq.last said) (another.GetType().FullName) "by its own name"
            finally
                FactTableRunObservation.warn <- prior
        }
    ]

// ─── A table's standing costs a fixed number of reads ────────────────
//
// `Status` reaches a table's latest run through its latest-run pointer, so
// the store reads it costs grow neither with the table's own run history nor
// with another table's. A scope written before the pointer existed is
// indexed by its first standing read, once. Bound to each writer over the
// storage it keeps its runs in, and the layout root it keeps them under.

/// An `IBlobStorage` decorator counting the traffic under `prefix`: the
/// store reads (a blob read, an existence probe and a listing each count
/// one), the listings, the bytes read and written, and every operation.
type private CountingStorage(inner: IBlobStorage, prefix: string) =
    let gate = obj ()
    let mutable reads = 0
    let mutable lists = 0
    let mutable bytesRead = 0L
    let mutable bytesWritten = 0L
    let mutable operations = 0

    let under (name: string) =
        name.StartsWith(prefix, StringComparison.Ordinal)

    let count (name: string) (isRead: bool) (isList: bool) (read: int64) (written: int64) =
        if under name then
            lock gate (fun () ->
                operations <- operations + 1
                bytesRead <- bytesRead + read
                bytesWritten <- bytesWritten + written

                if isRead then
                    reads <- reads + 1

                if isList then
                    lists <- lists + 1)

    /// Reads under the prefix since the last reset, listings included.
    member _.Reads = lock gate (fun () -> reads)

    /// Listings under the prefix since the last reset.
    member _.Lists = lock gate (fun () -> lists)

    /// Count one request on `name`.
    member _.Note(name: string, isRead: bool, read: int64, written: int64) = count name isRead false read written

    /// Bytes read and written under the prefix, and the operations, since
    /// the last reset.
    member _.Traffic = lock gate (fun () -> bytesRead, bytesWritten, operations)

    member _.Reset() =
        lock gate (fun () ->
            reads <- 0
            lists <- 0
            bytesRead <- 0L
            bytesWritten <- 0L
            operations <- 0)

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) =
            count blobName false false 0L (int64 content.Length)
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            let! result = inner.Download(container, blobName)

            let bytes =
                match result with
                | Ok bytes -> int64 bytes.Length
                | Error _ -> 0L

            count blobName true false bytes 0L
            return result
        }

        member _.Delete(container, blobName) =
            count blobName false false 0L 0L
            inner.Delete(container, blobName)

        member _.List(container, listPrefix) =
            count listPrefix true true 0L 0L
            inner.List(container, listPrefix)

        member _.Exists(container, blobName) =
            count blobName true false 0L 0L
            inner.Exists(container, blobName)

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            count blobName true false length 0L
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// A counting store that keeps the conditional writes of `inner`, which
/// takes them.
type private ConditionalCountingStorage(inner: IBlobStorage, prefix: string) =
    inherit CountingStorage(inner, prefix)

    interface IConditionalBlobStorage with
        member this.DownloadWithETag(container, blobName) = async {
            let! result = (inner :?> IConditionalBlobStorage).DownloadWithETag(container, blobName)

            let bytes =
                match result with
                | Ok(bytes, _) -> int64 bytes.Length
                | Error _ -> 0L

            this.Note(blobName, true, bytes, 0L)
            return result
        }

        member this.UploadWithETag(container, blobName, content, condition) =
            this.Note(blobName, false, 0L, int64 content.Length)
            (inner :?> IConditionalBlobStorage).UploadWithETag(container, blobName, content, condition)

/// `inner` with the delivery trigger watching `watched`, the traffic counted
/// from the moment `inner`'s own commit returns: what `counting` reports after
/// a commit is what observing it for its triggers cost. No scheduler and no
/// request are composed, so nothing fires; the observation still reads.
let private observing (counting: CountingStorage) (watched: string) (inner: IFactTableWriter) : IFactTableWriter =
    let measured =
        { new FactTableWriterDecorator(inner) with
            override _.Commit(scope, runId) = async {
                let! result = inner.Commit(scope, runId)
                counting.Reset()
                return result
            }
        }
        :> IFactTableWriter

    DeliveryTrigger.decorate
        (fun tableId -> if tableId = watched then [ "narrative" ] else [])
        (fun () -> None)
        (fun () -> None)
        silent
        measured

/// A writer over counted storage on a clock the test moves, and the fact
/// browse reading its runs.
type private BrowseWorld = {
    Counting: CountingStorage
    Now: DateTime ref
    Fixture: FactTableWriterFixture
    Deps: FactBrowseHandler.FactBrowseDeps
}

/// The standing-read pack: `writerOn` builds the writer over a given
/// storage, and `root` is the layout root its run records sit under.
let latestRunReadTests (name: string) (root: string) (writerOn: IBlobStorage -> FactTableWriterFactory) =
    let tableA =
        skuTable "sku-a" FactTableHistoryMode.Replace FactTableRequirement.Optional

    let tableB =
        skuTable "sku-b" FactTableHistoryMode.Replace FactTableRequirement.Optional

    let world () =
        let counting = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root)

        counting, writerOn counting (fun () -> t0) [ tableA; tableB ] registry

    let publish (f: FactTableWriterFixture) (tableId: string) (times: int) =
        for i in 1..times do
            runOf f.Writer f.ScopeA tableId [ [ row "acme" "s1" (decimal i) "core" ] ]
            |> committed (sprintf "%s run %d" tableId i)
            |> ignore

    /// A standing read with the reads and listings it cost.
    let standing (counting: CountingStorage) (f: FactTableWriterFixture) (tableId: string) =
        counting.Reset()
        let status = ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, tableId))
        status, counting.Reads, counting.Lists

    let newest (f: FactTableWriterFixture) (tableId: string) =
        ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, tableId))
        |> List.tryHead
        |> Option.map _.RunId

    // Observing a commit for its triggers: a daily table the trigger watches,
    // beside `tableB`'s runs.
    let watched = dailyTable "sku-watched" FactTableHistoryMode.AppendByRun

    let observedWorld () =
        let counting = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root)
        counting, writerOn counting (fun () -> t0) [ watched; tableB ] registry

    let dayOf (n: int) : TemporalExtent =
        let from = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float n)
        KernelFixtures.period from (from.AddDays 1.0) (Some(from.ToString "yyyy-MM-dd"))

    /// Commit day `n` of the watched table through `writer` as a one-day
    /// slice, or as a whole-table run for `None`, and answer the run's id.
    let commitDay (writer: IFactTableWriter) (f: FactTableWriterFixture) (n: int option) (revenue: decimal) =
        let scope = TestScope.resolved f.ScopeA
        let day = defaultArg n 1

        let run =
            match n with
            | Some n ->
                ok
                    "open"
                    (writer.OpenRun(
                        scope,
                        watched.Id,
                        options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (dayOf n))
                    ))
            | None -> ok "open" (writer.OpenRun(scope, watched.Id))

        ok
            "write"
            (writer.WriteRows(
                scope,
                run.RunId,
                [
                    {
                        row "acme" "s1" revenue "core" with
                            Period = dayOf day
                    }
                ]
            ))
        |> ignore

        ok "commit" (writer.Commit(scope, run.RunId)) |> ignore
        run.RunId

    /// The observation through `writer`, and what the table's runs say it is.
    let observedAndLedger (writer: IFactTableWriter) (f: FactTableWriterFixture) (runId: string) =
        let scope = TestScope.resolved f.ScopeA

        let observed =
            ok "observe" (FactTableRunObservation.observe writer scope watched.Id runId)

        let ledger =
            ok "runs" (f.Writer.Runs(scope, watched.Id))
            |> FactTableRunObservation.ofRuns runId

        observed, ledger

    /// The reads observing each of `days` consecutive daily commits made, ten
    /// runs of `tableB` landing before each: `shape` composes what sits
    /// between the trigger and the writer.
    let observationCosts (shape: IFactTableWriter -> IFactTableWriter) (days: int) =
        let counting, f = observedWorld ()
        let writer = observing counting watched.Id (shape f.Writer)

        [
            for n in 1..days ->
                publish f tableB.Id 10
                commitDay writer f (Some n) (decimal n) |> ignore
                counting.Reads, counting.Lists
        ]

    // The fact browse's run reads over the pack's writer: a page of a table's
    // runs, the days it committed on, and its standing at a day.
    let logTable =
        skuTable "sku-log" FactTableHistoryMode.AppendByRun FactTableRequirement.Optional

    let browseWorld () : BrowseWorld =
        let counting = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root)
        let now = ref t0
        let f = writerOn counting (fun () -> now.Value) [ logTable; tableB ] registry
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        let deps: FactBrowseHandler.FactBrowseDeps = {
            Tables =
                FactTableRegistry.build [
                    for t in [ logTable; tableB ] ->
                        {
                            FactTableRegistration.Module = "sales"
                            Definition = t
                        }
                ] []
            Writer = Some f.Writer
            Store = f.Facts
            Gate = FactDisclosureGate.held (FactDisclosureGate.create f.Facts events)
            Registry = Some registry
            Clock = fun () -> now.Value
            Views = None
        }

        {
            Counting = counting
            Now = now
            Fixture = f
            Deps = deps
        }

    /// Commit one run of `tableId` a day, on days `first` to `last`.
    let commitDays (w: BrowseWorld) (tableId: string) (first: int) (last: int) =
        for n in first..last do
            w.Now.Value <- t0.AddDays(float n).AddHours 6.0

            runOf w.Fixture.Writer w.Fixture.ScopeA tableId [ [ row "acme" "s1" (decimal n) "core" ] ]
            |> committed (sprintf "%s day %d" tableId n)
            |> ignore

    /// What each browse read of the table's runs costs, with what it answers.
    let browseCosts (w: BrowseWorld) =
        let scope = TestScope.resolved w.Fixture.ScopeA

        let measured (read: string) (answer: unit -> Result<'T, string>) =
            w.Counting.Reset()

            match answer () with
            | Ok _ -> read, w.Counting.Reads, w.Counting.Lists
            | Error e -> failtestf "%s: %s" read e

        [
            measured "page of ten" (fun () ->
                FactBrowseHandler.listRuns w.Deps scope (logTable.Id, 0, 10)
                |> Async.RunSynchronously)
            measured "table detail" (fun () ->
                FactBrowseHandler.getTable w.Deps scope logTable.Id |> Async.RunSynchronously)
            measured "table as of day 5" (fun () ->
                FactBrowseHandler.getTableAsOf w.Deps scope (logTable.Id, t0.AddDays 5.0)
                |> Async.RunSynchronously)
        ]

    /// The browse's run reads answer exactly what the table's runs say.
    let expectLedgerAnswers (w: BrowseWorld) =
        let scope = TestScope.resolved w.Fixture.ScopeA
        let runs = ok "runs" (w.Fixture.Writer.Runs(scope, logTable.Id))

        let committedOn (run: FactTableRunRecord) =
            match run.Status with
            | FactTableRunStatus.Committed c -> Some c
            | _ -> None

        for page in 0..3 do
            match
                FactBrowseHandler.listRuns w.Deps scope (logTable.Id, page, 7)
                |> Async.RunSynchronously
            with
            | Error e -> failtestf "page %d: %s" page e
            | Ok answer ->
                Expect.equal answer.TotalRuns runs.Length $"page {page} counts every run"

                Expect.equal
                    (answer.Runs |> List.map _.RunId)
                    (runs
                     |> List.skip (min runs.Length (page * 7))
                     |> List.truncate 7
                     |> List.map _.RunId)
                    $"page {page} shows the runs the ledger orders there"

        let days =
            runs
            |> List.choose committedOn
            |> List.map (fun c -> c.Watermark.CommittedAt.Date)
            |> List.distinct
            |> List.sortDescending

        match FactBrowseHandler.getTable w.Deps scope logTable.Id |> Async.RunSynchronously with
        | Error e -> failtestf "detail: %s" e
        | Ok detail -> Expect.equal detail.RunDays days "the run days are the days a run committed on"

        for day in [ 1; 4; 9 ] do
            let at = t0.AddDays(float day)

            match
                FactBrowseHandler.getTableAsOf w.Deps scope (logTable.Id, at)
                |> Async.RunSynchronously
            with
            | Error e -> failtestf "as of day %d: %s" day e
            | Ok detail ->
                let close = at.Date.AddDays 1.0

                let expected =
                    runs
                    |> List.choose committedOn
                    |> List.filter (fun c -> c.Watermark.CommittedAt < close)
                    |> List.sortBy _.Watermark.Sequence
                    |> List.tryLast

                Expect.equal
                    detail.Listing.RunStamp
                    (expected |> Option.map (fun c -> FactTableWatermark.render c.Watermark))
                    $"as of day {day}, the run last committed by its close"

                Expect.equal
                    detail.Listing.LatestRunOutcome
                    (Some "succeeded")
                    $"and its latest run's outcome, as of day {day}"

    testList $"IFactTableWriter standing reads — {name}" [
        test "a table's standing costs the same reads after one run as after forty, beside a longer ledger" {
            let counting, f = world ()
            publish f tableA.Id 1
            let _, short, _ = standing counting f tableA.Id

            publish f tableA.Id 39
            publish f tableB.Id 60
            let status, long, lists = standing counting f tableA.Id

            Expect.equal long short "the reads do not grow with the ledger"
            Expect.equal lists 0 "and the ledger is never listed"

            Expect.equal
                (status.LatestRun |> Option.map _.RunId)
                (newest f tableA.Id)
                "the latest run is the ledger's newest"
        }

        test "a table that has never run costs no ledger read once its scope is indexed" {
            let counting, f = world ()
            publish f tableA.Id 20
            let first, _, _ = standing counting f tableB.Id
            publish f tableA.Id 20
            let status, _, lists = standing counting f tableB.Id

            Expect.isNone first.LatestRun "no run"
            Expect.isNone status.LatestRun "still none"
            Expect.equal lists 0 "and, the scope indexed by its first standing read, the ledger is not listed again"
        }

        test "an open and then an abandoned run read as the latest, in the ledger's order" {
            let _, f = world ()
            publish f tableA.Id 3
            let scope = TestScope.resolved f.ScopeA
            let opened = ok "open" (f.Writer.OpenRun(scope, tableA.Id))
            let whileOpen = ok "status" (f.Writer.Status(scope, tableA.Id))

            Expect.equal (whileOpen.LatestRun |> Option.map _.RunId) (Some opened.RunId) "the open run is the latest"
            Expect.equal (whileOpen.LatestRun |> Option.map _.RunId) (newest f tableA.Id) "as the ledger orders it"

            ok "abandon" (f.Writer.Abandon(scope, opened.RunId, "stopped")) |> ignore
            let after = ok "status" (f.Writer.Status(scope, tableA.Id))

            Expect.equal
                (after.LatestRun |> Option.map _.RunId)
                (Some opened.RunId)
                "the abandoned run is still the latest"

            Expect.equal
                after.LatestRun
                (ok "runs" (f.Writer.Runs(scope, tableA.Id)) |> List.tryHead)
                "and reads as its record"
        }

        test "a ledger written before the pointer is indexed by its first standing read, once" {
            let counting, f = world ()
            publish f tableA.Id 5
            publish f tableB.Id 3
            let storage = counting :> IBlobStorage

            // The scope as an earlier release left it: run records, no index.
            let index = (storage.List(f.ScopeA, root + "latest") |> Async.RunSynchronously)

            Expect.isNonEmpty index "the writer keeps an index under the root"

            for blob in index do
                match storage.Delete(f.ScopeA, blob) |> Async.RunSynchronously with
                | Ok() -> ()
                | Error e -> failtestf "delete %s: %s" blob e

            let first, _, firstLists = standing counting f tableA.Id
            let again, _, againLists = standing counting f tableA.Id
            let other, _, otherLists = standing counting f tableB.Id

            Expect.equal
                (first.LatestRun |> Option.map _.RunId)
                (newest f tableA.Id)
                "the first read answers from the ledger"

            Expect.isGreaterThan firstLists 0 "reading it once"
            Expect.equal again.LatestRun first.LatestRun "the next read answers the same"
            Expect.equal againLists 0 "through the index"
            Expect.equal (other.LatestRun |> Option.map _.RunId) (newest f tableB.Id) "every table was indexed"
            Expect.equal otherLists 0 "by that one read"
        }

        test
            "observing a daily commit for its triggers reads as much on the fortieth day as on the third, beside a growing ledger (forge#1538)" {
            let days = 40
            let early = 3

            // Bare, and beneath the change-signal decorator the composition
            // always puts between the trigger and a platform writer.
            let raising =
                FactTableChangeSignal.raisingWriter (FactTableChangeSignal.create None (fun () -> false))

            for shape, composed in [ id, "the writer"; raising, "the change-signal decorator over it" ] do
                let costs = observationCosts shape days
                let earlyReads, _ = costs[early - 1]
                let lateReads, lateLists = costs[days - 1]

                Expect.isGreaterThan earlyReads 0 $"the observation reads the run, through {composed}"

                Expect.equal
                    lateReads
                    earlyReads
                    (sprintf
                        "reads observing day %d: %d; day %d, %d runs later: %d, through %s"
                        early
                        earlyReads
                        days
                        ((days - early) * 11)
                        lateReads
                        composed)

                Expect.equal lateLists 0 $"and the ledger is not listed, through {composed}"
        }

        test "a writer without the narrower read is observed through its runs, as before" {
            let costs = observationCosts hiding 12
            let early, _ = costs[2]
            let late, lateLists = costs[11]

            Expect.isGreaterThan late early "its observation still reads the ledger"
            Expect.isGreaterThan lateLists 0 "listing it"

            let _, f = observedWorld ()
            let runId = commitDay f.Writer f (Some 1) 1m
            let observed, ledger = observedAndLedger (hiding f.Writer) f runId

            Expect.isSome observed "the run is observed"
            Expect.equal observed ledger "as its runs say"
        }

        test "the kept standing answers what the ledger does, run by run, through re-deliveries and restatements" {
            let _, f = observedWorld ()

            let runs = [
                commitDay f.Writer f (Some 1) 10m
                commitDay f.Writer f (Some 2) 20m
                commitDay f.Writer f (Some 2) 20m // a re-delivery of the newest day
                commitDay f.Writer f (Some 1) 11m // a restatement of an earlier day
                commitDay f.Writer f (Some 3) 30m
                commitDay f.Writer f None 30m // a whole-table run states no period
                commitDay f.Writer f (Some 3) 31m // a correction of the newest day
                commitDay f.Writer f (Some 2) 21m
            ]

            for runId in runs do
                let observed, ledger = observedAndLedger f.Writer f runId
                Expect.isSome observed $"run {runId} is observed"
                Expect.equal observed ledger $"run {runId} stands where the ledger says"

            Expect.hasLength
                (ok "runs" (f.Writer.Runs(TestScope.resolved f.ScopeA, watched.Id)))
                runs.Length
                "and the ledger holds the runs and nothing the writer keeps beside them"

            let observed, _ = observedAndLedger f.Writer f "no-such-run"
            Expect.isNone observed "a run the table does not hold is not observed"
        }

        test "a re-delivery of the newest day stands on the period the run it re-delivers stated" {
            let _, f = observedWorld ()
            let first = commitDay f.Writer f (Some 1) 10m
            let newest = commitDay f.Writer f (Some 2) 20m
            let again = commitDay f.Writer f (Some 2) 20m

            let standingOf runId =
                (fst (observedAndLedger f.Writer f runId)).Value.Standing

            let day2 = dayOf 2

            Expect.equal
                (standingOf again)
                (Some(Instant.toDateTime day2.To, Instant.toDateTime day2.From))
                "the re-delivery stands on the newest day, which the run before it stated"

            Expect.equal (standingOf newest) (standingOf again) "and so does the run it re-delivers"
            Expect.equal (standingOf first) (standingOf again) "as every earlier run does"
        }

        test "a scope with no kept record is indexed by its first observation, once" {
            let counting, f = observedWorld ()

            let runs = [
                commitDay f.Writer f (Some 1) 10m
                commitDay f.Writer f (Some 2) 20m
                commitDay f.Writer f (Some 2) 21m
            ]

            publish f tableB.Id 5
            let storage = counting :> IBlobStorage

            // The scope as an earlier release left it: run records, nothing kept.
            let kept = storage.List(f.ScopeA, root + "standing") |> Async.RunSynchronously
            Expect.isNonEmpty kept "the writer keeps the standing under the root"

            for blob in kept do
                match storage.Delete(f.ScopeA, blob) |> Async.RunSynchronously with
                | Ok() -> ()
                | Error e -> failtestf "delete %s: %s" blob e

            /// The observation of `runId`, the listings it made, and what the
            /// table's runs say it is.
            let observe runId =
                counting.Reset()

                let observed =
                    ok
                        "observe"
                        (FactTableRunObservation.observe f.Writer (TestScope.resolved f.ScopeA) watched.Id runId)

                let lists = counting.Lists
                observed, lists, snd (observedAndLedger f.Writer f runId)

            let first, firstLists, firstLedger = observe runs[2]
            Expect.equal first firstLedger "the first observation answers from the ledger"
            Expect.equal firstLists 1 "reading it once"

            for runId in runs do
                let observed, lists, ledger = observe runId
                Expect.equal lists 0 $"run {runId} is then observed without the ledger"
                Expect.equal observed ledger $"and stands where the ledger says"
        }

        test "a kept record a commit could not write is made good by indexing the scope again" {
            let backing = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let refusing = ref false

            let storage =
                { new IBlobStorage with
                    member _.CanComposeFrom = backing.CanComposeFrom

                    member _.ComposeFrom(container, blobName, parts) =
                        backing.ComposeFrom(container, blobName, parts)

                    member _.Upload(container, blobName, content) =
                        if
                            refusing.Value
                            && blobName.StartsWith(root + "standing/", StringComparison.Ordinal)
                        then
                            async { return Error "refused by the test" }
                        else
                            backing.Upload(container, blobName, content)

                    member _.Download(container, blobName) = backing.Download(container, blobName)
                    member _.Delete(container, blobName) = backing.Delete(container, blobName)
                    member _.List(container, listPrefix) = backing.List(container, listPrefix)
                    member _.Exists(container, blobName) = backing.Exists(container, blobName)

                    member _.GetMetadata(container, blobName) =
                        backing.GetMetadata(container, blobName)

                    member _.DownloadRange(container, blobName, offset, length) =
                        backing.DownloadRange(container, blobName, offset, length)

                    member _.Erase(container, erasePrefix, policy, dryRun) =
                        backing.Erase(container, erasePrefix, policy, dryRun)
                }

            let f = writerOn storage (fun () -> t0) [ watched; tableB ] registry
            let first = commitDay f.Writer f (Some 1) 10m
            let indexed, _ = observedAndLedger f.Writer f first
            Expect.isSome indexed "the first observation indexes the scope"

            refusing.Value <- true
            let second = commitDay f.Writer f (Some 2) 20m
            refusing.Value <- false

            for runId in [ first; second ] do
                let observed, ledger = observedAndLedger f.Writer f runId
                Expect.equal observed ledger $"run {runId} stands where the ledger says, the missed period included"
        }

        test
            "a page of a table's runs, its run days and its standing at a day cost the same reads after ten runs as after fifty, beside a longer ledger (forge#1559)" {
            let w = browseWorld ()
            commitDays w logTable.Id 1 10
            commitDays w tableB.Id 1 30
            // The scope's run keys are indexed by its first run read, once.
            browseCosts w |> ignore
            let short = browseCosts w

            commitDays w logTable.Id 11 50
            commitDays w tableB.Id 31 90
            let long = browseCosts w

            for (read, shortReads, shortLists), (_, longReads, longLists) in List.zip short long do
                Expect.isGreaterThan shortReads 0 $"the {read} reads the table's runs"

                Expect.equal
                    longReads
                    shortReads
                    $"the {read} reads as much after fifty runs as after ten, beside ninety of another table"

                Expect.equal longLists shortLists $"and lists as often ({read})"
        }

        test "a page of a table's runs, its run days and its standing at a day answer what its runs do (forge#1559)" {
            let w = browseWorld ()
            commitDays w logTable.Id 1 23
            commitDays w tableB.Id 1 5
            let scope = TestScope.resolved w.Fixture.ScopeA
            let opened = ok "open" (w.Fixture.Writer.OpenRun(scope, logTable.Id))

            ok "abandon" (w.Fixture.Writer.Abandon(scope, opened.RunId, "stopped"))
            |> ignore

            expectLedgerAnswers w
        }

        test
            "a scope written before the run keys is indexed by its first run read, once, and answers the same (forge#1559)" {
            let w = browseWorld ()
            commitDays w logTable.Id 1 12
            commitDays w tableB.Id 1 7
            let storage = w.Counting :> IBlobStorage

            // The scope as an earlier release left it: run records, no keys.
            let keys =
                storage.List(w.Fixture.ScopeA, root + "run-index") |> Async.RunSynchronously

            Expect.isNonEmpty keys "the writer keeps its run keys under the root"

            for blob in keys do
                match storage.Delete(w.Fixture.ScopeA, blob) |> Async.RunSynchronously with
                | Ok() -> ()
                | Error e -> failtestf "delete %s: %s" blob e

            let page () =
                w.Counting.Reset()

                let answer =
                    FactBrowseHandler.listRuns w.Deps (TestScope.resolved w.Fixture.ScopeA) (logTable.Id, 0, 5)
                    |> Async.RunSynchronously

                answer, w.Counting.Reads

            let first, firstReads = page ()
            let again, againReads = page ()

            Expect.equal again first "the next read answers the same"
            Expect.isLessThan againReads firstReads "through the keys the first read recorded"
            expectLedgerAnswers w
        }
    ]

// ─── A sliced commit costs its slice, not the table ──────────────────
//
// A run that declares a period slice replaces only the committed rows inside
// it, so what its commit reads and writes follows the slice: the rows inside
// it, plus the part of the period index its slice meets and the index's root,
// neither of which grows with the table's rows. Measured in bytes and blob
// operations under the writer's layout root, never in time. Bound to each
// writer over the storage it keeps its tables in, and the root it keeps them
// under.

/// The bytes a sliced commit may add to its cost for each period the table
/// already holds: at most that period's entry in the part of the period index
/// the slice meets, and its share of a root reference, read and written once
/// each. A commit that rewrote the table's rows would add every row of the
/// period instead.
[<Literal>]
let SliceCostBytesPerHeldPeriod = 1024L

/// An `IBlobStorage` decorator refusing every upload whose name starts with
/// `prefix` while it is armed.
type private RefusingStorage(inner: IBlobStorage, prefix: string) =
    let mutable armed = false

    member _.Arm() = armed <- true
    member _.Disarm() = armed <- false

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) =
            if armed && blobName.StartsWith(prefix, StringComparison.Ordinal) then
                async { return Error "refused by the test" }
            else
                inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// The periods a table holds when the head-cost law reads a one-day run's
/// cost: early, late, and the long run's size.
let private HeadCostPeriods = [ 10; 400; 1200 ]

/// How many times its cost at 10 held periods a one-day run's head may cost
/// at 1,200: the head holds the commit, never the periods, and only the
/// digits of its sequence grow.
[<Literal>]
let private HeadCostMultiple = 2L

/// How many times its cost at 10 held periods a one-day run's period index
/// may cost at 1,200: one fixed-range part, at most a range of entries where
/// the early part held ten, and the index root, one entry a range.
[<Literal>]
let private IndexCostMultiple = 8L

/// The slice-cost pack: `writerOn` builds the writer over a given storage, and
/// `root` is the layout root it keeps its tables under.
let sliceCostTests (name: string) (root: string) (writerOn: IBlobStorage -> FactTableWriterFactory) =
    let subjects = 40

    let dayOf (n: int) : TemporalExtent =
        let from = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float n)
        KernelFixtures.period from (from.AddDays 1.0) (Some(from.ToString "yyyy-MM-dd"))

    let rowsOf (n: int) (revenue: int -> decimal) = [
        for s in 1..subjects ->
            {
                row "acme" (sprintf "sku-%03d" s) (revenue s) "core" with
                    Period = dayOf n
            }
    ]

    let world (history: FactTableHistoryMode) =
        let counting = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root)

        let table = dailyTable "sku-daily" history
        counting, table, writerOn counting (fun () -> t0) [ table ] registry

    /// Commit day `n` as a one-day slice, and the traffic it cost.
    let commitDay (counting: CountingStorage) (f: FactTableWriterFixture) (tableId: string) (n: int) =
        let scope = TestScope.resolved f.ScopeA

        let run =
            ok
                "open"
                (f.Writer.OpenRun(
                    scope,
                    tableId,
                    options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (dayOf n))
                ))

        ok "write" (f.Writer.WriteRows(scope, run.RunId, rowsOf n (fun s -> decimal (s + n))))
        |> ignore

        counting.Reset()
        let commit = ok "commit" (f.Writer.Commit(scope, run.RunId))
        commit, counting.Traffic

    testList $"IFactTableWriter a sliced commit costs its slice — {name}" [
        for binding, storageOf in conditionalBindings do
            test $"a commit in the normal flow costs at most four storage requests more than before ({binding})" {
                let storage, cleanup = storageOf ()

                try
                    let conditional = ConditionalCountingStorage(storage, root)
                    let counting = conditional :> CountingStorage
                    let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
                    let f = writerOn (conditional :> IBlobStorage) (fun () -> t0) [ table ] registry

                    for n in 1..3 do
                        commitDay counting f table.Id n |> ignore

                    let _, (_, _, requests) = commitDay counting f table.Id 4
                    // What one commit of the fourth day cost at the release
                    // before a commit was settled by whichever call meets it,
                    // on this store, and what it may add. The default writer
                    // adds four: the record of the run the head names, the
                    // intent read and written, and the fence; the delegated
                    // writer had them, and adds nothing.
                    let before, added =
                        match name with
                        | "DefaultFactTableWriter" -> 24, 4
                        | "DelegateTableWriter" -> 29, 0
                        | other -> failtestf "no figure for %s" other

                    Expect.isLessThanOrEqual
                        requests
                        (before + added)
                        $"{name} {binding}: {requests} requests, {before} before"
                finally
                    cleanup ()
            }

        for history in [ FactTableHistoryMode.Replace; FactTableHistoryMode.AppendByRun ] do
            test $"the sixtieth consecutive daily slice costs what the fifth did, beside its held periods ({history})" {
                let counting, table, f = world history
                let days = 60
                let early = 5

                let costs = [ for n in 1..days -> commitDay counting f table.Id n ]

                let _, (earlyRead, earlyWritten, earlyOps) = costs[early - 1]
                let lateCommit, (lateRead, lateWritten, lateOps) = costs[days - 1]
                let allowance = int64 (days - early) * SliceCostBytesPerHeldPeriod

                Expect.equal lateCommit.Change.New subjects "the late day's rows are new"
                Expect.equal lateCommit.Change.Removed 0 "and withdraw nothing from earlier days"

                Expect.isLessThanOrEqual
                    lateRead
                    (earlyRead + allowance)
                    (sprintf
                        "bytes read: day %d %d, day %d %d, allowance %d for the periods held between"
                        early
                        earlyRead
                        days
                        lateRead
                        allowance)

                Expect.isLessThanOrEqual
                    lateWritten
                    (earlyWritten + allowance)
                    (sprintf
                        "bytes written: day %d %d, day %d %d, allowance %d for the periods held between"
                        early
                        earlyWritten
                        days
                        lateWritten
                        allowance)

                Expect.equal lateOps earlyOps "and the same number of blob operations"
            }

        for history in [ FactTableHistoryMode.Replace; FactTableHistoryMode.AppendByRun ] do
            test
                $"a one-day run's head and period index cost the same at 1,200 held periods as at 10, within a stated multiple ({history})" {
                // The head is counted apart from the period index, each under
                // its own area, from the open of the run to its commit.
                let head = CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root + "head")
                let index = CountingStorage(head, root + "index")
                let table = dailyTable "sku-daily" history
                let f = writerOn index (fun () -> t0) [ table ] registry
                let scope = TestScope.resolved f.ScopeA

                let runDay (n: int) =
                    head.Reset()
                    index.Reset()

                    let run =
                        ok
                            "open"
                            (f.Writer.OpenRun(
                                scope,
                                table.Id,
                                options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (dayOf n))
                            ))

                    let rows = [
                        for s in 1..2 ->
                            {
                                row "acme" (sprintf "sku-%03d" s) (decimal (s + n)) "core" with
                                    Period = dayOf n
                            }
                    ]

                    ok "write" (f.Writer.WriteRows(scope, run.RunId, rows)) |> ignore
                    ok "commit" (f.Writer.Commit(scope, run.RunId)) |> ignore
                    head.Traffic, index.Traffic

                let measured =
                    [
                        for n in 1 .. HeadCostPeriods[HeadCostPeriods.Length - 1] do
                            let cost = runDay n

                            if List.contains n HeadCostPeriods then
                                n, cost
                    ]
                    |> Map.ofList

                for n in HeadCostPeriods do
                    let (headRead, headWritten, headOps), (indexRead, indexWritten, indexOps) =
                        measured[n]

                    printfn
                        "[HeadCost] %s %O at %d periods: head %d B read, %d B written, %d ops; index %d B read, %d B written, %d ops"
                        name
                        history
                        n
                        headRead
                        headWritten
                        headOps
                        indexRead
                        indexWritten
                        indexOps

                let first, last = HeadCostPeriods.Head, List.last HeadCostPeriods

                let (headRead0, headWritten0, headOps0), (indexRead0, indexWritten0, indexOps0) =
                    measured[first]

                let (headRead1, headWritten1, headOps1), (indexRead1, indexWritten1, indexOps1) =
                    measured[last]

                let within (what: string) (multiple: int64) (early: int64) (late: int64) =
                    Expect.isLessThanOrEqual
                        late
                        (multiple * early)
                        (sprintf "%s: %d at %d periods, %d at %d, within %dx" what early first late last multiple)

                within "head bytes read" HeadCostMultiple headRead0 headRead1
                within "head bytes written" HeadCostMultiple headWritten0 headWritten1
                within "period index bytes read" IndexCostMultiple indexRead0 indexRead1
                within "period index bytes written" IndexCostMultiple indexWritten0 indexWritten1
                Expect.equal (headOps1, indexOps1) (headOps0, indexOps0) "the same blob operations at each size"
            }

        test
            "a commit refused at its head swap leaves the table at its old state, every index blob it names kept, and commits on retry" {
            let refusing =
                RefusingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), root + "head")

            let storage = refusing :> IBlobStorage
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let f = writerOn storage (fun () -> t0) [ table ] registry
            let scope = TestScope.resolved f.ScopeA

            let index () =
                storage.List(f.ScopeA, root + "index/") |> Async.RunSynchronously |> List.sort

            let status () =
                (ok "status" (f.Writer.Status(scope, table.Id))).LastCommit

            let publish (n: int) (revenue: decimal) =
                let run =
                    ok
                        "open"
                        (f.Writer.OpenRun(
                            scope,
                            table.Id,
                            options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (dayOf n))
                        ))

                ok "write" (f.Writer.WriteRows(scope, run.RunId, rowsOf n (fun _ -> revenue)))
                |> ignore

                run, f.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously

            for n in 1..3 do
                publish n 1m |> committed (sprintf "day %d" n) |> ignore

            let before, indexBefore = status (), index ()

            refusing.Arm()
            let run, refused = publish 2 7m
            refusing.Disarm()

            Expect.isError refused "the head swap was refused"
            Expect.equal (status ()) before "the table's commit is where it was"

            // A head write the store refused may still have been applied: the
            // delegate writer keeps what the commit wrote until the head proves
            // it can never land. On this store, which has no conditional writes,
            // nothing proves it, and the retry writes over it.
            let keptUntilProved = root = "_delegate-tables/"
            let added = index () |> List.except indexBefore
            Expect.containsAll (index ()) indexBefore "every index blob it names is kept"

            if keptUntilProved then
                Expect.isNonEmpty added "what the failed commit wrote is kept"

                for name in added do
                    Expect.stringContains
                        name
                        (sprintf "%020d" 4L)
                        "what the failed commit wrote is under its own sequence"
            else
                Expect.isEmpty added "and none the failed commit wrote"

            // A crash between the index and the swap leaves the failed
            // commit's root behind, named by nothing: the retry writes over it.
            ok
                "a crash's leftover"
                (FactTableBlobIo.put
                    storage
                    f.ScopeA
                    (sprintf "%sindex/%s/%020d.json" root table.Id 4L)
                    "left by a crash")

            Expect.equal (status ()) before "the table reads past a root its head does not name"

            let retried = ok "retry" (f.Writer.Commit(scope, run.RunId))
            Expect.equal retried.Watermark.Sequence 4L "the run commits on retry, over the index it read"
            Expect.equal retried.Change.Unchanged 0 "and replaces day two's rows"
            Expect.equal retried.Change.Removed 0 "subject for subject"

            let next = publish 4 1m |> committed "day 4"
            Expect.equal next.Watermark.Sequence 5L "and the table commits on after it"
        }
    ]

// ─── The default writer's period layout ──────────────────────────────
//
// What the slice-cost pack cannot see from outside: a table an earlier
// release committed as one whole-table snapshot is read as it is and carried
// into periods by its next commit; a whole-table run over a sliced table
// replaces it whole; a split is refused from the head; a failed commit leaves
// the head where it was; and the head a release before this one reads is
// still the public head.

/// The default writer's head as the release before the period index stored
/// it: every period in the head.
type private EarlierStoredHead = {
    Sequence: int64
    RunId: string
    Commit: FactTableCommit
    Periods: FactTablePeriodEntry list option
}

/// An `IBlobStorage` decorator logging every read, write and existence probe
/// by name, in order, and failing each download whose name starts with
/// `prefix` while it is armed, over a blob that is still there.
type private ReadLog(inner: IBlobStorage, prefix: string) =
    let gate = obj ()
    let entries = ResizeArray<string * string>()
    let mutable armed = false

    let note (kind: string) (name: string) =
        lock gate (fun () -> entries.Add((kind, name)))

    member _.Arm() = armed <- true
    member _.Disarm() = armed <- false
    member _.Entries = lock gate (fun () -> List.ofSeq entries)
    member _.Reset() = lock gate (fun () -> entries.Clear())

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) = async {
            note "write" blobName
            return! inner.Upload(container, blobName, content)
        }

        member _.Download(container, blobName) = async {
            if armed && blobName.StartsWith(prefix, StringComparison.Ordinal) then
                note "failed" blobName
                return Error "refused by the test"
            else
                let! result = inner.Download(container, blobName)
                note (if Result.isOk result then "read" else "missed") blobName
                return result
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)

        member _.Exists(container, blobName) = async {
            note "exists" blobName
            return! inner.Exists(container, blobName)
        }

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

/// An `IBlobStorage` decorator over which the first `misses` downloads of
/// `name` answer the store's own not-found error while the blob is there
/// afterwards: each takes the blob away, downloads, and puts it back, the shape
/// of a blob created between a download that missed it and the probe after.
/// Every download and existence probe of `name` is logged, in order.
type private CreatedBetween(inner: IBlobStorage, name: string, misses: int) =
    let gate = obj ()
    let calls = ResizeArray<string>()
    let mutable remaining = misses

    let note (kind: string) = lock gate (fun () -> calls.Add kind)

    member _.Calls = lock gate (fun () -> List.ofSeq calls)

    interface IBlobStorage with
        member _.CanComposeFrom = inner.CanComposeFrom

        member _.ComposeFrom(container, blobName, parts) =
            inner.ComposeFrom(container, blobName, parts)

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            if blobName <> name then
                return! inner.Download(container, blobName)
            else
                note "download"

                if remaining > 0 then
                    remaining <- remaining - 1

                    match! inner.Download(container, blobName) with
                    | Ok bytes ->
                        let! _ = inner.Delete(container, blobName)
                        let! missed = inner.Download(container, blobName)
                        let! _ = inner.Upload(container, blobName, bytes)
                        return missed
                    | Error e -> return Error e
                else
                    return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, listPrefix) = inner.List(container, listPrefix)

        member _.Exists(container, blobName) = async {
            if blobName = name then
                note "exists"

            return! inner.Exists(container, blobName)
        }

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, erasePrefix, policy, dryRun) =
            inner.Erase(container, erasePrefix, policy, dryRun)

let defaultWriterPeriodLayoutTests =
    let world (storage: IBlobStorage) (table: FactTableDefinition) =
        (defaultWorldOver storage (fun () -> t0) [ table ] registry bindAll).Fixture

    let publish (f: FactTableWriterFixture) (scope: string) (tableId: string) (slice: TemporalExtent option) rows =
        let options =
            slice
            |> Option.map (fun s -> FactTableRunOptions.none |> FactTableRunOptions.forSlice s)
            |> Option.defaultValue FactTableRunOptions.none

        let run =
            ok "open" (f.Writer.OpenRun(TestScope.resolved scope, tableId, options = options))

        ok "write" (f.Writer.WriteRows(TestScope.resolved scope, run.RunId, rows))
        |> ignore

        run, f.Writer.Commit(TestScope.resolved scope, run.RunId) |> Async.RunSynchronously

    let dayRows (n: int) = [ dayRow n "acme" "a1" (decimal n); dayRow n "zeta" "z1" (decimal (10 * n)) ]

    let daily (f: FactTableWriterFixture) (scope: string) (tableId: string) (n: int) =
        publish f scope tableId (Some(day n)) (dayRows n)
        |> committed (sprintf "day %d" n)

    testList "DefaultFactTableWriter — the committed rows are kept by period" [

        test
            "a table committed as one whole-table snapshot is read as it is, and its next sliced commit carries it into periods without re-stamping a fact" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let f = world storage table

            daily f f.ScopeA table.Id 1 |> ignore
            let second = daily f f.ScopeA table.Id 2
            toWholeTable storage f.ScopeA table.Id

            // Read as it is: the commit the head of the earlier release
            // carries.
            let status = ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))
            let carried = (storedHead storage f.ScopeA table.Id).Commit
            Expect.equal carried.Watermark second.Watermark "the head names the second commit"
            Expect.equal status.LastCommit (Some carried) "the head reads as the commit it carries"
            let before = oneAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 1)

            // Extended by a sliced commit.
            let third = daily f f.ScopeA table.Id 3
            Expect.equal third.Watermark.Sequence 3L "the next sequence"
            Expect.equal third.Change.New 2 "the day's rows are new"
            Expect.equal third.Change.Removed 0 "and nothing carried is withdrawn"

            Expect.equal
                (periodsOf storage f.ScopeA table.Id |> List.map (fun p -> p.From, p.Rows))
                [ for n in 1..3 -> Instant.toDateTime (day n).From, 2 ]
                "the table is kept by period now"

            Expect.isFalse (exists storage f.ScopeA (snapshotName table.Id 2L)) "the carried snapshot is gone"

            // Read again: the carried day is the same fact, not a new stamp.
            let after = oneAt f.Facts f.ScopeA "revenue" [ "zeta"; "z1" ] (day 1)
            Expect.equal after.FactId before.FactId "the carried row's fact was not re-stamped"

            Expect.equal
                (oneAt f.Facts f.ScopeA "revenue" [ "acme"; "a1" ] (day 3)).Value
                (KernelFixtures.scalar 3m)
                "and the new day reads"

            // The same rows committed under the period layout throughout digest the same.
            for n in 1..3 do
                daily f f.ScopeB table.Id n |> ignore

            let twin =
                (ok "status" (f.Writer.Status(TestScope.resolved f.ScopeB, table.Id))).LastCommit

            Expect.equal
                (twin |> Option.map _.Watermark.ContentDigest)
                (Some third.Watermark.ContentDigest)
                "the carried table digests as the table it is"

            // A further re-slice of a carried day changes only that day.
            let redelivered =
                publish f f.ScopeA table.Id (Some(day 1)) [ dayRow 1 "acme" "a1" 1m ]
                |> committed "day 1 again"

            Expect.equal
                (redelivered.Change.Unchanged, redelivered.Change.Removed, redelivered.Change.New)
                (1, 1, 0)
                "counted over the carried day only"
        }

        test "a whole-table run over a sliced table replaces it whole, and keeps no chunk the head no longer names" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let f = world storage table

            for n in 1..3 do
                daily f f.ScopeA table.Id n |> ignore

            let whole = publish f f.ScopeA table.Id None (dayRows 2) |> committed "whole"

            Expect.equal
                (whole.Change.New, whole.Change.Unchanged, whole.Change.Removed)
                (0, 2, 4)
                "days one and three withdrawn, day two unchanged"

            match (oneAt f.Facts f.ScopeA "revenue" [ "acme"; "a1" ] (day 1)).Value with
            | Absent reason -> Expect.stringContains reason "removed by fact-table run" "withdrawn by the run"
            | other -> failtestf "expected day one withdrawn, got %A" other

            let periods = periodsOf storage f.ScopeA table.Id

            Expect.equal
                (periods |> List.map _.From)
                [ Instant.toDateTime (day 2).From ]
                "the index keeps day two alone"

            Expect.equal
                (listed storage f.ScopeA (periodsPrefix table.Id))
                (periods
                 |> List.map (fun p -> $"{periodsPrefix table.Id}{p.Chunk}.json")
                 |> List.distinct)
                "and the chunks it names are the only ones kept"
        }

        test "a split is refused from the head, reading no committed row" {
            let table =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let counting =
                CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), "_fact-tables/periods/")

            let f = world (counting :> IBlobStorage) table

            runOf f.Writer f.ScopeA table.Id [ [ row "acme" "a1" 10m "core" ] ]
            |> committed "a monthly row"
            |> ignore

            let run =
                ok
                    "open"
                    (f.Writer.OpenRun(
                        TestScope.resolved f.ScopeA,
                        table.Id,
                        options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 3))
                    ))

            ok "write" (f.Writer.WriteRows(TestScope.resolved f.ScopeA, run.RunId, [ dayRow 3 "acme" "a1" 1m ]))
            |> ignore

            counting.Reset()

            match refused "commit" (f.Writer.Commit(TestScope.resolved f.ScopeA, run.RunId)) with
            | FactTableRunOptionsRefused(_, reason) -> Expect.stringContains reason "splits 1 committed row" "says why"
            | e -> failtestf "expected FactTableRunOptionsRefused, got %s" (FactTableWriteError.describe e)

            let read, _, operations = counting.Traffic
            Expect.equal read 0L "no committed row was read"
            Expect.equal operations 0 "nor a chunk so much as probed"
        }

        test "a failed commit leaves the head where it was and keeps none of its chunks; the run commits on retry" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace

            let refusing =
                RefusingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), "_fact-tables/head/")

            let storage = refusing :> IBlobStorage
            let f = world storage table

            daily f f.ScopeA table.Id 1 |> ignore

            let headBefore =
                storage.Download(f.ScopeA, headName table.Id) |> Async.RunSynchronously

            let chunksBefore = listed storage f.ScopeA (periodsPrefix table.Id)

            refusing.Arm()
            let run, result = publish f f.ScopeA table.Id (Some(day 2)) (dayRows 2)
            refusing.Disarm()

            Expect.isError result "the commit failed"

            Expect.equal
                (storage.Download(f.ScopeA, headName table.Id) |> Async.RunSynchronously)
                headBefore
                "the head is byte for byte where it was"

            Expect.equal
                (listed storage f.ScopeA (periodsPrefix table.Id))
                chunksBefore
                "and no chunk of the failed commit is kept"

            let retried = ok "retry" (f.Writer.Commit(TestScope.resolved f.ScopeA, run.RunId))
            Expect.equal retried.Watermark.Sequence 2L "the run commits on retry"
        }

        test "a whole-table run packs its periods into chunks, and a later slice reads only its own" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace

            let counting =
                CountingStorage(InMemoryBlobStorage.InMemoryBlobStorage(), "_fact-tables/periods/")

            let f = world (counting :> IBlobStorage) table
            let perDay = FactTablePeriodLayout.ChunkRows / 2 + 1

            let rowsOf (n: int) = [ for s in 1..perDay -> dayRow n "acme" (sprintf "s%04d" s) (decimal s) ]

            publish f f.ScopeA table.Id None (List.collect rowsOf [ 1..3 ])
            |> committed "whole"
            |> ignore

            let periods = periodsOf (counting :> IBlobStorage) f.ScopeA table.Id
            Expect.hasLength (periods |> List.map _.Chunk |> List.distinct) 3 "no chunk holds two days past the cap"

            counting.Reset()

            publish f f.ScopeA table.Id (Some(day 2)) (rowsOf 2)
            |> committed "day 2 again"
            |> ignore

            let _, _, operations = counting.Traffic

            Expect.equal
                operations
                3
                "day two's chunk read in one round trip, its replacement written, the replaced one deleted"
        }

        test "the head a release before the period layout reads is the public head, and names no snapshot it could find" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let f = world storage table
            let commit = daily f f.ScopeA table.Id 1

            match
                FactTableBlobIo.tryGet<FactTableHead> storage f.ScopeA (headName table.Id)
                |> Async.RunSynchronously
            with
            | Ok(Some head) ->
                Expect.equal head.Sequence commit.Watermark.Sequence "the earlier release reads the sequence"
                // The head carries the commit without its receipt, which the
                // run's record keeps.
                Expect.equal
                    head.Commit
                    {
                        commit with
                            FactsWritten = 0
                            BatchDigest = ""
                    }
                    "and the commit, so its standing reads answer"
            | other -> failtestf "the public head did not read: %A" other

            Expect.isFalse
                (exists storage f.ScopeA (snapshotName table.Id commit.Watermark.Sequence))
                "its commit finds no snapshot, and is refused naming it"
        }

        test
            "a run a release before the kept options opened is committed with the options it honoured, so its observers read them (forge#1559)" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.AppendByRun
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let f = world storage table
            let scope = TestScope.resolved f.ScopeA

            let options =
                FactTableRunOptions.none
                |> FactTableRunOptions.forSlice (day 3)
                |> FactTableRunOptions.withInputs [ inputHash 'a' ]

            let run = ok "open" (f.Writer.OpenRun(scope, table.Id, options = options))

            // The run as that release left it: a record with no options, and
            // the options staged beside its rows.
            ok
                "an earlier release's record"
                (FactTableBlobIo.put storage f.ScopeA (sprintf "_fact-tables/runs/%s.json" run.RunId) {
                    run with
                        RecordVersion = 0
                        Options = RunOptions.empty
                })

            ok
                "its staged options"
                (FactTableBlobIo.put storage f.ScopeA (sprintf "_fact-tables/rows/%s/options.json" run.RunId) options)

            ok "write" (f.Writer.WriteRows(scope, run.RunId, [ dayRow 3 "acme" "a1" 3m ]))
            |> ignore

            ok "commit" (f.Writer.Commit(scope, run.RunId)) |> ignore

            let observed =
                match ok "observe" (FactTableRunObservation.observe f.Writer scope table.Id run.RunId) with
                | Some observed -> observed.Record
                | None -> failtest "the committed run is not observed"

            Expect.equal
                (FactTableRunOptions.ofRun observed.Options)
                options
                "the trigger reads the slice and inputs the commit honoured"

            Expect.equal observed.RecordVersion FactTableRunRecord.CurrentVersion "on a record that keeps them"
        }

        test "a blob that is there is read in one round trip, and a probe only ever follows a download that failed" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let log = ReadLog(InMemoryBlobStorage.InMemoryBlobStorage(), "_fact-tables/")
            let f = world (log :> IBlobStorage) table

            daily f f.ScopeA table.Id 1 |> ignore
            log.Reset()
            daily f f.ScopeA table.Id 2 |> ignore

            let entries = log.Entries

            let before (i: int) (name: string) =
                entries |> List.take i |> List.filter (fun (_, n) -> n = name) |> List.tryLast

            Expect.isTrue (entries |> List.exists (fun (kind, _) -> kind = "read")) "the commit read its blobs"

            for i, (kind, name) in List.indexed entries do
                match kind, before i name with
                | "read", Some("exists", _) -> failtestf "'%s' was probed for existence before it was downloaded" name
                | "exists", Some("missed", _) -> ()
                | "exists", _ -> failtestf "'%s' was probed without a download that failed" name
                | _ -> ()
        }

        test
            "a blob created between a download that missed it and the probe is read, and a second miss is a failure, never absent" {
            let scope = "scope-a"
            let name = "_fact-tables/runs/created-between.json"
            let bytes = Text.Encoding.UTF8.GetBytes "{}"

            let over (misses: int) =
                let inner = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage

                match inner.Upload(scope, name, bytes) |> Async.RunSynchronously with
                | Ok _ -> ()
                | Error e -> failtestf "seed: %s" e

                let storage = CreatedBetween(inner, name, misses)

                let read =
                    FactTableBlobIo.tryDownload (storage :> IBlobStorage) scope name
                    |> Async.RunSynchronously

                read, storage.Calls

            let read, calls = over 1

            match read with
            | Ok(Some got) -> Expect.equal got bytes "the blob created in between is read"
            | Ok None -> failtest "a blob that is there was read as absent"
            | Error e -> failtestf "a blob that is there failed the read: %s" (FactTableWriteError.describe e)

            Expect.equal calls [ "download"; "exists"; "download" ] "in three calls: download, probe, download"

            let read, calls = over 2

            match read with
            | Error(FactTableStorageFailure _) -> ()
            | other -> failtestf "a second miss over a blob that is there must fail the read, got %A" other

            Expect.equal calls [ "download"; "exists"; "download" ] "and it downloads once more, no further"
        }

        test "a head that cannot be read fails the run: it is never read as a table with no head" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let log = ReadLog(InMemoryBlobStorage.InMemoryBlobStorage(), "_fact-tables/head/")
            let storage = log :> IBlobStorage
            let f = world storage table
            let scope = TestScope.resolved f.ScopeA

            daily f f.ScopeA table.Id 1 |> ignore

            let headBefore =
                storage.Download(f.ScopeA, headName table.Id) |> Async.RunSynchronously

            log.Arm()
            let refusedOpen = f.Writer.OpenRun(scope, table.Id) |> Async.RunSynchronously
            log.Disarm()

            Expect.isError refusedOpen "an open that cannot read the head is refused, not based on sequence 0"

            let run = ok "open" (f.Writer.OpenRun(scope, table.Id))
            ok "write" (f.Writer.WriteRows(scope, run.RunId, dayRows 2)) |> ignore

            log.Arm()
            let refusedCommit = f.Writer.Commit(scope, run.RunId) |> Async.RunSynchronously
            log.Disarm()

            Expect.isError refusedCommit "a commit that cannot read the head is refused"

            Expect.equal
                (storage.Download(f.ScopeA, headName table.Id) |> Async.RunSynchronously)
                headBefore
                "and the head is byte for byte where it was"

            let retried = ok "retry" (f.Writer.Commit(scope, run.RunId))
            Expect.equal retried.Watermark.Sequence 2L "the run commits on retry, over the head it read"
        }

        test
            "a table the release before the period index wrote, every period in its head, is read as it is, and its first commit leaves it indexed" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let f = world storage table
            let scope = TestScope.resolved f.ScopeA

            // Days 1 and 2, two rows each, as that release left them: its
            // head and its two chunks, byte for byte.
            let stored (name: string) (text: string) =
                match
                    storage.Upload(f.ScopeA, name, Text.Encoding.UTF8.GetBytes text)
                    |> Async.RunSynchronously
                with
                | Ok _ -> ()
                | Error e -> failtestf "the fixture's %s: %s" name e

            stored
                (headName table.Id)
                """{"Sequence":"+2","RunId":"7b102f3fcce24460a1019c2f856a5b7b","Commit":{"Watermark":{"TableId":"sku-daily","Sequence":"+2","CommittedAt":"2026-09-01T00:00:00.0000000Z","ContentDigest":"6163d9397f9ab3ed50800806b2c61674dba04d7289f01e1e5820c6950b692dd7"},"RowCount":2,"FactsWritten":4,"Change":{"New":2,"Changed":0,"Unchanged":0,"Removed":0,"LargestMovers":[]},"BatchDigest":"bfb23a733a885d0789220c56602c7319c5de895dec50c59784578d211c13bd0b"},"Periods":[{"From":"2026-09-01T00:00:00.0000000Z","To":"2026-09-02T00:00:00.0000000Z","Rows":2,"Digest":"9afcc7f8f2eeb6f1340198dbff53644c7ee0b57fc044a6c4898747cc66dd488a","Chunk":"1-0"},{"From":"2026-09-02T00:00:00.0000000Z","To":"2026-09-03T00:00:00.0000000Z","Rows":2,"Digest":"f594731ef2ff0b1abd54571463632982b828b037909eafa9e80d705466c6de48","Chunk":"2-0"}]}"""

            stored
                $"{periodsPrefix table.Id}1-0.json"
                """[{"Subject":["acme","a1"],"From":"2026-09-01T00:00:00.0000000Z","To":"2026-09-02T00:00:00.0000000Z","Label":"2026-09-01","Cells":[{"Metric":"revenue","ValueHash":"4cec29af4ce83000c878e9a6c983a518051e290fe89cd0cc8082794e7fe22201","ScalarValue":1},{"Metric":"segment","ValueHash":"9024fe37ba118593a818e2ca709e7995c9efe573d3251fc0f008202a2e005b89","ScalarValue":null}]},{"Subject":["zeta","z1"],"From":"2026-09-01T00:00:00.0000000Z","To":"2026-09-02T00:00:00.0000000Z","Label":"2026-09-01","Cells":[{"Metric":"revenue","ValueHash":"38cea2fff7f90e84505f650d0a98df323a3ad7c71c425d6ba70cf597499c8976","ScalarValue":10},{"Metric":"segment","ValueHash":"9024fe37ba118593a818e2ca709e7995c9efe573d3251fc0f008202a2e005b89","ScalarValue":null}]}]"""

            stored
                $"{periodsPrefix table.Id}2-0.json"
                """[{"Subject":["acme","a1"],"From":"2026-09-02T00:00:00.0000000Z","To":"2026-09-03T00:00:00.0000000Z","Label":"2026-09-02","Cells":[{"Metric":"revenue","ValueHash":"0667061fe2a9951968a8b894ee493aefa9927d5e7f7586b68f1ac84d9a4ba106","ScalarValue":2},{"Metric":"segment","ValueHash":"9024fe37ba118593a818e2ca709e7995c9efe573d3251fc0f008202a2e005b89","ScalarValue":null}]},{"Subject":["zeta","z1"],"From":"2026-09-02T00:00:00.0000000Z","To":"2026-09-03T00:00:00.0000000Z","Label":"2026-09-02","Cells":[{"Metric":"revenue","ValueHash":"b4f857902438ba83676f34c762b95bb35e3b198555ff7b3e0f3d99497ebbe10c","ScalarValue":20},{"Metric":"segment","ValueHash":"9024fe37ba118593a818e2ca709e7995c9efe573d3251fc0f008202a2e005b89","ScalarValue":null}]}]"""

            // Read as it is.
            let status = ok "status" (f.Writer.Status(scope, table.Id))

            Expect.equal
                (status.LastCommit |> Option.map _.Watermark.Sequence)
                (Some 2L)
                "the head reads as the commit it names"

            // Its first commit carries every period into the index.
            let third = daily f f.ScopeA table.Id 3
            Expect.equal third.Watermark.Sequence 3L "the next sequence"

            Expect.equal
                (third.Change.New, third.Change.Removed)
                (2, 0)
                "the day's rows are new, and nothing is withdrawn"

            let head = storedHead storage f.ScopeA table.Id
            Expect.isNone head.Periods "the head holds no period now"

            Expect.equal
                (periodsOf storage f.ScopeA table.Id
                 |> List.map (fun p -> p.From, p.Rows, p.Chunk))
                [
                    Instant.toDateTime (day 1).From, 2, "1-0"
                    Instant.toDateTime (day 2).From, 2, "2-0"
                    Instant.toDateTime (day 3).From, 2, "3-0"
                ]
                "every period is in the index, the earlier ones in the chunks that release wrote"

            // The chunks that release wrote are read by the next slice.
            let redelivered =
                publish f f.ScopeA table.Id (Some(day 1)) [ dayRow 1 "acme" "a1" 1m ]
                |> committed "day 1 again"

            Expect.equal
                (redelivered.Change.Unchanged, redelivered.Change.Removed, redelivered.Change.New)
                (1, 1, 0)
                "counted over that release's rows of the day"

            Expect.isFalse
                (exists storage f.ScopeA $"{periodsPrefix table.Id}1-0.json")
                "and its replaced chunk is gone"

            // The same rows committed under the index throughout digest the same.
            for n in 1..3 do
                daily f f.ScopeB table.Id n |> ignore

            let twin =
                (ok "status" (f.Writer.Status(TestScope.resolved f.ScopeB, table.Id))).LastCommit

            Expect.equal
                (twin |> Option.map _.Watermark.ContentDigest)
                (Some third.Watermark.ContentDigest)
                "the carried table digests as the table it is"

            // That release reads a head this one writes as having no periods,
            // looks for its whole-table snapshot, and refuses for it missing.
            match
                FactTableBlobIo.tryGet<EarlierStoredHead> storage f.ScopeA (headName table.Id)
                |> Async.RunSynchronously
            with
            | Ok(Some earlier) ->
                Expect.isNone earlier.Periods "it finds no periods"

                Expect.isFalse
                    (exists storage f.ScopeA (snapshotName table.Id earlier.Sequence))
                    "and no snapshot: its commit is refused, never read as an empty table"
            | other -> failtestf "that release could not read the head at all: %A" other
        }

        test
            "a period changed, dropped or added in a part of the period index, or a part dropped from its root, fails the commit that reads it: never a smaller table" {
            let table = dailyTable "sku-daily" FactTableHistoryMode.Replace

            let rootOf (storage: IBlobStorage) (scope: string) =
                let name =
                    FactTableStoredHead.indexOf (storedHead storage scope table.Id)
                    |> Option.defaultValue ""

                match
                    FactTableBlobIo.tryGet<FactTableIndexRoot> storage scope name
                    |> Async.RunSynchronously
                with
                | Ok(Some root) -> name, root
                | other -> failtestf "the index root: %A" other

            let rewritePart (change: FactTablePeriodEntry list -> FactTablePeriodEntry list) storage scope =
                let _, root = rootOf storage scope
                let name = FactTablePeriodIndex.partOf (indexPrefix table.Id) root.Ranges.Head

                match
                    FactTableBlobIo.tryGet<FactTableIndexPart> storage scope name
                    |> Async.RunSynchronously
                with
                | Ok(Some part) ->
                    ok
                        "tamper"
                        (FactTableBlobIo.put storage scope name {
                            part with
                                Entries = change part.Entries
                        })
                | other -> failtestf "the part: %A" other

            let tampers: (string * (IBlobStorage -> string -> unit)) list = [
                "a period changed",
                rewritePart (
                    List.mapi (fun i e ->
                        if i = 0 then
                            {
                                e with
                                    Digest = String('0', e.Digest.Length)
                            }
                        else
                            e)
                )
                "a period's row count changed",
                rewritePart (List.mapi (fun i e -> if i = 0 then { e with Rows = e.Rows + 1 } else e))
                "a period dropped", rewritePart List.tail
                "a period added",
                rewritePart (fun entries ->
                    let last = List.last entries

                    entries
                    @ [
                        {
                            last with
                                From = last.To
                                To = last.To.AddDays 1.0
                        }
                    ])
                "a part dropped from its root",
                fun storage scope ->
                    let name, root = rootOf storage scope
                    ok "tamper" (FactTableBlobIo.put storage scope name { root with Ranges = [] })
            ]

            for what, tamper in tampers do
                let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
                let f = world storage table

                for n in 1..3 do
                    daily f f.ScopeA table.Id n |> ignore

                let status () =
                    (ok "status" (f.Writer.Status(TestScope.resolved f.ScopeA, table.Id))).LastCommit

                let before = status ()
                tamper storage f.ScopeA

                match publish f f.ScopeA table.Id (Some(day 2)) (dayRows 2) with
                | _, Error e -> Expect.stringContains (FactTableWriteError.describe e) "period index" what
                | _, Ok _ -> failtestf "%s: the commit read a tampered index" what

                Expect.equal (status ()) before (sprintf "%s: the table's commit is where it was" what)
        }
    ]

// ─── The compose-time preflight (FactTablePreflight) ─────────────────

let private salesModule (tables: FactTableDefinition list) =
    ServerModule.create "sales"
    |> ServerModule.declareMetrics [ metric "revenue"; metric "segment" ]
    |> ServerModule.declareSubjects [ products ]
    |> ServerModule.declareFactTables tables

let private codes (app: ServerApp) =
    FactTablePreflight.defects (ServerApp.factTableComposition app)
    |> List.map (fun d -> d.RuleCode, d.Severity)

let private factStoreApp () = {
    ServerApp.empty with
        Config = {
            ServerConfig.defaults with
                Stores = {
                    ServerConfig.defaults.Stores with
                        FactStore = FeatureMode.Enabled
                }
        }
}

let private validate (app: ServerApp) : ConfigValidation.ValidationResult =
    let validator =
        FactTablePreflight.FactTableDeclarationValidator(ServerApp.factTableComposition app)
        :> ConfigValidation.IConfigValidator

    validator.Validate() |> Async.RunSynchronously

let preflightTests =
    testList "Fact-table declarations — compose-time preflight (Phase 887)" [

        test "declareFactTables composes left to right and fans into the app with its module" {
            let a = skuTable "t-a" FactTableHistoryMode.Replace FactTableRequirement.Optional
            let b = skuTable "t-b" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let m =
                ServerModule.create "sales"
                |> ServerModule.declareFactTables [ a ]
                |> ServerModule.declareFactTables [ b ]

            Expect.equal (m.FactTables |> List.map _.Id) [ "t-a"; "t-b" ] "declaration order kept"

            let app = ServerApp.empty |> ServerApp.addModules [ m ]

            Expect.equal
                (app.RegisteredFactTables |> List.map (fun r -> r.Module, r.Definition.Id))
                [ "sales", "t-a"; "sales", "t-b" ]
                "each registration names its module"
        }

        test "a composition with no table declaration registers nothing and carries no table state" {
            let app = ServerApp.empty |> ServerApp.addModules [ ServerModule.create "plain" ]

            Expect.isEmpty app.RegisteredFactTables "no tables"
            Expect.isEmpty app.FactTableBindings "no bindings"
            Expect.isEmpty (ServerModule.create "plain").FactTables "a module declares none by default"

            let services = ServiceCollection() :> IServiceCollection
            let before = services.Count

            FactTablePreflight.serviceRegistration (ServerApp.factTableComposition app) services
            |> ignore

            Expect.equal services.Count before "no validator is registered"
        }

        test "a well-formed, bound composition has no defects and validates Ok" {
            let app =
                factStoreApp ()
                |> ServerApp.addModules [
                    salesModule [
                        skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required
                    ]
                ]
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        FactTableWriter = true
                }

            Expect.isEmpty (codes app) "no defects"
            Expect.equal (validate app) ConfigValidation.Ok "the validator passes"

            let services = ServiceCollection() :> IServiceCollection

            FactTablePreflight.serviceRegistration (ServerApp.factTableComposition app) services
            |> ignore

            Expect.equal services.Count 1 "the structural validator is registered for a declaring composition"
        }

        test "a Required table bound to no store refuses to start, naming the table" {
            let app =
                ServerApp.empty
                |> ServerApp.addModules [
                    salesModule [
                        skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required
                    ]
                ]

            Expect.equal (codes app) [ FactTablePreflight.UnboundRequiredRule, DefectError ] "the construction hole"

            match validate app with
            | ConfigValidation.Error message ->
                Expect.stringContains message "sku-sales" "names the table"
                Expect.stringContains message "sales" "names the declaring module"
            | other -> failtestf "expected Error, got %A" other

            // FactTableWriter without the fact store binds nothing, so the
            // hole stays — it is not papered over.
            let noStore =
                app
                |> (FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        FactTableWriter = true
                })

            Expect.equal (codes noStore) [ FactTablePreflight.UnboundRequiredRule, DefectError ] "still unbound"

            // An Optional table with no store is not a hole.
            let optional =
                ServerApp.empty
                |> ServerApp.addModules [
                    salesModule [
                        skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional
                    ]
                ]

            Expect.isEmpty (codes optional) "optional output may go unbound"
        }

        test "unregistered metrics, unknown levels, malformed and duplicate tables are errors naming them" {
            let good =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let badColumn = {
                good with
                    Id = "bad-column"
                    Columns = [ FactTableDefinition.column "margin" FactTableValueShape.Scalar ]
            }

            let badLevel = {
                good with
                    Id = "bad-level"
                    Level = "store"
            }

            let badHierarchy = {
                good with
                    Id = "bad-hierarchy"
                    Hierarchy = "geo"
            }

            let malformed = {
                good with
                    Id = "malformed"
                    ProducingOperation = ""
                    RefreshCadence = TimeSpan.Zero
                    Columns = [
                        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
                        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
                    ]
            }

            let other = ServerModule.create "finance" |> ServerModule.declareFactTables [ good ]

            let app =
                ServerApp.empty
                |> ServerApp.addModules [ salesModule [ good; badColumn; badLevel; badHierarchy; malformed ]; other ]

            let defects = FactTablePreflight.defects (ServerApp.factTableComposition app)

            let byCode code =
                defects |> List.filter (fun d -> d.RuleCode = code) |> List.map _.Message

            Expect.stringContains
                (byCode FactTablePreflight.UnregisteredMetricRule |> String.concat "\n")
                "'margin'"
                "metric"

            Expect.hasLength (byCode FactTablePreflight.UnknownSubjectLevelRule) 2 "the level and the hierarchy"

            Expect.stringContains
                (byCode FactTablePreflight.UnknownSubjectLevelRule |> String.concat "\n")
                "'brand', 'sku'"
                "the level refusal enumerates the hierarchy's levels"

            let malformedText =
                byCode FactTablePreflight.MalformedTableRule |> String.concat "\n"

            Expect.stringContains malformedText "producing operation is empty" "operation"
            Expect.stringContains malformedText "cadence is not positive" "cadence"
            Expect.stringContains malformedText "metric 'revenue' is declared in 2 columns" "duplicate column"

            match byCode FactTablePreflight.DuplicateTableRule with
            | [ message ] -> Expect.stringContains message "'finance', 'sales'" "both modules named"
            | other -> failtestf "expected one duplicate defect, got %A" other

            // The fixture's tables also share metrics at one level, which is the
            // (warning-only) two-homes rule; every OTHER defect is an error.
            Expect.isTrue
                (defects
                 |> List.filter (fun d -> d.RuleCode <> FactTablePreflight.MetricTwoHomesRule)
                 |> List.forall (fun d -> d.Severity = DefectError))
                "every one of these is an error"
        }

        test "a metric with two homes at one level is a warning naming both" {
            let first =
                skuTable "sku-a" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let second =
                skuTable "sku-b" FactTableHistoryMode.Replace FactTableRequirement.Optional

            let twoTables =
                ServerApp.empty |> ServerApp.addModules [ salesModule [ first; second ] ]

            match FactTablePreflight.defects (ServerApp.factTableComposition twoTables) with
            | defects when
                defects
                |> List.forall (fun d -> d.RuleCode = FactTablePreflight.MetricTwoHomesRule)
                ->
                let text = defects |> List.map _.Message |> String.concat "\n"
                Expect.stringContains text "sku-a" "first table"
                Expect.stringContains text "sku-b" "second table"
                Expect.isTrue (defects |> List.forall (fun d -> d.Severity = DefectWarning)) "a warning, not an error"
            | other -> failtestf "expected only two-homes warnings, got %A" other

            let recomputed =
                ServerModule.create "sales"
                |> ServerModule.declareMetrics [
                    {
                        (metric "revenue") with
                            RecomputePolicy = Some Eager
                    }
                    metric "segment"
                ]
                |> ServerModule.declareSubjects [ products ]
                |> ServerModule.declareFactTables [ first ]

            let app = ServerApp.empty |> ServerApp.addModules [ recomputed ]

            match FactTablePreflight.defects (ServerApp.factTableComposition app) with
            | [ d ] ->
                Expect.equal d.RuleCode FactTablePreflight.MetricTwoHomesRule "the two-homes rule"
                Expect.stringContains d.Message "sku-a" "names the table"
                Expect.stringContains d.Message "Eager" "names the fact-by-fact home"
            | other -> failtestf "expected one warning, got %A" other

            match validate app with
            | ConfigValidation.Warning _ -> ()
            | other -> failtestf "a warning does not block the start, got %A" other
        }

        test "the rule manifest names every code the preflight can emit, all structural" {
            let codes = FactTablePreflight.ruleManifest |> List.map _.Code

            Expect.equal
                (Set.ofList codes)
                (Set.ofList [
                    FactTablePreflight.DuplicateTableRule
                    FactTablePreflight.MalformedTableRule
                    FactTablePreflight.UnregisteredMetricRule
                    FactTablePreflight.UnknownSubjectLevelRule
                    FactTablePreflight.UnboundRequiredRule
                    FactTablePreflight.MetricTwoHomesRule
                    FactTablePreflight.UndeclaredBindingRule
                    FactTablePreflight.ModelTableUndeclaredRule
                    FactTablePreflight.MeasureMetricUndeclaredRule
                    FactTablePreflight.ModelTableUndescribedRule
                    FactTablePreflight.ModelMalformedRule
                ])
                "the published codes"

            Expect.isTrue
                (FactTablePreflight.classifiedRuleManifest
                 |> List.forall (fun r -> r.Class = StructuralRule))
                "every rule is structural"
        }

        test "an explicit binding wins over a bind-all, and the registry resolves it" {
            let t =
                skuTable "sku-sales" FactTableHistoryMode.Replace FactTableRequirement.Required

            let bindings = [ BindAllFactTables "fact-store"; BindFactTable("sku-sales", "warehouse") ]

            Expect.equal (FactTableBinding.destinationOf bindings "sku-sales") (Some "warehouse") "explicit wins"

            Expect.equal
                (FactTableBinding.destinationOf bindings "other")
                (Some "fact-store")
                "bind-all covers the rest"

            Expect.equal (FactTableBinding.destinationOf [] "sku-sales") None "unbound"

            let registration: FactTableRegistration = { Module = "sales"; Definition = t }
            let reg = FactTableRegistry.build [ registration ] bindings

            Expect.equal (reg.DestinationOf "sku-sales") (Some "warehouse") "registry resolves the binding"
            Expect.equal (reg.DestinationOf "ghost") None "an undeclared table has no destination"
            Expect.equal (reg.DeclaringModule "sku-sales") (Some "sales") "the declaring module"
        }
    ]