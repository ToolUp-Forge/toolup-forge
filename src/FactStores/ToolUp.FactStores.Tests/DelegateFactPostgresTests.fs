// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.FactStores.Tests.DelegateFactPostgresTests

open System
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Narrative
open ToolUp.Platform.Tests.InProcess.DelegateFactHarness

// Delegated tables over the PostgreSQL fact store: the migration task behind the
// delegated store, and the live arms, Pending without `TOOLUP_TEST_POSTGRES`.

// ─── 13. The migration task behind the delegated store ───────────────

/// A composition of the fact tier over the in-memory blob store, with
/// `knobs` applied after the fact tier, the delegated tables and the
/// migration task composed.
let private migrationComposition (knobs: ServerApp -> ServerApp) (delegated: bool) =
    let storage = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let app =
        enabledApp ()
        |> FactsCompose.withOptions FactsComposeOptions.defaults
        |> knobs
        |> (if delegated then
                FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        DelegateFacts = [ "sku-sales" ]
                }
            else
                id)
        |> ToolUp.FactStores.Postgres.FactStoreMigrationCompose.withFactsMigrateTask

    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IEventStore>(events) |> ignore
    services.AddSingleton<IMetricRegistry>(registry) |> ignore

    services.AddSingleton<IFactTableRegistry>(tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination)
    |> ignore

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the fact tier must be registered"

    services.BuildServiceProvider() :> IServiceProvider, storage, events

let private migrate (sp: IServiceProvider) (args: string list) =
    ToolUp.FactStores.Postgres.FactsMigrateTask.runComposed sp args
    |> Async.RunSynchronously

let private migrationTests =
    testList "facts-migrate behind the delegated store" [
        test "over the blob store only, --ids moves the blob store's ids and says no PostgreSQL store is composed" {
            let sp, _, _ = migrationComposition id true
            Expect.isTrue (sp.GetRequiredService<IFactStore>() :? DelegatedFactStore) "the store is decorated"
            let text, code = migrate sp [ "--scope"; newScope (); "--ids" ]
            Expect.equal code 0 text
            Expect.stringContains text "no Postgres fact store is composed" "it says so"
        }

        test "a PostgreSQL store composed and then replaced is named, and nothing runs as if it had looked" {
            let replacement =
                BlobFactStore.create (InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

            let sp, _, _ =
                migrationComposition
                    (ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore
                        "Host=unreachable.invalid;Database=none"
                        ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults
                     >> FactsCompose.withOptions {
                         FactsComposeOptions.defaults with
                             StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> replacement))
                     })
                    true

            for args in [ [ "--dry-run" ]; [ "--ids" ]; [ "--ids"; "--dry-run" ]; [] ] do
                let text, code = migrate sp ([ "--scope"; newScope () ] @ args)
                Expect.equal code 2 (sprintf "%A: %s" args text)

                Expect.stringContains
                    text
                    "does not serve facts from it"
                    (sprintf "%A names the composed store it could not reach" args)
        }
    ]

// ─── 14. Live: delegated tables over the PostgreSQL store ────────────

[<Literal>]
let private LiveTable = "toolup_facts_delegated"

let private liveOptions: ToolUp.FactStores.Postgres.PostgresFactStoreOptions = {
    ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults with
        Table = LiveTable
}

let private liveTests (conn: string) =
    let dataSource = Npgsql.NpgsqlDataSource.Create conn

    let rowsIn (scopeId: string) =
        use cmd =
            dataSource.CreateCommand(sprintf "SELECT count(*) FROM %s WHERE scope = @scope" LiveTable)

        cmd.Parameters.AddWithValue("scope", scopeId) |> ignore
        cmd.ExecuteScalar() :?> int64

    let composed (delegated: bool) =
        migrationComposition
            (ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore conn liveOptions)
            delegated

    let seed (storage: IBlobStorage) (events: IEventStore) (scopeId: string) =
        let source: IFactStore = BlobFactStore.create storage events

        match
            source.AssertBatch(
                TestScope.resolved scopeId,
                [ for i in 1..12 -> visitsDraft (sprintf "store-%02d" i) (decimal i) ]
            )
            |> Async.RunSynchronously
        with
        | Ok _ -> ()
        | Error e -> failtestf "seed: %s" (FactStoreError.describe e)

    // The report with its scope and its audit record's id taken out.
    let normalised (scopeId: string) (text: string) =
        Text.RegularExpressions.Regex.Replace(text.Replace(scopeId, "<scope>"), ", audit record [0-9a-fA-F-]+", "")

    // The class read of a host that delegates some of its tables:
    // `revenue` is the delegated table's; `units`, `orders` and `visits` are
    // held by PostgreSQL alone, and `visits` does not add up.
    let classWorld () =
        let additive =
            MetricRegistry.build [
                for id in [ "revenue"; "units"; "orders" ] do
                    {
                        MetricRegistration.Module = "sales"
                        Definition = metric id (Some(Additive(DecimalText.ofDecimal 0.01m)))
                    }
                for id in [ "segment"; "visits" ] do
                    {
                        MetricRegistration.Module = "sales"
                        Definition = metric id None
                    }
            ] [
                {
                    SubjectRegistration.Module = "sales"
                    Definition = products
                }
            ]

        let clock = tickingClock ()
        let storage = InMemoryBlobStorage() :> IBlobStorage
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let tables = tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination

        let inner =
            ToolUp.FactStores.Postgres.PostgresFactStore.createWithDataSource
                dataSource
                liveOptions
                events
                (Some additive)
                clock

        let delegates =
            match DelegateFacts.resolve tables (Some additive) [ "sku-sales" ] with
            | Ok ds -> ds
            | Error e -> failtestf "resolve: %s" e

        let delegated =
            DelegatedFactStore.create inner storage delegates (Some additive) clock

        let w = {
            Writer =
                DelegatedFactStore.writer
                    None
                    storage
                    events
                    tables
                    (Some additive)
                    delegates
                    (fun () -> Some(delegated :> IFactStore))
                    clock
            Store = delegated
            Inner = inner
            Delegated = Some delegated
            Events = events
            Storage = storage
            Scope = TestScope.resolved (newScope ())
        }

        let query = {
            FactQuery.all with
                SubjectBranch =
                    Some {
                        Hierarchy = "products"
                        PathPrefix = None
                        Level = Some 2
                    }
                Method = Some delegates.Head.Method
        }

        w, query

    let byBrand = {
        FactBucketGrouping.none with
            SubjectDepth = Some 1
    }

    let classesOf (store: obj) (w: World) query metrics grouping =
        match store with
        | :? IFactBucketClassRead as classes ->
            classes.QueryBucketClasses(w.Scope, query, metrics, grouping)
            |> Async.RunSynchronously
        | _ -> failtestf "%s offers no class read" (store.GetType().Name)

    let bucketsOf (w: World) query metrics grouping =
        w.Delegated.Value :> IFactBucketRowRead
        |> _.QueryBucketRows(w.Scope, query, metrics, grouping)
        |> Async.RunSynchronously

    // The class read's contract over the PostgreSQL store, and over the
    // delegated store above it, whose table's metric it declines.
    let classHarness (storeOf: World -> obj) (elsewhere: MetricRef list) () =
        let w, query = classWorld ()

        let additive, notAdditive =
            [ MetricRef "units"; MetricRef "orders" ], [ MetricRef "visits" ]

        commit w [ row "acme" "a1" 10m; row "acme" "a2" 5m ] |> ignore

        for metric in additive @ notAdditive do
            for i, (brand, sku) in List.indexed [ "acme", "a1"; "acme", "a2"; "zeta", "z1" ] do
                for d in 0..2 do
                    let from = t0.AddDays(float d)

                    assertedIn w.Store w.Scope {
                        visitsDraft "unused" 0m with
                            Subject = {
                                Hierarchy = "products"
                                Path = [ brand; sku ]
                            }
                            Metric = metric
                            Method = query.Method.Value
                            Period = period from (from.AddDays 1.0) None
                            Value =
                                (if i = 1 && d = 1 then
                                     Absent "not counted"
                                 else
                                     scalar (decimal (10 * i + d) + 0.25m))
                            Disclosure = if i = 0 then Internal else Surfaceable
                    }
                    |> ignore

        let store = storeOf w

        ({
            Rows = store :?> IFactSliceRowRead
            Buckets = store :?> IFactBucketRowRead
            Classes = store :?> IFactBucketClassRead
            Scope = w.Scope
            Query = query
            Additive = additive
            NotAdditive = notAdditive
            Elsewhere = elsewhere
            Grain = FactPeriodGrain.CalendarMonth
            SubjectDepth = 1
        }
        : ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.BucketClassHarness)

    // A world of the delegate writer over the PostgreSQL store, which answers a
    // check with an ancestry and not the whole index; and the default writer's
    // world its cells are held to, over a store that keeps one blob index.
    let overPostgres (table: FactTableDefinition) : World =
        let clock = tickingClock ()
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        let inner =
            ToolUp.FactStores.Postgres.PostgresFactStore.createWithDataSource
                dataSource
                liveOptions
                events
                (Some registry)
                clock
            :> IFactStore

        delegatedOf table inner (InMemoryBlobStorage() :> IBlobStorage) events clock (newScope ())

    let overBlobs (table: FactTableDefinition) : World =
        plainWorldOf (InMemoryBlobStorage() :> IBlobStorage) table

    testList "live over PostgreSQL" [
        ToolUp.Platform.Tests.Contracts.IHeldFactRowDisclosureGateContract.figureTests
            "FactDisclosureGate over DelegatedFactStore over PostgresFactStore"
            (figureHarness overBlobs)
            (figureHarness overPostgres)

        test "a quoted cell is judged over PostgreSQL as it is unquoted, and not for its own run's record" {
            for own, inputs, expected in
                [
                    FactTableDisclosure.Restricted "panel", [], FactDisclosable
                    FactTableDisclosure.Surfaceable, [ "sha256:" + String('b', 64) ], FactNotDisclosable "licensed"
                ] do
                let w = overPostgres (skuTableUnder own FactTableHistoryMode.AppendByRun)

                for input in inputs do
                    assertedIn w.Inner w.Scope {
                        visitsDraft "north" 1m with
                            Value = Series(HostKey input, None)
                            Disclosure = Restricted "licensed"
                    }
                    |> ignore

                commitUnder
                    {
                        FactTableRunOptions.none with
                            Inputs = inputs
                    }
                    w
                    [ row "acme" "a1" 10m; row "acme" "a2" 20m ]
                |> ignore

                let rows = revenueRows w

                let config =
                    DisclosureTaintConfig.ofLists [
                        for name, surfaces in [ "panel", [ FactBrowse ]; "licensed", [] ] do
                            {
                                PolicyRef = name
                                Mode = TaintPropagating
                                PermitSurfaces = surfaces
                                ContributorScope = None
                            }
                    ] []

                let judged () =
                    (FactDisclosureGate(w.Store, w.Events, taint = config) :> IHeldFactRowDisclosureGate)
                        .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                    |> Async.RunSynchronously
                    |> Map.values
                    |> List.ofSeq

                Expect.equal (held w "revenue") [] "nothing is quoted yet"
                Expect.allEqual (judged ()) expected "unquoted"
                point w "revenue" [ "acme"; "a1" ] |> ignore
                Expect.hasLength (held w "revenue") 1 "one cell is a stored fact"
                Expect.allEqual (judged ()) expected "one of them quoted"
        }

        test "a row off its lineage is not answered as current with delegated tables composed" {
            let clock = tickingClock ()
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let inner =
                ToolUp.FactStores.Postgres.PostgresFactStore.createWithDataSource
                    dataSource
                    liveOptions
                    events
                    (Some registry)
                    clock
                :> IFactStore

            let w =
                delegatedOver inner storage events clock FactTableHistoryMode.AppendByRun (newScope ())

            commit w [ row "acme" "a1" 10m ] |> ignore
            let damaged = assertedIn w.Store w.Scope (visitsDraft "south" 5m)

            use cmd =
                dataSource.CreateCommand(
                    sprintf "UPDATE %s SET lineage_hash = 'misfiled' WHERE scope = @scope AND fact_id = @id" LiveTable
                )

            cmd.Parameters.AddWithValue("scope", w.Scope.ScopeId) |> ignore
            cmd.Parameters.AddWithValue("id", damaged.FactId) |> ignore
            Expect.equal (cmd.ExecuteNonQuery()) 1 "the row is put off its lineage"

            Expect.equal (chainOf w.Inner w.Scope damaged.FactId) (Ok []) "the store alone chains it to nothing"
            Expect.equal (chainOf w.Store w.Scope damaged.FactId) (Ok []) "and so does the delegated store"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope damaged.FactId "5")
                (groundingOf w.Inner w.Events w.Scope damaged.FactId "5")
                "the verdict is the store's own"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope damaged.FactId "5")
                (Error [ UnresolvedReference damaged.FactId ])
                "a refusal"
        }

        test "the migration task reads, and moves, the PostgreSQL rows of a host that delegates tables" {
            let runOver (delegated: bool) =
                let sp, storage, events = composed delegated
                let scopeId = newScope ()
                seed storage events scopeId

                let dry, dryCode = migrate sp [ "--scope"; scopeId; "--dry-run" ]
                let rowsAfterDry = rowsIn scopeId
                let real, realCode = migrate sp [ "--scope"; scopeId ]
                let ids, idsCode = migrate sp [ "--scope"; scopeId; "--ids"; "--dry-run" ]

                (normalised scopeId dry, dryCode),
                rowsAfterDry,
                (normalised scopeId real, realCode),
                rowsIn scopeId,
                (normalised scopeId ids, idsCode)

            let (dry, dryCode), rowsAfterDry, (real, realCode), rows, (ids, idsCode) =
                runOver true

            Expect.equal dryCode 0 dry
            Expect.stringContains dry "would migrate" "the dry run reads the source and the table"
            Expect.equal rowsAfterDry 0L "and writes nothing"
            Expect.equal realCode 0 real
            Expect.stringContains real "verified" "the real run copies and verifies"
            Expect.equal rows 12L "every fact is a row"
            Expect.equal idsCode 0 ids
            Expect.stringContains ids "postgres" "the id migration reaches the table"
            Expect.isFalse (ids.Contains "no Postgres fact store is composed") "and does not say it is absent"

            Expect.equal
                (runOver true)
                (runOver false)
                "the same reports and rows as the same host without delegated tables"
        }

        test "the class read of a table no delegate holds is PostgreSQL's own, and sums what the rows sum" {
            let w, query = classWorld ()
            let units = [ MetricRef "units" ]
            commit w [ row "acme" "a1" 10m ] |> ignore

            for brand, sku, value, disclosure in
                [
                    "acme", "a1", 3m, Surfaceable
                    "acme", "a2", 4m, Internal
                    "zeta", "z1", 5m, Surfaceable
                ] do
                assertedIn w.Store w.Scope {
                    visitsDraft "unused" value with
                        Subject = {
                            Hierarchy = "products"
                            Path = [ brand; sku ]
                        }
                        Metric = units.Head
                        Method = query.Method.Value
                        Disclosure = disclosure
                }
                |> ignore

            for grouping in
                [
                    FactBucketGrouping.none
                    byBrand
                    {
                        byBrand with
                            Grain = FactPeriodGrain.CalendarMonth
                    }
                ] do
                let forwarded = classesOf w.Store w query units grouping

                Expect.equal
                    forwarded
                    (classesOf w.Inner w query units grouping)
                    (sprintf "%A: the PostgreSQL store's groups" grouping)

                match forwarded, bucketsOf w query units grouping with
                | Some [ group ], Some [ _, buckets ] ->
                    Expect.equal
                        (group.Buckets
                         |> List.map (fun b -> b.Subject, b.PeriodFrom, b.PeriodTo, b.Label, b.Sum, b.Heads))
                        (buckets
                         |> List.map (fun b ->
                             b.Subject, b.PeriodFrom, b.PeriodTo, b.Label, b.Sum, b.Contributors.Length))
                        (sprintf "%A: the row path's buckets" grouping)

                    Expect.equal
                        (group.Classes |> List.map (fun c -> c.Disclosure, c.Count))
                        (buckets
                         |> List.collect _.Contributors
                         |> List.countBy _.Disclosure
                         |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)))
                        (sprintf "%A: the classes of the heads the row path judges" grouping)
                | other -> failtestf "%A: both reads answer one metric: %A" grouping other

            Expect.equal
                (bucketsOf w query units byBrand
                 |> Option.map (List.collect (snd >> List.map _.Sum)))
                (Some [ Some 7m; Some 5m ])
                "three heads summed to two brands"
        }

        test "the class read of a delegated table is declined over PostgreSQL, and the rows answer from the table" {
            let w, query = classWorld ()
            let revenue, units = MetricRef "revenue", MetricRef "units"
            commit w [ row "acme" "a1" 10m; row "acme" "a2" 5m ] |> ignore
            Expect.equal (point w "revenue" [ "acme"; "a1" ]).Length 1 "one row is quoted into PostgreSQL"

            match classesOf w.Inner w query [ revenue ] byBrand with
            | Some [ group ] ->
                Expect.equal
                    (group.Buckets |> List.map _.Sum)
                    [ Some 10m ]
                    "PostgreSQL's own answer holds the quote alone"
            | other -> failtestf "the PostgreSQL store answers its class read: %A" other

            for metrics in [ [ revenue ]; [ revenue; units ]; [ units; revenue ] ] do
                Expect.isNone (classesOf w.Store w query metrics byBrand) (sprintf "%A is declined" metrics)

            Expect.equal
                (bucketsOf w query [ revenue ] byBrand
                 |> Option.map (List.collect (snd >> List.map (fun b -> b.Sum, b.Contributors.Length))))
                (Some [ Some 15m, 2 ])
                "the rows sum both of the table's"
        }

        ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.tests
            "PostgresFactStore"
            (classHarness (fun w -> box w.Inner) [])

        ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.tests
            "DelegatedFactStore over PostgresFactStore"
            (classHarness (fun w -> box w.Store) [ MetricRef "revenue" ])
    ]

let private liveDelegatedTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" -> testList "live over PostgreSQL" [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
    | conn -> liveTests conn

/// The PostgreSQL companion's composer in both orders, live. One Pending case
/// without `TOOLUP_TEST_POSTGRES`, never Failed.
let private livePostgresReplacementOrderTests =
    let name = "a store replaced after what decorates it, over PostgreSQL (live)"

    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" -> testList name [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
    | conn ->
        let options = {
            ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults with
                Table = "toolup_facts_delegate_order"
        }

        let withPostgres =
            ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore conn options

        testList name [
            test "the root's delegation, then the composer, is refused before any connection" {
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let refused =
                    try
                        enabledApp ()
                        |> delegating [ "sku-sales" ]
                        |> withPostgres
                        |> providerOf storage events
                        |> fun sp ->
                            let w = composedWorld storage events (sp.GetRequiredService<IFactStore>()) sp
                            commit w (population 50) |> ignore

                            failtestf
                                "composed without a refusal; the published table read back %d of 50 rows"
                                (top w 3 id).Stats.FactCount
                    with CompositionRefused refusal ->
                        refusal

                expectReplacementRefused refused [ "sku-sales"; "withPostgresFactStore" ]
            }

            test "the composer, then the root's delegation, publishes and reads back from PostgreSQL" {
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let sp =
                    enabledApp ()
                    |> withPostgres
                    |> delegating [ "sku-sales" ]
                    |> providerOf storage events

                let w = composedWorld storage events (sp.GetRequiredService<IFactStore>()) sp
                let _, c = commit w (population 50)
                Expect.equal c.FactsWritten 0 "the delegate writer holds the table"
                Expect.equal (top w 3 id).Stats.FactCount 50 "the composed store reads what was published"

                Expect.equal
                    (top
                        {
                            w with
                                Store = sp.GetRequiredService<IDelegatedFactWalks>() :> IFactStore
                        }
                        3
                        id)
                        .Stats.FactCount
                    50
                    "the store a coherence sweep reads is the composed one"
            }
        ]

let tests =
    testList "Phase 889 — delegate facts" [ migrationTests; liveDelegatedTests; livePostgresReplacementOrderTests ]