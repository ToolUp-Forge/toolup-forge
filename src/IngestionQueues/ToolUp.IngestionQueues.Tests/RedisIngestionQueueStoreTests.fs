// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.IngestionQueues.Tests.RedisIngestionQueueStoreTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.IngestionTypes
open ToolUp.Platform.Tests.Contracts

// The Redis ingestion-queue store, held to the store contract against a real
// Redis, where the atomicity is `LMOVE` rather than a lock. Pending without
// `TOOLUP_REDIS_CONNECTION`.

let private run = Async.RunSynchronously

[<Literal>]
let private LiveConnectionEnvVar = "TOOLUP_REDIS_CONNECTION"

let private liveConnectionString =
    match Environment.GetEnvironmentVariable LiveConnectionEnvVar with
    | null
    | "" -> None
    | s -> Some s

let private liveRedisTests (connectionString: string) =
    // A GUID-suffixed prefix per store so concurrent runs against one
    // shared Redis cannot interfere, and a `MaxDeliveryAttempts` low
    // enough that the poison-document case terminates quickly.
    let newStore () =
        let options = {
            ToolUp.RAG.IngestionQueues.Redis.RedisIngestionQueueStore.RedisIngestionQueueOptions.defaults with
                KeyPrefix = sprintf "toolup:test:ingestion:%s" (Guid.NewGuid().ToString "N")
                MaxDeliveryAttempts = 3
        }

        ToolUp.RAG.IngestionQueues.Redis.RedisIngestionQueueStore.createWith connectionString options None

    let cleanup (store: IIngestionQueueStore) =
        // Drain whatever is left so the test prefix does not linger.
        let mutable draining = true

        while draining do
            match run (store.Claim(TimeSpan.FromSeconds 1.0)) with
            | Some lease -> run (store.Complete lease.LeaseId)
            | None -> draining <- false

        match box store with
        | :? IDisposable as d -> d.Dispose()
        | _ -> ()

    IIngestionQueueStoreContract.tests "live Redis store" newStore cleanup

let tests =
    testList "Phase 509 — durable ingestion queue" [
        match liveConnectionString with
        | Some connectionString -> liveRedisTests connectionString
        | None ->
            // A single Pending case so the report lists the live arm as
            // skipped rather than silently omitting it.
            testList "live Redis store" [ ptestCase $"skipped — {LiveConnectionEnvVar} not set" <| fun _ -> () ]
    ]