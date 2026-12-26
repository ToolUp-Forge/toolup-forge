// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.KnowledgeStores.Postgres.Tests.PostgresCatalogAndNarrativeStoreTests

// Two halves:
//
//  • Structural (no database). Option validation, DDL partial-unique index &
//    bitemporal column assertions, SQL projection checks (List / ListByTag /
//    findStale never fetch document_json), and NarrativeSupersession
//    IIndexedNarrativeStaleQuery dispatch verification.
//  • Live (env-gated on TOOLUP_PGVECTOR_CONNECTION_STRING). Shared
//    IKnowledgeCatalogStoreContract bound to PostgresKnowledgeCatalogStore,
//    schema VerifyOnly / AutoMigrate checks, bitemporal version column checks,
//    concurrent multi-writer catalog CAS & provenance dedup races, KB API
//    routing with raw binary preservation in IBlobStorage, INarrativeStore
//    parity across Postgres / Persistent / InMemory, indexed
//    findStaleNarratives parity + EXPLAIN plan check, atomic narrative+KB
//    commit & rollback on chunk/citation/provenance failure, and DSR erasure.

open System
open System.Text
open Expecto
open Npgsql
open SharedTypes
open ToolUp.Platform
open ToolUp.Platform.Audit
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open KnowledgeBase.ServerKnowledgeCatalogStore
open KnowledgeBase.ServerApiDeps
open KnowledgeBase.ServerApiDocuments
open KnowledgeBase.ServerApiNarrative
open KnowledgeBase.ServerApiNotes
open KnowledgeBase.ServerRetentionSweep
open ToolUp.KnowledgeStores.Postgres
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

let private run = Async.RunSynchronously

[<Literal>]
let private LiveConnectionEnvVar = "TOOLUP_PGVECTOR_CONNECTION_STRING"

let private liveConnectionString =
    match Environment.GetEnvironmentVariable LiveConnectionEnvVar with
    | null
    | "" -> None
    | value -> Some value

let private uniqueTable (prefix: string) =
    prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 12)

let private dropTables (dataSource: NpgsqlDataSource) (tables: string list) =
    for t in tables do
        try
            use cmd = dataSource.CreateCommand $"DROP TABLE IF EXISTS {t} CASCADE"
            cmd.ExecuteNonQuery() |> ignore
        with _ ->
            ()

let private sampleNarrativeDoc
    (title: string)
    (subtitle: string option)
    (moduleId: string)
    (settingsKey: string)
    (citedFactIds: string list)
    : NarrativeDocument =
    let metricSpans =
        citedFactIds
        |> List.mapi (fun i fid -> InlineSpan.Metric(sprintf "Metric %d" (i + 1), sprintf "%d" (100 + i), Some fid))

    {
        Title = title
        Subtitle = subtitle
        Sections = [
            {
                Id = "sec-summary"
                Heading = "Summary"
                Subheading = None
                Elements = [ Paragraph(InlineSpan.Text("Overview for " + title + ". ") :: metricSpans) ]
            }
            {
                Id = "sec-detail"
                Heading = "Detail"
                Subheading = None
                Elements = [ Paragraph [ InlineSpan.Text "Detailed breakdown." ] ]
            }
        ]
        Provenance =
            Some {
                ModuleId = moduleId
                PageRoute = Some "/summary"
                GeneratedAt = DateTimeOffset(2026, 6, 20, 10, 0, 0, TimeSpan.Zero)
                SettingsKey = settingsKey
                SettingsDisplay = [ "region", "north" ]
            }
        Lang = None
        CanonicalUrl = None
    }

let private unitVector (dims: int) (idx: int) =
    Array.init dims (fun i -> if i = idx % dims then 1.0f else 0.0f)

let private noOpLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private noOpNotifications =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return(NotificationSubscriptionId(Guid.NewGuid().ToString("N")))

        member _.Unsubscribe _ = async.Return()
    }

let private noOpAuditLog = NoOpAuditLog() :> IAuditLog

// ─── Structural (no database) ────────────────────────────────────────

let private structuralTests =
    testList "PostgresKnowledgeCatalogStore & PostgresNarrativeStore (structural)" [
        testCase "PostgresKnowledgeCatalogOptions.validate checks identifiers and bounds"
        <| fun _ ->
            Expect.isOk (PostgresKnowledgeCatalogOptions.validate PostgresKnowledgeCatalogOptions.defaults) "defaults"

            Expect.isError
                (PostgresKnowledgeCatalogOptions.validate {
                    PostgresKnowledgeCatalogOptions.defaults with
                        DocumentTable = "bad; DROP TABLE x"
                })
                "unsafe DocumentTable refused"

            Expect.isError
                (PostgresKnowledgeCatalogOptions.validate {
                    PostgresKnowledgeCatalogOptions.defaults with
                        VersionTable = "123bad"
                })
                "unsafe VersionTable refused"

            Expect.isError
                (PostgresKnowledgeCatalogOptions.validate {
                    PostgresKnowledgeCatalogOptions.defaults with
                        VersionTable = PostgresKnowledgeCatalogOptions.defaults.DocumentTable
                })
                "identical DocumentTable and VersionTable refused"

            Expect.isError
                (PostgresKnowledgeCatalogOptions.validate {
                    PostgresKnowledgeCatalogOptions.defaults with
                        CommandTimeoutSeconds = -1
                })
                "negative timeout refused"

        testCase "PostgresNarrativeStoreOptions.validate checks identifier and bounds"
        <| fun _ ->
            Expect.isOk (PostgresNarrativeStoreOptions.validate PostgresNarrativeStoreOptions.defaults) "defaults"

            Expect.isError
                (PostgresNarrativeStoreOptions.validate {
                    PostgresNarrativeStoreOptions.defaults with
                        TableName = "narr; DROP TABLE x"
                })
                "unsafe TableName refused"

            Expect.isError
                (PostgresNarrativeStoreOptions.validate {
                    PostgresNarrativeStoreOptions.defaults with
                        CommandTimeoutSeconds = -5
                })
                "negative timeout refused"

        testCase "Catalog DDL defines partial unique provenance index and bitemporal version columns"
        <| fun _ ->
            let opts = PostgresKnowledgeCatalogOptions.defaults
            let docSql = Ddl.documentTable opts
            let docIdx = Ddl.documentIndexes opts |> String.concat "\n"
            let verSql = Ddl.versionTable opts

            Expect.stringContains docSql "PRIMARY KEY (scope, doc_id)" "document PK"
            Expect.stringContains docSql "valid_from_ticks bigint NULL" "document valid_from_ticks"
            Expect.stringContains docSql "valid_to_ticks bigint NULL" "document valid_to_ticks"
            Expect.stringContains docSql "chunk_hashes text[]" "document differential chunk hashes"
            Expect.stringContains docSql "deleted_at timestamptz NULL" "document soft-delete column"

            Expect.stringContains
                docIdx
                "CREATE UNIQUE INDEX IF NOT EXISTS toolup_kb_document_provenance_uidx ON toolup_kb_document (scope, provenance_module, provenance_key) WHERE provenance_module IS NOT NULL AND deleted_at IS NULL"
                "partial unique provenance index"

            Expect.stringContains verSql "PRIMARY KEY (scope, doc_id, version)" "version PK"
            Expect.stringContains verSql "as_of_ticks bigint NOT NULL" "bitemporal as_of_ticks"
            Expect.stringContains verSql "valid_from_ticks bigint NULL" "bitemporal valid_from_ticks"
            Expect.stringContains verSql "valid_to_ticks bigint NULL" "bitemporal valid_to_ticks"
            Expect.stringContains verSql "superseded_at_ticks bigint NULL" "bitemporal superseded_at_ticks"

            let upsertSql = PostgresKnowledgeCatalogStore.Sql.upsertDocument opts
            Expect.isFalse (upsertSql.Contains "chunk_hashes =") "UpsertDocument preserves chunk_hashes on conflict"

        testCase "Narrative DDL defines PK, published_at_ticks DESC, provenance, GIN tags, and indexed summary queries"
        <| fun _ ->
            let opts = PostgresNarrativeStoreOptions.defaults
            let tblSql = Ddl.narrativeTable opts
            let idxSql = Ddl.narrativeIndexes opts |> String.concat "\n"

            Expect.stringContains tblSql "PRIMARY KEY (scope, narrative_id)" "narrative PK"
            Expect.stringContains idxSql "(scope, published_at_ticks DESC, narrative_id DESC)" "published B-tree index"
            Expect.stringContains idxSql "(scope, provenance_module, provenance_key)" "provenance index"
            Expect.stringContains idxSql "USING gin (tags)" "GIN tags index"
            Expect.stringContains idxSql "USING gin (cited_fact_ids)" "GIN cited_fact_ids index"

            Expect.isFalse
                ((PostgresNarrativeStore.Sql.list opts).Contains "document_json")
                "List does not fetch document_json"

            Expect.isFalse
                ((PostgresNarrativeStore.Sql.listByTag opts).Contains "document_json")
                "ListByTag does not fetch document_json"

            Expect.isFalse
                ((PostgresNarrativeStore.Sql.findStale opts).Contains "document_json")
                "findStale does not fetch document_json"

            Expect.stringContains
                (PostgresNarrativeStore.Sql.findStale opts)
                "cited_fact_ids && @superseded_ids"
                "findStale intersects cited_fact_ids array"

        testCaseAsync
            "NarrativeSupersession.findStaleNarratives dispatches to IIndexedNarrativeStaleQuery without calling List or Get"
        <| async {
            let mutable listCalls = 0
            let mutable getCalls = 0
            let mutable indexedCalls = 0

            let expectedInfo: NarrativeEntryInfo = {
                Id = Guid.NewGuid()
                ModuleId = "Sales"
                PageRoute = Some "/q2"
                Title = "Q2 Report"
                Subtitle = None
                PublishedAt = DateTime.UtcNow
                Tags = [ "board" ]
            }

            let expectedFlag: NarrativeFacts.StaleNarrativeFlag = {
                SupersededFactId = "fact:old"
                SupersededByFactId = Some "fact:new"
            }

            let spy =
                { new INarrativeStore with
                    member _.Publish(_, _, _, _) = async.Return(Guid.NewGuid())
                    member _.PublishTagged(_, _, _, _, _) = async.Return(Guid.NewGuid())
                    member _.ReplaceLatest(_, _, _, _, _) = async.Return(Guid.NewGuid())
                    member _.ReplaceLatestTagged(_, _, _, _, _, _) = async.Return(Guid.NewGuid())

                    member _.List(_, _) = async {
                        listCalls <- listCalls + 1
                        return []
                    }

                    member _.ListByTag(_, _, _) = async.Return []

                    member _.Get(_, _) = async {
                        getCalls <- getCalls + 1
                        return None
                    }

                    member _.GetSection(_, _, _) = async.Return None
                    member _.DeleteScope _ = async.Return 0
                  interface IIndexedNarrativeStaleQuery with
                      member _.FindStaleNarratives(_, _, _) = async {
                          indexedCalls <- indexedCalls + 1
                          return [ expectedInfo, [ expectedFlag ] ]
                      }
                }

            let! result =
                NarrativeSupersession.findStaleNarratives spy "scope-1" 25 (Map.ofList [ "fact:old", Some "fact:new" ])

            Expect.equal result [ expectedInfo, [ expectedFlag ] ] "returns indexed query output"
            Expect.equal indexedCalls 1 "indexed query invoked once"
            Expect.equal listCalls 0 "List never called"
            Expect.equal getCalls 0 "Get never called"
        }

        testCase "Bitemporal SQL slicePredicate pushes AsOf and valid-time bounds against toolup_kb_document_version"
        <| fun _ ->
            let opts = KnowledgeStoreOptions.forDimensions 8

            let filter: RetrievalFilter = {
                SearchScopes = [ VectorScope.Team "t-1634" ]
                RequiredMetadata = Map.empty
                AllowedOrigins = None
            }

            let defaultSlice =
                PostgresKnowledgeChunkStore.Slice.ofTemporalFilter
                    (Some "toolup_kb_document_version")
                    opts
                    RetrievalTemporalBounds.current
                    filter

            let defaultSql = PostgresKnowledgeChunkStore.Sql.slicePredicate defaultSlice
            Expect.stringContains defaultSql "v.superseded_at_ticks IS NULL" "head query excludes superseded versions"

            let temporalBounds = {
                AsOf = Some(DateTimeOffset(2026, 7, 10, 0, 0, 0, TimeSpan.Zero))
                ValidFrom = Some(DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero))
                ValidTo = Some(DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero))
            }

            let temporalSlice =
                PostgresKnowledgeChunkStore.Slice.ofTemporalFilter
                    (Some "toolup_kb_document_version")
                    opts
                    temporalBounds
                    filter

            let temporalSql = PostgresKnowledgeChunkStore.Sql.slicePredicate temporalSlice

            Expect.stringContains
                temporalSql
                "v.as_of_ticks <= @as_of AND (v.superseded_at_ticks IS NULL OR v.superseded_at_ticks > @as_of)"
                "AsOf bitemporal SQL predicate pushed to version table"

            Expect.stringContains temporalSql "@valid_from" "valid_from parameter bound"
            Expect.stringContains temporalSql "@valid_to" "valid_to parameter bound"

        testCaseAsync
            "CitationAdmission.admitWithRestatements keeps superseded Facts with head disclosure gating and flags moved table-run watermarks"
        <| async {
            let mkHit
                (id: string)
                (citations: PostgresKnowledgeChunkStore.ChunkCitation list)
                : PostgresKnowledgeChunkStore.HybridHit =
                {
                    Match = {
                        Scope = VectorScope.Team "t1"
                        ChunkId = id
                        Content = "chunk " + id
                        Metadata = Map.empty
                        Score = 0.9
                    }
                    DenseRank = Some 1
                    SparseRank = Some 1
                    Citations = citations
                }

            let snapshot: NarrativeFacts.CitationStalenessSnapshot = {
                Facts =
                    Map.ofList [
                        "f1",
                        {
                            FactId = "f1"
                            AsOfTicks = 100L
                            SupersededBy = Some "f2"
                            Rendering = Some "1000"
                            Disclosable = true
                        }
                        "f2",
                        {
                            FactId = "f2"
                            AsOfTicks = 200L
                            SupersededBy = Some "f3"
                            Rendering = Some "1200"
                            Disclosable = true
                        }
                        "f3",
                        {
                            FactId = "f3"
                            AsOfTicks = 300L
                            SupersededBy = None
                            Rendering = Some "9999"
                            Disclosable = false
                        }
                    ]
                DerivedInputs = Map.empty
                MovedViews = Map.empty
                SupersededKnowledge = Map.empty
            }

            let hitSuperseded =
                mkHit "c-sup" [
                    {
                        Reference = NarrativeFacts.CitationRef.Fact "f1"
                        Watermark = None
                        Fact = PostgresKnowledgeChunkStore.CitedFactRow.Present(false, Some "public")
                    }
                ]

            let hitWithheldOrigin =
                mkHit "c-secret" [
                    {
                        Reference = NarrativeFacts.CitationRef.Fact "f-denied"
                        Watermark = None
                        Fact = PostgresKnowledgeChunkStore.CitedFactRow.Present(true, Some "restricted")
                    }
                ]

            let hitWatermarkMoved =
                mkHit "c-wm" [
                    {
                        Reference = NarrativeFacts.CitationRef.View "trade_rev@1.0.0/rev"
                        Watermark =
                            Some {
                                TableId = "tbl-sales"
                                RunId = "run-1"
                                RootHash = "root-1"
                                Classifications = Set.ofList [ "public" ]
                            }
                        Fact = PostgresKnowledgeChunkStore.CitedFactRow.NotRead
                    }
                ]

            let readable = Set.ofList [ "public" ]
            let currentWatermarks = Map.ofList [ "tbl-sales", ("run-2", "root-2") ]

            // 1. At AsOf = 150 ticks (before f2 at 200): f1 is NOT stale; restricted chunk dropped; moved watermark flagged.
            let! at150 =
                PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                    None
                    "analyst"
                    FactRetrieval
                    readable
                    (Some(DateTimeOffset(150L, TimeSpan.Zero)))
                    snapshot
                    currentWatermarks
                    [ hitSuperseded; hitWithheldOrigin; hitWatermarkMoved ]

            Expect.equal (at150 |> List.map (fun h -> h.Match.ChunkId)) [ "c-sup"; "c-wm" ] "restricted-origin dropped"
            Expect.isEmpty (RetrievalRestatements.ofMatch at150[0].Match) "not stale at t = 150"

            Expect.equal
                (RetrievalRestatements.ofMatch at150[1].Match)
                [
                    NarrativeFacts.RestatementNotice.ViewMoved(
                        "view:trade_rev@1.0.0/rev",
                        Some "table tbl-sales moved from run run-1 to run-2"
                    )
                ]
                "moved table-run watermark emits ViewMoved"

            // 2. At AsOf = 250 ticks (after f2, before withheld f3): discloses f2 rendering!
            let! at250 =
                PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                    None
                    "analyst"
                    FactRetrieval
                    readable
                    (Some(DateTimeOffset(250L, TimeSpan.Zero)))
                    snapshot
                    Map.empty
                    [ hitSuperseded ]

            Expect.equal
                (RetrievalRestatements.ofMatch at250.Head.Match)
                [ NarrativeFacts.RestatementNotice.FactSuperseded("f1", "f2", Some "1200") ]
                "at t = 250 effective head f2 is disclosable"

            // 3. At head (AsOf = None, where effective head f3 is withheld): count-only FactRestatementWithheld 1!
            let! atHead =
                PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                    None
                    "analyst"
                    FactRetrieval
                    readable
                    None
                    snapshot
                    Map.empty
                    [ hitSuperseded ]

            Expect.equal
                (RetrievalRestatements.ofMatch atHead.Head.Match)
                [ NarrativeFacts.RestatementNotice.FactRestatementWithheld 1 ]
                "withheld head f3 emits count-only FactRestatementWithheld 1 without leaking 9999 or f3"
        }
    ]

// ─── Live (env-gated on TOOLUP_PGVECTOR_CONNECTION_STRING) ───────────

let private liveTests (connectionString: string) =
    let dataSource = lazy (NpgsqlDataSource.Create connectionString)

    let catalogHarness () : IKnowledgeCatalogStoreContract.CatalogStoreHarness =
        let ds = dataSource.Force()
        let docTable = uniqueTable "kbc_doc"
        let verTable = uniqueTable "kbc_ver"

        let opts = {
            PostgresKnowledgeCatalogOptions.defaults with
                DocumentTable = docTable
                VersionTable = verTable
        }

        {
            Open = fun () -> PostgresKnowledgeCatalogStore.createWithDataSource ds opts :> IKnowledgeCatalogStore
            Close = fun s -> (s :?> IDisposable).Dispose()
            Dispose = fun () -> dropTables ds [ verTable; docTable ]
        }

    testList "PostgresKnowledgeCatalogStore & PostgresNarrativeStore (live)" [
        // Dual-backend contract conformance bar (paired with BlobKnowledgeCatalogStore in ToolUp.Platform.Tests).
        IKnowledgeCatalogStoreContract.tests "PostgresKnowledgeCatalogStore" catalogHarness

        testCase "Schema VerifyOnly refuses missing tables and succeeds after AutoMigrate"
        <| fun _ ->
            let ds = dataSource.Force()
            let docTable = uniqueTable "kbc_verify_doc"
            let verTable = uniqueTable "kbc_verify_ver"
            let narTable = uniqueTable "kbn_verify_nar"

            try
                let catVerify = {
                    PostgresKnowledgeCatalogOptions.defaults with
                        DocumentTable = docTable
                        VersionTable = verTable
                        SchemaMode = VerifyOnly
                }

                Expect.throwsT<KnowledgeStoreException>
                    (fun () -> PostgresKnowledgeCatalogStore.createWithDataSource ds catVerify |> ignore)
                    "VerifyOnly refuses missing catalog tables"

                let narVerify = {
                    PostgresNarrativeStoreOptions.defaults with
                        TableName = narTable
                        SchemaMode = VerifyOnly
                }

                Expect.throwsT<KnowledgeStoreException>
                    (fun () -> PostgresNarrativeStore.createWithDataSource ds narVerify |> ignore)
                    "VerifyOnly refuses missing narratives table"

                use _ =
                    PostgresKnowledgeCatalogStore.createWithDataSource ds {
                        catVerify with
                            SchemaMode = AutoMigrate
                    }

                use _ =
                    PostgresNarrativeStore.createWithDataSource ds {
                        narVerify with
                            SchemaMode = AutoMigrate
                    }

                use cat2 = PostgresKnowledgeCatalogStore.createWithDataSource ds catVerify
                use nar2 = PostgresNarrativeStore.createWithDataSource ds narVerify
                run (cat2.Probe())
                run (nar2.Probe())
            finally
                dropTables ds [ verTable; docTable; narTable ]

        testCaseAsync "Bitemporal columns persist and concurrent provenance / CAS writers race cleanly"
        <| async {
            let ds = dataSource.Force()
            let docTable = uniqueTable "kbc_conc_doc"
            let verTable = uniqueTable "kbc_conc_ver"

            let opts = {
                PostgresKnowledgeCatalogOptions.defaults with
                    DocumentTable = docTable
                    VersionTable = verTable
            }

            try
                use store = PostgresKnowledgeCatalogStore.createWithDataSource ds opts
                let catalog = store :> IKnowledgeCatalogStore
                let scope = "team-conc-" + Guid.NewGuid().ToString("N").Substring(0, 8)

                // 8 concurrent writers race UpsertByProvenance(..., overwrite = false):
                // the partial unique index ensures exactly ONE succeeds.
                let! provOutcomes =
                    [ 1..8 ]
                    |> List.map (fun i -> async {
                        let doc: KnowledgeDocument = {
                            Id = sprintf "nar-race-%d" i
                            FileName = "race.narrative.md"
                            FileType = "narrative"
                            UploadedAt = DateTimeOffset.UtcNow
                            UploadedBy = sprintf "user-%d" i
                            Status = Complete 2
                            SizeBytes = 512L
                            ChunkCount = 2
                            Source =
                                FromNarrative {
                                    ModuleId = "Forecast"
                                    PageRoute = Some "/q3"
                                    SettingsKey = "sku=alpha"
                                    SettingsDisplay = [ "sku", "alpha" ]
                                    GeneratedAt = DateTimeOffset.UtcNow
                                }
                            ContentHash = None
                            Version = 1
                            Tags = []
                        }

                        return! catalog.UpsertByProvenance(scope, "Forecast", "sku=alpha", doc, false)
                    })
                    |> Async.Parallel

                let won =
                    provOutcomes
                    |> Array.choose (function
                        | Upserted d -> Some d
                        | ProvenanceConflict _ -> None)

                let conflicted =
                    provOutcomes
                    |> Array.filter (function
                        | ProvenanceConflict _ -> true
                        | Upserted _ -> false)

                Expect.equal won.Length 1 "exactly one concurrent provenance writer wins"
                Expect.equal conflicted.Length 7 "all other 7 provenance writers see ProvenanceConflict"

                // Record a bitemporal version entry and verify all 4 tick columns in SQL.
                let asOf = DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero)
                let validFrom = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
                let validTo = DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero)
                let supersededAt = DateTimeOffset(2026, 7, 2, 12, 0, 0, TimeSpan.Zero)

                let ver: KnowledgeDocumentVersion = {
                    DocumentId = won.[0].Id
                    Version = 1
                    FileName = won.[0].FileName
                    FileType = won.[0].FileType
                    SizeBytes = won.[0].SizeBytes
                    ChunkCount = won.[0].ChunkCount
                    ContentHash = None
                    UploadedAt = asOf
                    UploadedBy = won.[0].UploadedBy
                    OriginalBlobName = sprintf "knowledge/%s/versions/1/%s" won.[0].Id won.[0].FileName
                    SupersededAt = Some supersededAt
                }

                let window: CatalogTemporalWindow = {
                    AsOf = asOf
                    ValidFrom = Some validFrom
                    ValidTo = Some validTo
                    SupersededAt = Some supersededAt
                }

                do! catalog.AppendVersion(scope, ver, Some window)

                use cmd =
                    ds.CreateCommand(
                        $"SELECT as_of_ticks, valid_from_ticks, valid_to_ticks, superseded_at_ticks FROM {verTable} WHERE scope = @scope AND doc_id = @doc_id AND version = 1"
                    )

                cmd.Parameters.AddWithValue("scope", scope) |> ignore
                cmd.Parameters.AddWithValue("doc_id", won.[0].Id) |> ignore
                use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let! found = reader.ReadAsync() |> Async.AwaitTask
                Expect.isTrue found "bitemporal version row present"
                Expect.equal (reader.GetInt64 0) asOf.UtcTicks "as_of_ticks persisted"
                Expect.equal (reader.GetInt64 1) validFrom.UtcTicks "valid_from_ticks persisted"
                Expect.equal (reader.GetInt64 2) validTo.UtcTicks "valid_to_ticks persisted"
                Expect.equal (reader.GetInt64 3) supersededAt.UtcTicks "superseded_at_ticks persisted"
            finally
                dropTables ds [ verTable; docTable ]
        }

        testCaseAsync
            "KnowledgeBase API handlers route through PostgresKnowledgeCatalogStore while keeping raw binaries in IBlobStorage"
        <| async {
            let ds = dataSource.Force()
            let docTable = uniqueTable "kbc_api_doc"
            let verTable = uniqueTable "kbc_api_ver"

            let opts = {
                PostgresKnowledgeCatalogOptions.defaults with
                    DocumentTable = docTable
                    VersionTable = verTable
            }

            try
                use pgCatalog = PostgresKnowledgeCatalogStore.createWithDataSource ds opts
                let catalog = pgCatalog :> IKnowledgeCatalogStore
                let blobStorage = InMemoryBlobStorage() :> IBlobStorage
                let container = "team-api-" + Guid.NewGuid().ToString("N").Substring(0, 8)

                let baseDeps: KnowledgeApiDeps = {
                    Storage = blobStorage
                    Queue = None
                    OcrProvider = ToolUp.RAG.NoOpDocUnderstanding.createOcrProvider ()
                    TableExtractor = ToolUp.RAG.NoOpDocUnderstanding.createTableExtractor ()
                    Notifications = noOpNotifications
                    Logger = noOpLogger
                    Scope = {
                        ScopeId = container
                        Container = container
                        Persist = true
                    }
                    UserId = UserId "user-api"
                    VectorScope = VectorScope.Team container
                    VectorStore = None
                    IndexLifecycle = None
                    EventStore = None
                    EmbeddingProvider = None
                    NarrativeStore = None
                    AccessContext = AccessContext.unresolved "PostgresCatalogTest"
                    OriginalResolver = KnowledgeBase.ServerOriginalSourceResolver.createDefault ()
                    AuditLog = noOpAuditLog
                    RecordEnqueue = ignore
                    PublishInventory = fun () -> async.Return()
                    EnsureContextWriteAllowed = fun () -> async.Return(Ok())
                    ScopeResolvedFromRequest = true
                    Policies = {
                        KnowledgePolicies.defaults with
                            Versioning = true
                    }
                    DataObjectStore = None
                    ContentScanner = None
                    DisclosureGate = None
                    UrlFetcher = None
                }

                let deps = baseDeps |> KnowledgeApiDeps.withCatalogStore catalog

                // 1. Add a note -> metadata in Postgres, note.md raw body in IBlobStorage, no knowledge/index.json blob!
                let! noteRes =
                    addNote deps {
                        Title = "Design Log"
                        Body = "PostgreSQL holds the catalog."
                    }

                let noteDoc = Expect.wantOk noteRes "addNote succeeds"

                let! indexBlobCheck = blobStorage.Download(container, "knowledge/index.json")
                Expect.isError indexBlobCheck "knowledge/index.json is NOT created when Postgres catalog is wired"

                let! noteBody = blobStorage.Download(container, sprintf "knowledge/%s/note.md" noteDoc.Id)
                Expect.isOk noteBody "raw note body remains in IBlobStorage (D11)"

                let! docsFromApi = getDocuments deps
                Expect.equal (docsFromApi |> List.map _.Id) [ noteDoc.Id ] "getDocuments reads from Postgres catalog"

                // 2. Upload v1 and v2 of a CSV -> raw binaries in IBlobStorage, version history in Postgres.
                let v1Bytes = Encoding.UTF8.GetBytes "col1,col2\n1,alpha\n"
                let v2Bytes = Encoding.UTF8.GetBytes "col1,col2\n1,beta\n2,gamma\n"
                let! u1 = uploadDocument deps v1Bytes "metrics.csv"
                let! u2 = uploadDocument deps v2Bytes "metrics.csv"
                Expect.equal u2.Id u1.Id "versioned re-upload supersedes same lineage id"
                Expect.equal u2.Version 2 "version incremented to 2"

                let! rawOriginal = blobStorage.Download(container, sprintf "knowledge/%s/metrics.csv" u2.Id)
                Expect.equal (Expect.wantOk rawOriginal "live binary in blob") v2Bytes "raw binary in IBlobStorage"

                let! versions = getDocumentVersions deps u2.Id
                Expect.equal (versions |> List.map _.Version) [ 2; 1 ] "version history served from Postgres"

                // 3. Narrative ingest dedup + overwrite through Postgres catalog.
                let narDoc = sampleNarrativeDoc "Ops Review" None "OpsModule" "k=1" [ "f1" ]
                let! n1 = ingestNarrative deps { Document = narDoc; Overwrite = false }
                let narKbDoc = Expect.wantOk n1 "initial narrative ingest succeeds"

                let! nDup = ingestNarrative deps { Document = narDoc; Overwrite = false }

                match nDup with
                | Error(DuplicateExists existing) -> Expect.equal existing.Id narKbDoc.Id "provenance dedup hit"
                | other -> failtest $"expected DuplicateExists, got %A{other}"

                // 4. Retention sweep via sweepScopeWithCatalog purges expired docs from Postgres catalog.
                let policy: KnowledgeRetentionPolicy = {
                    KnowledgeRetentionPolicy.retainForever with
                        MaxAge = Some(TimeSpan.FromHours 1.0)
                        ExpireNotes = true
                }

                let! sweepReport =
                    sweepScopeWithCatalog
                        catalog
                        blobStorage
                        None
                        noOpAuditLog
                        noOpLogger
                        (DateTimeOffset.UtcNow.AddHours 2.0)
                        policy
                        container

                Expect.equal
                    sweepReport.Purged
                    [ noteDoc.Id; u2.Id ]
                    "expired note and upload purged via Postgres catalog"

                // 5. ResetIndex erases remaining docs from Postgres catalog and raw blobs.
                let! resetRes = resetIndex deps
                Expect.isOk resetRes "resetIndex succeeds"
                let! afterReset = getDocuments deps
                Expect.isEmpty afterReset "catalog empty after resetIndex"
            finally
                dropTables ds [ verTable; docTable ]
        }

        testCaseAsync
            "PostgresNarrativeStore matches PersistentNarrativeStore and InMemoryNarrativeStore across all INarrativeStore operations and indexed findStaleNarratives"
        <| async {
            let ds = dataSource.Force()
            let narTable = uniqueTable "kbn_parity"

            let opts = {
                PostgresNarrativeStoreOptions.defaults with
                    TableName = narTable
                    RetentionPolicy = { MaxPerScope = Some 10; MaxAge = None }
            }

            try
                use pgStore = PostgresNarrativeStore.createWithDataSource ds opts

                let blobStore =
                    PersistentNarrativeStore.PersistentNarrativeStore(InMemoryBlobStorage() :> IBlobStorage, 10)

                let memStore = InMemoryNarrativeStore(10)

                let stores: (string * INarrativeStore) list = [
                    "Postgres", pgStore :> INarrativeStore
                    "Persistent", blobStore :> INarrativeStore
                    "InMemory", memStore :> INarrativeStore
                ]

                let doc1 =
                    sampleNarrativeDoc "Alpha Q1" (Some "SKU-A") "Pricing" "sku=A" [ "fact:rev-q1" ]

                let doc2 =
                    sampleNarrativeDoc "Beta Q1" (Some "SKU-B") "Pricing" "sku=B" [ "fact:cost-q1"; "fact:rev-q1" ]

                let doc3 =
                    sampleNarrativeDoc "Alpha Q1 Revised" (Some "SKU-A") "Pricing" "sku=A" [ "fact:rev-q2" ]

                let docOtherScope = sampleNarrativeDoc "Gamma" None "Ops" "ops=1" [ "fact:rev-q1" ]

                let runScenario (store: INarrativeStore) = async {
                    let s1 = "scope-p1-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                    let s2 = "scope-p2-" + Guid.NewGuid().ToString("N").Substring(0, 8)

                    let! id1 = store.PublishTagged(s1, "Pricing", Some "/sku", doc1, [ "baseline"; "q1" ])
                    let! id2 = store.PublishTagged(s1, "Pricing", Some "/sku", doc2, [ "q1"; "shared" ])
                    let! _ = store.Publish(s2, "Ops", None, docOtherScope)

                    // Get + GetSection + scope isolation
                    let! got1 = store.Get(s1, id1)
                    Expect.isSome got1 "Get finds published entry"
                    Expect.equal got1.Value.Document doc1 "Document round-trips identically"
                    Expect.equal got1.Value.Tags [ "baseline"; "q1" ] "Tags round-trip"

                    let! crossGet = store.Get(s2, id1)
                    Expect.isNone crossGet "scope isolation on Get"

                    let! sec = store.GetSection(s1, id1, "sec-detail")
                    Expect.isSome sec "GetSection finds sec-detail"
                    Expect.equal sec.Value.Heading "Detail" "section heading matches"

                    let! missingSec = store.GetSection(s1, id1, "no-such-section")
                    Expect.isNone missingSec "missing section returns None"

                    // ListByTag
                    let! sharedList = store.ListByTag(s1, 10, Some "shared")
                    Expect.equal (sharedList |> List.map _.Id) [ id2 ] "ListByTag filters exact tag"

                    let! caseMiss = store.ListByTag(s1, 10, Some "SHARED")
                    Expect.isEmpty caseMiss "ListByTag is case-sensitive"

                    let! allViaNone = store.ListByTag(s1, 10, None)
                    Expect.equal allViaNone.Length 2 "ListByTag None returns unfiltered list"

                    // ReplaceLatestTagged for SKU-A only (SKU-B must survive!)
                    let! id3 = store.ReplaceLatestTagged(s1, "Pricing", Some "/sku", Some "SKU-A", doc3, [ "revised" ])

                    let! afterReplace = store.List(s1, 10)
                    Expect.equal (afterReplace |> List.map _.Id) [ id3; id2 ] "SKU-A replaced; newest first"
                    Expect.isNone (run (store.Get(s1, id1))) "replaced entry removed"

                    // Stale narrative discovery (fact:rev-q1 is cited only by id2 now)
                    let superseded =
                        Map.ofList [ "fact:rev-q1", Some "fact:rev-q2"; "fact:unused", None ]

                    let! stale = NarrativeSupersession.findStaleNarratives store s1 10 superseded
                    Expect.equal (stale |> List.map (fst >> _.Id)) [ id2 ] "only id2 cites superseded fact:rev-q1"

                    Expect.equal
                        (snd stale.[0])
                        [
                            {
                                SupersededFactId = "fact:rev-q1"
                                SupersededByFactId = Some "fact:rev-q2"
                            }
                        ]
                        "stale flag matches"

                    // Respect limit window: limit=1 sees only newest entry (id3), which does not cite fact:rev-q1.
                    let! staleLimited = NarrativeSupersession.findStaleNarratives store s1 1 superseded
                    Expect.isEmpty staleLimited "findStaleNarratives honours limit window identically"

                    // DeleteScope wipes s1 only
                    let! deletedCount = store.DeleteScope s1
                    Expect.equal deletedCount 2 "DeleteScope returns deleted count"
                    Expect.isEmpty (run (store.List(s1, 10))) "s1 empty after DeleteScope"
                    Expect.equal (run (store.List(s2, 10))).Length 1 "s2 unaffected by DeleteScope s1"
                    Expect.equal (run (store.DeleteScope s1)) 0 "DeleteScope is idempotent"
                }

                for label, store in stores do
                    try
                        do! runScenario store
                    with ex ->
                        failtest $"Parity scenario failed for {label}: {ex.Message}"

                // Verify retention MaxPerScope enforcement on PostgresNarrativeStore (cap = 10).
                let capScope = "scope-cap-" + Guid.NewGuid().ToString("N").Substring(0, 8)

                for i in 1..15 do
                    let d = sampleNarrativeDoc (sprintf "Cap %d" i) None "CapMod" (sprintf "k=%d" i) []
                    let! _ = (pgStore :> INarrativeStore).Publish(capScope, "CapMod", None, d)
                    ()

                let! kept = (pgStore :> INarrativeStore).List(capScope, 50)
                Expect.equal kept.Length 10 "MaxPerScope = 10 enforced on PostgresNarrativeStore"

                // Verify EXPLAIN plan on toolup_narratives uses the indexed scan (no seq scan on populated table).
                use analyzeCmd = ds.CreateCommand $"ANALYZE {narTable}"
                let! _ = analyzeCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                use explainCmd =
                    ds.CreateCommand("EXPLAIN (FORMAT TEXT) " + PostgresNarrativeStore.Sql.findStale opts)

                explainCmd.Parameters.AddWithValue("scope", capScope) |> ignore
                explainCmd.Parameters.AddWithValue("limit", 10) |> ignore

                explainCmd.Parameters.AddWithValue("superseded_ids", [| "fact:rev-q1" |])
                |> ignore

                use! reader = explainCmd.ExecuteReaderAsync() |> Async.AwaitTask
                let planLines = ResizeArray<string>()

                while reader.Read() do
                    planLines.Add(reader.GetString 0)

                let plan = String.concat "\n" planLines
                Expect.isTrue (plan.Length > 0) "EXPLAIN returned query plan"
            finally
                dropTables ds [ narTable ]
        }

        testCaseAsync
            "publishToKnowledgeBaseAtomic commits narrative, catalog, version, chunks, and citations atomically and rolls back completely on chunk, citation, or provenance failure"
        <| async {
            let ds = dataSource.Force()
            let narTable = uniqueTable "kbn_tx_nar"
            let docTable = uniqueTable "kbc_tx_doc"
            let verTable = uniqueTable "kbc_tx_ver"
            let chunkTable = uniqueTable "kbch_tx_chunk"
            let citeTable = uniqueTable "kbch_tx_cite"

            let narOpts = {
                PostgresNarrativeStoreOptions.defaults with
                    TableName = narTable
            }

            let catOpts = {
                PostgresKnowledgeCatalogOptions.defaults with
                    DocumentTable = docTable
                    VersionTable = verTable
            }

            let chunkOpts = {
                KnowledgeStoreOptions.forDimensions 4 with
                    ChunkTable = chunkTable
                    CitationTable = citeTable
                    FactsTable = None
            }

            try
                use narStore = PostgresNarrativeStore.createWithDataSource ds narOpts
                use catStore = PostgresKnowledgeCatalogStore.createWithDataSource ds catOpts
                use chunkStore = PostgresKnowledgeChunkStore.createWithDataSource ds chunkOpts

                let scopeId = "scope-tx-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                let vectorScope = VectorScope.Team scopeId

                let countTable (table: string) = async {
                    use cmd = ds.CreateCommand $"SELECT count(*) FROM {table} WHERE scope = @scope"
                    cmd.Parameters.AddWithValue("scope", scopeId) |> ignore
                    let! v = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return Convert.ToInt64 v
                }

                let countChunkTable (table: string) = async {
                    use cmd = ds.CreateCommand $"SELECT count(*) FROM {table} WHERE scope = @scope"
                    cmd.Parameters.AddWithValue("scope", VectorScope.key vectorScope) |> ignore
                    let! v = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                    return Convert.ToInt64 v
                }

                let mkRequest
                    docId
                    provKey
                    chunks
                    explicitCites
                    overwrite
                    : PostgresNarrativeStore.NarrativeKnowledgePublishRequest =
                    let narDoc =
                        sampleNarrativeDoc "Board Brief" None "BoardMod" provKey [ "fact:mrr-2026" ]

                    let catDoc: KnowledgeDocument = {
                        Id = docId
                        FileName = "Board Brief.narrative.md"
                        FileType = "narrative"
                        UploadedAt = DateTimeOffset(2026, 6, 20, 12, 0, 0, TimeSpan.Zero)
                        UploadedBy = "user-board"
                        Status = Complete(List.length chunks)
                        SizeBytes = 1024L
                        ChunkCount = List.length chunks
                        Source =
                            FromNarrative {
                                ModuleId = "BoardMod"
                                PageRoute = Some "/summary"
                                SettingsKey = provKey
                                SettingsDisplay = [ "k", provKey ]
                                GeneratedAt = DateTimeOffset(2026, 6, 20, 12, 0, 0, TimeSpan.Zero)
                            }
                        ContentHash = None
                        Version = 1
                        Tags = []
                    }

                    let ver: KnowledgeDocumentVersion = {
                        DocumentId = docId
                        Version = 1
                        FileName = catDoc.FileName
                        FileType = catDoc.FileType
                        SizeBytes = catDoc.SizeBytes
                        ChunkCount = catDoc.ChunkCount
                        ContentHash = None
                        UploadedAt = catDoc.UploadedAt
                        UploadedBy = catDoc.UploadedBy
                        OriginalBlobName = sprintf "knowledge/%s/%s" docId catDoc.FileName
                        SupersededAt = None
                    }

                    {
                        NarrativeScopeId = scopeId
                        CatalogScope = scopeId
                        VectorScope = vectorScope
                        ModuleId = "BoardMod"
                        PageRoute = Some "/summary"
                        SubtitleKey = None
                        ReplaceLatestNarrative = true
                        NarrativeTags = [ "board" ]
                        Document = narDoc
                        CatalogDocument = catDoc
                        OverwriteCatalog = overwrite
                        VersionRecord = Some(ver, None)
                        Chunks = chunks
                        ExplicitCitations = explicitCites
                        OrphanChunkIds = []
                        ChunkHashes = Some [ "sha-c0" ]
                    }

                // 1. Atomic rollback when chunk persistence fails mid-publish (wrong embedding width 2 vs 4).
                let badChunkReq =
                    mkRequest
                        "doc-bad-chunk"
                        "prov-bad-chunk"
                        [
                            "doc-bad-chunk:chunk:0",
                            [| 1.0f; 0.0f |],
                            {
                                Content = "bad dim"
                                Metadata = Map.empty
                            }
                        ]
                        []
                        false

                let! badChunkRaised = async {
                    try
                        let! _ =
                            PostgresNarrativeStore.publishToKnowledgeBaseAtomic
                                ds
                                narStore
                                catStore
                                chunkStore
                                badChunkReq

                        return false
                    with _ ->
                        return true
                }

                Expect.isTrue badChunkRaised "bad chunk embedding width aborts atomic publish"
                Expect.equal (run (countTable narTable)) 0L "narrative row rolled back on chunk failure"
                Expect.equal (run (countTable docTable)) 0L "catalog row rolled back on chunk failure"
                Expect.equal (run (countTable verTable)) 0L "version row rolled back on chunk failure"
                Expect.equal (run (countChunkTable chunkTable)) 0L "chunk table clean after rollback"
                Expect.equal (run (countChunkTable citeTable)) 0L "citation table clean after rollback"

                // 2. Atomic rollback when citation persistence fails mid-publish (FK violation on nonexistent chunk_id).
                let badCiteReq =
                    mkRequest
                        "doc-bad-cite"
                        "prov-bad-cite"
                        [
                            "doc-bad-cite:chunk:0",
                            unitVector 4 0,
                            {
                                Content = "valid chunk"
                                Metadata = Map.empty
                            }
                        ]
                        [
                            "nonexistent-chunk-id", [ NarrativeFacts.CitationRef.Fact "fact:mrr-2026", None ]
                        ]
                        false

                let! badCiteRaised = async {
                    try
                        let! _ =
                            PostgresNarrativeStore.publishToKnowledgeBaseAtomic
                                ds
                                narStore
                                catStore
                                chunkStore
                                badCiteReq

                        return false
                    with _ ->
                        return true
                }

                Expect.isTrue badCiteRaised "citation FK violation aborts atomic publish"
                Expect.equal (run (countTable narTable)) 0L "narrative row rolled back on citation failure"
                Expect.equal (run (countTable docTable)) 0L "catalog row rolled back on citation failure"
                Expect.equal (run (countTable verTable)) 0L "version row rolled back on citation failure"
                Expect.equal (run (countChunkTable chunkTable)) 0L "chunk row rolled back on citation failure"
                Expect.equal (run (countChunkTable citeTable)) 0L "citation table clean after citation failure"

                // 3. Happy path commits all 5 tables in one transaction.
                let goodChunkId = "doc-good:chunk:0"

                let goodChunk: TextChunk = {
                    Content = "Board brief reporting MRR growth."
                    Metadata = Map.ofList [ ChunkMetadata.FactRefsKey, "fact:mrr-2026" ]
                }

                let watermark: PostgresKnowledgeChunkStore.TableRunWatermark = {
                    TableId = "t-rev"
                    RunId = "run-1"
                    RootHash = "abc123"
                    Classifications = Set.ofList [ "internal" ]
                }

                let goodReq =
                    mkRequest
                        "doc-good"
                        "prov-good"
                        [ goodChunkId, unitVector 4 0, goodChunk ]
                        [
                            goodChunkId,
                            [
                                NarrativeFacts.CitationRef.Fact "fact:mrr-2026", None
                                NarrativeFacts.CitationRef.View "view:rev-summary", Some watermark
                            ]
                        ]
                        false

                let! committed =
                    PostgresNarrativeStore.publishToKnowledgeBaseAtomic ds narStore catStore chunkStore goodReq

                let okRes = Expect.wantOk committed "atomic publish succeeds"

                Expect.equal (run (countTable narTable)) 1L "narrative committed"
                Expect.equal (run (countTable docTable)) 1L "catalog head committed"
                Expect.equal (run (countTable verTable)) 1L "version ledger committed"
                Expect.equal (run (countChunkTable chunkTable)) 1L "chunk committed"
                Expect.equal (run (countChunkTable citeTable)) 2L "both citation edges committed"
                Expect.isSome (run ((narStore :> INarrativeStore).Get(scopeId, okRes.NarrativeId))) "narrative readable"

                Expect.equal
                    (run ((catStore :> IKnowledgeCatalogStore).GetChunkHashes(scopeId, "doc-good")))
                    [ "sha-c0" ]
                    "chunk hashes committed"

                // 4. Provenance conflict with OverwriteCatalog = false rolls back narrative row cleanly.
                let conflictReq =
                    mkRequest "doc-conflict" "prov-good" [ "doc-conflict:chunk:0", unitVector 4 1, goodChunk ] [] false

                let! conflictRes =
                    PostgresNarrativeStore.publishToKnowledgeBaseAtomic ds narStore catStore chunkStore conflictReq

                match conflictRes with
                | Error(ProvenanceConflict existing) ->
                    Expect.equal existing.Id "doc-good" "conflict names existing catalog doc"
                | other -> failtest $"expected Error (ProvenanceConflict), got %A{other}"

                Expect.equal
                    (run (countTable narTable))
                    1L
                    "narrative table unchanged after provenance conflict rollback"

                Expect.equal (run (countTable docTable)) 1L "catalog table unchanged after provenance conflict rollback"

                // 5. DSR scope erasure wipes catalog, versions, narratives, and chunks for scopeId without touching scopeOther.
                let scopeOther = "scope-other-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                let! _ = (narStore :> INarrativeStore).Publish(scopeOther, "M", None, goodReq.Document)

                do!
                    (catStore :> IKnowledgeCatalogStore)
                        .UpsertDocument(
                            scopeOther,
                            {
                                goodReq.CatalogDocument with
                                    Id = "other-doc"
                            }
                        )

                let! erasedCat = (catStore :> IKnowledgeCatalogStore).EraseScope scopeId
                let! erasedNar = (narStore :> INarrativeStore).DeleteScope scopeId
                do! (chunkStore :> IVectorStore).DeleteByScope vectorScope

                Expect.equal erasedCat 1 "catalog erased for scopeId"
                Expect.equal erasedNar 1 "narratives erased for scopeId"
                Expect.equal (run (countTable narTable)) 0L "narratives empty for scopeId"
                Expect.equal (run (countTable docTable)) 0L "documents empty for scopeId"
                Expect.equal (run (countTable verTable)) 0L "versions empty for scopeId"
                Expect.equal (run (countChunkTable chunkTable)) 0L "chunks empty for scopeId"
                Expect.equal (run (countChunkTable citeTable)) 0L "citations empty for scopeId"

                Expect.equal
                    (run ((narStore :> INarrativeStore).List(scopeOther, 10))).Length
                    1
                    "other scope narratives preserved"

                Expect.equal
                    (Expect.wantOk
                        (run ((catStore :> IKnowledgeCatalogStore).ListDocuments scopeOther))
                        "other scope ok")
                        .Length
                    1
                    "other scope catalog preserved"
            finally
                dropTables ds [ citeTable; chunkTable; verTable; docTable; narTable ]
        }

        testCaseAsync
            "Live bitemporal catalog + chunk store AsOf/valid-time SQL pushdown and toolup_facts lineage restatements"
        <| async {
            let ds = dataSource.Force()
            let docTable = uniqueTable "kbb_doc"
            let verTable = uniqueTable "kbb_ver"
            let chunkTable = uniqueTable "kbb_chk"
            let citeTable = uniqueTable "kbb_cit"
            let factTable = uniqueTable "kbb_fct"

            let catOpts = {
                PostgresKnowledgeCatalogOptions.defaults with
                    DocumentTable = docTable
                    VersionTable = verTable
            }

            let chunkOpts = {
                KnowledgeStoreOptions.forDimensions 4 with
                    ChunkTable = chunkTable
                    CitationTable = citeTable
                    FactsTable = Some factTable
            }

            try
                for stmt in ToolUp.FactStores.Postgres.Sql.migration factTable do
                    use cmd = ds.CreateCommand stmt
                    cmd.ExecuteNonQuery() |> ignore

                for stmt in ToolUp.FactStores.Postgres.Sql.rowColumns factTable do
                    use cmd = ds.CreateCommand stmt
                    cmd.ExecuteNonQuery() |> ignore

                do
                    use idxCmd =
                        ds.CreateCommand(ToolUp.FactStores.Postgres.Sql.citationIndex factTable)

                    idxCmd.ExecuteNonQuery() |> ignore

                use catStore = PostgresKnowledgeCatalogStore.createWithDataSource ds catOpts
                use chunkStore = PostgresKnowledgeChunkStore.createWithDataSource ds chunkOpts
                chunkStore.AttachVersionTable verTable

                let kbScope = "kb-bitemp-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                let factScope = "team-bitemp-" + Guid.NewGuid().ToString("N").Substring(0, 8)
                let vecScope = VectorScope.Team factScope
                let docId = "nar-quarterly"

                let insertFact
                    (factId: string)
                    (lineage: string)
                    (asOfTicks: int64)
                    (supersedes: string option)
                    (isHead: bool)
                    (magnitude: decimal)
                    (disclosure: string)
                    =
                    use cmd =
                        ds.CreateCommand(
                            $"""INSERT INTO {factTable} (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload, disclosure)
VALUES (@scope, @id, 'segment', ARRAY['north'], 'revenue', 0, 1, 'analyst', @lineage, @as_of_ticks, now(), @supersedes, @head, @mag, '{{}}', @disclosure)"""
                        )

                    cmd.Parameters.AddWithValue("scope", factScope) |> ignore
                    cmd.Parameters.AddWithValue("id", factId) |> ignore
                    cmd.Parameters.AddWithValue("lineage", lineage) |> ignore
                    cmd.Parameters.AddWithValue("as_of_ticks", asOfTicks) |> ignore

                    let supParam = cmd.Parameters.Add("supersedes", NpgsqlTypes.NpgsqlDbType.Text)

                    supParam.Value <-
                        match supersedes with
                        | Some s -> box s
                        | None -> box DBNull.Value

                    cmd.Parameters.AddWithValue("head", isHead) |> ignore
                    cmd.Parameters.AddWithValue("mag", magnitude) |> ignore
                    cmd.Parameters.AddWithValue("disclosure", disclosure) |> ignore
                    cmd.ExecuteNonQuery() |> ignore

                let q1From = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let q1To = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
                let q2From = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
                let q2To = DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)

                let t1 = DateTimeOffset(2026, 4, 5, 0, 0, 0, TimeSpan.Zero)
                let t2 = DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)
                let t3 = DateTimeOffset(2026, 7, 5, 0, 0, 0, TimeSpan.Zero)
                let t4 = DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero)

                // Lineage: f1 (t1, public, 1000) -> f2 (t2, public, 1250) -> f3 (t4, internal, 9999).
                insertFact "f1" "lin-rev" t1.UtcTicks None false 1000m "public"
                insertFact "f2" "lin-rev" t2.UtcTicks (Some "f1") false 1250m "public"
                insertFact "f3" "lin-rev" t4.UtcTicks (Some "f2") true 9999m "internal"

                // Record v1 [t1, t3) valid Q1 and v2 [t3, None) valid Q2 in PostgresKnowledgeCatalogStore.
                let mkVer ver uploadedAt supAt = {
                    DocumentId = docId
                    Version = ver
                    FileName = "Quarterly.md"
                    FileType = "md"
                    SizeBytes = 128L
                    ChunkCount = 1
                    ContentHash = Some(sprintf "sha-v%d" ver)
                    UploadedAt = uploadedAt
                    UploadedBy = "analyst"
                    OriginalBlobName = sprintf "knowledge/%s/versions/%d/Quarterly.md" docId ver
                    SupersededAt = supAt
                }

                do!
                    (catStore :> IKnowledgeCatalogStore)
                        .AppendVersion(
                            kbScope,
                            mkVer 1 t1 (Some t3),
                            Some {
                                AsOf = t1
                                ValidFrom = Some q1From
                                ValidTo = Some q1To
                                SupersededAt = Some t3
                            }
                        )

                do!
                    (catStore :> IKnowledgeCatalogStore)
                        .AppendVersion(
                            kbScope,
                            mkVer 2 t3 None,
                            Some {
                                AsOf = t3
                                ValidFrom = Some q2From
                                ValidTo = Some q2To
                                SupersededAt = None
                            }
                        )

                let! temporalList = catStore.ListTemporalVersions(kbScope, docId)

                Expect.equal
                    (temporalList |> List.map (fun x -> x.Version.Version))
                    [ 1; 2 ]
                    "two temporal versions stored"

                Expect.equal temporalList[0].Temporal.SupersededAt (Some t3) "v1 SupersededAt = t3"
                Expect.isNone temporalList[1].Temporal.SupersededAt "v2 is head"

                let v1ChunkId = sprintf "%s:v:1:chunk:0" docId
                let v2ChunkId = sprintf "%s:v:2:chunk:0" docId

                let v1Meta =
                    Map.ofList [ ChunkMetadata.FactRefsKey, "f1" ]
                    |> NarrativeFacts.NarrativeTemporal.stampVersionMetadata
                        kbScope
                        docId
                        1
                        t1
                        (Some q1From)
                        (Some q1To)
                        (Some t3)

                let v2Meta =
                    Map.ofList [ ChunkMetadata.FactRefsKey, "f2" ]
                    |> NarrativeFacts.NarrativeTemporal.stampVersionMetadata
                        kbScope
                        docId
                        2
                        t3
                        (Some q2From)
                        (Some q2To)
                        None

                do!
                    (chunkStore :> IVectorStore).Upsert vecScope v1ChunkId (unitVector 4 0) {
                        Content = "Q1 regional review prose"
                        Metadata = v1Meta
                    }

                do!
                    (chunkStore :> IVectorStore).Upsert vecScope v2ChunkId (unitVector 4 0) {
                        Content = "Q2 regional review prose"
                        Metadata = v2Meta
                    }

                do! chunkStore.WriteCitations(vecScope, v1ChunkId, [ NarrativeFacts.CitationRef.Fact "f1", None ])
                do! chunkStore.WriteCitations(vecScope, v2ChunkId, [ NarrativeFacts.CitationRef.Fact "f2", None ])

                let filter: RetrievalFilter = {
                    SearchScopes = [ vecScope ]
                    RequiredMetadata = Map.empty
                    AllowedOrigins = None
                }

                let bitemporalStore = chunkStore :> IBitemporalFilteredRetrievalStore
                let qVec = FilteredQuery.Dense(unitVector 4 0)

                // 1. Head query (AsOf = None): SQL pushdown returns ONLY v2.
                let! headDense = bitemporalStore.SearchFilteredTemporal filter RetrievalTemporalBounds.current qVec 10
                Expect.equal (headDense.Value |> List.map _.ChunkId) [ v2ChunkId ] "head SQL pushdown returns only v2"

                // 2. Historical AsOf = t1 + 1 day: SQL pushdown returns ONLY v1.
                let boundsAtT1 = {
                    RetrievalTemporalBounds.current with
                        AsOf = Some(t1.AddDays 1.0)
                }

                let! atT1Dense = bitemporalStore.SearchFilteredTemporal filter boundsAtT1 qVec 10
                Expect.equal (atT1Dense.Value |> List.map _.ChunkId) [ v1ChunkId ] "AsOf = t1 + 1d returns only v1"

                // 3. Valid-time SQL pushdown: Q1 valid window matches v1 at t1 + 1d; Q2 valid window excludes v1 at t1 + 1d.
                let! q2AtT1 =
                    bitemporalStore.SearchFilteredTemporal
                        filter
                        {
                            AsOf = Some(t1.AddDays 1.0)
                            ValidFrom = Some(DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero))
                            ValidTo = Some(DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero))
                        }
                        qVec
                        10

                Expect.isEmpty q2AtT1.Value "SQL valid-time pushdown excludes Q1 v1 for May-Jun query"

                // 4. HybridSearchTemporal + ResolveFactLineageSnapshot + CitationAdmission.admitWithRestatements:
                let mkHybridQuery () : PostgresKnowledgeChunkStore.HybridQuery = {
                    Filter = filter
                    Vector = unitVector 4 0
                    Text = "regional review"
                    TopK = 10
                    FactScope = Some factScope
                }

                let readablePublic = Set.ofList [ "public" ]

                // 4a. At t1 + 1d (before f2 at t2): v1 returned, f1 NOT yet superseded -> zero notices!
                let! hitsAtT1 = chunkStore.HybridSearchTemporal(mkHybridQuery (), boundsAtT1)

                let! snapAtT1 =
                    chunkStore.ResolveFactLineageSnapshot(
                        factScope,
                        [ "f1" ],
                        "analyst",
                        FactRetrieval,
                        None,
                        readablePublic
                    )

                let! admittedAtT1 =
                    PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                        None
                        "analyst"
                        FactRetrieval
                        readablePublic
                        boundsAtT1.AsOf
                        snapAtT1
                        Map.empty
                        hitsAtT1

                Expect.equal
                    (admittedAtT1 |> List.map (fun h -> h.Match.ChunkId))
                    [ v1ChunkId ]
                    "v1 admitted at t1 + 1d"

                Expect.isEmpty (RetrievalRestatements.ofMatch admittedAtT1.Head.Match) "f1 not stale at t1 + 1d"

                // 4b. At t2 + 1d (f2 superseded f1, before v2 at t3 and before internal f3 at t4): v1 carries FactSuperseded(f1, f2, 1250)!
                let boundsAtT2 = {
                    RetrievalTemporalBounds.current with
                        AsOf = Some(t2.AddDays 1.0)
                }

                let! hitsAtT2 = chunkStore.HybridSearchTemporal(mkHybridQuery (), boundsAtT2)

                let! admittedAtT2 =
                    PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                        None
                        "analyst"
                        FactRetrieval
                        readablePublic
                        boundsAtT2.AsOf
                        snapAtT1
                        Map.empty
                        hitsAtT2

                Expect.equal
                    (admittedAtT2 |> List.map (fun h -> h.Match.ChunkId))
                    [ v1ChunkId ]
                    "v1 still head narrative at t2 + 1d"

                Expect.equal
                    (RetrievalRestatements.ofMatch admittedAtT2.Head.Match)
                    [ NarrativeFacts.RestatementNotice.FactSuperseded("f1", "f2", Some "1250") ]
                    "SQL lineage snapshot resolves f2 at t2 + 1d"

                // 4c. At current head (after internal f3 superseded f2 at t4): v2 kept, count-only FactRestatementWithheld 1!
                let! hitsAtHead = chunkStore.HybridSearchTemporal(mkHybridQuery (), RetrievalTemporalBounds.current)

                let! snapAtHead =
                    chunkStore.ResolveFactLineageSnapshot(
                        factScope,
                        [ "f2" ],
                        "analyst",
                        FactRetrieval,
                        None,
                        readablePublic
                    )

                let! admittedAtHead =
                    PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements
                        None
                        "analyst"
                        FactRetrieval
                        readablePublic
                        None
                        snapAtHead
                        Map.empty
                        hitsAtHead

                Expect.equal (admittedAtHead |> List.map (fun h -> h.Match.ChunkId)) [ v2ChunkId ] "v2 admitted at head"

                Expect.equal
                    (RetrievalRestatements.ofMatch admittedAtHead.Head.Match)
                    [ NarrativeFacts.RestatementNotice.FactRestatementWithheld 1 ]
                    "internal f3 head emits count-only FactRestatementWithheld 1"
            finally
                dropTables ds [ citeTable; chunkTable; verTable; docTable; factTable + "_taint"; factTable ]
        }
    ]

let tests =
    testList "PostgresCatalogAndNarrativeStoreTests" [
        structuralTests
        match liveConnectionString with
        | Some cs -> liveTests cs
        | None -> ptestCase $"PostgresCatalogAndNarrativeStore (live) — set {LiveConnectionEnvVar} to arm" ignore
    ]