// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.FactStores.Tests.DelegateDailyHistoryPostgresTests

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
open ToolUp.Platform.Tests.InProcess.DelegateHistoryHarness

// A delegated daily history over the PostgreSQL fact store, and the measured
// weekly read, which wraps that store where a database is given.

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

/// The measured table's length: 156 ISO weeks, three years of days.
[<Literal>]
let private MeasuredWeeks = 156

let private measuredDay (i: int) : TemporalExtent =
    let from = measuredStart.AddDays(float i)
    period from (from.AddDays 1.0) (Some(from.ToString "yyyy-MM-dd"))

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

let tests =
    testSequenced
    <| testList "Phase 1542 — a delegated day-grain table over a year of daily deliveries" [
        liveRowReadTests
        weeklyMeasureTests
    ]