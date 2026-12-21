// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AIProviders.Tests.Tests.ClaudeProviderTests

open System
open System.Net
open System.Net.Http
open Expecto
open ToolUp.Platform.AI
open ToolUp.AI
open ToolUp.AIProviders.Tests.Support
open ToolUp.AIProviders.Tests.Support.ProviderTestPack

// Per-provider binding for the Claude companion. Lives in its own file
// (rather than parameterising via `testList` inside a shared file) so
// each provider's run shows up as its own labelled testList in the
// Expecto report and per-provider issues are easy to bisect.

let private spec: ProviderSpec = {
    DisplayName = "Claude (Anthropic)"
    EnvVarName = "ANTHROPIC_API_KEY"
    Descriptor = {
        Id = ClaudeAIProvider.ProviderId
        DisplayName = "Claude"
        SupportedModels = ClaudeAIProvider.KnownModels
        DefaultModel = ClaudeAIProvider.DefaultModel
        Capabilities = {
            Streaming = true
            ToolUse = true
            Vision = true
            SupportsPromptCaching = true
            SupportsTriage = true
            TriageModelId = Some ClaudeAIProvider.DefaultModel
            ProviderName = ClaudeAIProvider.ProviderId
            Model = ClaudeAIProvider.DefaultModel
        }
    }
    CreateWithApiKey = ClaudeAIProvider.createWithApiKey
    CreateWithApiKeyAndModel = ClaudeAIProvider.createWithApiKeyAndModel
    // Original Haiku 3 family — `ClaudeAIProviderWire.isVisionCapable`
    // accepts sonnet/opus/fable + haiku-4/haiku-3.5 and rejects this.
    NonVisionModel = "claude-3-haiku-20240307"
}

let private currentModels =
    testList "Claude known models" [
        test "the current model family is on KnownModels, the list served offline" {
            for id in
                [
                    "claude-fable-5-2"
                    "claude-opus-5-5"
                    "claude-sonnet-5-5"
                    "claude-haiku-5-5"
                ] do
                Expect.contains ClaudeAIProvider.KnownModels id $"KnownModels names {id}"
        }
        test "every known model is classified vision-capable" {
            for id in ClaudeAIProvider.KnownModels do
                Expect.isTrue (ClaudeAIProviderWire.isVisionCapable id) $"{id} takes image input"
        }
        test "the default model is a known model" {
            Expect.contains ClaudeAIProvider.KnownModels ClaudeAIProvider.DefaultModel "DefaultModel is on KnownModels"
        }
    ]

/// Answers every Models API request with `status` and the next of `pages`
/// (the last one repeats), and records each request's path and query.
type private ModelsHandler(status: HttpStatusCode, pages: string list) =
    inherit HttpMessageHandler()
    let requests = ResizeArray<string>()
    member _.Requests = List.ofSeq requests

    override _.SendAsync(request, _cancellationToken) = task {
        let served =
            lock requests (fun () ->
                requests.Add request.RequestUri.PathAndQuery
                requests.Count)

        let body = pages |> List.item (min (served - 1) (pages.Length - 1))
        return new HttpResponseMessage(status, Content = new StringContent(body))
    }

let private servedPage =
    """{"data":[{"type":"model","id":"claude-opus-6"},{"type":"model","id":"claude-sonnet-6"}],"has_more":false,"first_id":"claude-opus-6","last_id":"claude-sonnet-6"}"""

let private key = fun () -> async { return Some "test-key" }

let private listOver (handler: ModelsHandler) (now: unit -> DateTimeOffset) =
    let client = new HttpClient(handler, BaseAddress = Uri "https://api.anthropic.com")
    ClaudeAIProvider.modelList client key ClaudeAIProvider.ModelListTtl now

let private modelList =
    let start = DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero)

    testList "Claude model list read from the provider" [
        testCaseAsync "the fetched list is served"
        <| async {
            let handler = new ModelsHandler(HttpStatusCode.OK, [ servedPage ])
            let! models = listOver handler (fun () -> start) ()
            Expect.equal models [ "claude-opus-6"; "claude-sonnet-6" ] "the ids the Models API lists"
            Expect.equal handler.Requests [ "/v1/models?limit=1000" ] "one read of the Models API"
        }

        testCaseAsync "a failed fetch serves the literal"
        <| async {
            let handler = new ModelsHandler(HttpStatusCode.ServiceUnavailable, [ "{}" ])
            let! models = listOver handler (fun () -> start) ()
            Expect.equal models ClaudeAIProvider.KnownModels "unreachable provider: KnownModels"
        }

        testCaseAsync "a missing key serves the literal without a request"
        <| async {
            let handler = new ModelsHandler(HttpStatusCode.OK, [ servedPage ])
            let client = new HttpClient(handler, BaseAddress = Uri "https://api.anthropic.com")

            let read =
                ClaudeAIProvider.modelList
                    client
                    (fun () -> async { return None })
                    ClaudeAIProvider.ModelListTtl
                    (fun () -> start)

            let! models = read ()
            Expect.equal models ClaudeAIProvider.KnownModels "no key: KnownModels"
            Expect.isEmpty handler.Requests "nothing was asked"
        }

        testCaseAsync "the fetch is not repeated inside the cache window, and is after it"
        <| async {
            let handler = new ModelsHandler(HttpStatusCode.OK, [ servedPage ])
            let clock = ref start
            let read = listOver handler (fun () -> clock.Value)
            let! _ = read ()
            clock.Value <- start + ClaudeAIProvider.ModelListTtl - TimeSpan.FromSeconds 1.0
            let! _ = read ()
            Expect.equal handler.Requests.Length 1 "inside the window: served from the cache"
            clock.Value <- start + ClaudeAIProvider.ModelListTtl
            let! _ = read ()
            Expect.equal handler.Requests.Length 2 "at the window's end: read again"
        }

        testCaseAsync "every page is followed"
        <| async {
            let first =
                """{"data":[{"id":"claude-opus-6"}],"has_more":true,"first_id":"claude-opus-6","last_id":"claude-opus-6"}"""

            let second = """{"data":[{"id":"claude-sonnet-6"}],"has_more":false}"""
            let handler = new ModelsHandler(HttpStatusCode.OK, [ first; second ])
            let! models = listOver handler (fun () -> start) ()
            Expect.equal models [ "claude-opus-6"; "claude-sonnet-6" ] "both pages, in order"

            Expect.equal
                handler.Requests
                [ "/v1/models?limit=1000"; "/v1/models?limit=1000&after_id=claude-opus-6" ]
                "the second page is asked from the first page's last id"
        }

        test "a body with no data array is malformed" {
            Expect.isError (ClaudeAIProviderWire.parseModelPage """{"type":"error"}""") "no data array"
            Expect.isError (ClaudeAIProviderWire.parseModelPage "not json") "not JSON"
        }
    ]

let tests =
    testList "Claude" [ ProviderTestPack.tests spec; currentModels; modelList ]