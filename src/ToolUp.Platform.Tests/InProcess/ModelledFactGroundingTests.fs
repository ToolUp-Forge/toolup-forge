// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactGroundingTests

open System
open System.Text.Json
open Expecto
open Microsoft.Extensions.DependencyInjection
open Fuaran.Facts
open ToolUp.ArtefactSigning
open ToolUp.Platform
open ToolUp.Platform.Audit
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract.Fixtures
open ToolUp.Facts
open ToolUp.AI
open ToolUp.AI.GroundedNarrativeRun
open ToolUp.Platform.AI
open ToolUp.Platform.Scope

// ─── A published model output, cited by a grounded narrative ─────────
//
// A model's published output is a `ModelledFact` in `IModelledFactStore`, and
// a narrative cites one only as `mfact:<id>`. Over one blob backend holding
// both stores: a modelled figure cited as `mfact:` at its value passes and is
// sealed as a modelled-fact admission in the certificate beside the Facts; a
// misquoted, uncited or withheld one is refused, and so is either kind cited
// as the other.

type private Fixture = {
    Facts: IFactStore
    Modelled: IModelledFactStore
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Secrets: ISecretStore
    Scope: ResolvedScope
}

let private fixture () : Fixture =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let blob = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let facts = BlobFactStore.create blob events
    let disclosure = FactDisclosureGate.create facts events
    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create facts)

    let secrets = Fakes.TestSecretStore() :> ISecretStore

    let signer =
        DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-mfact" Ed25519

    {
        Facts = facts
        Modelled = BlobModelledFactStore.create blob events
        Disclosure = disclosure
        Issuer = GroundingCertificate.createIssuer graph facts disclosure events (Some signer)
        Secrets = secrets
        Scope = TestScope.resolved (newScope ())
    }

/// The gate as the fact tier composes it with a modelled fact store.
let private gateOf (f: Fixture) : INarrativeGroundingGate =
    FactNarrativeGroundingGate.create
        f.Facts
        f.Disclosure
        None
        [ ModelledFactCitation.kind f.Modelled f.Disclosure ]
        f.Issuer

/// A shop's modelled revenue for one week: 1,248,300, under `mode`.
let private publishWithMode (f: Fixture) (mode: ModelRunMode) (disclosure: Disclosure) : ModelledFact =
    let provenance = model "shop-response" "2026-06" mode

    let fact = {
        modelled "s1" "revenue" 0 1_248_300m provenance with
            Disclosure = disclosure
    }

    match f.Modelled.Publish(f.Scope, [ fact ]) |> Async.RunSynchronously with
    | Ok [ stored ] -> stored
    | other -> failtestf "the publish must answer the record, got %A" other

/// A shop's modelled revenue for one week: 1,248,300.
let private publish (f: Fixture) (disclosure: Disclosure) : ModelledFact = publishWithMode f Promoted disclosure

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

let private docOf (spans: InlineSpan list) : NarrativeDocument = {
    Title = "Weekly summary"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "This week"
            Subheading = None
            Elements = [ NarrativeElement.Paragraph spans ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private stating (value: string) (reference: string) =
    docOf [
        InlineSpan.Text "The model puts revenue at "
        InlineSpan.Metric("Modelled revenue", value, Some reference)
        InlineSpan.Text "."
    ]

let private check (f: Fixture) (gate: INarrativeGroundingGate) (document: NarrativeDocument) =
    gate.Check(f.Scope, "reader", FactNarrativePublication, document)
    |> Async.RunSynchronously

let private reasonsOf (verdict: NarrativeGroundingVerdict) : GroundingOffenceReason list =
    match verdict with
    | Ungrounded offences -> offences |> List.map _.Reason
    | Grounded _ -> []

let private recheck (f: Fixture) (store: IModelledFactStore) (id: string) =
    (ModelledFactCitation.kind store f.Disclosure).Recheck(f.Scope, "reader", FactNarrativePublication, id)
    |> Async.RunSynchronously

let private gateTests =
    testList "the gate" [

        testCase "a published model output cited as mfact: passes at its value and at its stated precision"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f Surfaceable
            let reference = ModelledFactCitation.reference fact

            for stated in [ "1248300"; "1,248,300"; "1.25m"; "1248.3k" ] do
                match check f (gateOf f) (stating stated reference) with
                | Grounded citations ->
                    Expect.contains
                        citations
                        {
                            ReferenceKind = ModelledFactCitation.ReferenceKind
                            Reference = reference
                        }
                        (sprintf "'%s' is cited as a modelled fact" stated)

                    Expect.isEmpty (NarrativeCitation.factIds citations) "and never as a Fact"
                | other -> failtestf "'%s' must pass, got %A" stated other

        testCase "a misquoted modelled figure is refused, naming the reference and its value"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f Surfaceable
            let reference = ModelledFactCitation.reference fact

            for stated in [ "1.3m"; "1,250,000"; "1248301" ] do
                match reasonsOf (check f (gateOf f) (stating stated reference)) with
                | [ MisstatedValue(r, s, _) ] ->
                    Expect.equal r reference "names the reference"
                    Expect.equal s stated "and the figure stated"
                | other -> failtestf "'%s' must be misstated, got %A" stated other

        testCase "an uncited modelled figure is refused"
        <| fun _ ->
            let f = fixture ()
            publish f Surfaceable |> ignore

            let inProse = docOf [ InlineSpan.Text "The model puts revenue at 1.25m this week." ]
            Expect.equal (reasonsOf (check f (gateOf f) inProse)) [ UnreferencedNumber ] "a figure in prose"

            let noReference = docOf [ InlineSpan.Metric("Modelled revenue", "1.25m", None) ]

            Expect.equal
                (reasonsOf (check f (gateOf f) noReference))
                [ MetricWithoutReference ]
                "a metric with no reference"

        testCase "a modelled fact cited as a Fact is refused"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f Surfaceable

            for reference in [ fact.ModelledFactId; "fact:" + fact.ModelledFactId ] do
                Expect.equal
                    (reasonsOf (check f (gateOf f) (stating "1.25m" reference)))
                    [ UnresolvedReference reference ]
                    (sprintf "'%s' names no Fact" reference)

        testCase "an observed Fact cited as mfact: is refused, and the kind names why"
        <| fun _ ->
            let f = fixture ()
            let observed = observe f
            let reference = ModelledFactCitation.ReferenceKind + ":" + observed.FactId

            Expect.equal
                (reasonsOf (check f (gateOf f) (stating "1.18m" reference)))
                [ UnresolvedReference reference ]
                "an observed Fact is no modelled fact"

            match recheck f f.Modelled observed.FactId with
            | ModelledFactCitationRefused(ModelledFactCitationRefusal.NotPublished id as refusal) ->
                Expect.equal id observed.FactId "names the id"

                Expect.stringContains
                    (ModelledFactCitation.describe refusal)
                    "an observed Fact is cited by its bare id"
                    "and says how a Fact is cited"
            | other -> failtestf "the kind must refuse it as not published, got %A" other

            // The observed Fact cited bare, beside, still passes.
            match check f (gateOf f) (stating "1.18m" observed.FactId) with
            | Grounded _ -> ()
            | other -> failtestf "the Fact cited bare must pass, got %A" other

        testCase "a malformed mfact: id is refused"
        <| fun _ ->
            let f = fixture ()

            Expect.equal
                (reasonsOf (check f (gateOf f) (stating "1.25m" "mfact:not-an-id")))
                [ UnresolvedReference "mfact:not-an-id" ]
                "refused"

            match recheck f f.Modelled "not-an-id" with
            | ModelledFactCitationRefused(ModelledFactCitationRefusal.MalformedReference r) ->
                Expect.equal r "mfact:not-an-id" "names the reference"
            | other -> failtestf "the kind must refuse it as malformed, got %A" other

        testCase "a record the store answers that is not its own is refused"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f Surfaceable

            // A store that answers the id with a record whose value moved.
            let lying =
                { new IModelledFactStore with
                    member _.Publish(_, facts) = async { return Ok facts }

                    member _.Get(_, _) = async {
                        return
                            Ok(
                                Some {
                                    fact with
                                        Value = KernelFixtures.scalar 1_300_000m
                                }
                            )
                    }

                    member _.Query(_, _) = async { return Ok [] }
                }

            let gate =
                FactNarrativeGroundingGate.create
                    f.Facts
                    f.Disclosure
                    None
                    [ ModelledFactCitation.kind lying f.Disclosure ]
                    f.Issuer

            let reference = ModelledFactCitation.reference fact

            Expect.equal
                (reasonsOf (check f gate (stating "1.3m" reference)))
                [ UnresolvedReference reference ]
                "a record that is not the one the id names grounds nothing"

            match recheck f lying fact.ModelledFactId with
            | ModelledFactCitationRefused(ModelledFactCitationRefusal.NotItsOwnRecord(id, _)) ->
                Expect.equal id fact.ModelledFactId "names the id"
            | other -> failtestf "the kind must refuse the record, got %A" other

        testCase "a modelled fact the surface withholds is refused under its policy"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f (Restricted "board-only")
            let reference = ModelledFactCitation.reference fact

            match reasonsOf (check f (gateOf f) (stating "1.25m" reference)) with
            | [ UndisclosableReference(r, _) ] -> Expect.equal r reference "names the reference, never the value"
            | other -> failtestf "must be withheld, got %A" other

        testCase "without a modelled fact store, mfact: is a kind nobody registered"
        <| fun _ ->
            let f = fixture ()
            let fact = publish f Surfaceable
            let reference = ModelledFactCitation.reference fact

            let gate = FactNarrativeGroundingGate.create f.Facts f.Disclosure None [] f.Issuer

            Expect.equal
                (reasonsOf (check f gate (stating "1.25m" reference)))
                [ UnregisteredReferenceKind(ModelledFactCitation.ReferenceKind, reference) ]
                "refused by kind"

        testCase "approved run modes (promoted and frozen) pass by default; preview run modes are refused by name"
        <| fun _ ->
            for approvedMode in [ Promoted; Frozen ] do
                let f = fixture ()
                let fact = publishWithMode f approvedMode Surfaceable
                let reference = ModelledFactCitation.reference fact

                match check f (gateOf f) (stating "1.25m" reference) with
                | Grounded citations ->
                    Expect.contains
                        citations
                        {
                            ReferenceKind = ModelledFactCitation.ReferenceKind
                            Reference = reference
                        }
                        $"approved mode {ModelRunMode.code approvedMode} passes by default"
                | other -> failtestf "%A must pass by default, got %A" approvedMode other

            for previewMode in [ ExtendedPreview; RefitPreview ] do
                let f = fixture ()
                let fact = publishWithMode f previewMode Surfaceable
                let reference = ModelledFactCitation.reference fact
                let code = ModelRunMode.code previewMode

                Expect.equal
                    (reasonsOf (check f (gateOf f) (stating "1.25m" reference)))
                    [ UnapprovedModelledRunMode(reference, code) ]
                    $"preview mode {code} is refused by default under UnapprovedModelledRunMode"

                let wording =
                    GroundingOffenceReason.describe (UnapprovedModelledRunMode(reference, code))

                Expect.stringContains wording reference "the refusal wording names the reference"
                Expect.stringContains wording code "and names the preview run mode"
                Expect.isFalse (wording.Contains "1248300") "and never discloses the value"
    ]

let private signingTests =
    testList "the certificate" [

        testCaseAsync "observed and modelled figures in one report are sealed as distinct entries, and an edit fails"
        <| async {
            let f = fixture ()
            let observed = observe f
            let fact = publish f Surfaceable
            let reference = ModelledFactCitation.reference fact
            let gate = gateOf f

            let document =
                docOf [
                    InlineSpan.Text "Revenue was "
                    InlineSpan.Metric("Revenue", "1.18m", Some observed.FactId)
                    InlineSpan.Text " against a modelled "
                    InlineSpan.Metric("Modelled revenue", "1.25m", Some reference)
                    InlineSpan.Text "."
                ]

            let! verdict = gate.Check(f.Scope, "reader", FactNarrativePublication, document)

            let citations =
                match verdict with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            let instructed = gate :?> IInstructedNarrativeGroundingGate

            match!
                instructed.CertifyWith(
                    f.Scope,
                    "reader",
                    FactNarrativePublication,
                    "narrative-mfact",
                    document,
                    GroundingCheckOptions.none,
                    citations
                )
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                Expect.equal issued.CitedFactIds [ observed.FactId ] "the chain cites the observed Fact alone"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                let admission =
                    match sealedCert.Body.Admissions with
                    | Some [ admission ] -> admission
                    | other -> failtestf "one admission must be sealed, got %A" other

                Expect.equal admission.Kind ModelledFactCitation.AdmissionKind "a modelled-fact admission"
                Expect.notEqual admission.Kind NarrativeCitation.FactKind "never a Fact's kind"
                Expect.equal admission.Reference reference "as cited"
                Expect.equal admission.Location "section 'summary' › element 1 › span 4" "where it is cited"

                let attribute name =
                    CertificateAdmission.attribute name admission |> Option.defaultValue []

                Expect.equal
                    (attribute ModelledFactCitation.ModelAttribute)
                    [ shopModel.ModelId; shopModel.ModelVersion ]
                    "the model and its version"

                Expect.equal (attribute ModelledFactCitation.SpecHashAttribute) [ shopModel.SpecHash ] "its spec"

                Expect.equal
                    (attribute ModelledFactCitation.DatasetVintageAttribute)
                    [ shopModel.DatasetVintageHash ]
                    "its dataset vintage"

                Expect.equal (attribute ModelledFactCitation.ProviderAttribute) [ shopModel.ProviderId ] "its provider"
                Expect.equal (attribute ModelledFactCitation.RunModeAttribute) [ "promoted" ] "its run mode"
                Expect.equal (attribute ModelledFactCitation.MetricAttribute) [ "revenue" ] "its metric"
                Expect.equal (attribute CertificateAdmission.ResultAttribute) [ "1248300" ] "its value as rendered"

                Expect.equal
                    (attribute ModelledFactCitation.InputHashesAttribute)
                    fact.Evidence.InputHashes
                    "its evidence"

                Expect.equal
                    (admission.Attributes |> List.map _.Name)
                    (admission.Attributes |> List.map _.Name |> List.sort)
                    "ordered by name"

                let verifier = DefaultArtefactVerifier.create f.Secrets

                match! GroundingCertificate.verify verifier sealedCert with
                | Ok() -> ()
                | Error e -> failtestf "the certificate must verify: %s" (VerificationError.describe e)

                let edited = {
                    admission with
                        Attributes =
                            admission.Attributes
                            |> List.map (fun a ->
                                if a.Name = ModelledFactCitation.RunModeAttribute then
                                    { a with Values = [ "refitPreview" ] }
                                else
                                    a)
                }

                let tampered = {
                    sealedCert with
                        Body = {
                            sealedCert.Body with
                                Admissions = Some [ edited ]
                        }
                }

                match! GroundingCertificate.verify verifier tampered with
                | Error Tampered -> ()
                | other -> failtestf "an edited modelled-fact admission must fail verification; got %A" other
        }

        test "the admission carries the record's uncertainty when it states one, and only then" {
            let fact = modelled "s1" "revenue" 0 100m shopModel

            let uncertain = {
                fact with
                    Uncertainty =
                        Some {
                            StandardError = Some(DecimalText.parse "2.5")
                            Lower = Some(DecimalText.parse "95")
                            Upper = Some(DecimalText.parse "105")
                            ConfidenceLevel = Some(DecimalText.parse "0.95")
                            DistributionSummary = None
                            Method = "analytic"
                        }
            }

            let uncertaintyOf (f: ModelledFact) =
                ModelledFactCitation.admission "here" (ModelledFactCitation.reference f) "100" f
                |> CertificateAdmission.attribute ModelledFactCitation.UncertaintyAttribute

            Expect.isNone (uncertaintyOf fact) "none stated, none carried"

            Expect.equal
                (uncertaintyOf uncertain)
                (Some [
                    "method=analytic"
                    "standardError=2.5"
                    "lower=95"
                    "upper=105"
                    "confidenceLevel=0.95"
                ])
                "each part it states"
        }
    ]

// ─── Composition ─────────────────────────────────────────────────────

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

let private compositionTests =
    testList "composition" [

        testCase "the composed gate reads mfact: when a modelled fact store is composed, and refuses the kind when not"
        <| fun _ ->
            let factTier =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                }

            let verdictUnder (app: ServerApp) =
                let sp = servicesOf app
                let scope = TestScope.resolved (newScope ())
                let fact = modelled "s1" "revenue" 0 1_248_300m shopModel

                let modelledStore =
                    match box (sp.GetService<IModelledFactStore>()) with
                    | :? IModelledFactStore as store -> store
                    | _ ->
                        BlobModelledFactStore.create
                            (sp.GetRequiredService<IBlobStorage>())
                            (sp.GetRequiredService<IEventStore>())

                modelledStore.Publish(scope, [ fact ]) |> Async.RunSynchronously |> ignore

                sp
                    .GetRequiredService<INarrativeGroundingGate>()
                    .Check(
                        scope,
                        "reader",
                        FactNarrativePublication,
                        stating "1.25m" (ModelledFactCitation.reference fact)
                    )
                |> Async.RunSynchronously,
                ModelledFactCitation.reference fact

            match verdictUnder (factTier |> FactsCompose.withModelledFactStore) with
            | Grounded _, _ -> ()
            | other, _ -> failtestf "with a modelled fact store the reference must pass, got %A" other

            match verdictUnder factTier with
            | verdict, reference ->
                Expect.equal
                    (reasonsOf verdict)
                    [ UnregisteredReferenceKind(ModelledFactCitation.ReferenceKind, reference) ]
                    "without one the kind is refused"

        testCase
            "withModelledRunModes admits preview citations on narratives and doors when configured, in either compose order"
        <| fun _ ->
            let factTier =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                }

            let checkModesUnder (app: ServerApp) =
                let sp = servicesOf app
                let scope = TestScope.resolved (newScope ())
                let store = sp.GetRequiredService<IModelledFactStore>()
                let gate = sp.GetRequiredService<INarrativeGroundingGate>()
                let doors = sp.GetRequiredService<ICitationDisclosureGate>()

                [
                    for mode in [ Promoted; Frozen; ExtendedPreview; RefitPreview ] ->
                        let fact =
                            modelled "s1" "revenue" 0 1_248_300m (model "shop-response" "2026-07" mode)

                        store.Publish(scope, [ fact ]) |> Async.RunSynchronously |> ignore
                        let reference = ModelledFactCitation.reference fact
                        let citation = NarrativeFacts.CitationRef.ModelledFact fact.ModelledFactId

                        let verdict =
                            gate.Check(scope, "reader", FactNarrativePublication, stating "1.25m" reference)
                            |> Async.RunSynchronously

                        let doorMap =
                            doors.Disclose(scope, "reader", FactNarrativePublication, [ citation ])
                            |> Async.RunSynchronously

                        mode, reference, verdict, doorMap[citation]
                ]

            let defaultResults =
                checkModesUnder (factTier |> FactsCompose.withModelledFactStore)

            for mode, reference, verdict, doorVerdict in defaultResults do
                match mode with
                | Promoted
                | Frozen ->
                    Expect.isTrue (NarrativeGroundingVerdict.isGrounded verdict) $"{mode} grounded by default"
                    Expect.equal doorVerdict CitationVerdict.Disclosable $"{mode} disclosable at doors by default"
                | ExtendedPreview
                | RefitPreview ->
                    Expect.equal
                        (reasonsOf verdict)
                        [ UnapprovedModelledRunMode(reference, ModelRunMode.code mode) ]
                        $"{mode} refused by default"

                    Expect.equal doorVerdict CitationVerdict.Unresolved $"{mode} withheld at doors by default"

            let allowPreviewsPolicy = {
                ModelledRunModePolicy.defaults with
                    NarrativeRunModes = ModelledRunModeAdmission.IncludingPreviews
            }

            for app in
                [
                    factTier
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withModelledRunModes allowPreviewsPolicy
                    ServerApp.empty
                    |> FactsCompose.withModelledRunModes allowPreviewsPolicy
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            EnableStore = true
                    }
                ] do
                for mode, _, verdict, doorVerdict in checkModesUnder app do
                    Expect.isTrue
                        (NarrativeGroundingVerdict.isGrounded verdict)
                        $"{mode} grounded when previews admitted"

                    Expect.equal doorVerdict CitationVerdict.Disclosable $"{mode} disclosable when previews admitted"
    ]

// ─── Per-narrative admission over one composed modelled store ────────

type private NarrativeCallRecord = {
    SystemPrompt: string option
    Tools: string list
}

let private twoNarrativesApp
    (providerFor: string -> (string * string list -> unit) -> IAIProvider)
    (definitions: GroundedNarrativeDefinition list)
    : ServiceProvider *
      ResolvedScope *
      ModelledFact *
      Fact *
      System.Collections.Concurrent.ConcurrentDictionary<string, ResizeArray<NarrativeCallRecord>>
    =
    let seen =
        System.Collections.Concurrent.ConcurrentDictionary<string, ResizeArray<NarrativeCallRecord>>()

    let record runKey (prompt: string option, tools: string list) =
        let bucket = seen.GetOrAdd(runKey, fun _ -> ResizeArray())
        bucket.Add { SystemPrompt = prompt; Tools = tools }

    let factory =
        { new IAIProviderFactory with
            member _.Available = []
            member _.PlatformDescriptors = []
            member _.PlatformDescriptor = None

            member _.Resolve access = async {
                let key =
                    match access.Subject with
                    | TeamMember(userId, _) -> userId
                    | AuthenticatedUser userId -> userId
                    | _ -> "unknown"

                return Ok(providerFor key (fun (p, t) -> record key (Some p, t)))
            }

            member _.TryResolveByLabel(_, _) = async { return Error NoProviderConfigured }
            member _.BuildPlatform(_, _, _) = None
        }

    let app =
        ServerApp.empty
        |> FactsCompose.withOptions {
            FactsComposeOptions.defaults with
                EnableStore = true
        }
        |> FactsCompose.withModelledFactStore
        |> FactsCompose.withModelledFactTools
        |> GroundedNarratives.compose
            (GroundedNarrativeRunOptions.create (NarrativeGrounding.factTools @ ModelledFactQueryTool.tools))
            definitions

    let services = ServiceCollection()
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let secrets = Fakes.TestSecretStore() :> ISecretStore

    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IEventStore>(events) |> ignore
    services.AddSingleton<ILogger>(Logger.silent) |> ignore
    services.AddSingleton<INarrativeStore>(narratives) |> ignore
    services.AddSingleton<IAIProviderFactory>(factory) |> ignore

    services.AddSingleton<IArtefactSigner>(
        DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-mfact-runs" Ed25519
    )
    |> ignore

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    let sp = services.BuildServiceProvider()

    let teamStorage =
        StorageScope.ofKey true (ScopeKey.Team(TeamId("team-" + Guid.NewGuid().ToString "N")))

    let scope = StorageScopeResolver.ScopeResolution.ofStorageScope teamStorage

    let modelledFact = modelled "s1" "revenue" 0 1_248_300m shopModel

    match
        sp.GetRequiredService<IModelledFactStore>().Publish(scope, [ modelledFact ])
        |> Async.RunSynchronously
    with
    | Ok [ _ ] -> ()
    | other -> failtestf "modelled publish failed: %A" other

    let observedDraft: FactDraft = {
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

    let observedFact =
        match
            sp.GetRequiredService<IFactStore>().Assert(scope, observedDraft)
            |> Async.RunSynchronously
        with
        | Ok fact -> fact
        | Error e -> failtestf "fact assert failed: %s" (FactStoreError.describe e)

    sp, scope, modelledFact, observedFact, seen

let private fixedAnswerProvider (recordCall: string * string list -> unit) (replies: string list) : IAIProvider =
    let mutable turn = 0

    { new IAIProvider with
        member _.Capabilities = {
            Streaming = false
            ToolUse = true
            Vision = false
            SupportsPromptCaching = false
            SupportsTriage = false
            TriageModelId = None
            ProviderName = "scripted"
            Model = "scripted-model"
        }

        member _.SendMessage(_messages, tools, systemPrompt, _onStream, _retryPolicy) = async {
            recordCall (systemPrompt |> Option.defaultValue "", tools |> List.map _.Name)
            let idx = min turn (replies.Length - 1)
            turn <- turn + 1

            return
                Ok {
                    Content = replies[idx]
                    ToolCalls = []
                    StopReason = StopReason.EndTurn
                    Usage = None
                }
        }

        member this.SendStructuredMessage(messages, tools, systemPrompt, schema, retryPolicy) =
            IAIProviderDefaults.sendStructuredViaFallback this messages tools systemPrompt schema retryPolicy
    }

let private perNarrativeTests =
    testList "per-narrative mfact: admission" [

        testCase
            "two narratives over one composed modelled store: the narrative declaring mfact passes, gets the tools, and seals its certificate; the default narrative withholds the tools and refuses the mfact citation by name"
        <| fun _ ->
            let sections = [
                {
                    Id = "summary"
                    Heading = "Summary"
                    Guidance = "State the week's revenue."
                }
            ]

            let tradeReport =
                GroundedNarrativeDefinition.create
                    "daily-trade"
                    "Daily trade"
                    "trade"
                    "principal-trade"
                    "Daily trade"
                    "Report yesterday's trade."
                    sections
                |> GroundedNarrativeDefinition.withRepairPolicy GroundedRepairPolicy.refuseOnOffence

            let executiveBriefing =
                GroundedNarrativeDefinition.create
                    "executive-briefing"
                    "Executive briefing"
                    "analytics"
                    "principal-exec"
                    "Executive briefing"
                    "Report observed trade and modelled revenue."
                    sections
                |> GroundedNarrativeDefinition.withCitableReferenceKinds [ ModelledFactCitation.ReferenceKind ]
                |> GroundedNarrativeDefinition.withRepairPolicy GroundedRepairPolicy.refuseOnOffence

            let mutable citationAnswer = ""

            let sp, scope, modelledFact, observedFact, seen =
                twoNarrativesApp (fun _ record -> fixedAnswerProvider record [ citationAnswer ]) [
                    tradeReport
                    executiveBriefing
                ]

            let mfactRef = ModelledFactCitation.reference modelledFact

            citationAnswer <-
                sprintf
                    """{"sections":[{"id":"summary","paragraphs":["Observed revenue was [[Observed revenue|1.18m|%s]] and modelled revenue was [[Modelled revenue|1.25m|%s]]."]}]}"""
                    observedFact.FactId
                    mfactRef

            let runner = sp.GetRequiredService<IGroundedNarrativeRun>()

            let runKey key =
                runner.Run {
                    RunKey = key
                    Scope = scope
                    Access = None
                    Trigger = "test"
                    Moves = []
                }
                |> Async.RunSynchronously

            match runKey executiveBriefing.Key with
            | GroundedNarrativePublished(_, _, citations, _, Ok certificate, _, Ok()) ->
                Expect.contains
                    citations
                    {
                        ReferenceKind = ModelledFactCitation.ReferenceKind
                        Reference = mfactRef
                    }
                    "the narrative admitting mfact cites the modelled figure"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(certificate.CertificateJson, PlatformJson.options)

                Expect.exists
                    (sealedCert.Body.Admissions |> Option.defaultValue [])
                    (fun a -> a.Kind = ModelledFactCitation.AdmissionKind && a.Reference = mfactRef)
                    "and seals the modelled-fact admission in its certificate"
            | other ->
                failtestf
                    "executive briefing declaring mfact must publish with a certificate, got %s"
                    (GroundedNarrativeOutcome.describe other)

            let execCall = seen["principal-exec"] |> Seq.head

            Expect.containsAll
                execCall.Tools
                [ ModelledFactQueryTool.QueryName; ModelledFactQueryTool.ListName ]
                "the narrative declaring mfact is offered both modelled-fact tools"

            Expect.stringContains
                (execCall.SystemPrompt |> Option.defaultValue "")
                ModelledFactCitation.ReferenceKind
                "and its instruction names mfact among the kinds it may cite"

            match runKey tradeReport.Key with
            | GroundedNarrativeRefused([ offence ], Ok()) ->
                Expect.equal
                    offence.Reason
                    (UndeclaredReferenceKind(tradeReport.Key, ModelledFactCitation.ReferenceKind, mfactRef))
                    "the default narrative refuses mfact by name"

                let described = GroundingOffenceReason.describe offence.Reason
                Expect.stringContains described ModelledFactCitation.ReferenceKind "the refusal names the kind"
                Expect.stringContains described tradeReport.Key "and names the narrative"
            | other ->
                failtestf
                    "default trade report citing mfact must be refused, got %s"
                    (GroundedNarrativeOutcome.describe other)

            let tradeCall = seen["principal-trade"] |> Seq.head

            Expect.isFalse
                (List.contains ModelledFactQueryTool.QueryName tradeCall.Tools)
                "query_modelled_facts is withheld from a narrative that does not declare mfact"

            Expect.isFalse
                (List.contains ModelledFactQueryTool.ListName tradeCall.Tools)
                "list_modelled_fact_models is withheld from a narrative that does not declare mfact"

            let tradePrompt = tradeCall.SystemPrompt |> Option.defaultValue ""

            Expect.stringContains
                tradePrompt
                "This report may cite references of these kinds only: fact (by bare id), calc, fcst, knowledge, view; every other reference kind is refused."
                "the instruction states the exact admitted kinds"

            Expect.isFalse
                (tradePrompt.Contains ModelledFactCitation.ReferenceKind)
                "and does not tell the default narrative it may cite mfact"

        testCase
            "an undeclared mfact citation is not repaired by dropping the citation and keeping the number, and CertifyWith refuses to seal it"
        <| fun _ ->
            let sections = [
                {
                    Id = "summary"
                    Heading = "Summary"
                    Guidance = "State the week's revenue."
                }
            ]

            let policy: GroundedRepairPolicy = {
                MaxRepairRounds = 2
                MaxRoundsWithoutProgress = 2
                MaxRunTokens = None
                PublishGroundedRemainder = false
            }

            let tradeReport =
                GroundedNarrativeDefinition.create
                    "daily-trade"
                    "Daily trade"
                    "trade"
                    "principal-trade"
                    "Daily trade"
                    "Report yesterday's trade."
                    sections
                |> GroundedNarrativeDefinition.withRepairPolicy policy

            let mutable replies: string list = []

            let sp, scope, modelledFact, _, _ =
                twoNarrativesApp (fun _ record -> fixedAnswerProvider record replies) [ tradeReport ]

            let mfactRef = ModelledFactCitation.reference modelledFact

            replies <- [
                sprintf
                    """{"sections":[{"id":"summary","paragraphs":["The model puts revenue at [[Modelled revenue|1.25m|%s]]."]}]}"""
                    mfactRef
                """{"repairs":[{"section":"summary","element":1,"text":"The model puts revenue at 1.25m."}]}"""
                """{"repairs":[{"section":"summary","element":1,"text":"The model puts revenue at [[Modelled revenue|1.25m]]."}]}"""
            ]

            let outcome =
                sp.GetRequiredService<IGroundedNarrativeRun>().Run {
                    RunKey = tradeReport.Key
                    Scope = scope
                    Access = None
                    Trigger = "test"
                    Moves = []
                }
                |> Async.RunSynchronously

            match outcome with
            | GroundedNarrativeRefused(offences, Ok()) ->
                Expect.isNonEmpty offences "dropping the mfact citation while keeping 1.25m still refuses the narrative"

                Expect.isEmpty
                    (sp.GetRequiredService<INarrativeStore>().List(scope.ScopeId, 10)
                     |> Async.RunSynchronously)
                    "and publishes nothing"
            | other ->
                failtestf
                    "repair dropping citation and keeping the number must still refuse, got %s"
                    (GroundedNarrativeOutcome.describe other)

            let gate = sp.GetRequiredService<INarrativeGroundingGate>()
            let document = stating "1.25m" mfactRef

            let tradeOptions: GroundingCheckOptions = {
                Instruction = Some(GroundingInstruction.ofDefinition 0 tradeReport)
                LateStage = false
                Narrative = Some(GroundingNarrative.ofDefinition tradeReport)
            }

            let citations = [
                {
                    ReferenceKind = ModelledFactCitation.ReferenceKind
                    Reference = mfactRef
                }
            ]

            match
                GroundingCertification.run
                    gate
                    scope
                    tradeReport.Principal
                    tradeReport.Surface
                    tradeOptions
                    "narrative-undeclared-cert"
                    document
                    citations
                |> Async.RunSynchronously
            with
            | Error reason ->
                Expect.stringContains reason ModelledFactCitation.ReferenceKind "certificate sealing refuses mfact"
                Expect.stringContains reason tradeReport.Key "and names the narrative"
            | Ok cert -> failtestf "CertifyWith must refuse an undeclared reference kind, got %A" cert
    ]

let tests =
    testList "Phase 1526 — mfact: citations of published model outputs" [
        gateTests
        signingTests
        compositionTests
        perNarrativeTests
    ]