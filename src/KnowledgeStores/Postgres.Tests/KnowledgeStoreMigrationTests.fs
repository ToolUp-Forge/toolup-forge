// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Structural and live PostgreSQL tests for `KnowledgeStoreMigration` and the
/// `kb-migrate` operator task.
///
/// The structural tests run with no database; the live arm reads
/// `TOOLUP_PGVECTOR_CONNECTION_STRING` and is `Pending` without it.
module ToolUp.KnowledgeStores.Postgres.Tests.KnowledgeStoreMigrationTests

open System
open System.Globalization
open System.Text
open Expecto
open Microsoft.Extensions.DependencyInjection
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeCatalogStore
open ToolUp.KnowledgeStores.Postgres.PostgresNarrativeStore
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoresCompose
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreMigration

// ── Structural tests (no database) ───────────────────────────────────

let private structuralTests =
    testList "structural" [
        testCase "default migration options validate and reject unsafe identifiers or invalid bounds" (fun _ ->
            Expect.isEmpty (KnowledgeStoreMigrationOptions.validate KnowledgeStoreMigrationOptions.defaults) "defaults"

            Expect.isNonEmpty
                (KnowledgeStoreMigrationOptions.validate {
                    KnowledgeStoreMigrationOptions.defaults with
                        PageSize = 0
                })
                "zero page size"

            Expect.isNonEmpty
                (KnowledgeStoreMigrationOptions.validate {
                    KnowledgeStoreMigrationOptions.defaults with
                        MaxScopeChunks = 0
                })
                "zero max chunks"

            Expect.isNonEmpty
                (KnowledgeStoreMigrationOptions.validate {
                    KnowledgeStoreMigrationOptions.defaults with
                        LegacyVectorTable = Some "bad; DROP TABLE x"
                })
                "unsafe legacy vector table"

            Expect.isNonEmpty
                (KnowledgeStoreMigrationOptions.validate {
                    KnowledgeStoreMigrationOptions.defaults with
                        LegacyFullTextTable = Some "123_invalid"
                })
                "unsafe legacy fulltext table"

            Expect.isNonEmpty
                (KnowledgeStoreMigrationOptions.validate {
                    KnowledgeStoreMigrationOptions.defaults with
                        TargetMaintenanceWorkMemMb = Some 0
                })
                "zero maintenance_work_mem")

        testCase
            "S0-5 maintenance_work_mem sizing scales from ~3.8 KB per halfvec(1536) row and detects spill"
            (fun _ ->
                let spillPosture =
                    MaintenanceWorkMemSizing.assess "1536MB" EmbeddingStorage.Halfvec 1536 427_891

                Expect.equal spillPosture.CurrentMb (Some 1536) "parsed 1536MB"
                Expect.isGreaterThan spillPosture.RecommendedMb 1536 "427,891 halfvec(1536) rows need > 1536 MB"
                Expect.isTrue spillPosture.WillSpill "1536MB spills past 427,891 rows"

                Expect.stringContains
                    spillPosture.Guidance
                    "SET maintenance_work_mem"
                    "includes actionable SQL guidance"

                let fitPosture =
                    MaintenanceWorkMemSizing.assess "2GB" EmbeddingStorage.Halfvec 1536 427_891

                Expect.equal fitPosture.CurrentMb (Some 2048) "parsed 2GB as 2048 MB"
                Expect.isFalse fitPosture.WillSpill "2GB fits 427,891 halfvec(1536) rows in RAM"

                let vecMb =
                    MaintenanceWorkMemSizing.recommendedMb EmbeddingStorage.Vector 1536 427_891

                Expect.isGreaterThan vecMb spillPosture.RecommendedMb "vector(1536) needs more RAM than halfvec(1536)"

                Expect.equal (MaintenanceWorkMemSizing.parsePostgresMemoryMb "65536kB") (Some 64) "kB parsing"
                Expect.equal (MaintenanceWorkMemSizing.parsePostgresMemoryMb "64MB") (Some 64) "MB parsing"
                Expect.equal (MaintenanceWorkMemSizing.parsePostgresMemoryMb "4GB") (Some 4096) "GB parsing"
                Expect.equal (MaintenanceWorkMemSizing.parsePostgresMemoryMb "not-a-size") None "invalid string")

        testCase
            "schema mode and embedding storage setting readers parse tokens case-insensitively and refuse unknown"
            (fun _ ->
                Expect.equal (KnowledgeSchemaMode.select None VerifyOnly) (Ok VerifyOnly) "unset keeps composed"

                Expect.equal
                    (KnowledgeSchemaMode.select (Some "AUTO-MIGRATE") VerifyOnly)
                    (Ok AutoMigrate)
                    "auto-migrate"

                Expect.equal
                    (KnowledgeSchemaMode.select (Some "Verify-Only") AutoMigrate)
                    (Ok VerifyOnly)
                    "verify-only"

                Expect.isError (KnowledgeSchemaMode.select (Some "drop-all") AutoMigrate) "unknown schema mode refused"

                Expect.equal
                    (KnowledgeStoreSettings.selectEmbeddingStorage None EmbeddingStorage.Vector)
                    (Ok EmbeddingStorage.Vector)
                    "unset keeps composed storage"

                Expect.equal
                    (KnowledgeStoreSettings.selectEmbeddingStorage (Some "HALFVEC") EmbeddingStorage.Vector)
                    (Ok EmbeddingStorage.Halfvec)
                    "halfvec"

                Expect.equal
                    (KnowledgeStoreSettings.selectEmbeddingStorage (Some "Vector") EmbeddingStorage.Halfvec)
                    (Ok EmbeddingStorage.Vector)
                    "vector"

                Expect.isError
                    (KnowledgeStoreSettings.selectEmbeddingStorage (Some "int8") EmbeddingStorage.Halfvec)
                    "unknown embedding storage refused")

        testCase "kb-migrate task parser accepts valid modes and refuses contradictions or credential flags" (fun _ ->
            match KbMigrateTask.parse [ "--scope"; "team-a"; "--scope"; "team-b"; "--dry-run" ] with
            | Ok req ->
                Expect.equal req.Mode KbMigrateMode.DryRun "dry run"
                Expect.equal req.Scopes (KbMigrateScopes.Named [ "team-a"; "team-b" ]) "scopes in order"
            | Error e -> failtest e

            match KbMigrateTask.parse [ "--all-scopes"; "--verify"; "--skip-legacy-tables" ] with
            | Ok req ->
                Expect.equal req.Mode KbMigrateMode.Verify "verify"
                Expect.equal req.Scopes KbMigrateScopes.All "all scopes"
                Expect.equal req.Options.LegacyVectorTable None "legacy vector skipped"
                Expect.equal req.Options.LegacyFullTextTable None "legacy fulltext skipped"
            | Error e -> failtest e

            Expect.isError (KbMigrateTask.parse [ "--dry-run" ]) "no scope"
            Expect.isError (KbMigrateTask.parse [ "--scope"; "a"; "--all-scopes" ]) "named and all exclusive"

            Expect.isError
                (KbMigrateTask.parse [ "--scope"; "a"; "--dry-run"; "--verify" ])
                "dry-run and verify exclusive"

            Expect.isError
                (KbMigrateTask.parse [ "--scope"; "a"; "--connection-string"; "Host=x" ])
                "no connection-string flag"

            Expect.isError (KbMigrateTask.parse [ "--scope"; "a"; "--password"; "secret" ]) "no password flag")

        testCase "withKbMigrateTask registers kb-migrate as a StartupModes.OperatorTask" (fun _ ->
            let app = ServerApp.empty |> KnowledgeStoreMigrationCompose.withKbMigrateTask
            let services = ServiceCollection() :> IServiceCollection

            let registered =
                match ServerApp.serviceConfig app with
                | Some register -> register services
                | None -> services

            use provider = registered.BuildServiceProvider()

            let names =
                provider.GetServices<StartupModes.OperatorTask>()
                |> Seq.map _.Name
                |> List.ofSeq

            Expect.equal names [ KbMigrateTask.Name ] "kb-migrate registered")

        testCase "every migration SQL statement over a scope binds @scope" (fun _ ->
            let opts = KnowledgeStoreOptions.forDimensions 8
            let catOpts = PostgresKnowledgeCatalogOptions.defaults
            let narOpts = PostgresNarrativeStoreOptions.defaults

            for sql in MigrationSql.scopeBoundStatements opts catOpts narOpts do
                Expect.isTrue (sql.Contains "@scope") (sprintf "expected @scope in: %s" sql))
    ]

// ── Live PostgreSQL migration tests ──────────────────────────────────

let private vectorLiteral (v: float32 array) =
    let body =
        v
        |> Array.map (fun x -> x.ToString("R", CultureInfo.InvariantCulture))
        |> String.concat ","

    "[" + body + "]"

let private makeVector (dims: int) (seed: int) =
    Array.init dims (fun i ->
        let angle = float (seed * 7 + i * 3 + 1)
        float32 (Math.Sin angle))

let private makeNarrative (title: string) (factId: string) : NarrativeDocument = {
    Title = title
    Subtitle = Some "Quarterly"
    Sections = [
        {
            Id = "sec-1"
            Heading = "Summary"
            Subheading = None
            Elements = [
                Paragraph [
                    InlineSpan.Text "Revenue grew solidly "
                    InlineSpan.Metric("Revenue", "125", Some factId)
                ]
            ]
        }
    ]
    Provenance =
        Some {
            ModuleId = "finance"
            PageRoute = Some "/summary"
            GeneratedAt = DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)
            SettingsKey = "q4-summary"
            SettingsDisplay = [ "quarter", "q4" ]
        }
    Lang = None
    CanonicalUrl = None
}

type private LiveFixture = {
    DataSource: NpgsqlDataSource
    Prefix: string
    ChunkTable: string
    CitationTable: string
    DocumentTable: string
    VersionTable: string
    NarrativeTable: string
    LegacyVectorTable: string
    LegacyFullTextTable: string
    ChunkStore: PostgresKnowledgeChunkStore
    CatalogStore: PostgresKnowledgeCatalogStore
    NarrativeStore: PostgresNarrativeStore
    Target: KnowledgeStoreMigrationTarget
    Options: KnowledgeStoreMigrationOptions
} with

    interface IDisposable with
        member this.Dispose() =
            try
                use conn = this.DataSource.OpenConnection()

                let drops = [
                    $"DROP TABLE IF EXISTS {this.ChunkTable}_migration CASCADE"
                    $"DROP TABLE IF EXISTS {this.CitationTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.ChunkTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.VersionTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.DocumentTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.NarrativeTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.LegacyVectorTable} CASCADE"
                    $"DROP TABLE IF EXISTS {this.LegacyFullTextTable} CASCADE"
                ]

                for sql in drops do
                    use cmd = new NpgsqlCommand(sql, conn)
                    cmd.ExecuteNonQuery() |> ignore
            with _ ->
                ()

            (this.ChunkStore :> IDisposable).Dispose()
            (this.CatalogStore :> IDisposable).Dispose()
            (this.NarrativeStore :> IDisposable).Dispose()
            this.DataSource.Dispose()

let private createLiveFixture (connStr: string) (tag: string) (dims: int) : LiveFixture =
    let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
    let prefix = sprintf "kb_mig_%s_%s" tag suffix
    let dataSource = NpgsqlDataSource.Create connStr

    let chunkOpts = {
        KnowledgeStoreOptions.forDimensions dims with
            ChunkTable = prefix + "_chunk"
            CitationTable = prefix + "_cite"
            FactsTable = None
            CollectionKey = Some "collection"
    }

    let catalogOpts = {
        PostgresKnowledgeCatalogOptions.defaults with
            DocumentTable = prefix + "_doc"
            VersionTable = prefix + "_ver"
    }

    let narrativeOpts = {
        PostgresNarrativeStoreOptions.defaults with
            TableName = prefix + "_nar"
    }

    let legacyVec = prefix + "_legacy_vec"
    let legacyFt = prefix + "_legacy_ft"

    let chunkStore =
        PostgresKnowledgeChunkStore.createWithDataSource dataSource chunkOpts

    let catalogStore =
        PostgresKnowledgeCatalogStore.createWithDataSource dataSource catalogOpts

    let narrativeStore =
        PostgresNarrativeStore.createWithDataSource dataSource narrativeOpts

    // Provision legacy split-Postgres tables matching PgvectorVectorStore and PostgresFullTextIndex schemas.
    use conn = dataSource.OpenConnection()

    let legacyDdl = [
        $"""CREATE TABLE IF NOT EXISTS {legacyVec} (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    content text NOT NULL,
    metadata jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    embedding vector({dims}) NOT NULL,
    deleted_at timestamptz NULL,
    PRIMARY KEY (scope, chunk_id)
)"""
        $"""CREATE TABLE IF NOT EXISTS {legacyFt} (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    content text NOT NULL,
    metadata jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    ts_config text NOT NULL,
    tsv tsvector NOT NULL,
    deleted_at timestamptz NULL,
    PRIMARY KEY (scope, chunk_id)
)"""
    ]

    for sql in legacyDdl do
        use cmd = new NpgsqlCommand(sql, conn)
        cmd.ExecuteNonQuery() |> ignore

    {
        DataSource = dataSource
        Prefix = prefix
        ChunkTable = chunkOpts.ChunkTable
        CitationTable = chunkOpts.CitationTable
        DocumentTable = catalogOpts.DocumentTable
        VersionTable = catalogOpts.VersionTable
        NarrativeTable = narrativeOpts.TableName
        LegacyVectorTable = legacyVec
        LegacyFullTextTable = legacyFt
        ChunkStore = chunkStore
        CatalogStore = catalogStore
        NarrativeStore = narrativeStore
        Target = KnowledgeStoreMigrationTarget.ofStores dataSource chunkStore catalogStore narrativeStore
        Options = {
            KnowledgeStoreMigrationOptions.defaults with
                PageSize = 2
                LegacyVectorTable = Some legacyVec
                LegacyFullTextTable = Some legacyFt
        }
    }

let private seedScope (fixture: LiveFixture) (blobStorage: IBlobStorage) (scope: string) (dims: int) (seedOffset: int) = async {
    let doc1Id = sprintf "doc-%s-1" scope
    let doc2Id = sprintf "doc-%s-2" scope
    let rawBlobPath = sprintf "knowledge/%s/policy.pdf" doc1Id
    let rawBytes = Encoding.UTF8.GetBytes("ORIGINAL-PDF-BYTES-" + scope)

    match! blobStorage.Upload(scope, rawBlobPath, rawBytes) with
    | Ok _ -> ()
    | Error e -> failtestf "failed to upload raw original blob: %s" e

    let doc1: KnowledgeDocument = {
        Id = doc1Id
        FileName = "policy.pdf"
        FileType = "application/pdf"
        UploadedAt = DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero)
        UploadedBy = "operator@example.test"
        Status = Complete 3
        SizeBytes = int64 rawBytes.Length
        ChunkCount = 3
        Source = UploadedFile
        ContentHash = Some(Sha256.hexOfUtf8 ("policy-" + scope))
        Version = 2
        Tags = [ "policy"; "q4" ]
    }

    let doc2: KnowledgeDocument = {
        Id = doc2Id
        FileName = "summary.md"
        FileType = "text/markdown"
        UploadedAt = DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero)
        UploadedBy = "operator@example.test"
        Status = Complete 2
        SizeBytes = 512L
        ChunkCount = 2
        Source = SharedTypes.KnowledgeSource.UploadedFile
        ContentHash = Some(Sha256.hexOfUtf8 ("summary-" + scope))
        Version = 1
        Tags = [ "briefing" ]
    }

    do! saveIndex blobStorage scope [ doc1; doc2 ]

    let ver1: KnowledgeDocumentVersion = {
        DocumentId = doc1Id
        Version = 1
        FileName = "policy.pdf"
        FileType = "application/pdf"
        SizeBytes = 100L
        ChunkCount = 2
        ContentHash = Some(Sha256.hexOfUtf8 ("policy-v1-" + scope))
        UploadedAt = DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero)
        UploadedBy = "operator@example.test"
        OriginalBlobName = versionedOriginalBlobName doc1Id 1 "policy.pdf"
        SupersededAt = Some(DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero))
    }

    do! appendVersion blobStorage scope ver1

    do! saveChunkHashes blobStorage scope doc1Id [ "h-0"; "h-1"; "h-2" ]
    do! saveChunkHashes blobStorage scope doc2Id [ "h-a"; "h-b" ]

    // Seed blob narratives via PersistentNarrativeStore.
    let blobNarratives =
        ToolUp.Platform.Compose.PersistentNarrativeStore.PersistentNarrativeStore(blobStorage) :> INarrativeStore

    let factRef = sprintf "f-%s-001" scope

    let! narId =
        blobNarratives.PublishTagged(
            scope,
            "finance",
            Some "/summary",
            makeNarrative ("Q4 " + scope) factRef,
            [ "finance"; "q4" ]
        )

    // Seed split-Postgres vector + full-text tables using VectorScope key.
    let vecScopeKey = MigrationScopeMapping.vectorScopeKey scope
    use! conn = fixture.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

    // 4 live vector+fulltext chunks + 1 fulltext-only chunk = 5 chunks across 3 pages (PageSize = 2).
    for i in 0..3 do
        let chunkId = sprintf "%s:chunk:%d" doc1Id i
        let content = sprintf "Migrated chunk %d for %s discussing policy revenue" i scope

        let meta =
            if i = 0 then
                let encodedRefs =
                    NarrativeFacts.CitationRef.encodeMetadata [
                        NarrativeFacts.CitationRef.Fact factRef
                        NarrativeFacts.CitationRef.View "rev_v1"
                    ]

                sprintf """{"_origin":"Document","collection":"policies","_factRefs":"%s"}""" encodedRefs
            else
                """{"_origin":"Document","collection":"policies"}"""

        let emb = vectorLiteral (makeVector dims (seedOffset + i))

        use vCmd =
            new NpgsqlCommand(
                $"INSERT INTO {fixture.LegacyVectorTable} (scope, chunk_id, content, metadata, embedding, deleted_at) VALUES (@scope, @id, @content, @meta::jsonb, @emb::vector, NULL)",
                conn
            )

        vCmd.Parameters.AddWithValue("scope", vecScopeKey) |> ignore
        vCmd.Parameters.AddWithValue("id", chunkId) |> ignore
        vCmd.Parameters.AddWithValue("content", content) |> ignore
        vCmd.Parameters.AddWithValue("meta", meta) |> ignore
        vCmd.Parameters.AddWithValue("emb", emb) |> ignore
        let! _ = vCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

        use fCmd =
            new NpgsqlCommand(
                $"INSERT INTO {fixture.LegacyFullTextTable} (scope, chunk_id, content, metadata, ts_config, tsv, deleted_at) VALUES (@scope, @id, @content, @meta::jsonb, 'english', to_tsvector('english', @content), NULL)",
                conn
            )

        fCmd.Parameters.AddWithValue("scope", vecScopeKey) |> ignore
        fCmd.Parameters.AddWithValue("id", chunkId) |> ignore
        fCmd.Parameters.AddWithValue("content", content) |> ignore
        fCmd.Parameters.AddWithValue("meta", meta) |> ignore
        let! _ = fCmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        ()

    // One fulltext-only chunk (NULL embedding) to prove split-table union.
    let ftOnlyId = sprintf "%s:chunk:0" doc2Id
    let ftOnlyContent = sprintf "Fulltext-only briefing note for %s" scope

    use ftCmd =
        new NpgsqlCommand(
            $"INSERT INTO {fixture.LegacyFullTextTable} (scope, chunk_id, content, metadata, ts_config, tsv, deleted_at) VALUES (@scope, @id, @content, @meta::jsonb, 'english', to_tsvector('english', @content), NULL)",
            conn
        )

    ftCmd.Parameters.AddWithValue("scope", vecScopeKey) |> ignore
    ftCmd.Parameters.AddWithValue("id", ftOnlyId) |> ignore
    ftCmd.Parameters.AddWithValue("content", ftOnlyContent) |> ignore
    ftCmd.Parameters.AddWithValue("meta", """{"_origin":"Note"}""") |> ignore
    let! _ = ftCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

    return doc1Id, doc2Id, narId, rawBlobPath, rawBytes
}

let private countRows (ds: NpgsqlDataSource) (table: string) (scope: string) = async {
    use cmd = ds.CreateCommand($"SELECT count(*) FROM {table} WHERE scope = @scope")
    cmd.Parameters.AddWithValue("scope", scope) |> ignore
    let! v = cmd.ExecuteScalarAsync() |> Async.AwaitTask
    return Convert.ToInt64 v
}

let private liveTests (connStr: string) =
    testList "live" [
        testCaseAsync "dry-run writes nothing, reports source counts and S0-5 maintenance_work_mem posture"
        <| async {
            use fixture = createLiveFixture connStr "dry" 8
            let blob = InMemoryBlobStorage() :> IBlobStorage
            let scope = "team-dry1"
            let! _ = seedScope fixture blob scope 8 10

            let! report = KnowledgeStoreMigration.preview blob fixture.Target fixture.Options [ scope ]
            Expect.isTrue report.Passed "dry run passes"
            Expect.equal (KnowledgeStoreMigration.exitCode report) 0 "exit 0"

            let s = report.Scopes.Head
            Expect.equal s.Outcome KnowledgeScopeMigrationOutcome.WouldMigrate "would migrate"
            Expect.equal s.SourceDocuments 2 "2 source documents"
            Expect.equal s.SourceVersions 1 "1 source version"
            Expect.equal s.SourceNarratives 1 "1 source narrative"
            Expect.equal s.SourceChunks 5 "5 merged source chunks (4 vector+ft + 1 ft-only)"
            Expect.equal s.SourceCitations 2 "2 citations on chunk 0"
            Expect.isNone s.AuditId "dry run emits no audit record"

            Expect.isGreaterThanOrEqual
                s.MaintenanceWorkMem.RecommendedMb
                64
                "recommended maintenance_work_mem >= 64 MB"

            let vecScope = MigrationScopeMapping.vectorScopeKey scope
            let! targetDocs = countRows fixture.DataSource fixture.DocumentTable scope
            let! targetVers = countRows fixture.DataSource fixture.VersionTable scope
            let! targetNars = countRows fixture.DataSource fixture.NarrativeTable scope
            let! targetChunks = countRows fixture.DataSource fixture.ChunkTable vecScope
            let! targetCites = countRows fixture.DataSource fixture.CitationTable vecScope

            Expect.equal targetDocs 0L "no documents written"
            Expect.equal targetVers 0L "no versions written"
            Expect.equal targetNars 0L "no narratives written"
            Expect.equal targetChunks 0L "no chunks written"
            Expect.equal targetCites 0L "no citations written"
        }

        testCaseAsync
            "multi-scope migration copies via binary COPY, builds HNSW post-COPY, verifies, audits, preserves raw originals, and skips on rerun"
        <| async {
            use fixture = createLiveFixture connStr "full" 8
            let blob = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scopeA = "team-alpha"
            let scopeB = "team-beta"
            let! docA1, _, narA, rawBlobA, rawBytesA = seedScope fixture blob scopeA 8 100
            let! _, _, _, rawBlobB, rawBytesB = seedScope fixture blob scopeB 8 200

            let! report = KnowledgeStoreMigration.migrate blob fixture.Target events fixture.Options [ scopeA; scopeB ]
            Expect.isTrue report.Passed (KnowledgeStoreMigration.render report)
            Expect.equal (KnowledgeStoreMigration.exitCode report) 0 "exit 0"
            Expect.equal report.Scopes.Length 2 "two scopes migrated"

            for s in report.Scopes do
                Expect.equal s.Outcome KnowledgeScopeMigrationOutcome.Verified $"scope {s.Scope} verified"
                Expect.equal s.InsertedDocuments 2 "2 documents inserted"
                Expect.equal s.InsertedVersions 1 "1 version inserted"
                Expect.equal s.InsertedNarratives 1 "1 narrative inserted"
                Expect.equal s.InsertedChunks 5 "5 chunks inserted"
                Expect.equal s.InsertedCitations 2 "2 citations inserted"
                Expect.isEmpty s.Differences "zero differences"
                Expect.isSome s.AuditId "audit event emitted"
                Expect.isTrue s.HnswIndexValid "HNSW index valid after post-COPY build"

            // Raw uploaded binaries remain intact in IBlobStorage (D11).
            match! blob.Download(scopeA, rawBlobA) with
            | Ok bytes -> Expect.equal bytes rawBytesA "raw original A untouched in IBlobStorage"
            | Error e -> failtestf "raw original A missing: %s" e

            match! blob.Download(scopeB, rawBlobB) with
            | Ok bytes -> Expect.equal bytes rawBytesB "raw original B untouched in IBlobStorage"
            | Error e -> failtestf "raw original B missing: %s" e

            // Migrated data is live and queryable through the Postgres stores.
            match! (fixture.CatalogStore :> IKnowledgeCatalogStore).ListDocuments scopeA with
            | Ok docs -> Expect.equal docs.Length 2 "catalog store reads migrated documents"
            | Error e -> failtestf "catalog list failed: %A" e

            let! hashes = (fixture.CatalogStore :> IKnowledgeCatalogStore).GetChunkHashes(scopeA, docA1)
            Expect.equal hashes [ "h-0"; "h-1"; "h-2" ] "chunk hashes preserved"
            let! vers = (fixture.CatalogStore :> IKnowledgeCatalogStore).ListVersions(scopeA, docA1)
            Expect.equal vers.Length 1 "version ledger preserved"
            let! nar = (fixture.NarrativeStore :> INarrativeStore).Get(scopeA, narA)
            Expect.isSome nar "narrative store reads migrated narrative"

            let! hits =
                (fixture.ChunkStore :> IVectorStore.IVectorStore).Search
                    [ MigrationScopeMapping.vectorScope scopeA ]
                    (makeVector 8 100)
                    3

            Expect.isNonEmpty hits "migrated chunks searchable with zero re-embedding"

            // Second run skips already-verified scopes with zero writes and no duplicate audit.
            let! rerun = KnowledgeStoreMigration.migrate blob fixture.Target events fixture.Options [ scopeA; scopeB ]
            Expect.isTrue rerun.Passed "rerun passes"

            for s in rerun.Scopes do
                Expect.equal s.Outcome KnowledgeScopeMigrationOutcome.AlreadyVerified "already verified"
                Expect.equal s.InsertedChunks 0 "zero chunks re-inserted"
                Expect.isNone s.AuditId "no duplicate audit event"
        }

        testCaseAsync "resumable migration continues after last committed chunk page without duplicating rows"
        <| async {
            use fixture = createLiveFixture connStr "resume" 8
            let blob = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scope = "team-resume1"
            let! _ = seedScope fixture blob scope 8 300

            // Simulate an interrupted first run: copy only the first page (2 chunks) and record state = 'copying'.
            let! partial =
                KnowledgeStoreMigration.migrate
                    blob
                    fixture.Target
                    events
                    {
                        fixture.Options with
                            MaxPagesPerRun = Some 1
                    }
                    [ scope ]

            // Verify progress recorded at page 1 (2 chunks copied).
            let! full = KnowledgeStoreMigration.migrate blob fixture.Target events fixture.Options [ scope ]
            Expect.isTrue full.Passed (KnowledgeStoreMigration.render full)
            let s = full.Scopes.Head
            Expect.equal s.Outcome KnowledgeScopeMigrationOutcome.Verified "resumed run verifies"
            Expect.equal s.ResumedFrom 2 "resumed after first committed page of 2 chunks"
            Expect.equal s.InsertedChunks 3 "copied remaining 3 chunks"
            Expect.equal s.TargetChunks 5 "all 5 chunks present"
            Expect.isFalse partial.Passed "interrupted run did not report verified"
        }

        testCaseAsync
            "injected target tampering fails differential verification with non-zero exit naming tampered IDs without deleting source"
        <| async {
            use fixture = createLiveFixture connStr "tamper" 8
            let blob = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scope = "team-tamper1"
            let! doc1Id, _, narId, rawBlob, _ = seedScope fixture blob scope 8 400

            let! initial = KnowledgeStoreMigration.migrate blob fixture.Target events fixture.Options [ scope ]
            Expect.isTrue initial.Passed "initial migration passes"

            let vecScope = MigrationScopeMapping.vectorScopeKey scope
            let tamperedChunkId = sprintf "%s:chunk:0" doc1Id

            // Tamper chunk content, document file_name, and narrative title on target.
            use! conn = fixture.DataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

            use cCmd =
                new NpgsqlCommand(
                    $"UPDATE {fixture.ChunkTable} SET content = 'TAMPERED CONTENT' WHERE scope = @scope AND chunk_id = @id",
                    conn
                )

            cCmd.Parameters.AddWithValue("scope", vecScope) |> ignore
            cCmd.Parameters.AddWithValue("id", tamperedChunkId) |> ignore
            let! _ = cCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            use dCmd =
                new NpgsqlCommand(
                    $"UPDATE {fixture.DocumentTable} SET file_name = 'tampered.pdf' WHERE scope = @scope AND doc_id = @id",
                    conn
                )

            dCmd.Parameters.AddWithValue("scope", scope) |> ignore
            dCmd.Parameters.AddWithValue("id", doc1Id) |> ignore
            let! _ = dCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            use nCmd =
                new NpgsqlCommand(
                    $"UPDATE {fixture.NarrativeTable} SET title = 'TAMPERED TITLE' WHERE scope = @scope AND narrative_id = @id",
                    conn
                )

            nCmd.Parameters.AddWithValue("scope", scope) |> ignore
            nCmd.Parameters.AddWithValue("id", narId) |> ignore
            let! _ = nCmd.ExecuteNonQueryAsync() |> Async.AwaitTask

            let! verified = KnowledgeStoreMigration.verify blob fixture.Target fixture.Options [ scope ]
            Expect.isFalse verified.Passed "tampered target fails verification"
            Expect.equal (KnowledgeStoreMigration.exitCode verified) 1 "exits non-zero (1)"

            let rendered = KnowledgeStoreMigration.render verified
            Expect.stringContains rendered "VERIFICATION FAILED" "prints failure verdict"
            Expect.stringContains rendered tamperedChunkId "names tampered chunk id"
            Expect.stringContains rendered doc1Id "names tampered document id"
            Expect.stringContains rendered (string narId) "names tampered narrative id"

            // Source data must remain intact.
            match! blob.Download(scope, rawBlob) with
            | Ok _ -> ()
            | Error e -> failtestf "source blob deleted on failure: %s" e

            let! srcCount = countRows fixture.DataSource fixture.LegacyVectorTable vecScope
            Expect.equal srcCount 4L "legacy source table rows untouched"
        }

        testCaseAsync
            "KbMigrateTask.runComposed runs over a composed IServiceProvider and prints counts, posture, verdict, and audit id"
        <| async {
            use fixture = createLiveFixture connStr "task" 8
            let blob = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scope = "team-composed1"
            let! _ = seedScope fixture blob scope 8 500

            let stack =
                KnowledgeStoresCompose.createWithDataSource fixture.DataSource {
                    Chunks = fixture.ChunkStore.Options
                    Queue = {
                        PostgresIngestionQueueOptions.defaults with
                            TableName = fixture.Prefix + "_queue"
                    }
                    EmbeddingCache = {
                        PostgresEmbeddingCacheOptions.defaults with
                            TableName = fixture.Prefix + "_ecache"
                    }
                }

            try
                let services = ServiceCollection() :> IServiceCollection
                services.AddSingleton<IBlobStorage>(blob) |> ignore
                services.AddSingleton<IEventStore>(events) |> ignore
                services.AddSingleton<PostgresKnowledgeStack>(stack) |> ignore
                services.AddSingleton<PostgresKnowledgeChunkStore>(stack.Chunks) |> ignore

                services.AddSingleton<PostgresKnowledgeCatalogStore>(fixture.CatalogStore)
                |> ignore

                services.AddSingleton<PostgresNarrativeStore>(fixture.NarrativeStore) |> ignore
                services.AddSingleton<KnowledgeStoreMigrationOptions>(fixture.Options) |> ignore

                let app = ServerApp.empty |> KnowledgeStoreMigrationCompose.withKbMigrateTask

                let registered =
                    match ServerApp.serviceConfig app with
                    | Some register -> register services
                    | None -> services

                use provider = registered.BuildServiceProvider()

                let task =
                    provider.GetServices<StartupModes.OperatorTask>()
                    |> Seq.find (fun t -> t.Name = KbMigrateTask.Name)

                let! text, code = task.Run(provider, [ "--scope"; scope ])
                Expect.equal code 0 text
                Expect.stringContains text (scope + ": verified") "prints scope verified"
                Expect.stringContains text "2 documents" "prints document count"
                Expect.stringContains text "1 versions" "prints version count"
                Expect.stringContains text "1 narratives" "prints narrative count"
                Expect.stringContains text "5 chunks" "prints chunk count"
                Expect.stringContains text "2 citations" "prints citation count"
                Expect.stringContains text "maintenance_work_mem" "prints maintenance_work_mem posture"
                Expect.stringContains text "audit record " "prints audit record id"
            finally
                (stack :> IDisposable).Dispose()
                use conn = fixture.DataSource.OpenConnection()

                for tbl in [ fixture.Prefix + "_queue"; fixture.Prefix + "_ecache" ] do
                    use cmd = new NpgsqlCommand($"DROP TABLE IF EXISTS {tbl} CASCADE", conn)
                    cmd.ExecuteNonQuery() |> ignore
        }
    ]

[<Tests>]
let tests =
    testList "KnowledgeStoreMigration" [
        structuralTests
        match Environment.GetEnvironmentVariable "TOOLUP_PGVECTOR_CONNECTION_STRING" with
        | null
        | "" ->
            testList "live" [
                ptestCase "skipped — TOOLUP_PGVECTOR_CONNECTION_STRING not set" <| fun _ -> ()
            ]
        | connStr -> liveTests connStr
    ]