// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.FactStores.Tests.PostgresFactStoreTests

open ToolUp.Platform.Testing
open System
open System.Text
open System.Text.Json
open Expecto
open Microsoft.Extensions.DependencyInjection
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.FactStores.Postgres
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── PostgresFactStore ───────────────────────────────────────────────
//
// Two halves.
//
// **Always run (no database).** The companion's options and statement
// shapes (every statement binds the scope — GP 4), the blob store's
// multi-replica scale guard and its composition, the replacement seam
// (`FactsComposeOptions.StoreImplementation`), and the differential pack
// self-bound to two `BlobFactStore` read paths — so the pack itself is
// proven sound on every run, not only when a database is present.
//
// **Live (`TOOLUP_TEST_POSTGRES` = a connection string).** BOTH
// `IFactStore` contract packs bound to the companion, unmodified; the
// differential pack holding it to `BlobFactStore` over one seeded fact
// base; the audit shape; concurrent writers racing one lineage; the
// schema modes; the future-dated head; a point read at 300,000
// subjects, whose touched-row count is read from the executed plan and
// recorded; windowed reads, held to their window by the executed plan
// and to the unbounded read's answer; a batch write's lookups, held by
// the executed plan to one index probe per id on a table never analysed;
// and the browse's slice read, counted from the driver's trace to one read
// of the table for eight metrics and held cell for cell to the per-metric
// read. The slice row read's pack binds the blob store on every run.
// Unset (the fresh-checkout default) →
// one Pending case, never Failed.

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

/// `PostgresFactStore.createWithDataSource` with the store's first use made: a
/// read, so its schema is reconciled before a case reads the table itself or
/// counts the statements of what follows.
let private usedStore
    (dataSource: NpgsqlDataSource)
    (options: PostgresFactStoreOptions)
    (events: IEventStore)
    (registry: IMetricRegistry option)
    (clock: unit -> DateTime)
    : PostgresFactStore =
    let store =
        PostgresFactStore.createWithDataSource dataSource options events registry clock

    (store :> IFactStore).Get(TestScope.resolved "first-use", "none")
    |> TestScope.ok
    |> Async.RunSynchronously
    |> ignore

    store

let private q2: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let private draftFor (member': string) (metric: string) (inputHash: string) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ member' ]
    }
    Metric = MetricRef metric
    Value = KernelFixtures.scalar value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputHash ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

/// A fresh blob store over `registry` and `clock`, a scope, and the blob
/// layout an earlier store left its facts in (with the index leaves an
/// indexing store wrote beside them).
let private blobOver
    (surfaces: FactSurfaceOptions)
    (index: FactIndexOptions)
    (registry: IMetricRegistry option)
    (clock: unit -> DateTime)
    : IFactStoreContract.FactStoreAtRest =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let scope = newScope ()

    {
        Target =
            BlobFactStore.createWithIndex
                storage
                (InMemoryEventStore.InMemoryEventStore())
                registry
                clock
                surfaces
                index
        TargetScope = scope
        SeedAtRest = IFactStoreContract.AtRest.toBlob storage scope (index.Enabled && index.MinimumFacts = 0)
    }

let private blobReference =
    blobOver FactSurfaceOptions.disabled FactIndexOptions.disabled

let private blobIndexed = blobOver FactSurfaceOptions.always FactIndexOptions.always

// ─── Always run ──────────────────────────────────────────────────────

let private composed (replicaCount: int) (knobs: ServerApp -> ServerApp) : ServiceCollection * ServiceProvider =
    let app =
        {
            ServerApp.empty with
                Config = {
                    ServerConfig.defaults with
                        Stores = {
                            ServerConfig.defaults.Stores with
                                FactStore = FeatureMode.Enabled
                        }
                        MultiInstance = {
                            ServerConfig.defaults.MultiInstance with
                                ReplicaCount = replicaCount
                        }
                }
        }
        |> knobs

    let services = ServiceCollection()

    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage.InMemoryBlobStorage())
    |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    services.AddSingleton<IScopeEnumerator>(ScopeEnumeration.ofScopes "test" [ "team-scale" ])
    |> ignore

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    services, services.BuildServiceProvider()

let private scaleValidators (sp: ServiceProvider) =
    sp.GetServices<ConfigValidation.IConfigValidator>()
    |> Seq.filter (fun v -> v.Name = "blob-fact-store-scale")
    |> List.ofSeq

/// Write `n` fact blobs the way `BlobFactStore` lays them out — the census
/// is what the guard counts, so the blobs need not be facts.
let private seedCensus (storage: IBlobStorage) (scope: string) (n: int) = async {
    for i in 1..n do
        let! _ = storage.Upload(scope, sprintf "%sfact-%06d.json" BlobFactStoreScale.FactsPrefix i, [| 0uy |])
        ()
}

// ─── Migrating a BlobFactStore into the table ────────────────────────
//
// The source is a `BlobFactStore` seeded with supersession chains (three
// versions of most lineages), competing methods and a second metric —
// 620 facts, small on purpose. The live cases pin why the copy cannot go
// through `Assert` (red first), then show the raw import answering every
// AsOf read as the source does, resuming after an interruption to the same
// rows as an uninterrupted run, replaying a page as a no-op, and a
// verification that names each planted difference.

// The source's transaction-time clock: a minute per call, from 2026-08-01.
let private migrationClock () : unit -> DateTime =
    let current = ref (DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))

    fun () ->
        let value = current.Value
        current.Value <- value.AddMinutes 1.0
        value

let private blobSource () : BlobFactStore * IBlobStorage =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage()

    BlobFactStore(
        storage,
        InMemoryEventStore.InMemoryEventStore(),
        None,
        migrationClock (),
        FactSurfaceOptions.disabled,
        FactIndexOptions.disabled
    ),
    storage :> IBlobStorage

let private migrationSeed (store: IFactStore) (scope: string) = async {
    for round in 1..3 do
        let drafts = [
            for i in 1..200 do
                if round < 3 || i % 2 = 0 then
                    draftFor (sprintf "m%03d" i) "revenue" (sprintf "r%03d-%d" i round) (decimal (i * round))
        ]

        match! store.AssertBatch(TestScope.resolved scope, drafts) with
        | Ok _ -> ()
        | Error e -> failtestf "seed round %d refused: %s" round (FactStoreError.describe e)

    let competing = [
        for i in 1..20 ->
            {
                draftFor (sprintf "m%03d" i) "revenue" (sprintf "e%03d" i) 1m with
                    Method = Computed("estimator", "1", "p0")
            }
    ]

    let visits = [
        for i in 1..100 -> draftFor (sprintf "v%03d" i) "visits" (sprintf "v%03d" i) (decimal i)
    ]

    for batch in [ competing; visits ] do
        match! store.AssertBatch(TestScope.resolved scope, batch) with
        | Ok _ -> ()
        | Error e -> failtestf "seed refused: %s" (FactStoreError.describe e)
}

[<Literal>]
let private MigrationSeedFacts = 620

let private draftOf (f: Fact) : FactDraft = {
    Subject = f.Subject
    Metric = f.Metric
    Value = f.Value
    Period = f.Period
    Method = f.Method
    Evidence = f.Evidence
    Confidence = f.Confidence
    Disclosure = f.Disclosure
}

let private byTransactionTime (facts: Fact list) =
    facts
    |> List.sortWith (fun a b ->
        match compare a.AsOf.Ticks b.AsOf.Ticks with
        | 0 -> String.CompareOrdinal(a.FactId, b.FactId)
        | c -> c)

let private visibleIds (store: IFactStore) (scope: string) (t: Instant) = async {
    let! facts =
        store.Query(
            TestScope.resolved scope,
            {
                FactQuery.all with
                    AsOf = Some(Instant.toDateTime t)
            }
        )
        |> TestScope.ok

    return facts |> List.map _.FactId |> List.sort
}

let private migrationEvents (log: IEventStore) (scope: string) = async {
    let! rows = log.ReadBySource(scope, FactEvents.SourceModule)
    return rows |> List.map _.EventType
}

let private migrationOfflineTests =
    testList "Phase 941 — FactStoreMigration (no database)" [

        testCase "the options are validated, each problem named"
        <| fun _ ->
            Expect.isEmpty (FactStoreMigrationOptions.validate FactStoreMigrationOptions.defaults) "defaults are usable"

            let problems =
                FactStoreMigrationOptions.validate {
                    FactStoreMigrationOptions.defaults with
                        PageSize = 0
                        AsOfSamples = -1
                        SourceName = " "
                }

            Expect.hasLength problems 3 "three problems, each named"

        testCase "Phase 964 — the scope bound is validated, counted without a read, and refuses above it only"
        <| fun _ ->
            Expect.equal
                FactStoreMigrationOptions.defaults.MaxScopeFacts
                300_000
                "the default bound is the plane's stated population"

            Expect.equal
                (FactStoreMigrationOptions.validate {
                    FactStoreMigrationOptions.defaults with
                        MaxScopeFacts = 0
                })
                [ "MaxScopeFacts must be at least 1 (got 0)." ]
                "a bound below one is named"

            let bounded = {
                FactStoreMigrationOptions.defaults with
                    MaxScopeFacts = 10
            }

            Expect.isNone (FactStoreMigration.scopeBound bounded 10) "a scope at the bound migrates"

            Expect.equal
                (FactStoreMigration.scopeBound bounded 11)
                (Some(ScopeExceedsBound(11, 10)))
                "a scope above it is refused"

            let source, _ = blobSource ()
            let scope = newScope ()
            migrationSeed source scope |> Async.RunSynchronously

            Expect.equal
                (source.CountScope scope |> Async.RunSynchronously)
                MigrationSeedFacts
                "the count is the scope's fact blobs"

        testCase "every migration statement that names a scope's rows binds the scope (GP 4)"
        <| fun _ ->
            for statement in MigrationSql.scopeBoundStatements "toolup_facts" do
                Expect.stringContains statement "@scope" "the statement binds the scope"

            Expect.stringContains
                (MigrationSql.insertStaged "toolup_facts")
                "ON CONFLICT (scope, fact_id) DO NOTHING"
                "a replayed row is a no-op by the content-address key"

        testCaseAsync "the export reads every fact blob and names each one it cannot use"
        <| async {
            let source, storage = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope

            let good = draftFor "x" "revenue" "x1" 1m
            let! written = (source :> IFactStore).Assert(TestScope.resolved scope, good)

            let fact =
                match written with
                | Ok f -> f
                | Error e -> failtestf "assert refused: %s" (FactStoreError.describe e)

            // One blob that is not JSON, and one that holds a fact under
            // another fact's name.
            let! _ = storage.Upload(scope, "_facts/garbage.json", Encoding.UTF8.GetBytes "{ not json")
            let! bytes = storage.Download(scope, sprintf "_facts/%s.json" fact.FactId)

            match bytes with
            | Ok b ->
                let! _ = storage.Upload(scope, "_facts/misnamed.json", b)
                ()
            | Error e -> failtestf "download failed: %s" e

            let! export = source.ExportScope scope
            Expect.hasLength export.Facts (MigrationSeedFacts + 1) "every readable fact"

            Expect.equal
                (export.Unreadable |> List.map fst |> List.sort)
                [ "_facts/garbage.json"; "_facts/misnamed.json" ]
                "both unusable blobs are named"

            // The query path no longer skips the garbage blob either: a blob
            // that does not read as a fact fails the read as an integrity
            // fault, naming the fact its name holds.
            let! listed =
                (source :> IFactStore)
                    .Query(
                        TestScope.resolved scope,
                        {
                            FactQuery.all with
                                IncludeSuperseded = true
                        }
                    )

            match listed with
            | Error(FactStoreError.IntegrityFault(factId, _)) ->
                Expect.equal factId "garbage" "the query names the fact the garbage blob holds"
            | Error other ->
                failtestf
                    "the query failed as something other than an integrity fault: %s"
                    (FactStoreError.describe other)
            | Ok facts -> failtestf "the query answered over a garbage blob with %d facts" facts.Length
        }

        testCaseAsync "the source check passes a valid fact base and names each fact of a broken one"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let! export = source.ExportScope scope
            Expect.isEmpty (FactStoreMigration.validateSource export.Facts) "the seed is a valid fact base"

            let facts = byTransactionTime export.Facts
            let successor = facts |> List.find (fun f -> f.Supersedes.IsSome)
            let predecessor = facts |> List.find (fun f -> Some f.FactId = successor.Supersedes)

            // A fork: a second fact superseding the same predecessor.
            let fork = {
                successor with
                    FactId = "fork"
                    AsOf = Instant.ofTicks (successor.AsOf.Ticks + 1L)
            }

            let forked = FactStoreMigration.validateSource (fork :: facts)

            let named =
                forked
                |> List.map (function
                    | InvalidSource(id, _) -> id
                    | _ -> "")

            Expect.contains named "fork" "the fork is named"
            Expect.contains named successor.FactId "the second head of the lineage is named"

            // A successor no later than its predecessor.
            let backwards =
                facts
                |> List.map (fun f ->
                    if f.FactId = successor.FactId then
                        { f with AsOf = predecessor.AsOf }
                    else
                        f)
                |> FactStoreMigration.validateSource

            Expect.equal
                (backwards
                 |> List.map (function
                     | InvalidSource(id, _) -> id
                     | _ -> ""))
                [ successor.FactId ]
                "the successor whose transaction time does not advance is named"
        }

        testCaseAsync "the source check names a fact held under a pre-canonical content address, and the remedy"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let! export = source.ExportScope scope

            // A head, so no link names the id it is re-keyed to.
            let linked = export.Facts |> List.choose _.Supersedes |> Set.ofList
            let head = export.Facts |> List.find (fun f -> not (linked.Contains f.FactId))
            let legacyId = IFactStoreContract.legacyFactId head

            let found =
                export.Facts
                |> List.map (fun f ->
                    if f.FactId = head.FactId then
                        { f with FactId = legacyId }
                    else
                        f)
                |> FactStoreMigration.validateSource

            match found with
            | [ InvalidSource(id, reason) ] ->
                Expect.equal id legacyId "the fact is named by the address it is held under"
                Expect.stringContains reason head.FactId "the reason names the canonical address"
                Expect.stringContains reason "MigrateIds" "and the blob store's id migration that moves it"
            | other -> failtestf "expected one InvalidSource, got %A" other
        }
    ]

/// Whether a statement compares the scope with the bound `@scope`, as a
/// parameter or as the sub-select a probe by key binds it through.
let internal bindsScope (statement: string) =
    statement.Contains "scope = @scope"
    || statement.Contains "scope = (SELECT @scope)"

let offlineTests =
    testList "Phase 888 — PostgresFactStore (no database)" [

        testCase "the default options validate, and an unsafe table name is refused by name"
        <| fun _ ->
            Expect.isEmpty (PostgresFactStoreOptions.validate PostgresFactStoreOptions.defaults) "defaults are valid"

            let problems =
                PostgresFactStoreOptions.validate {
                    PostgresFactStoreOptions.defaults with
                        Table = "facts; DROP TABLE x"
                        MaxWriteAttempts = 0
                        CommandTimeoutSeconds = -1
                }

            Expect.hasLength problems 3 "three problems, each named"

            Expect.isFalse
                (PostgresFactStoreOptions.isSafeIdentifier (
                    String('a', PostgresFactStoreOptions.MaxTableNameLength + 1)
                ))
                "a name whose index names PostgreSQL would truncate is refused"

        testCase "every row statement binds the scope (GP 4)"
        <| fun _ ->
            let statements = Sql.scopeBoundStatements "toolup_facts"
            Expect.isGreaterThanOrEqual (List.length statements) 8 "every read and write shape is enumerated"

            for statement in statements do
                Expect.isTrue (bindsScope statement) (sprintf "the statement binds the scope: %s" statement)

            // A read made of several arms binds it in every one: each place
            // it reads the fact table compares the scope once.
            for statement in statements |> List.filter _.Contains("UNION ALL") do
                Expect.equal
                    (RegularExpressions.Regex.Count(statement, @"scope = (@scope|\(SELECT @scope\))"))
                    (RegularExpressions.Regex.Count(statement, @"FROM toolup_facts(_taint\w*)?\b"))
                    (sprintf "every arm binds the scope: %s" statement)

            Expect.stringStarts
                (Sql.copyIn "toolup_facts")
                "COPY toolup_facts (scope,"
                "the COPY writes the scope into every row"

        testCase "the scale verdict is silent at one replica and below the warning threshold"
        <| fun _ ->
            Expect.equal
                (BlobFactStoreScale.verdict 1 10 20 [ "a", 1_000_000 ])
                ConfigValidation.ValidationResult.Ok
                "one replica is never refused"

            Expect.equal
                (BlobFactStoreScale.verdict 3 10 20 [ "a", 10; "b", 4 ])
                ConfigValidation.ValidationResult.Ok
                "at the threshold"

            Expect.equal (BlobFactStoreScale.verdict 3 10 20 []) ConfigValidation.ValidationResult.Ok "no scopes"

        testCase "the scale verdict warns, then warns harder, naming the largest scope and the companion"
        <| fun _ ->
            match BlobFactStoreScale.verdict 2 10 20 [ "small", 3; "big", 15 ] with
            | ConfigValidation.ValidationResult.Warning message ->
                Expect.stringContains message "'big'" "the largest scope is named"
                Expect.stringContains message BlobFactStoreScale.Remedy "the remedy is named"
            | other -> failtestf "expected a warning, got %A" other

            // Warn-only in this release (operator decision, 2026-09-29):
            // past the upper threshold the guard still advises the move and
            // never refuses startup.
            match BlobFactStoreScale.verdict 2 10 20 [ "small", 3; "big", 21 ] with
            | ConfigValidation.ValidationResult.Warning message ->
                Expect.stringContains message "'big'" "the largest scope is named"
                Expect.stringContains message BlobFactStoreScale.Remedy "the remedy is named"
                Expect.stringContains message "20-fact upper threshold" "the upper threshold is named"
                Expect.stringContains message "does not refuse startup" "and says it does not refuse"
            | other -> failtestf "expected a warning, never a refusal, got %A" other

            match BlobFactStoreScale.verdict 2 10 20 [ "big", 2_000_000 ] with
            | ConfigValidation.ValidationResult.Error _ -> failtest "the guard never refuses startup in this release"
            | _ -> ()

        testCaseAsync "the guard counts the blob census, and stands down for a replacement store"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            do! seedCensus storage "team-a" 12
            do! seedCensus storage "team-b" 3
            let scopes () = async { return [ "team-a"; "team-b" ] }

            let validate (v: ConfigValidation.IConfigValidator) = v.Validate()

            let! aboveUpper = validate (BlobFactStoreScaleValidator(2, storage, scopes, true, 5, 10))

            match aboveUpper with
            | ConfigValidation.ValidationResult.Warning message ->
                Expect.stringContains message "holds 12 facts" "the census count is reported"
                Expect.stringContains message "upper threshold" "past the upper threshold, the stronger warning"
            | other -> failtestf "expected a warning (warn-only in this release), got %A" other

            let! warned = validate (BlobFactStoreScaleValidator(2, storage, scopes, true, 5, 20))

            match warned with
            | ConfigValidation.ValidationResult.Warning _ -> ()
            | other -> failtestf "expected a warning, got %A" other

            let! replaced = validate (BlobFactStoreScaleValidator(2, storage, scopes, false, 5, 10))

            Expect.equal
                replaced
                ConfigValidation.ValidationResult.Ok
                "a replacement store is not the blob store's problem"

            let! single = validate (BlobFactStoreScaleValidator(1, storage, scopes, true, 5, 10))
            Expect.equal single ConfigValidation.ValidationResult.Ok "one replica"

            let! stated = validate (BlobFactStoreScaleValidator(2, storage, scopes, true))
            Expect.equal stated ConfigValidation.ValidationResult.Ok "twelve facts is far below the stated thresholds"
        }

        testCase "withFactStore registers the guard only when more than one replica is configured"
        <| fun _ ->
            let _, single = composed 1 (FactsCompose.withOptions FactsComposeOptions.defaults)
            Expect.isEmpty (scaleValidators single) "one replica composes exactly as before (GP 11)"

            let _, many = composed 3 (FactsCompose.withOptions FactsComposeOptions.defaults)
            Expect.hasLength (scaleValidators many) 1 "three replicas compose the guard"

        // The blob fact store's index check reaches
        // /dev/inspect through the DI-registered inspector seam.
        testCaseAsync "the fact store's index check is one of /dev/inspect's inspectors (Phase 946)"
        <| async {
            let _, sp = composed 1 (FactsCompose.withOptions FactsComposeOptions.defaults)
            let inspectors = DevDiagnosticsHandler.indexInspectors [] sp

            Expect.hasLength inspectors 1 "the facts companion registers one inspector"

            let! entries = inspectors.Head "team-scale"

            Expect.equal
                (entries |> List.map _.StoreName |> List.distinct)
                [ "facts" ]
                "it samples the fact store's index"

            // A replaced store is not the blob store: nothing to sample.
            let replacement = (blobIndexed None (fun () -> DateTime.UtcNow)).Target

            let _, replaced =
                composed
                    1
                    (FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> replacement))
                    })

            match DevDiagnosticsHandler.indexInspectors [] replaced with
            | [ inspector ] ->
                let! none = inspector "team-scale"
                Expect.isEmpty none "the replacement's index is not this inspector's"
            | other -> failtestf "expected the one registered inspector, got %d" other.Length
        }

        // The compose-time preflight reads every validator as
        // an INSTANCE registration and refuses a factory, so a guard
        // registered through a factory made a multi-replica composition
        // raise at preflight instead of validating.
        testCaseAsync "a multi-replica composition's preflight runs the guard instead of raising (Phase 946)"
        <| async {
            let services, sp =
                composed 3 (FactsCompose.withOptions FactsComposeOptions.defaults)

            let outcomes =
                try
                    Ok(ConfigValidatorAggregator.validate services None false)
                with ex ->
                    Error ex.Message

            match outcomes with
            | Error message -> failtestf "the preflight raised instead of validating: %s" message
            | Ok outcomes ->
                Expect.contains (outcomes |> List.map _.Name) "blob-fact-store-scale" "the guard ran at preflight"

            // The guard reads the composition it was registered into: past
            // the warning threshold it warns, at preflight, with no provider.
            do! seedCensus (sp.GetRequiredService<IBlobStorage>()) "team-scale" (BlobFactStoreScale.WarnAboveFacts + 1)

            match
                ConfigValidatorAggregator.validate services None false
                |> List.tryFind (fun o -> o.Name = "blob-fact-store-scale")
            with
            | Some {
                       Result = ConfigValidation.ValidationResult.Warning message
                   } -> Expect.stringContains message "team-scale" "the warning names the scope"
            | other -> failtestf "expected the guard to warn, got %A" other
        }

        testCaseAsync "StoreImplementation replaces the store every fact registration resolves"
        <| async {
            let replacement = (blobIndexed None (fun () -> DateTime.UtcNow)).Target

            let services, sp =
                composed
                    3
                    (FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> replacement))
                    })

            Expect.isTrue
                (obj.ReferenceEquals(sp.GetRequiredService<IFactStore>(), replacement))
                "the composed IFactStore is the replacement"

            Expect.hasLength
                (services
                 |> Seq.filter (fun d -> d.ServiceType = typeof<IFactStore>)
                 |> List.ofSeq)
                1
                "the blob registration is gone, not merely shadowed"

            // The guard is still registered (three replicas) and stands down.
            let storage = sp.GetRequiredService<IBlobStorage>()
            do! seedCensus storage "team-scale" 10

            match scaleValidators sp with
            | [ guard ] ->
                let! verdict = guard.Validate()
                Expect.equal verdict ConfigValidation.ValidationResult.Ok "the replacement is not the blob store"
            | other -> failtestf "expected one guard, got %d" other.Length
        }

        testCase "StoreImplementation under FeatureMode.Disabled changes nothing"
        <| fun _ ->
            let app = {
                ServerApp.empty with
                    Config = {
                        ServerConfig.defaults with
                            Stores = {
                                ServerConfig.defaults.Stores with
                                    FactStore = FeatureMode.Disabled
                            }
                    }
            }

            let after =
                FactsCompose.withOptions
                    {
                        FactsComposeOptions.defaults with
                            StoreImplementation =
                                Some(FactStoreReplacement.create "test" (fun _ -> failwith "never built"))
                    }
                    app

            Expect.isNone (ServerApp.serviceConfig after) "no registration"

        // The differential pack, self-bound: the enumerating blob path held
        // to the indexed-and-surfaced one. Proves the pack on every run.
        //
        // Timed against the slow-lane rule (a list
        // costing >= 10 s whose slowest case is >= 2 s) and LEFT in every
        // lane: five runs (Debug, a loaded shared machine, 2026-10-01) cost
        // 10.6 s cold, then 7.1, 7.6, 7.4 and 6.8 s over its 4 cases,
        // slowest case 3.5-6.7 s. It meets the per-case clause and misses
        // the list clause (median 7.4 s). Re-time before moving it.
        IFactStoreContract.differentialTests "BlobFactStore (index + surface)" blobReference blobIndexed

        // The migration's option, statement, export and
        // source-law checks.
        migrationOfflineTests

        // The series row read's pack, bound to the blob store with a
        // surface at every size; the live list binds this store to it.
        IFactSeriesRowReadContract.tests "BlobFactStore (metric surface)" (fun () ->
            let store =
                BlobFactStore.createWithSurface
                    (InMemoryBlobStorage.InMemoryBlobStorage())
                    (InMemoryEventStore.InMemoryEventStore())
                    None
                    (fun () -> DateTime.UtcNow)
                    FactSurfaceOptions.always

            {
                Store = store
                Rows =
                    match box store with
                    | :? IFactSeriesRowRead as rows -> rows
                    | _ -> failtest "the blob store does not offer the series row read"
                Scope = TestScope.resolved (newScope ())
            })
    ]

// ─── Live ────────────────────────────────────────────────────────────

[<Literal>]
let private TestTable = "toolup_facts_test"

let private liveOptions = {
    PostgresFactStoreOptions.defaults with
        Table = TestTable
}

/// A plan node's count named `name`, or zero where the node has none.
let internal planCount (node: JsonElement) (name: string) =
    match node.TryGetProperty name with
    | true, v -> v.GetInt64()
    | _ -> 0L

/// The rows a plan touched: every scan node's rows returned plus the rows
/// its filter or recheck discarded, times its loops — and whether any node
/// was a sequential scan. A scan of a sub-select's output, a function's or
/// a CTE's reads no table row, so it is not counted (the
/// population summary's UNION branches plan as sub-query scans).
let internal touchedRows (planJson: string) : int64 * bool =
    use doc = JsonDocument.Parse planJson
    let mutable touched = 0L
    let mutable sequential = false

    let rec walk (node: JsonElement) =
        let nodeType = node.GetProperty("Node Type").GetString()

        let readsTable =
            nodeType.Contains "Scan"
            && not (List.contains nodeType [ "Subquery Scan"; "Function Scan"; "CTE Scan" ])

        if readsTable then
            if nodeType = "Seq Scan" then
                sequential <- true

            let loops = max 1L (planCount node "Actual Loops")

            touched <-
                touched
                + loops
                  * (planCount node "Actual Rows"
                     + planCount node "Rows Removed by Filter"
                     + planCount node "Rows Removed by Index Recheck")

        match node.TryGetProperty "Plans" with
        | true, plans ->
            for child in plans.EnumerateArray() do
                walk child
        | _ -> ()

    for entry in doc.RootElement.EnumerateArray() do
        walk (entry.GetProperty "Plan")

    touched, sequential

/// The shared buffers a plan read, hit or read in: the root node's count,
/// which includes its children's. An index condition on a column after a
/// range drops entries the plan reports nowhere, so the rows a plan
/// touched can undercount the index it walked; the pages it read cannot.
/// A write's root also counts the pages its writes touched, so for a write
/// the count is its inputs': the nodes that found the rows it writes.
let internal buffersRead (planJson: string) : int64 =
    use doc = JsonDocument.Parse planJson

    let pages (node: JsonElement) =
        planCount node "Shared Hit Blocks" + planCount node "Shared Read Blocks"

    doc.RootElement.EnumerateArray()
    |> Seq.sumBy (fun entry ->
        let plan = entry.GetProperty "Plan"

        if plan.GetProperty("Node Type").GetString() = "ModifyTable" then
            plan.GetProperty("Plans").EnumerateArray() |> Seq.sumBy pages
        else
            pages plan)

/// The executed plan of a statement that takes the scope and the parameters
/// `bind` adds; rolled back, so a write changes nothing.
let internal explainBound (dataSource: NpgsqlDataSource) (scope: string) (sql: string) (bind: NpgsqlCommand -> unit) = async {
    use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
    use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

    use cmd =
        new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, conn, tx)

    cmd.Parameters.AddWithValue("scope", scope) |> ignore
    bind cmd
    let! plan = cmd.ExecuteScalarAsync() |> Async.AwaitTask
    do! tx.RollbackAsync() |> Async.AwaitTask
    return string plan
}

/// The executed plan of a statement that takes the scope and one text-array
/// parameter `name`, bound as the stores bind it.
let internal explainList
    (dataSource: NpgsqlDataSource)
    (scope: string)
    (sql: string)
    (name: string)
    (values: string list)
    =
    explainBound dataSource scope sql (fun cmd ->
        cmd.Parameters.Add(
            NpgsqlParameter(
                name,
                NpgsqlTypes.NpgsqlDbType.Array ||| NpgsqlTypes.NpgsqlDbType.Text,
                Value = Array.ofList values
            )
        )
        |> ignore)

/// The executed plan of a statement that takes the scope and one text
/// parameter `name`.
let internal explainOne (dataSource: NpgsqlDataSource) (scope: string) (sql: string) (name: string) (value: string) =
    explainBound dataSource scope sql (fun cmd -> cmd.Parameters.AddWithValue(name, value) |> ignore)

/// Every scan node of an executed plan as (node type, index
/// name), so a case can say WHICH index answered and whether it was
/// index-only.
let internal scanNodes (planJson: string) : (string * string) list =
    use doc = JsonDocument.Parse planJson
    let found = ResizeArray<string * string>()

    let rec walk (node: JsonElement) =
        let nodeType = node.GetProperty("Node Type").GetString()

        if nodeType.Contains "Scan" then
            let index =
                match node.TryGetProperty "Index Name" with
                | true, v -> v.GetString()
                | _ -> ""

            found.Add((nodeType, index))

        match node.TryGetProperty "Plans" with
        | true, plans ->
            for child in plans.EnumerateArray() do
                walk child
        | _ -> ()

    for entry in doc.RootElement.EnumerateArray() do
        walk (entry.GetProperty "Plan")

    List.ofSeq found


/// The rows every join of a plan compared and discarded (its "Rows Removed by
/// Join Filter"): a nested loop whose inner side is not probed by key pays
/// one comparison per pair of rows.
let internal joinFilterRows (planJson: string) : int64 =
    use doc = JsonDocument.Parse planJson

    let rec walk (node: JsonElement) : int64 =
        let children =
            match node.TryGetProperty "Plans" with
            | true, plans -> plans.EnumerateArray() |> Seq.sumBy walk
            | _ -> 0L

        planCount node "Rows Removed by Join Filter" + children

    doc.RootElement.EnumerateArray()
    |> Seq.sumBy (fun entry -> walk (entry.GetProperty "Plan"))

/// The index lists a probe by `index` may plan: a probe by the primary key
/// is the same probe through the citation index, keyed (scope, fact_id) too.
let internal byKey (table: string) (index: string) =
    if index = table + "_pkey" then
        [ [ index ]; [ Sql.citationIndexName table ] ]
    else
        [ [ index ] ]

/// What a plan of `statement` examined: the indexes it read, the rows its
/// scans touched, whether one was sequential, and the pages its scans read;
/// printed, so a failing case shows its plan's figures.
let internal planFigures (statement: string) (plan: string) =
    let indexes = scanNodes plan |> List.map snd |> List.filter (fun i -> i <> "")
    let rows, sequential = touchedRows plan
    let pages = buffersRead plan
    printfn "Unseen scope: the %s examined %d rows (%d buffers); indexes %A" statement rows pages indexes
    indexes, rows, sequential, pages

/// The population index cases: subjects x weekly periods of
/// one metric, so the latest week is one 52nd of the scope's history.
[<Literal>]
let private HistorySubjects = 400

[<Literal>]
let private HistoryWeeks = 52

let private historyWeek (w: int) : TemporalExtent =
    KernelFixtures.period
        (DateTime(2025, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(7.0 * float w))
        (DateTime(2025, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(7.0 * float (w + 1)))
        (Some(sprintf "W%02d" (w + 1)))

let private historyDraft (subject: int) (w: int) (tag: string) : FactDraft = {
    (draftFor (sprintf "h%04d" subject) "history" tag (decimal ((subject * 7 + w) % 1000))) with
        Period = historyWeek w
}

[<Literal>]
let private ScaleSubjects = 300_000

/// The windowed-read cases: periods counted in days from one start, so a
/// series of `WindowDays` daily periods is three years long.
let private WindowStart = DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc)

[<Literal>]
let private WindowDays = 1_095

[<Literal>]
let private WindowSubjects = 8

let private days (first: int) (count: int) : TemporalExtent =
    KernelFixtures.period (WindowStart.AddDays(float first)) (WindowStart.AddDays(float (first + count))) None

let private spanDraft (subject: string) (metric: string) (period: TemporalExtent) (tag: string) (value: decimal) = {
    draftFor subject metric tag value with
        Period = period
}

/// What `Trace` is told while `work` runs.
let private traced (work: unit -> 'T) : 'T * string list =
    let lines = ResizeArray<string>()

    let listener =
        { new Diagnostics.TraceListener() with
            member _.Write(message: string) =
                lock lines (fun () -> lines.Add message)

            member _.WriteLine(message: string) =
                lock lines (fun () -> lines.Add message)
        }

    Diagnostics.Trace.Listeners.Add listener |> ignore

    try
        let result = work ()
        result, List.ofSeq lines
    finally
        Diagnostics.Trace.Listeners.Remove listener
        listener.Dispose()

// ─── The aggregated population read ──────────────────────────────────
//
// The population read now answers its statistics and its top k in the
// database, and falls back to the member read when that answer would not
// be the shared pipeline's. The differential pack holds both paths to the
// blob store over its seed; these cases add the shapes that seed does not
// reach — a `FreshFor` staleness policy (the histogram restated as SQL),
// subjects with several members (the exact distinct-subject count behind
// the hash count), a canonical selector over a single-method population
// (the threshold pushed down after the in-snapshot method probe) and over
// a contested one (the member read), and a sum whose left-to-right
// `decimal` fold rounds (the member read, where the fold rounds).

let private steppedClock () : unit -> DateTime =
    let current = ref (DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))

    fun () ->
        let value = current.Value
        current.Value <- value.AddMinutes 1.0
        value

let private aggregateMetric (id: string) (staleness: StalenessPolicy) (canonical: string option) : MetricDefinition = {
    KernelFixtures.metric id id "count" "count" "N2" with
        Direction = HigherIsBetter
        Staleness = staleness
        CanonicalMethod = canonical
}

let private aggregateRegistry: IMetricRegistry =
    MetricRegistry.build [
        for definition in
            [
                aggregateMetric "footfall" (FreshFor 1800) None
                aggregateMetric "yield" UntilSuperseded (Some "computed:rollup")
                aggregateMetric "share" (FreshFor 2700) (Some "computed:rollup")
                aggregateMetric "precise" UntilSuperseded None
            ] do
            ({
                Module = "test"
                Definition = definition
            }
            : MetricRegistration)
    ] []

let private q3: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q3-2026")

let private aggregateDraft
    (path: string list)
    (metric: string)
    (period: TemporalExtent)
    (method': MethodRef)
    (value: FactValue)
    (inputHash: string)
    : FactDraft =
    {
        (draftFor "unused" metric inputHash 0m) with
            Subject = { Hierarchy = "geography"; Path = path }
            Value = value
            Period = period
            Method = method'
    }

let private rollup = Computed("rollup", "1", "p0")
let private estimator = Computed("estimator", "1", "p0")

/// Asserted one at a time, so both stores read the same clock sequence.
let private aggregateSeed: FactDraft list = [
    for i in 0..23 do
        let path = [ "north"; sprintf "s%02d" i ]
        let value = decimal i * 1.5m
        aggregateDraft path "footfall" q2 rollup (KernelFixtures.scalar value) (sprintf "f%d" i)

        if i % 3 = 0 then
            aggregateDraft path "footfall" q3 rollup (KernelFixtures.scalar (value + 0.25m)) (sprintf "f%d-q3" i)

        if i % 5 = 0 then
            aggregateDraft path "footfall" q2 estimator (KernelFixtures.scalar (value * 2m)) (sprintf "f%d-est" i)

        aggregateDraft path "yield" q2 rollup (KernelFixtures.scalar (decimal (i % 7))) (sprintf "y%d" i)
        aggregateDraft path "share" q2 rollup (KernelFixtures.scalar (decimal i / 4m)) (sprintf "s%d" i)

    // Equal values at two scales, a non-comparable member, supersessions.
    aggregateDraft [ "north"; "tie-a" ] "footfall" q2 rollup (KernelFixtures.scalar 12.0m) "tie-a"
    aggregateDraft [ "north"; "tie-b" ] "footfall" q2 rollup (KernelFixtures.scalar 12.00m) "tie-b"
    aggregateDraft [ "north"; "gap" ] "footfall" q2 rollup (Absent "not measured") "gap"
    aggregateDraft [ "north"; "s04" ] "footfall" q2 rollup (KernelFixtures.scalar 40m) "f4-v2"
    aggregateDraft [ "north"; "s07" ] "yield" q2 rollup (KernelFixtures.scalar 9m) "y7-v2"
    // The one competitor that makes `share` a contested population.
    aggregateDraft [ "north"; "s02" ] "share" q2 estimator (KernelFixtures.scalar 99m) "s2-est"
    // Twenty copies of a value whose left-to-right decimal sum rounds
    // differently from the exact sum (20.000...001 against 20.000...002),
    // far enough that the two means differ too (1 against 1.000...001).
    for i in 0..19 do
        aggregateDraft
            [ "north"; sprintf "p%02d" i ]
            "precise"
            q2
            rollup
            (KernelFixtures.scalar 1.0000000000000000000000000001m)
            (sprintf "p%d" i)
    aggregateDraft [ "north"; "s09" ] "footfall" q2 rollup (KernelFixtures.scalar 3m) "f9-v2"
]

let private aggregateQueries (instants: DateTime list) : (string * PopulationQuery) list = [
    for metric in [ "footfall"; "yield"; "share"; "precise" ] do
        for ordering in [ Descending; Ascending ] do
            for threshold in [ None; Some(AtLeast 5m); Some(Between(3m, 12m)) ] do
                for methods in [ CanonicalMethodOnly; AllCompetingMethods ] do
                    for period in [ None; Some q2 ] do
                        for topK in [ 3; 50 ] do
                            for asOf in None :: (instants |> List.map Some) do
                                let query = {
                                    PopulationQuery.create (MetricRef metric) "geography" with
                                        Ordering = ordering
                                        Threshold = threshold
                                        Methods = methods
                                        PeriodOverlaps = period
                                        TopK = topK
                                        Level = Some 2
                                        AsOf = asOf
                                }

                                sprintf
                                    "%s %A %A %A %A top-%d as of %A"
                                    metric
                                    ordering
                                    threshold
                                    methods
                                    period
                                    topK
                                    asOf,
                                query
]

let private aggregateTests
    (reference: IMetricRegistry option -> (unit -> DateTime) -> IFactStoreContract.FactStoreAtRest)
    (candidate: IMetricRegistry option -> (unit -> DateTime) -> IFactStoreContract.FactStoreAtRest)
    =
    testCaseAsync "Phase 940 — every aggregated population shape answers as the blob store does"
    <| async {
        let expected = reference (Some aggregateRegistry) (steppedClock ())
        let expectedStore, expectedScope = expected.Target, expected.TargetScope
        let actual = candidate (Some aggregateRegistry) (steppedClock ())
        let actualStore, actualScope = actual.Target, actual.TargetScope
        let written = ResizeArray<Fact>()

        for draft in aggregateSeed do
            let! expected = expectedStore.Assert(TestScope.resolved expectedScope, draft)
            let! actual = actualStore.Assert(TestScope.resolved actualScope, draft)
            Expect.equal actual expected "both stores wrote the same fact"

            match actual with
            | Ok f -> written.Add f
            | Error e -> failtestf "seed refused: %s" (FactStoreError.describe e)

        // Instants inside the seed, so a replay sees earlier heads, a
        // superseded predecessor and a freshness window part-elapsed.
        let instants = [ written[20].AsOf; written[70].AsOf ] |> List.map Instant.toDateTime
        let mutable freshAndStale = false

        for label, query in aggregateQueries instants do
            let! expected = expectedStore.QueryPopulation(TestScope.resolved expectedScope, query)
            let! actual = actualStore.QueryPopulation(TestScope.resolved actualScope, query)
            Expect.equal actual expected (sprintf "population '%s' answers identically" label)

            match actual with
            | Ok r when r.Stats.Freshness.FreshCount > 0 && r.Stats.Freshness.StaleCount > 0 -> freshAndStale <- true
            | _ -> ()

        // Verify the probe: the freshness cases must have split the
        // population, or the histogram was never really tested.
        Expect.isTrue freshAndStale "some population was part fresh and part stale"

        let precise = {
            PopulationQuery.create (MetricRef "precise") "geography" with
                Ordering = Descending
        }

        match! actualStore.QueryPopulation(TestScope.resolved actualScope, precise) with
        | Ok r ->
            Expect.equal r.Stats.ComparableCount 20 "the twenty precise members"
            // The fold's rounded sum over twenty, not the exact one's.
            Expect.equal
                r.Stats.Mean
                (Some(20.000000000000000000000000001m / 20m))
                "the mean is the left-to-right decimal fold's"
        | Error e -> failtestf "precise refused: %s" (FactStoreError.describe e)
    }

/// `period` an hour earlier at both ends: the period a machine an hour ahead
/// of UTC read for the same instants.
let private hourEarlier (period: TemporalExtent) : TemporalExtent = {
    period with
        From = KernelFixtures.instant ((Instant.toDateTime period.From).AddHours -1.0)
        To = KernelFixtures.instant ((Instant.toDateTime period.To).AddHours -1.0)
}

let private migrationLiveTests (dataSource: NpgsqlDataSource) =
    let targetOn (table: string) (events: IEventStore) =
        usedStore
            dataSource
            {
                PostgresFactStoreOptions.defaults with
                    Table = table
            }
            events
            None
            (fun () -> DateTime.UtcNow)

    let scalar (sql: string) (bind: NpgsqlCommand -> unit) = async {
        use cmd = dataSource.CreateCommand sql
        bind cmd
        let! v = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return v
    }

    let execute (sql: string) (bind: NpgsqlCommand -> unit) = async {
        use cmd = dataSource.CreateCommand sql
        bind cmd
        let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return n
    }

    let rowsOf (table: string) (scope: string) = async {
        use cmd =
            dataSource.CreateCommand(
                sprintf
                    "SELECT fact_id, lineage_hash, as_of_ticks, coalesce(supersedes, ''), is_head, payload FROM %s WHERE scope = @scope ORDER BY fact_id"
                    table
            )

        cmd.Parameters.AddWithValue("scope", scope) |> ignore
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<string>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                rows.Add(
                    String.concat "|" [
                        reader.GetString 0
                        reader.GetString 1
                        string (reader.GetInt64 2)
                        reader.GetString 3
                        string (reader.GetBoolean 4)
                        reader.GetString 5
                    ]
                )

                return! loop ()
        }

        do! loop ()
        return List.ofSeq rows
    }

    let bindScope (scope: string) (cmd: NpgsqlCommand) =
        cmd.Parameters.AddWithValue("scope", scope) |> ignore

    let options = {
        FactStoreMigrationOptions.defaults with
            PageSize = 100
    }

    testList "Phase 941 — FactStoreMigration (live)" [

        testCaseAsync "a copy through Assert answers AsOf reads differently from the source (pinned red)"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let! export = source.ExportScope scope

            // The Assert copy: the target's own clock, a month later.
            let later = ref (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))

            let asserted =
                usedStore dataSource liveOptions (InMemoryEventStore.InMemoryEventStore()) None (fun () ->
                    later.Value <- later.Value.AddMinutes 1.0
                    later.Value)

            for f in byTransactionTime export.Facts do
                match! (asserted :> IFactStore).Assert(TestScope.resolved scope, draftOf f) with
                | Ok copy -> Expect.equal copy.FactId f.FactId "the content address survives an Assert copy"
                | Error e -> failtestf "assert copy refused: %s" (FactStoreError.describe e)

            // Between the first and second versions of every chain.
            let t = (byTransactionTime export.Facts |> List.item 199).AsOf
            let! onSource = visibleIds (source :> IFactStore) scope t
            let! onCopy = visibleIds (asserted :> IFactStore) scope t
            Expect.hasLength onSource 200 "the source knew the first versions at t"
            Expect.notEqual onCopy onSource "the Assert copy answers the AsOf read differently"

            let! report = FactStoreMigration.verify source asserted options [ scope ]
            Expect.isFalse report.Passed "the verification refuses the Assert copy"
            Expect.equal (FactStoreMigration.exitCode report) 1 "a non-zero exit"

            let columns =
                report.Scopes.Head.Differences
                |> List.choose (function
                    | ColumnDiffers(_, column, _, _) -> Some column
                    | _ -> None)
                |> List.distinct
                |> List.sort

            Expect.equal columns [ "as_of_ticks"; "payload" ] "every row's transaction time moved"
        }

        testCaseAsync "the migration writes the original rows, every AsOf read matches, and audit is one record"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log

            let! report = FactStoreMigration.migrate source target log options [ scope ]
            let s = report.Scopes.Head
            Expect.equal s.Outcome Verified (FactStoreMigration.render report)
            Expect.isTrue report.Passed "the report passes"
            Expect.equal (FactStoreMigration.exitCode report) 0 "a zero exit"
            Expect.equal s.SourceFacts MigrationSeedFacts "every source fact"
            Expect.equal s.Inserted MigrationSeedFacts "every fact written once"
            Expect.equal s.TargetFacts MigrationSeedFacts "every row on the target"
            Expect.equal s.Lineages 320 "200 revenue, 20 estimator and 100 visits lineages"
            Expect.equal s.Heads 320 "one head per lineage"

            // Independently of the verification: every distinct transaction
            // time of the source, read on both sides.
            let! export = source.ExportScope scope

            for t in export.Facts |> List.map _.AsOf |> List.distinct do
                let! onSource = visibleIds (source :> IFactStore) scope t
                let! onTarget = visibleIds (target :> IFactStore) scope t
                Expect.equal onTarget onSource (sprintf "the AsOf read at %s matches" (Instant.toWire t))

            let! doubled =
                scalar
                    (sprintf
                        "SELECT count(*) FROM (SELECT lineage_hash FROM %s WHERE scope = @scope AND is_head GROUP BY lineage_hash HAVING count(*) > 1) d"
                        TestTable)
                    (bindScope scope)

            Expect.equal (Convert.ToInt64 doubled) 0L "one current head per lineage"

            let! kinds = migrationEvents log scope
            Expect.equal kinds [ FactStoreMigration.MigratedType ] "one migration record and no per-fact event"

            let! rows = (log :> IEventStore).ReadBySource(scope, FactEvents.SourceModule)

            let payload =
                JsonSerializer.Deserialize<FactStoreMigratedEvent>(
                    rows.Head.Payload,
                    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                )

            Expect.equal payload.Verification "verified" "the verification result is recorded"
            Expect.equal payload.SourceFacts MigrationSeedFacts "the counts are recorded"
            Expect.equal payload.Target ("postgres:" + TestTable) "the target is named"

            // A second run over the same source does nothing.
            let! again = FactStoreMigration.migrate source target log options [ scope ]
            Expect.equal again.Scopes.Head.Outcome AlreadyVerified "a verified scope is skipped"
            let! kinds = migrationEvents log scope
            Expect.hasLength kinds 1 "a skipped scope adds no audit record"
        }

        testCaseAsync "an interrupted migration resumes to the uninterrupted result; a replayed page writes nothing"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let whole = targetOn "toolup_facts_migration_whole" log
            let resumed = targetOn TestTable log

            let! uninterrupted = FactStoreMigration.migrate source whole log options [ scope ]
            Expect.isTrue uninterrupted.Passed "the uninterrupted run verifies"

            // Interrupt the second run on its last page: a planted row
            // already heads the lineage of the last fact written, so that
            // page's insert fails and rolls back.
            let! export = source.ExportScope scope
            let last = byTransactionTime export.Facts |> List.last

            let! lineage =
                scalar
                    "SELECT lineage_hash FROM toolup_facts_migration_whole WHERE scope = @scope AND fact_id = @id"
                    (fun cmd ->
                        bindScope scope cmd
                        cmd.Parameters.AddWithValue("id", last.FactId) |> ignore)

            let plant =
                sprintf
                    "INSERT INTO %s (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload) VALUES (@scope, 'planted', 'geography', ARRAY['planted'], 'revenue', 0, 0, 'planted', @lineage, 0, now(), NULL, true, NULL, '{}')"
                    TestTable

            let! _ =
                execute plant (fun cmd ->
                    bindScope scope cmd
                    cmd.Parameters.AddWithValue("lineage", string lineage) |> ignore)

            let! interrupted = FactStoreMigration.migrate source resumed log options [ scope ]
            let first = interrupted.Scopes.Head

            match first.Outcome with
            | CopyFailed _ -> ()
            | other -> failtestf "the interrupted run should fail its last page, not %A" other

            Expect.equal first.Inserted 600 "six pages committed before the interruption"

            let! _ =
                execute
                    (sprintf "DELETE FROM %s WHERE scope = @scope AND fact_id = 'planted'" TestTable)
                    (bindScope scope)

            let! second = FactStoreMigration.migrate source resumed log options [ scope ]
            let s = second.Scopes.Head
            Expect.equal s.Outcome Verified (FactStoreMigration.render second)
            Expect.equal s.ResumedFrom 600 "the second run continued after the last committed page"
            Expect.equal s.Inserted 20 "and wrote only the rest"

            let! wholeRows = rowsOf "toolup_facts_migration_whole" scope
            let! resumedRows = rowsOf TestTable scope
            Expect.equal resumedRows wholeRows "the resumed rows are the uninterrupted rows, byte for byte"

            // Forget the progress: every page is replayed, and writes nothing.
            let! _ = execute (sprintf "DELETE FROM %s_migration WHERE scope = @scope" TestTable) (bindScope scope)
            let! replay = FactStoreMigration.migrate source resumed log options [ scope ]
            let r = replay.Scopes.Head
            Expect.equal r.Outcome Verified "the replay verifies"
            Expect.equal r.ResumedFrom 0 "the replay started from the first page"
            Expect.equal r.Inserted 0 "a replayed row is a no-op by content address"
            let! afterReplay = rowsOf TestTable scope
            Expect.equal afterReplay wholeRows "no row was duplicated or changed"

            let! kinds = migrationEvents log scope
            Expect.hasLength kinds 4 "one record per scope per run: whole, interrupted, resumed, replayed"
        }

        testCaseAsync "the verification fails loudly on planted differences, naming each fact"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log
            let! migrated = FactStoreMigration.migrate source target log options [ scope ]
            Expect.isTrue migrated.Passed "the clean copy verifies"

            let! export = source.ExportScope scope
            let facts = byTransactionTime export.Facts

            let superseded =
                facts
                |> List.find (fun f -> facts |> List.exists (fun g -> g.Supersedes = Some f.FactId))

            let moved = facts |> List.find (fun f -> f.Metric = MetricRef "visits")

            let lone =
                facts
                |> List.findBack (fun f -> f.Metric = MetricRef "visits" && f.FactId <> moved.FactId)

            let one (sql: string) (id: string) =
                execute (sql.Replace("{table}", TestTable)) (fun cmd ->
                    bindScope scope cmd
                    cmd.Parameters.AddWithValue("id", id) |> ignore)

            let! _ = one "DELETE FROM {table} WHERE scope = @scope AND fact_id = @id" superseded.FactId

            let! _ =
                one
                    "UPDATE {table} SET as_of_ticks = as_of_ticks + 1 WHERE scope = @scope AND fact_id = @id"
                    moved.FactId

            let! _ = one "UPDATE {table} SET is_head = false WHERE scope = @scope AND fact_id = @id" lone.FactId

            let! report = FactStoreMigration.verify source target options [ scope ]
            let s = report.Scopes.Head
            Expect.equal s.Outcome VerificationFailed "the verification fails"
            Expect.equal (FactStoreMigration.exitCode report) 1 "a non-zero exit"
            Expect.contains s.Differences (MissingOnTarget superseded.FactId) "the deleted row is named"

            Expect.contains
                s.Differences
                (ColumnDiffers(moved.FactId, "as_of_ticks", string moved.AsOf.Ticks, string (moved.AsOf.Ticks + 1L)))
                "the moved transaction time is named"

            Expect.contains s.Differences (HeadDiffers(lone.FactId, true, false)) "the cleared head is named"

            Expect.isTrue
                (s.Differences
                 |> List.exists (function
                     | AsOfReadDiffers(_, id, true) -> id = lone.FactId
                     | _ -> false))
                "the cleared head's AsOf read differs too"

            let text = FactStoreMigration.render report

            for id in [ superseded.FactId; moved.FactId; lone.FactId ] do
                Expect.stringContains text id "the rendered report names the fact"
        }

        testCaseAsync "a source with an unreadable blob is refused, named, and migrates only when allowed"
        <| async {
            let source, storage = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let! _ = storage.Upload(scope, "_facts/garbage.json", Encoding.UTF8.GetBytes "{ not json")
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log

            let! refused = FactStoreMigration.migrate source target log options [ scope ]
            let s = refused.Scopes.Head
            Expect.equal s.Outcome SourceRefused "the scope is refused"

            Expect.isTrue
                (s.Differences
                 |> List.exists (function
                     | UnreadableSource(blob, _) -> blob = "_facts/garbage.json"
                     | _ -> false))
                "the blob is named"

            let! written = scalar (sprintf "SELECT count(*) FROM %s WHERE scope = @scope" TestTable) (bindScope scope)
            Expect.equal (Convert.ToInt64 written) 0L "nothing was written"

            let! allowed =
                FactStoreMigration.migrate
                    source
                    target
                    log
                    {
                        options with
                            AllowUnreadableSource = true
                    }
                    [ scope ]

            Expect.equal allowed.Scopes.Head.Outcome Verified "the operator's decision migrates the readable facts"
            let! kinds = migrationEvents log scope
            Expect.hasLength kinds 2 "a record for the refusal and one for the migration"
        }

        // A scope is read and verified whole, so one over the
        // bound is refused before any fact is read, by count and bound.
        testCaseAsync
            "a scope above MaxScopeFacts is refused by name before it is read, and migrates under a raised bound"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log
            let bounded = { options with MaxScopeFacts = 100 }

            let! refused = FactStoreMigration.migrate source target log bounded [ scope ]
            let s = refused.Scopes.Head
            Expect.equal s.Outcome SourceRefused "the scope is refused"

            Expect.equal
                s.Differences
                [ ScopeExceedsBound(MigrationSeedFacts, 100) ]
                "naming the scope's fact count and the bound"

            Expect.stringContains (FactStoreMigration.render refused) "MaxScopeFacts" "the report names the option"
            Expect.equal (FactStoreMigration.exitCode refused) 1 "a non-zero exit"

            let! written = scalar (sprintf "SELECT count(*) FROM %s WHERE scope = @scope" TestTable) (bindScope scope)
            Expect.equal (Convert.ToInt64 written) 0L "nothing was written"

            let! checkedOnly = FactStoreMigration.verify source target bounded [ scope ]
            Expect.equal checkedOnly.Scopes.Head.Outcome SourceRefused "verify refuses the same scope"

            let! raised =
                FactStoreMigration.migrate
                    source
                    target
                    log
                    {
                        options with
                            MaxScopeFacts = MigrationSeedFacts
                    }
                    [ scope ]

            Expect.equal raised.Scopes.Head.Outcome Verified "a scope at the bound migrates"
        }

        testCaseAsync "a row's lineage hash is the hash of the fact it stores, whatever the period's kind"
        <| async {
            let scope = newScope ()
            let target = targetOn TestTable (InMemoryEventStore.InMemoryEventStore())

            // A Local period is written as its UTC instant, so it reads back
            // as Utc: its kind changes on the round trip. An Unspecified
            // period is read as UTC on every machine.
            let utc = q2
            let from, until = Instant.toDateTime q2.From, Instant.toDateTime q2.To

            let local =
                KernelFixtures.period (from.ToLocalTime()) (until.ToLocalTime()) q2.Label

            let unspecified =
                KernelFixtures.period
                    (DateTime.SpecifyKind(from, DateTimeKind.Unspecified))
                    (DateTime.SpecifyKind(until, DateTimeKind.Unspecified))
                    q2.Label

            for member', period in [ "local", local; "unspecified", unspecified ] do
                let draft = {
                    draftFor member' "revenue" "k1" 1m with
                        Period = period
                }

                match! (target :> IFactStore).Assert(TestScope.resolved scope, draft) with
                | Error e -> failtestf "assert refused: %s" (FactStoreError.describe e)
                | Ok f ->
                    let! stored =
                        scalar
                            (sprintf "SELECT lineage_hash FROM %s WHERE scope = @scope AND fact_id = @id" TestTable)
                            (fun cmd ->
                                bindScope scope cmd
                                cmd.Parameters.AddWithValue("id", f.FactId) |> ignore)

                    let expected = FactLineage.digestOf draft.Subject draft.Metric utc draft.Method

                    Expect.equal
                        (string stored)
                        expected
                        (sprintf "the %s period's row hashes as its UTC instant" member')
        }

        testCaseAsync
            "the verification recomputes each lineage hash from the stored row, so one keyed an hour off fails"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log
            let! migrated = FactStoreMigration.migrate source target log options [ scope ]
            Expect.isTrue migrated.Passed "the clean copy verifies"

            let! export = source.ExportScope scope
            let f = export.Facts |> List.find (fun f -> f.Metric = MetricRef "visits")

            let correct = Fact.lineageDigest f

            // The key a machine an hour ahead of UTC computed for the same fact.
            let shifted = Fact.lineageDigest { f with Period = hourEarlier f.Period }

            let! _ =
                execute
                    (sprintf
                        "UPDATE %s SET lineage_hash = @shifted WHERE scope = @scope AND lineage_hash = @correct"
                        TestTable)
                    (fun cmd ->
                        bindScope scope cmd
                        cmd.Parameters.AddWithValue("shifted", shifted) |> ignore
                        cmd.Parameters.AddWithValue("correct", correct) |> ignore)

            let! report = FactStoreMigration.verify source target options [ scope ]
            let s = report.Scopes.Head
            Expect.equal s.Outcome VerificationFailed "the verification fails"

            Expect.contains
                s.Differences
                (ColumnDiffers(f.FactId, "lineage_hash", correct, shifted))
                "the shifted lineage hash is named against the recomputed one"
        }

        testCaseAsync "--ids moves lineage hashes keyed an hour off back onto the recomputed ones, once"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log
            let! migrated = FactStoreMigration.migrate source target log options [ scope ]
            Expect.isTrue migrated.Passed "the clean copy verifies"

            // Every lineage keyed as a machine an hour ahead of UTC would have.
            let! export = source.ExportScope scope

            let lineages =
                export.Facts
                |> List.map (fun f -> Fact.lineageDigest f, Fact.lineageDigest { f with Period = hourEarlier f.Period })
                |> List.distinct

            for correct, shifted in lineages do
                let! _ =
                    execute
                        (sprintf
                            "UPDATE %s SET lineage_hash = @shifted WHERE scope = @scope AND lineage_hash = @correct"
                            TestTable)
                        (fun cmd ->
                            bindScope scope cmd
                            cmd.Parameters.AddWithValue("shifted", shifted) |> ignore
                            cmd.Parameters.AddWithValue("correct", correct) |> ignore)

                ()

            let! broken = FactStoreMigration.verify source target options [ scope ]
            Expect.isFalse broken.Passed "the shifted copy does not verify"

            let request (dryRun: bool) = {
                Mode = FactsMigrateMode.Ids dryRun
                Scopes = FactsMigrateScopes.Named [ scope ]
                Options = options
            }

            let! planned, plannedCode = FactsMigrateTask.run source (Some target) log (request true) [ scope ]
            Expect.equal plannedCode 0 planned

            Expect.stringContains
                planned
                (sprintf "would move the lineage hash of %d rows in %d lineages" MigrationSeedFacts lineages.Length)
                "the dry run plans every row"

            let! still = FactStoreMigration.verify source target options [ scope ]
            Expect.isFalse still.Passed "the dry run wrote nothing"

            let! moved, movedCode = FactsMigrateTask.run source (Some target) log (request false) [ scope ]
            Expect.equal movedCode 0 moved

            Expect.stringContains
                moved
                (sprintf "moved the lineage hash of %d rows in %d lineages" MigrationSeedFacts lineages.Length)
                "every row moved"

            let! repaired = FactStoreMigration.verify source target options [ scope ]
            Expect.isTrue repaired.Passed (FactStoreMigration.render repaired)

            let! again, againCode = FactsMigrateTask.run source (Some target) log (request false) [ scope ]
            Expect.equal againCode 0 again
            Expect.stringContains again "moved the lineage hash of 0 rows in 0 lineages" "a second run plans nothing"
        }

        testCaseAsync "a re-key that would merge two stored lineages is refused and writes nothing"
        <| async {
            let source, _ = blobSource ()
            let scope = newScope ()
            do! migrationSeed source scope
            let log = InMemoryEventStore.InMemoryEventStore()
            let target = targetOn TestTable log
            let! migrated = FactStoreMigration.migrate source target log options [ scope ]
            Expect.isTrue migrated.Passed "the clean copy verifies"

            // One lineage stored under two hashes: a superseded version moved
            // off its head's hash. Re-keying it would merge it into the
            // lineage its head already holds.
            let! export = source.ExportScope scope

            let superseded =
                export.Facts
                |> List.find (fun f -> export.Facts |> List.exists (fun g -> g.Supersedes = Some f.FactId))

            let! _ =
                execute
                    (sprintf "UPDATE %s SET lineage_hash = 'stale' WHERE scope = @scope AND fact_id = @id" TestTable)
                    (fun cmd ->
                        bindScope scope cmd
                        cmd.Parameters.AddWithValue("id", superseded.FactId) |> ignore)

            let! before = rowsOf TestTable scope

            let request = {
                Mode = FactsMigrateMode.Ids false
                Scopes = FactsMigrateScopes.Named [ scope ]
                Options = options
            }

            let! text, code = FactsMigrateTask.run source (Some target) log request [ scope ]
            Expect.equal code 1 text
            Expect.stringContains text "postgres lineages REFUSED" "the refusal is named"
            Expect.stringContains text "would merge two stored lineages" "the refusal says why"
            let! after = rowsOf TestTable scope
            Expect.equal after before "nothing was written"
        }
    ]

// ─── The browse series read over the store ───────────────────────────
//
// A daily table of one scalar column under one sku, written through the
// table writer as a deployment writes it, and read through the browse's
// series read with the platform's disclosure gate.

let private dailyStart = DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)

let private dailyTable: FactTableDefinition = {
    Id = "daily-close"
    SchemaVersion = 1
    Hierarchy = "products"
    Level = "sku"
    Columns = [ FactTableDefinition.column "close" FactTableValueShape.Scalar ]
    PeriodGrain = FactTablePeriodGrain.Day
    ProducingOperation = "close-rollup"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = FactTableHistoryMode.Replace
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

let private dailyRegistry: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "prices"
            Definition = KernelFixtures.metric "close" "close" "count" "count" ""
        }
    ] [
        {
            SubjectRegistration.Module = "prices"
            Definition = {
                Id = "products"
                Name = "Products"
                Levels = [ "brand"; "sku" ]
                Calendar = None
            }
        }
    ]

let private dailyTables: IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "prices"
            Definition = dailyTable
        }
    ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

/// The day `i` days after `dailyStart`, labelled as the writer labels it.
let private day (i: int) : TemporalExtent =
    let from = dailyStart.AddDays(float i)
    KernelFixtures.period from (from.AddDays 1.0) (Some(from.ToString("yyyy-MM-dd")))

/// The close of `sku` on each of `days`, valued by `value`.
let private dailyRows (sku: string) (days: int list) (value: int -> decimal) : FactTableRow list = [
    for i in days ->
        {
            Subject = [ "acme"; sku ]
            Period = day i
            Values = Map.ofList [ "close", KernelFixtures.scalar (value i) ]
        }
]

/// One committed run of `rows` through `writer`.
let private writeDaily (writer: IFactTableWriter) (scope: ResolvedScope) (rows: FactTableRow list) = async {
    match! writer.OpenRun(scope, dailyTable.Id) with
    | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
    | Ok opened ->
        match! writer.WriteRows(scope, opened.RunId, rows) with
        | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)
        | Ok _ ->
            match! writer.Commit(scope, opened.RunId) with
            | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
            | Ok _ -> ()
}

/// The browse's series read of the last `points` days of `days` days.
let private lastDays (days: int) (points: int) : FactSeriesQuery = {
    TableId = dailyTable.Id
    Metric = "close"
    SubjectPrefix = []
    SubjectLevel = None
    PeriodFrom = dailyStart.AddDays(float (days - points))
    PeriodTo = dailyStart.AddDays(float days)
    MaxPoints = FactBrowseApi.MaxSeriesPoints
    View = None
    Grain = None
}

/// The browse dependencies over `store`, with the platform's gate.
let private dailyDeps (store: IFactStore) (events: IEventStore) (clock: unit -> DateTime) =
    let writer =
        DefaultFactTableWriter.createWithClock
            store
            (InMemoryBlobStorage.InMemoryBlobStorage())
            events
            dailyTables
            (Some dailyRegistry)
            clock

    writer,
    ({
        Tables = dailyTables
        Writer = Some writer
        Store = store
        Gate = FactDisclosureGate(store, events)
        Registry = Some dailyRegistry
        Clock = clock
        Views = None
    }
    : FactBrowseHandler.FactBrowseDeps)

/// The store's row read, or a failed case where it offers none.
let private rowReadOf (store: PostgresFactStore) : IFactSeriesRowRead =
    match box store with
    | :? IFactSeriesRowRead as rows -> rows
    | _ -> failtest "the store does not answer the series read as rows"

/// The platform's gate, in its held and row forms, withholding one more fact
/// id, and counting the row-form checks.
type private WithholdingGate(inner: FactDisclosureGate, withheld: string) =
    let mutable rowChecks = 0

    let overlay (verdicts: Map<string, FactDisclosureVerdict>) =
        verdicts
        |> Map.map (fun id v -> if id = withheld then FactNotDisclosable "licence-x" else v)

    member _.RowChecks = rowChecks

    interface IHeldFactDisclosureGate with
        member _.CheckHeld(scope, principal, surface, factIds, held) = async {
            let! verdicts = (inner :> IHeldFactDisclosureGate).CheckHeld(scope, principal, surface, factIds, held)
            return overlay verdicts
        }

    interface IHeldFactRowDisclosureGate with
        member _.CheckHeldRows(scope, principal, surface, factIds, held) = async {
            rowChecks <- rowChecks + 1

            let! verdicts =
                (inner :> IHeldFactRowDisclosureGate).CheckHeldRows(scope, principal, surface, factIds, held)

            return overlay verdicts
        }

module Harness = ToolUp.Platform.Tests.InProcess.DelegateFactHarness

/// The delegated `sku-sales` table of `storage`, over `inner`.
let private delegatedOver (inner: IFactStore) (storage: IBlobStorage) : IFactStore =
    DelegatedFactStore.create
        inner
        storage
        (Expect.wantOk
            (DelegateFacts.resolve
                (Harness.tablesFor FactTableHistoryMode.Replace DelegateFact.Destination)
                (Some Harness.registry)
                [ "sku-sales" ])
            "the delegate resolves")
        (Some Harness.registry)
        (fun () -> DateTime.UtcNow)

/// The ancestry read over a schema without its indexes, over rows and nodes that
/// other hands wrote, moved or deleted, and over text it cannot read. Each such
/// state answers `None`, so the gate reads the whole index, or an ancestry with
/// every producer in it.
let private taintAncestryLive (dataSource: NpgsqlDataSource) =
    let table = TestTable + "_ancestry"

    let execute (sql: string) = async {
        use cmd = dataSource.CreateCommand sql
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        ()
    }

    let count (sql: string) = async {
        use cmd = dataSource.CreateCommand("SELECT count(*) FROM " + sql)
        let! n = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return unbox<int64> n
    }

    let opened (mode: PostgresFactSchemaMode) =
        usedStore
            dataSource
            {
                liveOptions with
                    Table = table
                    SchemaMode = mode
            }
            (InMemoryEventStore.InMemoryEventStore())
            None
            (fun () -> DateTime.UtcNow)

    let drop = execute $"DROP TABLE IF EXISTS {table}, {table}_taint CASCADE"

    let restricted: FactDraft = {
        draftFor "uk" "raw" "dov-in" 1m with
            Value = Series(HostKey "dov-raw", None)
            Disclosure = Restricted "licensed"
    }

    let derived = draftFor "uk" "derived" "dov-raw" 2m
    let further = draftFor "uk" "further" "dov-further" 3m

    /// The most rows, facts and versions together, an ancestry is answered in: the
    /// figure the migration page states.
    let rowBound = 10_000

    let producedIndexes = [ table + "_prod_idx"; table + "_taint_prod_idx" ]

    /// The drafts written one by one, and the facts they became.
    let writeAll (target: PostgresFactStore) (scope: string) (drafts: FactDraft list) =
        drafts
        |> List.map (fun draft -> async {
            let! written = (target :> IFactStore).Assert(TestScope.resolved scope, draft)
            return Expect.wantOk written "written"
        })
        |> Async.Sequential

    /// A second producer of the version the first produced.
    let second = {
        restricted with
            Subject = {
                restricted.Subject with
                    Path = [ "de" ]
            }
            Disclosure = Restricted "licensed-b"
    }

    /// The three facts of one scope: a restricted producer, a fact derived
    /// from what it produced, and one derived from that fact by name.
    let seed (target: PostgresFactStore) (scope: string) = async {
        let write draft = async {
            let! written = (target :> IFactStore).Assert(TestScope.resolved scope, draft)
            return (Expect.wantOk written "seed").FactId
        }

        let! producer = write restricted
        let! middle = write derived

        let! last =
            write {
                further with
                    Evidence = {
                        further.Evidence with
                            InputHashes = [ FactInput.ofFactId middle ]
                    }
            }

        return producer, middle, last
    }

    let whole (target: PostgresFactStore) (scope: string) =
        (target :> IDisclosureTaintIndexSource).ReadTaintIndex(TestScope.resolved scope)

    let ancestry (target: PostgresFactStore) (scope: string) (factId: string) =
        (target :> IDisclosureTaintAncestrySource).ReadTaintAncestry(TestScope.resolved scope, [ factId ], [])

    let heldIds (answer: DisclosureTaintIndex option) =
        answer |> Option.map DisclosureTaintIndex.factIds

    /// `break'` done to a settled scope: the read must refuse to answer, the
    /// whole index must still be right, and the read after it must answer.
    let refusesThenHeals (what: string) (break': string -> string * string * string -> Async<unit>) =
        testCaseAsync $"{what}: not answered, and answered again after one whole-index read"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let! (producer, middle, last) as ids = seed target scope
            let! before = whole target scope
            let all = Some(Set [ producer; middle; last ])
            let! settled = ancestry target scope last
            Expect.equal (heldIds settled) all "the settled scope answers all three"

            do! break' scope ids
            let! refused = ancestry target scope last
            Expect.isNone refused "it cannot be shown complete"

            let! after = whole target scope

            for factId in [ producer; middle; last ] do
                Expect.equal
                    (DisclosureTaintIndex.tryNode factId after)
                    (DisclosureTaintIndex.tryNode factId before)
                    "the whole index is as it was"

            let! healed = ancestry target scope last
            Expect.isTrue (Set.isSubset all.Value (heldIds healed).Value) "and the ancestry is whole again"
            do! drop
        }

    testList "the taint ancestry over rows the store did not write as they are" [

        testCaseAsync "a table an earlier release wrote answers as a fresh one, without a whole-index read"
        <| async {
            do! drop

            // The schema and the rows of the release before the indexes.
            for statement in Sql.migration table @ Sql.rowColumns table do
                do! execute statement

            let old = opened VerifyOnly
            let scope = newScope ()
            let! _, _, last = seed old scope
            let! unprovisioned = ancestry old scope last
            Expect.isNone unprovisioned "without the indexes the ancestry is not answered"
            let! wholeOld = whole old scope
            Expect.hasLength (Map.toList wholeOld.Nodes) 3 "and the whole index is read as before"

            let upgraded = opened AutoMigrate
            let! migrated = ancestry upgraded scope last

            let freshScope = newScope ()
            let! _, _, freshLast = seed upgraded freshScope
            let! fresh = ancestry upgraded freshScope freshLast
            Expect.equal freshLast last "the same facts"
            Expect.equal migrated fresh "the migrated scope and the fresh one answer the same"

            Expect.equal
                migrated
                (Some(DisclosureTaintIndex.ancestry [ last ] [] wholeOld))
                "which is the ancestry in the whole index"

            // A host still on the earlier release writes on.
            let! late = (old :> IFactStore).Assert(TestScope.resolved scope, second)
            let late = (Expect.wantOk late "late").FactId
            let! after = ancestry upgraded scope last
            Expect.isTrue ((heldIds after).Value.Contains late) "and what it wrote is found"

            // Either index alone answers nothing.
            for missing in producedIndexes do
                do! execute $"DROP INDEX {missing}"
                let! none = ancestry (opened VerifyOnly) scope last
                Expect.isNone none $"without {missing}"
                let! rebuilt = ancestry (opened AutoMigrate) scope last
                Expect.equal rebuilt after "and the next start under auto-migrate builds it"

            do! drop
        }

        testCaseAsync "the indexes hold the facts that produced a version, under it, in either encoding"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let odd = "a \"quoted\" \\ {\"value\":{\"kind\":\"scalar\" \u00e5"

            let value (name: string) (value: FactValue) = {
                draftFor odd name "dov-in" 1m with
                    Value = value
            }

            let named = "objects/weekly \u00e5+<b>@v14"
            let content = "sha256:" + String('a', 64)

            let producing = [
                value "host key" (Series(HostKey named, None)), named
                value "content" (Series(ContentAddress content, Some "at \"x\"")), content
            ]

            let others = [
                value "scalar" (KernelFixtures.scalar 1m)
                value "interval" (Interval(DecimalText.ofDecimal 1m, DecimalText.ofDecimal 2m))
                value "distribution" (Distribution(Map [ odd, DecimalText.ofDecimal 1m ]))
                value "categorical" (Categorical odd)
                value "absent" (Absent "\"series\"")
            ]

            let! facts = writeAll target scope (List.map fst producing @ others)
            let facts = List.ofArray facts

            let keys (index: string) = async {
                use cmd =
                    dataSource.CreateCommand(
                        $"SELECT format('SELECT fact_id, %%s FROM %%s WHERE %%s', pg_get_expr(i.indexprs, i.indrelid), i.indrelid::regclass, pg_get_expr(i.indpred, i.indrelid)) FROM pg_index i WHERE i.indexrelid = '{index}'::regclass"
                    )

                let! held = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                use cmd = dataSource.CreateCommand(string held)
                use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask

                let rec loop acc = async {
                    let! more = reader.ReadAsync() |> Async.AwaitTask

                    if more then
                        let key = if reader.IsDBNull 1 then None else Some(reader.GetString 1)
                        return! loop ((reader.GetString 0, key) :: acc)
                    else
                        return Map.ofList acc
                }

                return! loop []
            }

            let expected =
                List.zip (List.truncate 2 facts) producing
                |> List.map (fun (fact, (_, version)) -> fact.FactId, Some version)
                |> Map.ofList

            let! ofRows = keys producedIndexes[0]
            let! ofNodes = keys producedIndexes[1]
            Expect.equal ofRows expected "the facts, in the specification's encoding"
            Expect.equal ofNodes expected "and their nodes"

            let! bytewise =
                count
                    $"pg_index i JOIN pg_collation c ON c.oid = i.indcollation[1] WHERE c.collname = 'C' AND i.indexrelid IN ('{producedIndexes[0]}'::regclass, '{producedIndexes[1]}'::regclass)"

            Expect.equal bytewise 2L "each key in byte order, whatever the database's collation"

            for fact in facts do
                use cmd =
                    dataSource.CreateCommand $"UPDATE {table} SET payload = @p WHERE fact_id = '{fact.FactId}'"

                let saved =
                    JsonSerializer.Serialize(
                        {
                            fact with
                                Value =
                                    match fact.Value with
                                    | Series(address, _) -> Series(address, None)
                                    | other -> other
                        },
                        FactStorageJson.options
                    )

                cmd.Parameters.AddWithValue("p", saved) |> ignore
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()

            let! saved = keys producedIndexes[0]
            Expect.equal saved expected "the facts, in the saved shape before it"
            do! drop
        }

        testCaseAsync "a producer whose version cannot be told is in every answer"
        <| async {
            for what, change in
                [
                    "a payload laid out another way",
                    fun (id: string) -> $"UPDATE {table} SET payload = (payload::jsonb)::text WHERE fact_id = '{id}'"
                    "a payload whose version is escaped",
                    fun id ->
                        $"UPDATE {table} SET payload = replace(payload, 'dov-raw', E'dov\\\\u002draw') WHERE fact_id = '{id}'"
                    "a node of two versions",
                    fun id ->
                        $"UPDATE {table}_taint SET node = replace(node, '\"dov-raw\"', '\"dov-raw\",\"dov-other\"') WHERE fact_id = '{id}'"
                ] do
                do! drop
                let target = opened AutoMigrate
                let scope = newScope ()
                let! producer, _, last = seed target scope
                do! execute (change producer)
                // Whichever of its two rows was left alone is taken away.
                if what.StartsWith "a node" then
                    do! execute $"DELETE FROM {table} WHERE fact_id = '{producer}'"

                    let! answered = ancestry target scope last
                    Expect.isTrue ((heldIds answered).Value.Contains producer) what
                else
                    do! execute $"DELETE FROM {table}_taint WHERE fact_id = '{producer}'"
                    let! none = ancestry target scope last
                    Expect.isNone none $"{what}: found, and without a node"

            do! drop
        }

        testCaseAsync "a producer whose row is gone and whose node is left is upstream, as in the whole index"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let! producer, _, last = seed target scope
            do! execute $"DELETE FROM {table} WHERE fact_id = '{producer}'"
            let! index = whole target scope
            let! answered = ancestry target scope last

            Expect.equal
                answered
                (Some(DisclosureTaintIndex.ancestry [ last ] [] index))
                "the ancestry in the whole index"

            Expect.isTrue ((heldIds answered).Value.Contains producer) "which holds it"
            do! drop
        }

        testCaseAsync "versions alike for longer than a key, and one no column can hold"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let long (ending: string) = String('v', 2000) + ending

            let producing (path: string) (version: string) = {
                restricted with
                    Subject = {
                        restricted.Subject with
                            Path = [ path ]
                    }
                    Value = Series(HostKey version, None)
            }

            let! facts =
                writeAll target scope [
                    producing "one" (long "1")
                    producing "two" (long "2")
                    draftFor "uk" "citing" (long "1") 2m
                ]

            let ids = facts |> Array.map _.FactId
            let! index = whole target scope
            let! answered = ancestry target scope ids[2]
            Expect.equal (heldIds answered) (Some(Set ids)) "both are in the answer"
            let upstream = DisclosureTaintIndex.upstream answered.Value
            Expect.equal (upstream ids[2]) [ ids[0] ] "and the walk takes the one that is cited"
            Expect.equal (upstream ids[2]) (DisclosureTaintIndex.upstream index ids[2]) "as over the whole index"

            // Text PostgreSQL cannot read out of a node: left out, or refused.
            let cited = long "1"

            for unreadable in [ @"dov\\u0000"; @"dov\\ud800" ] do
                do!
                    execute
                        $"UPDATE {table}_taint SET node = replace(node, '{cited}', E'{unreadable}') WHERE fact_id = '{ids[2]}'"

                let! none = ancestry target scope ids[2]
                Expect.isNone none $"an input the walk did not meet: {unreadable}"

                do!
                    execute
                        $"UPDATE {table}_taint SET node = replace(node, E'{unreadable}', '{cited}') WHERE fact_id = '{ids[2]}'"

            do! drop
        }

        testCaseAsync "a check whose population nothing has quoted is refused for what its run was derived from"
        <| async {
            do! drop
            let target = opened AutoMigrate

            let world =
                Harness.delegatedOver
                    target
                    (InMemoryBlobStorage.InMemoryBlobStorage())
                    (InMemoryEventStore.InMemoryEventStore())
                    (Harness.tickingClock ())
                    FactTableHistoryMode.Replace
                    (Harness.newScope ())

            let source = "sha256:" + String('a', 64)

            let run = async {
                let options = FactTableRunOptions.none |> FactTableRunOptions.withInputs [ source ]

                let! opened = world.Writer.OpenRun(world.Scope, "sku-sales", options = options)
                let opened = Expect.wantOk opened "opened"

                let rows = [ for i in 1..10 -> Harness.row "acme" $"sku-{i}" (decimal (90 + i)) ]

                let! staged = world.Writer.WriteRows(world.Scope, opened.RunId, rows)
                Expect.isOk staged "staged"
                let! committed = world.Writer.Commit(world.Scope, opened.RunId)
                Expect.isOk committed "committed"
            }

            do! run

            let threshold = {
                PopulationQuery.create (MetricRef "revenue") "products" with
                    TopK = 3
                    Ordering = Descending
                    Threshold = Some(AtLeast 100m)
            }

            let gate =
                FactDisclosureGate.createWithTaint
                    (DisclosureTaintConfig.ofLists [
                        {
                            PolicyRef = "licensed"
                            Mode = TaintPropagating
                            PermitSurfaces = []
                            ContributorScope = None
                        }
                    ] [])
                    world.Store
                    world.Events

            let judged () =
                JudgedPopulation.read
                    world.Store
                    (fun facts -> gate.Check(world.Scope, "reader", FactToolResult, facts |> List.map _.FactId))
                    world.Scope
                    threshold

            // Nothing in the scope produced the run's input: the threshold answers.
            let! open' = judged ()
            Expect.isOk open' "a population that inherits nothing"

            let! producer =
                (target :> IFactStore)
                    .Assert(
                        world.Scope,
                        {
                            restricted with
                                Value = Series(HostKey source, None)
                        }
                    )

            Expect.isOk producer "its input is now a restricted fact's"
            let! refused = judged ()
            Expect.isError refused "each member is walked through the run's inputs"
            let! nodes = count $"{table}_taint WHERE scope = '{world.Scope.ScopeId}'"
            Expect.equal nodes 4L "the producer, a record for each column, and the one member that was quoted"
            do! drop
        }

        testCaseAsync "an ancestry of ten thousand rows is answered, and a longer one is the whole index's to decide"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let branches = rowBound / 4

            // A tree: each fact is derived from what the next three produced, and
            // the last, among the farthest from the first, is the restricted one.
            let! tree =
                (target :> IFactStore)
                    .AssertBatch(
                        TestScope.resolved scope,
                        [
                            for i in 0 .. branches - 1 ->
                                let draft = draftFor $"m{i}" "branch" $"dov-{i}" 1m

                                {
                                    draft with
                                        Value = Series(HostKey $"dov-{i}", None)
                                        Disclosure =
                                            if i = branches - 1 then
                                                Restricted "licensed"
                                            else
                                                Surfaceable
                                        Evidence = {
                                            draft.Evidence with
                                                InputHashes = [ for k in 1..3 -> $"dov-{3 * i + k}" ]
                                        }
                                }
                        ]
                    )

            Expect.isOk tree "the tree"

            let citing (metric: string) (inputs: string list) =
                let draft = draftFor "uk" metric "dov-1" 1m

                {
                    draft with
                        Evidence = {
                            draft.Evidence with
                                InputHashes = inputs
                        }
                }

            // In place of the tree's first fact: as many facts as it has, and the
            // three versions each cites; then one version more, then a fact more.
            let first = [ "dov-1"; "dov-2"; "dov-3" ]
            let! cited = writeAll target scope [ citing "exact" first; citing "over" (first @ [ "dov-none" ]) ]
            let exact, over = cited[0].FactId, cited[1].FactId
            let! farther = writeAll target scope [ citing "farther" [ FactInput.ofFactId over ] ]
            let farther = farther[0].FactId
            let! index = whole target scope

            let! answered = ancestry target scope exact

            Expect.equal
                answered
                (Some(DisclosureTaintIndex.ancestry [ exact ] [] index))
                "at the bound, the ancestry in the whole index"

            for factId in [ over; farther ] do
                let! refused = ancestry target scope factId
                Expect.isNone refused "beyond it, nothing: never a part of the ancestry"

            let wholeOnly =
                IDisclosureTaintIndexSourceContract.WholeIndexStore(target, target) :> IFactStore

            for factId in [ exact; over; farther ] do
                let! verdicts, rows = IDisclosureTaintIndexSourceContract.decided target scope [ factId ]
                let! ofWhole = IDisclosureTaintIndexSourceContract.decided wholeOnly scope [ factId ]
                Expect.equal (verdicts, rows) ofWhole "the verdicts, the figures and the audit rows"

                for surface, checked', _ in verdicts do
                    if surface = FactExport then
                        Expect.notEqual checked'[factId] FactDisclosable "refused for what it was farthest derived from"

            do! drop
        }

        testCaseAsync "a request for more than ten thousand facts and versions is not walked"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = TestScope.resolved (newScope ())
            let source = target :> IDisclosureTaintAncestrySource
            let! _ = source.ReadTaintIndex scope
            let ids = [ for i in 1 .. rowBound - 1 -> $"nobody-{i}" ]

            let! answered = source.ReadTaintAncestry(scope, ids @ ids, [ "dov-1"; "dov-1" ])
            Expect.equal answered (Some DisclosureTaintIndex.empty) "at the bound, however often each is named"

            // No statement over these tables can run while they are locked.
            use! holder = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
            use! locked = holder.BeginTransactionAsync().AsTask() |> Async.AwaitTask

            use cmd =
                new NpgsqlCommand($"LOCK TABLE {table}, {table}_taint IN ACCESS EXCLUSIVE MODE", holder, locked)

            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            let! asked = Async.StartChild(source.ReadTaintAncestry(scope, ids, [ "dov-1"; "dov-2" ]), 10_000)
            let! asked = Async.Catch asked
            do! locked.RollbackAsync() |> Async.AwaitTask

            match asked with
            | Choice1Of2 answer -> Expect.isNone answer "one more, and the whole index decides"
            | Choice2Of2 _ -> failtest "the tables were read"

            do! drop
        }

        refusesThenHeals "a producer's node deleted" (fun scope (producer, _, _) ->
            execute $"DELETE FROM {table}_taint WHERE scope = '{scope}' AND fact_id = '{producer}'")

        refusesThenHeals "every node of the scope deleted" (fun scope _ ->
            execute $"DELETE FROM {table}_taint WHERE scope = '{scope}'")

        refusesThenHeals "a fact's node between them deleted" (fun scope (_, middle, _) ->
            execute $"DELETE FROM {table}_taint WHERE scope = '{scope}' AND fact_id = '{middle}'")

        testCaseAsync
            "nodes deleted while a whole-index read is under way are missing from neither its answer nor a later one"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let! producer, middle, last = seed target scope
            let! before = whole target scope
            let! citing = count $"{table}_taint WHERE scope = '{scope}'"
            Expect.equal citing 3L "each fact has its node"

            // The read finds one fact with no node and waits to record it, on
            // the same row of a transaction left open here.
            do! execute $"DELETE FROM {table}_taint WHERE scope = '{scope}' AND fact_id = '{last}'"
            use! holder = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
            use! held = holder.BeginTransactionAsync().AsTask() |> Async.AwaitTask

            use cmd =
                new NpgsqlCommand(
                    $"INSERT INTO {table}_taint (scope, fact_id, node) VALUES ('{scope}', '{last}', '{{}}')",
                    holder,
                    held
                )

            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            let reading = whole target scope |> Async.StartAsTask

            let rec waits tries = async {
                let! waiting =
                    count
                        $"pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE 'INSERT INTO {table}_taint %%'"

                if waiting > 0L then
                    return true
                elif tries = 0 || reading.IsCompleted then
                    return false
                else
                    do! Async.Sleep 25
                    return! waits (tries - 1)
            }

            let! waited = waits 400
            Expect.isTrue waited "the read is between finding the facts with no node and reading the nodes"

            do! execute $"DELETE FROM {table}_taint WHERE scope = '{scope}' AND fact_id = '{producer}'"
            do! held.RollbackAsync() |> Async.AwaitTask
            let! answered = reading |> Async.AwaitTask

            for factId in [ producer; middle; last ] do
                Expect.equal
                    (DisclosureTaintIndex.tryNode factId answered)
                    (DisclosureTaintIndex.tryNode factId before)
                    "the read that was under way holds every node"

            let! later = ancestry target scope last
            Expect.equal (heldIds later) (Some(Set [ producer; middle; last ])) "and so does a later check's"
            do! drop
        }

        testCaseAsync "a whole-index read whose nodes will not stay raises, and never answers short"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let! _ = seed target scope

            do!
                execute
                    $"CREATE OR REPLACE FUNCTION {table}_none() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END'"

            do!
                execute
                    $"CREATE TRIGGER none BEFORE INSERT ON {table}_taint FOR EACH ROW EXECUTE FUNCTION {table}_none()"

            do! execute $"DELETE FROM {table}_taint WHERE scope = '{scope}'"
            let! answered = whole target scope |> Async.Catch
            do! drop
            do! execute $"DROP FUNCTION {table}_none()"

            match answered with
            | Choice1Of2 index -> failtestf "answered with %d of 3 nodes" index.Nodes.Count
            | Choice2Of2(FactStoreFault _) -> ()
            | Choice2Of2 other -> failtestf "another failure: %O" other
        }

        // A known difference between the two reads, which the page states: a row
        // the store never writes, whose content no longer gives its id. The
        // whole-index read raises for it wherever it lies in the scope while it
        // has no node; the ancestry read answers what does not reach it.
        testCaseAsync "a row altered outside the store, with no node, stops the checks that reach it and no others"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()

            // An asserted fact's id covers its value; a computed one's does not.
            let asserted = {
                restricted with
                    Method = HumanAsserted "analyst"
            }

            let! written = writeAll target scope [ asserted; derived; draftFor "uk" "other" "dov-altered" 3m ]

            let altered, citesOld, citesNew =
                written[0].FactId, written[1].FactId, written[2].FactId

            do!
                execute
                    $"UPDATE {table} SET payload = replace(payload, 'dov-raw', 'dov-altered') WHERE fact_id = '{altered}'"

            let! kept = ancestry target scope citesOld
            Expect.equal (heldIds kept) (Some(Set [ altered; citesOld ])) "its node, while it is there, is believed"
            let! believed = whole target scope
            Expect.isTrue (believed.Nodes.ContainsKey altered) "by either read"

            do! execute $"DELETE FROM {table}_taint WHERE scope = '{scope}' AND fact_id = '{altered}'"

            let! raised = whole target scope |> Async.Catch

            match raised with
            | Choice2Of2(FactStoreFault _) -> ()
            | other -> failtestf "the whole-index read answered: %A" other

            let! reached = ancestry target scope citesNew
            Expect.isNone reached "a fact that cites what the row now names is left to the whole index, which raises"
            let! passed = ancestry target scope citesOld
            Expect.equal (heldIds passed) (Some(Set [ citesOld ])) "one that cites what it named before is not"
            do! drop
        }

        testCaseAsync "a stored fact of the saved shape is found by the version it produced"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()

            // As an earlier release saved it, byte for byte.
            let id = "3fa9c35e4b502a914d7c2466e857eb4b82b195e48e8dfd2d6395059bec81d433"

            let saved =
                """{"FactId":"3fa9c35e4b502a914d7c2466e857eb4b82b195e48e8dfd2d6395059bec81d433","Subject":{"Hierarchy":"area","Path":["west","harbour"]},"Metric":{"MetricRef":"throughput"},"Value":{"Series":"objects/throughput@v12"},"Period":{"From":"2026-01-01T00:00:00.0000000Z","To":"2026-04-01T00:00:00.0000000Z","Label":"Q1-2026"},"AsOf":"2026-04-02T06:30:00.5000000Z","Method":{"HumanAsserted":"analyst-b"},"Evidence":{"ResultRef":null,"InputHashes":[],"TriggerRef":null},"Confidence":null,"Supersedes":null,"Disclosure":"Surfaceable"}"""

            let! written = writeAll target scope [ restricted; draftFor "uk" "citing" "objects/throughput@v12" 2m ]

            let citing = written[1].FactId

            use cmd =
                dataSource.CreateCommand
                    $"UPDATE {table} SET fact_id = @id, payload = @p WHERE fact_id = '{written[0].FactId}'"

            cmd.Parameters.AddWithValue("id", id) |> ignore
            cmd.Parameters.AddWithValue("p", saved) |> ignore
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            do! execute $"DELETE FROM {table}_taint WHERE scope = '{scope}'"

            let! none = ancestry target scope citing
            Expect.isNone none "found, and without a node"
            let! index = whole target scope
            let! answered = ancestry target scope citing
            Expect.equal answered (Some(DisclosureTaintIndex.ancestry [ citing ] [] index)) "and with one"
            Expect.equal (heldIds answered) (Some(Set [ id; citing ])) "both facts"
            do! drop
        }

        testCaseAsync "a request PostgreSQL cannot hold as text loses no producer"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()

            let producing (path: string) (version: string) (inputs: string list) = {
                restricted with
                    Subject = {
                        restricted.Subject with
                            Path = [ path ]
                    }
                    Value = Series(HostKey version, None)
                    Evidence = {
                        restricted.Evidence with
                            InputHashes = inputs
                    }
            }

            let nul, lone = "dov\000", "dov\ud800"

            let! written = writeAll target scope [ producing "nul" nul []; producing "replaced" "dov\ufffd" [] ]
            let! index = whole target scope

            for ids, inputs in
                [
                    [], [ nul ]
                    [], [ lone ]
                    [ nul; lone ], []
                    [ written[0].FactId; nul ], [ nul; lone ]
                ] do
                let! answered =
                    (target :> IDisclosureTaintAncestrySource).ReadTaintAncestry(TestScope.resolved scope, ids, inputs)

                match answered with
                | None -> ()
                | Some held ->
                    for KeyValue(factId, node) in (DisclosureTaintIndex.ancestry ids inputs index).Nodes do
                        Expect.equal
                            (DisclosureTaintIndex.tryNode factId held)
                            (Some node)
                            "in the answer, as it is held"

            let! ofNul =
                (target :> IDisclosureTaintAncestrySource).ReadTaintAncestry(TestScope.resolved scope, [], [ nul ])

            Expect.isTrue ((heldIds ofNul).Value.Contains written[0].FactId) "the producer of the version with a NUL"
            do! drop
        }

        testCaseAsync "an index that is invalid, or is another under its name, changes no answer"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()
            let! _, _, last = seed target scope
            let! before = ancestry target scope last
            Expect.isSome before "answered"

            for index in producedIndexes do
                do! execute $"UPDATE pg_index SET indisvalid = false WHERE indexrelid = '{index}'::regclass"
                let! after = ancestry target scope last
                Expect.equal after before $"{index} turned invalid under a running store"
                let! none = ancestry (opened VerifyOnly) scope last
                Expect.isNone none "and a store that starts so reads the whole index"
                do! execute $"UPDATE pg_index SET indisvalid = true WHERE indexrelid = '{index}'::regclass"

            for index, on in List.zip producedIndexes [ table; table + "_taint" ] do
                do! execute $"DROP INDEX {index}"
                do! execute $"CREATE INDEX {index} ON {on} (scope, fact_id) WHERE false"
                let! after = ancestry (opened VerifyOnly) scope last
                Expect.equal after before $"another index named {index}"

            do! drop
        }

        testCaseAsync "a producer copied in by SQL with every column is not hidden from a check of what cites it"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let from, into = newScope (), newScope ()
            let! written = (target :> IFactStore).Assert(TestScope.resolved from, restricted)
            let producer = (Expect.wantOk written "producer").FactId
            let! _ = whole target from

            let! written = (target :> IFactStore).Assert(TestScope.resolved into, derived)
            let citing = (Expect.wantOk written "citing").FactId
            let! _ = whole target into
            let! before = ancestry target into citing
            Expect.equal (heldIds before) (Some(Set [ citing ])) "nothing produced it yet"

            // A copy that names no column, and leaves the taint tables alone.
            do! execute $"CREATE TABLE {table}_copy AS SELECT * FROM {table} WHERE scope = '{from}'"
            do! execute $"UPDATE {table}_copy SET scope = '{into}'"
            do! execute $"INSERT INTO {table} SELECT * FROM {table}_copy"
            do! execute $"DROP TABLE {table}_copy"

            let! answered = ancestry target into citing

            match answered with
            | Some index -> Expect.isTrue (index.Nodes.ContainsKey producer) "an answer holds the producer"
            | None -> ()

            let! _ = whole target into
            let! healed = ancestry target into citing
            Expect.equal (heldIds healed) (Some(Set [ producer; citing ])) "and after a whole-index read it is answered"
            do! drop
        }

        testCaseAsync "the walk reads the ancestry by key, whatever the scope holds beside it"
        <| async {
            do! drop
            let target = opened AutoMigrate
            let scope = newScope ()

            let unrelated (from: int) (upTo: int) = async {
                let! written =
                    (target :> IFactStore)
                        .AssertBatch(
                            TestScope.resolved scope,
                            [ for i in from..upTo -> draftFor $"m{i}" "load" $"dov-{i}" (decimal i) ]
                        )

                Expect.isOk written "unrelated"
            }

            do! unrelated 1 50
            let! _, _, last = seed target scope
            let! _ = whole target scope
            do! execute $"ANALYZE {table}"
            do! execute $"ANALYZE {table}_taint"

            // The statement as the store issues it, from its list.
            let walk = Sql.scopeBoundStatements table |> List.find _.Contains("WITH RECURSIVE")

            let explained () =
                explainBound dataSource scope walk (fun cmd ->
                    cmd.Parameters.AddWithValue("ids", [| last; "nobody-holds" |]) |> ignore
                    cmd.Parameters.AddWithValue("versions", [| "dov-nobody" |]) |> ignore)

            do! unrelated 51 8000
            let! many = explained ()

            let indexes, rows, sequential, pages =
                planFigures "taint ancestry, 8,003 facts" many

            Expect.isFalse sequential "no sequential scan"

            for index in producedIndexes do
                Expect.contains indexes index "a producer is found by what it produced"

            Expect.isLessThanOrEqual rows 40L "a few index rows for each of the four facts reached"
            Expect.isLessThanOrEqual pages 200L "and a few pages"
            do! drop
        }
    ]

let private liveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let events () = InMemoryEventStore.InMemoryEventStore()

    let store (registry: IMetricRegistry option) (clock: unit -> DateTime) =
        usedStore dataSource liveOptions (events ()) registry clock

    let factory () : IFactStore * string * string =
        store None (fun () -> DateTime.UtcNow) :> IFactStore, newScope (), newScope ()

    let registryFactory (registry: IMetricRegistry) : IFactStore * string * string =
        store (Some registry) (fun () -> DateTime.UtcNow) :> IFactStore, newScope (), newScope ()

    // Facts at rest in the table: one row each, as an earlier store wrote
    // it, with the payload in the legacy saved shape. Not through the
    // store's own row projection, which writes the specification's encoding
    // and so refuses a token the kernel no longer admits on write. A fact
    // is a head unless another of `facts` supersedes it.
    let insertAtRest (scope: string) (facts: Fact list) = async {
        let superseded = facts |> List.choose _.Supersedes |> Set.ofList

        for f in facts do
            use cmd =
                dataSource.CreateCommand(
                    sprintf
                        "INSERT INTO %s (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload) VALUES (@scope, @id, @hierarchy, @path, @metric, @from, @to, @method, @lineage, @asOfTicks, @asOf, @supersedes, @head, @magnitude, @payload)"
                        TestTable
                )

            let add (name: string) (value: obj) =
                cmd.Parameters.AddWithValue(name, value) |> ignore

            add "scope" scope
            add "id" f.FactId
            add "hierarchy" f.Subject.Hierarchy
            add "path" (Array.ofList f.Subject.Path)
            add "metric" f.Metric.Value
            add "from" f.Period.From.Ticks
            add "to" f.Period.To.Ticks
            add "method" (Fact.methodIdentity f.Method)
            add "lineage" (Fact.lineageDigest f)
            add "asOfTicks" f.AsOf.Ticks
            add "asOf" (DateTime(f.AsOf.Ticks, DateTimeKind.Utc))

            add
                "supersedes"
                (match f.Supersedes with
                 | Some id -> box id
                 | None -> box DBNull.Value)

            add "head" (not (superseded.Contains f.FactId))

            add
                "magnitude"
                (match PopulationValue.comparable f.Value with
                 | Some d -> box d
                 | None -> box DBNull.Value)

            add "payload" (JsonSerializer.Serialize(f, FactStorageJson.options))
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
    }

    let candidate (registry: IMetricRegistry option) (clock: unit -> DateTime) : IFactStoreContract.FactStoreAtRest =
        let scope = newScope ()

        {
            Target = store registry clock :> IFactStore
            TargetScope = scope
            SeedAtRest = insertAtRest scope
        }

    let execute (sql: string) = async {
        use cmd = dataSource.CreateCommand sql
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        ()
    }

    // An empty fact table, whose statistics are what a case gathers.
    let freshTable (table: string) = async {
        do! execute (sprintf "DROP TABLE IF EXISTS %s, %s_taint CASCADE" table table)

        use _ =
            usedStore dataSource { liveOptions with Table = table } (events ()) None (fun () -> DateTime.UtcNow)

        do! execute (sprintf "ALTER TABLE %s SET (autovacuum_enabled = false)" table)
    }

    // Facts `first` to `last` in the table's own shape, written in SQL: the
    // plan or the answer of a read is under test, not the write. The scope,
    // the path's one segment, the period's length, the transaction time and
    // the order the rows are laid down in are SQL over the fact's number `i`.
    let insertSized
        (length: string)
        (payload: string)
        (table: string)
        (scopeOf: string)
        (segment: string)
        (asOf: string)
        (order: string)
        first
        last
        =
        execute (
            sprintf
                "INSERT INTO %s (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload) SELECT %s, md5('f' || i), 'geography', ARRAY[%s], 'load', i, i + %s, 'rollup', md5('l' || %s || i), %s, now(), NULL, true, i, %s FROM generate_series(%d, %d) i ORDER BY %s"
                table
                scopeOf
                segment
                length
                scopeOf
                asOf
                payload
                first
                last
                order
        )

    let insertFacts = insertSized "864000000000" "'{}'"

    // A table whose statistics were gathered while it held a few small
    // scopes, every one of them in the most-common list, so a scope written
    // after is costed as about one row; then 20,000 rows in that scope, all
    // at one transaction time, which leaves the index on (scope, as_of_ticks)
    // a fraction of the primary key's size. Answers the scope.
    let unseenScope (table: string) = async {
        do! freshTable table
        do! insertFacts table "'team-' || (i % 50)" "'s' || i" "i" "i" 1 550
        do! execute (sprintf "ANALYZE %s" table)
        let scope = "unseen-" + Guid.NewGuid().ToString("N").Substring(0, 12)
        do! insertFacts table (sprintf "'%s'" scope) "'s' || i" "42" "i" 1 20_000
        return scope
    }

    // The as-of read and the full history as the store issues them, from its
    // list of the statements that bind the scope: of one subject, or of the
    // whole scope.
    let asOfAndHistory (table: string) (ofSubject: bool) =
        match
            Sql.scopeBoundStatements table
            |> List.filter (fun statement ->
                statement.Contains "f.as_of_ticks <= @t"
                && not (statement.Contains "@period_from")
                && statement.Contains "f.path = @path" = ofSubject)
            |> List.partition _.Contains("unnest(")
        with
        | [ asOf ], [ history ] -> asOf, history
        | asOf, history -> failwithf "%d as-of reads and %d history reads, not one of each" asOf.Length history.Length

    // The length of the bounded probe such a read orders by `column`.
    let capOver (table: string) (column: string) =
        let asOf, _ = asOfAndHistory table true
        let found = RegularExpressions.Regex.Match(asOf, column + @" LIMIT (\d+)")
        Expect.isTrue found.Success (sprintf "a probe ordered by %s is bounded" column)
        int found.Groups[1].Value

    // The instant and the one-segment subject such a read takes.
    let bindRead (at: int64) (segment: string option) (cmd: NpgsqlCommand) =
        cmd.Parameters.AddWithValue("t", at) |> ignore

        match segment with
        | Some segment ->
            cmd.Parameters.AddWithValue("hierarchy", "geography") |> ignore
            cmd.Parameters.AddWithValue("path", [| segment |]) |> ignore
        | None -> ()

    // The ids `sql` answers, in order.
    let idsOf (scope: string) (sql: string) (bind: NpgsqlCommand -> unit) = async {
        use cmd =
            dataSource.CreateCommand(sprintf "SELECT q.fact_id FROM (%s) q ORDER BY q.fact_id" sql)

        cmd.Parameters.AddWithValue("scope", scope) |> ignore
        bind cmd
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let found = ResizeArray<string>()
        let mutable more = true

        while more do
            let! next = reader.ReadAsync() |> Async.AwaitTask
            more <- next

            if next then
                found.Add(reader.GetString 0)

        return List.ofSeq found
    }

    // Both reads of a scope answer what one unhurried statement of the rule
    // answers: every fact written by the instant, less for the as-of read
    // those a fact written by then supersedes. Answers the two counts.
    let expectPlainAnswers (label: string) (table: string) (scope: string) (at: int64) (segment: string option) = async {
        let asOf, history = asOfAndHistory table segment.IsSome
        let bind = bindRead at segment

        let subject =
            if segment.IsSome then
                " AND p.hierarchy = @hierarchy AND p.path = @path"
            else
                ""

        let written =
            sprintf "SELECT p.fact_id FROM %s p WHERE p.scope = @scope AND p.as_of_ticks <= @t%s" table subject

        let visible =
            sprintf
                "%s AND NOT EXISTS (SELECT 1 FROM %s s WHERE s.scope = p.scope AND s.supersedes = p.fact_id AND s.as_of_ticks <= @t)"
                written
                table

        let! expectedVisible = idsOf scope visible bind
        let! expectedWritten = idsOf scope written bind
        let! foundVisible = idsOf scope asOf bind
        let! foundWritten = idsOf scope history bind
        Expect.equal foundVisible expectedVisible (label + ": the as-of read answers the facts visible at the instant")
        Expect.equal foundWritten expectedWritten (label + ": the history answers the facts written by the instant")
        return expectedVisible.Length, expectedWritten.Length
    }

    let writerFactory =
        IFactTableWriterContract.defaultWriterOver (fun metrics clock -> store (Some metrics) clock :> IFactStore)

    testList "Phase 888 — PostgresFactStore (live)" [

        // BOTH contract packs, unmodified — the same packs BlobFactStore binds.
        IFactStoreContract.tests "PostgresFactStore" factory
        IFactStoreContract.populationRegistryTests "PostgresFactStore" registryFactory

        IFactSeriesRowReadContract.tests "PostgresFactStore" (fun () ->
            let s = store None (fun () -> DateTime.UtcNow)

            {
                Store = s
                Rows = rowReadOf s
                Scope = TestScope.resolved (newScope ())
            })

        // The read-fault law: a store over a table of its own, dropped from
        // under it once seeded.
        IFactStoreContract.readFaultTests "PostgresFactStore"
        <| fun () ->
            let table = "toolup_facts_fault_" + Guid.NewGuid().ToString("N").Substring(0, 12)

            let target =
                usedStore dataSource { liveOptions with Table = table } (events ()) None (fun () -> DateTime.UtcNow)

            {
                IFactStoreContract.Executor = target
                InScope = newScope ()
                Fault = fun () -> execute (sprintf "DROP TABLE %s CASCADE" table) |> Async.RunSynchronously
                Point = None
                Population = None
            }

        // The integrity law: a row whose payload is written over, under the
        // same fact_id.
        IFactStoreContract.integrityFaultTests "PostgresFactStore"
        <| fun () ->
            let scope = newScope ()

            {
                IFactStoreContract.DamagedStore = store None (fun () -> DateTime.UtcNow)
                DamagedScope = scope
                Rewrite =
                    fun factId rewrite ->
                        async {
                            let bind (cmd: NpgsqlCommand) =
                                cmd.Parameters.AddWithValue("scope", scope) |> ignore
                                cmd.Parameters.AddWithValue("id", factId) |> ignore

                            use read =
                                dataSource.CreateCommand(
                                    sprintf "SELECT payload FROM %s WHERE scope = @scope AND fact_id = @id" TestTable
                                )

                            bind read
                            let! stored = read.ExecuteScalarAsync() |> Async.AwaitTask

                            use write =
                                dataSource.CreateCommand(
                                    sprintf
                                        "UPDATE %s SET payload = @payload WHERE scope = @scope AND fact_id = @id"
                                        TestTable
                                )

                            bind write
                            write.Parameters.AddWithValue("payload", rewrite (string stored)) |> ignore
                            let! _ = write.ExecuteNonQueryAsync() |> Async.AwaitTask
                            ()
                        }
                        |> Async.RunSynchronously
            }

        // The disclosure-taint index pack, the one BlobFactStore binds.
        IDisclosureTaintIndexSourceContract.tests "PostgresFactStore"
        <| fun () ->
            let target = store None (fun () -> DateTime.UtcNow)

            {
                IDisclosureTaintIndexSourceContract.Source = target
                Store = target
                ScopeA = newScope ()
                ScopeB = newScope ()
                Rebuilds = None
            }

        // The ancestry read beside it, alone and beneath the delegate.
        for name, compose in
            [
                "PostgresFactStore", (fun (target: PostgresFactStore) -> target :> IFactStore)
                "DelegatedFactStore over PostgresFactStore",
                (fun target -> delegatedOver target (InMemoryBlobStorage.InMemoryBlobStorage()))
            ] do
            IDisclosureTaintIndexSourceContract.ancestryTests name (fun () ->
                let composed = compose (store None (fun () -> DateTime.UtcNow))

                {
                    Source = composed :?> IDisclosureTaintIndexSource
                    Store = composed
                    ScopeA = newScope ()
                    ScopeB = newScope ()
                    Rebuilds = None
                })

        // The ancestry read over rows and nodes other hands wrote or removed.
        taintAncestryLive dataSource

        // One seeded fact base, every query shape, value for value.
        IFactStoreContract.differentialTests "PostgresFactStore" blobReference candidate

        // A write meeting a fact at rest it matches only by rendering.
        IFactStoreContract.atRestTests "PostgresFactStore" (fun () -> candidate None (fun () -> DateTime.UtcNow))

        // The shapes the differential seed does not reach.
        aggregateTests blobReference candidate

        // Migrating a blob store into the table.
        migrationLiveTests dataSource

        // The id migration law, the same one BlobFactStore binds, over
        // rows an earlier store wrote under their old ids, in the legacy
        // saved shape. Not through the blob-store migration, which refuses
        // a pre-canonical id rather than copy it.
        IFactStoreContract.idMigrationTests "PostgresFactStore"
        <| fun () ->
            let target = store None (fun () -> DateTime.UtcNow)
            let scope = newScope ()

            {
                IFactStoreContract.Store = target :> IFactStore
                Scope = scope
                SeedRaw = insertAtRest scope
                SeedSaved =
                    fun held -> async {
                        do! insertAtRest scope (List.map fst held)

                        for f, text in held do
                            use cmd =
                                dataSource.CreateCommand(
                                    sprintf
                                        "UPDATE %s SET payload = @payload WHERE scope = @scope AND fact_id = @id"
                                        TestTable
                                )

                            cmd.Parameters.AddWithValue("payload", text) |> ignore
                            cmd.Parameters.AddWithValue("scope", scope) |> ignore
                            cmd.Parameters.AddWithValue("id", f.FactId) |> ignore
                            let! updated = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                            Expect.equal updated 1 "the row holds the saved text"
                    }
                Stored =
                    fun () -> async {
                        use cmd =
                            dataSource.CreateCommand(sprintf "SELECT payload FROM %s WHERE scope = @scope" TestTable)

                        cmd.Parameters.AddWithValue("scope", scope) |> ignore
                        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                        let facts = ResizeArray<Fact>()

                        let rec loop () = async {
                            let! more = reader.ReadAsync() |> Async.AwaitTask

                            if more then
                                match FactIdMigrationRead.read (reader.GetString 0) with
                                | Ok f -> facts.Add f
                                | Error refusal -> failtestf "a row does not read: %s" (Refusal.describe refusal)

                                return! loop ()
                        }

                        do! loop ()
                        return List.ofSeq facts
                    }
                Migrate = fun dryRun -> FactStoreMigration.migrateIds target scope dryRun
            }

        // The default fact-table writer over the companion: the
        // writer contract, one open run per table, run provenance, and run
        // inputs and period slices, unmodified.
        IFactTableWriterContract.tests "DefaultFactTableWriter over PostgresFactStore" writerFactory
        IFactTableWriterContract.exclusivityTests "DefaultFactTableWriter over PostgresFactStore" writerFactory
        IFactTableWriterContract.provenanceTests "DefaultFactTableWriter over PostgresFactStore" writerFactory
        IFactTableWriterContract.runOptionsTests "DefaultFactTableWriter over PostgresFactStore" writerFactory

        testList "PostgresFactStore specifics" [

            testCaseAsync "audit rows match BlobFactStore's shape: per fact on the scalar path, one per batch"
            <| async {
                let log = InMemoryEventStore.InMemoryEventStore()

                let s =
                    usedStore dataSource liveOptions log None (fun () -> DateTime.UtcNow) :> IFactStore

                let scope = newScope ()

                let! _ = s.Assert(TestScope.resolved scope, draftFor "uk" "revenue" "h1" 1m)
                let! _ = s.Assert(TestScope.resolved scope, draftFor "uk" "revenue" "h2" 2m)
                let! _ = s.Assert(TestScope.resolved scope, draftFor "uk" "revenue" "h2" 2m)

                let! _ =
                    s.AssertBatch(
                        TestScope.resolved scope,
                        [ draftFor "fr" "revenue" "f1" 3m; draftFor "de" "revenue" "d1" 4m ]
                    )

                let! rows = (log :> IEventStore).ReadBySource(scope, FactEvents.SourceModule)
                let kinds = rows |> List.map _.EventType |> List.countBy id |> Map.ofList

                Expect.equal (kinds |> Map.tryFind FactEvents.AssertedType) (Some 2) "one FactAsserted per scalar write"

                Expect.equal
                    (kinds |> Map.tryFind FactEvents.SupersededType)
                    (Some 1)
                    "one FactSuperseded for the supersession"

                Expect.equal
                    (kinds |> Map.tryFind FactEvents.BatchAssertedType)
                    (Some 1)
                    "one summarised row for the batch"

                Expect.equal rows.Length 4 "and the idempotent replay audited nothing"
            }

            testCaseAsync "concurrent writers racing one lineage leave one linear chain and one head"
            <| async {
                let scope = newScope ()

                let writers = [
                    for i in 1..8 ->
                        async {
                            let s = store None (fun () -> DateTime.UtcNow) :> IFactStore

                            return!
                                s.Assert(
                                    TestScope.resolved scope,
                                    draftFor "uk" "revenue" (sprintf "race-%d" i) (decimal i)
                                )
                        }
                ]

                let! results = Async.Parallel writers

                for r in results do
                    match r with
                    | Ok _ -> ()
                    | Error e ->
                        failtestf "a racing writer failed instead of re-deriving: %s" (FactStoreError.describe e)

                let s = store None (fun () -> DateTime.UtcNow) :> IFactStore

                let! heads =
                    s.Query(
                        TestScope.resolved scope,
                        FactQuery.forSubjectMetric
                            {
                                Hierarchy = "geography"
                                Path = [ "uk" ]
                            }
                            (MetricRef "revenue")
                    )
                    |> TestScope.ok

                Expect.hasLength heads 1 "one current head"

                let! chain =
                    s.QuerySupersessionChain(TestScope.resolved scope, heads.Head.FactId)
                    |> TestScope.ok

                Expect.hasLength chain 8 "every writer's fact is in the lineage"

                let edges =
                    chain |> List.pairwise |> List.map (fun (a, b) -> b.Supersedes = Some a.FactId)

                Expect.allEqual edges true "the chain is linear: each fact supersedes exactly its predecessor"
                Expect.isNone chain.Head.Supersedes "and it starts at a first fact"
            }

            testCaseAsync "a future-dated head is not yet visible; its predecessor is, from the same table"
            <| async {
                // The head's transaction time is ahead
                // of the clock that reads it (a skewed or coarse clock).
                // There is no separate read model for that head to be
                // missing from, so the read simply answers "as of now".
                let scope = newScope ()
                let base' = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
                let mutable now = base'
                let s = store None (fun () -> now) :> IFactStore

                let! first = s.Assert(TestScope.resolved scope, draftFor "uk" "revenue" "f1" 1m)
                now <- base'.AddDays 10.0
                let! second = s.Assert(TestScope.resolved scope, draftFor "uk" "revenue" "f2" 2m)
                now <- base'.AddDays 1.0

                match first, second with
                | Ok f1, Ok f2 ->
                    Expect.equal f2.Supersedes (Some f1.FactId) "the second supersedes the first"

                    let! current =
                        s.Query(TestScope.resolved scope, FactQuery.forSubjectMetric f1.Subject f1.Metric)
                        |> TestScope.ok

                    Expect.equal
                        (current |> List.map _.FactId)
                        [ f1.FactId ]
                        "at the clock's now the head is not yet visible, and its predecessor is"

                    let! population =
                        s.QueryPopulation(
                            TestScope.resolved scope,
                            {
                                PopulationQuery.create (MetricRef "revenue") "geography" with
                                    Ordering = Descending
                            }
                        )

                    match population with
                    | Ok p -> Expect.equal (p.Ranked |> List.map _.FactId) [ f1.FactId ] "the population read agrees"
                    | Error e -> failtestf "population refused: %s" (FactStoreError.describe e)

                    let! atSecond =
                        s.Query(
                            TestScope.resolved scope,
                            FactQuery.forSubjectMetric f1.Subject f1.Metric
                            |> FactQuery.asOf (Instant.toDateTime f2.AsOf)
                        )
                        |> TestScope.ok

                    Expect.equal (atSecond |> List.map _.FactId) [ f2.FactId ] "as of the second, the second"
                | other -> failtestf "seed failed: %A" other
            }

            testCaseAsync "VerifyOnly refuses a missing table by name, at first use"
            <| async {
                let absent =
                    PostgresFactStore.createWithDataSource
                        dataSource
                        {
                            liveOptions with
                                Table = "toolup_facts_absent"
                                SchemaMode = VerifyOnly
                        }
                        (events ())
                        None
                        (fun () -> DateTime.UtcNow)

                match! (absent :> IFactStore).Query(TestScope.resolved (newScope ()), FactQuery.all) with
                | Error(FactStoreError.StorageFault(_, reason)) ->
                    Expect.stringContains reason "toolup_facts_absent" "the missing table is named"
                | other -> failtestf "expected a typed storage fault, got %A" other
            }

            // The VerifyOnly probe reads `to_regclass` back as
            // text, so a table that IS present is accepted. Run live with the
            // table present: the absent case above alone cannot tell a
            // working probe from one that refuses everything.
            testCase "VerifyOnly accepts a table that is present (Phase 968)"
            <| fun _ ->
                // AutoMigrate first, so the table exists whatever ran before.
                (usedStore dataSource liveOptions (events ()) None (fun () -> DateTime.UtcNow) :> IDisposable).Dispose()

                let verified =
                    usedStore
                        dataSource
                        {
                            liveOptions with
                                SchemaMode = VerifyOnly
                        }
                        (events ())
                        None
                        (fun () -> DateTime.UtcNow)

                (verified :> IDisposable).Dispose()

            testCaseAsync "a point read at 300,000 subjects touches a bounded number of rows (recorded)"
            <| async {
                let scope = "scale-" + Guid.NewGuid().ToString("N").Substring(0, 12)
                let s = store None (fun () -> DateTime.UtcNow)
                let facts = s :> IFactStore
                let chunk = 20_000

                for start in 0..chunk .. (ScaleSubjects - 1) do
                    let drafts = [
                        for i in start .. (min (start + chunk) ScaleSubjects) - 1 ->
                            draftFor (sprintf "s%06d" i) "load" (sprintf "h%06d" i) (decimal (i % 1000))
                    ]

                    let! r = facts.AssertBatch(TestScope.resolved scope, drafts)

                    match r with
                    | Ok receipt -> Expect.equal receipt.AssertedCount drafts.Length "the chunk was written"
                    | Error e -> failtestf "seed chunk at %d failed: %s" start (FactStoreError.describe e)

                // A supersession inside the population, so the read has
                // history to skip.
                let target = {
                    Hierarchy = "geography"
                    Path = [ "s150000" ]
                }

                let! _ = facts.Assert(TestScope.resolved scope, draftFor "s150000" "load" "h150000-v2" 7m)
                do! execute (sprintf "ANALYZE %s" TestTable)

                let query = FactQuery.forSubjectMetric target (MetricRef "load")
                let! plan = s.ExplainQuery(scope, query)
                let touched, sequential = touchedRows plan
                let! answer = facts.Query(TestScope.resolved scope, query) |> TestScope.ok

                printfn
                    "Phase 888 scale: %d subjects in one scope — a subject-and-metric point read touched %d rows (%s)"
                    ScaleSubjects
                    touched
                    (if sequential then
                         "a sequential scan appeared"
                     else
                         "index scans only")

                Expect.equal
                    (answer |> List.map _.Value)
                    [ KernelFixtures.scalar 7m ]
                    "the point read answers the current head"

                Expect.isFalse sequential "no sequential scan over the scope"
                // The lineage's two facts, visited by the heads branch and the
                // successor probe — a handful, whatever the scope's size.
                Expect.isLessThanOrEqual touched 10L "the rows touched are the lineage's, not the scope's"
            }

            testCaseAsync "the migration builds the covering population index and retires pop_idx (Phase 962)"
            <| async {
                let _ = store None (fun () -> DateTime.UtcNow)

                use cmd =
                    dataSource.CreateCommand "SELECT indexname FROM pg_indexes WHERE tablename = @table"

                cmd.Parameters.AddWithValue("table", TestTable) |> ignore
                use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let names = ResizeArray<string>()

                while reader.Read() do
                    names.Add(reader.GetString 0)

                Expect.contains names (TestTable + "_population_idx") "the covering population index exists"
                Expect.isFalse (names.Contains(TestTable + "_pop_idx")) "the index it replaces is dropped"
            }

            testCaseAsync
                "a latest-week population read is index-only over that week, however long the history and however stale the statistics (Phase 962)"
            <| async {
                // A table of its own, rebuilt per run: what the statistics
                // know must be exactly what this case wrote, not what the
                // shared test table accumulated across runs and packs.
                let table = TestTable + "_history"
                do! execute (sprintf "DROP TABLE IF EXISTS %s" table)
                let scope = "history-" + Guid.NewGuid().ToString("N").Substring(0, 12)

                let s =
                    usedStore dataSource { liveOptions with Table = table } (events ()) None (fun () -> DateTime.UtcNow)

                let facts = s :> IFactStore

                let drafts = [
                    for subject in 0 .. HistorySubjects - 1 do
                        for w in 0 .. HistoryWeeks - 1 -> historyDraft subject w "seed"
                ]

                for chunk in List.chunkBySize 5_000 drafts do
                    match! facts.AssertBatch(TestScope.resolved scope, chunk) with
                    | Ok _ -> ()
                    | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

                // Statistics and the visibility map taken BEFORE the
                // supersessions below, so the read is planned on a table
                // whose statistics predate its history: the state the old
                // `IN` form of the AsOf branch was planned into a walk of.
                do! execute (sprintf "VACUUM (ANALYZE) %s" table)
                let latest = HistoryWeeks - 1

                for subject in 0..99 do
                    match! facts.Assert(TestScope.resolved scope, historyDraft subject latest "revised") with
                    | Ok _ -> ()
                    | Error e -> failtestf "revision failed: %s" (FactStoreError.describe e)

                let query = {
                    PopulationQuery.create (MetricRef "history") "geography" with
                        PeriodOverlaps = Some(historyWeek latest)
                        Ordering = Descending
                }

                let! plan = s.ExplainPopulation(scope, query)
                let touched, sequential = touchedRows plan
                let scans = scanNodes plan

                let! answer = facts.QueryPopulation(TestScope.resolved scope, query)

                printfn
                    "Phase 962: %d subjects x %d weeks, 100 revised after ANALYZE — the latest-week summary touched %d rows; scans %A"
                    HistorySubjects
                    HistoryWeeks
                    touched
                    scans

                match answer with
                | Ok result -> Expect.equal result.Stats.SubjectCount HistorySubjects "one head per subject"
                | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)

                Expect.isFalse sequential "no sequential scan"

                Expect.isTrue
                    (scans |> List.contains ("Index Only Scan", table + "_population_idx"))
                    "the heads are read index-only from the covering population index"

                // The latest week's heads, and nothing of the 51 earlier
                // weeks or of the revised rows' predecessors.
                Expect.isLessThanOrEqual
                    touched
                    (int64 HistorySubjects + 10L)
                    "the rows touched are the asked week's population, not the metric's history"

                // The any-of and exclusion path filters are predicates over
                // the path the covering index carries, so the filtered read
                // stays index-only and filters in the database.
                let filtered = {
                    query with
                        PathAnyOf = Some [ [ "h0001" ]; [ "h0002" ]; [ "h0003" ] ]
                        PathExclude = Some [ [ "h0002" ] ]
                }

                let! filteredPlan = s.ExplainPopulation(scope, filtered)
                let _, filteredSequential = touchedRows filteredPlan

                Expect.isFalse filteredSequential "the path-filtered read scans no table"

                Expect.isTrue
                    (scanNodes filteredPlan
                     |> List.contains ("Index Only Scan", table + "_population_idx"))
                    "the path-filtered heads are read index-only from the covering population index"

                match! facts.QueryPopulation(TestScope.resolved scope, filtered) with
                | Ok result ->
                    Expect.equal result.Stats.SubjectCount 2 "h0001 and h0003; h0002 is excluded"
                    Expect.equal result.Stats.FactCount 2 "the summary counts the matched heads only"
                | Error e -> failtestf "path-filtered population read refused: %s" (FactStoreError.describe e)
            }

            testCaseAsync
                "Phase 1577 — a windowed read examines its window at either end of a 1,095-day series, and an earlier table gains the index"
            <| async {
                // A table of its own, rebuilt per run, so the index the case
                // drops and rebuilds is this case's alone.
                let table = TestTable + "_window"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
                let scope = "window-" + Guid.NewGuid().ToString("N").Substring(0, 12)

                let over (mode: PostgresFactSchemaMode) =
                    usedStore
                        dataSource
                        {
                            liveOptions with
                                Table = table
                                SchemaMode = mode
                        }
                        (events ())
                        None
                        (fun () -> DateTime.UtcNow)

                let s = over AutoMigrate
                let facts = s :> IFactStore

                let drafts = [
                    for subject in 0 .. WindowSubjects - 1 do
                        for d in 0 .. WindowDays - 1 ->
                            spanDraft
                                (sprintf "w%04d" subject)
                                "daily"
                                (days d 1)
                                (sprintf "d%d" d)
                                (decimal ((subject * 31 + d) % 997))
                    // Years of another metric beside the series: a metric's
                    // longest period bounds its own reads, not another's.
                    for y in 0..2 -> spanDraft "w0000" "annual" (days (365 * y) 365) (sprintf "y%d" y) 1m
                ]

                for chunk in List.chunkBySize 5_000 drafts do
                    match! facts.AssertBatch(TestScope.resolved scope, chunk) with
                    | Ok _ -> ()
                    | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

                do! execute (sprintf "VACUUM (ANALYZE) %s" table)

                let read (first: int) = {
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "geography"
                            Path = [ "w0000" ]
                        }
                        (MetricRef "daily") with
                        PeriodOverlaps = Some(days first 30)
                }

                let examined (store: PostgresFactStore) (first: int) = async {
                    let! plan = store.ExplainQuery(scope, read first)
                    return fst (touchedRows plan), buffersRead plan
                }

                let startsOf (store: PostgresFactStore) (first: int) = async {
                    let! answer =
                        (store :> IFactStore).Query(TestScope.resolved scope, read first)
                        |> TestScope.ok

                    return answer |> List.map (fun f -> Instant.toDateTime f.Period.From)
                }

                let lastWindow = WindowDays - 30
                let! startRows, startBuffers = examined s 0
                let! middleRows, middleBuffers = examined s (WindowDays / 2)
                let! endRows, endBuffers = examined s lastWindow
                let! lastStarts = startsOf s lastWindow

                Expect.equal
                    lastStarts
                    [ for d in lastWindow .. WindowDays - 1 -> WindowStart.AddDays(float d) ]
                    "the read answers the last 30 days, in order"

                // The population read's mirror: one day of the metric over
                // every subject, on the first day held.
                let oneDay (day: int) = {
                    PopulationQuery.create (MetricRef "daily") "geography" with
                        PeriodOverlaps = Some(days day 1)
                }

                let examinedDay (store: PostgresFactStore) (day: int) = async {
                    let! plan = store.ExplainPopulation(scope, oneDay day)
                    return fst (touchedRows plan), buffersRead plan
                }

                let! dayRows, dayBuffers = examinedDay s 0

                printfn
                    "Phase 1577: a series of %d daily periods — a 30-day read examined %d rows (%d buffers) at the start, %d (%d) in the middle and %d (%d) at the end; a first-day population read of %d subjects %d (%d)"
                    WindowDays
                    startRows
                    startBuffers
                    middleRows
                    middleBuffers
                    endRows
                    endBuffers
                    WindowSubjects
                    dayRows
                    dayBuffers

                // The stated multiple, two: the window's 30 rows and the
                // one-row reads of the metric's longest period.
                Expect.isLessThanOrEqual endRows 60L "a read of the last 30 days examines at most twice its window"
                Expect.isLessThanOrEqual middleRows 60L "and so does a read of the middle 30"
                Expect.isLessThanOrEqual endRows startRows "and no more than a read of the first 30"

                Expect.isLessThanOrEqual
                    endBuffers
                    (2L * startBuffers)
                    "and reads no more than twice the pages a read of the first 30 does"

                Expect.isLessThanOrEqual
                    dayRows
                    (2L * int64 WindowSubjects)
                    "a one-day population read on the first day examines that day's heads, not the history after it"

                // The falsifier: without the index the store reads as an
                // earlier release did, and its start-up check says why.
                do! execute (sprintf "DROP INDEX %s_span_idx" table)
                let earlier, warnings = traced (fun () -> over VerifyOnly)

                Expect.exists
                    warnings
                    (fun w -> w.Contains(table + "_span_idx"))
                    "the start-up check names the missing index"

                // Unbounded, the planner may answer either end of the
                // history from an index that is narrow there, but none is
                // narrow in the middle, where the read scans half the series;
                // and the first day's population read walks the metric's
                // later heads (an index condition after a range drops entries
                // the plan does not count, so it is read in pages).
                let! unboundedMiddleRows, unboundedMiddleBuffers = examined earlier (WindowDays / 2)
                let! _, unboundedDayBuffers = examinedDay earlier 0
                let! unboundedStarts = startsOf earlier lastWindow

                printfn
                    "Phase 1577: without the index a 30-day read in the middle examined %d rows (%d buffers), and the first-day population read %d buffers"
                    unboundedMiddleRows
                    unboundedMiddleBuffers
                    unboundedDayBuffers

                Expect.isGreaterThanOrEqual
                    unboundedMiddleRows
                    (int64 (WindowDays / 2))
                    "without the index the middle read fetches half the series"

                Expect.isGreaterThanOrEqual
                    unboundedDayBuffers
                    (4L * dayBuffers)
                    "without the index the first day's population read walks the metric's later heads"

                Expect.equal unboundedStarts lastStarts "with or without the bound, the same facts in the same order"

                // A table an earlier release wrote gains the index with no
                // operator step: AutoMigrate builds it, and the read is bounded.
                let migrated, migratedWarnings = traced (fun () -> over AutoMigrate)

                Expect.isFalse
                    (migratedWarnings |> List.exists (fun w -> w.Contains(table + "_span_idx")))
                    "the migrated table has the index"

                let! migratedRows, _ = examined migrated (WindowDays / 2)
                Expect.isLessThanOrEqual migratedRows 60L "the migrated table's read is bounded again"
            }

            testCaseAsync
                "Phase 1577 — a bounded read answers as the unbounded one, over periods of unequal length, superseded and removed"
            <| async {
                let table = TestTable + "_spans"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
                let scope = "spans-" + Guid.NewGuid().ToString("N").Substring(0, 12)

                let over (mode: PostgresFactSchemaMode) =
                    usedStore
                        dataSource
                        {
                            liveOptions with
                                Table = table
                                SchemaMode = mode
                        }
                        (events ())
                        None
                        (steppedClock ())

                let bounded = over AutoMigrate
                let facts = bounded :> IFactStore

                // Days, weeks starting mid-week, thirty-day months, a period
                // longer than every window, and the metric's longest.
                let history = [
                    for d in 0..89 -> days d 1
                    for w in 0..11 -> days (3 + 7 * w) 7
                    for m in 0..2 -> days (15 + 30 * m) 30
                    yield days 10 200
                    yield days (-100) 400
                ]

                let drafts = [
                    for subject in [ "u1"; "u2" ] do
                        for i, period in List.indexed history ->
                            spanDraft subject "mixed" period (sprintf "%s-%d" subject i) (decimal (i * 7 % 23))
                ]

                match! facts.AssertBatch(TestScope.resolved scope, drafts) with
                | Ok _ -> ()
                | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

                let subject (path: string) = {
                    Hierarchy = "geography"
                    Path = [ path ]
                }

                let! seeded =
                    facts.Query(TestScope.resolved scope, FactQuery.forSubjectMetric (subject "u1") (MetricRef "mixed"))
                    |> TestScope.ok

                // As of the seed: before the supersessions below.
                let seededAt = Instant.toDateTime (List.head seeded).AsOf

                let successors = ResizeArray<string>()

                for path, period, tag in [ "u1", days 40 1, "u1-v2"; "u2", days 10 200, "u2-v2" ] do
                    match! facts.Assert(TestScope.resolved scope, spanDraft path "mixed" period tag 99m) with
                    | Ok f ->
                        Expect.isSome f.Supersedes "the second assert supersedes the seeded fact"
                        successors.Add f.FactId
                    | Error e -> failtestf "supersession failed: %s" (FactStoreError.describe e)

                // Rows removed from the table: the metric's longest period
                // (so the bound tightens to the 200-day one), a day and a week.
                let removeRow (path: string) (period: TemporalExtent) =
                    execute (
                        sprintf
                            "DELETE FROM %s WHERE scope = '%s' AND path = ARRAY['%s'] AND period_from_ticks = %d AND period_to_ticks = %d"
                            table
                            scope
                            path
                            (Instant.toDateTime period.From).Ticks
                            (Instant.toDateTime period.To).Ticks
                    )

                do! removeRow "u1" (days (-100) 400)
                do! removeRow "u2" (days (-100) 400)
                do! removeRow "u1" (days 60 1)
                do! removeRow "u2" (days 38 7)

                let now = DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)

                let windows = [
                    for width in [ 1; 2; 7; 30; 75 ] do
                        for first in -120..13..320 -> days first width
                ]

                let reads (window: TemporalExtent) : FactQuery list = [
                    for asOf in [ seededAt; now ] do
                        let point = {
                            FactQuery.forSubjectMetric (subject "u1") (MetricRef "mixed") with
                                PeriodOverlaps = Some window
                                AsOf = Some asOf
                        }

                        point
                        { point with IncludeSuperseded = true }

                        {
                            FactQuery.all with
                                SubjectBranch = Some(SubjectBranch.ofHierarchy "geography")
                                Metric = Some(MetricRef "mixed")
                                PeriodOverlaps = Some window
                                AsOf = Some asOf
                        }
                ]

                let populations (window: TemporalExtent) : PopulationQuery list = [
                    for asOf in [ seededAt; now ] ->
                        {
                            PopulationQuery.create (MetricRef "mixed") "geography" with
                                PeriodOverlaps = Some window
                                AsOf = Some asOf
                        }
                ]

                let answers (store: PostgresFactStore) = async {
                    let found = ResizeArray<string>()

                    for window in windows do
                        for query in reads window do
                            let! answer = (store :> IFactStore).Query(TestScope.resolved scope, query) |> TestScope.ok
                            found.Add(sprintf "%A" (answer |> List.map (fun f -> f.FactId, f.Period, f.Value)))

                        for query in populations window do
                            match! (store :> IFactStore).QueryPopulation(TestScope.resolved scope, query) with
                            | Ok result -> found.Add(sprintf "%A" result)
                            | Error e -> found.Add("refused: " + FactStoreError.describe e)

                    return List.ofSeq found
                }

                // The bound ran: the bounded store's plan reads the index.
                let! plan =
                    bounded.ExplainQuery(
                        scope,
                        {
                            FactQuery.forSubjectMetric (subject "u1") (MetricRef "mixed") with
                                PeriodOverlaps = Some(days 100 30)
                        }
                    )

                let query = {
                    FactQuery.forSubjectMetric (subject "u1") (MetricRef "mixed") with
                        PeriodOverlaps = Some(days 100 30)
                }

                // What holds whichever way the server shapes the plan (on a
                // table this small, PostgreSQL 16 aggregates the span index's
                // rows where 17 reads one): the longest period is looked up
                // from the span index, and the read's range is closed at both
                // ends by it.
                let lookupAndBound (plan: string) =
                    use doc = JsonDocument.Parse plan
                    let mutable lookup = false
                    let conditions = ResizeArray<string>()

                    let rec walk (inInitPlan: bool) (node: JsonElement) =
                        let initPlan =
                            inInitPlan
                            || (match node.TryGetProperty "Subplan Name" with
                                | true, name -> name.GetString().StartsWith "InitPlan"
                                | _ -> false)

                        match node.TryGetProperty "Index Name" with
                        | true, index when initPlan && index.GetString() = table + "_span_idx" -> lookup <- true
                        | _ -> ()

                        for name in [ "Index Cond"; "Filter" ] do
                            match node.TryGetProperty name with
                            | true, condition -> conditions.Add(condition.GetString())
                            | _ -> ()

                        match node.TryGetProperty "Plans" with
                        | true, plans ->
                            for child in plans.EnumerateArray() do
                                walk initPlan child
                        | _ -> ()

                    for entry in doc.RootElement.EnumerateArray() do
                        walk false (entry.GetProperty "Plan")

                    let closes (bound: string) =
                        conditions |> Seq.exists (fun c -> c.Contains bound)

                    lookup, closes "period_from_ticks > (" && closes "period_to_ticks < ("

                let! plan = bounded.ExplainQuery(scope, query)
                let lookup, closed = lookupAndBound plan
                Expect.isTrue lookup "the bounded read looks up the metric's longest period in the span index"
                Expect.isTrue closed "and closes the read's range at both ends by it"

                let! withBound = answers bounded

                do! execute (sprintf "DROP INDEX %s_span_idx" table)
                let unbounded, _ = traced (fun () -> over VerifyOnly)

                // The falsifier: without the index neither holds.
                let! unboundedPlan = unbounded.ExplainQuery(scope, query)
                let unboundedLookup, unboundedClosed = lookupAndBound unboundedPlan
                Expect.isFalse unboundedLookup "without the index no longest period is looked up"
                Expect.isFalse unboundedClosed "and the read's range is not closed by one"

                let! withoutBound = answers unbounded

                let nonEmpty = withBound |> List.filter (fun a -> a <> "[]") |> List.length

                printfn
                    "Phase 1577: %d windows, %d answers, %d non-empty, compared with and without the bound"
                    windows.Length
                    withBound.Length
                    nonEmpty

                Expect.isGreaterThan
                    nonEmpty
                    (withBound.Length / 2)
                    "most windows hold facts, so the comparison is not vacuous"

                for successor in successors do
                    Expect.exists withBound (fun a -> a.Contains successor) "each successor is among the answers"

                Expect.sequenceEqual withoutBound withBound "every read answers the same facts in the same order"
            }

            testCaseAsync
                "Phase 1578 — a batch write's lookups probe the primary key or the head index of a never-analysed table, at 1,000 and at 100,000 facts held"
            <| async {
                let clock = Diagnostics.Stopwatch.StartNew()
                let table = TestTable + "_unanalysed"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
                let scope = "unanalysed-" + Guid.NewGuid().ToString("N").Substring(0, 12)

                let s =
                    usedStore dataSource { liveOptions with Table = table } (events ()) None (fun () -> DateTime.UtcNow)

                let facts = s :> IFactStore

                // Statistics this table never gathers: off before its first
                // row, so a server whose autovacuum runs cannot analyse it.
                do! execute (sprintf "ALTER TABLE %s SET (autovacuum_enabled = false)" table)

                let batch = 960
                let subject (i: int) = sprintf "u%06d" i

                let write (drafts: FactDraft list) = async {
                    match! facts.AssertBatch(TestScope.resolved scope, drafts) with
                    | Ok receipt ->
                        Expect.equal
                            (receipt.AssertedCount + receipt.SupersedingCount)
                            drafts.Length
                            "every fact of the batch was written"
                    | Error e -> failtestf "write failed: %s" (FactStoreError.describe e)
                }

                let drafts (first: int) (count: int) (tag: string) = [
                    for i in first .. first + count - 1 ->
                        draftFor (subject i) "load" (tag + subject i) (decimal (i % 1000))
                ]

                // The heads of `batch` subjects from `first`, as
                // (content address, lineage hash).
                let heads (first: int) = async {
                    use cmd =
                        dataSource.CreateCommand(
                            sprintf
                                "SELECT fact_id, lineage_hash FROM %s WHERE scope = @scope AND is_head AND path[1] BETWEEN @lo AND @hi"
                                table
                        )

                    cmd.Parameters.AddWithValue("scope", scope) |> ignore
                    cmd.Parameters.AddWithValue("lo", subject first) |> ignore
                    cmd.Parameters.AddWithValue("hi", subject (first + batch - 1)) |> ignore
                    use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                    let found = ResizeArray<string * string>()

                    while reader.Read() do
                        found.Add((reader.GetString 0, reader.GetString 1))

                    return List.ofSeq found
                }

                let explain = explainList dataSource scope

                // The five lookups of a batch write over the heads of `first`
                // onwards: a first write (none stored) and a second over the
                // same lineages, which clears the heads it supersedes. The
                // clear goes last, since a rolled-back update leaves entries
                // a later probe of the same rows would also read.
                let lookups (first: int) = async {
                    let! stored = heads first
                    Expect.equal stored.Length batch "the batch's subjects each hold a head"
                    let ids = stored |> List.map fst
                    let lineages = stored |> List.map snd
                    let fresh = [ for _ in 1..batch -> Guid.NewGuid().ToString("N") ]
                    let! existing = explain (Sql.existing table) "ids" fresh
                    let! firstHeads = explain (Sql.headsOf table) "lineages" fresh
                    let! secondHeads = explain (Sql.headsOf table) "lineages" lineages
                    let! byIds = explain (Sql.getByIds table) "ids" ids
                    let! clear = explain (Sql.clearHeads table) "ids" ids

                    return [
                        "already-stored check", existing
                        "heads of new lineages", firstHeads
                        "heads of stored lineages", secondHeads
                        "fetch by id", byIds
                        "clear of superseded heads", clear
                    ]
                }

                // A second write over the same `batch` lineages, timed.
                let rewrite (first: int) = async {
                    let timer = Diagnostics.Stopwatch.StartNew()
                    do! write (drafts first batch "v2-")
                    return timer.Elapsed.TotalMilliseconds * 1000.0 / float batch
                }

                do! write (drafts 0 1_000 "v1-")
                let! small = lookups 0
                let! smallMicros = rewrite 0

                for chunk in List.chunkBySize 33_000 (drafts 1_000 99_000 "v1-") do
                    do! write chunk

                let! large = lookups 1_000
                let! largeMicros = rewrite 1_000

                let! analysed = async {
                    use cmd =
                        dataSource.CreateCommand(
                            "SELECT coalesce(last_analyze, last_autoanalyze) IS NULL FROM pg_stat_user_tables WHERE relname = @table"
                        )

                    cmd.Parameters.AddWithValue("table", table) |> ignore
                    let! never = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return not (unbox<bool> never)
                }

                Expect.isFalse analysed "the table's statistics were never gathered"

                // The citation index is keyed (scope, fact_id) as the
                // primary key is, so a probe through it is the same probe.
                let probes =
                    set [ table + "_pkey"; Sql.citationIndexName table; table + "_head_idx" ]

                for (statement, smallPlan), (_, largePlan) in List.zip small large do
                    let smallRows = fst (touchedRows smallPlan)
                    let largeRows = fst (touchedRows largePlan)
                    let smallPages = buffersRead smallPlan
                    let largePages = buffersRead largePlan

                    let indexesOf (plan: string) =
                        scanNodes plan |> List.map snd |> List.filter (fun i -> i <> "")

                    let indexes = indexesOf smallPlan @ indexesOf largePlan

                    printfn
                        "Phase 1578: the %s for %d ids examined %d rows (%d buffers) at 1,000 facts held and %d (%d) at 100,000; indexes %A"
                        statement
                        batch
                        smallRows
                        smallPages
                        largeRows
                        largePages
                        (List.distinct indexes)

                    for plan in [ smallPlan; largePlan ] do
                        Expect.isFalse (snd (touchedRows plan)) (statement + ": no sequential scan")
                        Expect.isNonEmpty (indexesOf plan) (statement + ": an index answers it")

                    Expect.all
                        indexes
                        probes.Contains
                        (statement
                         + ": the primary key or the head index answers it, not an index that leads with the scope alone")

                    // Each id is one probe: at most the row it finds, read
                    // from the index and the heap, and for the clear the row
                    // it updates.
                    for rows in [ smallRows; largeRows ] do
                        Expect.isLessThanOrEqual
                            rows
                            (int64 (3 * batch))
                            (statement + ": a bounded number of rows per id")

                    // A probe deepens with the index, a level per hundredfold
                    // or so; a walk of the scope grows with every fact.
                    Expect.isLessThanOrEqual
                        largePages
                        (2L * smallPages)
                        (statement + ": the pages read do not grow with the facts held")

                printfn
                    "Phase 1578: a second write of %d facts cost %.0f us a fact at 1,000 facts held and %.0f at 100,000; the case took %.1f s"
                    batch
                    smallMicros
                    largeMicros
                    clock.Elapsed.TotalSeconds

                let! superseded = async {
                    use cmd =
                        dataSource.CreateCommand(
                            sprintf "SELECT count(*) FROM %s WHERE scope = @scope AND NOT is_head" table
                        )

                    cmd.Parameters.AddWithValue("scope", scope) |> ignore
                    let! count = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return unbox<int64> count
                }

                Expect.equal superseded (int64 (2 * batch)) "each second write superseded its batch's heads"
            }

            testCaseAsync
                "a start-up that builds the span index waits for a transaction already open, past the data source's command timeout"
            <| async {
                let table = TestTable + "_slowstart"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
                let options = { liveOptions with Table = table }

                let build (source: NpgsqlDataSource) =
                    usedStore source options (events ()) None (fun () -> DateTime.UtcNow)

                (build dataSource :> IDisposable).Dispose()
                do! execute (sprintf "DROP INDEX %s_span_idx" table)

                // A transaction holding a snapshot: a CONCURRENTLY build
                // waits for it to end before the index is valid.
                use! holder = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

                use! held =
                    holder.BeginTransactionAsync(Data.IsolationLevel.RepeatableRead).AsTask()
                    |> Async.AwaitTask

                use snapshot = new NpgsqlCommand("SELECT 1", holder, held)
                let! _ = snapshot.ExecuteScalarAsync() |> Async.AwaitTask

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
                    "the build waited for the open transaction, beyond the one-second command timeout"

                let! valid = async {
                    use cmd =
                        dataSource.CreateCommand(
                            "SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass(@index)"
                        )

                    cmd.Parameters.AddWithValue("index", table + "_span_idx") |> ignore
                    let! found = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return found = box true
                }

                Expect.isTrue valid "the span index was built and is valid"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a write's lookups by id in a scope the statistics have not seen probe the primary key or the head index"
            <| async {
                let table = TestTable + "_unseen"
                let! scope = unseenScope table
                let ids = [ for _ in 1..200 -> Guid.NewGuid().ToString("N") ]
                let explain = explainList dataSource scope
                // The citation index is keyed (scope, fact_id) as the
                // primary key is, so a probe through it is the same probe.
                let probes =
                    set [ table + "_pkey"; Sql.citationIndexName table; table + "_head_idx" ]

                for statement, sql, name in
                    [
                        "already-stored check", Sql.existing table, "ids"
                        "fetch by id", Sql.getByIds table, "ids"
                        "heads of lineages", Sql.headsOf table, "lineages"
                    ] do
                    let! plan = explain sql name ids
                    let indexes = scanNodes plan |> List.map snd |> List.filter (fun i -> i <> "")
                    let rows, sequential = touchedRows plan

                    printfn
                        "Unseen scope: the %s for %d ids examined %d rows; indexes %A"
                        statement
                        ids.Length
                        rows
                        indexes

                    Expect.isFalse sequential (statement + ": no sequential scan")
                    Expect.isNonEmpty indexes (statement + ": an index answers it")

                    Expect.all
                        indexes
                        probes.Contains
                        (statement
                         + ": the primary key or the head index answers it, not an index the scope leads")

                    Expect.isLessThanOrEqual
                        rows
                        (int64 (2 * ids.Length))
                        (statement + ": a bounded number of rows per id")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a read of one fact or one lineage in a scope the statistics have not seen probes the primary key or the lineage index"
            <| async {
                let table = TestTable + "_unseen_one"
                let! scope = unseenScope table

                let md5 (text: string) =
                    Convert.ToHexStringLower(Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes text))

                let explain = explainOne dataSource scope

                // Both are measured before either is judged, so a failure
                // shows each statement's plan.
                let! measured =
                    [
                        "read by id", Sql.getById table, "fact_id", md5 "f5", table + "_pkey"
                        "read of a lineage",
                        Sql.lineage table,
                        "lineage",
                        md5 ("l" + scope + "5"),
                        table + "_lineage_idx"
                    ]
                    |> List.map (fun (statement, sql, name, value, index) -> async {
                        let! plan = explain sql name value
                        let indexes, rows, sequential, pages = planFigures statement plan
                        return statement, index, indexes, rows, sequential, pages
                    })
                    |> Async.Sequential

                for statement, index, indexes, rows, sequential, pages in measured do
                    Expect.isFalse sequential (statement + ": no sequential scan")
                    Expect.contains (byKey table index) indexes (statement + ": the index on (scope, key) answers it")
                    Expect.equal rows 1L (statement + ": the one stored row, and no other, is examined")
                    Expect.isLessThanOrEqual pages 10L (statement + ": a few pages, not the scope's")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "an as-of read in a scope the statistics have not seen probes each superseded fact's successor by key"
            <| async {
                let table = TestTable + "_unseen_asof"
                let! scope = unseenScope table

                // The scope's first 10,000 facts are superseded after the
                // read's instant (42 < 50 < 100), so the read answers every
                // one of them from history and asks of each whether a
                // successor was written by then.
                do!
                    execute (
                        sprintf
                            "UPDATE %s SET is_head = false WHERE scope = '%s' AND fact_id IN (SELECT md5('f' || i) FROM generate_series(1, 10000) i)"
                            table
                            scope
                    )

                do!
                    execute (
                        sprintf
                            "INSERT INTO %s (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload) SELECT '%s', md5('g' || i), 'geography', ARRAY['s' || i], 'load', i, i + 864000000000, 'rollup', md5('l' || '%s' || i), 100, now(), md5('f' || i), true, i, '{}' FROM generate_series(1, 10000) i"
                            table
                            scope
                            scope
                    )

                // The statement as the store issues it, from its list of the
                // statements that bind the scope.
                let! plan =
                    explainBound
                        dataSource
                        scope
                        (Sql.scopeBoundStatements table |> List.find _.Contains("UNION ALL"))
                        (fun cmd -> cmd.Parameters.AddWithValue("t", 50L) |> ignore)

                let indexes, rows, sequential, pages = planFigures "as-of read" plan
                let compared = joinFilterRows plan
                printfn "Unseen scope: the as-of read's joins discarded %d rows" compared

                use doc = JsonDocument.Parse plan
                let answered = planCount (doc.RootElement[0].GetProperty "Plan") "Actual Rows"

                Expect.equal answered 20_000L "every fact of the scope is visible at the instant"
                Expect.isFalse sequential "no sequential scan"

                Expect.contains indexes (table + "_succ_idx") "the successor check reads the supersession index"

                Expect.isLessThanOrEqual
                    rows
                    100_000L
                    "each fact is examined a bounded number of times, not once per superseded fact"

                Expect.isLessThanOrEqual pages 200_000L "the pages of a few probes per fact, not of the scope per fact"

                Expect.isLessThanOrEqual
                    compared
                    20_000L
                    "the successor check is not a comparison of every superseded fact with every row of the scope"

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a read of one subject at a recent instant in a scope the statistics have not seen reads that subject, not the scope"
            <| async {
                let table = TestTable + "_unseen_subject"
                let! scope = unseenScope table

                let asOf, history = asOfAndHistory table true
                let bind = bindRead 1000L (Some "s7")

                // The heads read holds a UNION ALL of its own, so the last
                // one joins the as-of read's two parts.
                let joined = asOf.LastIndexOf "UNION ALL"

                let parts = [
                    "heads at the instant", asOf.Substring(0, joined)
                    "versions superseded after it", asOf.Substring(joined + "UNION ALL".Length)
                    "full history", history
                ]

                // Every part is measured before any is judged, so a failure
                // shows each part's plan.
                let! measured =
                    parts
                    |> List.map (fun (part, sql) -> async {
                        let! plan = explainBound dataSource scope sql bind
                        let _, rows, sequential, pages = planFigures part plan
                        return part, rows, sequential, pages
                    })
                    |> Async.Sequential

                for name, read in [ "as-of read", asOf; "full history", history ] do
                    let! whole = explainBound dataSource scope read bind
                    use doc = JsonDocument.Parse whole
                    let answered = planCount (doc.RootElement[0].GetProperty "Plan") "Actual Rows"
                    Expect.equal answered 1L (name + ": the subject's one fact, written by the instant")

                for part, rows, sequential, pages in measured do
                    Expect.isFalse sequential (part + ": no sequential scan")

                    Expect.isLessThanOrEqual
                        rows
                        10L
                        (part + ": the rows of the subject or of the range, not of the scope")

                    Expect.isLessThanOrEqual pages 20L (part + ": a few pages, not the scope's")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a read of a scope that holds nearly the whole table reads the table once, not a page per index entry"
            <| async {
                let table = TestTable + "_dominated"
                do! freshTable table
                // The rows lie in no index's order, and are too wide for many
                // to share a page, so a read through an index visits a page
                // per row.
                let insertShuffled scopeOf =
                    insertSized "i" "repeat('x', 300)" table scopeOf "'s' || i" "i" "md5(i::text)" 1

                do! insertShuffled "'team-' || (i % 50)" 550
                do! insertShuffled "'big'" 20_000
                do! execute (sprintf "VACUUM ANALYZE %s" table)
                let asOf, history = asOfAndHistory table false

                let! measured =
                    [ "whole-scope as-of read", asOf; "whole-scope history", history ]
                    |> List.map (fun (read, sql) -> async {
                        let! plan = explainBound dataSource "big" sql (bindRead 100_000L None)
                        let _, _, _, pages = planFigures read plan
                        use doc = JsonDocument.Parse plan
                        return read, planCount (doc.RootElement[0].GetProperty "Plan") "Actual Rows", pages
                    })
                    |> Async.Sequential

                for read, answered, pages in measured do
                    Expect.equal answered 20_000L (read + ": every fact of the scope")
                    Expect.isLessThanOrEqual pages 2_000L (read + ": the table's pages, not one per fact")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a read of a subject a small scope does not hold, in a table one other scope fills, finds that out by key"
            <| async {
                let table = TestTable + "_absent"
                do! freshTable table
                // The subject is most of the large scope, so the table's
                // statistics call it common; the small scope has none of it.
                do!
                    insertFacts
                        table
                        "'big'"
                        "CASE WHEN i % 10 = 0 THEN 's' || i ELSE 'all' END"
                        "i"
                        "md5(i::text)"
                        1
                        60_000

                do! insertFacts table "'small'" "'s' || i" "i" "md5(i::text)" 1 2_000
                do! execute (sprintf "VACUUM ANALYZE %s" table)
                let asOf, history = asOfAndHistory table true

                let! measured =
                    [ "absent subject's as-of read", asOf; "absent subject's history", history ]
                    |> List.map (fun (read, sql) -> async {
                        let! plan = explainBound dataSource "small" sql (bindRead 100_000L (Some "all"))
                        let _, rows, _, pages = planFigures read plan
                        return read, rows, pages
                    })
                    |> Async.Sequential

                for read, rows, pages in measured do
                    Expect.isLessThanOrEqual rows 10L (read + ": no row of the scope is examined to find none")
                    Expect.isLessThanOrEqual pages 20L (read + ": a few pages, not the scope's")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync "a subject below, at and above the bounded probe's length answers as a plain read does"
            <| async {
                let table = TestTable + "_subject_cap"
                do! freshTable table

                let cap = capOver table "period_from_ticks"

                // Ten facts more than the window of the last read holds, so
                // the subject and its window both meet the cap.
                for held in cap - 1 .. cap + 11 do
                    let inWindow = held - 10
                    let scope = sprintf "holds-%d" held
                    // One fact in ten was written by instant 50, so nine in
                    // ten are read by the probe and refused outside it.
                    do!
                        insertFacts
                            table
                            (sprintf "'%s'" scope)
                            "'one'"
                            "CASE WHEN i % 10 = 0 THEN 10 ELSE 100 END"
                            "i"
                            1
                            held

                    do! insertFacts table (sprintf "'%s'" scope) "'s' || i" "10" "i" 2_001 2_300

                    let label = sprintf "a subject of %d facts" held
                    let! early = expectPlainAnswers (label + ", most written later") table scope 50L (Some "one")
                    Expect.equal early (held / 10, held / 10) (label + ": the facts written by the early instant")
                    let! late = expectPlainAnswers label table scope 1_000L (Some "one")
                    Expect.equal late (held, held) (label + ": every fact of the subject")

                    // The same subject through a window of one metric, which
                    // is counted within the window. The window's facts are
                    // the subject's, less the first ten.
                    let window =
                        Sql.scopeBoundStatements table
                        |> List.find (fun statement ->
                            statement.Contains "f.as_of_ticks <= @t" && statement.Contains "@period_from")

                    let bind (cmd: NpgsqlCommand) =
                        bindRead 1_000L (Some "one") cmd
                        cmd.Parameters.AddWithValue("metric", "load") |> ignore
                        cmd.Parameters.AddWithValue("period_from", 864_000_000_010L) |> ignore
                        cmd.Parameters.AddWithValue("period_to", 864_000_010_000L) |> ignore

                    let! expected =
                        idsOf
                            scope
                            (sprintf
                                "SELECT p.fact_id FROM %s p WHERE p.scope = @scope AND p.as_of_ticks <= @t AND p.hierarchy = @hierarchy AND p.path = @path AND p.metric = @metric AND p.period_from_ticks < @period_to AND @period_from < p.period_to_ticks"
                                table)
                            bind

                    let! found = idsOf scope window bind
                    Expect.hasLength expected inWindow (label + ": the facts the window holds")
                    Expect.equal found expected (label + ": the windowed read answers them")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "a range of later versions below, at and above the bounded probe's length answers as a plain read does"
            <| async {
                let table = TestTable + "_later_cap"
                do! freshTable table

                let cap = capOver table "as_of_ticks"

                for later in [ cap - 1; cap; cap + 1 ] do
                    let scope = sprintf "later-%d" later
                    do! insertFacts table (sprintf "'%s'" scope) "'s' || i" "10" "i" 1 300
                    // Facts 1 to 20 were superseded before the instant; the
                    // `later` facts after it supersede one of the rest each,
                    // but for five that supersede nothing.
                    do! insertFacts table (sprintf "'%s'" scope) "'s' || (i - 1000)" "20" "i" 1_001 1_020
                    do! insertFacts table (sprintf "'%s'" scope) "'s' || (i - 2000)" "100" "i" 2_021 (2_020 + later)

                    do!
                        execute (
                            sprintf
                                "UPDATE %s f SET supersedes = md5('f' || (f.period_from_ticks %% 1000)) WHERE f.scope = '%s' AND f.period_from_ticks > 1000 AND f.period_from_ticks <= %d"
                                table
                                scope
                                (2_020 + later - 5)
                        )

                    do!
                        execute (
                            sprintf
                                "UPDATE %s f SET is_head = false WHERE f.scope = '%s' AND f.fact_id IN (SELECT s.supersedes FROM %s s WHERE s.scope = '%s')"
                                table
                                scope
                                table
                                scope
                        )

                    let label = sprintf "%d versions after the instant" later
                    let! whole = expectPlainAnswers label table scope 50L None
                    Expect.equal whole (300, 320) (label + ": the versions in force at the instant, and all written")
                    let! one = expectPlainAnswers (label + ", one subject") table scope 50L (Some "s21")
                    Expect.equal one (1, 1) (label + ": the one version of a subject superseded after the instant")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync
                "the facts without a taint node in a scope the statistics have not seen probe the taint index by key"
            <| async {
                let table = TestTable + "_unseen_taint"
                let! scope = unseenScope table
                do! execute (sprintf "ALTER TABLE %s_taint SET (autovacuum_enabled = false)" table)

                // The taint index's statistics are gathered over the other
                // scopes' nodes; half the scope under test is given one after.
                do!
                    execute (
                        sprintf
                            "INSERT INTO %s_taint (scope, fact_id, node) SELECT scope, fact_id, '{}' FROM %s WHERE scope LIKE 'team-%%'"
                            table
                            table
                    )

                do! execute (sprintf "ANALYZE %s_taint" table)

                do!
                    execute (
                        sprintf
                            "INSERT INTO %s_taint (scope, fact_id, node) SELECT scope, fact_id, '{}' FROM %s WHERE scope = '%s' AND right(fact_id, 1) < '8'"
                            table
                            table
                            scope
                    )

                // The statements as the store issues them, from its list of the
                // statements that bind the scope: the facts with no node, and
                // then, with none left, every node with the check that none is.
                let statements =
                    Sql.scopeBoundStatements table |> List.filter _.Contains(table + "_taint t")

                Expect.hasLength statements 2 "the gap read and the node read"

                for statement in statements do
                    let! plan = explainBound dataSource scope statement ignore
                    let indexes, rows, sequential, pages = planFigures "taint gap read" plan
                    let compared = joinFilterRows plan
                    printfn "Unseen scope: the taint gap read's joins discarded %d rows" compared

                    Expect.isFalse sequential "no sequential scan"
                    Expect.contains indexes (table + "_taint_pkey") "the taint index answers the check"

                    Expect.isLessThanOrEqual
                        rows
                        60_000L
                        "each fact is examined a bounded number of times, not once per taint node"

                    Expect.isLessThanOrEqual pages 120_000L "the pages of one probe per fact, not of the scope per fact"

                    Expect.isLessThanOrEqual
                        compared
                        20_000L
                        "the check is not a comparison of every fact with every taint node of the scope"

                    do!
                        execute
                            $"INSERT INTO {table}_taint (scope, fact_id, node) SELECT scope, fact_id, '{{}}' FROM {table} WHERE scope = '{scope}' ON CONFLICT DO NOTHING"

                do! execute (sprintf "DROP TABLE IF EXISTS %s, %s_taint CASCADE" table table)
            }

            testCaseAsync
                "the migration's re-key, drop and re-lineage of one row in a scope the statistics have not seen probe by key"
            <| async {
                let table = TestTable + "_unseen_migrate"
                let! scope = unseenScope table

                let md5 (text: string) =
                    Convert.ToHexStringLower(Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes text))

                let text (name: string) (value: string) (cmd: NpgsqlCommand) =
                    cmd.Parameters.AddWithValue(name, value) |> ignore

                // Measured before judged, so a failure shows each plan.
                let! measured =
                    [
                        "re-key of a row",
                        MigrationSql.rekeyRow table,
                        (fun cmd ->
                            text "from" (md5 "f5") cmd
                            text "to" (md5 "rekeyed") cmd
                            text "supersedes" "" cmd
                            text "payload" "{}" cmd),
                        table + "_pkey"
                        "drop of a row", MigrationSql.deleteRow table, text "from" (md5 "f6"), table + "_pkey"
                        "re-lineage of a lineage",
                        MigrationSql.scopeBoundStatements table
                        |> List.find _.Contains("SET lineage_hash"),
                        (fun cmd ->
                            text "from" (md5 ("l" + scope + "7")) cmd
                            text "to" (md5 "relineaged") cmd),
                        table + "_lineage_idx"
                    ]
                    |> List.map (fun (statement, sql, bind, index) -> async {
                        let! plan = explainBound dataSource scope sql bind
                        let indexes, rows, sequential, pages = planFigures statement plan
                        return statement, index, indexes, rows, sequential, pages
                    })
                    |> Async.Sequential

                for statement, index, indexes, rows, sequential, pages in measured do
                    Expect.isFalse sequential (statement + ": no sequential scan")

                    Expect.contains
                        (byKey table index)
                        indexes
                        (statement + ": the index on (scope, key) finds the row")

                    Expect.equal rows 1L (statement + ": the one stored row, and no other, is examined")
                    Expect.isLessThanOrEqual pages 10L (statement + ": a few pages, not the scope's")

                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" table)
            }

            testCaseAsync "Phase 1579 — a browse series read of 364 days decodes no stored fact"
            <| async {
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let store =
                    usedStore dataSource liveOptions events (Some dailyRegistry) (fun () -> DateTime.UtcNow)

                Expect.isTrue (box store :? IFactSeriesRowRead) "the store answers the browse's series read as rows"

                let writer, deps = dailyDeps store events (fun () -> DateTime.UtcNow)
                let scope = TestScope.resolved (newScope ())
                do! writeDaily writer scope (dailyRows "a1" [ 0..1094 ] (fun i -> decimal i + 0.25m))

                let read (points: int) =
                    match
                        FactBrowseHandler.querySeries deps scope "u" (lastDays 1095 points)
                        |> Async.RunSynchronously
                    with
                    | Ok s -> s
                    | Error e -> failtestf "series: %s" e

                let before = store.FactsDecoded
                let year = read 364
                let decoded = store.FactsDecoded - before

                Expect.equal year.Points.Length 364 "every day of the window is a point"
                Expect.equal decoded 0L "no stored fact was decoded for a point the columns answer"

                Expect.equal
                    (year.Points |> List.map _.Value)
                    [ for i in 731..1094 -> Some(decimal i + 0.25m) ]
                    "each point carries its own day's value, in day order"

                Expect.equal
                    (year.Points |> List.map _.PeriodLabel)
                    [ for i in 731..1094 -> (day i).Label ]
                    "and its own day's label"

                // What the read costs, recorded for the migration page.
                for points in [ 30; 364; 1095 ] do
                    read points |> ignore

                    let samples = [
                        for _ in 1..9 ->
                            let allocated = GC.GetTotalAllocatedBytes true
                            let decodedBefore = store.FactsDecoded
                            let sw = Diagnostics.Stopwatch.StartNew()
                            read points |> ignore

                            sw.Elapsed.TotalMilliseconds,
                            float (GC.GetTotalAllocatedBytes true - allocated) / 1024.0,
                            store.FactsDecoded - decodedBefore
                    ]

                    let median (xs: float list) = (List.sort xs)[xs.Length / 2]

                    printfn
                        "Phase 1579: a series read of %d points took a median %.2f ms and allocated %.0f KB, decoding %d stored facts"
                        points
                        (median (samples |> List.map (fun (ms, _, _) -> ms)))
                        (median (samples |> List.map (fun (_, kb, _) -> kb)))
                        (samples |> List.sumBy (fun (_, _, d) -> d))

                let drafts = [
                    for i in 0..1094 ->
                        {
                            draftFor "w1" "close" (sprintf "w%d" i) (decimal i + 0.25m) with
                                Period = day i
                        }
                ]

                // A store over a table as an earlier release left it: no row
                // columns, and a role that may not add them.
                let plainTable = TestTable + "_norow"
                do! execute (sprintf "DROP TABLE IF EXISTS %s CASCADE" plainTable)

                usedStore dataSource { liveOptions with Table = plainTable } events None (fun () -> DateTime.UtcNow)
                |> ignore

                do! execute (sprintf "ALTER TABLE %s DROP COLUMN disclosure, DROP COLUMN period_label" plainTable)

                let plain =
                    usedStore
                        dataSource
                        {
                            liveOptions with
                                Table = plainTable
                                SchemaMode = VerifyOnly
                        }
                        events
                        (Some dailyRegistry)
                        (fun () -> DateTime.UtcNow)

                // Each write a fresh scope, the two stores taking turns.
                let timeWrite (target: PostgresFactStore) =
                    let scope = TestScope.resolved (newScope ())
                    let sw = Diagnostics.Stopwatch.StartNew()

                    match (target :> IFactStore).AssertBatch(scope, drafts) |> Async.RunSynchronously with
                    | Ok _ -> ()
                    | Error e -> failtestf "write: %s" (FactStoreError.describe e)

                    sw.Elapsed.TotalMilliseconds, scope

                let pairs = [ for _ in 1..7 -> timeWrite plain, timeWrite store ]

                let rowSize (table: string) (scope: ResolvedScope) = async {
                    use cmd =
                        dataSource.CreateCommand(
                            sprintf "SELECT avg(pg_column_size(t.*))::float8 FROM %s t WHERE t.scope = @scope" table
                        )

                    cmd.Parameters.AddWithValue("scope", scope.ScopeId) |> ignore
                    let! size = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return unbox<float> size
                }

                let! plainRow = rowSize plainTable (snd (fst pairs.Head))
                let! row = rowSize TestTable (snd (snd pairs.Head))
                let medianOf (xs: float list) = (List.sort xs)[xs.Length / 2]

                printfn
                    "Phase 1579: a batch of 1,095 facts was written in a median %.1f ms without the row columns and %.1f ms with them; a row is %.0f bytes without and %.0f with"
                    (pairs |> List.map (fst >> fst) |> medianOf)
                    (pairs |> List.map (snd >> fst) |> medianOf)
                    plainRow
                    row

                // The earlier table reads and writes as before, and the browse
                // reads it as facts.
                let plainScope = snd (fst pairs.Head)

                let! declined =
                    (rowReadOf plain)
                        .QuerySeriesRows(
                            plainScope,
                            {
                                FactQuery.all with
                                    Metric = Some(MetricRef "close")
                                    Method = Some(Computed("rollup", "1", "p0"))
                            }
                        )

                Expect.isNone declined "a table without the row columns answers no rows"

                let! stored =
                    (plain :> IFactStore)
                        .Query(
                            plainScope,
                            {
                                FactQuery.all with
                                    Metric = Some(MetricRef "close")
                            }
                        )

                Expect.equal (stored |> Result.map List.length) (Ok 1095) "and every fact written to it reads back"
            }

            testCaseAsync
                "Phase 1579 — the row read equals the Query read over a superseded point, a removed row, a restricted point and an earlier instant"
            <| async {
                // A clock that moves a second a reading, or stands where a
                // case sets it.
                let mutable now = DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
                let mutable frozen: DateTime option = None
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let store =
                    usedStore dataSource liveOptions events (Some dailyRegistry) (fun () ->
                        match frozen with
                        | Some t -> t
                        | None ->
                            now <- now.AddSeconds 1.0
                            now)

                let facts = store :> IFactStore
                let rows = rowReadOf store
                let scope = TestScope.resolved (newScope ())
                let method = Computed("close-rollup", "v1", "daily-close")

                let draft (sku: string) (i: int) (value: FactValue) (tag: string) : FactDraft = {
                    draftFor sku "close" (sprintf "%s-%s-%d" tag sku i) 0m with
                        Subject = {
                            Hierarchy = "products"
                            Path = [ "acme"; sku ]
                        }
                        Value = value
                        Period = day i
                        Method = method
                        Disclosure =
                            if sku = "a1" && i = 7 then
                                Restricted "licence-x"
                            else
                                Disclosure.Surfaceable
                }

                let write (drafts: FactDraft list) = async {
                    match! facts.AssertBatch(scope, drafts) with
                    | Ok _ -> ()
                    | Error e -> failtestf "write: %s" (FactStoreError.describe e)
                }

                do!
                    write (
                        [
                            for sku in [ "a1"; "a2" ] do
                                for i in 0..9 -> draft sku i (KernelFixtures.scalar (decimal i + 0.50m)) "first"
                        ]
                        @ [
                            // A competing method's head for the same subject and period.
                            {
                                draft "a1" 2 (KernelFixtures.scalar 99m) "other" with
                                    Method = Computed("other-rollup", "v1", "daily-close")
                            }
                            // An unlabelled period, and a non-scalar head.
                            {
                                draft "a2" 10 (KernelFixtures.scalar 1.250m) "first" with
                                    Period =
                                        KernelFixtures.period
                                            (Instant.toDateTime (day 10).From)
                                            (Instant.toDateTime (day 11).From)
                                            None
                            }
                            draft "a2" 11 (Categorical "flat") "first"
                        ]
                    )

                let earlier = now.AddSeconds 0.5

                // A revised point, and a removed row (as a table run removes one).
                do!
                    write [
                        draft "a1" 3 (KernelFixtures.scalar 33.3m) "second"
                        draft "a2" 5 (Absent "removed by fact-table run r2") "second"
                    ]

                let query (from: int) (until: int) (asOf: DateTime option) : FactQuery = {
                    FactQuery.all with
                        SubjectBranch =
                            Some {
                                Hierarchy = "products"
                                PathPrefix = None
                                Level = Some 2
                            }
                        Metric = Some(MetricRef "close")
                        Method = Some method
                        PeriodOverlaps =
                            Some {
                                From = (day from).From
                                To = (day until).From
                                Label = None
                            }
                        AsOf = asOf
                }

                let same (label: string) (q: FactQuery) = async {
                    let! expected = facts.Query(scope, q)

                    let expected =
                        match expected with
                        | Ok fs -> fs
                        | Error e -> failtestf "%s: query failed: %s" label (FactStoreError.describe e)

                    let before = store.FactsDecoded
                    let! answer = rows.QuerySeriesRows(scope, q)
                    let decoded = store.FactsDecoded - before

                    Expect.equal answer (Some(expected |> List.map FactSurfaceRow.ofFact)) label

                    Expect.equal
                        decoded
                        (expected
                         |> List.filter (fun f ->
                             match f.Value with
                             | Scalar _ -> false
                             | _ -> true)
                         |> List.length
                         |> int64)
                        (label + ": only a head with no magnitude is decoded")

                    return expected
                }

                let! current = same "the current heads" (query 0 12 None)
                Expect.equal current.Length 22 "ten days of a1 and twelve of a2, the competing method's head excluded"

                Expect.isTrue
                    (current |> List.exists (fun f -> f.Disclosure = Restricted "licence-x"))
                    "the restricted point is a row like any other; the gate judges it"

                Expect.isTrue
                    (current
                     |> List.exists (fun f -> f.Value = Absent "removed by fact-table run r2"))
                    "the removal is the head"

                let! window = same "a window" (query 2 6 None)
                Expect.equal window.Length 8 "the window's days only"
                let! past = same "as of an earlier instant" (query 0 12 (Some earlier))

                Expect.equal
                    (past
                     |> List.find (fun f -> f.Subject.Path = [ "acme"; "a1" ] && f.Period.From = (day 3).From)
                     |> _.Value)
                    (KernelFixtures.scalar 3.50m)
                    "the revised point's earlier value is the head as of then"

                // The clock set back before the second write: its heads are
                // not yet visible, and their predecessors are.
                frozen <- Some earlier
                let! skewed = same "a clock behind the latest write" (query 0 12 None)
                Expect.equal skewed past "the heads visible now are those of the earlier instant"

                for label, declined in
                    [
                        "superseded facts",
                        {
                            query 0 12 None with
                                IncludeSuperseded = true
                        }
                        "no method", { query 0 12 None with Method = None }
                        "a named subject",
                        {
                            query 0 12 None with
                                Subject =
                                    Some {
                                        Hierarchy = "products"
                                        Path = [ "acme"; "a1" ]
                                    }
                        }
                    ] do
                    let! answer = rows.QuerySeriesRows(scope, declined)
                    Expect.isNone answer (label + ": declined, so the caller reads facts")
            }

            testCaseAsync "Phase 1579 — rows an earlier release wrote read through the row read, and are not rewritten"
            <| async {
                let store =
                    usedStore dataSource liveOptions (events ()) (Some dailyRegistry) (fun () -> DateTime.UtcNow)

                let facts = store :> IFactStore
                let source = TestScope.resolved (newScope ())
                let method = Computed("close-rollup", "v1", "daily-close")

                let drafts = [
                    for i in 0..9 ->
                        {
                            draftFor "a1" "close" (sprintf "legacy-%d" i) (decimal i) with
                                Subject = {
                                    Hierarchy = "products"
                                    Path = [ "acme"; "a1" ]
                                }
                                Period = day i
                                Method = method
                        }
                ]

                match! facts.AssertBatch(source, drafts) with
                | Ok _ -> ()
                | Error e -> failtestf "write: %s" (FactStoreError.describe e)

                let q = {
                    FactQuery.all with
                        SubjectBranch = Some(SubjectBranch.ofHierarchy "products")
                        Metric = Some(MetricRef "close")
                        Method = Some method
                }

                let! written = facts.Query(source, q)

                let written =
                    match written with
                    | Ok fs -> fs
                    | Error e -> failtestf "read: %s" (FactStoreError.describe e)

                // The same facts as the release before this one stored them:
                // the row columns it did not have are null.
                let target = newScope ()
                do! insertAtRest target written
                let scope = TestScope.resolved target

                let before = store.FactsDecoded
                let! answer = (rowReadOf store).QuerySeriesRows(scope, q)
                let decoded = store.FactsDecoded - before
                let! expected = facts.Query(scope, q)

                Expect.equal
                    answer
                    (expected |> Result.toOption |> Option.map (List.map FactSurfaceRow.ofFact))
                    "each stored row reads as the fact it holds"

                Expect.equal (answer |> Option.map List.length) (Some 10) "every row"
                Expect.equal decoded 10L "each one from its payload"

                use cmd =
                    dataSource.CreateCommand(
                        sprintf
                            "SELECT count(*) FROM %s WHERE scope = @scope AND disclosure IS NULL AND period_label IS NULL"
                            TestTable
                    )

                cmd.Parameters.AddWithValue("scope", target) |> ignore
                let! unrewritten = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                Expect.equal (unbox<int64> unrewritten) 10L "and no row was rewritten by the read"
            }

            testCaseAsync "Phase 1579 — the browse judges the rows through the row gate, as it judges the facts"
            <| async {
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let store =
                    usedStore dataSource liveOptions events (Some dailyRegistry) (fun () -> DateTime.UtcNow)

                let writer, deps = dailyDeps store events (fun () -> DateTime.UtcNow)
                let scope = TestScope.resolved (newScope ())
                do! writeDaily writer scope (dailyRows "a1" [ 0..29 ] (fun i -> decimal i))

                let! heads =
                    (store :> IFactStore)
                        .Query(
                            scope,
                            {
                                FactQuery.all with
                                    Metric = Some(MetricRef "close")
                            }
                        )

                let withheldId =
                    match heads with
                    | Ok fs -> (fs |> List.find (fun f -> f.Period.From = (day 12).From)).FactId
                    | Error e -> failtestf "read: %s" (FactStoreError.describe e)

                let gate = WithholdingGate(FactDisclosureGate(store, events), withheldId)

                let heldOnly =
                    { new IHeldFactDisclosureGate with
                        member _.CheckHeld(scope, principal, surface, factIds, held) =
                            (gate :> IHeldFactDisclosureGate).CheckHeld(scope, principal, surface, factIds, held)
                    }

                let series (gate: IHeldFactDisclosureGate) =
                    let before = store.FactsDecoded

                    match
                        FactBrowseHandler.querySeries { deps with Gate = gate } scope "u" (lastDays 30 30)
                        |> Async.RunSynchronously
                    with
                    | Ok s -> s, store.FactsDecoded - before
                    | Error e -> failtestf "series: %s" e

                let asRows, rowsDecoded = series gate
                let asFacts, factsDecoded = series heldOnly

                Expect.equal asRows asFacts "the same series, point for point, whichever form the heads were read in"
                Expect.equal asRows.WithheldCount 1 "the withheld point is counted"

                Expect.equal
                    (asRows.Points |> List.filter _.Withheld |> List.map _.FactId)
                    [ withheldId ]
                    "and keeps its place, marked"

                Expect.equal rowsDecoded 0L "the row form decodes nothing"
                Expect.equal factsDecoded 30L "the fact form decodes every point"
                Expect.equal gate.RowChecks 1 "the row gate was asked once, over the rows"
            }

            testCaseAsync
                "a weekly series reads the same points from PostgreSQL and from a delegated table, and decodes no stored fact"
            <| async {
                // Sales are declared additive, so their days sum into weeks;
                // the table is written once to each store, read at the week
                // through the browse, and the two series compared whole.
                let registry =
                    MetricRegistry.build
                        [
                            {
                                MetricRegistration.Module = "prices"
                                Definition = {
                                    KernelFixtures.metric "sales" "sales" "count" "count" "" with
                                        RollUp = Some(Additive(DecimalText.ofDecimal 0.01m))
                                }
                            }
                        ]
                        (dailyRegistry.Subjects
                         |> List.map (fun s -> {
                             SubjectRegistration.Module = "prices"
                             Definition = s
                         }))

                let table = {
                    dailyTable with
                        Id = "daily-sales"
                        Columns = [ FactTableDefinition.column "sales" FactTableValueShape.Scalar ]
                }

                let tablesTo (destination: string) =
                    FactTableRegistry.build [
                        {
                            FactTableRegistration.Module = "prices"
                            Definition = table
                        }
                    ] [ BindFactTable(table.Id, destination) ]

                // Monday 1 January 2024 to Monday 22 January: three ISO weeks.
                let rows = [
                    for sku in [ "a1"; "a2" ] do
                        for i in 0..20 ->
                            {
                                Subject = [ "acme"; sku ]
                                Period = day i
                                Values =
                                    Map.ofList [
                                        "sales",
                                        KernelFixtures.scalar (
                                            decimal ((i % 7 + 1) * (if sku = "a1" then 3 else 5)) + 0.25m
                                        )
                                    ]
                            }
                ]

                let clock () = dailyStart.AddDays 60.0
                let scope = TestScope.resolved (newScope ())

                let deps
                    (store: IFactStore)
                    (events: IEventStore)
                    (tables: IFactTableRegistry)
                    (writer: IFactTableWriter)
                    =
                    ({
                        Tables = tables
                        Writer = Some writer
                        Store = store
                        Gate = FactDisclosureGate(store, events)
                        Registry = Some registry
                        Clock = clock
                        Views = None
                    }
                    : FactBrowseHandler.FactBrowseDeps)

                let weekly: FactSeriesQuery = {
                    TableId = table.Id
                    Metric = "sales"
                    SubjectPrefix = []
                    SubjectLevel = None
                    PeriodFrom = dailyStart
                    PeriodTo = dailyStart.AddDays 21.0
                    MaxPoints = FactBrowseApi.MaxSeriesPoints
                    View = None
                    Grain = Some FactPeriodGrain.IsoWeek
                }

                let write (writer: IFactTableWriter) = async {
                    match! writer.OpenRun(scope, table.Id) with
                    | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
                    | Ok opened ->
                        match! writer.WriteRows(scope, opened.RunId, rows) with
                        | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)
                        | Ok _ ->
                            match! writer.Commit(scope, opened.RunId) with
                            | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
                            | Ok _ -> ()
                }

                let read (deps: FactBrowseHandler.FactBrowseDeps) =
                    match FactBrowseHandler.querySeries deps scope "u" weekly |> Async.RunSynchronously with
                    | Ok s -> s
                    | Error e -> failtestf "weekly series: %s" e

                let pgEvents = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let pg = usedStore dataSource liveOptions pgEvents (Some registry) clock

                let pgTables = tablesTo DefaultFactTableWriter.Destination

                let pgWriter =
                    DefaultFactTableWriter.createWithClock
                        (pg :> IFactStore)
                        (InMemoryBlobStorage.InMemoryBlobStorage())
                        pgEvents
                        pgTables
                        (Some registry)
                        clock

                do! write pgWriter

                let blobs = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
                let delegateEvents = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                let delegateTables = tablesTo DelegateFact.Destination

                let delegates =
                    match DelegateFacts.resolve delegateTables (Some registry) [ table.Id ] with
                    | Ok ds -> ds
                    | Error e -> failtestf "resolve: %s" e

                let delegated =
                    DelegatedFactStore.create
                        (BlobFactStore.createWithRegistryAndClock blobs delegateEvents (Some registry) clock)
                        blobs
                        delegates
                        (Some registry)
                        clock
                    :> IFactStore

                let delegateWriter =
                    DelegatedFactStore.writer
                        None
                        blobs
                        delegateEvents
                        delegateTables
                        (Some registry)
                        delegates
                        (fun () -> Some delegated)
                        clock

                do! write delegateWriter

                let before = pg.FactsDecoded
                let fromPostgres = read (deps (pg :> IFactStore) pgEvents pgTables pgWriter)
                let decoded = pg.FactsDecoded - before

                let fromDelegate =
                    read (deps delegated delegateEvents delegateTables delegateWriter)

                Expect.equal fromPostgres.Points.Length 6 "two skus over three weeks"

                Expect.equal
                    (fromPostgres.Points
                     |> List.map (fun p -> List.last p.SubjectPath, p.PeriodLabel, p.Value))
                    [
                        for sku, step in [ "a1", 3; "a2", 5 ] do
                            for week in 1..3 ->
                                sku, Some(sprintf "2024-W0%d" week), Some(decimal (28 * step) + 7m * 0.25m)
                    ]
                    "each week the sum of its seven days"

                Expect.equal fromDelegate fromPostgres "the delegated table answers the same series, point for point"
                Expect.equal decoded 0L "and PostgreSQL decodes no stored fact to answer it"
            }
        ]
    ]

[<Tests>]
let tests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" ->
        testList "Phase 888 — PostgresFactStore (live)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
        ]
    | conn -> liveTests conn

// ─── The browse's slice read over the store ──────────────────────────
//
// A daily table of sixteen scalar columns over fifty skus, written through
// the table writer as a deployment writes it, and read through the browse's
// slice read. Its reads of the fact table are counted from the driver's own
// trace: one per statement that selects from the table.

[<Literal>]
let private SliceTable = "toolup_facts_slice"

let private sliceMetrics = [ for i in 1..16 -> sprintf "m%02d" i ]

let private sliceTable: FactTableDefinition = {
    dailyTable with
        Id = "daily-metrics"
        Columns =
            sliceMetrics
            |> List.map (fun m -> FactTableDefinition.column m FactTableValueShape.Scalar)
        ProducingOperation = "metrics-rollup"
}

let private sliceRegistry: IMetricRegistry =
    MetricRegistry.build [
        for m in sliceMetrics ->
            {
                MetricRegistration.Module = "prices"
                Definition = KernelFixtures.metric m m "count" "count" ""
            }
    ] [
        {
            SubjectRegistration.Module = "prices"
            Definition = {
                Id = "products"
                Name = "Products"
                Levels = [ "brand"; "sku" ]
                Calendar = None
            }
        }
    ]

let private sliceTables: IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "prices"
            Definition = sliceTable
        }
    ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

/// The browse dependencies over `store` for the sixteen-column table.
let private sliceDeps (store: IFactStore) (events: IEventStore) (clock: unit -> DateTime) =
    let writer =
        DefaultFactTableWriter.createWithClock
            store
            (InMemoryBlobStorage.InMemoryBlobStorage())
            events
            sliceTables
            (Some sliceRegistry)
            clock

    writer,
    ({
        Tables = sliceTables
        Writer = Some writer
        Store = store
        Gate = FactDisclosureGate(store, events)
        Registry = Some sliceRegistry
        Clock = clock
        Views = None
    }
    : FactBrowseHandler.FactBrowseDeps)

/// Every sku's row of each of `days`, each metric valued by `value`.
let private sliceRows (skus: int) (days: int list) (value: int -> int -> int -> decimal) : FactTableRow list = [
    for s in 1..skus do
        for i in days ->
            {
                Subject = [ "acme"; sprintf "s%02d" s ]
                Period = day i
                Values =
                    sliceMetrics
                    |> List.mapi (fun m metric -> metric, KernelFixtures.scalar (value s i m))
                    |> Map.ofList
            }
]

/// One committed run of the sixteen-column table.
let private writeSlice (writer: IFactTableWriter) (scope: ResolvedScope) (rows: FactTableRow list) = async {
    match! writer.OpenRun(scope, sliceTable.Id) with
    | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
    | Ok opened ->
        match! writer.WriteRows(scope, opened.RunId, rows) with
        | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)
        | Ok _ ->
            match! writer.Commit(scope, opened.RunId) with
            | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
            | Ok _ -> ()
}

/// The slice of the last `periods` of `days` days, carrying `metrics`.
let private lastSlice (days: int) (periods: int) (metrics: int) : FactSliceQuery = {
    TableId = sliceTable.Id
    PeriodFrom = dailyStart.AddDays(float (days - periods))
    PeriodTo = dailyStart.AddDays(float days)
    SubjectPrefix = []
    Metrics = List.truncate metrics sliceMetrics
}

/// The text of a statement the driver traced.
let private tracedText (activity: Diagnostics.Activity) =
    [ "db.query.text"; "db.statement" ]
    |> List.tryPick (fun tag ->
        match activity.GetTagItem tag with
        | :? string as text -> Some text
        | _ -> None)
    |> Option.defaultValue activity.DisplayName

/// Listens to every statement the driver traces, calling `stopped` as each
/// ends, whether it succeeded or failed, until the listener is disposed.
let private npgsqlListener (stopped: Diagnostics.Activity -> unit) : Diagnostics.ActivityListener =
    let listener =
        new Diagnostics.ActivityListener(
            ShouldListenTo = (fun source -> source.Name = "Npgsql"),
            Sample =
                Diagnostics.SampleActivity<Diagnostics.ActivityContext>(fun _ ->
                    Diagnostics.ActivitySamplingResult.AllDataAndRecorded),
            ActivityStopped = Action<Diagnostics.Activity> stopped
        )

    Diagnostics.ActivitySource.AddActivityListener listener
    listener

/// The statements the driver traces while it listens that select from
/// `table`: a word match, so the table's taint index is not one of them.
type private TableReads(table: string) =
    let mutable reads = 0
    let pattern = Text.RegularExpressions.Regex($@"\bFROM\s+{table}\b")

    let listener =
        npgsqlListener (fun activity ->
            if pattern.IsMatch(tracedText activity) then
                Threading.Interlocked.Increment(&reads) |> ignore)

    /// The reads counted so far.
    member _.Count = Threading.Volatile.Read(&reads)

    interface IDisposable with
        member _.Dispose() = listener.Dispose()

/// A store's row reads as the browse sees them, counted: the store itself,
/// offering the slice row read, and `SeriesOnly`, the same store offering
/// only the series row read, as a store that predates the slice read does.
type private CountedRowReads(inner: IFactStore) =
    let store = inner
    let mutable seriesCalls = 0
    let mutable sliceCalls = 0

    let series (scope, query) =
        seriesCalls <- seriesCalls + 1
        (inner :?> IFactSeriesRowRead).QuerySeriesRows(scope, query)

    /// `QuerySeriesRows` calls so far.
    member _.SeriesCalls = seriesCalls

    /// `QuerySliceRows` calls so far.
    member _.SliceCalls = sliceCalls

    /// The same store, offering the series row read and not the slice row read.
    member this.SeriesOnly: IFactStore =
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
          interface IFactSeriesRowRead with
              member _.QuerySeriesRows(scope, query) = series (scope, query)
        }

    interface IFactSliceRowRead with
        member _.QuerySeriesRows(scope, query) = series (scope, query)

        member _.QuerySliceRows(scope, query, metrics) =
            sliceCalls <- sliceCalls + 1
            (inner :?> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)

    interface IFactStore with
        member _.Assert(scope, draft) = store.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = store.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = store.Get(scope, factId)
        member _.Query(scope, query) = store.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            store.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            store.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = store.QueryPopulation(scope, query)

/// Eight metrics of the sixteen-column table over six skus and four days,
/// asserted under the table's method: a competing method's head, a revised
/// cell (its first value superseded), a removed row, a restricted cell, and
/// an eighth metric that holds nothing.
let private sliceCorpus (facts: IFactStore) (scope: ResolvedScope) = async {
    let method = FactBrowseHandler.tableMethod sliceTable

    let draft (metric: string) (sku: int) (i: int) (value: FactValue) (tag: string) : FactDraft = {
        draftFor (sprintf "s%02d" sku) metric (sprintf "%s-%s-%d-%d" tag metric sku i) 0m with
            Subject = {
                Hierarchy = "products"
                Path = [ "acme"; sprintf "s%02d" sku ]
            }
            Value = value
            Period = day i
            Method = method
    }

    let write (drafts: FactDraft list) = async {
        match! facts.AssertBatch(scope, drafts) with
        | Ok _ -> ()
        | Error e -> failtestf "write: %s" (FactStoreError.describe e)
    }

    do!
        write (
            [
                for metric in List.take 7 sliceMetrics do
                    for sku in 1..6 do
                        for i in 0..3 ->
                            draft metric sku i (KernelFixtures.scalar (decimal (sku * 100 + i) + 0.5m)) "first"
            ]
            @ [
                {
                    draft "m01" 1 0 (KernelFixtures.scalar 99m) "other" with
                        Method = Computed("other-rollup", "v1", sliceTable.Id)
                }
            ]
        )

    do!
        write [
            draft "m01" 1 2 (KernelFixtures.scalar 33.3m) "revised"
            draft "m03" 2 3 (Absent "removed by fact-table run r2") "removed"
            {
                draft "m02" 3 1 (KernelFixtures.scalar 7m) "restricted" with
                    Disclosure = Restricted "licence-x"
            }
        ]
}

/// The four days of the corpus, carrying the first eight metrics.
let private corpusSlice: FactSliceQuery = {
    TableId = sliceTable.Id
    PeriodFrom = dailyStart
    PeriodTo = dailyStart.AddDays 4.0
    SubjectPrefix = []
    Metrics = List.take 8 sliceMetrics
}

/// The corpus's slice read three ways over one store: in one call, a metric
/// at a time through the series row read, and as facts. Each must be the
/// same slice, cell for cell.
let private threeWays (store: IFactStore) (events: IEventStore) (scope: ResolvedScope) =
    let counted = CountedRowReads(store)
    let _, deps = sliceDeps (counted :> IFactStore) events (fun () -> DateTime.UtcNow)
    let gate = FactDisclosureGate(store, events)

    let heldOnly =
        { new IHeldFactDisclosureGate with
            member _.CheckHeld(scope, principal, surface, factIds, held) =
                (gate :> IHeldFactDisclosureGate).CheckHeld(scope, principal, surface, factIds, held)
        }

    let read (deps: FactBrowseHandler.FactBrowseDeps) =
        match
            FactBrowseHandler.querySlice deps scope "u" corpusSlice
            |> Async.RunSynchronously
        with
        | Ok slice -> slice
        | Error e -> failtestf "slice: %s" e

    let oneCall = read { deps with Gate = gate }
    let sliceCalls, seriesCalls = counted.SliceCalls, counted.SeriesCalls

    let perMetric =
        read {
            deps with
                Store = counted.SeriesOnly
                Gate = gate
        }

    let asFacts = read { deps with Gate = heldOnly }

    Expect.equal (sliceCalls, seriesCalls) (1, 0) "the slice read is one call where the store offers it"

    Expect.equal
        (counted.SliceCalls - sliceCalls, counted.SeriesCalls - seriesCalls)
        (0, 8)
        "a store offering only the series row read is read a metric at a time"

    Expect.equal oneCall perMetric "the one-call slice is the per-metric slice, cell for cell"
    Expect.equal oneCall asFacts "and the slice read as facts"
    Expect.equal oneCall.CellCount (6 * 4 * 7) "six skus over four days of seven metrics; the eighth holds nothing"
    Expect.equal oneCall.WithheldCount 1 "the restricted cell is withheld, and only it"
    oneCall

let private sliceOfflineTests =
    testList "the browse slice read over the blob store" [

        // The slice row read's pack, bound to the blob store with a surface at
        // every size; the live list binds the PostgreSQL store to it.
        IFactSliceRowReadContract.tests "BlobFactStore (metric surface)" (fun () ->
            let store =
                BlobFactStore.createWithSurface
                    (InMemoryBlobStorage.InMemoryBlobStorage())
                    (InMemoryEventStore.InMemoryEventStore())
                    None
                    (fun () -> DateTime.UtcNow)
                    FactSurfaceOptions.always

            {
                Store = store
                Rows =
                    match box store with
                    | :? IFactSliceRowRead as rows -> rows
                    | _ -> failtest "the blob store does not offer the slice row read"
                Scope = TestScope.resolved (newScope ())
            })

        testCaseAsync "the slice read is one call, and equals the per-metric read and the fact read, cell for cell"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let store =
                BlobFactStore.createWithSurface
                    (InMemoryBlobStorage.InMemoryBlobStorage())
                    events
                    (Some sliceRegistry)
                    (fun () -> DateTime.UtcNow)
                    FactSurfaceOptions.always

            let scope = TestScope.resolved (newScope ())
            do! sliceCorpus store scope
            threeWays store events scope |> ignore
        }
    ]

let private sliceLiveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let sliceOptions = {
        PostgresFactStoreOptions.defaults with
            Table = SliceTable
    }

    let sliceStore (events: IEventStore) =
        usedStore dataSource sliceOptions events (Some sliceRegistry) (fun () -> DateTime.UtcNow)

    testList "the browse slice read over the PostgreSQL store (live)" [

        IFactSliceRowReadContract.tests "PostgresFactStore" (fun () ->
            let store = sliceStore (InMemoryEventStore.InMemoryEventStore())

            {
                Store = store
                Rows =
                    match box store with
                    | :? IFactSliceRowRead as rows -> rows
                    | _ -> failtest "the store does not offer the slice row read"
                Scope = TestScope.resolved (newScope ())
            })

        testCaseAsync
            "a slice of eight metrics reads the fact table once, and equals the per-metric read and the fact read, cell for cell"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = sliceStore events
            let scope = TestScope.resolved (newScope ())
            do! sliceCorpus store scope

            let _, deps = sliceDeps store events (fun () -> DateTime.UtcNow)
            use reads = new TableReads(SliceTable)
            let before = store.FactsDecoded

            match
                FactBrowseHandler.querySlice deps scope "u" corpusSlice
                |> Async.RunSynchronously
            with
            | Ok slice -> Expect.equal slice.CellCount (6 * 4 * 7) "the corpus's cells"
            | Error e -> failtestf "slice: %s" e

            Expect.equal reads.Count 1 "one read of the fact table for eight metrics"

            Expect.equal
                (store.FactsDecoded - before)
                1L
                "and no stored fact decoded but the removed row's, which holds no magnitude"

            threeWays store events scope |> ignore
        }

        testCaseAsync "a browse slice's reads of the fact table, by periods and metrics (recorded)"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = sliceStore events
            let writer, deps = sliceDeps store events (fun () -> DateTime.UtcNow)
            let scope = TestScope.resolved (newScope ())
            let days = 45
            do! writeSlice writer scope (sliceRows 50 [ 0 .. days - 1 ] (fun s i m -> decimal (s * 1000 + i * 16 + m)))

            let read (periods: int) (metrics: int) =
                match
                    FactBrowseHandler.querySlice deps scope "u" (lastSlice days periods metrics)
                    |> Async.RunSynchronously
                with
                | Ok slice -> slice
                | Error e -> failtestf "slice: %s" e

            use reads = new TableReads(SliceTable)

            for periods in [ 1; 30 ] do
                for metrics in [ 1; 8; 16 ] do
                    let slice = read periods metrics
                    Expect.equal slice.CellCount (50 * periods * metrics) "every cell of the slice"

                    let samples = [
                        for _ in 1..9 ->
                            let allocated = GC.GetTotalAllocatedBytes true
                            let before = reads.Count
                            let sw = Diagnostics.Stopwatch.StartNew()
                            read periods metrics |> ignore

                            sw.Elapsed.TotalMilliseconds,
                            float (GC.GetTotalAllocatedBytes true - allocated) / 1024.0,
                            reads.Count - before
                    ]

                    let median (xs: float list) = (List.sort xs)[xs.Length / 2]

                    Expect.equal
                        (samples |> List.map (fun (_, _, r) -> r) |> List.distinct)
                        [ 1 ]
                        $"a slice of {periods} period(s) and {metrics} metric(s) reads the fact table once"

                    printfn
                        "A slice of %d period(s) and %d metric(s), %d cells, read the fact table %d time(s), took a median %.2f ms and allocated %.0f KB"
                        periods
                        metrics
                        slice.CellCount
                        (samples |> List.map (fun (_, _, r) -> r) |> List.max)
                        (median (samples |> List.map (fun (ms, _, _) -> ms)))
                        (median (samples |> List.map (fun (_, kb, _) -> kb)))
        }
    ]

// ─── A coarse-grain read summed in the database ──────────────────────
//
// A daily table of two additive metrics over brands of 96 skus each, read
// at ISO-week grain by the browse's series read and by a view's input read.
// The measurement writes a corpus near the view-input ceiling, so it runs
// only where `TOOLUP_TEST_FACT_BUCKET_BRANDS` names how many brands to
// write; the gate's live list carries the comparison tests, which are small.

[<Literal>]
let private BucketTable = "toolup_facts_bucket"

let private bucketMetrics = [ "units"; "revenue" ]

/// The skus of one brand: as many as a weekly series of a year can draw.
[<Literal>]
let private SkusPerBrand = 96

let private bucketTable: FactTableDefinition = {
    dailyTable with
        Id = "daily-sales"
        Hierarchy = "outlets"
        Level = "sku"
        Columns =
            bucketMetrics @ [ "share" ]
            |> List.map (fun m -> FactTableDefinition.column m FactTableValueShape.Scalar)
        ProducingOperation = "sales-rollup"
}

let private additiveMetric (id: string) : MetricDefinition = {
    KernelFixtures.metric id id "count" "count" "" with
        RollUp = Some(Additive(DecimalText.ofDecimal 0.01m))
}

let private bucketRegistry: IMetricRegistry =
    MetricRegistry.build [
        for definition in
            (bucketMetrics |> List.map additiveMetric)
            @ [
                {
                    additiveMetric "share" with
                        RollUp = Some NonAdditive
                }
            ] ->
            {
                MetricRegistration.Module = "sales"
                Definition = definition
            }
    ] [
        {
            SubjectRegistration.Module = "sales"
            Definition = {
                Id = "outlets"
                Name = "Outlets"
                Levels = [ "brand"; "sku" ]
                Calendar = None
            }
        }
    ]

let private bucketTables: IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "sales"
            Definition = bucketTable
        }
    ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

/// The browse dependencies over `store` for the two-metric table, under `gate`.
let private bucketDeps (store: IFactStore) (gate: IHeldFactDisclosureGate) : FactBrowseHandler.FactBrowseDeps = {
    Tables = bucketTables
    Writer = None
    Store = store
    Gate = gate
    Registry = Some bucketRegistry
    Clock = fun () -> DateTime.UtcNow
    Views = None
}

/// The sku `s` of brand `b`.
let private skuPath (b: int) (s: int) = [ sprintf "b%02d" b; sprintf "b%02d-s%03d" b s ]

/// A head of the two-metric table, under the table's method.
let private bucketDraft (path: string list) (metric: string) (i: int) (value: FactValue) (disclosure: Disclosure) = {
    draftFor (List.last path) metric (sprintf "%s-%s-%d" (String.concat "/" path) metric i) 0m with
        Subject = { Hierarchy = "outlets"; Path = path }
        Value = value
        Period = day i
        Method = FactBrowseHandler.tableMethod bucketTable
        Disclosure = disclosure
}

/// `drafts`, asserted in batches.
let private assertAll (store: IFactStore) (scope: ResolvedScope) (drafts: FactDraft list) = async {
    for batch in List.chunkBySize 20_000 drafts do
        match! store.AssertBatch(scope, batch) with
        | Ok _ -> ()
        | Error e -> failtestf "write: %s" (FactStoreError.describe e)
}

/// The weeks of a measured year, from Monday 1 January 2024.
[<Literal>]
let private MeasuredWeeks = 52

/// A weekly series of `metric` over brand `b`'s skus, every measured week.
let private weeklyOfBrand (metric: string) (b: int) : FactSeriesQuery = {
    TableId = bucketTable.Id
    Metric = metric
    SubjectPrefix = [ sprintf "b%02d" b ]
    SubjectLevel = None
    PeriodFrom = dailyStart
    PeriodTo = dailyStart.AddDays(7.0 * float MeasuredWeeks)
    MaxPoints = FactBrowseApi.MaxSeriesPoints
    View = None
    Grain = Some FactPeriodGrain.IsoWeek
}

/// A view's read of both metrics over every sku, every measured week.
let private weeklyViewRead: FactViewTableRead = {
    Slice = {
        TableId = bucketTable.Id
        PeriodFrom = dailyStart
        PeriodTo = dailyStart.AddDays(7.0 * float MeasuredWeeks)
        SubjectPrefix = []
        Metrics = bucketMetrics
    }
    Ranked = []
    Grain = FactPeriodGrain.IsoWeek
    RowsOnly = false
}

/// A store's row reads as the browse sees them, counting what they return:
/// the store itself, offering the bucketed row read with each bucket passed
/// through `alter`, and `EngineOnly`, the same store offering the row reads
/// alone, so the browse reads every head and sums it itself.
type private CountingRows(inner: IFactStore, alter: FactBucketRow -> FactBucketRow) =
    let mutable rows = 0L
    let mutable contributors = 0L
    let mutable bucketCalls = 0

    let counted (answer: Async<'T option>) (size: 'T -> int) = async {
        let! answer = answer
        answer |> Option.iter (fun a -> rows <- rows + int64 (size a))
        return answer
    }

    let series (scope, query) =
        counted ((inner :?> IFactSeriesRowRead).QuerySeriesRows(scope, query)) List.length

    let slice (scope, query, metrics) =
        counted ((inner :?> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)) (List.sumBy (snd >> List.length))

    /// The rows the reads returned so far: heads, or buckets.
    member _.Rows = rows

    /// The contributors the bucketed reads returned so far.
    member _.Contributors = contributors

    /// The bucketed reads asked so far.
    member _.BucketCalls = bucketCalls

    /// The same store, offering the row reads and not the bucketed read.
    member _.EngineOnly: IFactStore =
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
          interface IFactSliceRowRead with
              member _.QuerySeriesRows(scope, query) = series (scope, query)
              member _.QuerySliceRows(scope, query, metrics) = slice (scope, query, metrics)
        }

    interface IFactSliceRowRead with
        member _.QuerySeriesRows(scope, query) = series (scope, query)
        member _.QuerySliceRows(scope, query, metrics) = slice (scope, query, metrics)

    interface IFactBucketRowRead with
        member _.QueryBucketRows(scope, query, metrics, grouping) = async {
            bucketCalls <- bucketCalls + 1
            let! answer = (inner :?> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)

            let answer =
                answer
                |> Option.map (List.map (fun (metric, buckets) -> metric, List.map alter buckets))

            for _, buckets in Option.defaultValue [] answer do
                rows <- rows + int64 buckets.Length
                contributors <- contributors + (buckets |> List.sumBy (fun b -> int64 b.Contributors.Length))

            return answer
        }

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

/// The median of the timed runs of `read` after `warm` untimed ones: its
/// elapsed milliseconds and allocated megabytes.
let private timed (warm: int) (runs: int) (read: unit -> unit) : float * float =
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

let private bucketMeasureLive (conn: string) (brands: int) =
    let dataSource = NpgsqlDataSource.Create conn

    let options = {
        PostgresFactStoreOptions.defaults with
            Table = BucketTable
    }

    testList "a coarse-grain read of a Postgres-backed table near the ceiling (measured)" [
        testCaseAsync "a weekly series and a weekly view read (recorded)"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let clock () = DateTime.UtcNow

            let store = usedStore dataSource options events (Some bucketRegistry) clock

            let scope = TestScope.resolved (newScope ())
            let days = 7 * MeasuredWeeks
            let writing = Diagnostics.Stopwatch.StartNew()

            for b in 1..brands do
                do!
                    assertAll store scope [
                        for s in 1..SkusPerBrand do
                            for metric in bucketMetrics do
                                for i in 0 .. days - 1 ->
                                    bucketDraft
                                        (skuPath b s)
                                        metric
                                        i
                                        (KernelFixtures.scalar (decimal (s + i % 7) + 0.25m))
                                        Surfaceable
                    ]

            printfn
                "Bucketed read measurement: wrote %d heads in %.1f s"
                (brands * SkusPerBrand * days * bucketMetrics.Length)
                writing.Elapsed.TotalSeconds

            let gate = FactDisclosureGate(store, events) :> IHeldFactDisclosureGate
            let counting = CountingRows(store, id)
            let series = weeklyOfBrand "units" 1

            for path, deps in
                [
                    "engine path", bucketDeps counting.EngineOnly gate
                    "bucketed path", bucketDeps (counting :> IFactStore) gate
                ] do
                let viewInputs = FactBrowseHandler.viewInputs deps scope "u"

                let readSeries () =
                    match FactBrowseHandler.querySeries deps scope "u" series |> Async.RunSynchronously with
                    | Ok s -> Expect.equal s.Points.Length (SkusPerBrand * MeasuredWeeks) "a point per sku and week"
                    | Error e -> failtestf "series: %s" e

                let readView () =
                    match viewInputs.Read weeklyViewRead |> Async.RunSynchronously with
                    | Ok s ->
                        Expect.equal
                            s.CellCount
                            (2 * brands * SkusPerBrand * MeasuredWeeks)
                            "a cell per metric, sku and week"
                    | Error e -> failtestf "view read: %s" e

                for name, read in
                    [
                        "weekly series of one metric (one brand)", readSeries
                        "view input read of two metrics", readView
                    ] do
                    let rowsBefore, contributorsBefore, decodedBefore =
                        counting.Rows, counting.Contributors, store.FactsDecoded

                    read ()

                    let rows, contributors, decoded =
                        counting.Rows - rowsBefore,
                        counting.Contributors - contributorsBefore,
                        store.FactsDecoded - decodedBefore

                    let ms, mb = timed 2 5 read

                    printfn
                        "Bucketed read measurement, %s: %s: %d rows returned by the store (%d contributors judged with them), %d facts decoded, a median %.1f ms and %.1f MB allocated"
                        path
                        name
                        rows
                        contributors
                        decoded
                        ms
                        mb
        }
    ]

let private bucketMeasureTests =
    match
        Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES",
        Environment.GetEnvironmentVariable "TOOLUP_TEST_FACT_BUCKET_BRANDS"
    with
    | conn, brands when not (String.IsNullOrEmpty conn) && not (String.IsNullOrEmpty brands) ->
        bucketMeasureLive conn (int brands)
    | _ ->
        testList "a coarse-grain read of a Postgres-backed table near the ceiling (measured)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES and TOOLUP_TEST_FACT_BUCKET_BRANDS not both set"
            <| fun _ -> ()
        ]

// ─── The bucketed path answers what the engine path answers ──────────
//
// Two brands of three skus over nine ISO weeks from Monday 1 January 2024,
// across two month ends, with a head of every kind a gate decides
// differently: an unregistered restricted policy, an Internal head, a head
// restricted under a policy a viewer-aware gate decides for the viewer, a
// head that holds no number, a head derived from a licensed input, and a
// revised head. Each read is made through the store's bucketed row read and
// through the same store offering the row reads alone, under each gate
// configuration, and the two must serve the same answer and write the same
// audit rows.

/// The days of the comparison corpus: nine ISO weeks.
[<Literal>]
let private CorpusDays = 63

let private corpusSkus = [
    for b in 1..2 do
        for s in 1..3 -> skuPath b s
]

/// The policy a head derived from a licensed input inherits.
let private licensedPolicy: DisclosurePolicy = {
    PolicyRef = "licensed"
    Mode = TaintPropagating
    PermitSurfaces = []
    ContributorScope = None
}

/// The policy a viewer-aware gate decides for the viewer.
let private salesPolicy: DisclosurePolicy = {
    PolicyRef = "sales"
    Mode = Plain
    PermitSurfaces = [ FactBrowse ]
    ContributorScope = None
}

let private corpusTaint =
    DisclosureTaintConfig.ofLists [ licensedPolicy; salesPolicy ] [
        {
            OperationId = "aggregate"
            Rationale = "a total over many outlets loses any one outlet's figure"
            AcceptingScopes = []
            Versions = []
        }
    ]

/// The purposes the browse may serve: analytics, and not billing.
let private browsePurposes: DisclosurePurposeConfig = {
    Taxonomy = {
        Version = "v1"
        Purposes = [
            {
                PurposeId = "analytics"
                Description = "Internal analytical reporting"
            }
            {
                PurposeId = "billing"
                Description = "Invoice preparation"
            }
        ]
    }
    AllowedBySurface = Map.ofList [ FactBrowse, [ "analytics" ] ]
}

/// The comparison corpus, written to `scope`.
let private bucketCorpus (store: IFactStore) (scope: ResolvedScope) = async {
    let value (path: string list) (metric: string) (i: int) =
        let at = List.findIndex ((=) path) corpusSkus
        KernelFixtures.scalar (decimal (100 * at + i % 7 + 1) + (if metric = "revenue" then 0.25m else 0.5m))

    let head (path: string list) (metric: string) (i: int) =
        let plain = bucketDraft path metric i (value path metric i) Surfaceable

        match List.findIndex ((=) path) corpusSkus, metric, i with
        | 0, "units", 3 -> {
            plain with
                Disclosure = Restricted "licence-x"
          }
        | 1, "units", 10 -> { plain with Disclosure = Internal }
        | 3, "units", 20 -> {
            plain with
                Disclosure = Restricted "sales"
          }
        | 4, "units", 30 -> {
            plain with
                Value = Absent "not loaded for this day"
          }
        | 5, "units", 40 -> {
            plain with
                Evidence = {
                    plain.Evidence with
                        InputHashes = [ "dov-raw" ]
                }
          }
        | _ -> plain

    // The licensed input first, so the head derived from it inherits its
    // policy from the moment it is written.
    do!
        assertAll store scope [
            {
                bucketDraft
                    [ "b09"; "b09-raw" ]
                    "raw"
                    0
                    (Series(HostKey "dov-raw", None))
                    (Restricted licensedPolicy.PolicyRef) with
                    Evidence = {
                        ResultRef = None
                        InputHashes = []
                        TriggerRef = None
                    }
            }
        ]

    do!
        assertAll store scope [
            for path in corpusSkus do
                for metric in bucketMetrics @ [ "share" ] do
                    for i in 0 .. CorpusDays - 1 -> head path metric i
        ]

    // A revision: the head of one day is the later value.
    do!
        assertAll store scope [
            bucketDraft (List.item 2 corpusSkus) "units" 5 (KernelFixtures.scalar 999.75m) Surfaceable
        ]
}

/// Each gate configuration the bucketed path is held to: its name, the gate
/// over `store`, and the ambient context a read runs in.
let private gateConfigs
    (store: IFactStore)
    (events: IEventStore)
    (scope: ResolvedScope)
    : (string * IHeldFactDisclosureGate * (Async<unit> -> Async<unit>)) list =
    let held = FactDisclosureGate.held

    let viewer (user: string) (body: Async<unit>) = async {
        use _ =
            ToolUp.Platform.Scope.RequestViewerContext.establish (fun () ->
                Some {
                    UserId = UserId user
                    ActiveTeamId = Some(TeamId scope.ScopeId)
                    IsPlatformAdmin = false
                })

        do! body
    }

    let claimed (purpose: string) (body: Async<unit>) = async {
        FactPurposeContext.claim purpose

        try
            do! body
        finally
            FactPurposeContext.clear ()
    }

    let viewerAware =
        FactDisclosureGate(store, events, taint = corpusTaint)
            .WithViewerAwareness(
                {
                    Resolver = None
                    Sources = {
                        OutputVisibility = fun _ -> async.Return(Ok TeamAdmins)
                        TeamRole =
                            fun _ userId ->
                                async.Return(Some(if userId = "ada" then TeamRole.Admin else TeamRole.Member))
                        IsTeam = fun scopeId -> async.Return(String.Equals(scopeId, scope.ScopeId))
                    }
                }
            )

    let purposed =
        FactDisclosureGate.createConfigured None (Some browsePurposes) store events

    let budgets =
        DeclassificationBudgetConfig.create (InMemoryPrivacyBudgetLedger(fun () -> DateTimeOffset.UtcNow)) [
            DeclassificationBudget.countedCrossings "aggregate" 3
        ]

    [
        "base", held (FactDisclosureGate.create store events), id
        "viewer-aware, for a member", held viewerAware, viewer "mia"
        "viewer-aware, for an admin", held viewerAware, viewer "ada"
        "purpose, a claim the browse serves", held purposed, claimed "analytics"
        "purpose, a claim the browse refuses", held purposed, claimed "billing"
        "taint", held (FactDisclosureGate.createWithTaint corpusTaint store events), id
        "budget",
        held (FactDisclosureGate.createConfiguredWithBudgets (Some corpusTaint) None (Some budgets) store events),
        id
    ]

/// A coarse-grain series of `metric` over the corpus.
let private corpusSeries (grain: string) (metric: string) : FactSeriesQuery = {
    TableId = bucketTable.Id
    Metric = metric
    SubjectPrefix = []
    SubjectLevel = None
    PeriodFrom = dailyStart
    PeriodTo =
        if grain = FactPeriodGrain.CalendarMonth then
            DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc)
        else
            dailyStart.AddDays(float CorpusDays)
    MaxPoints = FactBrowseApi.MaxSeriesPoints
    View = None
    Grain = Some grain
}

/// A view's coarse-grain read of both additive metrics over the corpus,
/// ranking units.
let private corpusViewRead (grain: string) : FactViewTableRead =
    let series = corpusSeries grain "units"

    {
        Slice = {
            TableId = bucketTable.Id
            PeriodFrom = series.PeriodFrom
            PeriodTo = series.PeriodTo
            SubjectPrefix = []
            Metrics = bucketMetrics
        }
        Ranked = [ "units" ]
        Grain = grain
        RowsOnly = false
    }

/// What `read` answered and the audit rows the gate wrote while it ran.
let private audited (events: IEventStore) (scope: ResolvedScope) (read: Async<'T>) = async {
    let! before = events.ReadBySource(scope.ScopeId, FactEvents.SourceModule)
    let seen = before |> List.map _.Id |> Set.ofList
    let! answer = read
    let! after = events.ReadBySource(scope.ScopeId, FactEvents.SourceModule)

    return
        answer,
        after
        |> List.filter (fun e -> not (Set.contains e.Id seen))
        |> List.map (fun e -> e.EventType, e.Payload)
        |> List.sort
}

/// Every difference between the engine path's and the bucketed path's
/// answers to the corpus's reads under `gate`, run in `context`; empty when
/// they serve the same series and slices and write the same audit rows. The
/// engine path's series and audit rows come back beside them, so a caller
/// can see the comparison is not vacuous.
let private bucketDifferences
    (store: CountingRows)
    (events: IEventStore)
    (scope: ResolvedScope)
    (gate: IHeldFactDisclosureGate)
    (context: Async<unit> -> Async<unit>)
    : Async<string list * FactSeries list * (string * string) list list> =
    async {
        let engine = bucketDeps store.EngineOnly gate
        let bucketed = bucketDeps (store :> IFactStore) gate
        let differences = ResizeArray<string>()
        let servedSeries = ResizeArray<FactSeries>()
        let audits = ResizeArray<(string * string) list>()

        let compare (name: string) (viaEngine, engineAudit) (viaBuckets, bucketAudit) =
            if viaEngine <> viaBuckets then
                differences.Add(sprintf "%s: the answers differ" name)

            if engineAudit <> bucketAudit then
                differences.Add(sprintf "%s: the audit rows differ" name)

            audits.Add engineAudit

        do!
            context (
                async {
                    for grain in [ FactPeriodGrain.IsoWeek; FactPeriodGrain.CalendarMonth ] do
                        for metric in bucketMetrics do
                            let name = sprintf "%s %s series" grain metric
                            let request = corpusSeries grain metric
                            let calls = store.BucketCalls

                            let! viaEngine =
                                audited events scope (FactBrowseHandler.querySeries engine scope "u" request)

                            let! viaBuckets =
                                audited events scope (FactBrowseHandler.querySeries bucketed scope "u" request)

                            if store.BucketCalls = calls then
                                differences.Add(sprintf "%s: the bucketed path was not asked" name)

                            compare name viaEngine viaBuckets

                            match fst viaEngine with
                            | Ok series -> servedSeries.Add series
                            | Error e -> differences.Add(sprintf "%s: refused (%s)" name e)

                        let name = sprintf "%s view read" grain
                        let read = corpusViewRead grain

                        let! viaEngine =
                            audited events scope ((FactBrowseHandler.viewInputs engine scope "u").Read read)

                        let! viaBuckets =
                            audited events scope ((FactBrowseHandler.viewInputs bucketed scope "u").Read read)

                        compare name viaEngine viaBuckets
                }
            )

        return List.ofSeq differences, List.ofSeq servedSeries, List.ofSeq audits
    }

/// The head query of `metric` over the corpus across `[from, until)`, as the
/// browse asks it.
let private corpusQuery (metric: string) (from: DateTime) (until: DateTime) : FactQuery = {
    FactQuery.all with
        SubjectBranch =
            Some {
                Hierarchy = bucketTable.Hierarchy
                PathPrefix = None
                Level = Some 2
            }
        Metric = Some(MetricRef metric)
        Method = Some(FactBrowseHandler.tableMethod bucketTable)
        PeriodOverlaps =
            Some {
                From = Instant.ofDateTime from
                To = Instant.ofDateTime until
                Label = None
            }
}

/// `rows` summed into the buckets of `grouping` in the test: each head in
/// the bucket of the grain its period starts in (its own period at the
/// `Native` grain), under its path truncated to the grouping's depth, its
/// contributors by period start then content address; `None` where a head
/// straddles its bucket or two heads of one subject overlap in one. The
/// reference a bucketed row read is held to.
let private rolledUp (grouping: FactBucketGrouping) (rows: FactSurfaceRow list) : FactBucketRow list option =
    let placed =
        rows
        |> List.map (fun r ->
            let from, until =
                FactPeriodGrain.bucketOf grouping.Grain r.Member.PeriodFrom
                |> Option.defaultValue (r.Member.PeriodFrom, r.Member.PeriodTo)

            let path =
                match grouping.SubjectDepth with
                | Some depth -> List.truncate depth r.Member.Subject.Path
                | None -> r.Member.Subject.Path

            (path, from, until), r)

    let straddles =
        placed |> List.exists (fun ((_, _, until), r) -> r.Member.PeriodTo > until)

    let overlaps =
        placed
        |> List.groupBy (fun ((_, from, until), r) -> r.Member.Subject.Path, from, until)
        |> List.exists (fun (_, group) ->
            group
            |> List.map snd
            |> List.sortBy (fun r -> r.Member.PeriodFrom, r.Member.PeriodTo)
            |> List.pairwise
            |> List.exists (fun (earlier, later) -> later.Member.PeriodFrom < earlier.Member.PeriodTo))

    if straddles || overlaps then
        None
    else
        placed
        |> List.groupBy fst
        |> List.map (fun ((path, from, until), group) ->
            let heads =
                group
                |> List.map snd
                |> List.sortWith (fun a b ->
                    match compare a.Member.PeriodFrom b.Member.PeriodFrom with
                    | 0 -> String.CompareOrdinal(a.Member.FactId, b.Member.FactId)
                    | c -> c)

            let values = heads |> List.map (fun r -> PopulationValue.comparable r.Value)

            ({
                Subject = {
                    Hierarchy = (List.head heads).Member.Subject.Hierarchy
                    Path = path
                }
                PeriodFrom = from
                PeriodTo = until
                Label =
                    if grouping.Grain = FactPeriodGrain.Native then
                        (List.head heads).Label
                    else
                        FactPeriodGrain.label grouping.Grain from
                Sum =
                    if List.forall Option.isSome values then
                        Some(values |> List.sumBy Option.get)
                    else
                        None
                AsOf = heads |> List.map _.Member.AsOf |> List.min
                Contributors =
                    heads
                    |> List.map (fun r -> {
                        FactId = r.Member.FactId
                        Disclosure = r.Disclosure
                    })
            }
            : FactBucketRow))
        |> List.sortBy (fun b -> b.Subject.Path, b.PeriodFrom)
        |> Some

/// The policy the gate withholds each of `buckets` under, by the verdicts it
/// gave their contributors: the first withheld contributor's, by name.
let private withheldUnder (verdicts: Map<string, FactDisclosureVerdict>) (buckets: FactBucketRow list) =
    buckets
    |> List.map (fun b ->
        b.Contributors
        |> List.choose (fun c ->
            match FactDisclosureGate.verdictFor verdicts c.FactId with
            | FactDisclosable -> None
            | FactNotDisclosable policy -> Some policy)
        |> List.sort
        |> List.tryHead)

/// A store that offers the bucketed row read and declines every call to it.
let private decliningOver (store: PostgresFactStore) : IFactStore =
    let inner = store :> IFactStore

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
      interface IFactSliceRowRead with
          member _.QuerySeriesRows(scope, query) =
              (store :> IFactSeriesRowRead).QuerySeriesRows(scope, query)

          member _.QuerySliceRows(scope, query, metrics) =
              (store :> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)
      interface IFactBucketRowRead with
          member _.QueryBucketRows(_, _, _, _) = async.Return None
    }

/// Revenue per unit over the two additive metrics of the comparison table:
/// the quotient a view divides a bucket's sums by.
module private UnitPrice =
    open Fuaran.Core
    open Fuaran.Compute

    let views: RegisteredView list =
        let columns = [ "revenue"; "units"; "unit_price" ]

        let view: FactViewDefinition = {
            Id = "unit_price"
            Version = "1.0.0"
            Description = "Revenue per unit."
            Table = bucketTable.Id
            Parameters = []
            Columns =
                ViewRegistry.seriesColumns @ columns
                |> List.map (fun name -> {
                    Name = name
                    Description = sprintf "The view's %s." name
                })
            Pipeline =
                DataFrameCodec.encodePipeline [
                    Project(
                        (ViewRegistry.seriesColumns @ [ "revenue"; "units" ])
                        |> List.map (fun c -> c, c)
                    )
                    Derive(
                        "unit_price",
                        Quotient(
                            Col "revenue",
                            Col "units",
                            {
                                Scale = Slot.Lit 6
                                Mode = RoundingMode.HalfEven
                            }
                        )
                    )
                ]
        }

        let composition: FactTableComposition = {
            Tables = [
                {
                    FactTableRegistration.Module = "sales"
                    Definition = bucketTable
                }
            ]
            Metrics =
                bucketRegistry.Metrics
                |> List.map (fun d -> {
                    MetricRegistration.Module = "sales"
                    Definition = d
                })
            Subjects = []
            Bindings = []
            Descriptions = [
                {
                    Module = "sales"
                    Description = {
                        TableId = bucketTable.Id
                        Description = "What an outlet sold each day."
                        Columns =
                            FactTableDefinition.metrics bucketTable
                            |> List.map (fun m -> m, sprintf "The %s of an outlet on a day." m)
                    }
                }
            ]
            DatasetModels = [
                {
                    Module = "sales"
                    Model = {
                        Tables = [ bucketTable.Id ]
                        Relations = []
                        Measures = []
                    }
                }
            ]
            Views = [
                {
                    FactViewRegistration.Module = "sales"
                    View = view
                }
            ]
        }

        match DatasetModelRegistry.check composition with
        | Error refusals ->
            failwithf
                "the model was refused: %s"
                (refusals |> List.map DatasetModelRefusal.describe |> String.concat "; ")
        | Ok models ->
            match ViewRegistry.check models composition.Views with
            | Ok views -> views
            | Error refusals ->
                failwithf "the view was refused: %s" (refusals |> List.map ViewRefusal.describe |> String.concat "; ")

let private bucketLiveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let options = {
        PostgresFactStoreOptions.defaults with
            Table = BucketTable
    }

    // A store over the corpus, written to a fresh scope.
    let corpus () = async {
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        let store =
            usedStore dataSource options events (Some bucketRegistry) (fun () -> DateTime.UtcNow)

        // A team's scope, so a viewer-aware gate decides for the viewer.
        let teamId = "t" + Guid.NewGuid().ToString("N")

        let scope =
            ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.ofStorageScope {
                ScopeId = teamId
                Container = "team-" + teamId
                Persist = true
            }

        do! bucketCorpus store scope
        return store, events, scope
    }

    let ok (label: string) (r: Async<Result<'T, string>>) : 'T =
        match Async.RunSynchronously r with
        | Ok v -> v
        | Error e -> failtestf "%s: %s" label e

    let refusal (label: string) (r: Async<Result<'T, string>>) : string =
        match Async.RunSynchronously r with
        | Ok _ -> failtestf "%s: served, and should have been refused" label
        | Error e -> e

    testList "a coarse-grain read summed in the database (live)" [

        testCaseAsync
            "under each gate configuration, a weekly and a monthly read serve the same series, withhold the same buckets under the same policies and write the same audit rows"
        <| async {
            let! store, events, scope = corpus ()
            let counting = CountingRows(store, id)
            let withheld = Collections.Generic.Dictionary<string, Map<string, int>>()

            for name, gate, context in gateConfigs store events scope do
                let! differences, series, audits = bucketDifferences counting events scope gate context
                Expect.isEmpty differences (sprintf "%s: the bucketed path answers what the engine path answers" name)

                Expect.isNonEmpty
                    (List.concat audits)
                    (sprintf "%s: the gate audited its denials, so the audit rows compared are not vacuous" name)

                withheld[name] <-
                    series
                    |> List.collect _.Withheld
                    |> List.groupBy (fun (w: FactWithheldCount) -> w.PolicyRef)
                    |> List.map (fun (policy, counts) -> policy, counts |> List.sumBy (fun w -> w.Count))
                    |> Map.ofList

            // Each facet decided something the base gate does not, so each
            // comparison held the bucketed path to a different judgement.
            let total name = withheld[name] |> Map.values |> Seq.sum

            Expect.isGreaterThan
                (total "viewer-aware, for a member")
                (total "viewer-aware, for an admin")
                "the viewer-aware gate withholds from the member what it shows the admin"

            Expect.isGreaterThan
                (total "purpose, a claim the browse refuses")
                (total "purpose, a claim the browse serves")
                "the purpose facet withholds every bucket from a claim the browse does not serve"

            for name in [ "taint"; "budget" ] do
                Expect.isTrue
                    (withheld[name].ContainsKey licensedPolicy.PolicyRef)
                    (sprintf "%s: the head derived from the licensed input is withheld under its inherited policy" name)

                Expect.isFalse
                    (withheld["base"].ContainsKey licensedPolicy.PolicyRef)
                    "which the base gate does not know"
        }

        testCaseAsync "the comparison fails against a bucketed read that drops a withheld contributor"
        <| async {
            let! store, events, scope = corpus ()
            let surfaceable = Disclosure.toString Surfaceable

            let dropping =
                CountingRows(
                    store,
                    fun b -> {
                        b with
                            Contributors = b.Contributors |> List.filter (fun c -> c.Disclosure = surfaceable)
                    }
                )

            let gate = FactDisclosureGate.held (FactDisclosureGate.create store events)
            let! differences, _, _ = bucketDifferences dropping events scope gate id

            Expect.exists
                differences
                (fun d -> d.Contains "the answers differ")
                "a bucket summed over a dropped withheld head is served where the engine path withholds it"
        }

        testCaseAsync "the bucketed path decodes no stored fact"
        <| async {
            let! store, events, scope = corpus ()

            let deps =
                bucketDeps store (FactDisclosureGate.held (FactDisclosureGate.create store events))

            let before = store.FactsDecoded

            for grain in [ FactPeriodGrain.IsoWeek; FactPeriodGrain.CalendarMonth ] do
                ok "series" (FactBrowseHandler.querySeries deps scope "u" (corpusSeries grain "units"))
                |> ignore

                ok "view read" ((FactBrowseHandler.viewInputs deps scope "u").Read(corpusViewRead grain))
                |> ignore

            Expect.equal (store.FactsDecoded - before) 0L "not even the head that holds no number"
        }

        testCaseAsync
            "grouped to a coarser subject level, at the table's own period and at ISO-week grain, the read is the heads rolled up, under each gate configuration"
        <| async {
            let! store, events, scope = corpus ()
            let buckets = store :> IFactBucketRowRead
            let until = dailyStart.AddDays(float CorpusDays)
            let query = corpusQuery "units" dailyStart until
            let units = [ MetricRef "units" ]

            let! heads = (store :> IFactSliceRowRead).QuerySliceRows(scope, query, units)

            let heads =
                match heads with
                | Some [ _, heads ] -> heads
                | _ -> failtest "the row read answers"

            for grain in [ FactPeriodGrain.Native; FactPeriodGrain.IsoWeek ] do
                let grouping = { Grain = grain; SubjectDepth = Some 1 }

                let! answer = buckets.QueryBucketRows(scope, query, units, grouping)

                let grouped =
                    match answer with
                    | Some [ _, grouped ] -> grouped
                    | _ -> failtestf "%s: the store answers a brand-level read of an additive metric" grain

                let expected =
                    match rolledUp grouping heads with
                    | Some expected -> expected
                    | None -> failtestf "%s: the reference rolls the corpus up" grain

                Expect.equal grouped expected (sprintf "%s: each brand's bucket is its skus' heads summed" grain)

                Expect.equal
                    (grouped |> List.map _.Subject.Path |> List.distinct)
                    [ [ "b01" ]; [ "b02" ] ]
                    (sprintf "%s: grouped to the brand" grain)

                for name, gate, context in gateConfigs store events scope do
                    do!
                        context (
                            async {
                                let gate = gate :?> IHeldFactRowDisclosureGate

                                let judge (groups: FactBucketRow list) =
                                    let contributors = groups |> List.collect _.Contributors

                                    gate.CheckHeldRows(
                                        scope,
                                        "u",
                                        FactBrowse,
                                        contributors |> List.map _.FactId |> List.distinct,
                                        groups
                                        |> List.collect (fun bucket ->
                                            bucket.Contributors
                                            |> List.choose (HeldFactRow.ofContributor "units" bucket))
                                    )

                                let! viaStore, storeAudit = audited events scope (judge grouped)
                                let! viaHeads, headAudit = audited events scope (judge expected)

                                Expect.equal
                                    (withheldUnder viaStore grouped)
                                    (withheldUnder viaHeads expected)
                                    (sprintf "%s, %s: the same groups withheld under the same policies" grain name)

                                Expect.equal storeAudit headAudit (sprintf "%s, %s: the same audit rows" grain name)
                            }
                        )

            let weekly = {
                FactBucketGrouping.none with
                    Grain = FactPeriodGrain.IsoWeek
            }

            let! bySku = buckets.QueryBucketRows(scope, query, units, { weekly with SubjectDepth = Some 2 })
            let! ungrouped = buckets.QueryBucketRows(scope, query, units, weekly)
            Expect.isSome ungrouped "the store answers the ungrouped weekly read"
            Expect.equal bySku ungrouped "grouping to the table's own level is the ungrouped read"

            let! atDefaults = buckets.QueryBucketRows(scope, query, units, FactBucketGrouping.none)

            Expect.equal
                atDefaults
                (rolledUp FactBucketGrouping.none heads
                 |> Option.map (fun rows -> [ MetricRef "units", rows ]))
                "at the defaults each head is its own bucket"

            let share = [ MetricRef "share" ]
            let shareQuery = corpusQuery "share" dailyStart until

            let! acrossSubjects =
                buckets.QueryBucketRows(
                    scope,
                    shareQuery,
                    share,
                    {
                        FactBucketGrouping.none with
                            SubjectDepth = Some 1
                    }
                )

            Expect.isNone acrossSubjects "a metric not declared additive is not grouped across subjects"

            let! atItsOwn = buckets.QueryBucketRows(scope, shareQuery, share, FactBucketGrouping.none)
            Expect.isSome atItsOwn "and is answered where nothing is summed"
        }

        testCaseAsync
            "a view read whose daily heads exceed the ceiling and whose buckets do not is answered from the database and refused on the engine path"
        <| async {
            let! store, events, scope = corpus ()
            let counting = CountingRows(store, id)
            let gate = FactDisclosureGate.held (FactDisclosureGate.create store events)
            let read = corpusViewRead FactPeriodGrain.IsoWeek
            let heads = bucketMetrics.Length * corpusSkus.Length * CorpusDays
            let buckets = bucketMetrics.Length * corpusSkus.Length * (CorpusDays / 7)
            let ceiling = (heads + buckets) / 2

            let within (store: IFactStore) =
                (FactBrowseHandler.viewInputsWithin ceiling (bucketDeps store gate) scope "u").Read read

            let answered = ok "bucketed" (within (counting :> IFactStore))
            Expect.equal answered.CellCount buckets "a cell per metric, sku and week"

            Expect.equal
                (refusal "engine" (within counting.EngineOnly))
                (sprintf
                    "The view's read of table '%s' would hold %d cells, over the server's view-evaluation ceiling of %d. Narrow the period range or the subject prefix."
                    bucketTable.Id
                    heads
                    ceiling)
                "the engine path holds every daily head, and refuses"
        }

        testCaseAsync "a weekly ratio view over the bucketed read is the ratio of the bucket sums the database returned"
        <| async {
            let! store, events, scope = corpus ()
            let counting = CountingRows(store, id)
            let gate = FactDisclosureGate.held (FactDisclosureGate.create store events)

            let withView (store: IFactStore) = {
                bucketDeps store gate with
                    Views = Some(ViewRegistry.seriesReader UnitPrice.views)
            }

            // Weeks 6 to 8, which hold no withheld head: a view withholds
            // every row of a series when any input it read is withheld.
            let from = dailyStart.AddDays 42.0

            let request = {
                corpusSeries FactPeriodGrain.IsoWeek "unit_price" with
                    PeriodFrom = from
                    View =
                        Some {
                            ViewId = "unit_price"
                            Arguments = Map.empty
                        }
            }

            let calls = counting.BucketCalls

            let viaBuckets =
                ok "bucketed" (FactBrowseHandler.querySeries (withView counting) scope "u" request)

            Expect.isGreaterThan counting.BucketCalls calls "the view's input was read through the bucketed read"

            // A view-sourced point is stamped with when its slices were read.
            let unstamped (series: FactSeries) = {
                series with
                    Points = series.Points |> List.map (fun p -> { p with AsOf = DateTime.MinValue })
            }

            Expect.equal
                (unstamped viaBuckets)
                (unstamped (
                    ok "engine" (FactBrowseHandler.querySeries (withView counting.EngineOnly) scope "u" request)
                ))
                "and the view serves what it serves over the engine path"

            let until = dailyStart.AddDays(float CorpusDays)

            let! sums =
                (store :> IFactBucketRowRead)
                    .QueryBucketRows(
                        scope,
                        corpusQuery "revenue" from until,
                        [ MetricRef "revenue"; MetricRef "units" ],
                        {
                            FactBucketGrouping.none with
                                Grain = FactPeriodGrain.IsoWeek
                        }
                    )

            let sumOf =
                match sums with
                | Some [ _, revenue; _, units ] ->
                    let keyed (rows: FactBucketRow list) =
                        rows |> List.map (fun b -> (b.Subject.Path, b.PeriodFrom), b.Sum) |> Map.ofList

                    fun (key: string list * DateTime) -> (keyed revenue).[key], (keyed units).[key]
                | _ -> failtest "the store answers the weekly read of both metrics"

            Expect.equal viaBuckets.WithheldCount 0 "nothing in these weeks is withheld"
            Expect.equal viaBuckets.Points.Length (corpusSkus.Length * 3) "a point per sku and week"

            for p in viaBuckets.Points do
                match sumOf (p.SubjectPath, p.PeriodFrom) with
                | Some revenue, Some units ->
                    Expect.equal
                        p.Value
                        (Some(Math.Round(revenue / units, 6, MidpointRounding.ToEven)))
                        "the quotient of the week's sums"
                | _ -> failtestf "a served week at %A has no sum in the database" p.PeriodFrom
        }

        testCaseAsync "a store that declines is answered by the engine path, and what was refused is refused the same"
        <| async {
            let! store, events, scope = corpus ()
            let counting = CountingRows(store, id)
            let gate = FactDisclosureGate.held (FactDisclosureGate.create store events)
            let engine = bucketDeps counting.EngineOnly gate
            let bucketed = bucketDeps (counting :> IFactStore) gate

            let read (deps: FactBrowseHandler.FactBrowseDeps) (request: FactSeriesQuery) =
                FactBrowseHandler.querySeries deps scope "u" request |> Async.RunSynchronously

            for name, request in
                [
                    "a metric not declared additive", corpusSeries FactPeriodGrain.IsoWeek "share"
                    "a range off the week's boundaries",
                    {
                        corpusSeries FactPeriodGrain.IsoWeek "units" with
                            PeriodFrom = dailyStart.AddDays 1.0
                    }
                ] do
                let viaEngine = read engine request
                Expect.isError viaEngine (sprintf "%s: refused on the engine path" name)
                Expect.equal (read bucketed request) viaEngine (sprintf "%s: and refused the same" name)

            let declined = bucketDeps (decliningOver store) gate
            let weeklyUnits = corpusSeries FactPeriodGrain.IsoWeek "units"
            Expect.isOk (read engine weeklyUnits) "the engine path serves the weekly read"

            Expect.equal
                (read declined weeklyUnits)
                (read engine weeklyUnits)
                "a store that declines is answered by the engine path"

            // A head straddling a week's end: the store declines, and the
            // engine path refuses it by name.
            do!
                assertAll store scope [
                    {
                        bucketDraft (List.head corpusSkus) "revenue" 6 (KernelFixtures.scalar 1m) Surfaceable with
                            Period = KernelFixtures.period (dailyStart.AddDays 6.0) (dailyStart.AddDays 8.0) None
                    }
                ]

            let weeklyRevenue = corpusSeries FactPeriodGrain.IsoWeek "revenue"
            let calls = counting.BucketCalls
            let viaEngine = read engine weeklyRevenue

            match viaEngine with
            | Error e -> Expect.stringContains e "straddles a bucket boundary" "the engine path refuses the straddle"
            | Ok _ -> failtest "the straddle was served"

            Expect.equal (read bucketed weeklyRevenue) viaEngine "and the read the store declines is refused the same"
            Expect.equal counting.BucketCalls (calls + 1) "after the store was asked"
        }

        // The bucketed read's pack, over the comparison corpus.
        IFactBucketRowReadContract.tests "PostgresFactStore" (fun () ->
            let store, _, scope = corpus () |> Async.RunSynchronously

            {
                Rows = store :> IFactSliceRowRead
                Buckets = store :> IFactBucketRowRead
                Scope = scope
                Query = corpusQuery "units" dailyStart (dailyStart.AddDays(float CorpusDays))
                Additive = [ MetricRef "units"; MetricRef "revenue" ]
                NotAdditive = [ MetricRef "share" ]
                Grain = FactPeriodGrain.IsoWeek
                SubjectDepth = 1
            })
    ]

let private bucketReadTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" ->
        testList "a coarse-grain read summed in the database (live)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
        ]
    | conn -> bucketLiveTests conn


// ─── The corpus read through a delegated table ───────────────────────
//
// The comparison corpus written as a delegated table: the same skus, days and
// values, its classifications published per cell by an imported run (one
// cell left unplaced, so it is narrowed to `Internal`), a cell that holds no
// number, and a later sliced run revising one day. The decorator sums a
// coarse-grain read of it in one pass over the rows the read keeps, and each
// read is held to the engine path under each gate configuration, as the
// PostgreSQL store's is above.

/// The comparison table bound to the delegate writer.
let private delegatedBucketTables: IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "sales"
            Definition = bucketTable
        }
    ] [ BindFactTable(bucketTable.Id, DelegateFact.Destination) ]

/// The classification the corpus publishes a cell at; `None` for the one
/// cell left unplaced.
let private publishedAt (at: int) (metric: string) (i: int) : Disclosure option =
    match at, metric, i with
    | 0, "units", 3 -> Some(Restricted "licence-x")
    | 1, "units", 10 -> None
    | 3, "units", 20 -> Some(Restricted "sales")
    | _ -> Some Surfaceable

/// The corpus's rows of `days`, the revised sku's units on day 5 `revised`.
let private delegatedCorpusRows (days: int list) (revised: decimal option) : FactTableRow list = [
    for at, path in List.indexed corpusSkus do
        for i in days ->
            {
                Subject = path
                Period = day i
                Values =
                    Map.ofList [
                        for metric in bucketMetrics @ [ "share" ] ->
                            metric,
                            match at, metric, i, revised with
                            | 4, "units", 30, _ -> Absent "not loaded for this day"
                            | 2, "units", 5, Some value -> KernelFixtures.scalar value
                            | _ ->
                                KernelFixtures.scalar (
                                    decimal (100 * at + i % 7 + 1) + (if metric = "revenue" then 0.25m else 0.5m)
                                )
                    ]
            }
]

/// A delegated store over `inner` holding the comparison corpus, written to a
/// fresh team scope; with the delegate writer, the events and the scope.
let private delegatedCorpusOver (inner: IBlobStorage -> IEventStore -> (unit -> DateTime) -> IFactStore) = async {
    let blobs = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        dailyStart.AddDays(90.0).AddSeconds(float ticks.Value)

    let delegates =
        match DelegateFacts.resolve delegatedBucketTables (Some bucketRegistry) [ bucketTable.Id ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let store =
        DelegatedFactStore.create (inner blobs events clock) blobs delegates (Some bucketRegistry) clock

    let writer =
        DelegatedFactStore.writer
            None
            blobs
            events
            delegatedBucketTables
            (Some bucketRegistry)
            delegates
            (fun () -> Some(store :> IFactStore))
            clock

    let teamId = "t" + Guid.NewGuid().ToString("N")

    let scope =
        ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.ofStorageScope {
            ScopeId = teamId
            Container = "team-" + teamId
            Persist = true
        }

    let commit (provenance: FactTableRunProvenance) (options: FactTableRunOptions) (rows: FactTableRow list) = async {
        match! writer.OpenRun(scope, bucketTable.Id, provenance = provenance, options = options) with
        | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
        | Ok opened ->
            match! writer.WriteRows(scope, opened.RunId, rows) with
            | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)
            | Ok _ ->
                match! writer.Commit(scope, opened.RunId) with
                | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
                | Ok _ -> ()
    }

    let origins =
        corpusSkus
        |> List.indexed
        |> List.groupBy (snd >> List.head)
        |> List.map (fun (brand, skus) -> {
            RootMember = brand
            CertificateRef = "cert:" + brand
            TriggerRef = "import:" + brand
            Withdrawal = None
            Cells = [
                for at, path in skus do
                    for metric in bucketMetrics @ [ "share" ] do
                        for i in 0 .. CorpusDays - 1 do
                            match publishedAt at metric i with
                            | Some disclosure ->
                                let period = day i

                                {
                                    Subject = path
                                    Metric = metric
                                    From = Instant.toDateTime period.From
                                    To = Instant.toDateTime period.To
                                    Disclosure = disclosure
                                }
                            | None -> ()
            ]
        })

    do! commit (ImportedRun origins) FactTableRunOptions.none (delegatedCorpusRows [ 0 .. CorpusDays - 1 ] None)

    // A revision: one sku's units on day 5 is the later value.
    do!
        commit
            ComputedRun
            (FactTableRunOptions.none |> FactTableRunOptions.forSlice (day 5))
            (delegatedCorpusRows [ 5 ] (Some 999.75m))

    return store, events, scope
}

/// The corpus as a delegated table over the blob store.
let private delegatedCorpus () =
    delegatedCorpusOver (fun blobs events clock ->
        BlobFactStore.createWithRegistryAndClock blobs events (Some bucketRegistry) clock)

let private delegatedBucketOfflineTests =
    testList "the corpus read through a delegated table" [

        testCaseAsync
            "under each gate configuration, a weekly and a monthly read serve the same series, withhold the same buckets under the same policies and write the same audit rows"
        <| async {
            let! store, events, scope = delegatedCorpus ()
            let counting = CountingRows(store, id)
            let withheld = Collections.Generic.Dictionary<string, int>()

            for name, gate, context in gateConfigs store events scope do
                let! differences, series, audits = bucketDifferences counting events scope gate context
                Expect.isEmpty differences (sprintf "%s: the bucketed path answers what the engine path answers" name)

                Expect.isNonEmpty
                    (List.concat audits)
                    (sprintf "%s: the gate audited its denials, so the audit rows compared are not vacuous" name)

                withheld[name] <- series |> List.collect _.Withheld |> List.sumBy _.Count

            Expect.isGreaterThan
                withheld["viewer-aware, for a member"]
                withheld["viewer-aware, for an admin"]
                "the viewer-aware gate withholds from the member what it shows the admin"

            Expect.isGreaterThan
                withheld["purpose, a claim the browse refuses"]
                withheld["purpose, a claim the browse serves"]
                "the purpose facet withholds every bucket from a claim the browse does not serve"
        }

        testCaseAsync "the comparison fails against a bucketed read that drops a withheld contributor"
        <| async {
            let! store, events, scope = delegatedCorpus ()
            let surfaceable = Disclosure.toString Surfaceable

            let dropping =
                CountingRows(
                    store,
                    fun b -> {
                        b with
                            Contributors = b.Contributors |> List.filter (fun c -> c.Disclosure = surfaceable)
                    }
                )

            let gate = FactDisclosureGate.held (FactDisclosureGate.create store events)
            let! differences, _, _ = bucketDifferences dropping events scope gate id

            Expect.exists
                differences
                (fun d -> d.Contains "the answers differ")
                "a bucket summed over a dropped withheld head is served where the engine path withholds it"
        }

        testCaseAsync
            "grouped to a coarser subject level, at the table's own period and at ISO-week grain, the read is the heads rolled up, under each gate configuration"
        <| async {
            let! store, events, scope = delegatedCorpus ()
            let buckets = store :> IFactBucketRowRead
            let until = dailyStart.AddDays(float CorpusDays)
            let query = corpusQuery "units" dailyStart until
            let units = [ MetricRef "units" ]

            let! heads = (store :> IFactSliceRowRead).QuerySliceRows(scope, query, units)

            let heads =
                match heads with
                | Some [ _, heads ] -> heads
                | _ -> failtest "the row read answers"

            Expect.equal heads.Length (corpusSkus.Length * CorpusDays) "a head per sku and day"

            for grain in [ FactPeriodGrain.Native; FactPeriodGrain.IsoWeek ] do
                let grouping = { Grain = grain; SubjectDepth = Some 1 }

                let! answer = buckets.QueryBucketRows(scope, query, units, grouping)

                let grouped =
                    match answer with
                    | Some [ _, grouped ] -> grouped
                    | _ -> failtestf "%s: the store answers a brand-level read of an additive metric" grain

                let expected =
                    match rolledUp grouping heads with
                    | Some expected -> expected
                    | None -> failtestf "%s: the reference rolls the corpus up" grain

                Expect.equal grouped expected (sprintf "%s: each brand's bucket is its skus' heads summed" grain)

                Expect.equal
                    (grouped |> List.map _.Subject.Path |> List.distinct)
                    [ [ "b01" ]; [ "b02" ] ]
                    (sprintf "%s: grouped to the brand" grain)

                for name, gate, context in gateConfigs store events scope do
                    do!
                        context (
                            async {
                                let gate = gate :?> IHeldFactRowDisclosureGate

                                let judge (groups: FactBucketRow list) =
                                    let contributors = groups |> List.collect _.Contributors

                                    gate.CheckHeldRows(
                                        scope,
                                        "u",
                                        FactBrowse,
                                        contributors |> List.map _.FactId |> List.distinct,
                                        groups
                                        |> List.collect (fun bucket ->
                                            bucket.Contributors
                                            |> List.choose (HeldFactRow.ofContributor "units" bucket))
                                    )

                                let! viaStore, storeAudit = audited events scope (judge grouped)
                                let! viaHeads, headAudit = audited events scope (judge expected)

                                Expect.equal
                                    (withheldUnder viaStore grouped)
                                    (withheldUnder viaHeads expected)
                                    (sprintf "%s, %s: the same groups withheld under the same policies" grain name)

                                Expect.equal storeAudit headAudit (sprintf "%s, %s: the same audit rows" grain name)
                            }
                        )

            let weekly = {
                FactBucketGrouping.none with
                    Grain = FactPeriodGrain.IsoWeek
            }

            let! bySku = buckets.QueryBucketRows(scope, query, units, { weekly with SubjectDepth = Some 2 })
            let! ungrouped = buckets.QueryBucketRows(scope, query, units, weekly)
            Expect.isSome ungrouped "the store answers the ungrouped weekly read"
            Expect.equal bySku ungrouped "grouping to the table's own level is the ungrouped read"

            let! atDefaults = buckets.QueryBucketRows(scope, query, units, FactBucketGrouping.none)

            Expect.equal
                atDefaults
                (rolledUp FactBucketGrouping.none heads
                 |> Option.map (fun rows -> [ MetricRef "units", rows ]))
                "at the defaults each head is its own bucket"

            let share = [ MetricRef "share" ]
            let shareQuery = corpusQuery "share" dailyStart until

            let! acrossSubjects =
                buckets.QueryBucketRows(
                    scope,
                    shareQuery,
                    share,
                    {
                        FactBucketGrouping.none with
                            SubjectDepth = Some 1
                    }
                )

            Expect.isNone acrossSubjects "a metric not declared additive is not grouped across subjects"

            let! atItsOwn = buckets.QueryBucketRows(scope, shareQuery, share, FactBucketGrouping.none)
            Expect.isSome atItsOwn "and is answered where nothing is summed"
        }
    ]

/// The corpus read through a delegated table, against PostgreSQL: the same
/// buckets from the PostgreSQL store and from a delegated table holding the
/// same rows, and a decorator over the PostgreSQL store answering a table it
/// does not hold with the PostgreSQL store's own bucketed read.
let private delegatedBucketLiveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let options = {
        PostgresFactStoreOptions.defaults with
            Table = BucketTable
    }

    testList "the corpus read through a delegated table, against PostgreSQL (live)" [

        testCaseAsync
            "the PostgreSQL store and a delegated table holding the same rows return the same buckets, and the browse the same points"
        <| async {
            let clock () = dailyStart.AddDays 90.0
            let scope = TestScope.resolved (newScope ())
            let rows = delegatedCorpusRows [ 0 .. CorpusDays - 1 ] None

            let commit (writer: IFactTableWriter) = async {
                match! writer.OpenRun(scope, bucketTable.Id) with
                | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)
                | Ok opened ->
                    match! writer.WriteRows(scope, opened.RunId, rows) with
                    | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)
                    | Ok _ ->
                        match! writer.Commit(scope, opened.RunId) with
                        | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)
                        | Ok _ -> ()
            }

            let pgEvents = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let pg = usedStore dataSource options pgEvents (Some bucketRegistry) clock

            do!
                commit (
                    DefaultFactTableWriter.createWithClock
                        (pg :> IFactStore)
                        (InMemoryBlobStorage.InMemoryBlobStorage())
                        pgEvents
                        bucketTables
                        (Some bucketRegistry)
                        clock
                )

            let blobs = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let delegateEvents = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let delegates =
                match DelegateFacts.resolve delegatedBucketTables (Some bucketRegistry) [ bucketTable.Id ] with
                | Ok ds -> ds
                | Error e -> failtestf "resolve: %s" e

            let delegated =
                DelegatedFactStore.create
                    (BlobFactStore.createWithRegistryAndClock blobs delegateEvents (Some bucketRegistry) clock)
                    blobs
                    delegates
                    (Some bucketRegistry)
                    clock

            do!
                commit (
                    DelegatedFactStore.writer
                        None
                        blobs
                        delegateEvents
                        delegatedBucketTables
                        (Some bucketRegistry)
                        delegates
                        (fun () -> Some(delegated :> IFactStore))
                        clock
                )

            let until = dailyStart.AddDays(float CorpusDays)
            let query = corpusQuery "units" dailyStart until
            let metrics = bucketMetrics |> List.map MetricRef

            for grouping in
                [
                    {
                        FactBucketGrouping.none with
                            Grain = FactPeriodGrain.IsoWeek
                    }
                    {
                        Grain = FactPeriodGrain.CalendarMonth
                        SubjectDepth = Some 1
                    }
                    {
                        Grain = FactPeriodGrain.Native
                        SubjectDepth = Some 1
                    }
                ] do
                let! fromPostgres = (pg :> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)
                let! fromDelegate = (delegated :> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)
                Expect.isSome fromPostgres (sprintf "%A: the PostgreSQL store answers" grouping)

                // The two writers mint each head under its own evidence, so
                // the heads' ids differ; everything a reader is served does
                // not.
                let points (answer: (MetricRef * FactBucketRow list) list option) =
                    answer
                    |> Option.map (
                        List.map (fun (metric, buckets) ->
                            metric,
                            buckets
                            |> List.map (fun b ->
                                b.Subject,
                                b.PeriodFrom,
                                b.PeriodTo,
                                b.Label,
                                b.Sum,
                                b.AsOf,
                                b.Contributors |> List.map _.Disclosure))
                    )

                Expect.equal
                    (points fromDelegate)
                    (points fromPostgres)
                    (sprintf "%A: the same buckets, a contributor per head" grouping)

            let read (store: IFactStore) (events: IEventStore) (metric: string) =
                match
                    FactBrowseHandler.querySeries
                        (bucketDeps store (FactDisclosureGate.held (FactDisclosureGate.create store events)))
                        scope
                        "u"
                        (corpusSeries FactPeriodGrain.IsoWeek metric)
                    |> Async.RunSynchronously
                with
                | Ok s -> s
                | Error e -> failtestf "weekly %s series: %s" metric e

            for metric in bucketMetrics do
                let fromPostgres = read pg pgEvents metric
                Expect.equal fromPostgres.Points.Length (corpusSkus.Length * CorpusDays / 7) "a point per sku and week"

                Expect.equal
                    (read delegated delegateEvents metric)
                    fromPostgres
                    (sprintf "the weekly %s series, point for point" metric)
        }

        testCaseAsync
            "a decorator over the PostgreSQL store answers a table it does not hold with the PostgreSQL store's bucketed read"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let pg =
                usedStore dataSource options events (Some bucketRegistry) (fun () -> DateTime.UtcNow)

            let scope = TestScope.resolved (newScope ())
            do! bucketCorpus pg scope

            let decorator =
                DelegatedFactStore.create
                    pg
                    (InMemoryBlobStorage.InMemoryBlobStorage())
                    []
                    (Some bucketRegistry)
                    (fun () -> DateTime.UtcNow)

            let until = dailyStart.AddDays(float CorpusDays)
            let metrics = bucketMetrics |> List.map MetricRef

            let weekly = {
                FactBucketGrouping.none with
                    Grain = FactPeriodGrain.IsoWeek
            }

            let! fromPostgres =
                (pg :> IFactBucketRowRead).QueryBucketRows(scope, corpusQuery "units" dailyStart until, metrics, weekly)

            let! forwarded =
                (decorator :> IFactBucketRowRead)
                    .QueryBucketRows(scope, corpusQuery "units" dailyStart until, metrics, weekly)

            Expect.isSome fromPostgres "the PostgreSQL store answers"
            Expect.equal forwarded fromPostgres "the decorator forwards the read, bucket for bucket"

            let gate = FactDisclosureGate.held (FactDisclosureGate.create pg events)
            let! differences, _, _ = bucketDifferences (CountingRows(decorator, id)) events scope gate id
            Expect.isEmpty differences "and the browse over the decorator answers what the engine path answers"
        }
    ]

/// The corpus read through a delegated table: offline, and against
/// PostgreSQL where `TOOLUP_TEST_POSTGRES` names it (one Pending case
/// without it, never Failed).
let private delegatedBucketTests =
    testList "the corpus read through a delegated table: a coarse-grain read summed in one pass" [
        delegatedBucketOfflineTests

        match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
        | null
        | "" ->
            testList "the corpus read through a delegated table, against PostgreSQL (live)" [
                ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
            ]
        | conn -> delegatedBucketLiveTests conn
    ]

// ─── A view's leading roll-up answered by the store ──────────────────
//
// A view that sums the outlets table to its brands, read through the
// browse's view-input read: by the row path, which reads and judges every
// head, and by the store path, which reads the brands' sums and judges one
// figure of each classification.

/// Brand totals over the outlets table: each additive metric summed per
/// brand and period, as a series of brands.
module private BrandTotals =
    open Fuaran.Core
    open Fuaran.Compute

    /// Every view of this section, by id: `pipeline` over the outlets table,
    /// answering the series columns and `value`.
    let viewsOf (defined: (string * string list * Transform list) list) : RegisteredView list =
        let view (id: string, value: string list, pipeline: Transform list) : FactViewDefinition = {
            Id = id
            Version = "1.0.0"
            Description = sprintf "The %s view." id
            Table = bucketTable.Id
            Parameters = []
            Columns =
                ViewRegistry.seriesColumns @ value
                |> List.map (fun name -> {
                    Name = name
                    Description = sprintf "The view's %s." name
                })
            Pipeline = DataFrameCodec.encodePipeline pipeline
        }

        let composition: FactTableComposition = {
            Tables = [
                {
                    FactTableRegistration.Module = "sales"
                    Definition = bucketTable
                }
            ]
            Metrics =
                bucketRegistry.Metrics
                |> List.map (fun d -> {
                    MetricRegistration.Module = "sales"
                    Definition = d
                })
            Subjects = [
                {
                    SubjectRegistration.Module = "sales"
                    Definition = {
                        Id = "outlets"
                        Name = "Outlets"
                        Levels = [ "brand"; "sku" ]
                        Calendar = None
                    }
                }
            ]
            Bindings = []
            Descriptions = [
                {
                    Module = "sales"
                    Description = {
                        TableId = bucketTable.Id
                        Description = "What an outlet sold each day."
                        Columns =
                            FactTableDefinition.metrics bucketTable
                            |> List.map (fun m -> m, sprintf "The %s of an outlet on a day." m)
                    }
                }
            ]
            DatasetModels = [
                {
                    Module = "sales"
                    Model = {
                        Tables = [ bucketTable.Id ]
                        Relations = []
                        Measures = []
                    }
                }
            ]
            Views =
                defined
                |> List.map (fun d -> {
                    FactViewRegistration.Module = "sales"
                    View = view d
                })
        }

        match DatasetModelRegistry.check composition with
        | Error refusals ->
            failwithf
                "the model was refused: %s"
                (refusals |> List.map DatasetModelRefusal.describe |> String.concat "; ")
        | Ok models ->
            match ViewRegistry.check models composition.Views with
            | Ok views -> views
            | Error refusals ->
                failwithf "the view was refused: %s" (refusals |> List.map ViewRefusal.describe |> String.concat "; ")

    /// The series columns of a brand, then `value`.
    let asBrands (value: string list) : Transform list = [
        Derive(FactBrowseSlice.SubjectColumn, Col "brand")
        Derive(FactBrowseSlice.PathColumn, Col "brand")
        Project(ViewRegistry.seriesColumns @ value |> List.map (fun c -> c, c))
    ]

    /// Each additive metric summed per brand and period.
    let brandSums: Transform =
        GroupBy(
            [ "brand"; FactBrowseSlice.FromColumn; FactBrowseSlice.ToColumn ],
            [
                for m in bucketMetrics do
                    {
                        Name = m
                        Fn = Sum
                        Of = m
                        Weight = None
                    }
            ]
        )

    /// The brand totals view: the sums, as a series of brands.
    let totals = "brand_totals", bucketMetrics, brandSums :: asBrands bucketMetrics

    /// Units per sku, with no roll-up: a view whose pipeline begins with a
    /// derivation.
    let skuUnits =
        "sku_units",
        [ "units" ],
        [
            Derive("doubled", Binary(Add, Col "units", Col "units"))
            Project(ViewRegistry.seriesColumns @ [ "units" ] |> List.map (fun c -> c, c))
        ]

    let views = viewsOf [ totals; skuUnits ]

/// A view-sourced series of `metric` from `view`, over `[from, until)` at `grain`.
let private viewSeries
    (view: string)
    (metric: string)
    (grain: string)
    (from: DateTime)
    (until: DateTime)
    : FactSeriesQuery =
    {
        TableId = bucketTable.Id
        Metric = metric
        SubjectPrefix = []
        SubjectLevel = None
        PeriodFrom = from
        PeriodTo = until
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = Some { ViewId = view; Arguments = Map.empty }
        Grain = Some grain
    }

/// The brand totals of `metric` over the comparison corpus's days, at `grain`.
let private totalsOver (metric: string) (grain: string) =
    viewSeries "brand_totals" metric grain dailyStart (dailyStart.AddDays(float CorpusDays))

/// A store's reads as the browse sees them, offering the grouped read by
/// classification with each answer passed through `alter`, or declining it
/// when `declines`, and counting what each read returns.
type private ClassRows(inner: PostgresFactStore, alter: FactBucketClassGroup -> FactBucketClassGroup, declines: bool) =
    let store = inner :> IFactStore
    let mutable heads = 0L
    let mutable rowReads = 0
    let mutable held = 0L
    let mutable classCalls = 0

    /// The heads the row reads returned so far.
    member _.Heads = heads

    /// The row reads, and grouped row reads, asked so far.
    member _.RowReads = rowReads

    /// The buckets and classes the grouped reads returned so far.
    member _.Held = held

    /// The grouped reads by classification asked so far.
    member _.ClassCalls = classCalls

    interface IFactSliceRowRead with
        member _.QuerySeriesRows(scope, query) = async {
            rowReads <- rowReads + 1
            let! rows = (inner :> IFactSeriesRowRead).QuerySeriesRows(scope, query)
            rows |> Option.iter (fun r -> heads <- heads + int64 r.Length)
            return rows
        }

        member _.QuerySliceRows(scope, query, metrics) = async {
            rowReads <- rowReads + 1
            let! groups = (inner :> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)

            groups
            |> Option.iter (fun g -> heads <- heads + (g |> List.sumBy (snd >> List.length) |> int64))

            return groups
        }

    interface IFactBucketRowRead with
        member _.QueryBucketRows(scope, query, metrics, grouping) =
            rowReads <- rowReads + 1
            (inner :> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)

    interface IFactBucketClassRead with
        member _.QueryBucketClasses(scope, query, metrics, grouping) = async {
            classCalls <- classCalls + 1

            if declines then
                return None
            else
                let! groups = (inner :> IFactBucketClassRead).QueryBucketClasses(scope, query, metrics, grouping)
                let groups = groups |> Option.map (List.map alter)

                for g in Option.defaultValue [] groups do
                    held <- held + int64 (g.Buckets.Length + g.Classes.Length)

                return groups
        }

    interface IFactStore with
        member _.Assert(scope, draft) = store.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = store.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = store.Get(scope, factId)
        member _.Query(scope, query) = store.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            store.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            store.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = store.QueryPopulation(scope, query)

/// The browse over `store` and `gate`, reading the section's views.
let private rollUpDeps (store: IFactStore) (gate: IHeldFactDisclosureGate) : FactBrowseHandler.FactBrowseDeps = {
    bucketDeps store gate with
        Views = Some(ViewRegistry.seriesReader BrandTotals.views)
}

/// A view-sourced series read as the browse reads it, its view's own table
/// bounded by `ceiling` rows held.
let private seriesWithin
    (ceiling: int)
    (deps: FactBrowseHandler.FactBrowseDeps)
    (scope: ResolvedScope)
    (request: FactSeriesQuery)
    : Async<Result<FactSeries, string>> =
    (ViewRegistry.seriesReader BrandTotals.views :?> IFactViewInputSeriesReader)
        .ReadSeriesFrom(
            FactBrowseHandler.viewInputsWithin ceiling deps scope "u",
            DateTime.UtcNow,
            request,
            request.View.Value
        )

/// A series as compared: a view-sourced point is stamped with when its
/// slices were read.
let private unstampedSeries (answer: Result<FactSeries, string>) =
    answer
    |> Result.map (fun series -> {
        series with
            Points = series.Points |> List.map (fun p -> { p with AsOf = DateTime.MinValue })
    })

/// Every difference between the row path's and the store path's answers to
/// `requests` under `gate`, run in `context`, with how many the store path
/// served from the grouped read and the row path's series: empty when they
/// serve the same series, withhold the same columns with the same counts by
/// policy and write the same audit rows. The row path is the store's reads
/// with no grouped read by classification, which is the browse as it was.
let private rollUpDifferences
    (store: ClassRows)
    (rows: IFactStore)
    (events: IEventStore)
    (scope: ResolvedScope)
    (gate: IHeldFactDisclosureGate)
    (context: Async<unit> -> Async<unit>)
    (requests: FactSeriesQuery list)
    : Async<string list * int * FactSeries list> =
    async {
        let differences = ResizeArray<string>()
        let mutable served = 0
        let answered = ResizeArray<FactSeries>()

        do!
            context (
                async {
                    for request in requests do
                        let name = sprintf "%s %s" request.Metric (FactPeriodGrain.ofRequest request.Grain)

                        let! viaRows, rowAudit =
                            audited
                                events
                                scope
                                (FactBrowseHandler.querySeries (rollUpDeps rows gate) scope "u" request)

                        let reads, calls = store.RowReads, store.ClassCalls

                        let! viaStore, storeAudit =
                            audited
                                events
                                scope
                                (FactBrowseHandler.querySeries (rollUpDeps (store :> IFactStore) gate) scope "u" request)

                        if store.ClassCalls > calls && store.RowReads = reads then
                            served <- served + 1

                        if unstampedSeries viaRows <> unstampedSeries viaStore then
                            differences.Add(sprintf "%s: the answers differ" name)

                        if rowAudit <> storeAudit then
                            differences.Add(sprintf "%s: the audit rows differ" name)

                        match viaRows with
                        | Ok series -> answered.Add series
                        | Error e -> differences.Add(sprintf "%s: refused (%s)" name e)
                }
            )

        return List.ofSeq differences, served, List.ofSeq answered
    }

/// The comparison corpus's skus and days with no special head: every head
/// holding a number, classified by `disclosureOf` its path, written to `scope`.
let private plainCorpus (store: IFactStore) (scope: ResolvedScope) (disclosureOf: string list -> Disclosure) = async {
    do!
        assertAll store scope [
            for path in corpusSkus do
                for metric in bucketMetrics do
                    for i in 0 .. CorpusDays - 1 ->
                        let at = List.findIndex ((=) path) corpusSkus

                        bucketDraft
                            path
                            metric
                            i
                            (KernelFixtures.scalar (decimal (100 * at + i % 7 + 1) + 0.25m))
                            (disclosureOf path)
        ]
}

/// A policy whose contributing party's data a disclosed figure carries: the
/// gate admits it at the browse and owes an access row for it.
let private partnerPolicy: DisclosurePolicy = {
    PolicyRef = "partner"
    Mode = Plain
    PermitSurfaces = [ FactBrowse ]
    ContributorScope = Some "partner-co"
}

/// One reason the store path is not taken: its name, its corpus, its gate,
/// whether the store declines, the read and the reason a refusal names.
type private Fallback = {
    Name: string
    Corpus: unit -> Async<PostgresFactStore * IEventStore * ResolvedScope>
    Gate: PostgresFactStore -> IEventStore -> IHeldFactDisclosureGate
    Declines: bool
    Request: FactSeriesQuery
    Reason: string
}

let private rollUpLiveTests (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn

    let options = {
        PostgresFactStoreOptions.defaults with
            Table = BucketTable
    }

    let fresh () =
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        let store =
            usedStore dataSource options events (Some bucketRegistry) (fun () -> DateTime.UtcNow)

        let teamId = "t" + Guid.NewGuid().ToString("N")

        let scope =
            ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.ofStorageScope {
                ScopeId = teamId
                Container = "team-" + teamId
                Persist = true
            }

        store, events, scope

    // The comparison corpus, with a head of every kind a gate decides
    // differently.
    let corpus () = async {
        let store, events, scope = fresh ()
        do! bucketCorpus store scope
        return store, events, scope
    }

    // Every head surfaceable but those `disclosureOf` classifies otherwise.
    let plain (disclosureOf: string list -> Disclosure) () = async {
        let store, events, scope = fresh ()
        do! plainCorpus store scope disclosureOf
        return store, events, scope
    }

    let requests = [
        for grain in [ FactPeriodGrain.Native; FactPeriodGrain.IsoWeek ] do
            for metric in bucketMetrics -> totalsOver metric grain
    ]

    let platform (store: PostgresFactStore) (events: IEventStore) =
        FactDisclosureGate.held (FactDisclosureGate.create store events)

    let ok (label: string) (r: Async<Result<'T, string>>) : 'T =
        match Async.RunSynchronously r with
        | Ok v -> v
        | Error e -> failtestf "%s: %s" label e

    let refusal (label: string) (r: Async<Result<'T, string>>) : string =
        match Async.RunSynchronously r with
        | Ok _ -> failtestf "%s: served, and should have been refused" label
        | Error e -> e

    testList "a view's leading roll-up answered by the store (live)" [

        testCaseAsync
            "the grouped read by classification sums what the grouped row read sums, and holds one row per metric and classification"
        <| async {
            let! store, _, scope = corpus ()
            let until = dailyStart.AddDays(float CorpusDays)
            let query = corpusQuery "units" dailyStart until
            let metrics = [ MetricRef "units"; MetricRef "revenue" ]

            let! rows = (store :> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)

            let subjectOf =
                match rows with
                | Some groups ->
                    groups
                    |> List.collect snd
                    |> List.map (fun r -> r.Member.FactId, r.Member.Subject)
                    |> Map.ofList
                | None -> failtest "the row read answers"

            for grouping in
                [
                    {
                        Grain = FactPeriodGrain.Native
                        SubjectDepth = Some 1
                    }
                    {
                        Grain = FactPeriodGrain.IsoWeek
                        SubjectDepth = Some 1
                    }
                    {
                        Grain = FactPeriodGrain.IsoWeek
                        SubjectDepth = None
                    }
                    {
                        Grain = FactPeriodGrain.Native
                        SubjectDepth = Some 0
                    }
                ] do
                let name = sprintf "%s to depth %A" grouping.Grain grouping.SubjectDepth
                let! byRows = (store :> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)
                let! byClasses = (store :> IFactBucketClassRead).QueryBucketClasses(scope, query, metrics, grouping)

                match byRows, byClasses with
                | Some byRows, Some byClasses ->
                    Expect.equal
                        (byClasses |> List.map _.Metric)
                        metrics
                        (sprintf "%s: a group per metric, in order" name)

                    for (metric, buckets), group in List.zip byRows byClasses do
                        let label = sprintf "%s, %s" name metric.Value

                        Expect.equal
                            (group.Buckets
                             |> List.map (fun b -> b.Subject, b.PeriodFrom, b.PeriodTo, b.Label, b.AsOf, b.Heads))
                            (buckets
                             |> List.map (fun b ->
                                 b.Subject, b.PeriodFrom, b.PeriodTo, b.Label, b.AsOf, b.Contributors.Length))
                            (sprintf "%s: the same buckets of the same heads" label)

                        for total, bucket in List.zip group.Buckets buckets do
                            if total.Numbered = total.Heads then
                                Expect.equal total.Sum bucket.Sum (sprintf "%s: the same sum" label)

                            Expect.equal
                                total.First
                                (bucket.Contributors
                                 |> List.map (fun c -> subjectOf[c.FactId])
                                 |> List.minBy (fun s -> s.Path))
                                (sprintf "%s: the first subject is the least of the heads' subjects" label)

                        let contributors = buckets |> List.collect _.Contributors

                        Expect.equal
                            (group.Classes |> List.map (fun c -> c.Disclosure, c.Count))
                            (contributors
                             |> List.countBy _.Disclosure
                             |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)))
                            (sprintf "%s: one class per classification among the contributors, counted" label)

                        for c in group.Classes do
                            Expect.equal
                                c.Representative
                                (contributors
                                 |> List.filter (fun k -> k.Disclosure = c.Disclosure)
                                 |> List.map _.FactId
                                 |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                                 |> List.head)
                                (sprintf "%s: the representative is the class's least contributor" label)

                        Expect.equal
                            (group.Classes |> List.sumBy _.Count)
                            (group.Buckets |> List.sumBy _.Heads)
                            (sprintf "%s: the classes' counts add up to the heads summed" label)

                        if grouping.SubjectDepth = Some 1 then
                            Expect.isLessThan
                                (group.Buckets.Length + group.Classes.Length)
                                contributors.Length
                                (sprintf "%s: what is held is the buckets and the classes, not an id per head" label)
                | _ -> failtestf "%s: both reads answer (rows %b, classes %b)" name byRows.IsSome byClasses.IsSome

            // A head the store holds no classification column for.
            let unclassified =
                match rows with
                | Some((_, first :: _) :: _) -> first.Member.FactId
                | _ -> failtest "a head to unclassify"

            use cmd =
                dataSource.CreateCommand(
                    sprintf "UPDATE %s SET disclosure = NULL WHERE scope = @scope AND fact_id = @id" BucketTable
                )

            cmd.Parameters.AddWithValue("scope", scope.ScopeId) |> ignore
            cmd.Parameters.AddWithValue("id", unclassified) |> ignore
            let! updated = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            Expect.equal updated 1 "one head loses its classification column"

            let grouping = {
                Grain = FactPeriodGrain.Native
                SubjectDepth = Some 1
            }

            let! byRows = (store :> IFactBucketRowRead).QueryBucketRows(scope, query, metrics, grouping)
            let! byClasses = (store :> IFactBucketClassRead).QueryBucketClasses(scope, query, metrics, grouping)
            Expect.isNone byRows "the grouped row read declines a head with no classification"
            Expect.isNone byClasses "and so does the grouped read by classification"
        }

        testCaseAsync
            "under each gate configuration, the store path and the row path serve the same view series, withhold the same columns under the same policies and write the same audit rows"
        <| async {
            let mutable servedAnywhere = 0

            for corpusName, read in
                [
                    "the comparison corpus", corpus
                    "a plain corpus", plain (fun _ -> Surfaceable)
                ] do
                let! store, events, scope = read ()
                let rows = CountingRows(store, id) :> IFactStore
                let classes = ClassRows(store, id, false)

                for name, gate, context in gateConfigs store events scope do
                    let! differences, served, series = rollUpDifferences classes rows events scope gate context requests

                    Expect.isEmpty
                        differences
                        (sprintf "%s, %s: the store path answers what the row path answers" corpusName name)

                    Expect.equal series.Length requests.Length (sprintf "%s, %s: every read answered" corpusName name)
                    servedAnywhere <- servedAnywhere + served

                    // Served only where nothing it sums is withheld, the taint
                    // walk is inert and no access row is owed.
                    match name with
                    | "taint"
                    | "budget"
                    | "purpose, a claim the browse refuses" ->
                        Expect.equal
                            served
                            0
                            (sprintf "%s, %s: nothing is served from the grouped read" corpusName name)
                    | _ -> ()

                    if corpusName = "a plain corpus" && name = "base" then
                        Expect.equal
                            served
                            requests.Length
                            "a plain corpus under the base gate is served whole from the grouped read"

            Expect.isGreaterThan servedAnywhere 0 "the comparison held served reads, so it is not vacuous"
        }

        testCaseAsync "the comparison fails against a store path that drops a withheld contributor"
        <| async {
            let! store, events, scope = corpus ()
            let surfaceable = Disclosure.toString Surfaceable

            let dropping =
                ClassRows(
                    store,
                    (fun g -> {
                        g with
                            Classes = g.Classes |> List.filter (fun c -> c.Disclosure = surfaceable)
                    }),
                    false
                )

            let! differences, served, _ =
                rollUpDifferences dropping (CountingRows(store, id)) events scope (platform store events) id requests

            Expect.isGreaterThan served 0 "the grouped result summed over a dropped withheld head is served"

            Expect.exists
                differences
                (fun d -> d.Contains "the answers differ")
                "where the row path withholds the column"
        }

        testCaseAsync "each reason the store path is not taken leaves the row path's answer, and a refusal names it"
        <| async {
            let budgets =
                DeclassificationBudgetConfig.create (InMemoryPrivacyBudgetLedger(fun () -> DateTimeOffset.UtcNow)) [
                    DeclassificationBudget.countedCrossings "aggregate" 3
                ]

            let partnerTaint = DisclosureTaintConfig.ofLists [ partnerPolicy ] []
            let units = totalsOver "units" FactPeriodGrain.Native

            let fallback name corpus gate request reason = {
                Name = name
                Corpus = corpus
                Gate = gate
                Declines = false
                Request = request
                Reason = reason
            }

            let cases = [
                fallback "a withheld class" corpus platform units "it sums is withheld under '"
                fallback
                    "a taint configuration that can taint"
                    (plain (fun _ -> Surfaceable))
                    (fun s e -> FactDisclosureGate.held (FactDisclosureGate.createWithTaint corpusTaint s e))
                    units
                    "taint configuration can taint a figure"
                fallback
                    "a composed budget"
                    (plain (fun _ -> Surfaceable))
                    (fun s e ->
                        FactDisclosureGate.held (
                            FactDisclosureGate.createConfiguredWithBudgets (Some corpusTaint) None (Some budgets) s e
                        ))
                    units
                    "a declassification budget is composed, which the disclosure gate charges for each figure whose derivation crosses a routine"
                fallback
                    "a gate that does not judge a class read"
                    (plain (fun _ -> Surfaceable))
                    (fun s e -> FactBrowseHandler.atSurface FactBrowse (platform s e))
                    units
                    ""
                fallback
                    "an owed access row"
                    (plain (fun path ->
                        if List.head path = "b02" then
                            Restricted partnerPolicy.PolicyRef
                        else
                            Surfaceable))
                    (fun s e -> FactDisclosureGate.held (FactDisclosureGate.createWithTaint partnerTaint s e))
                    units
                    "carries a contributing party's data"
                {
                    fallback
                        "a declining store"
                        (plain (fun _ -> Surfaceable))
                        platform
                        units
                        "the store declined its grouped read" with
                        Declines = true
                }
                fallback
                    "a pipeline with no leading roll-up"
                    (plain (fun _ -> Surfaceable))
                    platform
                    (viewSeries
                        "sku_units"
                        "units"
                        FactPeriodGrain.Native
                        dailyStart
                        (dailyStart.AddDays(float CorpusDays)))
                    "does not begin with a roll-up the store answers: its first step after any filter is a project"
            ]

            for case in cases do
                let! store, events, scope = case.Corpus()
                let gate = case.Gate store events
                let classes = ClassRows(store, id, case.Declines)
                let rows = CountingRows(store, id) :> IFactStore

                let! differences, served, _ = rollUpDifferences classes rows events scope gate id [ case.Request ]
                Expect.isEmpty differences (sprintf "%s: the row path's answer, and its audit rows" case.Name)
                Expect.equal served 0 (sprintf "%s: nothing is served from the grouped read" case.Name)

                // Over the heads the row path holds, and not over the
                // groups the store path would.
                let ceiling = 200

                let viaRows =
                    refusal "the row path" (seriesWithin ceiling (rollUpDeps rows gate) scope case.Request)

                let viaStore =
                    refusal
                        "the store path"
                        (seriesWithin ceiling (rollUpDeps (classes :> IFactStore) gate) scope case.Request)

                Expect.stringStarts viaStore viaRows (sprintf "%s: the row path's refusal" case.Name)

                if case.Reason = "" then
                    Expect.equal viaStore viaRows (sprintf "%s: unchanged, naming no reason" case.Name)
                else
                    Expect.stringContains
                        viaStore
                        case.Reason
                        (sprintf "%s: naming why the store path was not taken" case.Name)
        }

        testCaseAsync
            "a read whose heads exceed the ceiling and whose groups do not is served from the grouped read, and with one figure withheld is refused naming why"
        <| async {
            let! store, events, scope = plain (fun _ -> Surfaceable) ()
            let gate = platform store events
            let request = totalsOver "units" FactPeriodGrain.Native
            let heads = corpusSkus.Length * CorpusDays
            let groups = 2 * CorpusDays
            let ceiling = (heads + groups) / 2
            let classes = ClassRows(store, id, false)

            let served =
                ok "the store path" (seriesWithin ceiling (rollUpDeps (classes :> IFactStore) gate) scope request)

            Expect.equal served.Points.Length groups "a point per brand and day"
            Expect.equal classes.RowReads 0 "no head was read"
            Expect.equal classes.Held (int64 (groups + 1)) "the groups and the one class were held"

            let ceilingRefusal =
                sprintf
                    "The view's read of table '%s' would hold %d cells, over the server's view-evaluation ceiling of %d. Narrow the period range or the subject prefix."
                    bucketTable.Id
                    heads
                    ceiling

            Expect.equal
                (refusal "the row path" (seriesWithin ceiling (rollUpDeps (CountingRows(store, id)) gate) scope request))
                ceilingRefusal
                "the row path holds every head, and refuses"

            // One figure withheld: a new sku's day under a policy the gate
            // does not know.
            do!
                assertAll store scope [
                    bucketDraft [ "b01"; "b01-new" ] "units" 7 (KernelFixtures.scalar 1m) (Restricted "unregistered")
                ]

            // The class verdict audits nothing, and the row path refuses
            // before the gate: the refused read writes no audit row.
            let! refused, rows =
                audited events scope (seriesWithin ceiling (rollUpDeps (classes :> IFactStore) gate) scope request)

            Expect.isEmpty rows "the withheld class is not audited before the ceiling refuses the read"

            Expect.equal
                (match refused with
                 | Ok _ -> failtest "the store path: served, and should have been refused"
                 | Error e -> e)
                (sprintf
                    "The view's read of table '%s' would hold %d cells, over the server's view-evaluation ceiling of %d. Narrow the period range or the subject prefix."
                    bucketTable.Id
                    (heads + 1)
                    ceiling
                 + " It reads rows, not the store's grouped result, because a figure of metric 'units' it sums is withheld under 'unregistered'.")
                "the row path refuses, naming why the store path was not taken"
        }

        testCaseAsync "grouped decimals are the row path's digit for digit, an absent metric against a zero"
        <| async {
            let store, events, scope = fresh ()
            let gate = platform store events

            // Day 0: scales that differ. Day 1: no head of b01 holds a number.
            // Day 2: b01's heads sum to zero. Day 3: b02 has no units head.
            let value (path: string list) (i: int) : FactValue =
                let at = List.findIndex ((=) path) corpusSkus

                match i, at with
                | 0, _ -> KernelFixtures.scalar ([| 1.5m; 0.25m; 100m; 0.125m; 3m; 2.50m |][at])
                | 1, at when at < 3 -> Absent "not loaded"
                | 2, 0 -> KernelFixtures.scalar 1.75m
                | 2, 1 -> KernelFixtures.scalar -1.25m
                | 2, 2 -> KernelFixtures.scalar -0.50m
                | _ -> KernelFixtures.scalar (decimal (at + i) + 0.1m)

            do!
                assertAll store scope [
                    for path in corpusSkus do
                        for i in 0..4 do
                            if not (i = 3 && List.head path = "b02") then
                                bucketDraft path "units" i (value path i) Surfaceable

                            bucketDraft path "revenue" i (KernelFixtures.scalar 1m) Surfaceable
                ]

            let request =
                viewSeries "brand_totals" "units" FactPeriodGrain.Native dailyStart (dailyStart.AddDays 5.0)

            let classes = ClassRows(store, id, false)

            let viaStore =
                ok "the store path" (FactBrowseHandler.querySeries (rollUpDeps classes gate) scope "u" request)

            Expect.equal classes.RowReads 0 "served from the grouped read"

            let viaRows =
                ok
                    "the row path"
                    (FactBrowseHandler.querySeries (rollUpDeps (CountingRows(store, id)) gate) scope "u" request)

            let digits (series: FactSeries) =
                series.Points
                |> List.map (fun p -> p.Subject, p.PeriodFrom, p.Value |> Option.map string, p.Rendering)

            Expect.equal (digits viaStore) (digits viaRows) "every point's value and rendering, digit for digit"

            let at (brand: string) (day: int) =
                viaStore.Points
                |> List.find (fun p -> p.Subject = brand && p.PeriodFrom = dailyStart.AddDays(float day))

            Expect.equal (at "b01" 0).Value (Some(1.5m + 0.25m + 100m)) "the in-process sum of day 0"
            Expect.equal (at "b01" 1).Value None "a brand whose heads hold no number is absent"
            Expect.equal (at "b01" 2).Value (Some 0m) "and one whose heads sum to zero is zero"

            Expect.isFalse
                (viaStore.Points
                 |> List.exists (fun p -> p.Subject = "b02" && p.PeriodFrom = dailyStart.AddDays 3.0))
                "and a brand with no head of the metric on a day has no point that day"
        }
    ]

let private rollUpLiveList =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" ->
        testList "a view's leading roll-up answered by the store (live)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
        ]
    | conn -> rollUpLiveTests conn

/// The brands of the measured table.
[<Literal>]
let private MeasuredBrands = 12

/// The days of the measured table: a year of them, from Monday 1 January 2024.
[<Literal>]
let private MeasuredDays = 364

let private rollUpMeasureLive (conn: string) (skus: int) =
    let dataSource = NpgsqlDataSource.Create conn

    let options = {
        PostgresFactStoreOptions.defaults with
            Table = BucketTable
    }

    testList "a view's brand totals over a Postgres-backed table near the ceiling (measured)" [
        testCaseAsync "a daily brand-totals series (recorded)"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let store =
                usedStore dataSource options events (Some bucketRegistry) (fun () -> DateTime.UtcNow)

            let scope = TestScope.resolved (newScope ())
            let writing = Diagnostics.Stopwatch.StartNew()
            let heads = MeasuredBrands * skus * MeasuredDays

            for b in 1..MeasuredBrands do
                do!
                    assertAll store scope [
                        for s in 1..skus do
                            for i in 0 .. MeasuredDays - 1 ->
                                bucketDraft
                                    (skuPath b s)
                                    "units"
                                    i
                                    (KernelFixtures.scalar (decimal (s + i % 7) + 0.25m))
                                    Surfaceable
                    ]

            printfn "Roll-up measurement: wrote %d heads in %.1f s" heads writing.Elapsed.TotalSeconds

            let gate = FactDisclosureGate(store, events) :> IHeldFactDisclosureGate
            let classes = ClassRows(store, id, false)
            let counting = CountingRows(store, id)

            let request =
                viewSeries
                    "brand_totals"
                    "units"
                    FactPeriodGrain.Native
                    dailyStart
                    (dailyStart.AddDays(float MeasuredDays))

            let readThrough (deps: FactBrowseHandler.FactBrowseDeps) () =
                FactBrowseHandler.querySeries deps scope "u" request |> Async.RunSynchronously

            let measure (path: string) (read: unit -> Result<FactSeries, string>) (held: unit -> int64 * int64) =
                let headsBefore, heldBefore = held ()
                let decodedBefore = store.FactsDecoded

                match read () with
                | Error e -> failtestf "%s: %s" path e
                | Ok s -> Expect.equal s.Points.Length (MeasuredBrands * MeasuredDays) "a point per brand and day"

                let headsAfter, heldAfter = held ()
                let decoded = store.FactsDecoded - decodedBefore
                let ms, mb = timed 2 5 (read >> ignore)

                printfn
                    "Roll-up measurement, %s: %d heads read, %d groups and classes held, %d facts decoded, a median %.1f ms and %.1f MB allocated"
                    path
                    (headsAfter - headsBefore)
                    (heldAfter - heldBefore)
                    decoded
                    ms
                    mb

            measure "store path" (readThrough (rollUpDeps classes gate)) (fun () -> classes.Heads, classes.Held)

            let rowDeps = rollUpDeps counting gate

            if heads <= FactBrowseHandler.MaxViewInputCells then
                measure "row path" (readThrough rowDeps) (fun () -> counting.Rows, 0L)
            else
                match readThrough rowDeps () with
                | Ok _ -> failtest "the row path served a read over the ceiling"
                | Error e -> printfn "Roll-up measurement, row path: refused (%s)" e

                // One figure withheld, a new sku's: the read is the row path's,
                // refused.
                do!
                    assertAll store scope [
                        bucketDraft
                            (skuPath 1 (skus + 1))
                            "units"
                            0
                            (KernelFixtures.scalar 1m)
                            (Restricted "unregistered")
                    ]

                match readThrough (rollUpDeps classes gate) () with
                | Ok _ -> failtest "the store path served a read with a withheld figure"
                | Error e ->
                    Expect.stringContains e "withheld under 'unregistered'" "the refusal names why"
                    printfn "Roll-up measurement, store path with one figure withheld: refused (%s)" e
        }
    ]

let private rollUpMeasureTests =
    match
        Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES",
        Environment.GetEnvironmentVariable "TOOLUP_TEST_FACT_ROLLUP_SKUS"
    with
    | conn, skus when not (String.IsNullOrEmpty conn) && not (String.IsNullOrEmpty skus) ->
        rollUpMeasureLive conn (int skus)
    | _ ->
        testList "a view's brand totals over a Postgres-backed table near the ceiling (measured)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES and TOOLUP_TEST_FACT_ROLLUP_SKUS not both set"
            <| fun _ -> ()
        ]

/// A view's leading roll-up answered by the store.
let private rollUpTests =
    testList "a view's leading roll-up answered by the store" [ rollUpLiveList; rollUpMeasureTests ]


[<Tests>]
let sliceReadTests =
    let live =
        match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
        | null
        | "" ->
            testList "the browse slice read over the PostgreSQL store (live)" [
                ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
            ]
        | conn -> sliceLiveTests conn

    testList "PostgresFactStore — the browse slice read" [
        sliceOfflineTests
        live
        bucketReadTests
        bucketMeasureTests
        delegatedBucketTests
        rollUpTests
    ]

// ─── The id migration re-keys the disclosure-taint index ────────────
//
// `FactStoreMigration.migrateIds` moves a scope's rows onto their
// recomputed ids, and the scope's `<table>_taint` rows move with them in
// the same transaction: each node under its fact's new id, each `fact:`
// input a node names following the fact it names, and no node left under an
// id the table no longer holds. The taint walk then answers every fact
// exactly as it did before the move, and nothing is left for a read to heal.

/// The policy the restricted fact is classified under, declared as
/// taint-propagating so the walk carries it downstream.
[<Literal>]
let private RekeyPolicy = "board-only"

let private rekeyTaintConfig =
    DisclosureTaintConfig.ofLists [
        {
            PolicyRef = RekeyPolicy
            Mode = TaintPropagating
            PermitSurfaces = []
            ContributorScope = None
        }
    ] []

/// The policies the walk carries into `factId` over `index`.
let private inheritedAt (index: DisclosureTaintIndex) (factId: string) : string list =
    (DisclosureTaint.analyzeIndex rekeyTaintConfig index (DisclosureTaintIndex.upstream index) factId)
        .InheritedPolicyRefs

let private taintRekeyLive (conn: string) =
    let dataSource = NpgsqlDataSource.Create conn
    let taintTable = TestTable + "_taint"

    let store () =
        usedStore dataSource liveOptions (InMemoryEventStore.InMemoryEventStore()) None (fun () -> DateTime.UtcNow)

    let run (sql: string) (bind: (string * obj) list) = async {
        use cmd = dataSource.CreateCommand sql

        for name, value in bind do
            cmd.Parameters.AddWithValue(name, value) |> ignore

        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        ()
    }

    let pairs (sql: string) (scope: string) = async {
        use cmd = dataSource.CreateCommand sql
        cmd.Parameters.AddWithValue("scope", scope) |> ignore
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<string * string>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                rows.Add((reader.GetString 0, reader.GetString 1))
                return! loop ()
        }

        do! loop ()
        return List.ofSeq rows
    }

    // The scope's taint rows exactly as stored, read past the store, whose
    // own read records a node for any fact that has none.
    let taintRows (scope: string) = async {
        let! rows = pairs (sprintf "SELECT fact_id, node FROM %s WHERE scope = @scope" taintTable) scope

        return
            rows
            |> List.map (fun (factId, node) ->
                factId,
                JsonSerializer.Deserialize<DisclosureTaintNode>(
                    node,
                    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                ))
            |> Map.ofList
    }

    // The scope's rows, read past the store: each id and its payload's text.
    let storedRows (scope: string) = async {
        let! rows = pairs (sprintf "SELECT fact_id, payload FROM %s WHERE scope = @scope" TestTable) scope
        return Map.ofList rows
    }

    let factIds (scope: string) = async {
        let! rows = storedRows scope
        return rows |> Map.keys |> Set.ofSeq
    }

    let indexOf (rows: Map<string, DisclosureTaintNode>) =
        DisclosureTaintIndex.ofEntries (Map.toList rows)

    let assertFact (target: PostgresFactStore) (scope: string) (draft: FactDraft) = async {
        match! (target :> IFactStore).Assert(TestScope.resolved scope, draft) with
        | Ok fact -> return fact
        | Error e -> return failtestf "assert: %s" (FactStoreError.describe e)
    }

    // Put a stored fact back under its legacy id, as a store that predates
    // the canonical frame left it: its row (id and payload, the legacy
    // saved shape) and its taint node's key.
    let toLegacy (scope: string) (fact: Fact) = async {
        let legacy = {
            fact with
                FactId = IFactStoreContract.legacyFactId fact
        }

        do!
            run (MigrationSql.rekeyRow TestTable) [
                "scope", box scope
                "from", box fact.FactId
                "to", box legacy.FactId
                "supersedes", box DBNull.Value
                "payload", box (JsonSerializer.Serialize(legacy, FactStorageJson.options))
            ]

        do!
            run (sprintf "UPDATE %s SET fact_id = @to WHERE scope = @scope AND fact_id = @from" taintTable) [
                "scope", box scope
                "from", box fact.FactId
                "to", box legacy.FactId
            ]

        return legacy
    }

    // A second copy of a stored fact under its legacy id, row and node: a
    // scope an interrupted earlier move left holding both. The copy is not
    // its lineage's head; the row under the recomputed id is.
    let duplicateUnderLegacy (scope: string) (fact: Fact) = async {
        let legacy = IFactStoreContract.legacyFactId fact

        let copy (table: string) (setPayload: bool) =
            let payload =
                if setPayload then
                    ", is_head = false, payload = @payload"
                else
                    ""

            run
                (sprintf
                    "CREATE TEMP TABLE IF NOT EXISTS rekey_copy AS SELECT * FROM %s WITH NO DATA; TRUNCATE rekey_copy; INSERT INTO rekey_copy SELECT * FROM %s WHERE scope = @scope AND fact_id = @from; UPDATE rekey_copy SET fact_id = @to%s; INSERT INTO %s SELECT * FROM rekey_copy; DROP TABLE rekey_copy"
                    table
                    table
                    payload
                    table)
                [
                    "scope", box scope
                    "from", box fact.FactId
                    "to", box legacy
                    "payload", box (JsonSerializer.Serialize({ fact with FactId = legacy }, FactStorageJson.options))
                ]

        do! copy TestTable true
        do! copy taintTable false
        return legacy
    }

    // A scope as an upgrading deployment finds it: a restricted fact, a fact
    // computed from it (its evidence naming it, `fact:<legacy id>`), both
    // under their legacy ids; a surfaceable fact held twice, under its
    // recomputed id and its legacy one; and a fact already current.
    let seed () = async {
        let target = store ()
        let scope = newScope ()

        let! restricted =
            assertFact target scope {
                draftFor "uk" "revenue" "sha256:aa" 100m with
                    Disclosure = Restricted RekeyPolicy
            }

        let restrictedLegacy = IFactStoreContract.legacyFactId restricted

        let! derived =
            assertFact target scope {
                draftFor "uk" "margin" "sha256:bb" 10m with
                    Evidence = {
                        ResultRef = None
                        InputHashes = [ FactInput.ofFactId restrictedLegacy ]
                        TriggerRef = None
                    }
            }

        let! twice = assertFact target scope (draftFor "fr" "revenue" "sha256:cc" 90m)
        let! current = assertFact target scope (draftFor "de" "revenue" "sha256:dd" 80m)
        let! restrictedAtRest = toLegacy scope restricted
        let! derivedAtRest = toLegacy scope derived
        let! twiceLegacy = duplicateUnderLegacy scope twice

        return
            target,
            scope,
            {|
                Restricted = restrictedAtRest
                Derived = derivedAtRest
                Twice = twice
                TwiceLegacy = twiceLegacy
                Current = current
            |}
    }

    let migrated (report: Result<FactIdMigrationReport, string>) =
        match report with
        | Ok r -> r
        | Error e -> failtestf "expected the migration to run, got %s" e

    let damagePayload (scope: string) (factId: string) (payload: string) =
        run (sprintf "UPDATE %s SET payload = @payload WHERE scope = @scope AND fact_id = @id" TestTable) [
            "scope", box scope
            "id", box factId
            "payload", box payload
        ]

    // `text` with its member `name` damaged by `edit`.
    let withMember (edit: string -> Nodes.JsonObject -> unit) (name: string) (text: string) =
        let node = Nodes.JsonNode.Parse(text).AsObject()
        edit name node
        node.ToJsonString()

    testList "Phase 1586 — the id migration re-keys the disclosure-taint index (live)" [

        testCaseAsync "every node moves with its fact, a dropped row's node goes, and the walk answers as before"
        <| async {
            let! target, scope, at = seed ()
            let! before = taintRows scope
            let! idsBefore = factIds scope

            Expect.equal (before |> Map.keys |> Set.ofSeq) idsBefore "seeded: one node per stored row"

            Expect.equal
                (inheritedAt (indexOf before) at.Derived.FactId)
                [ RekeyPolicy ]
                "seeded: the derived fact inherits the restriction through its legacy input"

            let! report = FactStoreMigration.migrateIds target scope false
            let r = migrated report
            Expect.equal r.Rekeyed 3 "the two legacy facts and the legacy copy moved"

            let! after = taintRows scope
            let! idsAfter = factIds scope
            let restrictedNow = Fact.computeFor at.Restricted
            let derivedNow = Fact.computeFor at.Derived
            let keys = after |> Map.keys |> Set.ofSeq

            // What the run found, before any expectation: the measurement.
            printfn
                "taint rekey: %d rows, %d nodes; orphans %A; missing %A; stale fact inputs %A"
                idsAfter.Count
                keys.Count
                (Set.difference keys idsAfter |> Set.toList)
                (Set.difference idsAfter keys |> Set.toList)
                (after
                 |> Map.toList
                 |> List.collect (fun (factId, node) ->
                     DisclosureTaintNode.namedInputs node
                     |> List.filter (fun named -> not (keys.Contains named))
                     |> List.map (fun named -> factId, named)))

            Expect.equal
                idsAfter
                (Set [ restrictedNow; derivedNow; at.Twice.FactId; at.Current.FactId ])
                "the table holds the recomputed ids, the legacy copy dropped"

            Expect.equal keys idsAfter "one node per stored row: none left under an old id, none missing"

            Expect.equal after[restrictedNow] before[at.Restricted.FactId] "the restricted fact's node moved whole"

            Expect.equal
                (DisclosureTaintNode.namedInputs after[derivedNow])
                [ restrictedNow ]
                "the derived fact's evidence input follows the fact it names"

            Expect.equal after[at.Twice.FactId] before[at.Twice.FactId] "the copy kept under its own id is untouched"
            Expect.equal after[at.Current.FactId] before[at.Current.FactId] "a current fact's node is untouched"

            for previous, now in
                [
                    at.Restricted.FactId, restrictedNow
                    at.Derived.FactId, derivedNow
                    at.TwiceLegacy, at.Twice.FactId
                    at.Current.FactId, at.Current.FactId
                ] do
                Expect.equal
                    (inheritedAt (indexOf after) now)
                    (inheritedAt (indexOf before) previous)
                    $"the walk at {now} answers as it did at {previous}"

            // The store's own read finds nothing to record.
            let! read = (target :> IDisclosureTaintIndexSource).ReadTaintIndex(TestScope.resolved scope)
            let! afterRead = taintRows scope
            Expect.equal afterRead after "the store's read recorded no node: none was missing"
            Expect.equal (DisclosureTaintIndex.toEntries read) (Map.toList after) "and reads the moved nodes"

            Expect.equal (inheritedAt read derivedNow) [ RekeyPolicy ] "a gated check still carries the restriction"
        }

        testCaseAsync "the ancestry follows the move"
        <| async {
            let! target, scope, at = seed ()
            let! report = FactStoreMigration.migrateIds target scope false
            migrated report |> ignore
            let derivedNow = Fact.computeFor at.Derived

            let! moved =
                (target :> IDisclosureTaintAncestrySource)
                    .ReadTaintAncestry(TestScope.resolved scope, [ derivedNow ], [])

            let! whole = (target :> IDisclosureTaintIndexSource).ReadTaintIndex(TestScope.resolved scope)

            Expect.equal
                moved
                (Some(DisclosureTaintIndex.ancestry [ derivedNow ] [] whole))
                "the ancestry of the ids it moved to"

            Expect.equal (inheritedAt moved.Value derivedNow) [ RekeyPolicy ] "which carry the restriction"
        }

        testCaseAsync "a dry run moves no node, and a second run changes nothing"
        <| async {
            let! target, scope, _ = seed ()
            let! before = taintRows scope

            let! dry = FactStoreMigration.migrateIds target scope true
            Expect.isTrue (migrated dry).DryRun "a dry run"
            let! afterDry = taintRows scope
            Expect.equal afterDry before "a dry run writes no taint row"

            let! _ = FactStoreMigration.migrateIds target scope false
            let! once = taintRows scope
            let! again = FactStoreMigration.migrateIds target scope false
            Expect.equal (migrated again).Rekeyed 0 "a second run plans nothing"
            let! twice = taintRows scope
            Expect.equal twice once "and leaves every node as the first run did"
        }

        // A stored fact with no value, in each form a row can hold it. The
        // cause named is the blob store's, word for word, for the shape the
        // migration reads; the specification's encoding is refused by its
        // decoder, in the decoder's words.
        for damage, edit in
            [
                "its value missing",
                (fun (name: string) (node: Nodes.JsonObject) ->
                    Expect.isTrue (node.Remove name) $"the stored fact holds {name}")
                "a null value",
                (fun name node ->
                    Expect.isTrue (node.ContainsKey name) $"the stored fact holds {name}"
                    node[name] <- null)
            ] do
            for shape, legacyId, member', text, cause in
                [
                    "under a legacy id",
                    true,
                    "Value",
                    (fun (f: Fact) -> JsonSerializer.Serialize(f, FactStorageJson.options)),
                    "the fact's value is missing or null"
                    "in the legacy shape under its current id",
                    false,
                    "Value",
                    (fun f -> JsonSerializer.Serialize(f, FactStorageJson.options)),
                    "the fact's value is missing or null"
                    "in the specification's encoding",
                    false,
                    "value",
                    (fun f -> FactWire.writeFact f |> Result.defaultWith (Refusal.describe >> failtest)),
                    "does not parse as a fact"
                ] do
                testCaseAsync $"a fact with {damage}, {shape}, stops its scope, and no row or node changes"
                <| async {
                    let! target, scope, at = seed ()
                    let damaged = if legacyId then at.Derived else at.Current
                    do! damagePayload scope damaged.FactId (withMember edit member' (text damaged))

                    let! rowsBefore = storedRows scope
                    let! nodesBefore = taintRows scope
                    let refusals = ResizeArray()

                    for dryRun in [ true; false; false ] do
                        match! FactStoreMigration.migrateIds target scope dryRun with
                        | Ok r -> failtestf "expected the scope refused, got %s" (FactIdMigration.render r)
                        | Error e -> refusals.Add e

                    let refusal = refusals[0]
                    Expect.allEqual refusals refusal "a dry run, a run and a second run answer alike"

                    Expect.stringStarts
                        refusal
                        (sprintf
                            "scope %s holds 1 row(s) that do not read as their own fact; nothing was migrated: %s (%s"
                            scope
                            damaged.FactId
                            cause)
                        "the refusal names the one fact and the cause"

                    let! rowsAfter = storedRows scope
                    let! nodesAfter = taintRows scope
                    Expect.equal rowsAfter rowsBefore "every row is as it was, its payload byte for byte"
                    Expect.equal nodesAfter nodesBefore "and every node"

                    // The damaged fact was the only thing in the way.
                    do!
                        run (sprintf "DELETE FROM %s WHERE scope = @scope AND fact_id = @id" TestTable) [
                            "scope", box scope
                            "id", box damaged.FactId
                        ]

                    let! report = FactStoreMigration.migrateIds target scope false
                    let moved = if legacyId then 2 else 3
                    Expect.equal (migrated report).Rekeyed moved "without it the rest of the scope moves"
                }

        testCaseAsync "one refusal names every row that stops the scope, each with its own cause"
        <| async {
            let! target, scope, at = seed ()
            let remove name (node: Nodes.JsonObject) = node.Remove name |> ignore

            let saved (f: Fact) =
                JsonSerializer.Serialize(f, FactStorageJson.options)

            do! damagePayload scope at.Restricted.FactId (withMember remove "Value" (saved at.Restricted))
            do! damagePayload scope at.Derived.FactId (withMember remove "Metric" (saved at.Derived))
            do! damagePayload scope at.Twice.FactId (saved at.Current)

            match! FactStoreMigration.migrateIds target scope false with
            | Ok r -> failtestf "expected the scope refused, got %s" (FactIdMigration.render r)
            | Error refusal ->
                Expect.stringContains refusal "holds 3 row(s)" "all three counted"

                for factId, cause in
                    [
                        at.Restricted.FactId, "the fact's value is missing or null"
                        at.Derived.FactId, "does not parse as a fact"
                        at.Twice.FactId, sprintf "holds fact %s, not the fact its row addresses" at.Current.FactId
                    ] do
                    Expect.stringContains refusal (sprintf "%s (%s" factId cause) $"{factId}, and why"
        }
    ]

/// The taint re-key's live list: one Pending case without
/// `TOOLUP_TEST_POSTGRES`, never Failed.
let taintRekeyTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" ->
        testList "Phase 1586 — the id migration re-keys the disclosure-taint index (live)" [
            ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
        ]
    | conn -> taintRekeyLive conn
// ─── Sign-in with a credential the host renews ───────────────────────
//
// Both stores opened with a credential the host obtains and renews, and no
// password anywhere: they read and write, keep working across a renewal,
// refuse by one fixed description when a renewal fails and never fall back to
// the credential held before it, and refuse a password beside the
// credential. The canary is a marker credential searched for in every log
// line, error, metric and audit record over each failure path. The live half
// signs in as a role of its own, made and dropped by each case, under
// `TOOLUP_TEST_POSTGRES`; unset, it is one Pending case, never Failed.

/// What a host's credential function answers next.
type private Answer =
    | Give of string
    | Fail of message: string

/// A host's credential function, counting the times it is asked.
type private HostCredential(first: Answer) =
    let mutable answer = first
    let mutable asked = 0

    member _.Answer
        with set (value: Answer) = answer <- value

    member _.Asked = asked

    member this.Renewed(renewal: TimeSpan, failure: TimeSpan) : PostgresRenewedCredential = {
        Obtain =
            fun _ ->
                asked <- asked + 1

                match answer with
                | Give secret -> System.Threading.Tasks.Task.FromResult secret
                | Fail message -> System.Threading.Tasks.Task.FromException<string>(InvalidOperationException message)
        RenewalInterval = renewal
        FailureInterval = failure
    }

    member this.SignIn(renewal: TimeSpan, failure: TimeSpan) =
        PostgresSignIn.RenewedCredential(this.Renewed(renewal, failure))

/// A credential renewed every 300 ms, retried 2 s after a failure.
let private quickly (host: HostCredential) =
    host.SignIn(TimeSpan.FromMilliseconds 300., TimeSpan.FromSeconds 2.)

/// Collects every log line written to the trace while it is listening.
type private TraceCapture() =
    inherit System.Diagnostics.TraceListener()
    let lines = ResizeArray<string>()

    override _.Write(message: string) =
        lock lines (fun () -> lines.Add message)

    override _.WriteLine(message: string) =
        lock lines (fun () -> lines.Add message)

    member _.Lines = lock lines (fun () -> List.ofSeq lines)

/// Collects every log line a composed service writes through `ILogger`.
type private LogCapture() =
    let lines = ResizeArray<string>()
    member _.Lines = lock lines (fun () -> List.ofSeq lines)

    interface Microsoft.Extensions.Logging.ILoggerProvider with
        member _.CreateLogger(category: string) =
            { new Microsoft.Extensions.Logging.ILogger with
                member _.BeginScope _ = null
                member _.IsEnabled _ = true

                member _.Log(level, _, state, ex, format) =
                    let line =
                        sprintf
                            "%s %O %s %s"
                            category
                            level
                            (format.Invoke(state, ex))
                            (if isNull ex then "" else string ex)

                    lock lines (fun () -> lines.Add line)
            }

        member _.Dispose() = ()

/// A measurement's tags as text.
type private Tags =
    static member Render(tags: ReadOnlySpan<System.Collections.Generic.KeyValuePair<string, obj>>) : string =
        let rendered = StringBuilder()

        for tag in tags do
            rendered.Append(tag.Key).Append('=').Append(string tag.Value).Append(';')
            |> ignore

        string rendered

/// Every text a failure path leaves where a reader could see it: the trace and
/// `ILogger` lines, every metric published (meter, instrument, description,
/// tags), and the errors, results and audit records a case adds. A case runs
/// inside `Watch` and then holds the marker absent from all of it.
type private Canary(marker: string) =
    let trace = new TraceCapture()
    let logs = new LogCapture()
    let seen = ResizeArray<string>()
    let listener = new System.Diagnostics.Metrics.MeterListener()

    do
        System.Diagnostics.Trace.Listeners.Add trace |> ignore

        listener.InstrumentPublished <-
            fun instrument l ->
                lock seen (fun () ->
                    seen.Add(
                        sprintf
                            "%s %s %s %s"
                            instrument.Meter.Name
                            instrument.Name
                            instrument.Description
                            (string instrument.Tags)
                    ))

                l.EnableMeasurementEvents instrument

        let measured (instrument: System.Diagnostics.Metrics.Instrument) (value: obj) (tags: string) =
            lock seen (fun () -> seen.Add(sprintf "%s %O %s" instrument.Name value tags))

        listener.SetMeasurementEventCallback<int64>(fun i v tags _ -> measured i (box v) (Tags.Render tags))
        listener.SetMeasurementEventCallback<int>(fun i v tags _ -> measured i (box v) (Tags.Render tags))
        listener.SetMeasurementEventCallback<double>(fun i v tags _ -> measured i (box v) (Tags.Render tags))
        listener.Start()

    member _.Marker = marker
    member _.Logs = logs

    /// Records a text a case could show a reader: an error, a result, an
    /// audit record.
    member _.Saw(text: string) = lock seen (fun () -> seen.Add text)

    /// Records an exception whole: its type, message, data, inner exceptions
    /// and stack, as a log of it would print it.
    member this.Raised(ex: exn) =
        this.Saw(string ex)

        for key in ex.Data.Keys do
            this.Saw(sprintf "%O=%O" key ex.Data[key])

    /// Every text it holds that names the marker, in any letter case.
    member _.Leaks() =
        listener.RecordObservableInstruments()

        [
            yield! trace.Lines
            yield! logs.Lines
            yield! lock seen (fun () -> List.ofSeq seen)
        ]
        |> List.filter (fun text -> not (isNull text) && text.Contains(marker, StringComparison.OrdinalIgnoreCase))

    interface IDisposable with
        member _.Dispose() =
            System.Diagnostics.Trace.Listeners.Remove trace
            listener.Dispose()

/// A marker credential: a value that appears in no text unless it leaked.
let private markerCredential () =
    "canary-" + Guid.NewGuid().ToString("N")

/// The error a store's result carries, whole.
let private errorText (result: Result<'T, FactStoreError>) =
    match result with
    | Ok _ -> None
    | Error e -> Some(sprintf "%A" e)

/// The audit records a scope holds, of both stores, rendered whole.
let private auditOf (events: IEventStore) (scope: string) = async {
    let! observed = events.ReadBySource(scope, FactEvents.SourceModule)
    let! modelled = events.ReadBySource(scope, ModelledFactEvents.SourceModule)
    return [ for e in observed @ modelled -> sprintf "%A" e ]
}

/// The composed PostgreSQL stores' boot preflights, run: each one's name and
/// verdict.
let private preflightOf (services: IServiceCollection) =
    services
    |> Seq.choose (fun d ->
        match d.ImplementationInstance with
        | :? ConfigValidation.IConfigValidator as v when v.Name.StartsWith "postgres-" -> Some v
        | _ -> None)
    |> Seq.map (fun v -> v.Name, v.Validate() |> Async.RunSynchronously)
    |> List.ofSeq

/// The composed PostgreSQL stores' readiness checks, run: each one's name and
/// result.
let private readinessOf (sp: IServiceProvider) = async {
    let results = ResizeArray()

    for check in sp.GetServices<HealthChecks.IHealthCheck>() do
        if check.Name.EndsWith "fact_store:postgres" then
            Expect.equal check.Kind HealthChecks.Readiness "it answers readiness, not liveness"
            let! result = check.Check()
            results.Add((check.Name, result))

    return List.ofSeq results
}

let private storesOf (sp: IServiceProvider) =
    sp.GetRequiredService<IFactStore>(), sp.GetRequiredService<IModelledFactStore>()

/// One read through each store: each `Error` text, and how many records each
/// read when both answered.
let private firstReads (facts: IFactStore) (modelled: IModelledFactStore) (scope: string) = async {
    let resolved = TestScope.resolved scope
    let! read = facts.Query(resolved, FactQuery.all)
    let! listed = modelled.Query(resolved, ModelledFactQuery.all)

    return
        [ errorText read; errorText listed ] |> List.choose id,
        (match read, listed with
         | Ok f, Ok m -> Some(f.Length, m.Length)
         | _ -> None)
}

/// A connection string with a password beside it, for the cases no database
/// is needed for: the refusal comes before anything is built.
let private withPassword (password: string) =
    sprintf "Host=localhost;Username=reader;Password=%s;Database=facts" password

let private signInOfflineTests =
    testList "PostgreSQL sign-in (no database)" [

        testCase "the deployment's setting selects the sign-in, in any letter case, unset the connection string"
        <| fun _ ->
            let host = HostCredential(Give "unused")
            let credential = host.Renewed(TimeSpan.FromMinutes 5., TimeSpan.FromSeconds 10.)

            for value in [ None; Some ""; Some "  "; Some "connection-string"; Some "Connection-String" ] do
                match PostgresSignIn.select value credential with
                | Ok PostgresSignIn.ConnectionString -> ()
                | other -> failtestf "%A selected %A" value other

            for value in [ "renewed-credential"; " RENEWED-credential " ] do
                match PostgresSignIn.select (Some value) credential with
                | Ok(PostgresSignIn.RenewedCredential c) ->
                    Expect.equal c.RenewalInterval credential.RenewalInterval value
                | other -> failtestf "%s selected %A" value other

            match PostgresSignIn.select (Some "token") credential with
            | Error why ->
                Expect.stringContains why ConfigKeys.Names.factStoreSignIn "the refusal names the setting"
                Expect.stringContains why PostgresSignIn.RenewedCredentialToken "and the tokens it takes"
            | other -> failtestf "an unknown token was selected: %A" other

            Expect.equal host.Asked 0 "selecting a sign-in asks the host for nothing"

        testCase "the setting is a registered key whose rule is the sign-in's tokens, the connection string its default"
        <| fun _ ->
            let key = ConfigKeys.key PostgresSignIn.Setting

            Expect.equal
                (ConfigKeys.ConfigKey.ruleTokens key)
                (Some [ PostgresSignIn.ConnectionStringToken; PostgresSignIn.RenewedCredentialToken ])
                "the host refuses to start on any other value"

            Expect.equal (ConfigKeys.ConfigKey.defaultText key) (Some PostgresSignIn.ConnectionStringToken) "default"
            Expect.isFalse key.IsSecret "the selection is not a secret"
            Expect.isTrue (ConfigKeys.isManifestBindable PostgresSignIn.Setting) "it is read through the seam"

        testCase "a password beside the credential is refused by name, for both stores, asking the host nothing"
        <| fun _ ->
            let marker = markerCredential ()
            let host = HostCredential(Give marker)
            use canary = new Canary(marker)

            let refusal (create: unit -> unit) =
                try
                    create ()
                    failtest "a password beside the credential was accepted"
                with
                | PostgresFactStoreException message
                | PostgresModelledFactStoreException message ->
                    canary.Saw message
                    message

            for connectionString in
                [
                    withPassword marker
                    sprintf "Host=localhost;Username=reader;Passfile=%s;Database=facts" marker
                ] do
                let observed =
                    refusal (fun () ->
                        PostgresFactStore.createWithSignIn
                            connectionString
                            (quickly host)
                            PostgresFactStoreOptions.defaults
                            (InMemoryEventStore.InMemoryEventStore())
                            None
                            (fun () -> DateTime.UtcNow)
                        |> ignore)

                let modelled =
                    refusal (fun () ->
                        PostgresModelledFactStore.createWithSignIn
                            connectionString
                            (quickly host)
                            PostgresModelledFactStoreOptions.defaults
                            (InMemoryEventStore.InMemoryEventStore())
                            (fun () -> DateTime.UtcNow)
                        |> ignore)

                for message in [ observed; modelled ] do
                    Expect.stringContains
                        message
                        "a password or a password file beside a renewed credential"
                        "refused by name"

                    Expect.stringContains message PostgresSignIn.Setting "naming the setting that would admit it"

            Expect.equal host.Asked 0 "nothing was built, so the host was asked for nothing"
            Expect.isEmpty (canary.Leaks()) "the password beside the credential appears nowhere"

        testCase "a renewal or failure interval that is not positive is refused by name"
        <| fun _ ->
            let host = HostCredential(Give "unused")

            for renewal, failure, named in
                [
                    TimeSpan.Zero, TimeSpan.FromSeconds 1., "RenewalInterval"
                    TimeSpan.FromSeconds 1., TimeSpan.FromSeconds -1., "FailureInterval"
                ] do
                let refused =
                    try
                        PostgresFactStore.createWithSignIn
                            "Host=localhost;Username=reader;Database=facts"
                            (host.SignIn(renewal, failure))
                            PostgresFactStoreOptions.defaults
                            (InMemoryEventStore.InMemoryEventStore())
                            None
                            (fun () -> DateTime.UtcNow)
                        |> ignore

                        None
                    with PostgresFactStoreException message ->
                        Some message

                match refused with
                | Some message -> Expect.stringContains message named "the interval is named"
                | None -> failtestf "%s was accepted" named
    ]

// ─── First use ───────────────────────────────────────────────────────
//
// Composing the stores opens no connection: a host with no database is built,
// and is refused by the boot preflight instead. The host these cases name is a
// socket directory that does not exist, which refuses a connection at once on
// every platform, where a closed port is retried for seconds on some.

[<Literal>]
let private Unreachable =
    "Host=/no-such-postgresql;Username=nobody;Database=none;Timeout=2"

let private bothUnreachable (signIn: PostgresSignIn) =
    PostgresFactStoreCompose.withPostgresFactStoreSignIn Unreachable signIn PostgresFactStoreOptions.defaults
    >> PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn
        Unreachable
        signIn
        PostgresModelledFactStoreOptions.defaults

/// The host `ServerApp.run` would build over both unreachable stores, built
/// and never started.
let private hostOverUnreachable (skipPreflight: bool) : IServerHost =
    let app =
        {
            ServerApp.empty with
                Config = {
                    ServerConfig.defaults with
                        SkipPreflight = skipPreflight
                        Stores = {
                            ServerConfig.defaults.Stores with
                                FactStore = FeatureMode.Enabled
                        }
                }
        }
        |> bothUnreachable PostgresSignIn.ConnectionString

    use dir = TempDir.create "facts-first-use"
    let saved = Environment.CurrentDirectory

    try
        Environment.CurrentDirectory <- dir.Path

        Server.compose {
            Server.CompositionPlan.ofConfig app.Config with
                BlobStorage = Some(InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage)
                Extensions = {
                    ComposeExtensions.empty with
                        ServiceConfig = ServerApp.serviceConfig app
                }
        }
    finally
        Environment.CurrentDirectory <- saved

let private firstUseOfflineTests =
    testList "the PostgreSQL fact stores connect at first use (no database)" [

        testCaseAsync "a host over an unreachable database is built, and both its stores with it"
        <| async {
            let host = hostOverUnreachable true
            let facts, modelled = storesOf host.Host.Services
            Expect.isTrue (facts :? PostgresFactStore) "the composed fact store is the PostgreSQL store"
            Expect.isTrue (modelled :? PostgresModelledFactStore) "and so is the modelled one"
            do! host.App.Value.DisposeAsync().AsTask() |> Async.AwaitTask
        }

        testCase "the same host is refused by its boot preflight, naming both stores"
        <| fun _ ->
            let refusal =
                Expect.throwsC (fun () -> hostOverUnreachable false |> ignore) (function
                    | :? ConfigValidatorAggregator.ConfigPreflightFailedException as ex -> ex.Message
                    | other -> failtestf "expected the preflight's refusal, got %O" other)

            for named in [ "postgres-fact-store (toolup_facts)"; "[PostgresFactStore]" ] do
                Expect.stringContains refusal named "the fact store, by name"

            for named in
                [
                    "postgres-modelled-fact-store (toolup_modelled_facts)"
                    "[PostgresModelledFactStore]"
                ] do
                Expect.stringContains refusal named "the modelled store, by name"

        testCaseAsync "composing and building the stores asks the host for no credential"
        <| async {
            let host = HostCredential(Give "unused")
            let _, sp = composed 1 (bothUnreachable (quickly host))
            use _ = sp
            storesOf sp |> ignore
            Expect.equal host.Asked 0 "nothing has signed in"
        }

        testCaseAsync "the first read and write of an unreachable store fail typed, naming the store, every time"
        <| async {
            let _, sp = composed 1 (bothUnreachable PostgresSignIn.ConnectionString)
            use _ = sp
            let facts, modelled = storesOf sp
            let scope = TestScope.resolved (newScope ())

            let named (store: string) (what: string) (result: Result<'T, FactStoreError>) =
                match result with
                | Error(FactStoreError.StorageFault(_, reason)) -> Expect.stringContains reason store what
                | other -> failtestf "%s: expected a typed storage fault, got %A" what other

            for _ in 1..2 do
                let! read = facts.Query(scope, FactQuery.all)
                named "[PostgresFactStore]" "a read" read
                let! written = facts.Assert(scope, draftFor "s1" "revenue" "h1" 10m)
                named "[PostgresFactStore]" "a write" written

                let! batch = facts.AssertBatch(scope, [ draftFor "s1" "revenue" "h1" 10m ])
                named "[PostgresFactStore]" "a batch" batch
                let! listed = modelled.Query(scope, ModelledFactQuery.all)
                named "[PostgresModelledFactStore]" "a modelled read" listed

                let! published =
                    modelled.Publish(
                        scope,
                        [
                            IModelledFactStoreContract.Fixtures.modelled
                                "s1"
                                "revenue"
                                1
                                10m
                                IModelledFactStoreContract.Fixtures.shopModel
                        ]
                    )

                named "[PostgresModelledFactStore]" "a modelled write" published
        }

        testCaseAsync "facts-migrate stops over an unreachable table before it reads or writes the blob store"
        <| async {
            use target =
                PostgresFactStore.create
                    Unreachable
                    PostgresFactStoreOptions.defaults
                    (InMemoryEventStore.InMemoryEventStore())
                    None
                    (fun () -> DateTime.UtcNow)

            // Over no storage at all: touching it is another error than the
            // one expected.
            let untouched =
                BlobFactStore(
                    Unchecked.defaultof<IBlobStorage>,
                    InMemoryEventStore.InMemoryEventStore(),
                    None,
                    (fun () -> DateTime.UtcNow)
                )

            for mode in
                [
                    FactsMigrateMode.Ids false
                    FactsMigrateMode.Migrate
                    FactsMigrateMode.DryRun
                ] do
                let request = {
                    Mode = mode
                    Scopes = FactsMigrateScopes.All
                    Options = FactStoreMigrationOptions.defaults
                }

                let! outcome =
                    FactsMigrateTask.run untouched (Some target) (InMemoryEventStore.InMemoryEventStore()) request [
                        newScope ()
                    ]
                    |> Async.Catch

                match outcome with
                | Choice2Of2 ex ->
                    Expect.stringContains ex.Message "[PostgresFactStore] Cannot reach" (sprintf "%A" mode)
                | Choice1Of2 answered -> failtestf "%A ran: %A" mode answered
        }

        testCaseAsync "readiness reports an unreachable store, by name"
        <| async {
            let _, sp = composed 1 (bothUnreachable PostgresSignIn.ConnectionString)
            use _ = sp
            let! readiness = readinessOf sp

            Expect.equal
                (readiness |> List.map fst |> List.sort)
                [ "fact_store:postgres"; "modelled_fact_store:postgres" ]
                "one check for each store"

            for name, result in readiness do
                match result with
                | HealthChecks.Unhealthy why -> Expect.stringContains why "Cannot reach" name
                | other -> failtestf "%s: expected Unhealthy, got %A" name other
        }

        testCaseAsync "a store composed and then replaced is neither preflighted nor waited for"
        <| async {
            let replacement = (blobIndexed None (fun () -> DateTime.UtcNow)).Target

            let modelled =
                BlobModelledFactStore(
                    InMemoryBlobStorage.InMemoryBlobStorage(),
                    InMemoryEventStore.InMemoryEventStore(),
                    (fun () -> DateTime.UtcNow)
                )
                :> IModelledFactStore

            let byFactory =
                FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> replacement))
                }

            let byInstance =
                ServerApp.addContribution (
                    Contribution.service (ComponentId.forCompanionSlot "test.store") (fun services ->
                        services.AddSingleton<IFactStore>(replacement))
                )

            let modelledReplaced =
                ServerApp.addContribution (
                    Contribution.service (ComponentId.forCompanionSlot "test.modelled") (fun services ->
                        services.AddSingleton<IModelledFactStore>(modelled))
                )

            for replaced in [ byFactory; byInstance ] do
                let services, sp =
                    composed 1 (bothUnreachable PostgresSignIn.ConnectionString >> replaced >> modelledReplaced)

                use _ = sp
                let verdicts = preflightOf services
                Expect.hasLength verdicts 2 "both preflights ran"

                for name, verdict in verdicts do
                    Expect.equal verdict ConfigValidation.ValidationResult.Ok name

                let! readiness = readinessOf sp
                Expect.hasLength readiness 2 "both readiness checks ran"

                for name, result in readiness do
                    Expect.equal result HealthChecks.Healthy name
        }

        testCase "a decorated store is still preflighted"
        <| fun _ ->
            let services, sp =
                composed
                    1
                    (bothUnreachable PostgresSignIn.ConnectionString
                     >> ServerApp.addContribution (
                         Contribution.service (ComponentId.forCompanionSlot "test.decorator") (fun services ->
                             match ServiceComposition.captureDescriptor<IFactStore> services with
                             | None -> services
                             | Some inner ->
                                 services.AddSingleton<IFactStore>(
                                     Func<IServiceProvider, IFactStore>(fun sp -> inner.Resolve sp)
                                 ))
                     ))

            use _ = sp

            Expect.equal
                (preflightOf services
                 |> List.map (snd >> ConfigValidation.ValidationResult.status))
                [ "Error"; "Error" ]
                "each asks its database, which nothing answers for"

        testCaseAsync "composed twice, each store keeps one preflight and one readiness check, the last one's"
        <| async {
            let again =
                PostgresFactStoreCompose.withPostgresFactStore Unreachable {
                    PostgresFactStoreOptions.defaults with
                        Table = "facts_again"
                }
                >> PostgresModelledFactStoreCompose.withPostgresModelledFactStore Unreachable {
                    PostgresModelledFactStoreOptions.defaults with
                        Table = "mfacts_again"
                }

            let services, sp =
                composed 1 (bothUnreachable PostgresSignIn.ConnectionString >> again)

            use _ = sp

            Expect.equal
                (preflightOf services |> List.map fst |> List.sort)
                [
                    "postgres-fact-store (facts_again)"
                    "postgres-modelled-fact-store (mfacts_again)"
                ]
                "one preflight each"

            let! readiness = readinessOf sp
            Expect.hasLength readiness 2 "one readiness check each"
        }
    ]

let private signInLive (conn: string) =
    let admin = NpgsqlDataSource.Create conn

    let execute (sql: string) = async {
        use cmd = admin.CreateCommand sql
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return ()
    }

    let shortId () =
        Guid.NewGuid().ToString("N").Substring(0, 10)

    /// A login role of the case's own with `password`, allowed to make its
    /// tables, and a connection string that signs in as it with no password.
    /// Pooling is off, so every connection opens with the credential held at
    /// that moment. The role and what it made are dropped afterwards.
    let asRole (password: string) (body: string -> (string -> Async<unit>) -> Async<unit>) = async {
        let role = "fact_signin_" + shortId ()
        do! execute (sprintf "CREATE ROLE %s LOGIN PASSWORD '%s'" role password)
        do! execute (sprintf "GRANT USAGE, CREATE ON SCHEMA public TO %s" role)

        let roleConnection =
            let b = NpgsqlConnectionStringBuilder conn
            b.Username <- role
            b.Password <- null
            b.Passfile <- null
            b.Pooling <- false
            b.ConnectionString

        let setPassword (next: string) =
            execute (sprintf "ALTER ROLE %s PASSWORD '%s'" role next)

        try
            do! body roleConnection setPassword
        finally
            execute (sprintf "DROP OWNED BY %s" role) |> Async.RunSynchronously
            execute (sprintf "DROP ROLE IF EXISTS %s" role) |> Async.RunSynchronously
    }

    let observedOptions () = {
        PostgresFactStoreOptions.defaults with
            Table = "toolup_facts_signin_" + shortId ()
    }

    let modelledOptions () = {
        PostgresModelledFactStoreOptions.defaults with
            Table = "toolup_mfacts_signin_" + shortId ()
    }

    let observed (connection: string) (signIn: PostgresSignIn) (events: IEventStore) =
        PostgresFactStore.createWithSignIn connection signIn (observedOptions ()) events None (fun () ->
            DateTime.UtcNow)

    let modelledStore (connection: string) (signIn: PostgresSignIn) (events: IEventStore) =
        PostgresModelledFactStore.createWithSignIn connection signIn (modelledOptions ()) events (fun () ->
            DateTime.UtcNow)

    /// One write and one read through each store, each `Error` text recorded.
    let writeAndRead (facts: IFactStore) (modelled: IModelledFactStore) (scope: string) (n: int) = async {
        let resolved = TestScope.resolved scope
        let! asserted = facts.Assert(resolved, draftFor (sprintf "s%d" n) "revenue" (sprintf "h%d" n) 10m)
        let! read = facts.Query(resolved, FactQuery.all)

        let! published =
            modelled.Publish(
                resolved,
                [
                    IModelledFactStoreContract.Fixtures.modelled
                        (sprintf "s%d" n)
                        "revenue"
                        n
                        10m
                        IModelledFactStoreContract.Fixtures.shopModel
                ]
            )

        let! listed = modelled.Query(resolved, ModelledFactQuery.all)

        return
            [ errorText asserted; errorText read; errorText published; errorText listed ]
            |> List.choose id,
            (match read, listed with
             | Ok f, Ok m -> Some(f.Length, m.Length)
             | _ -> None)
    }

    let fresh () =
        InMemoryEventStore.InMemoryEventStore() :> IEventStore

    testSequenced
    <| testList "PostgreSQL sign-in (live)" [

        testCaseAsync "both stores signed in with a renewed credential and no password read and write"
        <| async {
            let secret = markerCredential ()

            do!
                asRole secret (fun connection _ -> async {
                    let host = HostCredential(Give secret)
                    let events = fresh ()
                    use facts = observed connection (quickly host) events
                    use modelled = modelledStore connection (quickly host) events
                    let scope = newScope ()
                    let! errors, counts = writeAndRead facts modelled scope 1
                    Expect.isEmpty errors "every write and read answered"
                    Expect.equal counts (Some(1, 1)) "each store reads what it wrote"
                    Expect.isGreaterThanOrEqual host.Asked 2 "each store asked the host for its credential"
                })
        }

        testCaseAsync "both stores keep working across a renewal, signing in with the renewed credential"
        <| async {
            let first = markerCredential ()

            do!
                asRole first (fun connection setPassword -> async {
                    let host = HostCredential(Give first)
                    let events = fresh ()
                    use facts = observed connection (quickly host) events
                    use modelled = modelledStore connection (quickly host) events
                    let scope = newScope ()
                    let! errors, _ = writeAndRead facts modelled scope 1
                    Expect.isEmpty errors "before the renewal"

                    // The database now admits only the second credential, so
                    // a store that signed in with the first would be refused.
                    let second = markerCredential ()
                    do! setPassword second
                    host.Answer <- Give second
                    let asked = host.Asked
                    do! Async.Sleep 500
                    let! errors, counts = writeAndRead facts modelled scope 2
                    Expect.isEmpty errors "after the renewal, every write and read answered"
                    Expect.equal counts (Some(2, 2)) "and each store reads both writes"
                    Expect.isGreaterThan host.Asked asked "the credential was renewed"
                })
        }

        testCaseAsync
            "a failed renewal refuses by the fixed description and falls back to nothing, until a renewal succeeds"
        <| async {
            let secret = markerCredential ()

            do!
                asRole secret (fun connection _ -> async {
                    let host = HostCredential(Give secret)
                    let events = fresh ()
                    use facts = observed connection (quickly host) events
                    use modelled = modelledStore connection (quickly host) events
                    let scope = newScope ()
                    let! errors, _ = writeAndRead facts modelled scope 1
                    Expect.isEmpty errors "before the renewal fails"

                    // The database still admits the credential held before:
                    // only a store that fell back to it could answer now.
                    host.Answer <- Fail "the identity service is down"
                    do! Async.Sleep 500
                    let asked = host.Asked
                    let! errors, counts = writeAndRead facts modelled scope 2
                    Expect.hasLength errors 4 "every write and read is refused"
                    Expect.isNone counts "nothing was read"

                    for e in errors do
                        Expect.stringContains e PostgresSignIn.CredentialUnavailable "by the fixed description"
                        Expect.isFalse (e.Contains "identity service") "never by what the host's function raised"

                    Expect.isLessThanOrEqual
                        (host.Asked - asked)
                        2
                        "inside the failure interval the host is asked once per store, not once per connection"

                    host.Answer <- Give secret
                    do! Async.Sleep 2200
                    let! errors, counts = writeAndRead facts modelled scope 3
                    Expect.isEmpty errors "after the failure interval a renewal succeeds and the stores answer"
                    Expect.equal counts (Some(2, 2)) "the refused writes wrote nothing"
                })
        }

        testCaseAsync "the compose steps build both stores signed in with a renewed credential"
        <| async {
            let secret = markerCredential ()

            do!
                asRole secret (fun connection _ -> async {
                    let host = HostCredential(Give secret)
                    let signIn = quickly host

                    let _, sp =
                        composed
                            1
                            (PostgresFactStoreCompose.withPostgresFactStoreSignIn
                                connection
                                signIn
                                (observedOptions ())
                             >> PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn
                                 connection
                                 signIn
                                 (modelledOptions ()))

                    use _ = sp
                    let facts = sp.GetRequiredService<IFactStore>()
                    let modelled = sp.GetRequiredService<IModelledFactStore>()
                    Expect.isTrue (facts :? PostgresFactStore) "the composed fact store is the PostgreSQL store"
                    let! errors, counts = writeAndRead facts modelled (newScope ()) 1
                    Expect.isEmpty errors "it reads and writes"
                    Expect.equal counts (Some(1, 1)) "both stores"
                })
        }

        testCaseAsync "the marker credential appears in no log, error, metric or audit record on any failure path"
        <| async {
            let marker = markerCredential ()

            do!
                asRole marker (fun connection _ -> async {
                    use canary = new Canary(marker)

                    // Stores whose first use fails: each error, whole.
                    let firstUse (signIn: PostgresSignIn) = async {
                        use facts = observed connection signIn (fresh ())
                        use modelled = modelledStore connection signIn (fresh ())
                        let! errors, _ = writeAndRead facts modelled (newScope ()) 1
                        Expect.hasLength errors 4 "every write and read is refused"
                        errors |> List.iter canary.Saw
                    }

                    // 1. The host's function fails at the first sign-in, its
                    //    error naming the credential.
                    do! firstUse (quickly (HostCredential(Fail(sprintf "no token: %s" marker))))

                    // 2. The host's function answers blank.
                    do! firstUse (quickly (HostCredential(Give " ")))

                    // 3. The credential is wrong: the database refuses it.
                    do! firstUse (quickly (HostCredential(Give(marker + "-wrong"))))

                    // 4. The compose step's store fails its preflight, its
                    //    readiness check and its first use.
                    let services, sp =
                        composed
                            1
                            (ServerApp.addContribution (
                                Contribution.service (ComponentId.forCompanionSlot "test.logging") (fun services ->
                                    services.AddLogging(fun b ->
                                        Microsoft.Extensions.Logging.LoggingBuilderExtensions.AddProvider(
                                            b,
                                            canary.Logs
                                        )
                                        |> ignore))
                             )
                             >> PostgresFactStoreCompose.withPostgresFactStoreSignIn
                                 connection
                                 (quickly (HostCredential(Fail marker)))
                                 (observedOptions ()))

                    do! async {
                        use _ = sp

                        for name, verdict in preflightOf services do
                            match verdict with
                            | ConfigValidation.ValidationResult.Error why ->
                                canary.Saw(sprintf "%s: %s" name why)
                                Expect.stringContains why PostgresSignIn.CredentialUnavailable "the fixed description"
                            | other -> failtestf "%s passed its preflight: %A" name other

                        let! readiness = readinessOf sp
                        Expect.isNonEmpty readiness "the store has a readiness check"

                        for name, result in readiness do
                            match result with
                            | HealthChecks.Unhealthy why -> canary.Saw(sprintf "%s: %s" name why)
                            | other -> failtestf "%s is ready: %A" name other

                        let! read =
                            sp.GetRequiredService<IFactStore>().Query(TestScope.resolved (newScope ()), FactQuery.all)

                        match errorText read with
                        | Some error -> canary.Saw error
                        | None -> failtest "the composed store answered"
                    }

                    // 5. A renewal fails after the stores answered, its error
                    //    naming the credential, and every write and read after it.
                    let host = HostCredential(Give marker)
                    let events = fresh ()
                    use facts = observed connection (quickly host) events
                    use modelled = modelledStore connection (quickly host) events
                    let scope = newScope ()
                    let! errors, _ = writeAndRead facts modelled scope 1
                    Expect.isEmpty errors "the stores answered before the renewal failed"
                    host.Answer <- Fail(sprintf "renewal refused for %s" marker)
                    do! Async.Sleep 500
                    let! errors, _ = writeAndRead facts modelled scope 2
                    Expect.hasLength errors 4 "every write and read after it is refused"
                    errors |> List.iter canary.Saw
                    let! audit = auditOf events scope
                    Expect.isNonEmpty audit "the writes before it left audit records"
                    audit |> List.iter canary.Saw

                    Expect.isEmpty (canary.Leaks()) "the marker credential appears nowhere"
                })
        }

        testCaseAsync "the role the cases sign in as is dropped"
        <| async {
            use cmd =
                admin.CreateCommand "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'fact_signin_%'"

            let! remaining = cmd.ExecuteScalarAsync() |> Async.AwaitTask
            Expect.equal (Convert.ToInt64 remaining) 0L "no role is left behind"
        }
    ]

/// The sign-in's lists: the offline half always, the live half under
/// `TOOLUP_TEST_POSTGRES` (one Pending case without it, never Failed).
let signInTests =
    testList "PostgreSQL sign-in with a credential the host renews" [
        signInOfflineTests
        firstUseOfflineTests
        match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
        | null
        | "" ->
            testList "PostgreSQL sign-in (live)" [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
        | conn -> signInLive conn
    ]

// ─── The deployment's schema mode ────────────────────────────────────
//
// A deployment sets `TOOLUP_FACT_STORE_SCHEMA` and both stores' compose
// steps run in the mode it names. Under `verify-only` neither store issues a
// statement that changes the schema, on any path: every statement the driver
// traces for the case's role is recorded at start, at first use, on each read
// and each write, over the observed table, its taint table and the modelled
// table, and none may be one. The live half signs in as a role of its own, in
// a schema of its own that the role may use and not change, under each
// sign-in; both are made and dropped by each case. Unset, `TOOLUP_TEST_POSTGRES`
// leaves one Pending case, never Failed.

/// The setting a deployment selects the stores' schema mode with.
[<Literal>]
let private SchemaSetting = "TOOLUP_FACT_STORE_SCHEMA"

/// `body` with the variable `name` set to `value`, `None` unsetting it, and
/// the variable restored after.
let private underSetting (name: string) (value: string option) (body: unit -> Async<'T>) : Async<'T> = async {
    let prior = Environment.GetEnvironmentVariable name
    Environment.SetEnvironmentVariable(name, Option.toObj value)

    try
        return! body ()
    finally
        Environment.SetEnvironmentVariable(name, prior)
}

/// Whether `statement` changes the schema: its own leading keyword, or that
/// of any statement batched in its text, comments set aside.
let private changesSchema (statement: string) =
    let plain =
        Text.RegularExpressions.Regex.Replace(
            statement,
            @"--[^\n]*|/\*.*?\*/",
            " ",
            Text.RegularExpressions.RegexOptions.Singleline
        )

    Text.RegularExpressions.Regex.IsMatch(
        plain,
        @"(?:^|;)\s*(?:CREATE|ALTER|DROP|COMMENT|GRANT|REVOKE|TRUNCATE|REINDEX|CLUSTER|SECURITY\s+LABEL|REFRESH|IMPORT)\b",
        Text.RegularExpressions.RegexOptions.IgnoreCase
    )

/// Every statement the driver traces on a connection signed in as `role`, in
/// the order each ends, whether it succeeds or fails.
type private StatementLog(role: string) =
    let statements = ResizeArray<string>()

    // The connection's own tags name the role it signed in as; the
    // statement's text is not read for it.
    let signedInAsRole (activity: Diagnostics.Activity) =
        activity.TagObjects
        |> Seq.exists (fun tag ->
            tag.Key <> "db.query.text"
            && tag.Key <> "db.statement"
            && (match tag.Value with
                | :? string as value -> value.Contains(role, StringComparison.OrdinalIgnoreCase)
                | _ -> false))

    let listener =
        npgsqlListener (fun activity ->
            if signedInAsRole activity then
                lock statements (fun () -> statements.Add(tracedText activity)))

    /// How many statements are recorded so far: a mark for `Since`.
    member _.Count = lock statements (fun () -> statements.Count)

    /// The statements recorded after `mark`.
    member _.Since(mark: int) =
        lock statements (fun () -> statements |> Seq.skip mark |> List.ofSeq)

    interface IDisposable with
        member _.Dispose() = listener.Dispose()

/// How a case's stores sign in.
type private SchemaSignIn =
    | ByConnectionString
    | ByRenewedCredential

/// A case's own role and schema: the role may use the schema and, unless
/// granted, not change it.
type private SchemaFixture = {
    Role: string
    Schema: string
    Password: string
    /// Signs in as the role into its schema, with its password.
    WithPassword: string
    /// Signs in as the role into its schema, with no password.
    NoPassword: string
    /// Signs in as the administrator into the role's schema.
    Admin: string
}

let private schemaModeLive (conn: string) =
    let admin = NpgsqlDataSource.Create conn

    let execute (sql: string) = async {
        use cmd = admin.CreateCommand sql
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return ()
    }

    let scalar (sql: string) = async {
        use cmd = admin.CreateCommand sql
        return! cmd.ExecuteScalarAsync() |> Async.AwaitTask
    }

    let shortId () =
        Guid.NewGuid().ToString("N").Substring(0, 10)

    /// A role of the case's own, LOGIN with a password, and a schema of its
    /// own the role may use and read and write the tables of, and not change
    /// unless `mayChange`. The schema and the role are dropped afterwards.
    let asRole (mayChange: bool) (body: SchemaFixture -> Async<unit>) = async {
        let id = shortId ()
        let role = "fact_schema_" + id
        let schema = "fact_tables_" + id
        let password = "pw-" + Guid.NewGuid().ToString("N")
        do! execute (sprintf "CREATE ROLE %s LOGIN PASSWORD '%s'" role password)
        do! execute (sprintf "CREATE SCHEMA %s" schema)
        do! execute (sprintf "GRANT USAGE ON SCHEMA %s TO %s" schema role)

        do!
            execute (
                sprintf
                    "ALTER DEFAULT PRIVILEGES IN SCHEMA %s GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %s"
                    schema
                    role
            )

        if mayChange then
            do! execute (sprintf "GRANT CREATE ON SCHEMA %s TO %s" schema role)

        let connection (user: string option) (secret: string option) =
            let b = NpgsqlConnectionStringBuilder conn

            match user with
            | Some u -> b.Username <- u
            | None -> ()

            match secret with
            | Some s -> b.Password <- s
            | None ->
                if user.IsSome then
                    b.Password <- null

            b.Passfile <- null
            b.SearchPath <- schema
            b.Pooling <- false
            b.ConnectionString

        try
            do!
                body {
                    Role = role
                    Schema = schema
                    Password = password
                    WithPassword = connection (Some role) (Some password)
                    NoPassword = connection (Some role) None
                    Admin = connection None None
                }
        finally
            execute (sprintf "DROP SCHEMA IF EXISTS %s CASCADE" schema)
            |> Async.RunSynchronously

            execute (sprintf "DROP OWNED BY %s" role) |> Async.RunSynchronously
            execute (sprintf "DROP ROLE IF EXISTS %s" role) |> Async.RunSynchronously
    }

    /// Provisions both stores' tables in the fixture's schema as the
    /// administrator, from the statements the package ships: what a
    /// deployment's migration tool runs for `verify-only`.
    let provision (fixture: SchemaFixture) (observed: string) (modelled: string) = async {
        use ds = NpgsqlDataSource.Create fixture.Admin

        for statement in
            Sql.migration observed
            @ Sql.rowColumns observed
            @ [ Sql.citationIndex observed ]
            @ Sql.taintAncestry observed
            @ ModelledFactSql.migration modelled do
            use cmd = ds.CreateCommand statement
            cmd.CommandTimeout <- 0
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
    }

    let signedIn (fixture: SchemaFixture) (signIn: SchemaSignIn) =
        match signIn with
        | ByConnectionString -> fixture.WithPassword, PostgresSignIn.ConnectionString
        | ByRenewedCredential -> fixture.NoPassword, quickly (HostCredential(Give fixture.Password))

    /// Both stores composed with their default options, which name
    /// `AutoMigrate`: the deployment's setting is all that changes the mode.
    let composeBoth (fixture: SchemaFixture) (signIn: SchemaSignIn) (observed: string) (modelled: string) =
        let connection, signIn = signedIn fixture signIn

        composed
            1
            (PostgresFactStoreCompose.withPostgresFactStoreSignIn connection signIn {
                PostgresFactStoreOptions.defaults with
                    Table = observed
             }
             >> PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn connection signIn {
                 PostgresModelledFactStoreOptions.defaults with
                     Table = modelled
             })

    let exists (fixture: SchemaFixture) (table: string) = async {
        let! found = scalar (sprintf "SELECT to_regclass('%s.%s')::text" fixture.Schema table)
        return not (isNull found || found = box DBNull.Value)
    }

    let tables () =
        let id = shortId ()
        "facts_" + id, "mfacts_" + id

    /// The statements of `log` after `mark` that change the schema.
    let schemaChanges (log: StatementLog) (mark: int) =
        log.Since mark |> List.filter changesSchema

    /// Builds both stores under `verify-only`, then uses, reads and writes
    /// each, recording every statement of each step: building them issues
    /// none, none may change the schema, and every step after it must have
    /// been recorded.
    let verifyOnlyRecorded (signIn: SchemaSignIn) =
        testCaseAsync (
            sprintf
                "verify-only, signed in by %s: both stores start, read and write, and issue no statement that changes the schema"
                (match signIn with
                 | ByConnectionString -> "the connection string"
                 | ByRenewedCredential -> "a renewed credential")
        )
        <| async {
            do!
                asRole false (fun fixture -> async {
                    let observed, modelled = tables ()
                    do! provision fixture observed modelled

                    let! rights =
                        scalar (
                            sprintf "SELECT has_schema_privilege('%s', '%s', 'CREATE')" fixture.Role fixture.Schema
                        )

                    Expect.isFalse (unbox<bool> rights) "the role holds no right to change its schema"

                    use log = new StatementLog(fixture.Role)

                    do!
                        underSetting SchemaSetting (Some "verify-only") (fun () -> async {
                            let steps = ResizeArray<string * string list>()

                            let step (name: string) (work: unit -> Async<'T>) = async {
                                let mark = log.Count
                                let! result = work ()
                                steps.Add((name, log.Since mark))
                                return result
                            }

                            let _, sp = composeBoth fixture signIn observed modelled
                            use _ = sp

                            let! facts, modelledStore =
                                step "building the stores" (fun () -> async {
                                    return
                                        sp.GetRequiredService<IFactStore>(),
                                        sp.GetRequiredService<IModelledFactStore>()
                                })

                            Expect.isTrue
                                (facts :? PostgresFactStore)
                                "the composed fact store is the PostgreSQL store"

                            let scope = TestScope.resolved (newScope ())

                            let! asserted =
                                step "first use: a write" (fun () ->
                                    facts.Assert(scope, draftFor "s1" "revenue" "h1" 10m))

                            let fact = Expect.wantOk asserted "the first write is stored"

                            let! read = step "a read" (fun () -> facts.Query(scope, FactQuery.all))
                            Expect.hasLength (Expect.wantOk read "the read answers") 1 "the read returns the write"

                            let! byId = step "a read by id" (fun () -> facts.Get(scope, fact.FactId))
                            Expect.isSome (Expect.wantOk byId "the read by id answers") "it finds the fact"

                            let! taint =
                                step "the taint index read" (fun () ->
                                    (facts :?> IDisclosureTaintIndexSource).ReadTaintIndex scope)

                            Expect.isTrue (taint.Nodes.ContainsKey fact.FactId) "it holds the fact's node"

                            let! ancestry =
                                step "the taint ancestry read" (fun () ->
                                    (facts :?> IDisclosureTaintAncestrySource)
                                        .ReadTaintAncestry(scope, [ fact.FactId ], []))

                            Expect.equal ancestry (Some taint) "the provisioned indexes answer it"

                            let! second =
                                step "a second write" (fun () ->
                                    facts.Assert(scope, draftFor "s2" "revenue" "h2" 20m))

                            Expect.isOk second "the second write is stored"

                            let record =
                                IModelledFactStoreContract.Fixtures.modelled
                                    "s1"
                                    "revenue"
                                    1
                                    10m
                                    IModelledFactStoreContract.Fixtures.shopModel

                            let! published =
                                step "a modelled write" (fun () -> modelledStore.Publish(scope, [ record ]))

                            Expect.isOk published "the modelled write is stored"

                            let! listed =
                                step "a modelled read" (fun () -> modelledStore.Query(scope, ModelledFactQuery.all))

                            Expect.hasLength
                                (Expect.wantOk listed "the modelled read answers")
                                1
                                "it returns the write"

                            let! modelledById =
                                step "a modelled read by id" (fun () ->
                                    modelledStore.Get(scope, record.ModelledFactId))

                            Expect.isSome
                                (Expect.wantOk modelledById "the modelled read by id answers")
                                "it finds the record"

                            Expect.isEmpty (snd steps[0]) "building the stores issues no statement"

                            for name, statements in Seq.skip 1 steps do
                                Expect.isNonEmpty
                                    statements
                                    (sprintf "%s: the driver's statements were recorded" name)

                            let all = steps |> Seq.collect snd |> List.ofSeq

                            for table in [ observed; observed + "_taint"; modelled ] do
                                Expect.isTrue
                                    (all
                                     |> List.exists (fun s ->
                                         Text.RegularExpressions.Regex.IsMatch(s, $@"\b{table}\b")))
                                    (sprintf "the recorded statements reach %s" table)

                            let changes = [
                                for name, statements in steps do
                                    for s in statements do
                                        if changesSchema s then
                                            sprintf "%s: %s" name s
                            ]

                            Expect.isEmpty changes (sprintf "no statement changes the schema: %A" changes)
                        })
                })
        }

    testSequenced
    <| testList "the deployment's schema mode (live)" [

        verifyOnlyRecorded ByConnectionString
        verifyOnlyRecorded ByRenewedCredential

        testCaseAsync
            "verify-only refuses each store's missing table at start and at first use, by name, and changes nothing"
        <| async {
            do!
                asRole false (fun fixture -> async {
                    use log = new StatementLog(fixture.Role)
                    let mark = log.Count

                    do!
                        underSetting SchemaSetting (Some "verify-only") (fun () -> async {
                            for signIn in [ ByConnectionString; ByRenewedCredential ] do
                                let observed, modelled = tables ()
                                let services, sp = composeBoth fixture signIn observed modelled
                                use _ = sp

                                let refusals =
                                    preflightOf services
                                    |> List.map (fun (name, verdict) ->
                                        match verdict with
                                        | ConfigValidation.ValidationResult.Error why -> why
                                        | other -> failtestf "%s passed over a missing table: %A" name other)

                                Expect.hasLength refusals 2 "each store's preflight ran"

                                let! readiness = readinessOf sp

                                for name, result in readiness do
                                    Expect.equal
                                        (HealthChecks.HealthResult.status result)
                                        "Unhealthy"
                                        (sprintf "%s is not ready" name)

                                let! errors, _ =
                                    storesOf sp |> fun (facts, modelled) -> firstReads facts modelled (newScope ())

                                Expect.hasLength errors 2 "each store refuses its first use"

                                for said in
                                    [
                                        refusals
                                        errors
                                        readiness |> List.map (snd >> HealthChecks.HealthResult.message)
                                    ] do
                                    for table in [ observed; modelled ] do
                                        Expect.exists
                                            said
                                            (fun text -> text.Contains $"'{table}'")
                                            (sprintf "%s, by name" table)

                                let! made = exists fixture observed
                                Expect.isFalse made "no table was made"
                        })

                    let changes = schemaChanges log mark
                    Expect.isEmpty changes (sprintf "no statement changes the schema: %A" changes)
                })
        }

        // One role's life under auto-migrate, over both sign-ins: the start
        // changes nothing, a first use it may not make is refused and said by
        // readiness, and the first calls after the grant make it once.
        testCaseAsync
            "auto-migrate waits for first use: a refused one is tried again, and concurrent calls then migrate once"
        <| async {
            for signIn in [ ByConnectionString; ByRenewedCredential ] do
                do!
                    asRole false (fun fixture -> async {
                        let observed, modelled = tables ()
                        let services, sp = composeBoth fixture signIn observed modelled
                        use _ = sp
                        use log = new StatementLog(fixture.Role)

                        let passes () = async {
                            let! readiness = readinessOf sp
                            Expect.hasLength readiness 2 "each store has a readiness check"

                            for name, result in readiness do
                                Expect.equal result HealthChecks.Healthy name
                        }

                        let verdicts = preflightOf services
                        Expect.hasLength verdicts 2 "each store has a preflight"

                        for name, verdict in verdicts do
                            Expect.equal verdict ConfigValidation.ValidationResult.Ok name

                        do! passes ()
                        Expect.isNonEmpty (log.Since 0) "they asked the database"
                        let changes = schemaChanges log 0
                        Expect.isEmpty changes (sprintf "the migration waits for first use: %A" changes)

                        let facts, modelledStore = storesOf sp
                        let scope = newScope ()

                        for attempt in 1..2 do
                            let! errors, _ = firstReads facts modelledStore scope
                            Expect.hasLength errors 2 (sprintf "attempt %d: each store refuses" attempt)

                            for error in errors do
                                Expect.stringContains error "Schema migration failed" "naming the failure"

                        let! readiness = readinessOf sp

                        for name, result in readiness do
                            match result with
                            | HealthChecks.Degraded why ->
                                Expect.stringContains why "Schema migration failed" "readiness carries the failure"
                            | other -> failtestf "%s: expected Degraded, got %A" name other

                        do! execute (sprintf "GRANT CREATE ON SCHEMA %s TO %s" fixture.Schema fixture.Role)
                        let granted = log.Count

                        let! answers = [ for _ in 1..12 -> firstReads facts modelledStore scope ] |> Async.Parallel

                        for errors, counts in answers do
                            Expect.isEmpty errors "the same stores answer every call"
                            Expect.equal counts (Some(0, 0)) "over the empty tables"

                        for table in [ observed; modelled ] do
                            let creations =
                                log.Since granted
                                |> List.filter (fun s -> s.Contains $"CREATE TABLE IF NOT EXISTS {table} (")

                            Expect.hasLength creations 1 (sprintf "%s is created once" table)

                        do! passes ()
                    })
        }

        testCaseAsync "an unreadable value is refused at start by name with the admitted values, read as neither mode"
        <| async {
            do!
                asRole true (fun fixture -> async {
                    use log = new StatementLog(fixture.Role)
                    let observed, modelled = tables ()

                    do!
                        underSetting SchemaSetting (Some "sometimes") (fun () -> async {
                            let violation =
                                ConfigResolver.ruleViolations () |> List.tryFind (fst >> (=) SchemaSetting)

                            match violation with
                            | Some(_, why) ->
                                for token in [ "auto-migrate"; "verify-only" ] do
                                    Expect.stringContains why token "the start's admission names the admitted values"
                            | None -> failtest "the start's admission does not refuse the value"

                            for signIn in [ ByConnectionString; ByRenewedCredential ] do
                                let _, sp = composeBoth fixture signIn observed modelled
                                use _ = sp

                                for resolve in
                                    [
                                        fun () -> box (sp.GetRequiredService<IFactStore>())
                                        fun () -> box (sp.GetRequiredService<IModelledFactStore>())
                                    ] do
                                    let refusal =
                                        try
                                            resolve () |> ignore
                                            None
                                        with ex ->
                                            Some(string ex)

                                    match refusal with
                                    | None -> failtest "a store started on an unreadable value"
                                    | Some text ->
                                        for token in [ SchemaSetting; "sometimes"; "auto-migrate"; "verify-only" ] do
                                            Expect.stringContains
                                                text
                                                token
                                                "the refusal names the setting and the admitted values"
                        })

                    Expect.isEmpty (log.Since 0) "no statement was issued: the value is read as neither mode"
                    let! made = exists fixture observed
                    Expect.isFalse made "nothing was migrated"
                })
        }

        testCaseAsync "unset, each sign-in migrates as before; auto-migrate migrates under a renewed credential"
        <| async {
            for signIn, value in
                [
                    ByConnectionString, None
                    ByRenewedCredential, None
                    ByRenewedCredential, Some "auto-migrate"
                    ByConnectionString, Some "AUTO-MIGRATE"
                ] do
                do!
                    asRole true (fun fixture -> async {
                        let observed, modelled = tables ()

                        do!
                            underSetting SchemaSetting value (fun () -> async {
                                let _, sp = composeBoth fixture signIn observed modelled
                                use _ = sp
                                let facts = sp.GetRequiredService<IFactStore>()
                                let modelledStore = sp.GetRequiredService<IModelledFactStore>()
                                let scope = TestScope.resolved (newScope ())
                                let! asserted = facts.Assert(scope, draftFor "s1" "revenue" "h1" 10m)
                                Expect.isOk asserted "the write is stored"
                                let! listed = modelledStore.Query(scope, ModelledFactQuery.all)
                                Expect.isOk listed "the modelled read answers"
                            })

                        for table in [ observed; observed + "_taint"; modelled ] do
                            let! made = exists fixture table
                            Expect.isTrue made (sprintf "%A, %A: the store made %s" signIn value table)
                    })
        }

        testCaseAsync "the roles and schemas the cases made are dropped"
        <| async {
            let! roles = scalar "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'fact\\_schema\\_%'"
            Expect.equal (Convert.ToInt64 roles) 0L "no role is left behind"

            let! schemas = scalar "SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'fact\\_tables\\_%'"

            Expect.equal (Convert.ToInt64 schemas) 0L "no schema is left behind"
        }
    ]

let private schemaModeOfflineTests =
    testList "the deployment's schema mode (no database)" [

        testCase "the setting selects a mode in any letter case; unset or blank keeps the options' mode"
        <| fun _ ->
            for composed in [ AutoMigrate; VerifyOnly ] do
                for value in [ None; Some ""; Some "  " ] do
                    Expect.equal
                        (PostgresFactSchemaMode.select value composed)
                        (Ok composed)
                        (sprintf "%A keeps %A" value composed)

                for value in [ "auto-migrate"; " AUTO-Migrate " ] do
                    Expect.equal (PostgresFactSchemaMode.select (Some value) composed) (Ok AutoMigrate) value

                for value in [ "verify-only"; "Verify-Only" ] do
                    Expect.equal (PostgresFactSchemaMode.select (Some value) composed) (Ok VerifyOnly) value

        testCase "any other value is an error naming the setting and its admitted values, never either mode"
        <| fun _ ->
            for value in [ "sometimes"; "verify"; "auto_migrate"; "verify-only,auto-migrate" ] do
                for composed in [ AutoMigrate; VerifyOnly ] do
                    match PostgresFactSchemaMode.select (Some value) composed with
                    | Error problem ->
                        for token in [ SchemaSetting; value; "auto-migrate"; "verify-only" ] do
                            Expect.stringContains problem token (sprintf "%s: the error names %s" value token)
                    | Ok mode -> failtestf "%s was read as %A" value mode

        testCase "the setting is a registered protective key with the stores' tokens, read by the start's admission"
        <| fun _ ->
            Expect.equal PostgresFactSchemaMode.Setting SchemaSetting "the setting the stores read"

            let key =
                ConfigKeys.keys
                |> List.tryFind (fun k -> k.EnvVar = SchemaSetting)
                |> Option.defaultWith (fun () -> failtest "the setting is not registered")

            Expect.equal
                (ConfigKeys.ConfigKey.ruleTokens key)
                (Some [
                    PostgresFactSchemaMode.AutoMigrateToken
                    PostgresFactSchemaMode.VerifyOnlyToken
                ])
                "its rule admits the two tokens the stores read"

            match key.Kind with
            | ConfigKeys.ConfigKeyKind.EnumKey(_, ConfigKeys.Direction.Protective, Some "auto-migrate") -> ()
            | other -> failtestf "it is not a protective key defaulting to auto-migrate: %A" other
    ]

/// The schema mode's lists: the offline half always, the live half under
/// `TOOLUP_TEST_POSTGRES` (one Pending case without it, never Failed).
let schemaModeTests =
    testList "the PostgreSQL fact stores' schema mode, set by the deployment" [
        schemaModeOfflineTests
        match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
        | null
        | "" ->
            testList "the deployment's schema mode (live)" [
                ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> ()
            ]
        | conn -> schemaModeLive conn
    ]