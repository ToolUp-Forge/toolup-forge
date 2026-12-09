// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactStoreTests

open System
open System.Text
open System.Text.Json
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
open ToolUp.Facts
open ToolUp.FactStores.Postgres

// ─── IModelledFactStore ──────────────────────────────────────────────
//
// Three halves.
//
// **The contract, over every store.** Publish, read and query parity: a
// record round-trips byte for byte, a replay is a no-op, a different record
// under a stored id refuses the whole publish with nothing written, an id
// that is not the record's frame is refused, every query clause admits what
// it says, answers come in one order, and a scope holds only its own
// records. Bound to the blob store over a conditional and a plain blob
// backend on every run, and to the Postgres store when a database is given.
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

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

let private hash (c: char) = "sha256:" + String(c, 64)

let private model (modelId: string) (vintage: string) (mode: ModelRunMode) : ModelProvenance = {
    ModelId = modelId
    ModelVersion = vintage
    SpecHash = hash 'a'
    DatasetVintageHash = hash 'b'
    ProviderId = "provider.reference"
    RunMode = mode
}

let private weekStart (week: int) =
    DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc).AddDays(7.0 * float week)

let private shopModel = model "shop-response" "2026-06" Promoted

/// A stamped modelled fact for `site` / `metric` over one week.
let private modelled (site: string) (metric: string) (week: int) (value: decimal) (provenance: ModelProvenance) =
    ModelledFact.stamp {
        ModelledFactId = ""
        Subject = {
            Hierarchy = "site"
            Path = [ "north"; site ]
        }
        Metric = MetricRef metric
        Value = KernelFixtures.scalar value
        Period = KernelFixtures.period (weekStart week) (weekStart (week + 1)) None
        AsOf = KernelFixtures.instant (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(float week))
        Model = provenance
        Uncertainty = None
        Evidence = {
            ResultRef = None
            InputHashes = [ hash 'c' ]
            TriggerRef = None
        }
        Disclosure = Disclosure.Surfaceable
    }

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

let private encoded (fact: ModelledFact) =
    match ModelledFactWire.write fact with
    | Ok text -> text
    | Error refusal -> failwithf "fixture does not encode: %s" (Refusal.describe refusal)

let private ids (facts: ModelledFact list) = facts |> List.map _.ModelledFactId

let private refusedWith (fragment: string) (answer: Result<'T, FactStoreError>) =
    match answer with
    | Error(FactStoreError.Refused reason) -> Expect.stringContains reason fragment "the refusal says why"
    | other -> failtestf "expected a refusal naming %s, got %A" fragment other

let private faulted (answer: Result<'T, FactStoreError>) =
    match answer with
    | Error(FactStoreError.StorageFault _) -> ()
    | other -> failtestf "expected a storage fault, got %A" other

/// What the contract runs over: a store, the event log it audits into, and
/// a fresh scope pair.
type private Bound = {
    Store: IModelledFactStore
    Events: IEventStore
}

let private publishedRows (events: IEventStore) (scope: string) = async {
    let! rows = events.ReadBySource(scope, ModelledFactEvents.SourceModule)
    return rows |> List.filter (fun r -> r.EventType = ModelledFactEvents.PublishedType)
}

// ─── The contract ────────────────────────────────────────────────────

let private contract (name: string) (bind: unit -> Bound) =
    let ok = TestScope.ok

    testList (sprintf "IModelledFactStore contract — %s" name) [

        testCaseAsync "a published record reads back byte for byte, by id and by query"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 120.5m shopModel

            let! answered = ok (b.Store.Publish(scope, [ fact ]))
            Expect.equal (ids answered) [ fact.ModelledFactId ] "the publish answers the record"

            let! got = ok (b.Store.Get(scope, fact.ModelledFactId))

            match got with
            | Some stored -> Expect.equal (encoded stored) (encoded fact) "the same canonical bytes"
            | None -> failtest "the published record is not readable by id"

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.equal (ids all) [ fact.ModelledFactId ] "the query answers it"
        }

        testCaseAsync "an unknown id, and a key that is not an id, read as absent"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let! published = ok (b.Store.Publish(scope, [ modelled "s1" "revenue" 0 1m shopModel ]))
            Expect.hasLength published 1 "one record"

            let! unknown = ok (b.Store.Get(scope, String('0', 64)))
            Expect.isNone unknown "no record under an unknown id"

            for key in [ "../_facts/x"; ""; "ABC"; String('f', 63) ] do
                let! got = ok (b.Store.Get(scope, key))
                Expect.isNone got (sprintf "%s is not an id" key)
        }

        testCaseAsync "republishing an identical record writes nothing and audits nothing"
        <| async {
            let b = bind ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let fact = modelled "s1" "revenue" 0 10m shopModel

            let! first = ok (b.Store.Publish(scope, [ fact ]))
            let! again = ok (b.Store.Publish(scope, [ fact; fact ]))
            Expect.equal (ids again) (ids first) "the stored record, once"

            let! rows = publishedRows b.Events shard
            Expect.hasLength rows 1 "one audit row: the first publish"

            let payload =
                JsonSerializer.Deserialize<ModelledFactsPublishedEvent>(rows.Head.Payload, PlatformJson.options)

            Expect.equal payload.Written [ fact.ModelledFactId ] "the row names the id it wrote"

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.hasLength all 1 "one record stored"
        }

        testCaseAsync "a different record under a stored id refuses the whole publish, writing nothing"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (b.Store.Publish(scope, [ fact ]))

            // Outside the identity frame: same id, different record.
            let restated = {
                fact with
                    Disclosure = Disclosure.Internal
            }

            Expect.equal (ModelledFact.computeFor restated) fact.ModelledFactId "the frame leaves disclosure out"

            let fresh = modelled "s2" "revenue" 0 11m shopModel
            let! answer = b.Store.Publish(scope, [ fresh; restated ])
            refusedWith "#1" answer
            refusedWith "different modelled fact is already stored" answer

            let! stored = ok (b.Store.Get(scope, fact.ModelledFactId))
            Expect.equal (stored |> Option.map encoded) (Some(encoded fact)) "the stored record is unchanged"

            let! notWritten = ok (b.Store.Get(scope, fresh.ModelledFactId))
            Expect.isNone notWritten "the other record of the refused publish was not written"
        }

        testCaseAsync "a record whose id is not its frame is refused by position, writing nothing"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let good = modelled "s1" "revenue" 0 10m shopModel

            let forged = {
                modelled "s2" "revenue" 0 10m shopModel with
                    ModelledFactId = good.ModelledFactId
            }

            let! answer = b.Store.Publish(scope, [ good; forged ])
            refusedWith "#1" answer

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.isEmpty all "nothing was written"
        }

        testCaseAsync "one id listed twice with different contents is refused"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel

            let! answer =
                b.Store.Publish(
                    scope,
                    [
                        fact
                        {
                            fact with
                                Disclosure = Disclosure.Internal
                        }
                    ]
                )

            refusedWith "listed more than once" answer
        }

        testCaseAsync "an empty publish answers nothing and audits nothing"
        <| async {
            let b = bind ()
            let shard = newScope ()
            let! answered = ok (b.Store.Publish(TestScope.resolved shard, []))
            Expect.isEmpty answered "nothing"
            let! rows = publishedRows b.Events shard
            Expect.isEmpty rows "no audit row"
        }

        testCaseAsync "every query clause admits what it names, and answers come in one order"
        <| async {
            let b = bind ()
            let scope = TestScope.resolved (newScope ())
            let vintage1 = shopModel
            let vintage2 = model "shop-response" "2026-07" Promoted
            let preview = model "shop-response" "2026-07" RefitPreview

            let other = {
                model "footfall" "2026-06" Frozen with
                    DatasetVintageHash = hash 'e'
            }

            let facts = [
                modelled "s2" "revenue" 1 2m vintage1
                modelled "s1" "revenue" 0 1m vintage1
                modelled "s1" "revenue" 0 3m vintage2
                modelled "s1" "revenue" 2 4m preview
                modelled "s3" "visits" 0 5m other
            ]

            let! _ = ok (b.Store.Publish(scope, facts))

            let query (q: ModelledFactQuery) = async {
                let! answer = ok (b.Store.Query(scope, q))
                return ids answer
            }

            let expected (q: ModelledFactQuery) =
                facts
                |> List.filter (ModelledFactQuery.admits q)
                |> ModelledFactQuery.ordered
                |> ids

            let cases = [
                "all", ModelledFactQuery.all, 5
                "one vintage", ModelledFactQuery.forVintage "shop-response" "2026-06", 2
                "one model",
                {
                    ModelledFactQuery.all with
                        ModelId = Some "shop-response"
                },
                4
                "one run mode",
                {
                    ModelledFactQuery.all with
                        RunMode = Some RefitPreview
                },
                1
                "one dataset vintage",
                {
                    ModelledFactQuery.all with
                        DatasetVintageHash = Some(hash 'e')
                },
                1
                "one metric",
                {
                    ModelledFactQuery.all with
                        Metric = Some(MetricRef "visits")
                },
                1
                "one subject",
                {
                    ModelledFactQuery.all with
                        Subject =
                            Some {
                                Hierarchy = "site"
                                Path = [ "north"; "s1" ]
                            }
                },
                3
                "a branch",
                {
                    ModelledFactQuery.all with
                        SubjectBranch =
                            Some {
                                Hierarchy = "site"
                                PathPrefix = Some [ "north" ]
                                Level = Some 2
                            }
                },
                5
                "a branch it misses",
                {
                    ModelledFactQuery.all with
                        SubjectBranch =
                            Some {
                                Hierarchy = "site"
                                PathPrefix = Some [ "south" ]
                                Level = None
                            }
                },
                0
                "a period",
                {
                    ModelledFactQuery.all with
                        PeriodOverlaps = Some(KernelFixtures.period (weekStart 1) (weekStart 2) None)
                },
                1
                "produced by an instant",
                {
                    ModelledFactQuery.all with
                        AsOf = Some(DateTime(2026, 7, 1, 1, 0, 0, DateTimeKind.Utc))
                },
                4
            ]

            for label, q, count in cases do
                let! answer = query q
                Expect.hasLength answer count label
                Expect.equal answer (expected q) (label + ": the shared decision, in the shared order")
        }

        testCaseAsync "a scope holds only its own records"
        <| async {
            let b = bind ()
            let a = TestScope.resolved (newScope ())
            let other = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (b.Store.Publish(a, [ fact ]))

            let! got = ok (b.Store.Get(other, fact.ModelledFactId))
            Expect.isNone got "not by id"
            let! all = ok (b.Store.Query(other, ModelledFactQuery.all))
            Expect.isEmpty all "not by query"
        }
    ]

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

let private blobBound (wrap: IBlobStorage -> IBlobStorage) () : Bound =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    {
        Store = BlobModelledFactStore.create (wrap (InMemoryBlobStorage.InMemoryBlobStorage())) events
        Events = events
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

        testCaseAsync "an observed record planted among modelled ones is a fault, never an answer"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let! asserted = ok (facts.Assert(scope, observed "s1" "revenue" 0 10m))

            match! storage.Download(shard, "_facts/" + asserted.FactId + ".json") with
            | Error e -> failtestf "the observed blob is not where the store keeps it: %s" e
            | Ok bytes ->
                let! _ = storage.Upload(shard, BlobModelledFactStore.Prefix + asserted.FactId + ".json", bytes)
                let! query = modelledStore.Query(scope, ModelledFactQuery.all)
                faulted query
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

            let! query = facts.Query(scope, FactQuery.all)
            faulted query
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
                    Expect.stringContains statement "scope = @scope" "the statement binds the scope"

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
            Expect.equal full "SELECT payload FROM t WHERE scope = @scope" "the scope alone"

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

    let bound () : Bound =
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

        contract "PostgresModelledFactStore" bound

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

        testCaseAsync "the test tables are dropped"
        <| async { do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" modelledTable) }
    ]

// ─── Registration ────────────────────────────────────────────────────

/// Every run: the contract over the blob store (conditional and plain
/// backends), separation, composition, and the Postgres store's offline half.
[<Tests>]
let tests =
    testList "Phase 1525 — IModelledFactStore" [
        contract "BlobModelledFactStore" (blobBound id)
        contract "BlobModelledFactStore, unconditional backend" (blobBound plain)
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