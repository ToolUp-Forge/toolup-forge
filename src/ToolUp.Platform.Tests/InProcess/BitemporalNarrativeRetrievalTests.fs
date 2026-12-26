// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.BitemporalNarrativeRetrievalTests

open System
open System.Text
open Expecto
open Fuaran.Facts
open SharedTypes
open KnowledgeBase.ServerApiDeps
open KnowledgeBase.ServerApiNarrative
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerKnowledgeCatalogStore
open ToolUp.AI
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Narrative
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG
open ToolUp.RAG.IngestionTypes

module Doors = CitationDoorFixtures

let private unitVec: float32 array =
    Array.init 8 (fun i -> if i = 0 then 1.0f else 0.0f)

let private constantEmbedder =
    { new IEmbeddingProvider with
        member _.ProviderId = "test-bitemporal"
        member _.ModelId = "unit-8d"
        member _.Dimensions = 8
        member _.GenerateEmbedding _ = async.Return unitVec

        member _.GenerateEmbeddings texts =
            batchedFallback (fun _ -> async.Return unitVec) texts
    }

let private metricDef (id: string) : MetricDefinition = {
    KernelFixtures.metric id id "GBP" "currency" "" with
        Direction = HigherIsBetter
}

let private metricRegistry: Grounding.IMetricRegistry =
    Grounding.MetricRegistry.build [
        {
            Grounding.MetricRegistration.Module = "sales"
            Definition = metricDef "revenue"
        }
    ] [
        {
            Grounding.SubjectRegistration.Module = "sales"
            Definition = {
                Id = "segment"
                Name = "Segment"
                Levels = [ "region" ]
                Calendar = None
            }
        }
    ]

let private factDraftForPeriod
    (periodStart: DateTime)
    (periodEnd: DateTime)
    (label: string)
    (value: decimal)
    (disclosure: Disclosure)
    : FactDraft =
    {
        Subject = {
            Hierarchy = "segment"
            Path = [ "north" ]
        }
        Metric = MetricRef "revenue"
        Value = KernelFixtures.scalar value
        Period = KernelFixtures.period periodStart periodEnd (Some label)
        Method = HumanAsserted "analyst"
        Evidence = {
            ResultRef = None
            InputHashes = []
            TriggerRef = None
        }
        Confidence = None
        Disclosure = disclosure
    }

let private factDraft (value: decimal) (disclosure: Disclosure) : FactDraft =
    factDraftForPeriod
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        "2026-Q2"
        value
        disclosure

let private narrativeWithWindow
    (generatedAt: DateTimeOffset)
    (validFrom: DateTimeOffset option)
    (validTo: DateTimeOffset option)
    (prose: string)
    (metricValue: string)
    (factRef: string)
    (overwrite: bool)
    : IngestNarrativeRequest =
    let baseProv = {
        ModuleId = "sales-review"
        PageRoute = Some "/sales/q2"
        GeneratedAt = generatedAt
        SettingsKey = "region=north;period=2026-Q2"
        SettingsDisplay = [ "Region", "North"; "Period", "2026-Q2" ]
    }

    let prov =
        NarrativeFacts.NarrativeTemporal.withValidPeriod validFrom validTo baseProv

    {
        Document = {
            Title = "Quarterly Regional Review"
            Subtitle = None
            Sections = [
                {
                    Id = "overview"
                    Heading = "Regional Revenue"
                    Subheading = None
                    Elements = [
                        Paragraph [
                            Text(prose + " ")
                            Metric("North revenue", metricValue, Some factRef)
                            Text "."
                        ]
                    ]
                }
            ]
            Provenance = Some prov
            Lang = None
            CanonicalUrl = None
        }
        Overwrite = overwrite
    }

let private narrativeAt
    (generatedAt: DateTimeOffset)
    (prose: string)
    (metricValue: string)
    (factRef: string)
    (overwrite: bool)
    : IngestNarrativeRequest =
    narrativeWithWindow generatedAt None None prose metricValue factRef overwrite

let private drainInto (pipeline: IRetrievalPipeline) (deps: KnowledgeApiDeps) : Async<unit> = async {
    match deps.Queue with
    | None -> ()
    | Some q ->
        let queue = q :> IIngestionQueue
        let mutable more = true

        while more do
            match! queue.TryDequeue() with
            | None -> more <- false
            | Some lease ->
                for chunkId, chunk in lease.Job.Chunks do
                    do! pipeline.Index chunkId chunk lease.Job.Scope
}

let private promptContextFor
    (scope: ResolvedScope)
    (teamId: string)
    (principal: string)
    : SystemPromptBuilder.PromptContext =
    {
        Access = AccessContexts.teamMember principal teamId
        ActiveModule = None
        ActivePage = None
        ActivePageNarrative = None
        ModuleContexts = Map.empty
        CurrentMessage = Some "What drove regional revenue?"
        ConversationHistory = []
        RetrievalFilters = None
        RetrievedSources = ref []
        ShortCircuit = ref None
        PlannedAnswerId = ref None
        Scope = scope
        Services = SystemPromptBuilder.PromptContext.noServices
    }

let private assertFact (store: IFactStore) (scope: ResolvedScope) (draft: FactDraft) (label: string) : Async<Fact> = async {
    let! res = store.Assert(scope, draft)
    return Expect.wantOk res label
}

let private commitNarrative
    (deps: KnowledgeApiDeps)
    (req: IngestNarrativeRequest)
    (label: string)
    : Async<KnowledgeDocument> =
    async {
        let! res = ingestNarrative deps req
        return Expect.wantOk res label
    }

[<Tests>]
let tests =
    testList "Bitemporal narrative versioning, AsOf retrieval, and restatement notices" [
        testCaseAsync "re-ingesting a revised narrative appends Version = prev + 1 rather than clobbering Version = 1"
        <| async {
            let scope = TestScope.resolved "team-1634-ver"
            let deps = Doors.kbDeps None scope "analyst"
            let catalog = KnowledgeApiDeps.catalogStore deps
            let t1 = DateTimeOffset(2026, 7, 5, 9, 0, 0, TimeSpan.Zero)
            let t2 = DateTimeOffset(2026, 7, 12, 14, 30, 0, TimeSpan.Zero)

            let! d1 =
                commitNarrative
                    deps
                    (narrativeAt t1 "Initial close showed steady demand:" "1000" "f-1" false)
                    "v1 narrative commits"

            Expect.equal d1.Version 1 "initial commit is Version 1"

            let! d2 =
                commitNarrative
                    deps
                    (narrativeAt t2 "Restated close after late invoices:" "1150" "f-2" true)
                    "v2 narrative commits"

            Expect.equal d2.Id d1.Id "same document lineage id preserved"
            Expect.equal d2.Version 2 "re-ingesting appends Version = 2 rather than clobbering Version = 1"

            let! versions = catalog.ListVersions(deps.Scope.Container, d1.Id)
            Expect.equal (versions |> List.map _.Version) [ 1; 2 ] "both v1 and v2 are recorded in catalog history"
            Expect.equal versions[0].SupersededAt (Some t2) "v1 records SupersededAt = t2"
            Expect.isNone versions[1].SupersededAt "v2 is the active unsuperseded head"
        }

        testCaseAsync
            "superseding a cited Fact keeps the narrative chunk and marks ModelInput with a restatement notice"
        <| async {
            use dir = TempDir.create "bitemporal-red-pin"
            let blobStorage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let factStore = BlobFactStore.create (InMemoryBlobStorage()) events
            let disclosure = FactDisclosureGate.create factStore events
            let scope = TestScope.resolved "team-1634-stale"

            let! f1 = assertFact factStore scope (factDraft 1000m Disclosure.Surfaceable) "initial fact asserted"

            let gate =
                FactNarrativeGroundingGate.create factStore disclosure (Some metricRegistry) [] Doors.noIssuer
                :?> ICitationDisclosureGate

            use vectorStore =
                new InMemoryVectorStore.InMemoryVectorStore(
                    blobStorage,
                    logger = Logger.silent,
                    flushIntervalMs = 60000
                )

            let pipeline =
                new RetrievalPipeline.RetrievalPipeline(
                    vectorStore :> IVectorStore,
                    constantEmbedder,
                    disclosureGate = disclosure,
                    citationDisclosure = gate
                )
                :> IRetrievalPipeline

            let deps = {
                Doors.kbDeps (Some gate) scope "analyst" with
                    VectorScope = Team "team-1634-stale"
            }

            let t1 = DateTimeOffset(Instant.toDateTime f1.AsOf, TimeSpan.Zero)

            let! _ =
                commitNarrative
                    deps
                    (narrativeAt t1 "Q2 promotions drove strong regional uptake:" "1000" f1.FactId false)
                    "narrative citing f1 commits"

            do! drainInto pipeline deps

            let! f2 = assertFact factStore scope (factDraft 1250m Disclosure.Surfaceable) "restated head fact asserted"
            Expect.notEqual f2.FactId f1.FactId "superseding fact has distinct id"

            let builder =
                RAGPromptBuilder.withRetrieval RetrievalDefaults.defaults None None pipeline

            let ctx = promptContextFor scope "team-1634-stale" "analyst"

            let! contribution = SystemPromptBuilder.PromptContribution.collect (Some builder) ctx
            let grounding = SystemPromptBuilder.PromptGrounding.reported ctx

            let modelInput =
                Expect.wantOk
                    (SystemPromptBuilder.PromptGrounding.modelInput scope contribution grounding)
                    "ModelInput assembles cleanly"

            Expect.isNonEmpty modelInput.Chunks "narrative chunk citing superseded Fact is kept, not dropped"

            let chunk = modelInput.Chunks.Head
            let notices = ModelInput.chunkRestatements chunk
            Expect.isNonEmpty notices "structured RestatementNotice attached to ModelInput.Chunk"

            match notices with
            | [ NarrativeFacts.RestatementNotice.FactSuperseded(oldId, headId, Some currentVal) ] ->
                Expect.equal oldId f1.FactId "names superseded cited fact"
                Expect.equal headId f2.FactId "names current head fact"
                Expect.stringContains currentVal "1250" "includes disclosable head rendering"
            | other -> failtestf "expected single FactSuperseded notice, got %A" other

            Expect.isFalse
                (chunk.Text.Contains "[Restatement notice:")
                "original chunk.Text prose is never mutated by restatement rendering"

            let rendered = ModelInput.renderedText modelInput

            Expect.stringContains
                rendered
                "Q2 promotions drove strong regional uptake:"
                "original causal prose preserved"

            Expect.stringContains rendered "[Restatement notice:" "rendered prompt block emits restatement banner"

            Expect.stringContains
                rendered
                f2.FactId
                "ModelInput carries restatement notice naming superseding head Fact"
        }

        testCaseAsync
            "BlobKnowledgeCatalogStore persists bitemporal AsOf/ValidFrom/ValidTo/SupersededAt windows across reopen and archives per-version markdown"
        <| async {
            let teamId = "team-1634-blob-ledger"
            let scope = TestScope.resolved teamId
            let baseDeps = Doors.kbDeps None scope "analyst"

            let vf1 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            let vt1 = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            let vf2 = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            let vt2 = DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)

            let t1 = DateTimeOffset(2026, 4, 5, 10, 0, 0, TimeSpan.Zero)
            let t2 = DateTimeOffset(2026, 7, 5, 10, 0, 0, TimeSpan.Zero)
            let t3 = DateTimeOffset(2026, 7, 20, 15, 0, 0, TimeSpan.Zero)

            let! d1 =
                commitNarrative
                    baseDeps
                    (narrativeWithWindow t1 (Some vf1) (Some vt1) "Q1 close version one:" "900" "f-q1" false)
                    "v1 commits"

            let! d2 =
                commitNarrative
                    baseDeps
                    (narrativeWithWindow t2 (Some vf2) (Some vt2) "Q2 preliminary version two:" "1050" "f-q2-a" true)
                    "v2 commits"

            let! d3 =
                commitNarrative
                    baseDeps
                    (narrativeWithWindow t3 (Some vf2) (Some vt2) "Q2 final version three:" "1120" "f-q2-b" true)
                    "v3 commits"

            Expect.equal [ d1.Version; d2.Version; d3.Version ] [ 1; 2; 3 ] "monotonic version sequence 1 -> 2 -> 3"

            BitemporalVersionRegistry.evictDocument baseDeps.Scope.Container d1.Id
            let reopened = BlobKnowledgeCatalogStore baseDeps.Storage :> IKnowledgeCatalogStore

            let! temporalVersions =
                KnowledgeCatalogTemporal.listTemporalVersions reopened baseDeps.Scope.Container d1.Id

            Expect.equal
                (temporalVersions |> List.map (fun tv -> tv.Version.Version))
                [ 1; 2; 3 ]
                "3 temporal versions persisted"

            Expect.equal temporalVersions[0].Temporal.AsOf t1 "v1 AsOf = t1"
            Expect.equal temporalVersions[0].Temporal.ValidFrom (Some vf1) "v1 ValidFrom = vf1"
            Expect.equal temporalVersions[0].Temporal.ValidTo (Some vt1) "v1 ValidTo = vt1"
            Expect.equal temporalVersions[0].Temporal.SupersededAt (Some t2) "v1 SupersededAt = t2"

            Expect.equal temporalVersions[1].Temporal.AsOf t2 "v2 AsOf = t2"
            Expect.equal temporalVersions[1].Temporal.ValidFrom (Some vf2) "v2 ValidFrom = vf2"
            Expect.equal temporalVersions[1].Temporal.ValidTo (Some vt2) "v2 ValidTo = vt2"
            Expect.equal temporalVersions[1].Temporal.SupersededAt (Some t3) "v2 SupersededAt = t3"

            Expect.equal temporalVersions[2].Temporal.AsOf t3 "v3 AsOf = t3"
            Expect.isNone temporalVersions[2].Temporal.SupersededAt "v3 SupersededAt = None"

            let boundsAsOf ts = {
                RetrievalTemporalBounds.current with
                    AsOf = ts
            }

            let! beforeT1 =
                KnowledgeCatalogTemporal.tryResolveVersion
                    (boundsAsOf (Some(t1.AddHours -1.0)))
                    reopened
                    baseDeps.Scope.Container
                    d1.Id

            Expect.isNone beforeT1 "no version visible before t1"

            let! atT1 =
                KnowledgeCatalogTemporal.tryResolveVersion
                    (boundsAsOf (Some t1))
                    reopened
                    baseDeps.Scope.Container
                    d1.Id

            Expect.equal (atT1 |> Option.map (fun v -> v.Version.Version)) (Some 1) "AsOf = t1 resolves v1"

            let! atMid =
                KnowledgeCatalogTemporal.tryResolveVersion
                    (boundsAsOf (Some(t2.AddDays 3.0)))
                    reopened
                    baseDeps.Scope.Container
                    d1.Id

            Expect.equal (atMid |> Option.map (fun v -> v.Version.Version)) (Some 2) "t2 < AsOf < t3 resolves v2"

            let! atHead =
                KnowledgeCatalogTemporal.tryResolveVersion
                    RetrievalTemporalBounds.current
                    reopened
                    baseDeps.Scope.Container
                    d1.Id

            Expect.equal (atHead |> Option.map (fun v -> v.Version.Version)) (Some 3) "head resolves v3"

            for (ver, expectedPhrase) in
                [
                    1, "Q1 close version one:"
                    2, "Q2 preliminary version two:"
                    3, "Q2 final version three:"
                ] do
                let blobPath = sprintf "knowledge/%s/versions/%d/%s" d1.Id ver d1.FileName
                let! raw = baseDeps.Storage.Download(baseDeps.Scope.Container, blobPath)
                let bytes = Expect.wantOk raw $"archived markdown exists at {blobPath}"
                let md = Encoding.UTF8.GetString bytes
                Expect.stringContains md expectedPhrase $"archived v{ver} preserves its own markdown body"
        }

        testCaseAsync
            "RetrievalPipeline serves only head narrative version by default and replays historical versions under RetrievalTemporal.withAsOf and valid-time bounds"
        <| async {
            use dir = TempDir.create "bitemporal-asof-replay"
            let blobStorage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let teamId = "team-1634-asof-replay"
            let scope = TestScope.resolved teamId

            use vectorStore =
                new InMemoryVectorStore.InMemoryVectorStore(
                    blobStorage,
                    logger = Logger.silent,
                    flushIntervalMs = 60000
                )

            let pipeline =
                new RetrievalPipeline.RetrievalPipeline(vectorStore :> IVectorStore, constantEmbedder)
                :> IRetrievalPipeline

            let deps = {
                Doors.kbDeps None scope "analyst" with
                    Storage = blobStorage
                    VectorScope = Team teamId
            }

            // Ensure the blob catalog store registers its temporal reader on blobStorage.
            let _ = KnowledgeApiDeps.catalogStore deps

            let q1Start = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            let q1End = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            let q2Start = DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            let q2End = DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)

            let t1 = DateTimeOffset(2026, 4, 3, 9, 0, 0, TimeSpan.Zero)
            let t2 = DateTimeOffset(2026, 7, 4, 9, 0, 0, TimeSpan.Zero)
            let t3 = DateTimeOffset(2026, 7, 18, 9, 0, 0, TimeSpan.Zero)

            let! _ =
                commitNarrative
                    deps
                    (narrativeWithWindow t1 (Some q1Start) (Some q1End) "ALPHA-V1-PROSE" "800" "f-a1" false)
                    "v1"

            do! drainInto pipeline deps

            let! _ =
                commitNarrative
                    deps
                    (narrativeWithWindow t2 (Some q2Start) (Some q2End) "BRAVO-V2-PROSE" "950" "f-a2" true)
                    "v2"

            do! drainInto pipeline deps

            let! _ =
                commitNarrative
                    deps
                    (narrativeWithWindow t3 (Some q2Start) (Some q2End) "CHARLIE-V3-PROSE" "1100" "f-a3" true)
                    "v3"

            do! drainInto pipeline deps

            let access = AccessContexts.teamMember "analyst" teamId

            let baseReq = {
                RetrievalRequest.create "regional revenue" [ Team teamId ] 10 Interleaved with
                    FactScope = scope
            }

            let! headMatches = pipeline.Retrieve baseReq access

            let headTexts =
                headMatches
                |> List.map (fun (m: VectorMatch) -> m.Content)
                |> String.concat "\n"

            Expect.stringContains headTexts "CHARLIE-V3-PROSE" "head query serves v3"
            Expect.isFalse (headTexts.Contains "ALPHA-V1-PROSE") "head query excludes superseded v1"
            Expect.isFalse (headTexts.Contains "BRAVO-V2-PROSE") "head query excludes superseded v2"

            BitemporalVersionRegistry.evictScope deps.Scope.Container
            let! v1Matches = pipeline.Retrieve (RetrievalTemporal.withAsOf (t1.AddDays 1.0) baseReq) access

            let v1Texts =
                v1Matches |> List.map (fun (m: VectorMatch) -> m.Content) |> String.concat "\n"

            Expect.stringContains v1Texts "ALPHA-V1-PROSE" "AsOf = t1 + 1d replays v1"
            Expect.isFalse (v1Texts.Contains "BRAVO-V2-PROSE") "v2 not yet written at t1 + 1d"
            Expect.isFalse (v1Texts.Contains "CHARLIE-V3-PROSE") "v3 not yet written at t1 + 1d"

            let! v2Matches = pipeline.Retrieve (RetrievalTemporal.withAsOf (t2.AddDays 2.0) baseReq) access

            let v2Texts =
                v2Matches |> List.map (fun (m: VectorMatch) -> m.Content) |> String.concat "\n"

            Expect.stringContains v2Texts "BRAVO-V2-PROSE" "t2 < AsOf < t3 replays v2"
            Expect.isFalse (v2Texts.Contains "ALPHA-V1-PROSE") "v1 already superseded at t2 + 2d"
            Expect.isFalse (v2Texts.Contains "CHARLIE-V3-PROSE") "v3 not yet written at t2 + 2d"

            let nonOverlappingBounds: RetrievalTemporalBounds = {
                AsOf = Some(t1.AddDays 1.0)
                ValidFrom = Some(DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero))
                ValidTo = Some(DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero))
            }

            let! noOverlap = pipeline.Retrieve (RetrievalTemporal.withBounds nonOverlappingBounds baseReq) access
            Expect.isEmpty noOverlap "v1 valid window [Jan, Apr) excluded by [May, Jun) valid-time query"

            let overlappingBounds: RetrievalTemporalBounds = {
                AsOf = Some(t1.AddDays 1.0)
                ValidFrom = Some(DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero))
                ValidTo = Some(DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero))
            }

            let! withOverlap = pipeline.Retrieve (RetrievalTemporal.withBounds overlappingBounds baseReq) access
            Expect.isNonEmpty withOverlap "v1 valid window [Jan, Apr) admitted by [Feb, Mar) valid-time query"

            let builder =
                RAGPromptBuilder.withRetrieval RetrievalDefaults.defaults None None pipeline

            let ctxAtT1 = promptContextFor scope teamId "analyst"

            RAGPromptBuilder.PromptTemporal.bind ctxAtT1 {
                RetrievalTemporalBounds.current with
                    AsOf = Some(t1.AddDays 1.0)
            }

            let! contribAtT1 = SystemPromptBuilder.PromptContribution.collect (Some builder) ctxAtT1
            let groundingAtT1 = SystemPromptBuilder.PromptGrounding.reported ctxAtT1

            let miAtT1 =
                Expect.wantOk
                    (SystemPromptBuilder.PromptGrounding.modelInput scope contribAtT1 groundingAtT1)
                    "historical ModelInput assembles"

            let renderedAtT1 = ModelInput.renderedText miAtT1
            Expect.stringContains renderedAtT1 "ALPHA-V1-PROSE" "PromptTemporal.bind replays v1 into ModelInput"
            Expect.isFalse (renderedAtT1.Contains "CHARLIE-V3-PROSE") "head v3 absent from historical ModelInput"
        }

        testCaseAsync
            "historical AsOf staleness replay: a Fact superseded AFTER query AsOf is NOT flagged stale at AsOf, and multi-hop supersession resolves the effective head at AsOf"
        <| async {
            use dir = TempDir.create "bitemporal-staleness-asof"
            let blobStorage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let factStore = BlobFactStore.create (InMemoryBlobStorage()) events
            let disclosure = FactDisclosureGate.create factStore events
            let teamId = "team-1634-multihop"
            let scope = TestScope.resolved teamId

            let! f1 = assertFact factStore scope (factDraft 1000m Disclosure.Surfaceable) "f1"
            let tCommit = DateTimeOffset(Instant.toDateTime f1.AsOf, TimeSpan.Zero)

            let gate =
                FactNarrativeGroundingGate.create factStore disclosure (Some metricRegistry) [] Doors.noIssuer
                :?> ICitationDisclosureGate

            use vectorStore =
                new InMemoryVectorStore.InMemoryVectorStore(
                    blobStorage,
                    logger = Logger.silent,
                    flushIntervalMs = 60000
                )

            let pipeline =
                new RetrievalPipeline.RetrievalPipeline(
                    vectorStore :> IVectorStore,
                    constantEmbedder,
                    disclosureGate = disclosure,
                    citationDisclosure = gate
                )
                :> IRetrievalPipeline

            let deps = {
                Doors.kbDeps (Some gate) scope "analyst" with
                    Storage = blobStorage
                    VectorScope = Team teamId
            }

            let! _ =
                commitNarrative
                    deps
                    (narrativeAt tCommit "Baseline close before restatements:" "1000" f1.FactId false)
                    "narrative v1"

            do! drainInto pipeline deps

            do! Async.Sleep 30
            let tBeforeF2 = DateTimeOffset.UtcNow
            do! Async.Sleep 30

            let! f2 = assertFact factStore scope (factDraft 1200m Disclosure.Surfaceable) "f2"
            do! Async.Sleep 30
            let tBetweenF2AndF3 = DateTimeOffset.UtcNow
            do! Async.Sleep 30

            let! f3 = assertFact factStore scope (factDraft 1450m Disclosure.Surfaceable) "f3"

            let access = AccessContexts.teamMember "analyst" teamId

            let baseReq = {
                RetrievalRequest.create "baseline close" [ Team teamId ] 5 Interleaved with
                    FactScope = scope
            }

            let! atT1 = pipeline.Retrieve (RetrievalTemporal.withAsOf tBeforeF2 baseReq) access
            Expect.isNonEmpty atT1 "chunk returned at AsOf = tBeforeF2"
            Expect.isEmpty (RetrievalRestatements.ofMatch atT1.Head) "Fact superseded AFTER AsOf is NOT stale at AsOf"

            let! atT2 = pipeline.Retrieve (RetrievalTemporal.withAsOf tBetweenF2AndF3 baseReq) access
            Expect.isNonEmpty atT2 "chunk returned at AsOf = tBetweenF2AndF3"

            match RetrievalRestatements.ofMatch atT2.Head with
            | [ NarrativeFacts.RestatementNotice.FactSuperseded(oldId, headId, Some rendering) ] ->
                Expect.equal oldId f1.FactId "cited f1"
                Expect.equal headId f2.FactId "effective head at tBetweenF2AndF3 is f2, not future f3"
                Expect.stringContains rendering "1200" "renders f2's value"
            | other -> failtestf "expected FactSuperseded(_, f2, _), got %A" other

            let! atHead = pipeline.Retrieve baseReq access
            Expect.isNonEmpty atHead "chunk returned at head"

            match RetrievalRestatements.ofMatch atHead.Head with
            | [ NarrativeFacts.RestatementNotice.FactSuperseded(oldId, headId, Some rendering) ] ->
                Expect.equal oldId f1.FactId "cited f1"
                Expect.equal headId f3.FactId "multi-hop chain resolves transitive head f3"
                Expect.stringContains rendering "1450" "renders f3's value"
            | other -> failtestf "expected FactSuperseded(_, f3, _), got %A" other
        }

        testCaseAsync
            "disclosure-gated superseding head: withheld restatement emits count-only FactRestatementWithheld without leaking restricted figure or head FactId, while withheld cited Fact drops the chunk"
        <| async {
            use dir = TempDir.create "bitemporal-withheld-head"
            let blobStorage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let factStore = BlobFactStore.create (InMemoryBlobStorage()) events
            let disclosure = FactDisclosureGate.create factStore events
            let teamId = "team-1634-withheld"
            let scope = TestScope.resolved teamId

            let! fOpen = assertFact factStore scope (factDraft 1000m Disclosure.Surfaceable) "fOpen"

            let gate =
                FactNarrativeGroundingGate.create factStore disclosure (Some metricRegistry) [] Doors.noIssuer
                :?> ICitationDisclosureGate

            use vectorStore =
                new InMemoryVectorStore.InMemoryVectorStore(
                    blobStorage,
                    logger = Logger.silent,
                    flushIntervalMs = 60000
                )

            let pipeline =
                new RetrievalPipeline.RetrievalPipeline(
                    vectorStore :> IVectorStore,
                    constantEmbedder,
                    disclosureGate = disclosure,
                    citationDisclosure = gate
                )
                :> IRetrievalPipeline

            let deps = {
                Doors.kbDeps (Some gate) scope "analyst" with
                    Storage = blobStorage
                    VectorScope = Team teamId
            }

            let t1 = DateTimeOffset(Instant.toDateTime fOpen.AsOf, TimeSpan.Zero)

            let! _ =
                commitNarrative
                    deps
                    (narrativeAt t1 "Public preliminary regional commentary:" "1000" fOpen.FactId false)
                    "narrative citing fOpen"

            do! drainInto pipeline deps

            let! fRestrictedHead = assertFact factStore scope (factDraft 9876m Disclosure.Internal) "fRestrictedHead"

            let! fSecretCited =
                assertFact
                    factStore
                    scope
                    (factDraftForPeriod
                        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                        "2026-Q3"
                        7777m
                        Disclosure.Internal)
                    "fSecretCited"

            do!
                pipeline.Index
                    "secret-direct-chunk"
                    {
                        Content = "Confidential Q3 pre-close commentary 7777."
                        Metadata = Map.ofList [ ChunkMetadata.FactRefsKey, fSecretCited.FactId ]
                    }
                    (Team teamId)

            let builder =
                RAGPromptBuilder.withRetrieval RetrievalDefaults.defaults None None pipeline

            let ctx = promptContextFor scope teamId "analyst"

            let! contribution = SystemPromptBuilder.PromptContribution.collect (Some builder) ctx
            let grounding = SystemPromptBuilder.PromptGrounding.reported ctx

            let modelInput =
                Expect.wantOk
                    (SystemPromptBuilder.PromptGrounding.modelInput scope contribution grounding)
                    "ModelInput assembles"

            Expect.equal modelInput.Chunks.Length 1 "disclosable-origin chunk kept; restricted-origin chunk dropped"
            let chunk = modelInput.Chunks.Head

            Expect.equal
                (ModelInput.chunkRestatements chunk)
                [ NarrativeFacts.RestatementNotice.FactRestatementWithheld 1 ]
                "withheld superseding head emits count-only FactRestatementWithheld 1"

            let rendered = ModelInput.renderedText modelInput
            Expect.stringContains rendered "Public preliminary regional commentary:" "original narrative prose retained"

            Expect.stringContains
                rendered
                "[Restatement notice: 1 cited fact(s) were superseded; superseding figure(s) are not disclosable]"
                "count-only non-disclosive restatement banner rendered"

            Expect.isFalse (rendered.Contains "9876") "restricted superseding figure 9876 never leaks"
            Expect.isFalse (rendered.Contains "9,876") "formatted restricted superseding figure 9,876 never leaks"
            Expect.isFalse (rendered.Contains fRestrictedHead.FactId) "restricted superseding head FactId never leaks"
            Expect.isFalse (rendered.Contains "7777") "chunk citing directly withheld Fact is dropped before ModelInput"
        }

        testCaseAsync
            "transitive citation staleness across Component factRefs, Calc, Knowledge, and pure seven-kind CitationStaleness DAG"
        <| async {
            use dir = TempDir.create "bitemporal-transitive-kinds"
            let blobStorage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let factStore = BlobFactStore.create (InMemoryBlobStorage()) events
            let disclosure = FactDisclosureGate.create factStore events
            let teamId = "team-1634-transitive"
            let scope = TestScope.resolved teamId

            let! fSep =
                assertFact
                    factStore
                    scope
                    (factDraftForPeriod
                        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                        "2026-09"
                        1000m
                        Disclosure.Surfaceable)
                    "fSep"

            let! fOct1 =
                assertFact
                    factStore
                    scope
                    (factDraftForPeriod
                        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
                        "2026-10"
                        1100m
                        Disclosure.Surfaceable)
                    "fOct1"

            let! fChart1 = assertFact factStore scope (factDraft 500m Disclosure.Surfaceable) "fChart1"

            let calcDecl: CalculationDeclaration = {
                Name = "rev-growth"
                Version = 1
                Operator = CalculationOperator.PercentChange
                Metrics = [ "revenue" ]
                Rounding = {
                    Places = 1
                    Mode = CalculationRoundingMode.HalfEven
                }
                Format = CalculationFormat.Percent
            }

            let calcs =
                Expect.wantOk (NarrativeCalculations.declare [ calcDecl ]) "calculation declaration valid"

            let calcDisplay =
                Expect.wantOk (CalculationDeclaration.evaluate calcDecl [ 1000m; 1100m ]) "calc evaluates"

            let calcRecord =
                Expect.wantOk
                    (CalculationDeclaration.record calcDecl [ fSep.FactId; fOct1.FactId ] calcDisplay)
                    "calc record"

            let knowledgeKind =
                { new ICitableReferenceKind with
                    member _.Kind = NarrativeFacts.CitationRef.KnowledgeKind

                    member _.Resolve(_, _, refId) = async {
                        if refId = "policies/doc-risk@1#0" then
                            return CitableReferenceSuperseded(Some "knowledge:policies/doc-risk@2")
                        else
                            return CitableReferenceUnresolved
                    }
                }

            let gate =
                FactNarrativeGroundingGate.createWithCalculations
                    calcs
                    factStore
                    disclosure
                    (Some metricRegistry)
                    [ knowledgeKind ]
                    Doors.noIssuer
                :?> ICitationDisclosureGate

            use vectorStore =
                new InMemoryVectorStore.InMemoryVectorStore(
                    blobStorage,
                    logger = Logger.silent,
                    flushIntervalMs = 60000
                )

            let pipeline =
                new RetrievalPipeline.RetrievalPipeline(
                    vectorStore :> IVectorStore,
                    constantEmbedder,
                    disclosureGate = disclosure,
                    citationDisclosure = gate
                )
                :> IRetrievalPipeline

            do!
                pipeline.Index
                    "chunk-chart"
                    {
                        Content = "Chart overview of regional segment."
                        Metadata = Map.ofList [ ChunkMetadata.FactRefsKey, fChart1.FactId ]
                    }
                    (Team teamId)

            do!
                pipeline.Index
                    "chunk-calc"
                    {
                        Content = "October revenue grew 10.0% month-on-month."
                        Metadata =
                            Map.ofList [
                                ChunkMetadata.FactRefsKey,
                                NarrativeFacts.CitationRef.encodeMetadata [
                                    Option.get (NarrativeFacts.CitationRef.tryParse calcRecord.Reference)
                                ]
                            ]
                    }
                    (Team teamId)

            do!
                pipeline.Index
                    "chunk-knowledge"
                    {
                        Content = "Risk policy threshold commentary."
                        Metadata =
                            Map.ofList [
                                ChunkMetadata.FactRefsKey,
                                NarrativeFacts.CitationRef.encodeMetadata [
                                    NarrativeFacts.CitationRef.Knowledge "policies/doc-risk@1#0"
                                ]
                            ]
                    }
                    (Team teamId)

            do! Async.Sleep 30
            let tBeforeRestate = DateTimeOffset.UtcNow
            do! Async.Sleep 30

            let! fOct2 =
                assertFact
                    factStore
                    scope
                    (factDraftForPeriod
                        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
                        "2026-10"
                        1250m
                        Disclosure.Surfaceable)
                    "fOct2"

            let! fChart2 = assertFact factStore scope (factDraft 625m Disclosure.Surfaceable) "fChart2"

            let access = AccessContexts.teamMember "analyst" teamId

            let baseReq = {
                RetrievalRequest.create "revenue risk overview" [ Team teamId ] 10 Interleaved with
                    FactScope = scope
            }

            let! beforeMatches = pipeline.Retrieve (RetrievalTemporal.withAsOf tBeforeRestate baseReq) access
            let calcBefore = beforeMatches |> List.find (fun m -> m.ChunkId = "chunk-calc")

            Expect.isEmpty
                (RetrievalRestatements.ofMatch calcBefore)
                "Calc chunk has no restatement before input restate"

            let! headMatches = pipeline.Retrieve baseReq access
            Expect.equal headMatches.Length 3 "all three superseded/moved chunks are kept rather than dropped"

            let byId id =
                headMatches |> List.find (fun m -> m.ChunkId = id)

            match RetrievalRestatements.ofMatch (byId "chunk-chart") with
            | [ NarrativeFacts.RestatementNotice.FactSuperseded(oldId, newId, _) ] ->
                Expect.equal (oldId, newId) (fChart1.FactId, fChart2.FactId) "Component factRefs supersession noticed"
            | other -> failtestf "unexpected chart notices: %A" other

            match RetrievalRestatements.ofMatch (byId "chunk-calc") with
            | [ NarrativeFacts.RestatementNotice.FactSuperseded(oldId, newId, Some rendering) ] ->
                Expect.equal (oldId, newId) (fOct1.FactId, fOct2.FactId) "Calc transitive input supersession noticed"
                Expect.stringContains rendering "1250" "Calc input head figure disclosed"
            | other -> failtestf "unexpected calc notices: %A" other

            match RetrievalRestatements.ofMatch (byId "chunk-knowledge") with
            | [ NarrativeFacts.RestatementNotice.KnowledgeSuperseded(cited, Some successor) ] ->
                Expect.equal cited "knowledge:policies/doc-risk@1#0" "Knowledge cited version recorded"
                Expect.equal successor "knowledge:policies/doc-risk@2" "Knowledge successor version recorded"
            | other -> failtestf "unexpected knowledge notices: %A" other

            let noticesToCodec = [
                NarrativeFacts.RestatementNotice.FactSuperseded("fact:a|1", "fact:a|2", Some "£1,250; +10% | net")
                NarrativeFacts.RestatementNotice.FactRestatementWithheld 2
                NarrativeFacts.RestatementNotice.ViewMoved("view:rev_summary@1.0.0/col", Some "version 2.0.0; run=r|2")
                NarrativeFacts.RestatementNotice.KnowledgeSuperseded(
                    "knowledge:col/doc:1@1#0",
                    Some "knowledge:col/doc:1@2"
                )
            ]

            let encoded = NarrativeFacts.RestatementNotice.encodeMetadata noticesToCodec
            let decoded = NarrativeFacts.RestatementNotice.decodeMetadata encoded
            Expect.equal decoded noticesToCodec "RestatementNotice metadata codec is lossless across special delimiters"

            let pureDoc: NarrativeDocument = {
                Title = "DAG Check"
                Subtitle = None
                Sections = [
                    {
                        Id = "s1"
                        Heading = "H1"
                        Subheading = None
                        Elements = [
                            Paragraph [
                                Metric("View metric", "100", Some "view:trade_rev@1.0.0/rev")
                                Metric("Forecast metric", "110", Some "fcst:trend@1/s")
                            ]
                            Component("chart", Map.ofList [ NarrativeFacts.FactRefsProp, "f-comp-1" ])
                        ]
                    }
                ]
                Provenance = None
                Lang = None
                CanonicalUrl = None
            }

            let pureSnapshot: NarrativeFacts.CitationStalenessSnapshot = {
                Facts =
                    Map.ofList [
                        "f-comp-1",
                        {
                            FactId = "f-comp-1"
                            AsOfTicks = 100L
                            SupersededBy = Some "f-comp-2"
                            Rendering = Some "50"
                            Disclosable = true
                        }
                        "f-comp-2",
                        {
                            FactId = "f-comp-2"
                            AsOfTicks = 200L
                            SupersededBy = None
                            Rendering = Some "60"
                            Disclosable = true
                        }
                        "f-view-in-1",
                        {
                            FactId = "f-view-in-1"
                            AsOfTicks = 100L
                            SupersededBy = Some "f-view-in-2"
                            Rendering = Some "100"
                            Disclosable = true
                        }
                        "f-view-in-2",
                        {
                            FactId = "f-view-in-2"
                            AsOfTicks = 300L
                            SupersededBy = None
                            Rendering = Some "999"
                            Disclosable = false
                        }
                    ]
                DerivedInputs = Map.ofList [ NarrativeFacts.CitationRef.View "trade_rev@1.0.0/rev", [ "f-view-in-1" ] ]
                MovedViews =
                    Map.ofList [
                        "fcst:trend@1/s",
                        {
                            MovedAtTicks = 250L
                            Detail = Some "fcst:trend@2/s"
                        }
                    ]
                SupersededKnowledge = Map.empty
            }

            Expect.isEmpty
                (NarrativeFacts.CitationStaleness.evaluateDocument (Some 150L) pureSnapshot pureDoc)
                "not stale at t = 150 before any superseder or moved forecast"

            Expect.equal
                (NarrativeFacts.CitationStaleness.evaluateDocument (Some 260L) pureSnapshot pureDoc)
                [
                    NarrativeFacts.RestatementNotice.FactSuperseded("f-comp-1", "f-comp-2", Some "60")
                    NarrativeFacts.RestatementNotice.ViewMoved("fcst:trend@1/s", Some "fcst:trend@2/s")
                ]
                "at t = 260 component fact and forecast moved, while view input superseder at t = 300 is still in future"

            Expect.equal
                (NarrativeFacts.CitationStaleness.evaluateDocument (Some 350L) pureSnapshot pureDoc)
                [
                    NarrativeFacts.RestatementNotice.FactSuperseded("f-comp-1", "f-comp-2", Some "60")
                    NarrativeFacts.RestatementNotice.FactRestatementWithheld 1
                    NarrativeFacts.RestatementNotice.ViewMoved("fcst:trend@1/s", Some "fcst:trend@2/s")
                ]
                "at t = 350 withheld view-input superseder adds FactRestatementWithheld 1 without leaking 999"
        }
    ]