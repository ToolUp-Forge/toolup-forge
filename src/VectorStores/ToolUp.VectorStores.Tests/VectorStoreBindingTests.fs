// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.VectorStores.Tests.VectorStoreBindingTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing
open ToolUp.RAG.VectorStores.Hnsw
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.ScopedSnapshotStoreContract

// The HNSW store over the contracts the in-process stores share, and what each
// companion declares about where its index lives.

let private hnswSnapshots: StoreUnderTest = {
    Name = "HnswVectorStore"
    FileName = "hnsw-index.json"
    Build =
        fun storage handling ->
            new ToolUp.RAG.VectorStores.Hnsw.HnswVectorStore.HnswVectorStore(
                storage,
                Logger.silent,
                telemetry = handling.Telemetry.Value,
                auditLog = handling.AuditLog,
                notifications = handling.Notifications.Value,
                corruptPolicy = handling.Policy
            )
            :> IDisposable
    Mutate = fun store scope -> (store :?> IVectorStore).Upsert scope "c1" vector chunk
    Search =
        fun store scope -> async {
            let! hits = (store :?> IVectorStore).Search [ scope ] vector 10
            return hits.Length
        }
}

let private inMemoryBacked () : IVectorStore =
    new HnswVectorStore.HnswVectorStore(InMemoryBlobStorage()) :> _

let tests =
    testList "ScopedSnapshotIndex" [
        testSequenced <| testList "the three stores" (cases hnswSnapshots)

        testList "snapshots written before the move" [
            loadsLegacySnapshot
                "HnswVectorStore"
                "hnsw-index.json"
                """[{"ChunkId":"c1","Vector":[1.0,0.0],"Content":"legacy chunk","Metadata":{}}]"""
                (fun storage scope -> async {
                    use store =
                        new ToolUp.RAG.VectorStores.Hnsw.HnswVectorStore.HnswVectorStore(
                            storage,
                            Logger.silent,
                            corruptPolicy = CorruptPolicy.Refuse
                        )

                    let! hits = (store :> IVectorStore).Search [ scope ] [| 1.0f; 0.0f |] 10
                    return hits |> List.map _.ChunkId
                })

        ]
    ]

let erasureTests =
    testList "HnswVectorStore — data-subject erasure" [
        IVectorStoreErasureContract.tombstone inMemoryBacked
        IVectorStoreErasureContract.hardDelete inMemoryBacked
        IVectorStoreErasureContract.cacheFlush inMemoryBacked
        IVectorStoreErasureContract.blankSubject inMemoryBacked
    ]

let localityTests =
    testList "VectorIndexLocality" [
        test "the shipped stores declare their locality" {
            use hnsw =
                new HnswVectorStore.HnswVectorStore(InMemoryBlobStorage(), flushIntervalMs = 60000)

            Expect.equal
                (VectorIndexLocality.declared (hnsw :> IVectorStore))
                (Some VectorIndexLocality.InProcess)
                "HNSW keeps its graph in the process"

            // The I/O-free constructor: nothing here touches a database.
            use dataSource = Npgsql.NpgsqlDataSource.Create "Host=localhost;Database=unused"

            use pgvector =
                new ToolUp.RAG.VectorStores.Pgvector.PgvectorVectorStore.PgvectorVectorStore(
                    dataSource,
                    ToolUp.RAG.VectorStores.Pgvector.PgvectorVectorStore.PgvectorOptions.forDimensions 4,
                    false
                )

            Expect.equal
                (VectorIndexLocality.declared (pgvector :> IVectorStore))
                (Some VectorIndexLocality.Shared)
                "every replica searches the one pgvector table"
        }
    ]