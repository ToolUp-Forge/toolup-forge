// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.NarrativeViewCitationTests

// ─── A grounded narrative cites a figure read through a declared view ──
//
// What this pack pins:
//
//   1. **Before a view kind is registered** a `view:` reference is refused as
//      an unregistered kind, and a view figure stated with no reference is
//      refused, as every other figure is.
//   2. **With it registered** a figure a page drew through a view, cited by
//      the reference `ViewRegistry.citationOf` mints, is admitted when it
//      states the point and refused when it does not; a facts-only
//      narrative is checked as before.
//   3. **The point traces to its facts**: read again for the reader, the
//      point is the page's own, and over a view that keeps each point one
//      fact's figure its inputs are that fact.
//   4. **Refusals, by name**: a withheld point is never citable, a point
//      the reader may not see is undisclosable, and an undeclared view,
//      arguments the view does not take, a column it does not declare and a
//      moved version are each refused for that reason.
//   5. **The certificate** seals the view admission, with its inputs among
//      the cited facts, and verifies.
//   6. **Composition**: `ViewRegistry.withCitations` registers the kind the
//      gate is built with, composes nothing without a fact store or a view,
//      and refuses a second kind.

open System
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Remoting.Json.SystemTextJson
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Grounding
open ToolUp.Platform.Narrative
open ToolUp.Platform.Secrets
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Testing
open ToolUp.Facts.Presentation
open ToolUp.AI.Wire.Conformance

module Dm = ToolUp.Platform.Tests.InProcess.DatasetModelRegistryTests
module Rf = ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures
module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

// ─── Fixtures ───────────────────────────────────────────────────────

let private columnsOf (names: string list) : FactViewColumn list =
    names
    |> List.map (fun name -> {
        Name = name
        Description = sprintf "The view's %s." name
    })

let private seriesKeys = [
    FactBrowseSlice.SubjectColumn, FactBrowseSlice.SubjectColumn
    FactBrowseSlice.PathColumn, FactBrowseSlice.PathColumn
    FactBrowseSlice.FromColumn, FactBrowseSlice.FromColumn
    FactBrowseSlice.ToColumn, FactBrowseSlice.ToColumn
]

/// Revenue per site and day above `min`: each point is one fact's figure.
let private trading: FactViewDefinition = {
    Dm.view "trade_revenue" Rf.trade.Id [
        Filter(Binary(Gt, Col "revenue", Param "min"))
        Project(seriesKeys @ [ "revenue", "revenue" ])
    ] with
        Columns = columnsOf [ "subject"; "subject_path"; "period_from"; "period_to"; "revenue" ]
}

/// Revenue, the restricted margin and revenue less margin per site and day,
/// above `min`: the margin and the net are withheld from every reader.
let private netting: FactViewDefinition = {
    Dm.view "trade_net" Rf.trade.Id [
        Join(Ref Rf.margins.Id, Dm.keys, JoinKind.Left)
        Filter(Binary(Gt, Col "revenue", Param "min"))
        Project(seriesKeys @ [ "revenue", "revenue"; "margin", "margin" ])
        Derive("net", Binary(Sub, Col "revenue", Col "margin"))
    ] with
        Columns =
            columnsOf [
                "subject"
                "subject_path"
                "period_from"
                "period_to"
                "revenue"
                "margin"
                "net"
            ]
}

/// The trade views registered over the dataset model.
let registered () : RegisteredView list =
    Dm.viewsOf (Dm.composition Dm.model Dm.described [ trading; netting ])

/// The world a narrative is checked in: the fact browse over the trade and
/// margin tables, the narrative gate's own disclosure gate and its issuer.
type private ViewWorld = {
    World: Rf.World
    Views: RegisteredView list
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Secrets: ISecretStore
}

let private viewWorld () : ViewWorld =
    let storage = InMemoryBlobStorage()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        Rf.day1.AddDays(10.0).AddSeconds(float ticks.Value)

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some Rf.registry) clock

    let writer =
        DefaultFactTableWriter.createWithClock store storage events Rf.tables (Some Rf.registry) clock

    let inner = FactDisclosureGate(store, events)
    let gate = Rf.OverlayGate inner
    let scopeId = "team-" + Guid.NewGuid().ToString "N"
    let views = registered ()

    let w: Rf.World = {
        Deps = {
            Tables = Rf.tables
            Writer = Some writer
            Store = store
            Gate = gate
            Registry = Some Rf.registry
            Clock = clock
            Views = Some(ViewRegistry.seriesReader views)
        }
        Gate = gate
        Scope =
            ScopeResolution.ofStorageScope {
                ScopeId = scopeId
                Container = "container-" + scopeId
                Persist = true
            }
    }

    Rf.seed writer w.Scope Rf.trade "revenue"
    Rf.seed writer w.Scope Rf.margins "margin"

    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

    let secrets = Fakes.TestSecretStore() :> ISecretStore

    let signer =
        DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-view" Ed25519

    {
        World = w
        Views = views
        Disclosure = inner
        Issuer = GroundingCertificate.createIssuer graph store inner events (Some signer)
        Secrets = secrets
    }

let private source (view: string) : FactSeriesViewSource = {
    ViewId = view
    Arguments = Map.ofList [ "min", FactViewArgument.Integer 0 ]
}

/// The series a page draws: the view's column over the three days.
let private pageQuery (view: string) (column: string) : FactSeriesQuery = {
    TableId = Rf.trade.Id
    Metric = column
    SubjectPrefix = []
    SubjectLevel = None
    PeriodFrom = Rf.day1
    PeriodTo = Rf.day1.AddDays 3.0
    MaxPoints = FactBrowseApi.MaxSeriesPoints
    View = Some(source view)
    Grain = None
}

let private pageSeries (vw: ViewWorld) (view: string) (column: string) : FactSeries =
    match
        FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" (pageQuery view column)
        |> Async.RunSynchronously
    with
    | Ok series -> series
    | Error e -> failtestf "the page's series: %s" e

/// The point a page draws for site `site` on day `day` (0-based).
let private pointAt (series: FactSeries) (site: string) (day: int) : FactSeriesPoint =
    series.Points
    |> List.find (fun p -> List.last p.SubjectPath = site && p.PeriodFrom = Rf.day1.AddDays(float day))

let private docOf (spans: InlineSpan list) : NarrativeDocument = {
    Title = "Trading"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "Yesterday"
            Subheading = None
            Elements = [ NarrativeElement.Paragraph spans ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private stating (value: string) (reference: string option) =
    docOf [
        InlineSpan.Text "The second site took "
        InlineSpan.Metric("revenue", value, reference)
        InlineSpan.Text "."
    ]

let private gateOf (vw: ViewWorld) (kinds: ICitableReferenceKind list) : INarrativeGroundingGate =
    FactNarrativeGroundingGate.create vw.World.Deps.Store vw.Disclosure (Some Rf.registry) kinds vw.Issuer

let private check (vw: ViewWorld) (gate: INarrativeGroundingGate) (document: NarrativeDocument) =
    gate.Check(vw.World.Scope, "reader", FactNarrativePublication, document)
    |> Async.RunSynchronously

let private reasonsOf (verdict: NarrativeGroundingVerdict) : GroundingOffenceReason list =
    match verdict with
    | Ungrounded offences -> offences |> List.map _.Reason
    | Grounded _ -> []

/// The page's point of the table itself, read with no view: its fact id is
/// the one the view's point is that fact's figure.
let private factIdOf (vw: ViewWorld) (site: string) (day: int) : string =
    let tableQuery = {
        pageQuery "trade_revenue" "revenue" with
            View = None
    }

    match
        FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" tableQuery
        |> Async.RunSynchronously
    with
    | Ok series -> (pointAt series site day).FactId
    | Error e -> failtestf "the table's series: %s" e

let private kindOf (vw: ViewWorld) : IViewCitationKind =
    ViewRegistry.citations vw.Views vw.World.Deps

let private recheck (vw: ViewWorld) (reference: string) : ViewCitationCheck =
    (kindOf vw)
        .Recheck(vw.World.Scope, "reader", FactNarrativePublication, snd (NarrativeGrounding.referenceKind reference))
    |> Async.RunSynchronously

/// The reference a page's point of `view`'s `column` is cited by.
let private minted (vw: ViewWorld) (view: string) (column: string) (site: string) (day: int) =
    let series = pageSeries vw view column
    let point = pointAt series site day

    match ViewRegistry.citationOf series (source view) point with
    | Ok reference -> reference, point
    | Error reason -> failtestf "the point must be citable: %s" reason

/// A view reference written by hand.
let private handWritten =
    "view:trade_revenue@1.0.0/revenue//2026-10-01/2026-10-04/north%3Es2/2026-10-02/2026-10-03/min=i%3A0"

// ─── Before a view kind is registered ───────────────────────────────

let private beforeTests =
    testList "before a view kind is registered" [

        test "a figure equal to a view point, cited as a view, is refused as an unregistered kind" {
            let vw = viewWorld ()
            let point = pointAt (pageSeries vw "trade_revenue" "revenue") "s2" 1
            let rendering = Option.get point.Rendering
            let verdict = check vw (gateOf vw []) (stating rendering (Some handWritten))

            Expect.equal
                (reasonsOf verdict)
                [ UnregisteredReferenceKind("view", handWritten) ]
                "an unregistered kind, named"
        }

        test "a figure equal to a view point, stated with no reference, is refused" {
            let vw = viewWorld ()
            let point = pointAt (pageSeries vw "trade_revenue" "revenue") "s2" 1
            let verdict = check vw (gateOf vw []) (stating (Option.get point.Rendering) None)

            Expect.equal (reasonsOf verdict) [ MetricWithoutReference ] "a metric with no reference"
        }
    ]

// ─── With the view kind registered ──────────────────────────────────

let private citingTests =
    testList "with the view kind registered" [

        test "a view figure cited by its reference is admitted" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            match check vw (gateOf vw [ kindOf vw ]) (stating (Option.get point.Rendering) (Some reference)) with
            | Grounded citations ->
                Expect.contains
                    (citations |> List.map _.ReferenceKind)
                    ViewCitation.ReferenceKind
                    "cited as a view figure"
            | other -> failtestf "the figure must be admitted, got %A" other
        }

        test "the reference is the one the hand-written form names" {
            let vw = viewWorld ()
            let reference, _ = minted vw "trade_revenue" "revenue" "s2" 1
            Expect.equal reference handWritten "the view, its column, the read, the point and the arguments"
        }

        test "a view figure stated with no reference is still refused" {
            let vw = viewWorld ()
            let _, point = minted vw "trade_revenue" "revenue" "s2" 1

            let verdict =
                check vw (gateOf vw [ kindOf vw ]) (stating (Option.get point.Rendering) None)

            Expect.equal (reasonsOf verdict) [ MetricWithoutReference ] "a metric with no reference"
        }

        test "a figure other than the point's is misstated" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            match reasonsOf (check vw (gateOf vw [ kindOf vw ]) (stating "£1.00" (Some reference))) with
            | [ MisstatedValue(cited, "£1.00", current) ] ->
                Expect.equal cited reference "the reference"
                Expect.equal current (Option.get point.Rendering) "the point's own rendering"
            | other -> failtestf "a misstated value, got %A" other
        }

        test "a narrative citing facts alone is checked as before" {
            let vw = viewWorld ()
            let factId = factIdOf vw "s2" 1

            let rendering =
                (minted vw "trade_revenue" "revenue" "s2" 1 |> snd).Rendering |> Option.get

            let document = stating rendering (Some factId)
            let without = check vw (gateOf vw []) document
            let viewing = check vw (gateOf vw [ kindOf vw ]) document

            Expect.isTrue (NarrativeGroundingVerdict.isGrounded without) "grounded on the fact"
            Expect.equal viewing without "the view kind changes nothing for a fact"
        }
    ]

// ─── The point traces to its facts ──────────────────────────────────

let private tracingTests =
    testList "the point traces to its facts" [

        test "read again, the point is the page's own and its input is its one fact" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            match recheck vw reference with
            | ViewCitationHolds record ->
                Expect.equal (Some record.Value) point.Value "the page's value"
                Expect.equal (Some record.Rendering) point.Rendering "the page's rendering"
                Expect.equal record.Subject point.SubjectPath "the point's subject"
                Expect.equal record.Inputs [ factIdOf vw "s2" 1 ] "the one fact behind it"
                Expect.equal record.InputCount 1 "one fact"
                Expect.isTrue record.PointLocal "the point's own fact"
            | other -> failtestf "the point must hold, got %A" other
        }

        test "over a view that joins, the inputs are every fact the read read" {
            let vw = viewWorld ()
            let reference, _ = minted vw "trade_net" "revenue" "s2" 1

            match recheck vw reference with
            | ViewCitationHolds record ->
                Expect.isFalse record.PointLocal "not the point's own"
                Expect.contains record.Inputs (factIdOf vw "s2" 1) "a superset, never a subset"
                Expect.isGreaterThan record.InputCount 1 "more than the point's fact"
            | other -> failtestf "the point must hold, got %A" other
        }
    ]

// ─── Refusals, by name ──────────────────────────────────────────────

let private withVersion (version: string) (reference: string) =
    reference.Replace("@1.0.0/", "@" + version + "/")

let private refusalTests =
    testList "refusals, by name" [

        test "a withheld point is never citable" {
            let vw = viewWorld ()
            let series = pageSeries vw "trade_net" "net"
            let point = pointAt series "s2" 1
            Expect.isTrue point.Withheld "the net reads the restricted margin"

            match ViewRegistry.citationOf series (source "trade_net") point with
            | Error reason -> Expect.stringContains reason "withheld" "refused as withheld"
            | Ok reference -> failtestf "a withheld point must not be citable, got %s" reference

            let written =
                handWritten.Replace("trade_revenue@", "trade_net@").Replace("/revenue/", "/net/")

            match reasonsOf (check vw (gateOf vw [ kindOf vw ]) (stating "£1.00" (Some written))) with
            | [ UndisclosableReference(cited, _) ] -> Expect.equal cited written "the reference, not the value"
            | other -> failtestf "undisclosable, got %A" other
        }

        test "a point the reader may not see is undisclosable" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1
            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]

            Expect.equal
                (reasonsOf (check vw (gateOf vw [ kindOf vw ]) (stating (Option.get point.Rendering) (Some reference))))
                [ UndisclosableReference(reference, "trade-figures") ]
                "withheld from this reader"
        }

        test "an undeclared view is refused by name" {
            let vw = viewWorld ()
            let written = handWritten.Replace("trade_revenue@", "trade_missing@")

            match recheck vw written with
            | ViewCitationRefused(ViewCitationRefusal.UndeclaredView("trade_missing", declared)) ->
                Expect.equal declared [ "trade_revenue"; "trade_net" ] "the declared views"
            | other -> failtestf "an undeclared view, got %A" other

            Expect.equal
                (reasonsOf (check vw (gateOf vw [ kindOf vw ]) (stating "£1.00" (Some written))))
                [ UnresolvedReference written ]
                "unresolved at the gate"
        }

        test "arguments the view does not take are refused by name" {
            let vw = viewWorld ()
            let written = handWritten.Replace("/min=", "/max=")

            match recheck vw written with
            | ViewCitationRefused(ViewCitationRefusal.ArgumentsNotTaken("trade_revenue", _)) -> ()
            | other -> failtestf "arguments not taken, got %A" other
        }

        test "a column the view does not declare is refused by name" {
            let vw = viewWorld ()
            let written = handWritten.Replace("/revenue/", "/margin/")

            match recheck vw written with
            | ViewCitationRefused(ViewCitationRefusal.ReadRefused("trade_revenue", _)) -> ()
            | other -> failtestf "a read refused, got %A" other
        }

        test "a malformed reference is refused by name" {
            let vw = viewWorld ()

            match recheck vw "view:trade_revenue@1.0.0/revenue" with
            | ViewCitationRefused(ViewCitationRefusal.MalformedReference _) -> ()
            | other -> failtestf "malformed, got %A" other
        }

        test "a reference to a version the view has moved from is superseded" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1
            let earlier = withVersion "0.9.0" reference

            match recheck vw earlier with
            | ViewCitationMoved "1.0.0" -> ()
            | other -> failtestf "moved to the declared version, got %A" other

            Expect.equal
                (reasonsOf (check vw (gateOf vw [ kindOf vw ]) (stating (Option.get point.Rendering) (Some earlier))))
                [ SupersededReference(earlier, None) ]
                "superseded at the gate"
        }
    ]

// ─── The certificate ────────────────────────────────────────────────

let private certificateTests =
    testList "the certificate" [

        testAsync "the view admission is sealed with its inputs, and verifies" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1
            let factId = factIdOf vw "s2" 1
            let gate = gateOf vw [ kindOf vw ]
            let document = stating (Option.get point.Rendering) (Some reference)

            let citations =
                match check vw gate document with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            match!
                (gate :?> IInstructedNarrativeGroundingGate)
                    .CertifyWith(
                        vw.World.Scope,
                        "reader",
                        FactNarrativePublication,
                        "narrative-view",
                        document,
                        GroundingCheckOptions.none,
                        citations
                    )
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                Expect.contains issued.CitedFactIds factId "the chain reaches the point's fact"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                let admission =
                    match sealedCert.Body.Admissions with
                    | Some [ admission ] -> admission
                    | other -> failtestf "one admission must be sealed, got %A" other

                Expect.equal admission.Kind ViewCitation.ReferenceKind "Kind=view"
                Expect.equal admission.Reference reference "as cited"

                let attribute name =
                    CertificateAdmission.attribute name admission |> Option.defaultValue []

                Expect.equal (attribute ViewCitation.ViewAttribute) [ "trade_revenue"; "1.0.0" ] "the view"
                Expect.equal (attribute ViewCitation.ColumnAttribute) [ "revenue" ] "its column"
                Expect.equal (attribute ViewCitation.ArgumentsAttribute) [ "min=i:0" ] "its arguments"

                Expect.equal
                    (attribute ViewCitation.PointAttribute)
                    [ "north>s2"; "2026-10-02"; "2026-10-03" ]
                    "the point"

                Expect.equal (attribute CertificateAdmission.InputsAttribute) [ factId ] "its input"
                Expect.equal (attribute ViewCitation.InputCountAttribute) [ "1"; "point" ] "the point's own"

                Expect.equal
                    (attribute CertificateAdmission.ResultAttribute)
                    [ Option.get point.Rendering ]
                    "its figure"

                let verifier = DefaultArtefactVerifier.create vw.Secrets

                match! GroundingCertificate.verify verifier sealedCert with
                | Ok() -> ()
                | Error e -> failtestf "the certificate must verify: %s" (VerificationError.describe e)
        }
    ]

// ─── Composition ────────────────────────────────────────────────────

let private enabledApp () = {
    ServerApp.empty with
        Config = {
            ServerConfig.defaults with
                Stores = {
                    ServerConfig.defaults.Stores with
                        FactStore = FeatureMode.Enabled
                }
        }
}

/// The services `app`'s contributions register over `vw`'s fact browse.
let private servicesOf (vw: ViewWorld) (app: ServerApp) : IServiceCollection =
    let services = ServiceCollection() :> IServiceCollection
    let deps = vw.World.Deps

    services
        .AddSingleton<IFactStore>(deps.Store)
        .AddSingleton<IHeldFactDisclosureGate>(deps.Gate)
        .AddSingleton<IFactTableRegistry>(deps.Tables)
        .AddSingleton<IMetricRegistry>(Rf.registry)
        .AddSingleton<IFactViewSeriesReader>(ViewRegistry.seriesReader vw.Views)
    |> ignore

    for contribution in app.Contributions do
        match contribution.Kind with
        | Service register -> register services |> ignore
        | _ -> ()

    services

let private compositionTests =
    testList "composition" [

        test "withCitations registers the view kind the gate is built with" {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            use provider =
                (servicesOf vw (ViewRegistry.withCitations vw.Views (enabledApp ()))).BuildServiceProvider()

            let kinds = provider.GetServices<ICitableReferenceKind>() |> List.ofSeq
            Expect.equal (kinds |> List.map _.Kind) [ ViewCitation.ReferenceKind ] "the view kind, once"

            Expect.isTrue
                (check vw (gateOf vw kinds) (stating (Option.get point.Rendering) (Some reference))
                 |> NarrativeGroundingVerdict.isGrounded)
                "the composed kind admits the figure"
        }

        test "withCitations composes nothing without a fact store or a view" {
            let views = registered ()

            Expect.isTrue
                (Object.ReferenceEquals(ViewRegistry.withCitations views ServerApp.empty, ServerApp.empty))
                "no fact store: nothing"

            let app = enabledApp ()
            Expect.isTrue (Object.ReferenceEquals(ViewRegistry.withCitations [] app, app)) "no view: nothing"
        }

        test "a second view kind is refused" {
            let vw = viewWorld ()

            let twice =
                enabledApp ()
                |> ViewRegistry.withCitations vw.Views
                |> ViewRegistry.withCitations vw.Views

            match
                (try
                    servicesOf vw twice |> ignore
                    None
                 with CompositionRefused refusal ->
                     Some refusal)
            with
            | Some(CompositionRefusal.InvalidDeclaration("ViewRegistry.withCitations", _)) -> ()
            | other -> failtestf "a second kind must be refused, got %A" other
        }
    ]

// ─── The contract packs ─────────────────────────────────────────────

/// The part of a `view:` reference after its `:`.
let private idOf (reference: string) =
    snd (NarrativeGrounding.referenceKind reference)

/// A world with a page's point minted, which is current, and the net view's
/// point over the restricted margin, which is withheld.
let private mintedPair () =
    let vw = viewWorld ()
    let current, _ = minted vw "trade_revenue" "revenue" "s2" 1

    let withheld =
        handWritten.Replace("trade_revenue@", "trade_net@").Replace("/revenue/", "/net/")

    vw, idOf current, idOf withheld

/// A scope over the same stores that holds no trade.
let private emptyScope () =
    let scopeId = "team-" + Guid.NewGuid().ToString "N"

    ScopeResolution.ofStorageScope {
        ScopeId = scopeId
        Container = "container-" + scopeId
        Persist = true
    }

/// An undeclared view, and a malformed reference.
let private unheld = [
    idOf (handWritten.Replace("trade_revenue@", "trade_missing@"))
    idOf "view:trade_revenue@1.0.0/revenue"
]

/// The plain face: the kind reads only under a resolved scope, so it resolves
/// nothing from a scope id, the points the scoped face finds current included.
let private plainHarness () : ICitableReferenceKindContract.CitableReferenceKindHarness =
    let vw, current, denied = mintedPair ()

    {
        Kind = kindOf vw
        ScopeId = vw.World.Scope.ScopeId
        Principal = "reader"
        Current = []
        Withheld = []
        Unresolved = current :: denied :: unheld
        NotHeldIn = []
    }

let private scopedHarness () : IScopedCitableReferenceKindContract.ScopedCitableReferenceKindHarness =
    let vw, current, denied = mintedPair ()

    {
        // The kind is registered as both faces; the scoped one is what a
        // reader holding a resolved scope asks.
        Kind = kindOf vw :?> IScopedCitableReferenceKind
        Scope = vw.World.Scope
        OtherScope = emptyScope ()
        Principal = "reader"
        Surface = FactNarrativePublication
        Current = [ current ]
        Withheld = [ denied ]
        Unresolved = unheld
    }

let private contractTests =
    testList "the contract packs" [
        ICitableReferenceKindContract.tests "ViewRegistry.citations" plainHarness
        IScopedCitableReferenceKindContract.tests "ViewRegistry.citations" scopedHarness
    ]

// ─── The doors past publication ─────────────────────────────────────
//
// A view citation is judged at the knowledge-base commit and at retrieval
// by the view kind's own recheck, so each door admits exactly what the
// recheck finds current for the reader and nothing it does not.

let private doorTests =
    testList "the doors past publication" [

        testCaseAsync "a view citation passes both doors exactly when its recheck finds it current"
        <| async {
            let vw = viewWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            let gate = gateOf vw [ kindOf vw ] :?> ICitationDisclosureGate |> Some

            let holds () =
                match recheck vw reference with
                | ViewCitationHolds _ -> true
                | _ -> false

            Expect.isTrue (holds ()) "the recheck finds the minted point current"

            let! permitted = Doors.throughBothDoors gate vw.World.Scope "reader" (Option.get point.Rendering) reference

            Expect.isOk permitted.Committed "committed as the recheck admits it"
            Expect.isTrue permitted.Retrieved "and retrieved"

            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]
            Expect.isFalse (holds ()) "the recheck no longer finds it current"

            let! denied = Doors.throughBothDoors gate vw.World.Scope "reader" (Option.get point.Rendering) reference

            match denied.Committed with
            | Error reason -> Expect.stringContains reason reference "the refusal names the reference"
            | Ok _ -> failtest "a view point withheld from the reader was committed"

            Expect.isFalse denied.Retrieved "and its chunk is not retrieved"
        }
    ]

// ─── The re-check reads what the view reads ─────────────────────────
//
// The kind re-reads each table through the browse's view-input read, naming
// only the columns the view reads; the oracle is the re-check over the
// browser slice, which read every column of every table.

let private inputTests =
    testList "the re-check reads what the view reads, and answers as the whole read did" [

        test "every page point of both views, before and after a fact is denied" {
            let vw = viewWorld ()

            let whole (reference: string) =
                let gated = {
                    vw.World.Deps with
                        Gate = FactBrowseHandler.atSurface FactNarrativePublication vw.World.Deps.Gate
                }

                ViewRegistry.recheck
                    vw.Views
                    (FactBrowseHandler.querySlice gated vw.World.Scope "reader")
                    (vw.World.Deps.Clock())
                    (snd (NarrativeGrounding.referenceKind reference))
                |> Async.RunSynchronously

            let references = [
                for view, columns in [ "trade_revenue", [ "revenue" ]; "trade_net", [ "revenue"; "margin"; "net" ] ] do
                    for column in columns do
                        let series = pageSeries vw view column

                        for point in series.Points do
                            match ViewRegistry.citationOf series (source view) point with
                            | Ok reference -> reference
                            | Error _ -> ()
            ]

            Expect.isGreaterThanOrEqual references.Length 12 "every citable point of both views"

            let compare (label: string) =
                for reference in references do
                    Expect.equal (recheck vw reference) (whole reference) (sprintf "%s: %s" label reference)

            compare "as written"
            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]
            compare "with a fact denied"
        }
    ]

// ─── A block drawn through a view cites its view ────────────────────
//
// A chart or table a render tool draws through a view carries the `view:`
// references of the points it drew, so a door that judges a block's
// citations reads the view again for its reader. The stored request names
// the view and its arguments and nothing more: never the version, the
// subject or the period a view citation names, so the block's provenance
// records the minted references themselves.

/// A request of `kind` over `view`'s `column`, its subjects under `prefix`,
/// drawn at day `lastDay` (0-based) over `rangeDays` days.
let private blockRequest
    (kind: ToolUp.Facts.Presentation.PresentationKind)
    (view: string)
    (column: string)
    (prefix: string list)
    (lastDay: int)
    (rangeDays: int)
    : ToolUp.Facts.Presentation.PresentationRequest =
    {
        Kind = kind
        TableId = Rf.trade.Id
        Metrics = [ column ]
        SubjectPrefix = prefix
        SubjectLevel = None
        Period = ToolUp.Facts.Presentation.PresentationPeriod.Ending(Rf.day1.AddDays(float lastDay), rangeDays)
        CompareTo = None
        Title = None
        Annotations = []
        View = Some(source view)
    }

/// The provenance of the block the render tool for `request`'s kind drew for
/// the reader.
let private blockOf (vw: ViewWorld) (request: ToolUp.Facts.Presentation.PresentationRequest) =
    let tool =
        if request.Kind = ToolUp.Facts.Presentation.PresentationKind.Table then
            ToolUp.Facts.Presentation.RenderTool.Table
        else
            ToolUp.Facts.Presentation.RenderTool.Chart

    let answer =
        ToolUp.Facts.Presentation.RenderTools.answerWith
            tool
            vw.World.Deps
            vw.World.Scope
            "reader"
            (ToolUp.Facts.Presentation.PresentationRequest.toJson request)
        |> Async.RunSynchronously

    match answer.Parts with
    | [ ToolUp.Platform.AI.BlockPart(_, provenance) ] -> provenance
    | other -> failtestf "expected one block, got %A (%s)" other answer.Text

/// A block's citations, as a door past publication reads them.
let private citationsOf (provenance: ToolUp.Platform.AI.BlockProvenance) =
    ToolUp.Facts.Presentation.Provenance.citations provenance

/// Whether a door that judges a block's citations shows it to the reader:
/// only when every citation it carries is disclosable to them.
let private shownAtDoor (vw: ViewWorld) (provenance: ToolUp.Platform.AI.BlockProvenance) : bool =
    let door = gateOf vw [ kindOf vw ] :?> ICitationDisclosureGate
    let citations = citationsOf provenance

    let verdicts =
        door.Disclose(vw.World.Scope, "reader", FactNarrativePublication, citations)
        |> Async.RunSynchronously

    citations
    |> List.forall (fun c -> CitationDisclosure.verdictFor verdicts c = CitationVerdict.Disclosable)

/// The one-point block: the second site's revenue on the second day.
let private onePoint () =
    blockRequest ToolUp.Facts.Presentation.PresentationKind.Breakdown "trade_revenue" "revenue" [ "north"; "s2" ] 1 1

let private blockTests =
    testList "a block drawn through a view cites its view" [

        test "each block kind's stored request names the view, never the version or the point its citation names" {
            let vw = viewWorld ()
            let version = (Option.get (pageSeries vw "trade_revenue" "revenue").View).Version

            for kind in
                [
                    ToolUp.Facts.Presentation.PresentationKind.Trend
                    ToolUp.Facts.Presentation.PresentationKind.Breakdown
                    ToolUp.Facts.Presentation.PresentationKind.Comparison
                    ToolUp.Facts.Presentation.PresentationKind.Table
                ] do
                let label = ToolUp.Facts.Presentation.PresentationRequest.kindName kind
                let request = blockRequest kind "trade_revenue" "revenue" [] 2 3
                let provenance = blockOf vw request

                match ToolUp.Facts.Presentation.PresentationRequest.ofJson provenance.Request with
                | Ok stored -> Expect.equal stored.View request.View (label + ": the view and its arguments")
                | Error e ->
                    failtestf
                        "%s: the stored request: %s"
                        label
                        (ToolUp.Facts.Presentation.PresentationRequestError.describe e)

                Expect.isFalse (provenance.Request.Contains("@" + version)) (label + ": no version")
                Expect.isFalse (provenance.Request.Contains "north") (label + ": no subject a point sits at")
                Expect.isEmpty provenance.FactIds (label + ": a view's point has no fact id")
        }

        test "a block drawn wholly through a view cites the view point it drew" {
            let vw = viewWorld ()
            let provenance = blockOf vw (onePoint ())

            match citationsOf provenance with
            | [ NarrativeFacts.CitationRef.View id as citation ] ->
                match recheck vw (NarrativeFacts.CitationRef.render citation) with
                | ViewCitationHolds record ->
                    Expect.equal
                        (Some record.Value)
                        (pointAt (pageSeries vw "trade_revenue" "revenue") "s2" 1).Value
                        "the point the block drew"

                    Expect.equal record.Subject [ "north"; "s2" ] "at its subject"
                | other -> failtestf "the citation %s must hold, got %A" id other
            | other -> failtestf "expected one view citation, got %A" other
        }

        test "a reader the view's rule refuses is not shown the block at a door that judges citations" {
            let vw = viewWorld ()
            let provenance = blockOf vw (onePoint ())

            Expect.isTrue (shownAtDoor vw provenance) "shown while the reader may see the point"

            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]

            Expect.isFalse (shownAtDoor vw provenance) "not shown once the view's input is withheld from them"
        }

        test "a block drawn through a view records every view point it drew, and nothing else" {
            let vw = viewWorld ()

            let request =
                blockRequest ToolUp.Facts.Presentation.PresentationKind.Trend "trade_revenue" "revenue" [] 2 3

            let provenance = blockOf vw request
            let series = pageSeries vw "trade_revenue" "revenue"

            let expected =
                series.Points
                |> List.map (fun p -> ViewRegistry.citationOf series (source "trade_revenue") p)
                |> List.choose Result.toOption

            Expect.equal provenance.ViewCitations (Some expected) "a reference per point, in the order read"
            Expect.hasLength expected 6 "three days of two sites"
        }

        test "a block drawn through no view cites exactly its facts" {
            let vw = viewWorld ()

            let provenance =
                blockOf vw {
                    blockRequest ToolUp.Facts.Presentation.PresentationKind.Trend "trade_revenue" "revenue" [] 2 3 with
                        View = None
                }

            Expect.equal provenance.ViewCitations (Some []) "no view point"
            Expect.hasLength provenance.FactIds 6 "a fact per point"

            Expect.equal
                (citationsOf provenance)
                (provenance.FactIds |> List.map NarrativeFacts.CitationRef.Fact)
                "its facts, as before"

            Expect.isTrue (shownAtDoor vw provenance) "shown to a reader who may see them"
        }

        test "a block stored before blocks recorded view citations cites its facts and is not refused" {
            let vw = viewWorld ()
            let drawn = blockOf vw (onePoint ())

            let stored = { drawn with ViewCitations = None }

            Expect.isEmpty (citationsOf stored) "no fact of its own, and its view not recoverable"
            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]
            Expect.isTrue (shownAtDoor vw stored) "not refused: nothing it cites is withheld"
        }

        test "the view citations survive the conversation store, and the stored block is judged by them" {
            let vw = viewWorld ()
            let drawn = blockOf vw (onePoint ())
            let part = ToolUp.Platform.AI.BlockPart("{}", drawn)
            let written = JsonSerializer.Serialize([ part ], PlatformJson.options)

            let reread =
                match
                    JsonSerializer.Deserialize<ToolUp.Platform.AI.AIContentPart list>(written, PlatformJson.options)
                with
                | [ ToolUp.Platform.AI.BlockPart(_, provenance) ] -> provenance
                | other -> failtestf "one block part must read back, got %A" other

            Expect.equal reread drawn "re-read as written"
            Expect.equal (citationsOf reread) (citationsOf drawn) "citing what it cited"
            vw.World.Gate.Deny [ factIdOf vw "s2" 1 ]
            Expect.isFalse (shownAtDoor vw reread) "and refused once the view's input is withheld"
        }

        test "the conversation store writes and reads the pinned block literals, the legacy one included" {
            let write parts =
                JsonSerializer.Serialize<ToolUp.Platform.AI.AIContentPart list>(parts, PlatformJson.options)

            let read (json: string) =
                JsonSerializer.Deserialize<ToolUp.Platform.AI.AIContentPart list>(json, PlatformJson.options)

            Expect.equal
                (write [ BlockPartFixtures.viewBlock ])
                BlockPartFixtures.viewPartsJson
                "the view block's bytes"

            Expect.equal (read BlockPartFixtures.viewPartsJson) [ BlockPartFixtures.viewBlock ] "read back"

            Expect.equal
                (read BlockPartFixtures.legacyPartsJson)
                BlockPartFixtures.legacyParts
                "a block with no view citations member reads as none recorded"
        }

        test "a page request over a view resolves with the view citations a block of it records" {
            let vw = viewWorld ()

            let request =
                blockRequest ToolUp.Facts.Presentation.PresentationKind.Trend "trade_revenue" "revenue" [] 2 3

            let session =
                (PageResolutionCache None).Session(vw.World.Scope, "reader")
                |> Async.RunSynchronously

            let resolver =
                PageRequestResolver.create
                    session
                    (fun () -> async.Return "viewer")
                    vw.World.Deps
                    vw.World.Scope
                    "reader"

            match resolver.ResolvePresentation request |> Async.RunSynchronously with
            | Ok resolution ->
                Expect.equal (Some resolution.ViewCitations) (blockOf vw request).ViewCitations "the block's own"
                Expect.isNonEmpty resolution.ViewCitations "a reference per point"

                Expect.stringContains (PageResolution.toJson resolution) "\"viewCitations\"" "the resolution names them"
            | Error e -> failtestf "the page refused: %s" (PageRefusal.describe e)
        }
    ]

let tests =
    testList "A grounded narrative cites a figure read through a declared view" [
        blockTests
        doorTests
        contractTests
        beforeTests
        citingTests
        tracingTests
        refusalTests
        certificateTests
        compositionTests
        inputTests
    ]