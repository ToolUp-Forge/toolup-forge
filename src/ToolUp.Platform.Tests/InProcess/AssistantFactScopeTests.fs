// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.AssistantFactScopeTests

// ─── Phase 990.C — an assistant chat turn's fact tools read the request's scope ─
//
// The fact tools (`query_facts` and its two siblings) read only the
// `ResolvedScope` the platform minted for the request (Phase 797). A chat
// turn does not run its agent loop on the request: `SubmitMessage` builds a
// BACKGROUND context and the tools execute against that. So the question is
// whether the background context carries the request's resolved scope — if
// it does not, every fact tool in conversation reads the anonymous shard and
// the assistant cannot see the caller's Facts at all, whatever team they
// are in.
//
// The test drives a real turn through `SubmitMessage` with a scripted model
// that calls `query_facts`, under a request whose scope the platform
// resolved to one team, with a second team's Fact under the same subject and
// metric beside it. The tool's answer must be that team's Fact, and only it.

open System
open System.Collections.Concurrent
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.AI
open ToolUp.AI.AIAssistantHandler
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

let private queryArgs =
    """{"subject_hierarchy":"brand","subject_path":"acme","metric":"revenue"}"""

let private september: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-09")

let private revenue (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "brand"
        Path = [ "acme" ]
    }
    Metric = MetricRef "revenue"
    Value = KernelFixtures.scalar value
    Period = september
    Method = HumanAsserted "analyst"
    Evidence = {
        ResultRef = None
        InputHashes = []
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Surfaceable
}

let private assertOk (store: IFactStore) (scopeId: string) (draft: FactDraft) : Fact =
    match store.Assert(TestScope.resolved scopeId, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

/// The model: one `query_facts` call, then an answer. It records the
/// result the tool returned, which is what the test reads.
type private QueryingModel() =
    let results = ConcurrentQueue<string>()
    member _.ToolResults = List.ofSeq results

    interface IAIProvider with
        member _.Capabilities = {
            Streaming = false
            ToolUse = true
            Vision = false
            SupportsPromptCaching = false
            SupportsTriage = false
            TriageModelId = None
            ProviderName = "scripted-fact-reader"
            Model = "scripted-fact-reader-model"
        }

        member _.SendMessage(messages, _tools, _systemPrompt, _onStream, _retryPolicy) = async {
            match messages |> List.collect _.ToolResults with
            | [] ->
                return
                    Ok {
                        Content = ""
                        ToolCalls = [
                            {
                                Id = Guid.NewGuid().ToString()
                                Name = "query_facts"
                                Arguments = queryArgs
                            }
                        ]
                        StopReason = StopReason.ToolUse
                        Usage = None
                    }
            | toolResults ->
                toolResults |> List.iter (fun r -> results.Enqueue r.Content)

                return
                    Ok {
                        Content = "Read."
                        ToolCalls = []
                        StopReason = StopReason.EndTurn
                        Usage = None
                    }
        }

        member this.SendStructuredMessage(messages, tools, systemPrompt, schema, retryPolicy) =
            IAIProviderDefaults.sendStructuredViaFallback
                (this :> IAIProvider)
                messages
                tools
                systemPrompt
                schema
                retryPolicy

/// The model for a retrieval turn: it answers at once and records the
/// system prompt each call was handed.
type private PromptReadingModel() =
    let prompts = ConcurrentQueue<string option>()
    member _.Prompts = List.ofSeq prompts

    interface IAIProvider with
        member _.Capabilities = {
            Streaming = false
            ToolUse = true
            Vision = false
            SupportsPromptCaching = false
            SupportsTriage = false
            TriageModelId = None
            ProviderName = "scripted-prompt-reader"
            Model = "scripted-prompt-reader-model"
        }

        member _.SendMessage(_messages, _tools, systemPrompt, _onStream, _retryPolicy) = async {
            prompts.Enqueue systemPrompt

            return
                Ok {
                    Content = "Answered."
                    ToolCalls = []
                    StopReason = StopReason.EndTurn
                    Usage = None
                }
        }

        member this.SendStructuredMessage(messages, tools, systemPrompt, schema, retryPolicy) =
            IAIProviderDefaults.sendStructuredViaFallback
                (this :> IAIProvider)
                messages
                tools
                systemPrompt
                schema
                retryPolicy

type private ScriptedFactory(provider: IAIProvider) =
    interface IAIProviderFactory with
        member _.Available = []
        member _.PlatformDescriptors = []
        member _.PlatformDescriptor = None
        member _.Resolve _ = async { return Ok provider }
        member _.TryResolveByLabel(_, _) = async { return Ok provider }
        member _.BuildPlatform(_, _, _) = None

/// A deployment with the fact tier composed by its one knob and the
/// assistant's per-request services, as a composition root registers them.
let private servicesWith (model: IAIProvider) : ServiceProvider =
    let app =
        {
            ServerApp.empty with
                Config = {
                    ServerConfig.defaults with
                        Stores = {
                            ServerConfig.defaults.Stores with
                                FactStore = FeatureMode.Enabled
                        }
                }
        }
        |> FactsCompose.withOptions FactsComposeOptions.defaults

    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage()) |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    services.AddSingleton<IAIProviderFactory>(ScriptedFactory model) |> ignore

    let registry = AIToolRegistry.AIToolRegistry()

    registry.RegisterAll(
        app.AITools
        |> List.map (fun (definition, execute) -> AIToolRegistry.createTool definition execute)
    )

    services.AddSingleton<AIToolRegistry.AIToolRegistry>(registry) |> ignore

    services.AddSingleton<ClientToolDispatch.ClientToolDispatchRegistry>(
        ClientToolDispatch.ClientToolDispatchRegistry()
    )
    |> ignore

    services.AddSingleton<AICancellationRegistry.AICancellationRegistry>(
        AICancellationRegistry.AICancellationRegistry()
    )
    |> ignore

    let services =
        match ServerApp.serviceConfig app with
        | Some configure -> configure services
        | None -> services

    services.BuildServiceProvider()

let private storageFor (teamId: string) : StorageScope = {
    ScopeId = teamId
    Container = $"team-{teamId}"
    Persist = true
}

/// The request as the scope-resolution middleware leaves it: the storage
/// scope, the user, and the `ResolvedScope` minted from the storage scope.
let private requestFor (sp: IServiceProvider) (teamId: string) (userId: string) : HttpContext =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- sp
    let storage = storageFor teamId
    AccessContexts.stampScope ctx.Items (storage)
    ScopeResolution.remember ctx storage |> ignore
    AccessContexts.stampUserId ctx.Items (userId)
    ctx :> HttpContext

/// Poll `GetTaskStatus` until the task is terminal — bounded, so a hang
/// fails the test instead of the run.
let private awaitTerminal (api: AIAssistantApi) (taskId: Guid) = async {
    let mutable result = None
    let mutable attempts = 0

    while result.IsNone && attempts < 400 do
        match! api.GetTaskStatus taskId with
        | Some task when
            (match task.Status with
             | AITaskCompleted
             | AITaskFailed _ -> true
             | _ -> false)
            ->
            result <- Some task
        | _ ->
            attempts <- attempts + 1
            do! Async.Sleep 50

    return result
}

/// Submit one chat turn on `ctx` under `config` and wait for it to finish;
/// the task's terminal status.
let private submitTurn (config: SystemPromptBuilder.AIAssistantServerConfig option) (ctx: HttpContext) =
    let api =
        fst (
            aiAssistantApi config Map.empty (new SSEConnectionManager()) (AIAssistantHandler.AITaskStatusRegistry()) ctx
        )

    async {
        let! submitted =
            api.SubmitMessage {
                ConversationId = Guid.NewGuid()
                Content = "What was Acme's revenue in September?"
                ActiveModule = None
                ActivePage = None
                ActivePageNarrative = None
                OverrideProviderLabel = None
                Surface = FullPage
                RetrievalFilters = None
            }

        match! awaitTerminal api submitted.TaskId with
        | Some task -> return task.Status
        | None -> return failtest "the turn did not finish"
    }
    |> Async.RunSynchronously

/// Submit one chat turn on `ctx` with no prompt builder; it must complete.
let private chatTurn (ctx: HttpContext) =
    match submitTurn None ctx with
    | AITaskFailed reason -> failtestf "the turn failed: %A" reason
    | _ -> ()

/// The fact ids a `query_facts` result returned.
let private factIdsIn (result: string) : string list =
    match (JsonDocument.Parse result).RootElement.TryGetProperty "facts" with
    | true, facts ->
        facts.EnumerateArray()
        |> Seq.map (fun fact -> fact.GetProperty("factId").GetString())
        |> List.ofSeq
    | _ -> failtestf "query_facts returned no facts array: %s" result

// ─── A chat RAG turn reaches the model through its typed model input ──
//
// A live turn with the retrieval builder composed: the passage the model
// is shown is the full retrieved text inside the boundary markers, under
// the standing instruction. And a builder that reports a passage admitted
// for a scope other than the request's stops the turn before any provider
// call, because the composed prompt may carry what the input refused.

/// A document chunk longer than the Sources panel's 240-character preview.
let private passageText =
    "Contracts signed before the merger keep their original retention period of seven years. "
    |> String.replicate 4

let private documentChunk: VectorMatch = {
    ChunkId = "doc-7#0"
    Content = passageText
    Score = 0.9
    Scope = VectorScope.Deployment
    Metadata = Map.ofList [ ChunkMetadata.OriginKey, ChunkOrigin.toMetadataValue ChunkOrigin.Document ]
}

let private returning (matches: VectorMatch list) : IRetrievalPipeline.IRetrievalPipeline =
    { new IRetrievalPipeline.IRetrievalPipeline with
        member _.Retrieve _ _ = async { return matches }
        member _.Index _ _ _ = async { return () }
        member _.DeleteByScope _ = async { return () }
    }

let private configWith
    (builder: SystemPromptBuilder.SystemPromptBuilder)
    : SystemPromptBuilder.AIAssistantServerConfig =
    {
        Branding = {
            Name = "Assistant"
            Icon = ""
            ShowSidePanel = false
        }
        SystemPrompt = Some builder
        Limits = SystemPromptBuilder.AgentLoopLimits.defaults
        AISurfaceDerivation = TrustClient
    }

let private retrievalTurnTests =
    testList "a chat RAG turn reaches the model through its typed model input" [

        test "the model is shown the full passage inside the boundary markers" {
            let model = PromptReadingModel()
            let sp = servicesWith model
            let team = "team-" + Guid.NewGuid().ToString "N"

            let builder =
                ToolUp.RAG.RAGPromptBuilder.withRetrieval
                    RetrievalDefaults.defaults
                    None
                    None
                    (returning [ documentChunk ])

            match submitTurn (Some(configWith builder)) (requestFor sp team "alice") with
            | AITaskFailed reason -> failtestf "the turn failed: %A" reason
            | _ -> ()

            match model.Prompts with
            | Some prompt :: _ ->
                Expect.stringContains
                    prompt
                    (PassageFraming.OpenMarker
                     + "\n"
                     + passageText
                     + "\n"
                     + PassageFraming.CloseMarker)
                    "the whole passage, framed"

                Expect.stringContains prompt PassageFraming.Instruction "under the standing instruction"
            | other -> failtestf "expected the model to be called with a system prompt, got %A" other
        }

        test "a passage admitted for another scope stops the turn before the model is called" {
            let model = PromptReadingModel()
            let sp = servicesWith model
            let team = "team-" + Guid.NewGuid().ToString "N"

            // A builder that writes a passage into the prompt and reports it
            // as admitted for a scope the request did not resolve to.
            let builder: SystemPromptBuilder.SystemPromptBuilder =
                fun context -> async {
                    let verdict =
                        ModelInput.disclosePassage
                            (TestScope.resolved "some-other-team")
                            "doc-9#0"
                            "another team's figures"
                            None
                            UntrustedDocument

                    SystemPromptBuilder.PromptGrounding.report context { Facts = []; Passages = [ verdict ] }

                    return "Relevant context:\n\nanother team's figures"
                }

            match submitTurn (Some(configWith builder)) (requestFor sp team "alice") with
            | AITaskFailed _ -> ()
            | other -> failtestf "the turn should have been stopped, it ended %A" other

            Expect.isEmpty model.Prompts "the model was never called"
        }
    ]

let tests =
    testList "Phase 990.C — an assistant chat turn's fact tools read the request's scope" [

        test "query_facts in a chat turn reads the team the request resolved to, and no other team" {
            let model = QueryingModel()
            let sp = servicesWith model
            let store = sp.GetRequiredService<IFactStore>()
            let teamA = "team-" + Guid.NewGuid().ToString "N"
            let teamB = "team-" + Guid.NewGuid().ToString "N"

            let ours = assertOk store teamA (revenue 1250m)
            let theirs = assertOk store teamB (revenue 9999m)

            chatTurn (requestFor sp teamA "alice")

            match model.ToolResults with
            | [ result ] ->
                let ids = factIdsIn result
                Expect.equal ids [ ours.FactId ] "the tool read the requesting team's Fact"
                Expect.isFalse (List.contains theirs.FactId ids) "and never another team's"
            | other -> failtestf "expected exactly one query_facts result, got %A" other
        }

        test "a chat turn on a request the platform resolved no scope for reads the anonymous shard — nothing" {
            let model = QueryingModel()
            let sp = servicesWith model
            let store = sp.GetRequiredService<IFactStore>()
            let team = "team-" + Guid.NewGuid().ToString "N"
            assertOk store team (revenue 1250m) |> ignore

            // The storage scope is on the request, but no `ResolvedScope` is:
            // the fact door must not promote the one into the other.
            let ctx = DefaultHttpContext()
            ctx.RequestServices <- sp
            AccessContexts.stampScope ctx.Items ((storageFor team))
            AccessContexts.stampUserId ctx.Items ("alice")
            chatTurn (ctx :> HttpContext)

            match model.ToolResults with
            | [ result ] -> Expect.isEmpty (factIdsIn result) "an unresolved request reads no team's Facts"
            | other -> failtestf "expected exactly one query_facts result, got %A" other
        }

        retrievalTurnTests
    ]