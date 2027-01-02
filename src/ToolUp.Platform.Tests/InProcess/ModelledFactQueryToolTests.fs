// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactQueryToolTests

open System
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract.Fixtures
open ToolUp.Facts

module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

// ─── The assistant's modelled-fact tools ─────────────────────────────
//
// `query_modelled_facts` and `list_modelled_fact_models` read the modelled
// fact store and nothing else. Over one blob backend holding both stores, a
// shop's observed revenue and its modelled revenue for the same week: the
// modelled tool answers only the model's record, with its `mfact:` reference,
// provenance, run mode and uncertainty, and `query_facts` answers only the
// observation. A record is read only in its own scope, and a restricted one is
// withheld as its id and policy.

type private Fixture = {
    Facts: IFactStore
    Modelled: IModelledFactStore
    Disclosure: IFactDisclosureGate
    Scope: ResolvedScope
}

let private fixture () : Fixture =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let blob = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let facts = BlobFactStore.create blob events

    {
        Facts = facts
        Modelled = BlobModelledFactStore.create blob events
        Disclosure = FactDisclosureGate.create facts events
        Scope = TestScope.resolved (newScope ())
    }

let private publishIn (f: Fixture) (scope: ResolvedScope) (records: ModelledFact list) : ModelledFact list =
    match f.Modelled.Publish(scope, records) |> Async.RunSynchronously with
    | Ok stored -> stored
    | Error e -> failtestf "publish failed: %s" (FactStoreError.describe e)

let private publish (f: Fixture) records = publishIn f f.Scope records

/// A shop's modelled revenue for one week, with an interval: 1,248,300.
let private withInterval (fact: ModelledFact) : ModelledFact = {
    fact with
        Uncertainty =
            Some {
                StandardError = Some(DecimalText.ofDecimal 12_000m)
                Lower = Some(DecimalText.ofDecimal 1_224_000m)
                Upper = Some(DecimalText.ofDecimal 1_272_000m)
                ConfidenceLevel = Some(DecimalText.ofDecimal 0.95m)
                DistributionSummary = None
                Method = "analytic"
            }
}

/// An observed sale for the same shop and week: 1,180,000.
let private observe (f: Fixture) : Fact =
    let draft: FactDraft = {
        Subject = {
            Hierarchy = "site"
            Path = [ "north"; "s1" ]
        }
        Metric = MetricRef "revenue"
        Value = KernelFixtures.scalar 1_180_000m
        Period = KernelFixtures.period (weekStart 0) (weekStart 1) None
        Method = HumanAsserted "analyst"
        Evidence = {
            ResultRef = None
            InputHashes = []
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Surfaceable
    }

    match f.Facts.Assert(f.Scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private parse (text: string) =
    (JsonDocument.Parse text).RootElement.Clone()

let private query (f: Fixture) (scope: ResolvedScope) (argsJson: string) =
    ModelledFactQueryTool.queryWith f.Modelled f.Disclosure None scope "reader" argsJson
    |> Async.RunSynchronously
    |> parse

let private list (f: Fixture) (argsJson: string) =
    ModelledFactQueryTool.listWith f.Modelled f.Disclosure f.Scope "reader" argsJson
    |> Async.RunSynchronously
    |> parse

let private items (el: JsonElement) (name: string) : JsonElement list =
    el.GetProperty(name).EnumerateArray() |> Seq.map _.Clone() |> List.ofSeq

let private text (el: JsonElement) (name: string) = el.GetProperty(name).GetString()

let private errorOf (el: JsonElement) =
    match el.TryGetProperty "error" with
    | true, e -> e.GetString()
    | _ -> failtestf "expected an error answer, got %s" (el.GetRawText())

let private revenue = """{"metric":"revenue"}"""

/// A request context whose services are `services` and whose scope and caller
/// are stamped as the scope-resolution middleware stamps them.
let private contextFor (services: IServiceProvider) : HttpContext =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services
    let scopeId = newScope ()

    let scope: StorageScope = {
        ScopeId = scopeId
        Container = "container-" + scopeId
        Persist = true
    }

    AccessContexts.stampScope ctx.Items scope
    ScopeResolution.remember ctx scope |> ignore
    AccessContexts.stampUserId ctx.Items "reader"
    ctx :> HttpContext

let private declarationTests =
    testList "declarations" [

        test "both tools read facts on the server, on both surfaces, under the modelled store's source" {
            for definition in [ ModelledFactQueryTool.queryDefinition; ModelledFactQueryTool.listDefinition ] do
                Expect.equal definition.Location ServerResident "runs on the server"
                Expect.equal definition.Surface Both "offered on both AI surfaces"
                Expect.equal definition.SourceModule ModelledFactEvents.SourceModule "the modelled store's source"
                Expect.equal definition.Effects ToolEffectDeclaration.readFacts "declared to carry figures"
                Expect.isNone definition.EmitsActions "chat-only tool"

            Expect.equal
                [
                    ModelledFactQueryTool.queryDefinition.Name
                    ModelledFactQueryTool.listDefinition.Name
                ]
                [ "query_modelled_facts"; "list_modelled_fact_models" ]
                "the tool names"

            Expect.equal
                (ModelledFactQueryTool.queryDefinition.Parameters
                 |> List.filter _.Required
                 |> List.map _.Name)
                [ "metric" ]
                "only the metric is required"
        }

        test "the run-mode parameter names every run mode the kernel has" {
            let runMode =
                ModelledFactQueryTool.queryDefinition.Parameters
                |> List.find (fun p -> p.Name = "run_mode")

            for mode in ModelRunMode.all do
                Expect.stringContains runMode.Description (ModelRunMode.code mode) "each run mode is named"
        }

        test "withModelledFactTools declares both tools once, and nothing else declares them" {
            let names (app: ServerApp) =
                app.AITools
                |> List.map (fun (d, _) -> d.Name)
                |> List.filter (fun n -> n.Contains "modelled")

            let tier =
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
                |> FactsCompose.withModelledFactStore

            Expect.isEmpty (names tier) "the fact tier and the modelled store declare no modelled tool"

            let armed =
                tier |> FactsCompose.withModelledFactTools |> FactsCompose.withModelledFactTools

            Expect.equal
                (names armed)
                [ "query_modelled_facts"; "list_modelled_fact_models" ]
                "declared once, in order, however often composed"

            Expect.isTrue
                (armed.AITools
                 |> List.exists (fun (d, _) -> d.Name = FactQueryTool.definition.Name))
                "query_facts stands beside them, unchanged"
        }
    ]

let private isolationTests =
    testList "isolation from the observed store" [

        test "the modelled tool answers the model's record and never the observation; query_facts the reverse" {
            let f = fixture ()
            let observed = observe f

            let modelled =
                publish f [ modelled "s1" "revenue" 0 1_248_300m shopModel ] |> List.exactlyOne

            let answer = query f f.Scope revenue
            let records = items answer "modelledFacts"

            Expect.equal
                (records |> List.map (fun r -> text r "modelledFactId"))
                [ modelled.ModelledFactId ]
                "only the modelled record"

            Expect.equal (text records.Head "reference") ("mfact:" + modelled.ModelledFactId) "cited as mfact:"
            Expect.equal (text records.Head "rendering") "1248300" "its own value"
            Expect.isFalse (answer.GetRawText().Contains observed.FactId) "the observation's id is nowhere"
            Expect.isFalse (answer.GetRawText().Contains "\"factId\"") "no record is shaped as an observed fact"

            let observedAnswer =
                FactQueryTool.executeWith
                    f.Facts
                    f.Disclosure
                    None
                    (fun () -> DateTime.UtcNow)
                    f.Scope
                    "reader"
                    """{"subject_hierarchy":"site","subject_path":"north>s1","metric":"revenue"}"""
                |> Async.RunSynchronously
                |> parse

            Expect.equal
                (items observedAnswer "facts" |> List.map (fun r -> text r "factId"))
                [ observed.FactId ]
                "query_facts answers the observation alone"

            Expect.isFalse
                (observedAnswer.GetRawText().Contains modelled.ModelledFactId)
                "and never the modelled record"
        }

        test "the registered executor reads no IFactStore: a container without one answers" {
            let f = fixture ()
            let services = ServiceCollection()
            services.AddSingleton<IModelledFactStore>(f.Modelled) |> ignore
            services.AddSingleton<IFactDisclosureGate>(f.Disclosure) |> ignore
            let ctx = contextFor (services.BuildServiceProvider())
            let scope = ScopeResolution.forRequest ctx
            let published = publishIn f scope [ modelled "s1" "revenue" 0 1_248_300m shopModel ]

            let answer =
                ModelledFactQueryTool.executeQuery ctx revenue
                |> Async.RunSynchronously
                |> parse

            Expect.equal
                (items answer "modelledFacts" |> List.map (fun r -> text r "modelledFactId"))
                (ids published)
                "answered from the modelled store alone"

            Expect.isNone
                (ServiceComposition.tryService<IFactStore> ctx.RequestServices)
                "no observed store was there to read"
        }

        test "without a modelled store, or without the fact tier's gate, each tool answers its named refusal" {
            let f = fixture ()
            let none = contextFor (ServiceCollection().BuildServiceProvider())

            let storeOnly =
                let services = ServiceCollection()
                services.AddSingleton<IModelledFactStore>(f.Modelled) |> ignore
                contextFor (services.BuildServiceProvider())

            for execute, name in
                [
                    ModelledFactQueryTool.executeQuery, "query_modelled_facts"
                    ModelledFactQueryTool.executeList, "list_modelled_fact_models"
                ] do
                let noStore = execute none revenue |> Async.RunSynchronously |> parse |> errorOf
                Expect.stringContains noStore "No modelled fact store" "names the missing store"
                Expect.stringContains noStore name "names the tool"

                let noGate = execute storeOnly revenue |> Async.RunSynchronously |> parse |> errorOf
                Expect.stringContains noGate "disclosure gate" "names the missing gate"
        }
    ]

let private provenanceTests =
    testList "provenance" [

        test "a record carries the model's provenance, its run mode, its uncertainty and its inputs" {
            let f = fixture ()

            let record =
                publish f [ withInterval (modelled "s1" "revenue" 0 1_248_300m shopModel) ]
                |> List.exactlyOne

            let answer = query f f.Scope revenue |> fun a -> (items a "modelledFacts").Head
            let model = answer.GetProperty "model"

            Expect.equal (text model "modelId") "shop-response" "model id"
            Expect.equal (text model "modelVersion") "2026-06" "model version"
            Expect.equal (text model "specHash") shopModel.SpecHash "specification hash"
            Expect.equal (text model "datasetVintageHash") shopModel.DatasetVintageHash "dataset vintage"
            Expect.equal (text model "provider") "provider.reference" "provider"
            Expect.equal (text model "runMode") "promoted" "run mode, as the wire spells it"

            let interval = answer.GetProperty "uncertainty"
            Expect.equal (text interval "method") "analytic" "uncertainty method"
            Expect.equal (text interval "lower") "1224000" "lower bound"
            Expect.equal (text interval "upper") "1272000" "upper bound"
            Expect.equal (text interval "confidenceLevel") "0.95" "coverage"
            Expect.equal (text interval "standardError") "12000" "standard error"

            Expect.equal
                (items answer "inputs" |> List.map _.GetString())
                record.Evidence.InputHashes
                "the inputs by content hash"

            Expect.equal (text answer "subject") (Fact.subjectRendering record.Subject) "the subject"
            Expect.equal (text answer "periodFrom") ((weekStart 0).ToString "o") "the period"
        }

        test "a record stating no uncertainty says so" {
            let f = fixture ()
            publish f [ modelled "s1" "revenue" 0 1_248_300m shopModel ] |> ignore
            let answer = (items (query f f.Scope revenue) "modelledFacts").Head
            Expect.equal (answer.GetProperty "uncertainty").ValueKind JsonValueKind.Null "no uncertainty"
        }

        test "the filters choose a model, a vintage, a run mode and a subject" {
            let f = fixture ()
            let preview = model "shop-response" "2026-07" RefitPreview

            let promoted, refit, other =
                match
                    publish f [
                        modelled "s1" "revenue" 0 100m shopModel
                        modelled "s1" "revenue" 0 105m preview
                        modelled "s2" "revenue" 0 90m shopModel
                    ]
                with
                | [ a; b; c ] -> a, b, c
                | other -> failtestf "three records, got %A" other

            let idsFor args =
                items (query f f.Scope args) "modelledFacts"
                |> List.map (fun r -> text r "modelledFactId")
                |> Set.ofList

            Expect.equal
                (idsFor """{"metric":"revenue","run_mode":"refitPreview"}""")
                (set [ refit.ModelledFactId ])
                "the preview alone"

            Expect.equal
                (idsFor """{"metric":"revenue","model_id":"shop-response","model_version":"2026-06"}""")
                (set [ promoted.ModelledFactId; other.ModelledFactId ])
                "one vintage"

            Expect.equal
                (idsFor """{"metric":"revenue","subject_hierarchy":"site","subject_path":"north>s2"}""")
                (set [ other.ModelledFactId ])
                "one subject"

            Expect.isEmpty (idsFor """{"metric":"margin"}""") "another metric answers nothing"
        }

        test "the arguments are refused, naming what is wrong" {
            let f = fixture ()

            for args, fragment in
                [
                    "{}", "metric"
                    """{"metric":"revenue","subject_path":"north>s1"}""", "subject_hierarchy"
                    """{"metric":"revenue","run_mode":"draft"}""", "run_mode"
                    """{"metric":"revenue","period_from":"2026-02-01","period_to":"2026-01-01"}""", "period_from"
                    "[]", "JSON object"
                ] do
                Expect.stringContains (errorOf (query f f.Scope args)) fragment (sprintf "refuses %s" args)

            Expect.stringContains
                (errorOf (list f """{"run_mode":"draft"}"""))
                "run_mode"
                "the listing refuses an unknown run mode"
        }
    ]

let private scopeTests =
    testList "scope and disclosure" [

        test "a record is read only in the scope that published it" {
            let f = fixture ()
            publish f [ modelled "s1" "revenue" 0 1_248_300m shopModel ] |> ignore
            let elsewhere = TestScope.resolved (newScope ())

            Expect.isEmpty (items (query f elsewhere revenue) "modelledFacts") "another scope reads nothing"

            let listed =
                ModelledFactQueryTool.listWith f.Modelled f.Disclosure elsewhere "reader" "{}"
                |> Async.RunSynchronously
                |> parse

            Expect.isEmpty (items listed "models") "and lists no model"
        }

        test "a restricted record is withheld as its id and policy, never its value or its reference" {
            let f = fixture ()

            let restricted =
                publish f [
                    {
                        modelled "s1" "revenue" 0 1_248_300m shopModel with
                            Disclosure = Restricted "board-only"
                    }
                ]
                |> List.exactlyOne

            let answer = query f f.Scope revenue
            Expect.isEmpty (items answer "modelledFacts") "nothing is disclosed"

            let marker = (items answer "withheld") |> List.exactlyOne
            Expect.equal (text marker "modelledFactId") restricted.ModelledFactId "the withheld id"
            Expect.equal (text marker "policyRef") "board-only" "the restricting policy"
            Expect.isFalse (answer.GetRawText().Contains "1248300") "never the value"
            Expect.isFalse (answer.GetRawText().Contains "mfact:") "never a reference to cite"
        }
    ]

let private listTests =
    testList "list_modelled_fact_models" [

        test "lists each model version and run mode with its metrics and counts, naming no withheld metric" {
            let f = fixture ()
            let preview = model "shop-response" "2026-07" ExtendedPreview

            publish f [
                modelled "s1" "revenue" 0 100m shopModel
                modelled "s2" "units" 0 40m shopModel
                {
                    modelled "s1" "margin" 0 30m shopModel with
                        Disclosure = Restricted "board-only"
                }
                modelled "s1" "revenue" 1 110m preview
            ]
            |> ignore

            let models = items (list f "{}") "models"

            Expect.equal
                (models
                 |> List.map (fun m ->
                     let model = m.GetProperty "model"
                     text model "modelVersion", text model "runMode"))
                [ "2026-06", "promoted"; "2026-07", "extendedPreview" ]
                "one entry per version and run mode, in order"

            let promoted = models.Head

            Expect.equal
                (items promoted "metrics" |> List.map _.GetString())
                [ "revenue"; "units" ]
                "the readable metrics only"

            Expect.equal (promoted.GetProperty("records").GetInt32()) 2 "readable records"
            Expect.equal (promoted.GetProperty("withheld").GetInt32()) 1 "withheld records"

            let previewOnly = items (list f """{"run_mode":"extendedPreview"}""") "models"
            Expect.equal previewOnly.Length 1 "the run-mode filter"

            let unitsOnly = items (list f """{"metric":"units"}""") "models"
            Expect.equal (items unitsOnly.Head "metrics" |> List.map _.GetString()) [ "units" ] "the metric filter"
        }
    ]

// ─── The answer gate checks a modelled figure ────────────────────────
//
// The answer gate verifies a figure the assistant states against the record
// the turn's `mfact:` reference names, re-read through the kind the tools'
// builder registers, in the turn's scope and through the tools' disclosure
// judgement. A withheld record verifies nothing and puts no rendering in the
// turn; without the builder no kind is registered.

/// The services a composition builds, over one in-memory blob backend.
let private servicesOf (app: ServerApp) : ServiceProvider =
    let services = ServiceCollection()

    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage.InMemoryBlobStorage())
    |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    services.BuildServiceProvider()

let private factTier =
    ServerApp.empty
    |> FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            EnableStore = true
    }

let private mfactKinds (sp: IServiceProvider) =
    sp.GetServices<ICitableReferenceKind>()
    |> List.ofSeq
    |> List.filter (fun k -> k.Kind = ModelledFactCitation.ReferenceKind)

/// The answer gate's verdict on `answer` after `query_modelled_facts` ran in
/// `scope` over the composed services, read exactly as a chat turn reads it.
let private verdictOn (sp: IServiceProvider) (scope: ResolvedScope) (answer: string) =
    let content =
        ModelledFactQueryTool.queryWith
            (sp.GetRequiredService<IModelledFactStore>())
            (sp.GetRequiredService<IFactDisclosureGate>())
            None
            scope
            "reader"
            revenue
        |> Async.RunSynchronously

    let references =
        ToolUp.AI.AnswerVerifier.resolveReferencesIn
            (sp.GetServices<ICitableReferenceKind>() |> List.ofSeq)
            scope.ScopeId
            scope
            "reader"
            (ToolUp.AI.AnswerVerifier.toolResultReferences content)
        |> Async.RunSynchronously

    let turn = {
        ToolUp.AI.AnswerVerifier.AnswerTurn.ofFacts (ToolUp.AI.AnswerVerifier.toolResultFacts content) with
            References = references
            ResultCounts = ToolUp.AI.AnswerVerifier.toolResultCounts content
    }

    ToolUp.AI.AnswerVerifier.NumericFidelity.verifyTurn answer turn None "Strict"

let private publishInto (sp: IServiceProvider) (scope: ResolvedScope) (records: ModelledFact list) =
    match
        sp.GetRequiredService<IModelledFactStore>().Publish(scope, records)
        |> Async.RunSynchronously
    with
    | Ok stored -> stored
    | Error e -> failtestf "publish failed: %s" (FactStoreError.describe e)

let private answerGateTests =
    testList "the answer gate" [

        test "Phase 1558 a modelled figure the tool returned verifies under strict, named by its mfact: reference" {
            let sp =
                servicesOf (
                    factTier
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withModelledFactTools
                )

            let scope = TestScope.resolved (newScope ())

            let fact =
                publishInto sp scope [ modelled "s1" "revenue" 0 1_248_300m shopModel ]
                |> List.exactlyOne

            let stated = verdictOn sp scope "The model puts revenue at 1,248,300."

            Expect.equal
                (stated.Numbers |> List.map (fun n -> n.Verdict, n.AdmittedBy))
                [
                    ToolUp.AI.NumberVerified,
                    Some(ToolUp.AI.ModelledReference(ModelledFactCitation.reference fact, "promoted"))
                ]
                "verified against the record its reference names, carrying its run mode"

            let misstated = verdictOn sp scope "The model puts revenue at 1,300,000."
            Expect.equal misstated.Verified 0 "a figure the record does not hold is unverified"
        }

        test "Phase 1558 a withheld record verifies nothing and discloses nothing" {
            let sp =
                servicesOf (
                    factTier
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withModelledFactTools
                )

            let scope = TestScope.resolved (newScope ())

            let restricted =
                publishInto sp scope [
                    {
                        modelled "s1" "revenue" 0 1_248_300m shopModel with
                            Disclosure = Restricted "board-only"
                    }
                ]
                |> List.exactlyOne

            let resolved =
                ToolUp.AI.AnswerVerifier.resolveReferencesIn
                    (sp.GetServices<ICitableReferenceKind>() |> List.ofSeq)
                    scope.ScopeId
                    scope
                    "reader"
                    [ ModelledFactCitation.reference restricted ]
                |> Async.RunSynchronously

            Expect.isEmpty resolved "a withheld reference resolves nothing, so no rendering reaches the turn"

            Expect.equal
                (verdictOn sp scope "The model puts revenue at 1,248,300.").Verified
                0
                "and its value admits nothing"
        }

        test "Phase 1558 a record is resolved only in the turn's own scope" {
            let sp =
                servicesOf (
                    factTier
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withModelledFactTools
                )

            let fact =
                publishInto sp (TestScope.resolved (newScope ())) [ modelled "s1" "revenue" 0 1_248_300m shopModel ]
                |> List.exactlyOne

            let elsewhere = TestScope.resolved (newScope ())

            let resolved =
                ToolUp.AI.AnswerVerifier.resolveReferencesIn
                    (sp.GetServices<ICitableReferenceKind>() |> List.ofSeq)
                    elsewhere.ScopeId
                    elsewhere
                    "reader"
                    [ ModelledFactCitation.reference fact ]
                |> Async.RunSynchronously

            Expect.isEmpty resolved "another scope's record resolves nothing"
        }

        test "Phase 1558 the kind is registered with the tools, once, and absent without them" {
            let withStore = factTier |> FactsCompose.withModelledFactStore

            Expect.isEmpty (mfactKinds (servicesOf withStore)) "a modelled fact store alone registers no kind"

            Expect.equal
                (mfactKinds (
                    servicesOf (
                        withStore
                        |> FactsCompose.withModelledFactTools
                        |> FactsCompose.withModelledFactTools
                    )
                 )
                 |> List.length)
                1
                "the tools' builder registers one, however often composed"
        }

        test "Phase 1558 without a modelled fact store the registered kind resolves nothing" {
            let sp = servicesOf (factTier |> FactsCompose.withModelledFactTools)
            let id = String.replicate 64 "a"

            let resolved =
                ToolUp.AI.AnswerVerifier.resolveReferencesIn
                    (sp.GetServices<ICitableReferenceKind>() |> List.ofSeq)
                    "scope"
                    (TestScope.resolved (newScope ()))
                    "reader"
                    [ ModelledFactCitation.ReferenceKind + ":" + id ]
                |> Async.RunSynchronously

            Expect.isEmpty resolved "no store, nothing to verify against"
        }

        test
            "by default chat verifies promoted, frozen, extendedPreview and refitPreview, naming each run mode on the verdict" {
            for mode in [ Promoted; Frozen; ExtendedPreview; RefitPreview ] do
                let sp =
                    servicesOf (
                        factTier
                        |> FactsCompose.withModelledFactStore
                        |> FactsCompose.withModelledFactTools
                    )

                let scope = TestScope.resolved (newScope ())
                let code = ModelRunMode.code mode

                let fact =
                    publishInto sp scope [ modelled "s1" "revenue" 0 1_248_300m (model "shop-response" "2026-07" mode) ]
                    |> List.exactlyOne

                let stated = verdictOn sp scope "The model puts revenue at 1,248,300."

                Expect.equal
                    (stated.Numbers |> List.map (fun n -> n.Verdict, n.AdmittedBy))
                    [
                        ToolUp.AI.NumberVerified,
                        Some(ToolUp.AI.ModelledReference(ModelledFactCitation.reference fact, code))
                    ]
                    $"chat default verifies {code} and carries the run mode"

                let isPreview = mode = ExtendedPreview || mode = RefitPreview

                Expect.equal
                    (ToolUp.AI.AnswerVerification.hasPreviewModelled stated)
                    isPreview
                    $"preview flag matches {code}"

                Expect.equal
                    (ToolUp.AI.AnswerVerification.previewModelledRunModes stated)
                    (if isPreview then [ code ] else [])
                    $"preview run modes list for {code}"
        }

        test
            "when AssistantRunModes is ApprovedOnly, chat verifies promoted and frozen and refuses extendedPreview and refitPreview" {
            let approvedOnlyApp =
                factTier
                |> FactsCompose.withModelledFactStore
                |> FactsCompose.withModelledFactTools
                |> FactsCompose.withModelledRunModes {
                    ModelledRunModePolicy.defaults with
                        AssistantRunModes = ModelledRunModeAdmission.ApprovedOnly
                }

            for mode in [ Promoted; Frozen ] do
                let sp = servicesOf approvedOnlyApp
                let scope = TestScope.resolved (newScope ())
                let code = ModelRunMode.code mode

                let fact =
                    publishInto sp scope [ modelled "s1" "revenue" 0 1_248_300m (model "shop-response" "2026-07" mode) ]
                    |> List.exactlyOne

                let stated = verdictOn sp scope "The model puts revenue at 1,248,300."

                Expect.equal
                    (stated.Numbers |> List.map (fun n -> n.Verdict, n.AdmittedBy))
                    [
                        ToolUp.AI.NumberVerified,
                        Some(ToolUp.AI.ModelledReference(ModelledFactCitation.reference fact, code))
                    ]
                    $"approved mode {code} still verifies under ApprovedOnly"

            for mode in [ ExtendedPreview; RefitPreview ] do
                let sp = servicesOf approvedOnlyApp
                let scope = TestScope.resolved (newScope ())
                let code = ModelRunMode.code mode

                let fact =
                    publishInto sp scope [ modelled "s1" "revenue" 0 1_248_300m (model "shop-response" "2026-07" mode) ]
                    |> List.exactlyOne

                let resolved =
                    ToolUp.AI.AnswerVerifier.resolveReferencesIn
                        (sp.GetServices<ICitableReferenceKind>() |> List.ofSeq)
                        scope.ScopeId
                        scope
                        "reader"
                        [ ModelledFactCitation.reference fact ]
                    |> Async.RunSynchronously

                Expect.isEmpty resolved $"preview mode {code} resolves nothing under ApprovedOnly"

                let stated = verdictOn sp scope "The model puts revenue at 1,248,300."
                Expect.equal stated.Verified 0 $"preview mode {code} is refused under ApprovedOnly"
        }
    ]

let private narrative =
    GroundedNarrativeDefinition.create
        "daily"
        "Daily insights"
        "trade"
        "narrator"
        "Daily insights"
        "Summarise yesterday's revenue."
        [
            {
                Id = "summary"
                Heading = "Summary"
                Guidance = "Revenue, observed and modelled."
            }
        ]

let private narrativeTests =
    testList "a grounded narrative run" [

        test "a run given query_modelled_facts is told to cite a modelled figure as mfact:" {
            let prompt =
                ToolUp.AI.GroundedNarrativeRun.systemPrompt narrative [
                    FactQueryTool.definition.Name
                    ModelledFactQueryTool.QueryName
                ]

            Expect.stringContains
                prompt
                $"call {ModelledFactQueryTool.QueryName}"
                "the instruction names the modelled-fact tool"

            Expect.stringContains prompt "|mfact:...]]" "the instruction gives the mfact: citation form"
        }

        test "a run without query_modelled_facts gets the instruction it had before" {
            let prompt =
                ToolUp.AI.GroundedNarrativeRun.systemPrompt narrative [ FactQueryTool.definition.Name ]

            Expect.isFalse (prompt.Contains "mfact:") "no mfact: line without the tool"
        }
    ]

/// The `mfact:` kind the answer gate asks, over one fixture: a published record
/// is current at the tool-result surface, a restricted one withheld, and a
/// record published in another scope, like an id nobody published, does not
/// resolve here.
let private scopedKindHarness () : IScopedCitableReferenceKindContract.ScopedCitableReferenceKindHarness =
    let f = fixture ()

    let current =
        publish f [ modelled "s1" "revenue" 0 1_248_300m shopModel ] |> List.exactlyOne

    let withheld =
        publish f [
            {
                modelled "s2" "revenue" 0 990_000m shopModel with
                    Disclosure = Restricted "board-only"
            }
        ]
        |> List.exactlyOne

    let elsewhere =
        publishIn f (TestScope.resolved (newScope ())) [ modelled "s3" "revenue" 0 1_000m shopModel ]
        |> List.exactlyOne

    {
        Kind = ModelledFactCitation.composed (Some f.Modelled) (Some f.Disclosure) None
        Scope = f.Scope
        OtherScope = TestScope.resolved (newScope ())
        Principal = "reader"
        Surface = FactToolResult
        Current = [ current.ModelledFactId ]
        Withheld = [ withheld.ModelledFactId ]
        Unresolved = [ elsewhere.ModelledFactId; "no-such-record" ]
    }

/// A modelled figure is judged at the knowledge-base commit and at
/// retrieval by the modelled-fact kind the fact tier composes, so each door
/// admits a published record the reader may see and withholds a restricted one.
let private doorTests =
    testList "the doors past publication" [

        testCaseAsync "a published modelled figure passes both doors, and a restricted one neither"
        <| async {
            let f = fixture ()

            let current =
                publish f [ modelled "s1" "revenue" 0 1_248_300m shopModel ] |> List.exactlyOne

            let restricted =
                publish f [
                    {
                        modelled "s2" "revenue" 0 990_000m shopModel with
                            Disclosure = Restricted "board-only"
                    }
                ]
                |> List.exactlyOne

            let gate =
                Doors.factTierGate f.Disclosure [
                    ModelledFactCitation.kind f.Modelled f.Disclosure :> ICitableReferenceKind
                ]
                |> Some

            let cite (record: ModelledFact) =
                NarrativeFacts.CitationRef.render (NarrativeFacts.CitationRef.ModelledFact record.ModelledFactId)

            let! permitted = Doors.throughBothDoors gate f.Scope "reader" "1,248,300" (cite current)
            Expect.isOk permitted.Committed "committed"
            Expect.isTrue permitted.Retrieved "and retrieved"

            let! withheld = Doors.throughBothDoors gate f.Scope "reader" "990,000" (cite restricted)

            match withheld.Committed with
            | Error reason -> Expect.stringContains reason "board-only" "refused under the record's policy"
            | Ok _ -> failtest "a restricted modelled figure was committed"

            Expect.isFalse withheld.Retrieved "and its chunk is not retrieved"
        }
    ]

let tests =
    testList "Phase 1527 modelled-fact tools" [
        doorTests
        IScopedCitableReferenceKindContract.tests "ModelledFactCitation.composed" scopedKindHarness
        narrativeTests
        declarationTests
        isolationTests
        provenanceTests
        scopeTests
        listTests
        answerGateTests
    ]