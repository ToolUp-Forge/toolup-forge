// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.EmbeddingProviders.Tests.OpenAIEmbeddingFaultTests

open System
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Support.ProviderFaults

// The OpenAI embedding provider's retries: a transport failure is an attempt
// like any other, and a caller's per-call override replaces the provider's own
// policy. The query gate over a retrying provider is the Platform pack's, over
// a fake.

/// Faults the first `failures` sends, then answers `ok ()`.
type private FlakyHandler(failures: int, ok: unit -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    let mutable sends = 0
    member _.Sends = sends

    override _.SendAsync(_request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> =
        let n = Interlocked.Increment &sends

        if n <= failures then
            Task.FromException<HttpResponseMessage>(HttpRequestException("connection refused"))
        else
            Task.FromResult(ok ())

/// Answers each request from a script indexed by request number (0-based)
/// and counts the requests that reached the wire.
type private ScriptedHandler(respond: int -> System.Net.Http.HttpResponseMessage) =
    inherit System.Net.Http.HttpMessageHandler()
    let mutable requests = 0
    member _.Requests = Volatile.Read(&requests)

    override _.SendAsync(_request, _ct) =
        let n = Interlocked.Increment(&requests) - 1
        Tasks.Task.FromResult(respond n)

let private embeddingOk () =
    new System.Net.Http.HttpResponseMessage(
        Net.HttpStatusCode.OK,
        Content =
            new System.Net.Http.StringContent(
                "{\"data\":[{\"index\":0,\"embedding\":[0.5,0.5,0.5]}]}",
                Text.Encoding.UTF8,
                "application/json"
            )
    )

let private embeddingUnavailable () =
    new System.Net.Http.HttpResponseMessage(
        Net.HttpStatusCode.ServiceUnavailable,
        Content = new System.Net.Http.StringContent("upstream is down")
    )

/// Fails twice with a 503, then answers.
let private failsTwice (n: int) =
    if n < 2 then embeddingUnavailable () else embeddingOk ()

let private keyStore =
    { new ToolUp.Platform.Secrets.ISecretStore with
        member _.GetSecret(_, _) = async { return Some "sk-test" }
        member _.SetSecret(_, _, _) = async { return Error "read-only" }
        member _.DeleteSecret(_, _) = async { return Ok() }
        member _.ListKeys _ = async { return [] }
    }

/// An OpenAI embedder over `handler` with three attempts and `backoff`
/// before the second (doubling before the third), no jitter.
let private openAiOverWith (backoff: TimeSpan) (handler: ScriptedHandler) =
    let client =
        new System.Net.Http.HttpClient(handler, BaseAddress = Uri("https://api.openai.invalid"))

    OpenAIEmbeddingProvider.OpenAIEmbeddingOptions.defaults
    |> OpenAIEmbeddingProvider.withEmbedderModel "test-embedding-model" 3
    |> OpenAIEmbeddingProvider.withEmbedderRetryPolicy {
        MaxAttempts = 3
        InitialBackoff = backoff
        MaxBackoff = TimeSpan.FromSeconds 30.0
        JitterFactor = 0.0
    }
    |> OpenAIEmbeddingProvider.createWithClient client keyStore

let private embeddingTests =
    testList "OpenAI embedding provider" [

        testCaseAsync "a refused connection is a TRANSIENT attempt — retried, not thrown on the first try"
        <| async {
            let ok () =
                let vector = String.Join(",", Array.create 1536 "0.5")

                new HttpResponseMessage(
                    HttpStatusCode.OK,
                    Content =
                        new StringContent(
                            sprintf "{\"data\":[{\"index\":0,\"embedding\":[%s]}]}" vector,
                            Encoding.UTF8,
                            "application/json"
                        )
                )

            let handler = new FlakyHandler(1, ok)
            use client = new HttpClient(handler, BaseAddress = Uri "https://api.openai.invalid")

            let options =
                OpenAIEmbeddingProvider.OpenAIEmbeddingOptions.defaults
                |> OpenAIEmbeddingProvider.withEmbedderRetryPolicy {
                    EmbedderRetryPolicy.noRetry with
                        MaxAttempts = 2
                        InitialBackoff = TimeSpan.FromMilliseconds 1.0
                        MaxBackoff = TimeSpan.FromMilliseconds 1.0
                }

            let provider =
                OpenAIEmbeddingProvider.createWithClient client (AnySecretStore()) options

            match! orEscaped (provider.GenerateEmbedding "text") with
            | Ok vector -> Expect.equal vector.Length 1536 "the retry succeeded"
            | Error escaped -> failtest escaped

            Expect.equal handler.Sends 2 "the transport failure was retried under the policy"
        }
    ]

let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [ embeddingTests ]

let callOverrideTests =
    IEmbeddingProviderCallOverrideContract.tests "OpenAIEmbeddingProvider" (fun () ->
        let handler = new ScriptedHandler(failsTwice)

        {
            Provider = openAiOverWith (TimeSpan.FromMilliseconds 1.0) handler
            Requests = fun () -> handler.Requests
        })