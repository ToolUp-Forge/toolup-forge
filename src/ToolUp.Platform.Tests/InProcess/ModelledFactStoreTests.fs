// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactStoreTests

open System
open System.Text
open System.Text.RegularExpressions
open Expecto
open Microsoft.Extensions.DependencyInjection
open Npgsql
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract.Fixtures
open ToolUp.Facts
open ToolUp.FactStores.Postgres

// ─── IModelledFactStore ──────────────────────────────────────────────
//
// Three halves.
//
// **The contract, over every store.** The `IModelledFactStoreContract` pack
// (publish, read and query parity), bound to the blob store over a
// conditional and a plain blob backend on every run, and to the Postgres
// store when a database is given.
//
// **Separation, both directions.** Observed and modelled records written
// into ONE blob scope: the observed store never answers a modelled record,
// the modelled store never answers an observed one, and a record of either
// kind planted where the other store keeps its records is a read fault in
// that store, never an answer. Over Postgres, the two stores' statements
// name disjoint tables, and the modelled store refuses to start over the
// observed store's table.
//
// **Composition.** The blob store is composed only on request, and the
// Postgres companion's builder replaces it whichever is composed first.
//
// Postgres's live half runs only under `TOOLUP_TEST_POSTGRES` (a connection
// string, set by CI's postgres-live job); unset, it is one Pending case. The
// always-run half needs no database: options, statement shapes and the
// compose seam.

/// An observed draft over the same subject, metric and week as `modelled`.
let private observed (site: string) (metric: string) (week: int) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "site"
        Path = [ "north"; site ]
    }
    Metric = MetricRef metric
    Value = KernelFixtures.scalar value
    Period = KernelFixtures.period (weekStart week) (weekStart (week + 1)) None
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ hash 'd' ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

// ─── The blob store ──────────────────────────────────────────────────

/// `storage` with only `IBlobStorage`: the store's unconditional write path.
let private plain (storage: IBlobStorage) : IBlobStorage =
    { new IBlobStorage with
        member _.Upload(c, n, b) = storage.Upload(c, n, b)
        member _.Download(c, n) = storage.Download(c, n)
        member _.Delete(c, n) = storage.Delete(c, n)
        member _.List(c, p) = storage.List(c, p)
        member _.Exists(c, n) = storage.Exists(c, n)
        member _.GetMetadata(c, n) = storage.GetMetadata(c, n)

        member _.DownloadRange(c, n, offset, length) =
            storage.DownloadRange(c, n, offset, length)

        member _.CanComposeFrom = storage.CanComposeFrom
        member _.ComposeFrom(c, target, sources) = storage.ComposeFrom(c, target, sources)

        member _.Erase(c, prefix, policy, dryRun) =
            storage.Erase(c, prefix, policy, dryRun)
    }

let private blobBound (wrap: IBlobStorage -> IBlobStorage) () : IModelledFactStoreContract.ModelledFactStoreHarness =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    {
        Store = BlobModelledFactStore.create (wrap (InMemoryBlobStorage.InMemoryBlobStorage())) events
        Events = events
    }

/// The blob store over a backend the integrity law can write over.
let private blobDamaged () : IModelledFactStoreContract.ModelledFactDamageHarness =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let scope = newScope ()

    {
        DamagedStore = BlobModelledFactStore.create storage (InMemoryEventStore.InMemoryEventStore() :> IEventStore)
        DamagedScope = scope
        Rewrite =
            fun id rewrite ->
                IFactStoreContract.rewriteBlob storage scope (BlobModelledFactStore.Prefix + id + ".json") rewrite
    }

/// Both stores over one blob backend.
let private sharedBlob () =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    storage, BlobFactStore.create storage events, BlobModelledFactStore.create storage events

let private separationTests =
    let ok = TestScope.ok

    testList "Phase 1525 — observed and modelled facts never meet (blob)" [

        testCaseAsync "in one scope, neither store answers the other's records"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let model' = modelled "s1" "revenue" 0 10m shopModel
            let! asserted = ok (facts.Assert(scope, observed "s1" "revenue" 0 10m))
            let! _ = ok (modelledStore.Publish(scope, [ model' ]))

            let! observedAll = ok (facts.Query(scope, FactQuery.all))

            Expect.equal
                (observedAll |> List.map _.FactId)
                [ asserted.FactId ]
                "the observed store answers its fact only"

            let! observedSeries = ok (facts.Query(scope, FactQuery.forSubjectMetric model'.Subject model'.Metric))

            Expect.equal (observedSeries |> List.map _.FactId) [ asserted.FactId ] "and only it, for the shared series"

            let! observedById = ok (facts.Get(scope, model'.ModelledFactId))
            Expect.isNone observedById "the observed store has no record under a modelled id"

            let! modelledAll = ok (modelledStore.Query(scope, ModelledFactQuery.all))
            Expect.equal (ids modelledAll) [ model'.ModelledFactId ] "the modelled store answers its record only"

            let! modelledById = ok (modelledStore.Get(scope, asserted.FactId))
            Expect.isNone modelledById "the modelled store has no record under an observed id"

            Expect.notEqual model'.ModelledFactId asserted.FactId "the identity frames are domain-separated"

            let! observedNames = storage.List(shard, "_facts/")
            let! modelledNames = storage.List(shard, BlobModelledFactStore.Prefix)

            Expect.equal
                modelledNames
                [ BlobModelledFactStore.Prefix + model'.ModelledFactId + ".json" ]
                "one modelled blob"

            Expect.isFalse
                (observedNames
                 |> List.exists (fun n -> n.StartsWith BlobModelledFactStore.Prefix))
                "the observed census lists no modelled blob"
        }

        testCaseAsync "an observed record planted among modelled ones is an integrity fault, never an answer"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let! asserted = ok (facts.Assert(scope, observed "s1" "revenue" 0 10m))

            match! storage.Download(shard, "_facts/" + asserted.FactId + ".json") with
            | Error e -> failtestf "the observed blob is not where the store keeps it: %s" e
            | Ok bytes ->
                let! _ = storage.Upload(shard, BlobModelledFactStore.Prefix + asserted.FactId + ".json", bytes)
                // The modelled store reads bytes that are not a modelled fact:
                // the integrity fault, naming the id the blob's name holds.
                match! modelledStore.Query(scope, ModelledFactQuery.all) with
                | Error(FactStoreError.IntegrityFault(id, found)) ->
                    Expect.equal id asserted.FactId "the fault names the planted blob's id"
                    Expect.equal found.Class RefusalClass.KindUnknown "a record of another kind"
                | other -> failtestf "expected an integrity fault, got %A" other
        }

        testCaseAsync "a modelled record planted among observed ones is a fault, never an answer"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let model' = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (modelledStore.Publish(scope, [ model' ]))

            let! _ =
                storage.Upload(
                    shard,
                    "_facts/" + model'.ModelledFactId + ".json",
                    Encoding.UTF8.GetBytes(encoded model')
                )

            // The observed store reads bytes that are not a fact at all: the
            // integrity fault, naming the fact the blob's name holds.
            match! facts.Query(scope, FactQuery.all) with
            | Error(FactStoreError.IntegrityFault(factId, found)) ->
                Expect.equal factId model'.ModelledFactId "the fault names the planted blob's id"
                Expect.equal found.Class RefusalClass.KindUnknown "a record of another kind"
            | other -> failtestf "expected an integrity fault, got %A" other
        }

        testCaseAsync "a publish audits under its own source module, never the observed trail"
        <| async {
            let b = blobBound id ()
            let shard = newScope ()
            let! _ = ok (b.Store.Publish(TestScope.resolved shard, [ modelled "s1" "revenue" 0 10m shopModel ]))
            let! observedTrail = b.Events.ReadBySource(shard, FactEvents.SourceModule)
            Expect.isEmpty observedTrail "a modelled publish writes nothing to the observed trail"
            let! modelledTrail = publishedRows b.Events shard
            Expect.hasLength modelledTrail 1 "one row on its own trail"
        }
    ]

// ─── Composition ─────────────────────────────────────────────────────

let private servicesOf (app: ServerApp) : ServiceCollection * ServiceProvider =
    let services = ServiceCollection()

    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage.InMemoryBlobStorage())
    |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    services, services.BuildServiceProvider()

let private registrations (services: ServiceCollection) =
    services
    |> Seq.filter (fun d -> d.ServiceType = typeof<IModelledFactStore>)
    |> Seq.length

let private postgresBuilder =
    // An empty connection string: resolving it raises the companion's own
    // construction error, which tells it from the blob store with no database.
    PostgresModelledFactStoreCompose.withPostgresModelledFactStore "" PostgresModelledFactStoreOptions.defaults

let private composeTests =
    testList "Phase 1525 — the modelled fact store composes on request" [

        testCase "nothing composes it unless asked"
        <| fun _ ->
            let services, _ =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                }
                |> servicesOf

            Expect.equal (registrations services) 0 "the fact tier alone composes no modelled store"

        testCase "withModelledFactStore composes the blob store, with or without the fact tier"
        <| fun _ ->
            for app in
                [
                    ServerApp.empty |> FactsCompose.withModelledFactStore
                    ServerApp.empty
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            EnableStore = true
                    }
                ] do
                let services, sp = servicesOf app
                Expect.equal (registrations services) 1 "registered once"
                Expect.isTrue (sp.GetService<IModelledFactStore>() :? BlobModelledFactStore) "the blob store"

        testCase "the Postgres companion's store replaces it whichever is composed first"
        <| fun _ ->
            for app in
                [
                    ServerApp.empty |> FactsCompose.withModelledFactStore |> postgresBuilder
                    ServerApp.empty |> postgresBuilder |> FactsCompose.withModelledFactStore
                ] do
                let services, sp = servicesOf app
                Expect.equal (registrations services) 1 "registered once"

                Expect.throwsT<PostgresModelledFactStoreException>
                    (fun () -> sp.GetService<IModelledFactStore>() |> ignore)
                    "the one registration is the Postgres store, built on first use"
    ]

// ─── The Postgres store, no database ─────────────────────────────────

let private wordOf (table: string) =
    Regex(sprintf @"\b%s\b" (Regex.Escape table))

let private postgresOfflineTests =
    testList "Phase 1525 — PostgresModelledFactStore (no database)" [

        testCase "the default options validate, name a table of their own, and an unsafe table is refused"
        <| fun _ ->
            Expect.isEmpty
                (PostgresModelledFactStoreOptions.validate PostgresModelledFactStoreOptions.defaults)
                "defaults are valid"

            Expect.notEqual
                PostgresModelledFactStoreOptions.defaults.Table
                PostgresFactStoreOptions.defaults.Table
                "never the observed store's default table"

            let problems =
                PostgresModelledFactStoreOptions.validate {
                    PostgresModelledFactStoreOptions.defaults with
                        Table = "modelled; DROP TABLE x"
                        CommandTimeoutSeconds = -1
                }

            Expect.hasLength problems 2 "two problems, each named"

        testCase "every statement binds the scope (GP 4) and names the modelled table only"
        <| fun _ ->
            let modelledTable = PostgresModelledFactStoreOptions.defaults.Table
            let observedTable = PostgresFactStoreOptions.defaults.Table
            let statements = ModelledFactSql.scopeBoundStatements modelledTable
            Expect.isGreaterThanOrEqual (List.length statements) 4 "every read and write shape is enumerated"

            for statement in statements do
                if statement.StartsWith "INSERT" then
                    Expect.stringContains statement "VALUES (@scope," "the row is written under the bound scope"
                else
                    Expect.isTrue
                        (PostgresFactStoreTests.bindsScope statement)
                        (sprintf "the statement binds the scope: %s" statement)

                Expect.isTrue ((wordOf modelledTable).IsMatch statement) "it names the modelled table"
                Expect.isFalse ((wordOf observedTable).IsMatch statement) "it never names the observed table"

        testCase "no statement of the observed store names the modelled table"
        <| fun _ ->
            let modelledTable = PostgresModelledFactStoreOptions.defaults.Table
            let observedTable = PostgresFactStoreOptions.defaults.Table

            for statement in Sql.scopeBoundStatements observedTable @ Sql.migration observedTable do
                Expect.isFalse
                    ((wordOf modelledTable).IsMatch statement)
                    "an observed read or write cannot reach a modelled row"

        testCase "a query pushes down every clause it carries, each over its own parameter"
        <| fun _ ->
            let full = ModelledFactSql.select "t" ModelledFactQuery.all
            Expect.equal full "SELECT payload, modelled_fact_id FROM t WHERE scope = @scope" "the scope alone"

            let filtered =
                ModelledFactSql.select "t" {
                    ModelledFactQuery.all with
                        ModelId = Some "m"
                        ModelVersion = Some "v"
                        RunMode = Some Promoted
                        AsOf = Some DateTime.UnixEpoch
                }

            for clause in
                [
                    "model_id = @model_id"
                    "model_version = @model_version"
                    "run_mode = @run_mode"
                    "as_of_ticks <= @as_of"
                ] do
                Expect.stringContains filtered clause clause
    ]

// ─── The Postgres store, live ────────────────────────────────────────

let private liveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let execute (sql: string) = async {
        use cmd = dataSource.CreateCommand sql
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return ()
    }

    let uniqueTable (stem: string) =
        stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 12)

    let modelledTable = uniqueTable "toolup_mfacts_test"

    let modelledOptions = {
        PostgresModelledFactStoreOptions.defaults with
            Table = modelledTable
    }

    let bound () : IModelledFactStoreContract.ModelledFactStoreHarness =
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        {
            Store =
                PostgresModelledFactStore.createWithDataSource dataSource modelledOptions events (fun () ->
                    DateTime.UtcNow)
                :> IModelledFactStore
            Events = events
        }

    testSequenced
    <| testList "Phase 1525 — PostgresModelledFactStore (live)" [

        IModelledFactStoreContract.tests "PostgresModelledFactStore" bound

        IModelledFactStoreContract.integrityFaultTests "PostgresModelledFactStore"
        <| fun () ->
            let scope = newScope ()

            {
                DamagedStore = (bound ()).Store
                DamagedScope = scope
                Rewrite =
                    fun id rewrite ->
                        async {
                            let bind (cmd: NpgsqlCommand) =
                                cmd.Parameters.AddWithValue("scope", scope) |> ignore
                                cmd.Parameters.AddWithValue("id", id) |> ignore

                            use read =
                                dataSource.CreateCommand(
                                    sprintf
                                        "SELECT payload FROM %s WHERE scope = @scope AND modelled_fact_id = @id"
                                        modelledTable
                                )

                            bind read
                            let! stored = read.ExecuteScalarAsync() |> Async.AwaitTask

                            use write =
                                dataSource.CreateCommand(
                                    sprintf
                                        "UPDATE %s SET payload = @payload WHERE scope = @scope AND modelled_fact_id = @id"
                                        modelledTable
                                )

                            bind write
                            write.Parameters.AddWithValue("payload", rewrite (string stored)) |> ignore
                            let! _ = write.ExecuteNonQueryAsync() |> Async.AwaitTask
                            ()
                        }
                        |> Async.RunSynchronously
            }

        testCaseAsync "the modelled store refuses to start over the observed store's table, leaving it untouched"
        <| async {
            let observedTable = uniqueTable "toolup_facts_mtest"
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            use facts =
                PostgresFactStore.createWithDataSource
                    dataSource
                    {
                        PostgresFactStoreOptions.defaults with
                            Table = observedTable
                    }
                    events
                    None
                    (fun () -> DateTime.UtcNow)

            let scope = TestScope.resolved (newScope ())
            let! asserted = TestScope.ok ((facts :> IFactStore).Assert(scope, observed "s1" "revenue" 0 10m))

            Expect.throwsT<PostgresModelledFactStoreException>
                (fun () ->
                    PostgresModelledFactStore.createWithDataSource
                        dataSource
                        {
                            PostgresModelledFactStoreOptions.defaults with
                                Table = observedTable
                        }
                        events
                        (fun () -> DateTime.UtcNow)
                    |> ignore)
                "an observed table is not a modelled-fact table"

            let! after = TestScope.ok ((facts :> IFactStore).Query(scope, FactQuery.all))
            Expect.equal (after |> List.map _.FactId) [ asserted.FactId ] "the observed table is untouched"
            do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" observedTable)
        }

        testCaseAsync "over one database, neither store answers the other's records"
        <| async {
            let observedTable = uniqueTable "toolup_facts_mtest"
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            use facts =
                PostgresFactStore.createWithDataSource
                    dataSource
                    {
                        PostgresFactStoreOptions.defaults with
                            Table = observedTable
                    }
                    events
                    None
                    (fun () -> DateTime.UtcNow)

            let modelledStore = (bound ()).Store
            let scope = TestScope.resolved (newScope ())
            let model' = modelled "s1" "revenue" 0 10m shopModel
            let! asserted = TestScope.ok ((facts :> IFactStore).Assert(scope, observed "s1" "revenue" 0 10m))
            let! _ = TestScope.ok (modelledStore.Publish(scope, [ model' ]))

            let! observedAll = TestScope.ok ((facts :> IFactStore).Query(scope, FactQuery.all))

            Expect.equal
                (observedAll |> List.map _.FactId)
                [ asserted.FactId ]
                "the observed store answers its fact only"

            let! observedById = TestScope.ok ((facts :> IFactStore).Get(scope, model'.ModelledFactId))
            Expect.isNone observedById "no modelled id in the observed table"

            let! modelledAll = TestScope.ok (modelledStore.Query(scope, ModelledFactQuery.all))
            Expect.equal (ids modelledAll) [ model'.ModelledFactId ] "the modelled store answers its record only"
            let! modelledById = TestScope.ok (modelledStore.Get(scope, asserted.FactId))
            Expect.isNone modelledById "no observed id in the modelled table"
            do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" observedTable)
        }

        testCaseAsync
            "a lookup by ids probes the primary key of a never-analysed table, at 1,000 and at 100,000 records held"
        <| async {
            let table = uniqueTable "toolup_mfacts_unanalysed"
            let scope = newScope ()

            use _ =
                PostgresModelledFactStore.createWithDataSource
                    dataSource
                    { modelledOptions with Table = table }
                    (InMemoryEventStore.InMemoryEventStore())
                    (fun () -> DateTime.UtcNow)

            // Statistics this table never gathers: off before its first row.
            do! execute (sprintf "ALTER TABLE %s SET (autovacuum_enabled = false)" table)

            // One model's outputs over many subjects, in the table's own row
            // shape. Written in SQL: the lookup's plan is under test, and the
            // store writes a row a statement.
            let load (first: int) (last: int) = async {
                use cmd =
                    dataSource.CreateCommand(
                        sprintf
                            "INSERT INTO %s (scope, modelled_fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, model_id, model_version, dataset_vintage_hash, run_mode, as_of_ticks, payload) SELECT @scope, md5(i::text), 'site', ARRAY['north', 's' || i], 'load', i, i + 1, 'model', '1', 'vintage', 'promoted', i, repeat('x', 200) FROM generate_series(@first, @last) i"
                            table
                    )

                cmd.Parameters.AddWithValue("scope", scope) |> ignore
                cmd.Parameters.AddWithValue("first", first) |> ignore
                cmd.Parameters.AddWithValue("last", last) |> ignore
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                return ()
            }

            let batch = 960

            let idOf (i: int) =
                Convert.ToHexStringLower(Security.Cryptography.MD5.HashData(Encoding.ASCII.GetBytes(string i)))

            let explain = PostgresFactStoreTests.explainList dataSource scope

            // A publish's check of its ids (none stored) and a read of
            // stored ones.
            let lookups (first: int) = async {
                let fresh = [ for _ in 1..batch -> Guid.NewGuid().ToString("N") ]
                let stored = [ for i in first .. first + batch - 1 -> idOf i ]
                let! absent = explain (ModelledFactSql.getByIds table) "ids" fresh
                let! present = explain (ModelledFactSql.getByIds table) "ids" stored
                return [ "ids none of which is stored", absent; "stored ids", present ]
            }

            do! load 1 1_000
            let! small = lookups 1
            do! load 1_001 100_000
            let! large = lookups 1_001

            let! analysed = async {
                use cmd =
                    dataSource.CreateCommand(
                        "SELECT coalesce(last_analyze, last_autoanalyze) IS NOT NULL FROM pg_stat_user_tables WHERE relname = @table"
                    )

                cmd.Parameters.AddWithValue("table", table) |> ignore
                let! found = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                return unbox<bool> found
            }

            Expect.isFalse analysed "the table's statistics were never gathered"

            for (lookup, smallPlan), (_, largePlan) in List.zip small large do
                let indexesOf (plan: string) =
                    PostgresFactStoreTests.scanNodes plan
                    |> List.map snd
                    |> List.filter (fun i -> i <> "")

                let smallPages = PostgresFactStoreTests.buffersRead smallPlan
                let largePages = PostgresFactStoreTests.buffersRead largePlan

                printfn
                    "PostgresModelledFactStore: a lookup of %d %s examined %d rows (%d buffers) at 1,000 records held and %d (%d) at 100,000"
                    batch
                    lookup
                    (fst (PostgresFactStoreTests.touchedRows smallPlan))
                    smallPages
                    (fst (PostgresFactStoreTests.touchedRows largePlan))
                    largePages

                for plan in [ smallPlan; largePlan ] do
                    let rows, sequential = PostgresFactStoreTests.touchedRows plan
                    Expect.isFalse sequential (lookup + ": no sequential scan")
                    Expect.isNonEmpty (indexesOf plan) (lookup + ": an index answers it")

                    Expect.all
                        (indexesOf plan)
                        ((=) (table + "_pkey"))
                        (lookup
                         + ": the primary key answers it, not an index that leads with the scope alone")

                    Expect.isLessThanOrEqual rows (int64 (2 * batch)) (lookup + ": a bounded number of rows per id")

                Expect.isLessThanOrEqual
                    largePages
                    (2L * smallPages)
                    (lookup + ": the pages read do not grow with the records held")

            do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
        }

        testCaseAsync
            "a start-up that builds an index waits for a write already open, past the data source's command timeout"
        <| async {
            let table = uniqueTable "toolup_mfacts_slowstart"
            let options = { modelledOptions with Table = table }

            let build (source: NpgsqlDataSource) =
                PostgresModelledFactStore.createWithDataSource
                    source
                    options
                    (InMemoryEventStore.InMemoryEventStore())
                    (fun () -> DateTime.UtcNow)

            (build dataSource :> IDisposable).Dispose()
            do! execute (sprintf "DROP INDEX %s_model_idx" table)

            // A transaction holding a write lock on the table: an index
            // build waits for it to end.
            use! holder = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
            use! held = holder.BeginTransactionAsync().AsTask() |> Async.AwaitTask

            use lock =
                new NpgsqlCommand(sprintf "LOCK TABLE %s IN ROW EXCLUSIVE MODE" table, holder, held)

            let! _ = lock.ExecuteNonQueryAsync() |> Async.AwaitTask

            use short =
                NpgsqlDataSource.Create(NpgsqlConnectionStringBuilder(conn, CommandTimeout = 1).ConnectionString)

            let! release =
                Async.StartChild(
                    async {
                        do! Async.Sleep 4_000
                        do! held.CommitAsync() |> Async.AwaitTask
                    }
                )

            let clock = Diagnostics.Stopwatch.StartNew()

            let started =
                try
                    Ok(build short)
                with ex ->
                    Error ex.Message

            let waited = clock.Elapsed
            do! release

            match started with
            | Ok store -> (store :> IDisposable).Dispose()
            | Error message -> failtestf "the start-up failed instead of waiting: %s" message

            Expect.isGreaterThan
                waited
                (TimeSpan.FromSeconds 2.0)
                "the build waited for the open write, beyond the one-second command timeout"

            let! built = async {
                use cmd = dataSource.CreateCommand "SELECT to_regclass(@index) IS NOT NULL"
                cmd.Parameters.AddWithValue("index", table + "_model_idx") |> ignore
                let! found = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                return unbox<bool> found
            }

            Expect.isTrue built "the index was built"
            do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
        }

        testCaseAsync "the test tables are dropped"
        <| async { do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" modelledTable) }
    ]

// ─── Registration ────────────────────────────────────────────────────

/// Every run: the contract over the blob store (conditional and plain
/// backends), separation, composition, and the Postgres store's offline half.
[<Tests>]
let tests =
    testList "Phase 1525 — IModelledFactStore" [
        IModelledFactStoreContract.tests "BlobModelledFactStore" (blobBound id)
        IModelledFactStoreContract.tests "BlobModelledFactStore, unconditional backend" (blobBound plain)
        IModelledFactStoreContract.integrityFaultTests "BlobModelledFactStore" blobDamaged
        separationTests
        composeTests
        postgresOfflineTests
    ]

/// The Postgres store against a live database, under `TOOLUP_TEST_POSTGRES`.
[<Tests>]
let liveListTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" ->
        testList "Phase 1525 — PostgresModelledFactStore (live)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
        ]
    | conn -> liveTests conn