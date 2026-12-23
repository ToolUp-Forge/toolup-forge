// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.SparseIndices.Tests.PostgresErasureConformanceTests

open System
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IIndexLifecycle
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.RAG.InMemoryVectorStore
open ToolUp.RAG.InMemoryBM25Index
open ToolUp.RAG.InMemoryEmbeddingCache
open Npgsql
open ToolUp.RAG.SparseAnalysis
open ToolUp.SparseIndices.Postgres.PostgresFullTextIndex
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts.CrossIndexErasureContract

// The cross-index erasure properties over the database full-text index: nothing
// deleted or erased comes back from any leg, restart included.

/// The live arm, gated on the variable `PostgresFullTextIndexTests` reads.
[<Literal>]
let private PostgresConnectionEnvVar = "TOOLUP_PG_FULLTEXT_CONNECTION_STRING"

let private postgresConnectionString =
    match Environment.GetEnvironmentVariable PostgresConnectionEnvVar with
    | null
    | "" -> None
    | s -> Some s

/// One fresh table per sequence, every boot of the sequence re-opening it,
/// dropped by the teardown.
let private postgresFactory (connectionString: string) () : SparseFactory * (unit -> unit) =
    let dataSource = NpgsqlDataSource.Create connectionString

    let options = {
        PostgresFullTextOptions.defaults with
            Table = sprintf "fte_%s" (Guid.NewGuid().ToString("N").Substring(0, 16))
    }

    let factory: SparseFactory =
        fun _ ->
            let index = createWithDataSource dataSource options identity None
            index, (fun () -> (index :?> IDisposable).Dispose())

    let teardown () =
        use cmd = dataSource.CreateCommand(sprintf "DROP TABLE IF EXISTS %s;" options.Table)
        cmd.ExecuteNonQuery() |> ignore
        dataSource.Dispose()

    factory, teardown

let tests =
    testList "Phase 204 — cross-index erasure conformance" [
        match postgresConnectionString with
        | Some connectionString -> propertyTests "PostgresFullTextIndex" (postgresFactory connectionString)
        | None ->
            testList "PostgresFullTextIndex" [
                ptestCase $"skipped — {PostgresConnectionEnvVar} not set" <| fun _ -> ()
            ]
    ]