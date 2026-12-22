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

    testList "live over PostgreSQL" [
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