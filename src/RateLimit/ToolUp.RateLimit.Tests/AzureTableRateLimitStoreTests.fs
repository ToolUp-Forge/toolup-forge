// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.RateLimit.Tests.AzureTableRateLimitStoreTests

open System
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Support.ProviderFaults
open ToolUp.RateLimit.AzureTableStorage

// The Azure Table rate-limit store: its answers over a local Table endpoint,
// and the `IRateLimitStore` contract against a real account. The live arm is
// Pending without `TOOLUP_AZURE_STORAGE_CONNECTION_STRING`, so a fresh checkout
// is green with no account.

[<Literal>]
let private LiveConnectionEnvVar = "TOOLUP_AZURE_STORAGE_CONNECTION_STRING"

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// A minimal Azure Table endpoint on loopback: the table already exists,
/// no counter entity exists yet (the first request of every window), and
/// an insert answers `insertStatus`. The real SDK client talks to it, so
/// the `RequestFailedException` the store classifies is the SDK's own,
/// raised inside the SDK's task.
type private LocalTableEndpoint(insertStatus: int) =
    let port =
        let probe = new TcpListener(IPAddress.Loopback, 0)
        probe.Start()
        let p = (probe.LocalEndpoint :?> IPEndPoint).Port
        probe.Stop()
        p

    let listener = new HttpListener()
    do listener.Prefixes.Add(sprintf "http://localhost:%d/" port)
    do listener.Start()
    let mutable inserts = 0

    let answer (ctx: HttpListenerContext) (status: int) (errorCode: string option) =
        ctx.Response.StatusCode <- status

        match errorCode with
        | Some code ->
            ctx.Response.Headers.Add("x-ms-error-code", code)
            ctx.Response.ContentType <- "application/json;odata=minimalmetadata"

            let body =
                Encoding.UTF8.GetBytes(
                    sprintf """{"odata.error":{"code":"%s","message":{"lang":"en-US","value":"%s"}}}""" code code
                )

            ctx.Response.OutputStream.Write(body, 0, body.Length)
        | None -> ctx.Response.Headers.Add("ETag", "W/\"datetime'2026-10-03T00%3A00%3A00Z'\"")

        ctx.Response.Close()

    let serve = async {
        while listener.IsListening do
            let! ctx = listener.GetContextAsync() |> Async.AwaitTask
            let path = ctx.Request.Url.AbsolutePath

            match ctx.Request.HttpMethod with
            | "POST" when path.EndsWith "/Tables" -> answer ctx 409 (Some "TableAlreadyExists")
            | "GET" -> answer ctx 404 (Some "ResourceNotFound")
            | "POST" ->
                Interlocked.Increment &inserts |> ignore

                if insertStatus = 409 then
                    answer ctx 409 (Some "EntityAlreadyExists")
                else
                    answer ctx insertStatus None
            | _ -> answer ctx 400 (Some "Unexpected")
    }

    do
        Async.Start(
            async {
                try
                    do! serve
                with _ ->
                    ()
            }
        )

    member _.ConnectionString =
        sprintf
            "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;TableEndpoint=http://localhost:%d/devstoreaccount1;"
            port

    member _.Inserts = inserts

    interface IDisposable with
        member _.Dispose() = listener.Close()

let private azureTableTests =
    let storeOver (endpoint: LocalTableEndpoint) =
        ToolUp.RateLimit.AzureTableStorage.AzureTableRateLimitStore.create
            {
                ToolUp.RateLimit.AzureTableStorage.Options.defaults with
                    ConnectionString = endpoint.ConnectionString
                    MaxRetries = 2
            }
            silentLogger

    testList "Azure Table rate-limit store" [

        testCaseAsync "the first request of a window (no counter entity: a 404) is admitted"
        <| async {
            use endpoint = new LocalTableEndpoint(204)
            let store = storeOver endpoint

            match! orEscaped (store.IncrementAndCheck(IpAddressKey "203.0.113.7", PerMinute, 10)) with
            | Ok(Ok(Admission.Admit remaining)) -> Expect.equal remaining 9 "one of ten used"
            | Ok other -> failtestf "expected Admission.Admit 9, got %A" other
            | Error escaped -> failtest escaped
        }

        testCaseAsync "a lost insert race (409) is retried, then reported as StoreUnavailable — never thrown"
        <| async {
            use endpoint = new LocalTableEndpoint(409)
            let store = storeOver endpoint

            match! orEscaped (store.IncrementAndCheck(IpAddressKey "203.0.113.7", PerMinute, 10)) with
            | Ok(Error(StoreUnavailable _)) -> ()
            | Ok other -> failtestf "expected StoreUnavailable, got %A" other
            | Error escaped -> failtest escaped

            Expect.isGreaterThan endpoint.Inserts 1 "the ETag-mismatch arm drove the retry loop"
        }
    ]

let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [ azureTableTests ]

let contractTests =
    match Environment.GetEnvironmentVariable LiveConnectionEnvVar with
    | null
    | "" ->
        testList "AzureTableRateLimitStore" [
            ptestCase $"IRateLimitStore contract — skipped ({LiveConnectionEnvVar} not set)"
            <| fun _ -> ()
        ]
    | connectionString ->
        // The pack counts concurrent increments exactly, so the store gets the
        // retries a burst on one entity needs.
        IRateLimitStoreContract.tests "AzureTableRateLimitStore" (fun () ->
            AzureTableRateLimitStore.create
                {
                    Options.defaults with
                        ConnectionString = connectionString
                        TableName = "ToolupRateLimitTest"
                        MaxRetries = 100
                }
                silentLogger)