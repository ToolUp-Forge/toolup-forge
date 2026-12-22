// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.RateLimit.Tests.RedisRateLimitStoreTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Contracts
open ToolUp.RateLimit.Redis

// The Redis rate-limit store, held to the `IRateLimitStore` contract against a
// real Redis. Pending without `TOOLUP_REDIS_CONNECTION`. A prefix per store
// keeps concurrent runs against one shared Redis apart.

[<Literal>]
let private LiveConnectionEnvVar = "TOOLUP_REDIS_CONNECTION"

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let contractTests =
    match Environment.GetEnvironmentVariable LiveConnectionEnvVar with
    | null
    | "" ->
        testList "RedisRateLimitStore" [
            ptestCase $"IRateLimitStore contract — skipped ({LiveConnectionEnvVar} not set)"
            <| fun _ -> ()
        ]
    | connectionString ->
        IRateLimitStoreContract.tests "RedisRateLimitStore" (fun () ->
            RedisRateLimitStore.create
                {
                    Options.defaults with
                        ConnectionString = connectionString
                        KeyPrefix = sprintf "toolup:test:rl:%s" (Guid.NewGuid().ToString "N")
                }
                silentLogger)