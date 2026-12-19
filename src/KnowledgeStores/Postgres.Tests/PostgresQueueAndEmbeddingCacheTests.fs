// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.KnowledgeStores.Postgres.Tests.PostgresQueueAndEmbeddingCacheTests

// Two halves:
//
//  • Structural (no database). Option validation, exponential retry backoff,
//    DDL partial-index & primary-key assertions, FOR UPDATE SKIP LOCKED SQL
//    shape, IEmbeddingCacheBatch integration in CachingEmbeddingProvider, and
//    ReplicaCount > 1 validator guidance.
//  • Live (env-gated on TOOLUP_PGVECTOR_CONNECTION_STRING). 8 concurrent
//    workers leasing 1,000 multi-scope jobs with zero duplicate leases,
//    lease renewal and crashed-worker expiry reclaim, exponential backoff and
//    dead-lettering, scope-filtered metrics and DSR scope erasure, batched
//    halfvec embedding cache fidelity + retention pruning, and ReplicaCount = 2
//    preflight green via KnowledgeStoresCompose with zero Redis.

open System
open System.Threading
open Expecto
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.Providers
open ToolUp.AI
open ToolUp.RAG.IngestionTypes
open ToolUp.RAG
open ToolUp.RAG.RAGCompose
open ToolUp.RAG.RagConfigValidator
open ToolUp.KnowledgeStores.Postgres
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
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

let private mkJob (scope: VectorScope) (docId: string) : DocumentIngestionJob = {
    DocumentId = docId
    DocumentName = docId + ".pdf"
    Chunks = [
        docId + ":chunk:0",
        {
            Content = "content of " + docId
            Metadata = Map.ofList [ "doc", docId ]
        }
    ]
    Scope = scope
    ScopeId = VectorScope.key scope
    Container = "container-" + VectorScope.key scope
    OriginatingUserId = Some(UserId "user-1")
    Attempt = None
}

let private dropTables (dataSource: NpgsqlDataSource) (tables: string list) =
    for t in tables do
        try
            use cmd = dataSource.CreateCommand $"DROP TABLE IF EXISTS {t} CASCADE"
            cmd.ExecuteNonQuery() |> ignore
        with _ ->
            ()

let private teamMultiInstanceConfig (replicas: int) : ServerConfig = {
    ServerConfig.defaults with
        Surfaces = [ SurfaceProfile.team ]
        MultiInstance = {
            ServerConfig.defaults.MultiInstance with
                ReplicaCount = replicas
        }
}

// ─── Structural ──────────────────────────────────────────────────────

let private structuralTests =
    testList "PostgresIngestionQueueStore & PostgresEmbeddingCache (structural)" [
        testCase "PostgresIngestionQueueOptions.validate checks identifier and bounds"
        <| fun _ ->
            Expect.isOk (PostgresIngestionQueueOptions.validate PostgresIngestionQueueOptions.defaults) "defaults valid"

            Expect.isError
                (PostgresIngestionQueueOptions.validate {
                    PostgresIngestionQueueOptions.defaults with
                        TableName = "bad; DROP TABLE x"
                })
                "unsafe SQL identifier refused"

            Expect.isError
                (PostgresIngestionQueueOptions.validate {
                    PostgresIngestionQueueOptions.defaults with
                        MaxDeliveryAttempts = 0
                })
                "zero attempts refused"

            Expect.isError
                (PostgresIngestionQueueOptions.validate {
                    PostgresIngestionQueueOptions.defaults with
                        InitialRetryBackoff = TimeSpan.FromSeconds -1.0
                })
                "negative initial backoff refused"

            Expect.isError
                (PostgresIngestionQueueOptions.validate {
                    PostgresIngestionQueueOptions.defaults with
                        InitialRetryBackoff = TimeSpan.FromSeconds 10.0
                        MaxRetryBackoff = TimeSpan.FromSeconds 5.0
                })
                "max < initial backoff refused"

        testCase "PostgresIngestionQueueOptions.backoffForAttempt grows exponentially and caps at MaxRetryBackoff"
        <| fun _ ->
            let o = {
                PostgresIngestionQueueOptions.defaults with
                    InitialRetryBackoff = TimeSpan.FromSeconds 2.0
                    MaxRetryBackoff = TimeSpan.FromSeconds 10.0
            }

            Expect.equal (PostgresIngestionQueueOptions.backoffForAttempt o 1) (TimeSpan.FromSeconds 2.0) "attempt 1"
            Expect.equal (PostgresIngestionQueueOptions.backoffForAttempt o 2) (TimeSpan.FromSeconds 4.0) "attempt 2"
            Expect.equal (PostgresIngestionQueueOptions.backoffForAttempt o 3) (TimeSpan.FromSeconds 8.0) "attempt 3"
            Expect.equal (PostgresIngestionQueueOptions.backoffForAttempt o 4) (TimeSpan.FromSeconds 10.0) "capped"

            let zero = {
                o with
                    InitialRetryBackoff = TimeSpan.Zero
                    MaxRetryBackoff = TimeSpan.Zero
            }

            Expect.equal (PostgresIngestionQueueOptions.backoffForAttempt zero 2) TimeSpan.Zero "zero backoff"

        testCase "PostgresEmbeddingCacheOptions.validate checks identifier and timeout"
        <| fun _ ->
            Expect.isOk (PostgresEmbeddingCacheOptions.validate PostgresEmbeddingCacheOptions.defaults) "defaults valid"

            Expect.isError
                (PostgresEmbeddingCacheOptions.validate {
                    PostgresEmbeddingCacheOptions.defaults with
                        TableName = "1bad"
                })
                "leading digit refused"

            Expect.isError
                (PostgresEmbeddingCacheOptions.validate {
                    PostgresEmbeddingCacheOptions.defaults with
                        CommandTimeoutSeconds = -1
                })
                "negative timeout refused"

        testCase
            "queue DDL carries partial ready-queue index WHERE dead_letter_reason IS NULL and claim uses FOR UPDATE SKIP LOCKED"
        <| fun _ ->
            let o = PostgresIngestionQueueOptions.defaults
            let indexes = Ddl.ingestionQueueIndexes o |> String.concat "\n"
            Expect.stringContains indexes "WHERE dead_letter_reason IS NULL" "partial ready-queue index"
            let claimSql = PostgresIngestionQueueStore.Sql.claim o
            Expect.stringContains claimSql "FOR UPDATE SKIP LOCKED" "atomic skip-locked claim"
            Expect.stringContains claimSql "dead_letter_reason IS NULL" "matches partial index predicate"

        testCase
            "embedding cache DDL keys on (provider_id, model_id, dimensions, text_sha256) with halfvec and last_hit_at index"
        <| fun _ ->
            let o = PostgresEmbeddingCacheOptions.defaults
            let tableSql = Ddl.embeddingCacheTable o

            Expect.stringContains
                tableSql
                "PRIMARY KEY (provider_id, model_id, dimensions, text_sha256)"
                "composite primary key"

            Expect.stringContains tableSql "embedding halfvec NOT NULL" "halfvec storage default"
            let idxSql = Ddl.embeddingCacheIndexes o |> String.concat "\n"
            Expect.stringContains idxSql "(last_hit_at)" "retention pruning index"

            Expect.stringContains
                (PostgresEmbeddingCache.Sql.insertFromStage o)
                "ON CONFLICT (provider_id, model_id, dimensions, text_sha256) DO NOTHING"
                "idempotent conflict handling"

            Expect.stringContains (PostgresEmbeddingCache.Sql.tryGetBatch o) "halfvec_send(embedding)" "binary read"

        testCase "CachingEmbeddingProvider uses IEmbeddingCacheBatch when available"
        <| fun _ ->
            let store =
                System.Collections.Concurrent.ConcurrentDictionary<EmbeddingCacheKey, float32 array>()

            let mutable batchGets = 0
            let mutable batchSets = 0
            let mutable singleGets = 0
            let mutable singleSets = 0

            let cache =
                { new IEmbeddingCache with
                    member _.TryGet key = async {
                        singleGets <- singleGets + 1

                        return
                            match store.TryGetValue key with
                            | true, v -> Some v
                            | false, _ -> None
                    }

                    member _.Set key v = async {
                        singleSets <- singleSets + 1
                        store[key] <- v
                    }

                    member _.HitRate() = async.Return 0.0
                    member _.Clear() = async { store.Clear() }
                  interface CachingEmbeddingProvider.IEmbeddingCacheBatch with
                      member _.TryGetBatch keys = async {
                          batchGets <- batchGets + 1

                          return
                              keys
                              |> Array.choose (fun k ->
                                  match store.TryGetValue k with
                                  | true, v -> Some(k, v)
                                  | false, _ -> None)
                              |> Map.ofArray
                      }

                      member _.SetBatch entries = async {
                          batchSets <- batchSets + 1

                          for k, v in entries do
                              store[k] <- v
                      }
                }

            let mutable providerCalls = 0

            let inner =
                { new IEmbeddingProvider with
                    member _.Dimensions = 4
                    member _.ProviderId = "stub"
                    member _.ModelId = "stub-v1"

                    member _.GenerateEmbedding text = async {
                        providerCalls <- providerCalls + 1
                        return [| float32 text.Length; 1.0f; 0.0f; 0.0f |]
                    }

                    member _.GenerateEmbeddings texts = async {
                        providerCalls <- providerCalls + 1

                        return
                            texts
                            |> Seq.map (fun t -> [| float32 t.Length; 1.0f; 0.0f; 0.0f |])
                            |> Seq.toArray
                    }
                }

            let cached = CachingEmbeddingProvider.create inner cache
            let first = run (cached.GenerateEmbeddings [ "alpha"; "beta"; "gamma" ])
            Expect.equal first.Length 3 "three vectors"
            Expect.equal batchGets 1 "one batch lookup"
            Expect.equal batchSets 1 "one batch write"
            Expect.equal singleGets 0 "no per-item TryGet"
            Expect.equal singleSets 0 "no per-item Set"
            Expect.equal providerCalls 1 "one inner batch call"

            let second = run (cached.GenerateEmbeddings [ "alpha"; "delta"; "gamma" ])
            Expect.equal second[0] first[0] "alpha hit matches"
            Expect.equal second[2] first[2] "gamma hit matches"
            Expect.equal batchGets 2 "second batch lookup"
            Expect.equal batchSets 2 "second batch write for miss only"
            Expect.equal providerCalls 2 "inner called once for miss"

        testCase "multi-replica validators name ToolUp.KnowledgeStores.Postgres and pass when durable + shared"
        <| fun _ ->
            let cfg = teamMultiInstanceConfig 2

            match run ((teamModeSharedEmbeddingCacheValidator (cfg, false)).Validate()) with
            | ValidationResult.Warning msg ->
                Expect.stringContains msg "ToolUp.KnowledgeStores.Postgres" "cache warning names Postgres companion"
            | other -> failtestf "expected Warning, got %A" other

            Expect.equal
                (run ((teamModeSharedEmbeddingCacheValidator (cfg, true)).Validate()))
                ValidationResult.Ok
                "shared cache lifts warning"

            match run ((ragIngestionInstanceValidator (cfg, false, DropWrite, fun () -> 0)).Validate()) with
            | ValidationResult.Error msg ->
                Expect.stringContains msg "ToolUp.KnowledgeStores.Postgres" "queue refusal names Postgres companion"
            | other -> failtestf "expected Error, got %A" other

            Expect.equal
                (run ((ragIngestionInstanceValidator (cfg, true, DropWrite, fun () -> 0)).Validate()))
                ValidationResult.Ok
                "durable queue lifts refusal"
    ]

// ─── Live (env-gated) ────────────────────────────────────────────────

let private liveTests (connectionString: string) =
    testList "PostgresQueueAndEmbeddingCache (live)" [
        testCase "8 concurrent workers drain 1,000 multi-scope jobs with zero duplicate leases"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let table = uniqueTable "test_q_conc"

            try
                let opts = {
                    PostgresIngestionQueueOptions.defaults with
                        TableName = table
                        InitialRetryBackoff = TimeSpan.Zero
                        MaxRetryBackoff = TimeSpan.Zero
                }

                use store = PostgresIngestionQueueStore.createWithDataSource ds opts
                let qStore = store :> IIngestionQueueStore
                let total = 1000
                let scopes = [| for s in 0..3 -> Team(sprintf "scope-%d" s) |]

                for i in 1..total do
                    let scope = scopes[i % scopes.Length]
                    let ok = run (qStore.Enqueue(mkJob scope (sprintf "doc-%04d" i), total * 2))
                    Expect.isTrue ok (sprintf "enqueue %d" i)

                Expect.equal (run (qStore.Depth())) total "all 1,000 jobs enqueued"

                let gate = obj ()
                let processed = ResizeArray<string>()

                let worker () = async {
                    let mutable go = true

                    while go do
                        match! qStore.Claim(TimeSpan.FromMinutes 2.0) with
                        | Some lease ->
                            lock gate (fun () -> processed.Add lease.Job.DocumentId)
                            do! qStore.Complete lease.LeaseId
                        | None -> go <- false
                }

                Array.init 8 (fun _ -> worker ())
                |> Async.Parallel
                |> Async.RunSynchronously
                |> ignore

                let drained = lock gate (fun () -> List.ofSeq processed)
                Expect.equal drained.Length total "every job drained"
                Expect.equal (drained |> List.distinct |> List.length) total "zero duplicate leases"
                Expect.equal (run (qStore.Depth())) 0 "queue empty after drain"
            finally
                dropTables ds [ table ]

        testCase "lease renewal protects active worker and expired lease is reclaimed after simulated crash"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let table = uniqueTable "test_q_reclaim"

            try
                let opts = {
                    PostgresIngestionQueueOptions.defaults with
                        TableName = table
                        MaxDeliveryAttempts = 3
                        InitialRetryBackoff = TimeSpan.Zero
                        MaxRetryBackoff = TimeSpan.Zero
                }

                use store = PostgresIngestionQueueStore.createWithDataSource ds opts
                let qStore = store :> IIngestionQueueStore
                let scope = Team "reclaim-team"

                Expect.isTrue (run (qStore.Enqueue(mkJob scope "doc-renewed", 10))) "enqueued renewed"
                Expect.isTrue (run (qStore.Enqueue(mkJob scope "doc-crashed", 10))) "enqueued crashed"

                let first =
                    Expect.wantSome (run (qStore.Claim(TimeSpan.FromMilliseconds 120.0))) "claim first"

                let renewed = run (store.RenewLease(first.LeaseId, TimeSpan.FromSeconds 30.0))
                Expect.isTrue renewed "lease renewed"

                let crashed =
                    Expect.wantSome (run (qStore.Claim(TimeSpan.FromMilliseconds 80.0))) "claim second"

                Thread.Sleep 220

                let reclaimed = run (qStore.ReclaimExpired())
                Expect.equal reclaimed 1 "only the unrenewed crashed lease is reclaimed"

                let redelivered =
                    Expect.wantSome (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "redelivered"

                Expect.equal redelivered.Job.DocumentId crashed.Job.DocumentId "crashed job redelivered"
                Expect.equal redelivered.Attempt 2 "attempt incremented to 2"

                run (qStore.Complete first.LeaseId)
                run (qStore.Complete redelivered.LeaseId)
                Expect.equal (run (qStore.Depth())) 0 "both completed"
            finally
                dropTables ds [ table ]

        testCase "exponential backoff delays redelivery and exhausted jobs transition to dead-letter"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let table = uniqueTable "test_q_dlq"

            try
                let opts = {
                    PostgresIngestionQueueOptions.defaults with
                        TableName = table
                        MaxDeliveryAttempts = 2
                        InitialRetryBackoff = TimeSpan.FromMilliseconds 250.0
                        MaxRetryBackoff = TimeSpan.FromSeconds 1.0
                }

                use store = PostgresIngestionQueueStore.createWithDataSource ds opts
                let qStore = store :> IIngestionQueueStore
                let scope = Team "dlq-team"

                Expect.isTrue (run (qStore.Enqueue(mkJob scope "poison-doc", 10))) "enqueued poison"

                let a1 = Expect.wantSome (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "attempt 1"
                Expect.equal a1.Attempt 1 "first attempt"
                run (store.ReleaseWithReason(a1.LeaseId, "transient failure"))

                // Immediately after release, backoff holds the job back.
                Expect.isNone (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "backed off immediately"

                Thread.Sleep 320

                let a2 =
                    Expect.wantSome (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "attempt 2 after backoff"

                Expect.equal a2.Attempt 2 "second attempt"
                run (store.ReleaseWithReason(a2.LeaseId, "poison document"))

                // Exhausted (MaxDeliveryAttempts = 2) -> dead-lettered, not claimable, excluded from Depth.
                Expect.isNone (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "not claimable after dead-letter"
                Expect.equal (run (qStore.Depth())) 0 "active depth is 0"

                let m = run (store.Metrics scope)
                Expect.equal m.Pending 0 "0 pending"
                Expect.equal m.InFlight 0 "0 in-flight"
                Expect.equal m.DeadLettered 1 "1 dead-lettered"

                let dlq = run (store.ListDeadLetters scope)
                Expect.equal dlq.Length 1 "one dead-letter row"
                Expect.equal dlq[0].DocumentId "poison-doc" "document id preserved"
                Expect.equal dlq[0].Reason "poison document" "reason preserved"
                Expect.equal dlq[0].Attempts 2 "attempts preserved"
            finally
                dropTables ds [ table ]

        testCase "scope-filtered metrics and DSR scope erasure isolate tenants"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let table = uniqueTable "test_q_scope"

            try
                let opts = {
                    PostgresIngestionQueueOptions.defaults with
                        TableName = table
                        MaxDeliveryAttempts = 1
                        InitialRetryBackoff = TimeSpan.Zero
                        MaxRetryBackoff = TimeSpan.Zero
                }

                use store = PostgresIngestionQueueStore.createWithDataSource ds opts
                let qStore = store :> IIngestionQueueStore
                let scopeA = Team "tenant-a"
                let scopeB = Team "tenant-b"

                Expect.isTrue (run (qStore.Enqueue(mkJob scopeA "a-1", 20))) "a-1"
                Expect.isTrue (run (qStore.Enqueue(mkJob scopeA "a-2", 20))) "a-2"
                Expect.isTrue (run (qStore.Enqueue(mkJob scopeB "b-1", 20))) "b-1"

                let claimed =
                    Expect.wantSome (run (qStore.Claim(TimeSpan.FromSeconds 30.0))) "claim a-1"

                run (store.ReleaseWithReason(claimed.LeaseId, "dead"))

                let mA = run (store.Metrics scopeA)
                let mB = run (store.Metrics scopeB)
                Expect.equal mA.Pending 1 "scopeA pending"
                Expect.equal mA.DeadLettered 1 "scopeA dead-lettered"
                Expect.equal mB.Pending 1 "scopeB pending"
                Expect.equal mB.DeadLettered 0 "scopeB dead-lettered"

                let erased = run (store.EraseScope scopeA)
                Expect.equal erased 2 "erased both pending and dead-lettered rows for scopeA"

                let mAAfter = run (store.Metrics scopeA)
                let mBAfter = run (store.Metrics scopeB)

                Expect.equal
                    mAAfter
                    {
                        Pending = 0
                        InFlight = 0
                        DeadLettered = 0
                    }
                    "scopeA wiped"

                Expect.equal mBAfter.Pending 1 "scopeB untouched"
            finally
                dropTables ds [ table ]

        testCase
            "PostgresEmbeddingCache round-trips halfvec embeddings, batches lookups, prunes by last_hit_at, and clears"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let table = uniqueTable "test_ec"

            try
                let opts = {
                    PostgresEmbeddingCacheOptions.defaults with
                        TableName = table
                }

                use cache = PostgresEmbeddingCache.createWithDataSource ds opts
                let icache = cache :> IEmbeddingCache

                let v1 = {
                    ProviderId = "openai"
                    ModelId = "text-embedding-3-small"
                    Dimensions = 4
                }

                let v2 = {
                    ProviderId = "openai"
                    ModelId = "text-embedding-3-large"
                    Dimensions = 4
                }

                let k1 = { Version = v1; TextHash = "hash-1" }
                let k2 = { Version = v1; TextHash = "hash-2" }
                let k3 = { Version = v2; TextHash = "hash-1" }
                let vec1 = [| 0.5f; -0.25f; 0.125f; 1.0f |]
                let vec2 = [| -0.5f; 0.75f; 0.25f; -1.0f |]
                let vec3 = [| 0.25f; 0.25f; 0.25f; 0.25f |]

                Expect.isNone (run (icache.TryGet k1)) "cold miss"
                run (icache.Set k1 vec1)

                // ON CONFLICT DO NOTHING: duplicate write must not overwrite or throw.
                run (icache.Set k1 [| 9.0f; 9.0f; 9.0f; 9.0f |])

                let hit1 = Expect.wantSome (run (icache.TryGet k1)) "warm hit"
                Expect.equal hit1 vec1 "exact binary16 round-trip and ON CONFLICT DO NOTHING preserved original"

                // Batched write + batched lookup with mixed hit/miss and model isolation.
                run (cache.SetBatch [| (k2, vec2); (k3, vec3) |])

                let missKey = {
                    Version = v1
                    TextHash = "hash-missing"
                }

                let batch = run (cache.TryGetBatch [| k1; k2; k3; missKey |])
                Expect.equal batch.Count 3 "3 hits, 1 miss"
                Expect.equal batch[k1] vec1 "k1 matches"
                Expect.equal batch[k2] vec2 "k2 matches"
                Expect.equal batch[k3] vec3 "k3 isolated by model_id"

                // Retention pruning over last_hit_at: backdate k2, keep k1 fresh.
                use cmd =
                    ds.CreateCommand(
                        $"UPDATE {table} SET last_hit_at = now() - interval '10 days' WHERE text_sha256 = 'hash-2'"
                    )

                cmd.ExecuteNonQuery() |> ignore
                let pruned = run (cache.PruneUnused(DateTimeOffset.UtcNow.AddDays -5.0))
                Expect.equal pruned 1 "only stale k2 pruned"
                Expect.isNone (run (icache.TryGet k2)) "k2 gone"
                Expect.isSome (run (icache.TryGet k1)) "k1 retained"

                // CachingEmbeddingProvider integration: batch hits skip inner provider.
                let mutable innerCalls = 0

                let stubEmbedder =
                    { new IEmbeddingProvider with
                        member _.Dimensions = 4
                        member _.ProviderId = "pg-test"
                        member _.ModelId = "m1"

                        member _.GenerateEmbedding text = async {
                            innerCalls <- innerCalls + 1
                            return [| float32 text.Length; 0.5f; -0.5f; 1.0f |]
                        }

                        member _.GenerateEmbeddings texts = async {
                            innerCalls <- innerCalls + 1

                            return
                                texts
                                |> Seq.map (fun t -> [| float32 t.Length; 0.5f; -0.5f; 1.0f |])
                                |> Seq.toArray
                        }
                    }

                let cachedProvider = CachingEmbeddingProvider.create stubEmbedder icache
                let firstPass = run (cachedProvider.GenerateEmbeddings [ "one"; "two"; "three" ])
                Expect.equal firstPass.Length 3 "3 embeddings"
                Expect.equal innerCalls 1 "cold batch hit provider once"

                let secondPass = run (cachedProvider.GenerateEmbeddings [ "one"; "two"; "three" ])
                Expect.equal secondPass firstPass "warm batch matches"
                Expect.equal innerCalls 1 "warm batch made 0 provider calls"

                // DSR Clear removes all entries and resets hit-rate.
                run (icache.Clear())
                Expect.isNone (run (icache.TryGet k1)) "cleared"
            finally
                dropTables ds [ table ]

        testCase "KnowledgeStoresCompose satisfies ReplicaCount = 2 preflight with zero Redis"
        <| fun _ ->
            use ds = NpgsqlDataSource.Create connectionString
            let chunkTable = uniqueTable "test_comp_chunk"
            let citeTable = uniqueTable "test_comp_cite"
            let queueTable = uniqueTable "test_comp_q"
            let cacheTable = uniqueTable "test_comp_ec"

            try
                let stackOpts: KnowledgeStoresCompose.PostgresKnowledgeStackOptions = {
                    Chunks = {
                        KnowledgeStoreOptions.forDimensions 4 with
                            ChunkTable = chunkTable
                            CitationTable = citeTable
                            FactsTable = None
                    }
                    Queue = {
                        PostgresIngestionQueueOptions.defaults with
                            TableName = queueTable
                    }
                    EmbeddingCache = {
                        PostgresEmbeddingCacheOptions.defaults with
                            TableName = cacheTable
                    }
                }

                use stack = KnowledgeStoresCompose.createWithDataSource ds stackOpts

                let stubFactory =
                    { new IAIProviderFactory with
                        member _.Available = []
                        member _.PlatformDescriptors = []
                        member _.PlatformDescriptor = None

                        member _.Resolve _ =
                            async.Return(Result.Error NoProviderConfigured)

                        member _.TryResolveByLabel(_, _) =
                            async.Return(Result.Error NoProviderConfigured)

                        member _.BuildPlatform(_, _, _) = None
                    }

                let stubProfile =
                    { new IProviderProfile with
                        member _.Get _ = async.Return None
                        member _.Set(_, _) = async.Return(Result.Ok())
                        member _.Clear _ = async.Return()
                        member _.ResolveEntry(_, _, _) = async.Return None
                        member _.SetEntryHealth(_, _, _) = async.Return(Result.Ok())
                    }

                let stubEmbedder =
                    { new IEmbeddingProvider with
                        member _.Dimensions = 4
                        member _.ProviderId = "test"
                        member _.ModelId = "test-v1"

                        member _.GenerateEmbedding _ =
                            async.Return [| 1.0f; 0.0f; 0.0f; 0.0f |]

                        member _.GenerateEmbeddings xs =
                            async.Return(xs |> Seq.map (fun _ -> [| 1.0f; 0.0f; 0.0f; 0.0f |]) |> Seq.toArray)
                    }

                let ragOpts =
                    RagOptions.create stubFactory stubProfile stubEmbedder
                    |> KnowledgeStoresCompose.withPostgresKnowledgeStores stack

                let cfg = teamMultiInstanceConfig 2

                Expect.isTrue (hasCrossReplicaEmbeddingCache ragOpts) "PostgresEmbeddingCache declares Shared locality"

                let vectorStore = Expect.wantSome ragOpts.VectorStore "vector store wired"
                Expect.isFalse (isInProcessVectorStore vectorStore) "PostgresKnowledgeChunkStore is not in-process"

                let queueStore =
                    Expect.wantSome ragOpts.IngestionQueueStore "durable queue store wired"

                let queue = IngestionQueue(1000, DropWrite, queueStore) :> IIngestionQueue
                Expect.isTrue queue.IsDurable "queue reports IsDurable = true"

                Expect.equal
                    (run (
                        (teamModeSharedEmbeddingCacheValidator (cfg, hasCrossReplicaEmbeddingCache ragOpts)).Validate()
                    ))
                    ValidationResult.Ok
                    "team-mode shared embedding cache validator green without Redis"

                Expect.equal
                    (run ((ragIngestionInstanceValidator (cfg, queue.IsDurable, DropWrite, fun () -> 0)).Validate()))
                    ValidationResult.Ok
                    "rag-ingestion-instance validator green without Redis"

                Expect.equal
                    (run ((inProcessIndexReplicaValidator (cfg, None, None)).Validate()))
                    ValidationResult.Ok
                    "in-process index replica validator green without Redis"
            finally
                dropTables ds [ citeTable; chunkTable; queueTable; cacheTable ]
    ]

let tests =
    testList "PostgresQueueAndEmbeddingCacheTests" [
        structuralTests
        match liveConnectionString with
        | Some cs -> liveTests cs
        | None -> ptestCase $"PostgresQueueAndEmbeddingCache (live) — set {LiveConnectionEnvVar} to arm" ignore
    ]