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
//   7. **A bucket of a coarser grain** is cited by a reference naming the
//      periods it summed, one at a time (`ViewRegistry.bucketCitation`) or
//      every point of a series from two view reads
//      (`ViewRegistry.bucketCitations`), with the same references. A range
//      that cuts a bucket is refused by both, and by the gate, in the words
//      the chart read refuses it in.
//   8. **One pass of the gate reads each series once**: the store is read as
//      often for a table of many references as for two, and every verdict,
//      gate ask and audit row is the one each reference gets alone.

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
type ViewWorld = {
    World: Rf.World
    Views: RegisteredView list
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Secrets: ISecretStore
    /// The facts' events, the disclosure gate's audit rows among them.
    Events: IEventStore
}

/// The world over the metric registry `registry` and the views `views`.
let private viewWorldOver (registry: IMetricRegistry) (views: RegisteredView list) : ViewWorld =
    let storage = InMemoryBlobStorage()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        Rf.day1.AddDays(10.0).AddSeconds(float ticks.Value)

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let writer =
        DefaultFactTableWriter.createWithClock store storage events Rf.tables (Some registry) clock

    let inner = FactDisclosureGate(store, events)
    let gate = Rf.OverlayGate inner
    let scopeId = "team-" + Guid.NewGuid().ToString "N"

    let w: Rf.World = {
        Deps = {
            Tables = Rf.tables
            Writer = Some writer
            Store = store
            Gate = gate
            Registry = Some registry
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
        Events = events
    }

let viewWorld () : ViewWorld =
    viewWorldOver Rf.registry (registered ())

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

let gateOf (vw: ViewWorld) (kinds: ICitableReferenceKind list) : INarrativeGroundingGate =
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
let factIdOf (vw: ViewWorld) (site: string) (day: int) : string =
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
let minted (vw: ViewWorld) (view: string) (column: string) (site: string) (day: int) =
    let series = pageSeries vw view column
    let point = pointAt series site day

    match ViewRegistry.citationOf series (source view) point with
    | Ok reference -> reference, point
    | Error reason -> failtestf "the point must be citable: %s" reason

/// A view reference written by hand.
let handWritten =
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

let enabledApp () = {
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
let servicesOf (vw: ViewWorld) (app: ServerApp) : IServiceCollection =
    let services = ServiceCollection() :> IServiceCollection
    let deps = vw.World.Deps

    services
        .AddSingleton<IFactStore>(deps.Store)
        .AddSingleton<IHeldFactDisclosureGate>(deps.Gate)
        .AddSingleton<IFactTableRegistry>(deps.Tables)
        .AddSingleton<IMetricRegistry>(Option.get deps.Registry)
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

// ─── A view's figure reads as its Facts read ────────────────────────
//
// Revenue and margin are money here (GBP, `C0`), as a deployment declares
// them. A view's drawn column renders by the one routine a Fact of its metric
// renders by (`FactRendering.renderFor`), on every path that shows it: the
// series a page reads, the table a render tool projects and the re-check a
// citation is held to. A column the view computes renders in the unit and
// format a registered metric of its name declares, and as it always did when
// none is registered. A narrative issued while a view figure read `¤` still
// grounds, is still served and its certificate still verifies: a figure is
// compared by its value.

let private moneyMetric (id: string) (format: string) : MetricDefinition = {
    KernelFixtures.metric id id "GBP" "currency" format with
        Direction = HigherIsBetter
}

/// The money registry: revenue and margin, and `ticket`, a column a view
/// computes, declared by its author as pence-precise money.
let private moneyRegistry: IMetricRegistry =
    MetricRegistry.build [
        for id, format in [ "revenue", "C0"; "margin", "C0"; "ticket", "C2" ] do
            {
                MetricRegistration.Module = "trade"
                Definition = moneyMetric id format
            }
    ] [
        {
            SubjectRegistration.Module = "trade"
            Definition = Option.get (Rf.registry.TryGetSubject "sites")
        }
    ]

let private sixPlaces: Rounding = {
    Scale = Slot.Lit 6
    Mode = RoundingMode.HalfEven
}

/// Revenue per site and day, a quarter of it (`ticket`, declared) and a
/// third of it (`share`, declared nowhere).
let private ticketing: FactViewDefinition = {
    Dm.view "trade_ticket" Rf.trade.Id [
        Filter(Binary(Gt, Col "revenue", Param "min"))
        Project(seriesKeys @ [ "revenue", "revenue" ])
        Derive("ticket", Quotient(Col "revenue", Lit(Int 4), sixPlaces))
        Derive("share", Quotient(Col "revenue", Lit(Int 3), sixPlaces))
    ] with
        Columns =
            columnsOf [
                "subject"
                "subject_path"
                "period_from"
                "period_to"
                "revenue"
                "ticket"
                "share"
            ]
}

let private moneyWorld () : ViewWorld =
    viewWorldOver moneyRegistry (Dm.viewsOf (Dm.composition Dm.model Dm.described [ trading; netting; ticketing ]))

let private moneyGate (vw: ViewWorld) (kinds: ICitableReferenceKind list) : INarrativeGroundingGate =
    FactNarrativeGroundingGate.create vw.World.Deps.Store vw.Disclosure (Some moneyRegistry) kinds vw.Issuer

/// How a Fact of the money metric `id` renders `value`: the one routine.
let private asFact (id: string) (value: decimal) : string =
    FactRendering.renderFor (moneyRegistry.TryGetMetric id) (KernelFixtures.scalar value)

/// The second site's revenue on the second day, as the old view path
/// rendered it: `C0` under the invariant culture.
let private oldText = "¤987,654"

/// The `view:` kind over `inner`, every point it holds carrying `rendering`:
/// the kind as it answered before the view path rendered money.
let private renderingAs (rendering: string) (inner: IViewCitationKind) : IViewCitationKind =
    let recheck args = async {
        match! inner.Recheck args with
        | ViewCitationHolds record -> return ViewCitationHolds { record with Rendering = rendering }
        | other -> return other
    }

    { new IViewCitationKind with
        member _.Recheck(scope, principal, surface, referenceId) =
            recheck (scope, principal, surface, referenceId)
      interface ICitableReferenceKind with
          member _.Kind = ViewCitation.ReferenceKind
          member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }
    }

let private viewFigureTests =
    testList "a view's figure reads as its Facts read" [

        test "a GBP column reads the same through a view as through its Facts, and never ¤" {
            let vw = moneyWorld ()
            let viewed = pageSeries vw "trade_revenue" "revenue"

            let table =
                match
                    FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" {
                        pageQuery "trade_revenue" "revenue" with
                            View = None
                    }
                    |> Async.RunSynchronously
                with
                | Ok series -> series
                | Error e -> failtestf "the table's series: %s" e

            Expect.hasLength viewed.Points 6 "every point"

            for point in viewed.Points do
                let fact =
                    table.Points
                    |> List.find (fun p -> p.SubjectPath = point.SubjectPath && p.PeriodFrom = point.PeriodFrom)

                Expect.equal point.Rendering fact.Rendering "the view's figure reads as the Fact reads"
                Expect.equal point.Rendering (point.Value |> Option.map (asFact "revenue")) "by the one routine"
                Expect.isFalse ((Option.get point.Rendering).Contains "¤") "never the generic symbol"

            Expect.equal (pointAt viewed "s2" 1).Rendering (Some "£987,654") "in pounds"
        }

        test "a citation's re-check renders the point as the page does" {
            let vw = moneyWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1

            match
                (ViewRegistry.citations vw.Views vw.World.Deps)
                    .Recheck(
                        vw.World.Scope,
                        "reader",
                        FactNarrativePublication,
                        snd (NarrativeGrounding.referenceKind reference)
                    )
                |> Async.RunSynchronously
            with
            | ViewCitationHolds record ->
                Expect.equal (Some record.Rendering) point.Rendering "the page's own text"
                Expect.equal record.Value Rf.DistinctiveValue "its value"
            | other -> failtestf "the point must hold, got %A" other
        }

        test "a projected table renders the view's figure in pounds" {
            let vw = moneyWorld ()

            let request =
                blockRequest ToolUp.Facts.Presentation.PresentationKind.Table "trade_revenue" "revenue" [] 2 3

            let answer =
                ToolUp.Facts.Presentation.RenderTools.answerWith
                    ToolUp.Facts.Presentation.RenderTool.Table
                    vw.World.Deps
                    vw.World.Scope
                    "reader"
                    (ToolUp.Facts.Presentation.PresentationRequest.toJson request)
                |> Async.RunSynchronously

            let shown = sprintf "%s %A" answer.Text answer.Parts
            // The table draws the last day: the first site took 1,200.25.
            Expect.stringContains shown "£1,200" "the figure, in pounds"
            Expect.isFalse (shown.Contains "¤") "never the generic symbol"
        }

        test "the view tool's answer carries the cells, never a rendering" {
            let vw = moneyWorld ()
            let view = vw.Views |> List.find (fun v -> v.Definition.Id = "trade_revenue")

            let slice =
                match
                    FactBrowseHandler.querySlice vw.World.Deps vw.World.Scope "reader" {
                        TableId = Rf.trade.Id
                        PeriodFrom = Rf.day1
                        PeriodTo = Rf.day1.AddDays 3.0
                        SubjectPrefix = []
                        Metrics = []
                    }
                    |> Async.RunSynchronously
                with
                | Ok slice -> slice
                | Error e -> failtestf "the slice: %s" e

            let request: PipelineToolRequest = {
                TableId = Rf.trade.Id
                PeriodFrom = Rf.day1
                PeriodTo = Rf.day1.AddDays 3.0
                PathPrefix = []
                Metrics = []
                Pipeline = view.Definition.Pipeline
            }

            match ViewRegistry.evaluate view (Map.ofList [ "min", Int 0 ]) request slice [] (vw.World.Deps.Clock()) with
            | Error e -> failtestf "the view must evaluate: %A" e
            | Ok result ->
                let answer = sprintf "%s %A" (ViewRegistry.summary result) result.Result.Table

                for symbol in [ "¤"; "£"; "987,654" ] do
                    Expect.isFalse (answer.Contains symbol) (sprintf "no rendering: %s" symbol)
        }

        test "a computed column renders in its registered unit and format, and an undeclared one as before" {
            let vw = moneyWorld ()
            let ticket = pointAt (pageSeries vw "trade_ticket" "ticket") "s1" 0
            let share = pointAt (pageSeries vw "trade_ticket" "share") "s1" 0

            Expect.equal ticket.Value (Some(1000.25m / 4m)) "a quarter"
            Expect.equal ticket.Rendering (Some "£250.06") "declared: pounds and pence"
            Expect.equal ticket.Rendering (ticket.Value |> Option.map (asFact "ticket")) "by the one routine"

            Expect.equal
                share.Rendering
                (share.Value |> Option.map (FactBrowseSlice.renderDerived ""))
                "undeclared: as it always read"

            Expect.isFalse ((Option.get share.Rendering).Contains "£") "no currency guessed from its operands"
        }

        test "with no registry to read, a currency format shows the number and never ¤" {
            let vw = moneyWorld ()

            match
                ViewRegistry.series
                    vw.Views
                    (FactBrowseHandler.querySlice vw.World.Deps vw.World.Scope "reader")
                    (vw.World.Deps.Clock())
                    (pageQuery "trade_revenue" "revenue")
                    (source "trade_revenue")
                |> Async.RunSynchronously
            with
            | Error e -> failtestf "the series: %s" e
            | Ok series -> Expect.equal (pointAt series "s2" 1).Rendering (Some "987,654") "the number, no symbol"
        }

        testAsync
            "a narrative issued with the old rendering still grounds, is still served, and its certificate verifies" {
            let vw = moneyWorld ()
            let reference, point = minted vw "trade_revenue" "revenue" "s2" 1
            Expect.equal point.Rendering (Some "£987,654") "the page now reads pounds"

            let kind = ViewRegistry.citations vw.Views vw.World.Deps
            let document = stating oldText (Some reference)

            // Issued before: the kind answered the old text, which the
            // certificate sealed.
            let before = moneyGate vw [ renderingAs oldText kind ]

            let citations =
                match check vw before document with
                | Grounded citations -> citations
                | other -> failtestf "it was issued grounded, got %A" other

            let! issued =
                (before :?> IInstructedNarrativeGroundingGate)
                    .CertifyWith(
                        vw.World.Scope,
                        "reader",
                        FactNarrativePublication,
                        "narrative-old-view",
                        document,
                        GroundingCheckOptions.none,
                        citations
                    )

            let sealedCert =
                match issued with
                | Ok issued ->
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)
                | Error reason -> failtestf "the certificate must issue: %s" reason

            let sealedResult =
                sealedCert.Body.Admissions
                |> Option.defaultValue []
                |> List.collect (fun a ->
                    CertificateAdmission.attribute CertificateAdmission.ResultAttribute a
                    |> Option.defaultValue [])

            Expect.equal sealedResult [ oldText ] "the old text, sealed"

            // Now: the kind renders pounds.
            let now = moneyGate vw [ kind ]

            match check vw now document with
            | Grounded _ -> ()
            | other -> failtestf "the old text must still ground, by its value: %A" other

            let! served =
                Doors.throughBothDoors (Some(now :?> ICitationDisclosureGate)) vw.World.Scope "reader" oldText reference

            Expect.isOk served.Committed "still committed"
            Expect.isTrue served.Retrieved "still served"

            let verifier = DefaultArtefactVerifier.create vw.Secrets

            match! GroundingCertificate.verify verifier sealedCert with
            | Ok() -> ()
            | Error e -> failtestf "the old certificate must still verify: %s" (VerificationError.describe e)
        }
    ]

// ─── A bucket of a coarser grain ────────────────────────────────────
//
// A week of a daily table, read through a view at `isoWeek`, is cited by the
// reference `ViewRegistry.bucketCitation` mints: it reads the days the week
// summed at the table's own grain, under the reader's gate, and names them.
// The gate reads the same days again and the week again, and admits the
// figure only when both match. A metric that does not add up, and a week
// holding a withheld day, are never minted; a week missing a day is, naming
// the days it holds.

module private Weekly =

    let private additive (id: string) : MetricDefinition = {
        KernelFixtures.metric id id "count" "count" "" with
            Direction = HigherIsBetter
            RollUp = Some(Additive(DecimalText.ofDecimal 0.01m))
    }

    let registry: IMetricRegistry =
        MetricRegistry.build [
            for definition in
                [
                    additive "revenue"
                    additive "orders"
                    additive "visits"
                    {
                        additive "stock" with
                            RollUp = Some NonAdditive
                    }
                ] do
                {
                    MetricRegistration.Module = "shop"
                    Definition = definition
                }
        ] [
            {
                SubjectRegistration.Module = "shop"
                Definition = {
                    Id = "sites"
                    Name = "Sites"
                    Levels = [ "region"; "site" ]
                    Calendar = None
                }
            }
        ]

    /// Daily revenue, orders and a stock level per site.
    let daily: FactTableDefinition = {
        Id = "daily-orders"
        SchemaVersion = 1
        Hierarchy = "sites"
        Level = "site"
        Columns =
            [ "revenue"; "orders"; "stock" ]
            |> List.map (fun m -> FactTableDefinition.column m FactTableValueShape.Scalar)
        PeriodGrain = FactTablePeriodGrain.Day
        ProducingOperation = "shop-load"
        RefreshCadence = TimeSpan.FromDays 1.0
        HistoryMode = FactTableHistoryMode.Replace
        Disclosure = FactTableDisclosure.Surfaceable
        Requirement = FactTableRequirement.Optional
    }

    /// A partner's figures: the browse and a narrative may show them, and each
    /// one shown is audited as an access to the partner's data.
    let private partner: DisclosurePolicy = {
        PolicyRef = "partner-visits"
        Mode = Plain
        PermitSurfaces = [ FactBrowse; FactNarrativePublication ]
        ContributorScope = Some "partner-co"
    }

    /// Daily visits per site, a partner's, which the joined view reads beside
    /// the orders.
    let visits: FactTableDefinition = {
        daily with
            Id = "daily-visits"
            Columns = [ FactTableDefinition.column "visits" FactTableValueShape.Scalar ]
            ProducingOperation = "visit-load"
            Disclosure = FactTableDisclosure.Restricted partner.PolicyRef
    }

    /// What a figure computed from it inherits, unless the table's load, which
    /// `loading` declares a declassifier, computed it.
    let private rawOrders: DisclosurePolicy = {
        PolicyRef = "raw-orders"
        Mode = TaintPropagating
        PermitSurfaces = []
        ContributorScope = None
    }

    let private loading: DeclassificationRoutine = {
        OperationId = daily.ProducingOperation
        Rationale = "a day's total names no order"
        AcceptingScopes = []
        Versions = []
    }

    /// Monday 5 October 2026, the first day of ISO week 41.
    let monday = DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc)

    /// The weeks written, from `monday`.
    [<Literal>]
    let Weeks = 2

    /// The day s2 wrote nothing: the Thursday of the first week.
    [<Literal>]
    let MissingDay = 3

    let ordersOn (i: int) (site: string) : decimal =
        decimal (1 + (i % 7) * (if site = "s1" then 1 else 3))

    let revenueOn (i: int) (site: string) : decimal = ordersOn i site * decimal (10 + i % 7)

    let dayOf (i: int) = monday.AddDays(float i)

    /// `sites` over `weeks` weeks, a day at a time, with s2's missing day,
    /// and no number for the revenue of each site and day in `unloaded`.
    let private rowsOver (sites: string list) (weeks: int) (unloaded: (string * int) list) : FactTableRow list = [
        for i in 0 .. 7 * weeks - 1 do
            for site in sites do
                if not (site = "s2" && i = MissingDay) then
                    {
                        Subject = [ "north"; site ]
                        Period = KernelFixtures.period (dayOf i) (dayOf (i + 1)) None
                        Values =
                            Map.ofList [
                                "revenue",
                                (if List.contains (site, i) unloaded then
                                     Absent "not loaded"
                                 else
                                     KernelFixtures.scalar (revenueOn i site))
                                "orders", KernelFixtures.scalar (ordersOn i site)
                                "stock", KernelFixtures.scalar (decimal (500 - i))
                            ]
                    }
    ]

    /// Every site's visits on every day.
    let private visitsOver (sites: string list) (weeks: int) : FactTableRow list = [
        for i in 0 .. 7 * weeks - 1 do
            for site in sites do
                {
                    Subject = [ "north"; site ]
                    Period = KernelFixtures.period (dayOf i) (dayOf (i + 1)) None
                    Values = Map.ofList [ "visits", KernelFixtures.scalar (decimal (20 + i)) ]
                }
    ]

    let private viewOf (id: string) (columns: string list) (pipeline: Transform list) : FactViewDefinition = {
        Id = id
        Version = "1.0.0"
        Description = "A figure per site and period."
        Table = daily.Id
        Parameters = []
        Columns =
            ViewRegistry.seriesColumns @ columns
            |> List.map (fun name -> {
                Name = name
                Description = sprintf "The view's %s." name
            })
        Pipeline = DataFrameCodec.encodePipeline pipeline
    }

    let private project (columns: string list) =
        Project((ViewRegistry.seriesColumns @ columns) |> List.map (fun c -> c, c))

    /// Revenue per order, the quotient of the two summed measures, beside
    /// revenue itself.
    let unitValue =
        viewOf "unit_value" [ "revenue"; "orders"; "unit_value" ] [
            project [ "revenue"; "orders" ]
            Derive("unit_value", Quotient(Col "revenue", Col "orders", sixPlaces))
        ]

    /// The stock level, as a view: it does not add up over days.
    let stockLevel = viewOf "stock_level" [ "stock" ] [ project [ "stock" ] ]

    /// Revenue beside each row's place in its period by revenue. A window
    /// reads other rows, so a result row is no one point's image and every
    /// row of the read stands behind it.
    let placed =
        viewOf "placed" [ "revenue"; "place" ] [
            project [ "revenue" ]
            Window {
                PartitionBy = [ FactBrowseSlice.FromColumn ]
                OrderBy = [ "revenue", Desc ]
                Fn = RowNumber
                Of = "revenue"
                As = "place"
            }
        ]

    /// Revenue per visit, over the orders joined to the visits.
    let conversion =
        viewOf "conversion" [ "revenue"; "visits"; "per_visit" ] [
            Join(Ref visits.Id, Dm.keys, JoinKind.Left)
            project [ "revenue"; "visits" ]
            Derive("per_visit", Quotient(Col "revenue", Col "visits", sixPlaces))
        ]

    let private composition: FactTableComposition = {
        Tables =
            [ daily; visits ]
            |> List.map (fun table -> {
                FactTableRegistration.Module = "shop"
                Definition = table
            })
        Metrics =
            registry.Metrics
            |> List.map (fun d -> {
                MetricRegistration.Module = "shop"
                Definition = d
            })
        Subjects = []
        Bindings = []
        Descriptions =
            [ daily, "What a site sold each day."; visits, "Who visited a site each day." ]
            |> List.map (fun (table, description) -> {
                Module = "shop"
                Description = {
                    TableId = table.Id
                    Description = description
                    Columns =
                        FactTableDefinition.metrics table
                        |> List.map (fun m -> m, sprintf "The %s of a site on a day." m)
                }
            })
        DatasetModels = [
            {
                Module = "shop"
                Model = {
                    Tables = [ daily.Id; visits.Id ]
                    Relations = [
                        {
                            Name = "orders-visits"
                            Left = daily.Id
                            Right = visits.Id
                            On = Dm.keys
                        }
                    ]
                    Measures = []
                }
            }
        ]
        Views =
            [ unitValue; stockLevel; placed; conversion ]
            |> List.map (fun v -> {
                FactViewRegistration.Module = "shop"
                View = v
            })
    }

    let views () : RegisteredView list = Dm.viewsOf composition

    let private tables: IFactTableRegistry =
        FactTableRegistry.build composition.Tables [ BindAllFactTables DefaultFactTableWriter.Destination ]

    let private ok label (r: Async<Result<'T, 'E>>) : 'T =
        match Async.RunSynchronously r with
        | Ok v -> v
        | Error e -> failtestf "%s: %A" label e

    /// The world of `sites` over `weeks` weeks, with no number for the revenue
    /// of each site and day in `unloaded`: both tables written, the views
    /// registered, a gate that withholds what a test tells it to, and the
    /// narrative gate's issuer.
    let worldStored
        (surface: FactSurfaceOptions)
        (sites: string list)
        (weeks: int)
        (unloaded: (string * int) list)
        : ViewWorld =
        let storage = InMemoryBlobStorage()
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let ticks = ref 0

        let clock () =
            ticks.Value <- ticks.Value + 1
            monday.AddDays(30.0).AddSeconds(float ticks.Value)

        let store =
            BlobFactStore.createWithSurface storage events (Some registry) clock surface

        let writer =
            DefaultFactTableWriter.createWithClock store storage events tables (Some registry) clock

        // One read at a time, so the audit rows are written in the order the
        // facts were judged.
        let inner =
            FactDisclosureGate(store, events, taint = DisclosureTaintConfig.ofLists [ partner; rawOrders ] [ loading ])
                .WithFanOut
                { MaxConcurrentReads = 1 }
            :?> FactDisclosureGate

        let gate = Rf.OverlayGate inner
        let scopeId = "team-" + Guid.NewGuid().ToString "N"
        let views = views ()

        let w: Rf.World = {
            Deps = {
                Tables = tables
                Writer = Some writer
                Store = store
                Gate = gate
                Registry = Some registry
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

        for table, rows in [ daily, rowsOver sites weeks unloaded; visits, visitsOver sites weeks ] do
            let opened = ok "open" (writer.OpenRun(w.Scope, table.Id))
            ok "write" (writer.WriteRows(w.Scope, opened.RunId, rows)) |> ignore
            ok "commit" (writer.Commit(w.Scope, opened.RunId)) |> ignore

        let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

        let graph =
            ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

        let secrets = Fakes.TestSecretStore() :> ISecretStore

        let signer =
            DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-bucket" Ed25519

        {
            World = w
            Views = views
            Disclosure = inner
            Issuer = GroundingCertificate.createIssuer graph store inner events (Some signer)
            Secrets = secrets
            Events = events
        }

    /// `worldStored` at the store's own policy, under which a world this small
    /// is read as facts.
    let worldOver = worldStored FactSurfaceOptions.defaults

    /// The world of two sites over `Weeks` weeks.
    let world () : ViewWorld = worldOver [ "s1"; "s2" ] Weeks []

    /// `view`'s column `metric` over the weeks written, at `grain`.
    let query (view: string) (metric: string) (grain: string option) : FactSeriesQuery = {
        TableId = daily.Id
        Metric = metric
        SubjectPrefix = []
        SubjectLevel = None
        PeriodFrom = monday
        PeriodTo = monday.AddDays(7.0 * float Weeks)
        MaxPoints = FactBrowseApi.MaxSeriesPoints
        View = Some { ViewId = view; Arguments = Map.empty }
        Grain = grain
    }

    let weeks = Some FactPeriodGrain.IsoWeek

    let series (vw: ViewWorld) (q: FactSeriesQuery) : FactSeries =
        match
            FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" q
            |> Async.RunSynchronously
        with
        | Ok s -> s
        | Error e -> failtestf "the series was refused: %s" e

    /// The point of `s` at `site` starting `from`.
    let pointOf (s: FactSeries) (site: string) (from: DateTime) : FactSeriesPoint =
        s.Points
        |> List.find (fun p -> List.last p.SubjectPath = site && p.PeriodFrom = from)

    /// What the mint answers for the bucket of `q` starting `from` at `subject`.
    let mintAt (vw: ViewWorld) (q: FactSeriesQuery) (subject: string list) (from: DateTime) : Result<string, string> =
        ViewRegistry.bucketCitation
            vw.Views
            vw.World.Deps
            vw.World.Scope
            "reader"
            FactNarrativePublication
            q
            subject
            from
        |> Async.RunSynchronously

    /// What the mint answers for `site`'s week `week` (0-based) of `q`.
    let mint (vw: ViewWorld) (q: FactSeriesQuery) (site: string) (week: int) : Result<string, string> =
        mintAt vw q [ "north"; site ] (dayOf (7 * week))

    let minted (vw: ViewWorld) (q: FactSeriesQuery) (site: string) (week: int) : string =
        match mint vw q site week with
        | Ok reference -> reference
        | Error reason -> failtestf "the bucket must be citable: %s" reason

    /// What the column mint answers for `q`.
    let column (vw: ViewWorld) (q: FactSeriesQuery) : Result<ViewRegistry.BucketCitations, string> =
        ViewRegistry.bucketCitations vw.Views vw.World.Deps vw.World.Scope "reader" FactNarrativePublication q
        |> Async.RunSynchronously

    let cited (vw: ViewWorld) (q: FactSeriesQuery) : ViewRegistry.BucketCitations =
        match column vw q with
        | Ok cited -> cited
        | Error reason -> failtestf "the column must be citable: %s" reason

    /// Each point of `cited` with its reference or refusal, held to what the
    /// one-bucket mint answers for its subject and bucket.
    let agreesWithEach (vw: ViewWorld) (q: FactSeriesQuery) (cited: ViewRegistry.BucketCitations) =
        for point in cited.Points do
            Expect.equal
                point.Reference
                (mintAt vw q point.Point.SubjectPath point.Point.PeriodFrom)
                (sprintf "%s from %O" point.Point.Subject point.Point.PeriodFrom)

    /// `answer`, and how many times it asked the disclosure gate: once for
    /// each table a view read reads, which is one but for `conversion`.
    let counted (vw: ViewWorld) (answer: unit -> 'T) : 'T * int =
        let before = vw.World.Gate.Surfaces.Length
        let answered = answer ()
        answered, vw.World.Gate.Surfaces.Length - before

    /// `vw` with a disclosure gate that also withholds, under `staff-only`,
    /// each fact `hides` says of the principal asking, the facts asked about
    /// together and the fact.
    let hiding (hides: string -> string list -> string -> bool) (vw: ViewWorld) : ViewWorld =
        let overlay principal (asked: string list) verdicts =
            verdicts
            |> Map.map (fun id verdict ->
                if hides principal asked id then
                    FactNotDisclosable "staff-only"
                else
                    verdict)

        let rows = vw.World.Gate :> IHeldFactRowDisclosureGate

        let gate =
            { new IHeldFactDisclosureGate with
                member _.CheckHeld(scope, principal, surface, ids, held) = async {
                    let! verdicts = vw.World.Deps.Gate.CheckHeld(scope, principal, surface, ids, held)
                    return overlay principal ids verdicts
                }
              interface IHeldFactRowDisclosureGate with
                  member _.CheckHeldRows(scope, principal, surface, ids, held) = async {
                      let! verdicts = rows.CheckHeldRows(scope, principal, surface, ids, held)
                      return overlay principal ids verdicts
                  }
            }

        {
            vw with
                World = {
                    vw.World with
                        Deps = { vw.World.Deps with Gate = gate }
                }
        }

    /// `hiding` the fact `hidden` from every read that does not also hold the
    /// fact `last`: with `last` on a range's last day, the read of the whole
    /// range shows `hidden` and the read of the days of a bucket before it does
    /// not, as when a disclosure is withdrawn between the two.
    let withdrawing (hidden: string) (last: string) (vw: ViewWorld) : ViewWorld =
        hiding (fun _ asked id -> id = hidden && not (List.contains last asked)) vw

    /// The view-input read through `deps` in `vw`'s scope, its reads of days
    /// held to `ceiling`. The weeks are not: they stand for the buckets of a
    /// store that sums them itself, which hold less than their days do.
    let daysWithin (ceiling: int) (vw: ViewWorld) (deps: FactBrowseHandler.FactBrowseDeps) : FactViewInputs =
        let within ceiling =
            FactBrowseHandler.viewInputsWithin ceiling deps vw.World.Scope "reader"

        let days, weeks = within ceiling, within FactBrowseHandler.MaxViewInputCells

        let by (read: FactViewTableRead) =
            if read.Grain = FactPeriodGrain.Native then days else weeks

        {
            days with
                Read = fun read -> (by read).Read read
                ReadTogether = fun read leading -> (by read).ReadTogether read leading
        }

    /// The fact each access row the gate has written names, in order.
    let accesses (vw: ViewWorld) : string list =
        vw.Events.ReadBySource(vw.World.Scope.ScopeId, FactEvents.SourceModule)
        |> Async.RunSynchronously
        |> List.filter (fun row -> row.EventType = DisclosureEvents.AccessedType)
        |> List.map (fun row -> JsonDocument.Parse(row.Payload).RootElement.GetProperty("FactId").GetString())

    /// `q` over the weeks from day `from` to day `until`.
    let over (from: int) (until: int) (q: FactSeriesQuery) : FactSeriesQuery = {
        q with
            PeriodFrom = dayOf from
            PeriodTo = dayOf until
    }

    /// The id of `site`'s `metric` fact on day `i`, read at the table's grain.
    let factOf (vw: ViewWorld) (metric: string) (site: string) (i: int) : string =
        let table = {
            (query "unit_value" metric None |> over i (i + 1)) with
                View = None
        }

        (pointOf (series vw table) site (dayOf i)).FactId

    let gateWith (vw: ViewWorld) (kind: IViewCitationKind) : INarrativeGroundingGate =
        FactNarrativeGroundingGate.create vw.World.Deps.Store vw.Disclosure (Some registry) [ kind ] vw.Issuer

    let gate (vw: ViewWorld) : INarrativeGroundingGate =
        gateWith vw (ViewRegistry.citations vw.Views vw.World.Deps)

    /// Write `site`'s `metric` fact of day `i` again as `change` makes it.
    let restate (vw: ViewWorld) (metric: string) (site: string) (i: int) (change: FactDraft -> FactDraft) =
        let store = vw.World.Deps.Store

        let head =
            ok "the fact" (store.Get(vw.World.Scope, factOf vw metric site i)) |> Option.get

        let draft: FactDraft = {
            Subject = head.Subject
            Metric = head.Metric
            Value = head.Value
            Period = head.Period
            Method = head.Method
            Evidence = head.Evidence
            Confidence = head.Confidence
            Disclosure = head.Disclosure
        }

        ok "the restatement" (store.Assert(vw.World.Scope, change draft)) |> ignore

    /// Write `site`'s `metric` fact of day `i` again as computed from a fact
    /// held under `rawOrders`, so the load that computed it declassifies it.
    let deriveFromRaw (vw: ViewWorld) (metric: string) (site: string) (i: int) =
        let source = "sha256:" + String('a', 64)

        let raw: FactDraft = {
            Subject = {
                Hierarchy = "sites"
                Path = [ "north" ]
            }
            Metric = MetricRef "raw"
            Value = Series(HostKey source, None)
            Period = KernelFixtures.period monday (monday.AddDays 1.0) None
            Method = Computed("order-import", "v1", "")
            Evidence = {
                ResultRef = None
                InputHashes = []
                TriggerRef = None
            }
            Confidence = None
            Disclosure = Restricted rawOrders.PolicyRef
        }

        ok "the raw orders" (vw.World.Deps.Store.Assert(vw.World.Scope, raw)) |> ignore

        restate vw metric site i (fun draft -> {
            draft with
                Evidence = {
                    draft.Evidence with
                        InputHashes = [ source ]
                }
        })

    let recheck (vw: ViewWorld) (reference: string) : ViewCitationCheck =
        (ViewRegistry.citations vw.Views vw.World.Deps)
            .Recheck(
                vw.World.Scope,
                "reader",
                FactNarrativePublication,
                snd (NarrativeGrounding.referenceKind reference)
            )
        |> Async.RunSynchronously

    /// The reference's member periods segment with the period starting on
    /// day `i` taken out.
    let withoutDay (i: int) (reference: string) : string =
        let day =
            ViewCitation.instant (dayOf i) + ".." + ViewCitation.instant (dayOf (i + 1))

        let segments = reference.Split '/'

        segments
        |> Array.map (fun s ->
            if s.Contains ".." then
                s.Split ',' |> Array.filter (fun m -> m <> day) |> String.concat ","
            else
                s)
        |> String.concat "/"

let private bucketTests =
    testList "a bucket of a coarser grain" [

        test "a week of an additive metric is minted, and the gate admits it" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s1" 0
            let point = Weekly.pointOf (Weekly.series vw q) "s1" Weekly.monday
            let expected = [ 0..6 ] |> List.sumBy (fun i -> Weekly.revenueOn i "s1")

            Expect.equal point.Value (Some expected) "the week sums its days"

            Expect.stringContains
                reference
                ("/@isoWeek/"
                 + ViewCitation.instant Weekly.monday
                 + ".."
                 + ViewCitation.instant (Weekly.dayOf 1))
                "the grain, then the days it summed"

            match check vw (Weekly.gate vw) (stating (Option.get point.Rendering) (Some reference)) with
            | Grounded citations ->
                Expect.contains (citations |> List.map _.ReferenceKind) ViewCitation.ReferenceKind "a view figure"
            | other -> failtestf "the week must be admitted, got %A" other
        }

        test "read again, the week's inputs are its days' facts, and never a bucket's empty id" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s1" 0

            match Weekly.recheck vw reference with
            | ViewCitationHolds record ->
                Expect.isFalse (List.contains "" record.Inputs) "no empty fact id"

                Expect.equal
                    (Set.ofList record.Inputs)
                    (Set.ofList [ for i in 0..6 -> Weekly.factOf vw "revenue" "s1" i ])
                    "the seven days' revenue facts"

                Expect.equal record.PeriodFrom Weekly.monday "the week's start"
                Expect.equal record.PeriodTo (Weekly.dayOf 7) "the week's end"
            | other -> failtestf "the week must hold, got %A" other
        }

        test "the same reference with one day taken out is refused, naming the day" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s1" 0
            let short = Weekly.withoutDay 2 reference
            Expect.notEqual short reference "a day was taken out"

            match Weekly.recheck vw short with
            | ViewCitationRefused(ViewCitationRefusal.ReadRefused(_, reason)) ->
                Expect.stringContains reason (ViewCitation.instant (Weekly.dayOf 2)) "the day it did not name"
            | other -> failtestf "a short reference must be refused, got %A" other

            let point = Weekly.pointOf (Weekly.series vw q) "s1" Weekly.monday

            match check vw (Weekly.gate vw) (stating (Option.get point.Rendering) (Some short)) with
            | Grounded _ -> failtest "a reference naming fewer days than the week summed was admitted"
            | Ungrounded _ -> ()
        }

        test "the same reference with the figure altered is refused" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s1" 0
            let point = Weekly.pointOf (Weekly.series vw q) "s1" Weekly.monday
            let altered = string (Option.get point.Value + 1m)

            match reasonsOf (check vw (Weekly.gate vw) (stating altered (Some reference))) with
            | [ MisstatedValue(cited, stated, current) ] ->
                Expect.equal cited reference "the reference"
                Expect.equal stated altered "the altered figure"
                Expect.equal current (Option.get point.Rendering) "the week's own figure"
            | other -> failtestf "a misstated value, got %A" other
        }

        test "a ratio's week is the quotient of its summed parts, and is admitted" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "unit_value" Weekly.weeks
            let reference = Weekly.minted vw q "s2" 1
            let days = [ 7..13 ]
            let revenue = days |> List.sumBy (fun i -> Weekly.revenueOn i "s2")
            let orders = days |> List.sumBy (fun i -> Weekly.ordersOn i "s2")
            let quotient = Math.Round(revenue / orders, 6, MidpointRounding.ToEven)

            let meanOfRatios =
                days
                |> List.averageBy (fun i -> Weekly.revenueOn i "s2" / Weekly.ordersOn i "s2")

            Expect.notEqual (Math.Round(meanOfRatios, 6)) quotient "the mean of the days' ratios differs"

            match Weekly.recheck vw reference with
            | ViewCitationHolds record ->
                Expect.equal record.Value quotient "the summed revenue over the summed orders"

                match check vw (Weekly.gate vw) (stating record.Rendering (Some reference)) with
                | Grounded _ -> ()
                | other -> failtestf "the ratio's week must be admitted, got %A" other
            | other -> failtestf "the ratio's week must hold, got %A" other
        }

        test "a metric that does not add up is refused by the mint, in the words of the read" {
            let vw = Weekly.world ()

            match Weekly.mint vw (Weekly.query "stock_level" "stock" Weekly.weeks) "s1" 0 with
            | Ok reference -> failtestf "a stock level's week was minted as %s" reference
            | Error reason -> Expect.stringContains reason "does not say it adds up" "refused by name"
        }

        test "a week holding a withheld day is refused by the mint, and withheld at the gate" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s1" 1
            vw.World.Gate.Deny [ Weekly.factOf vw "revenue" "s1" 9 ]

            match Weekly.mint vw q "s1" 1 with
            | Ok reference -> failtestf "a week holding a withheld day was minted as %s" reference
            | Error reason -> Expect.stringContains reason "withheld" "refused as withheld"

            match Weekly.recheck vw reference with
            | ViewCitationWithheld _ -> ()
            | other -> failtestf "the week must be withheld, got %A" other
        }

        test "a week missing a day is minted naming the days it holds" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let reference = Weekly.minted vw q "s2" 0
            let missing = ViewCitation.instant (Weekly.dayOf Weekly.MissingDay) + ".."

            Expect.isFalse (reference.Contains missing) "the absent day is not named"

            Expect.stringContains
                reference
                (ViewCitation.instant (Weekly.dayOf (Weekly.MissingDay + 1)) + "..")
                "the next day is"

            match Weekly.recheck vw reference with
            | ViewCitationHolds record ->
                Expect.equal record.InputCount 6 "six days' revenue"

                Expect.equal
                    record.Value
                    ([ 0..6 ]
                     |> List.filter (fun i -> i <> Weekly.MissingDay)
                     |> List.sumBy (fun i -> Weekly.revenueOn i "s2"))
                    "the six days summed"
            | other -> failtestf "the week must hold, got %A" other
        }

        test "a point at the table's own grain is not the mint's, and a bucket is not citationOf's" {
            let vw = Weekly.world ()

            match Weekly.mint vw (Weekly.query "unit_value" "revenue" None) "s1" 0 with
            | Ok reference -> failtestf "a day was minted as a bucket: %s" reference
            | Error reason -> Expect.stringContains reason "citationOf" "names the pure mint"

            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            let s = Weekly.series vw q

            match ViewRegistry.citationOf s q.View.Value (Weekly.pointOf s "s1" Weekly.monday) with
            | Ok reference -> failtestf "a bucket was cited purely as %s" reference
            | Error reason -> Expect.stringContains reason "bucketCitation" "names the reading mint"
        }

        test "a reference at the table's own grain is unchanged" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" None
            let s = Weekly.series vw q

            match ViewRegistry.citationOf s q.View.Value (Weekly.pointOf s "s1" Weekly.monday) with
            | Ok reference ->
                Expect.equal
                    reference
                    "view:unit_value@1.0.0/revenue//2026-10-05/2026-10-19/north%3Es1/2026-10-05/2026-10-06"
                    "byte for byte as before"

                match Weekly.recheck vw reference with
                | ViewCitationHolds record -> Expect.equal record.InputCount 1 "the day's one fact"
                | other -> failtestf "the day must hold, got %A" other
            | Error reason -> failtestf "the day must be citable: %s" reason
        }
    ]

// ─── Every bucket of a column ───────────────────────────────────────
//
// `ViewRegistry.bucketCitations` cites every point of a coarser-grain series
// from one read of the series and one of its periods, where
// `ViewRegistry.bucketCitation` makes both for each bucket. Each reference and
// each refusal is that call's own, so it is the oracle here.

let private columnTests =
    testList "every bucket of a column, from one pair of reads" [

        test "every subject and week is cited as the one-bucket mint cites it, and the gate admits each" {
            let vw = Weekly.worldOver [ "s1"; "s2"; "s3" ] 3 []

            for metric in [ "revenue"; "unit_value" ] do
                let q = Weekly.query "unit_value" metric Weekly.weeks |> Weekly.over 0 21
                let cited = Weekly.cited vw q

                Expect.hasLength cited.Points 9 "three sites over three weeks"
                Expect.equal (cited.Points |> List.map _.Point) cited.Series.Points "each point of the series, in order"
                Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "a reference for every point"
                Weekly.agreesWithEach vw q cited

                Expect.equal
                    (cited.Series.Points
                     |> List.map (fun p -> p.Subject, p.PeriodFrom, p.Value, p.Rendering))
                    ((Weekly.series vw q).Points
                     |> List.map (fun p -> p.Subject, p.PeriodFrom, p.Value, p.Rendering))
                    "the series the page draws"

                for point in cited.Points do
                    let reference = point.Reference |> Result.toOption

                    match check vw (Weekly.gate vw) (stating (Option.get point.Point.Rendering) reference) with
                    | Grounded _ -> ()
                    | other -> failtestf "%s must be admitted, got %A" (Option.get reference) other
        }

        test "a column costs two reads, whatever its subjects and weeks" {
            let sites n = [ for i in 1..n -> sprintf "s%d" i ]

            for n, weeks in [ 3, 3; 6, 3; 3, 6 ] do
                let vw = Weekly.worldOver (sites n) weeks []

                let q =
                    Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 (7 * weeks)

                let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)

                Expect.hasLength cited.Points (n * weeks) "every point"
                Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "each cited"
                Expect.equal reads 2 (sprintf "two reads for %d sites over %d weeks" n weeks)

                let (), each = Weekly.counted vw (fun () -> Weekly.agreesWithEach vw q cited)
                Expect.equal each (2 * n * weeks) "the one-bucket mint makes two for each"
        }

        test "a withheld bucket and one with no number are refused in their places, and the good one is cited" {
            // The reader may see the first week's Monday when the series is read
            // and no longer when its week's days are: a day withheld from the
            // series withholds every point of it.
            let vw =
                let vw = Weekly.worldOver [ "s1"; "s2" ] 3 [ "s1", 16 ]
                Weekly.withdrawing (Weekly.factOf vw "revenue" "s1" 0) (Weekly.factOf vw "revenue" "s1" 20) vw

            let q = {
                (Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 21) with
                    SubjectPrefix = [ "north"; "s1" ]
            }

            let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)

            match cited.Points |> List.map _.Reference with
            | [ Error withheld; Ok _; Error numberless ] ->
                Expect.stringContains withheld "withheld under 'staff-only'" "the withheld day's policy"
                Expect.stringContains numberless "holds no number" "the week with a day not loaded"
            | other -> failtestf "two reasons and one reference, got %A" other

            Expect.equal reads 2 "from two reads"
            Weekly.agreesWithEach vw q cited
        }

        test "a withheld period the series reads withholds every point, as the one-bucket mint answers" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks
            vw.World.Gate.Deny [ Weekly.factOf vw "revenue" "s1" 9 ]
            let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)

            Expect.hasLength cited.Points 4 "every point drawn"
            Expect.isTrue (cited.Points |> List.forall _.Reference.IsError) "and none cited"
            Expect.equal reads 1 "with none left to cite, the periods are not read"
            Weekly.agreesWithEach vw q cited
        }

        test "a range that starts and ends inside a week is refused once, for the column, and nothing is read" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 3 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 2 17
            let answer, reads = Weekly.counted vw (fun () -> Weekly.column vw q)

            match answer with
            | Ok cited -> failtestf "a range cutting two weeks was cited at %d points" cited.Points.Length
            | Error reason ->
                Expect.stringContains reason "ask for 2026-10-05T00:00:00.0000000Z..2026-10-26" "the whole weeks"

                for week in 0..2 do
                    Expect.equal (Weekly.mint vw q "s1" week) (Error reason) "as the one-bucket mint refuses each week"

            Expect.equal reads 0 "before a read"
        }

        test "a view that combines rows names every period of the week, as the one-bucket mint does" {
            let vw = Weekly.world ()
            let q = Weekly.query "placed" "place" Weekly.weeks
            let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)
            Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "each cited"
            Expect.equal reads 2 "from two reads"
            Weekly.agreesWithEach vw q cited

            let missing = ViewCitation.instant (Weekly.dayOf Weekly.MissingDay) + ".."

            let s2 =
                cited.Points
                |> List.find (fun p -> List.last p.Point.SubjectPath = "s2" && p.Point.PeriodFrom = Weekly.monday)

            Expect.isTrue
                (s2.Reference |> Result.exists _.Contains(missing))
                "the day s2 wrote nothing, which another site's row holds"

            for point in cited.Points do
                match point.Reference with
                | Error reason -> failtestf "refused: %s" reason
                | Ok reference ->
                    match Weekly.recheck vw reference with
                    | ViewCitationHolds record -> Expect.isFalse record.PointLocal "every fact the read holds"
                    | other -> failtestf "%s must hold, got %A" reference other
        }

        test "the gate audits the facts of two reads, over a view that joins a partner's table" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 3 []
            let q = Weekly.query "conversion" "per_visit" Weekly.weeks |> Weekly.over 0 21
            let cited, asks = Weekly.counted vw (fun () -> Weekly.cited vw q)
            Expect.hasLength cited.Points 6 "every point"
            Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "each cited"
            Expect.equal asks 4 "two reads of two tables"

            // Two sites over 21 days are 42 visits, each shown by each read.
            let shown = Weekly.accesses vw
            Expect.hasLength shown 84 "an access row for each visit each read shows"

            Expect.equal
                (shown |> List.countBy id |> List.map snd |> List.distinct)
                [ 2 ]
                "each visit twice, whatever the number of points"

            // The one-bucket mint reads the 42 again for each of the six points,
            // and the seven of the bucket's days for both sites.
            Weekly.agreesWithEach vw q cited
            Expect.hasLength (Weekly.accesses vw) (84 + 6 * (42 + 14)) "and its two reads for each point"
        }

        test "a calendar month is cited as a week is" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 9 []

            let q = {
                Weekly.query "unit_value" "revenue" (Some FactPeriodGrain.CalendarMonth) with
                    PeriodFrom = DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)
                    PeriodTo = DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
            }

            let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)
            Expect.hasLength cited.Points 4 "October and November of two sites"
            Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "each cited"
            Expect.equal reads 2 "from two reads"
            Weekly.agreesWithEach vw q cited
        }

        test "what refuses the whole read is answered once, in the one-bucket mint's words" {
            let vw = Weekly.world ()
            let revenue = Weekly.query "unit_value" "revenue" Weekly.weeks

            let refusals = [
                "a metric that does not add up",
                Weekly.query "stock_level" "stock" Weekly.weeks,
                "does not say it adds up"
                "the table's own grain", Weekly.query "unit_value" "revenue" None, "ViewRegistry.citationOf"
                "a grain with no buckets",
                {
                    revenue with
                        Grain = Some "fortnight"
                },
                "sums no buckets"
                "no view", { revenue with View = None }, "not a view"
                "an undeclared view", Weekly.query "nowhere" "revenue" Weekly.weeks, "no view 'nowhere' is declared"
                "a series over its cap", { revenue with MaxPoints = 3 }, "over the cap of 3"
            ]

            for name, q, words in refusals do
                match Weekly.column vw q, Weekly.mint vw q "s1" 0 with
                | Error column, Error each ->
                    Expect.equal column each (name + ": the same words")
                    Expect.stringContains column words name
                | column, each -> failtestf "%s must be refused, got %A and %A" name column each
        }

        test "a second read over the ceiling is refused once, and never made a bucket at a time" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 3 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 21

            let deps = {
                vw.World.Deps with
                    Gate = FactBrowseHandler.atSurface FactNarrativePublication vw.World.Deps.Gate
            }

            // The three weeks hold 41 days.
            let within ceiling =
                ViewRegistry.bucketCitationsWith vw.Views (Weekly.daysWithin ceiling vw deps) (vw.World.Deps.Clock()) q
                |> Async.RunSynchronously

            match Weekly.counted vw (fun () -> within 40) with
            | Ok _, _ -> failtest "the second read holds more than the ceiling"
            | Error reason, reads ->
                Expect.stringContains reason "would hold 41 cells" "what it would hold"
                Expect.stringContains reason "ceiling of 40" "the ceiling"
                Expect.equal reads 1 "only the series reached the gate"

            // Two reads stamp a point at two instants, so the references are compared.
            let references =
                Result.map (fun (cited: ViewRegistry.BucketCitations) -> cited.Points |> List.map _.Reference)

            Expect.equal (references (within 41)) (references (Weekly.column vw q)) "inside it, the column"
        }

        test "a column whose periods together pass the result cap is cited, each week being inside it" {
            // 5,320 days of five drawn columns are 26,600 cells, over the cap one
            // walk's result is held to; a week of them is 1,400.
            let sites = [ for i in 1..40 -> sprintf "s%02d" i ]
            let vw = Weekly.worldOver sites 19 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 133

            match
                FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" { q with Grain = None }
                |> Async.RunSynchronously
            with
            | Ok _ -> failtest "the days alone must pass the cap for this test to say anything"
            | Error reason -> Expect.stringContains reason (string FactBrowseApi.MaxSliceCells) "over the result cap"

            let cited, reads = Weekly.counted vw (fun () -> Weekly.cited vw q)
            Expect.hasLength cited.Points 760 "every point"
            Expect.isTrue (cited.Points |> List.forall _.Reference.IsOk) "each cited"
            Expect.equal reads 2 "from two reads"
        }

        test "a composed app cites a column with no view list of the caller's" {
            let vw = Weekly.world ()
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks

            use provider =
                (servicesOf vw (ViewRegistry.withCitations vw.Views (enabledApp ()))).BuildServiceProvider()

            let mint = provider.GetRequiredService<ViewRegistry.IViewBucketCitations>()

            match
                mint.Cite(vw.World.Scope, "reader", FactNarrativePublication, q)
                |> Async.RunSynchronously
            with
            | Error reason -> failtestf "the composed mint refused: %s" reason
            | Ok cited ->
                Expect.hasLength cited.Points 4 "every point"
                Weekly.agreesWithEach vw q cited
        }
    ]

// ─── One pass of the gate reads each series once ────────────────────
//
// The oracle is the re-check of each reference alone, through a view kind
// that offers no more than `IViewCitationKind`: what it answers, what it asks
// the disclosure gate and what that writes are what one pass must.

module private OnePass =

    /// `inner`, recording each read of a table's heads it is asked.
    type ReadStore(inner: IFactStore) =
        let mutable reads = 0
        let read () = reads <- reads + 1

        member _.Reads = reads

        interface IFactStore with
            member _.Assert(scope, draft) = inner.Assert(scope, draft)
            member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
            member _.Get(scope, id) = inner.Get(scope, id)

            member _.Query(scope, query) =
                read ()
                inner.Query(scope, query)

            member _.QueryWithCompetition(scope, query) =
                read ()
                inner.QueryWithCompetition(scope, query)

            member _.QuerySupersessionChain(scope, id) = inner.QuerySupersessionChain(scope, id)

            member _.QueryPopulation(scope, query) =
                read ()
                inner.QueryPopulation(scope, query)

        interface IFactSliceRowRead with
            member _.QuerySeriesRows(scope, query) =
                read ()
                (inner :?> IFactSeriesRowRead).QuerySeriesRows(scope, query)

            member _.QuerySliceRows(scope, query, metrics) =
                read ()
                (inner :?> IFactSliceRowRead).QuerySliceRows(scope, query, metrics)

    /// `inner` offering the re-read of one reference and nothing else.
    let alone (inner: IViewCitationKind) : IViewCitationKind =
        { new IViewCitationKind with
            member _.Recheck(scope, principal, surface, referenceId) =
                inner.Recheck(scope, principal, surface, referenceId)
          interface ICitableReferenceKind with
              member _.Kind = inner.Kind
              member _.Resolve(scopeId, principal, id) = inner.Resolve(scopeId, principal, id)
        }

    /// What a pass did beside its answer: the reads of the store, the asks of
    /// the disclosure gate, and each audit row the asks wrote, in order.
    type Did = {
        Reads: int
        Asks: int
        Rows: (string * string) list
    }

    /// The store that answers a table's heads as facts in a world this small,
    /// and the one that answers them as rows.
    let stores = [ FactSurfaceOptions.defaults; FactSurfaceOptions.always ]

    let private rows (vw: ViewWorld) =
        vw.Events.ReadBySource(vw.World.Scope.ScopeId, FactEvents.SourceModule)
        |> Async.RunSynchronously

    /// `pass` over `vw`'s view kind reading through a counted store, and what
    /// it did.
    let watched (vw: ViewWorld) (pass: IViewCitationKind -> Async<'T>) : 'T * Did =
        let store = ReadStore vw.World.Deps.Store
        let kind = ViewRegistry.citations vw.Views { vw.World.Deps with Store = store }
        let seen = rows vw |> List.map _.Id |> Set.ofList
        let asked = vw.World.Gate.Surfaces.Length
        let answer = pass kind |> Async.RunSynchronously

        answer,
        {
            Reads = store.Reads
            Asks = vw.World.Gate.Surfaces.Length - asked
            Rows =
                rows vw
                |> List.filter (fun e -> not (seen.Contains e.Id))
                |> List.map (fun e -> e.EventType, e.Payload)
        }

    /// `pass` over the kind as composed and over it asked a reference at a
    /// time, held to one answer, one count of asks and one list of audit rows,
    /// row for row. The answer, and what each did: together, then alone.
    let agreed (vw: ViewWorld) (label: string) (pass: IViewCitationKind -> Async<'T>) : 'T * Did * Did =
        let expected, each = watched vw (alone >> pass)
        let answer, together = watched vw pass
        Expect.equal answer expected (label + ": the answer each reference gets alone")
        Expect.equal together.Asks each.Asks (label + ": the gate is asked as often")
        Expect.equal together.Rows each.Rows (label + ": the same audit rows, in order")
        answer, together, each

    let idOf (reference: string) =
        snd (NarrativeGrounding.referenceKind reference)

    /// Each reference re-read for `principal`: in one pass where `kind` offers
    /// one, and otherwise alone.
    let rechecked (vw: ViewWorld) (principal: string) (references: string list) (kind: IViewCitationKind) = async {
        let ids = references |> List.map idOf

        let recheck =
            match box kind with
            | :? IViewCitationPassKind as kind -> kind.Pass(vw.World.Scope, principal, FactNarrativePublication, ids)
            | _ -> fun id -> kind.Recheck(vw.World.Scope, principal, FactNarrativePublication, id)

        let! checks = ids |> List.map recheck |> Async.Sequential
        return List.ofArray checks
    }

    /// Every citable point of `q`'s series: its rendering and its reference.
    let cited (vw: ViewWorld) (q: FactSeriesQuery) : (string * string) list =
        let points =
            match q.Grain with
            | Some _ -> (Weekly.cited vw q).Points |> List.map (fun p -> p.Point, p.Reference)
            | None ->
                let series = Weekly.series vw q

                series.Points
                |> List.map (fun p -> p, ViewRegistry.citationOf series q.View.Value p)

        points
        |> List.choose (fun (point, reference) ->
            match point.Rendering, reference with
            | Some rendering, Ok reference -> Some(rendering, reference)
            | _ -> None)

    /// A narrative stating each figure with its reference.
    let citing (figures: (string * string) list) : NarrativeDocument =
        docOf [
            for rendering, reference in figures do
                InlineSpan.Metric("revenue", rendering, Some reference)
                InlineSpan.Text ", "
        ]

    let sites n = [ for i in 1..n -> sprintf "s%d" i ]

    let holds (label: string) (check: ViewCitationCheck) =
        match check with
        | ViewCitationHolds record -> record
        | other -> failtestf "%s must hold, got %A" label other

let private onePassTests =
    testList "one pass of the gate reads each series once" [

        test "the reads of a pass do not grow with the subjects and weeks a narrative cites" {
            for surface in OnePass.stores do
                for grain, referencesOf, tableReads in
                    [
                        // A bucket's series, and its days.
                        Weekly.weeks, (fun n weeks -> n * weeks), 2
                        // A day is a reference; s2 wrote nothing on one.
                        None, (fun n weeks -> 7 * n * weeks - 1), 1
                    ] do
                    for n, weeks in [ 2, 2; 4, 4 ] do
                        let label = sprintf "%A over %d by %d" grain n weeks
                        let vw = Weekly.worldStored surface (OnePass.sites n) weeks []

                        let figures =
                            Weekly.query "unit_value" "revenue" grain
                            |> Weekly.over 0 (7 * weeks)
                            |> OnePass.cited vw

                        let references = referencesOf n weeks
                        Expect.hasLength figures references (label + ": a reference for every point")

                        let _, one = OnePass.watched vw (OnePass.rechecked vw "reader" [ snd figures.Head ])

                        let verdict, together, each =
                            OnePass.agreed vw label (fun kind ->
                                (Weekly.gateWith vw kind)
                                    .Check(vw.World.Scope, "reader", FactNarrativePublication, OnePass.citing figures))

                        match verdict with
                        | Grounded _ -> ()
                        | other -> failtestf "%s: every figure must be admitted, got %A" label other

                        Expect.equal
                            together.Asks
                            (tableReads * references)
                            (label + ": each reference asks for itself")

                        Expect.equal together.Reads one.Reads (label + ": what one reference reads")
                        Expect.equal each.Reads (references * one.Reads) (label + ": where each alone reads for itself")

                        // The store answering rows reads a table in one call.
                        if surface = FactSurfaceOptions.always then
                            Expect.equal together.Reads tableReads (label + ": a call for each table read")
        }

        test "a stored narrative's citations are disclosed from one read of each series" {
            let vw = Weekly.worldOver (OnePass.sites 3) 3 []
            let weeks = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 21

            let citations =
                OnePass.cited vw weeks
                |> List.choose (snd >> NarrativeFacts.CitationRef.tryParse)

            let verdicts, together, each =
                OnePass.agreed vw "disclosed" (fun kind ->
                    (Weekly.gateWith vw kind :?> ICitationDisclosureGate)
                        .Disclose(vw.World.Scope, "reader", FactNarrativePublication, citations))

            Expect.hasLength (Map.toList verdicts) 9 "every citation"
            Expect.isTrue (verdicts |> Map.forall (fun _ v -> v = CitationVerdict.Disclosable)) "each served"
            Expect.equal (each.Reads, together.Reads * 9) (each.Reads, each.Reads) "nine references, one's reads"
        }

        test "showable, withheld, moved and refused references get the answers and audit rows each gets alone" {
            for surface in OnePass.stores do
                let vw = Weekly.worldStored surface [ "s1"; "s2" ] 3 []

                // A day the reader may not see withholds every point of a series that
                // reads it, so the sites are cited apart as well as together.
                let read prefix from view metric grain =
                    {
                        (Weekly.query view metric grain |> Weekly.over from 21) with
                            SubjectPrefix = prefix
                    }
                    |> OnePass.cited vw

                let figures = read [] 0
                let weekly = figures "unit_value" "unit_value" Weekly.weeks

                let good =
                    weekly
                    @ read [ "north"; "s2" ] 0 "unit_value" "unit_value" Weekly.weeks
                    @ read [ "north"; "s2" ] 0 "unit_value" "revenue" None
                    @ read [ "north"; "s2" ] 0 "conversion" "per_visit" Weekly.weeks
                    @ read [ "north"; "s2" ] 0 "placed" "place" None
                    // It opens on the second week, so the Monday withheld below is
                    // not read, as it is for the same site's weeks above.
                    @ read [ "north"; "s1" ] 7 "unit_value" "revenue" Weekly.weeks
                    @ figures "unit_value" "revenue" None
                    // A window reads other rows, so every row of the read stands
                    // behind a point.
                    @ figures "placed" "revenue" Weekly.weeks
                    @ figures "placed" "place" None
                    // Joined to a contributing party's table, whose facts are audited.
                    @ figures "conversion" "per_visit" Weekly.weeks
                    @ figures "conversion" "per_visit" None

                let mangled =
                    weekly
                    |> List.collect (fun (rendering, reference) -> [
                        rendering, reference.Replace("unit_value@1.0.0", "unit_value@0.9.0")
                        rendering, Weekly.withoutDay 8 reference
                        rendering, reference.Replace("unit_value@", "nowhere@")
                        rendering, reference.Replace("unit_value@1.0.0/unit_value", "stock_level@1.0.0/stock")
                        rendering, reference.Replace("/@isoWeek/", "/@fortnight/")
                        rendering, reference + "/min=i%3A0"
                    ])

                let figures = good @ mangled

                // One fact the platform's gate denies, and one its load declassifies.
                // A classification is no part of a fact's address, so the evidence
                // moves with it.
                Weekly.restate vw "revenue" "s1" 0 (fun draft -> {
                    draft with
                        Disclosure = Internal
                        Evidence = {
                            draft.Evidence with
                                InputHashes = [ "sha256:" + String('b', 64) ]
                        }
                })

                Weekly.deriveFromRaw vw "orders" "s2" 9

                let checks, together, each =
                    OnePass.agreed vw "re-read" (OnePass.rechecked vw "reader" (List.map snd figures))

                let count kind =
                    checks |> List.filter kind |> List.length

                for name, kind in
                    [
                        "holds",
                        (function
                        | ViewCitationHolds _ -> true
                        | _ -> false)
                        "withheld", _.IsViewCitationWithheld
                        "moved", _.IsViewCitationMoved
                        "refused", _.IsViewCitationRefused
                    ] do
                    Expect.isGreaterThan (count kind) 1 (name + ": more than one reference")

                let written = together.Rows |> List.map fst |> List.distinct |> List.sort

                Expect.equal
                    written
                    (List.sort [
                        DisclosureEvents.DeniedType
                        DisclosureEvents.DeclassifiedType
                        DisclosureEvents.AccessedType
                    ])
                    "a row of each kind"

                Expect.isLessThan (10 * together.Reads) each.Reads "and an order of magnitude fewer reads"

                OnePass.agreed vw "checked" (fun kind ->
                    (Weekly.gateWith vw kind)
                        .Check(vw.World.Scope, "reader", FactNarrativePublication, OnePass.citing figures))
                |> ignore
        }

        test "a moved view's references are asked again under its version from the pass's reads" {
            let vw = Weekly.worldOver (OnePass.sites 3) 3 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 21

            let citations =
                OnePass.cited vw q
                |> List.map (fun (_, reference) -> reference.Replace("unit_value@1.0.0", "unit_value@0.9.0"))
                |> List.choose NarrativeFacts.CitationRef.tryParse

            let inspection, together, each =
                OnePass.agreed vw "inspected" (fun kind ->
                    (Weekly.gateWith vw kind :?> NarrativeSupersession.IBitemporalCitationInspector)
                        .Inspect(vw.World.Scope, "reader", FactNarrativePublication, None, citations))

            Expect.hasLength (Map.toList inspection.Snapshot.MovedViews) 9 "every view moved"
            Expect.hasLength (Map.toList inspection.Snapshot.DerivedInputs) 9 "each with the facts behind it now"
            Expect.equal each.Reads (9 * together.Reads) "nine references, one's reads"
        }

        test "two readers share nothing: a period one may not see is withheld from that reader alone" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 2 []

            // The series of every site opens on the second week, and the hidden
            // day is the first week's Monday.
            let references =
                [
                    Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 7 14
                    for grain in [ Weekly.weeks; None ] do
                        {
                            Weekly.query "unit_value" "revenue" grain with
                                SubjectPrefix = [ "north"; "s1" ]
                        }
                ]
                |> List.collect (OnePass.cited vw)
                |> List.map snd

            Expect.hasLength references 18 "a week of each site, and one site's two weeks and fourteen days"
            let hidden = Weekly.factOf vw "revenue" "s1" 0
            let vw = Weekly.hiding (fun principal _ id -> principal = "guest" && id = hidden) vw

            let readers = [ "staff"; "guest"; "staff" ]

            // One kind, asked for each reader in turn.
            let answers, together, _ =
                OnePass.agreed vw "each reader" (fun kind ->
                    readers
                    |> List.map (fun reader -> OnePass.rechecked vw reader references kind)
                    |> Async.Sequential)

            let withheld =
                answers
                |> Array.map (fun checks ->
                    List.zip references checks
                    |> List.filter (snd >> _.IsViewCitationWithheld)
                    |> List.length)

            Expect.equal
                withheld
                [| 0; 16; 0 |]
                "the guest's weeks and days of the site's series that read the hidden day"

            let apart =
                readers
                |> List.sumBy (fun reader -> (OnePass.watched vw (OnePass.rechecked vw reader references) |> snd).Reads)

            Expect.equal together.Reads apart "each pass reads for itself"
        }

        test "days that together pass the read ceiling are read a week at a time, and no answer changes" {
            let vw = Weekly.worldOver [ "s1"; "s2" ] 3 []

            // The three weeks hold 41 days, and one week 14 at most.
            let references =
                Weekly.query "unit_value" "revenue" Weekly.weeks
                |> Weekly.over 0 21
                |> OnePass.cited vw
                |> List.map (snd >> OnePass.idOf)

            Expect.hasLength references 6 "three weeks of two sites"

            let within inputsOf (passes: string list list) =
                let store = OnePass.ReadStore vw.World.Deps.Store

                let deps = {
                    vw.World.Deps with
                        Store = store
                        Gate = FactBrowseHandler.atSurface FactNarrativePublication vw.World.Deps.Gate
                }

                let inputs = inputsOf deps

                let answers =
                    passes
                    |> List.collect (fun ids ->
                        let recheck = ViewRegistry.recheckPass vw.Views inputs vw.World.Deps.Clock ids
                        ids |> List.map (recheck >> Async.RunSynchronously))

                answers, store.Reads

            let days ceiling = Weekly.daysWithin ceiling vw

            let all ceiling deps =
                FactBrowseHandler.viewInputsWithin ceiling deps vw.World.Scope "reader"

            let one = snd (within (days 1000) [ references[..0] ]) / 2

            for inputsOf, reads, holds, answer in
                [
                    days 41, 2, true, "the days of the three weeks fit the ceiling, and are one read"
                    days 40, 5, true, "they do not: the series, the read refused, and the three weeks"
                    all 40, 1, false, "nor does the series: each reference is refused as it is alone"
                ] do
                let together, read = within inputsOf [ references ]
                Expect.equal together (within inputsOf (references |> List.map List.singleton) |> fst) answer
                Expect.equal read (reads * one) answer

                for check in together do
                    match check with
                    | ViewCitationHolds _ when holds -> ()
                    | ViewCitationRefused(ViewCitationRefusal.ReadRefused(_, reason)) when not holds ->
                        Expect.stringContains reason "would hold 41 cells" "in its own read's words"
                    | other -> failtestf "%s: %A" answer other
        }

        test "a day withheld between a pass's two reads withholds its own week and no other" {
            let open' = Weekly.worldOver [ "s1"; "s2" ] 3 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 21
            let references = OnePass.cited open' q |> List.map snd

            let vw =
                open'
                |> Weekly.withdrawing (Weekly.factOf open' "revenue" "s1" 0) (Weekly.factOf open' "revenue" "s1" 20)

            let checks, _, _ =
                OnePass.agreed vw "re-read" (OnePass.rechecked vw "reader" references)

            Expect.equal
                (List.zip references checks
                 |> List.filter (snd >> _.IsViewCitationWithheld)
                 |> List.map fst)
                [ Weekly.minted open' q "s1" 0 ]
                "the week that sums the day"

            for reference, check in List.zip references checks do
                if not check.IsViewCitationWithheld then
                    OnePass.holds reference check |> ignore
        }

        test "days that together pass the result cap ground each week, which is inside it" {
            // 40 sites over 19 weeks are 26,600 cells at the table's own periods.
            let vw = Weekly.worldOver [ for i in 1..40 -> sprintf "s%02d" i ] 19 []
            let q = Weekly.query "unit_value" "revenue" Weekly.weeks |> Weekly.over 0 133

            let ends =
                Weekly.cited vw q
                |> _.Points
                |> List.filter (fun p ->
                    List.last p.Point.SubjectPath = "s01"
                    && List.contains p.Point.PeriodFrom [ Weekly.monday; Weekly.dayOf 126 ])
                |> List.choose (_.Reference >> Result.toOption)

            let checks, together, each =
                OnePass.agreed vw "the first week and the last" (OnePass.rechecked vw "reader" ends)

            for check in checks do
                Expect.hasLength (OnePass.holds "a week" check).Inputs 7 "its own seven days"

            Expect.equal each.Reads (2 * together.Reads) "two references, one's reads"
        }
    ]

// ─── A range that cuts a bucket ─────────────────────────────────────
//
// A bucket its range cuts would sum the periods in range alone, and its
// reference would name them all. The oracle is the chart read of the same
// request, which serves no part of a bucket.

let private cutRangeTests =
    let day month day =
        DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Utc)

    let over grain (from, until) = {
        Weekly.query "unit_value" "revenue" (Some grain) with
            PeriodFrom = from
            PeriodTo = until
    }

    /// Each range that cuts a bucket, the range of whole buckets round it, and
    /// where those start.
    let cuts =
        let weeks = Weekly.dayOf 0, Weekly.dayOf 14
        let months = day 10 1, day 12 1

        [
            "starting inside a week", FactPeriodGrain.IsoWeek, (Weekly.dayOf 2, snd weeks), weeks
            "ending inside a week", FactPeriodGrain.IsoWeek, (fst weeks, Weekly.dayOf 12), weeks
            "starting inside a month", FactPeriodGrain.CalendarMonth, (day 10 12, snd months), months
            "ending inside a month", FactPeriodGrain.CalendarMonth, (fst months, day 11 30), months
        ]
        |> List.map (fun (name, grain, cut, whole) ->
            let starts = [
                fst whole
                (if grain = FactPeriodGrain.IsoWeek then
                     Weekly.dayOf 7
                 else
                     day 11 1)
            ]

            name, over grain cut, over grain whole, starts)

    let world () = Weekly.worldOver [ "s1"; "s2" ] 9 []

    /// What the chart read of `q` refuses it with.
    let chartRefusal (vw: ViewWorld) (q: FactSeriesQuery) : string =
        match
            FactBrowseHandler.querySeries vw.World.Deps vw.World.Scope "reader" q
            |> Async.RunSynchronously
        with
        | Error reason -> reason
        | Ok _ -> failtest "the chart read serves no part of a bucket"

    let readOver (q: FactSeriesQuery) =
        sprintf "/revenue//%s/%s/" (ViewCitation.instant q.PeriodFrom) (ViewCitation.instant q.PeriodTo)

    /// The reference to the bucket of `whole` starting `from`, and the same
    /// written out by hand over `cut`.
    let written (vw: ViewWorld) (cut: FactSeriesQuery) (whole: FactSeriesQuery) (from: DateTime) : string * string =
        match Weekly.mintAt vw whole [ "north"; "s1" ] from with
        | Error reason -> failtestf "the whole bucket must be citable: %s" reason
        | Ok sound ->
            let byHand = sound.Replace(readOver whole, readOver cut)
            Expect.notEqual byHand sound "over the cut range"
            sound, byHand

    testList "a range that cuts a bucket cites none" [

        test "it is refused by both mints, before a read, in the chart's words" {
            let vw = world ()
            let store = OnePass.ReadStore vw.World.Deps.Store

            let vw = {
                vw with
                    World = {
                        vw.World with
                            Deps = { vw.World.Deps with Store = store }
                    }
            }

            for name, cut, whole, starts in cuts do
                let refused = chartRefusal vw cut
                Expect.stringContains refused "does not start and end on its bucket boundaries" name
                let before = store.Reads

                let (), asks =
                    Weekly.counted vw (fun () ->
                        Expect.equal
                            (Weekly.column vw cut |> Result.map _.Points.Length)
                            (Error refused)
                            (name + ": the column")

                        for from in starts do
                            Expect.equal
                                (Weekly.mintAt vw cut [ "north"; "s1" ] from)
                                (Error refused)
                                (sprintf "%s: the bucket from %O, cut or whole" name from))

                Expect.equal (store.Reads - before, asks) (0, 0) (name + ": nothing read, and the gate not asked")

                Expect.isTrue
                    ((Weekly.cited vw whole).Points |> List.forall _.Reference.IsOk)
                    (name + ": the range it names is cited")

                Expect.isGreaterThan store.Reads before (name + ": from reads the store counts")
        }

        test "a reference written out over it is refused by the gate, alone and beside a sound one" {
            let vw = world ()

            for name, cut, whole, starts in cuts do
                let refused =
                    ViewCitationRefused(ViewCitationRefusal.ReadRefused("unit_value", chartRefusal vw cut))

                for from in starts do
                    let sound, byHand = written vw cut whole from
                    let admitted = Weekly.recheck vw sound
                    let rendering = (OnePass.holds name admitted).Rendering

                    let recheck references =
                        OnePass.rechecked vw "reader" references

                    let alone, did = OnePass.watched vw (recheck [ byHand ])
                    Expect.equal alone [ refused ] (name + ": the chart's words")
                    Expect.equal did { Reads = 0; Asks = 0; Rows = [] } (name + ": before a read")

                    let _, one = OnePass.watched vw (recheck [ sound ])

                    for references, checks in
                        [
                            [ sound; byHand ], [ admitted; refused ]
                            [ byHand; sound ], [ refused; admitted ]
                        ] do
                        let answer, together, _ = OnePass.agreed vw name (recheck references)
                        Expect.equal answer checks (name + ": the sound reference as it is alone")
                        Expect.equal together.Reads one.Reads (name + ": and its reads")

                    Expect.equal
                        (OnePass.citing [ rendering, sound; rendering, byHand ]
                         |> check vw (Weekly.gate vw)
                         |> reasonsOf)
                        [ UnresolvedReference byHand ]
                        (name + ": the one offence of a narrative citing both")
        }

        test "what the gate refused before the range was asked about, it refuses as it did" {
            let vw = world ()
            let _, cut, whole, starts = cuts.Head
            let _, byHand = written vw cut whole starts[1]

            let reasonFor (change: string -> string) =
                let changed = change byHand
                Expect.notEqual changed byHand "changed"

                match Weekly.recheck vw changed with
                | ViewCitationRefused(ViewCitationRefusal.ReadRefused(_, reason)) -> reason
                | other -> failtestf "a refused read, got %A" other

            Expect.equal
                (Weekly.recheck vw (byHand.Replace("@1.0.0/", "@0.9.0/")))
                (ViewCitationMoved "1.0.0")
                "a moved view"

            match Weekly.recheck vw (byHand.Replace("unit_value@", "nowhere@")) with
            | ViewCitationRefused(ViewCitationRefusal.UndeclaredView("nowhere", _)) -> ()
            | other -> failtestf "an undeclared view, got %A" other

            Expect.stringContains
                (reasonFor _.Replace("/@isoWeek/", "/@fortnight/"))
                "sums no buckets"
                "a grain with no buckets"

            Expect.stringContains
                (reasonFor _.Replace("north%3Es1/2026-10-12/", "north%3Es1/2026-10-13/"))
                "does not start a bucket"
                "an instant that starts no bucket"
        }

        test "the mints refuse it as the chart does, before a view not declared or an instant that starts no bucket" {
            let vw = world ()
            let _, cut, _, starts = cuts.Head

            let nowhere = {
                cut with
                    View =
                        Some {
                            ViewId = "nowhere"
                            Arguments = Map.empty
                        }
            }

            for q, from in [ nowhere, starts.Head; cut, starts.Head.AddDays 1.0 ] do
                Expect.equal (Weekly.mintAt vw q [ "north"; "s1" ] from) (Error(chartRefusal vw q)) "the chart's words"

            Expect.stringContains
                (match Weekly.column vw { cut with Grain = Some "fortnight" } with
                 | Error reason -> reason
                 | Ok _ -> failtest "a grain with no buckets was cited")
                "sums no buckets"
                "a grain with no buckets, as over any range"
        }

        test "a point at the table's own periods is cited over any range" {
            let vw = world ()

            let figures =
                Weekly.query "unit_value" "revenue" None |> Weekly.over 2 17 |> OnePass.cited vw

            Expect.hasLength figures 29 "fifteen days of two sites, but the one that wrote nothing"

            match check vw (Weekly.gate vw) (OnePass.citing figures) with
            | Grounded _ -> ()
            | other -> failtestf "every day must be admitted, got %A" other
        }
    ]

let tests =
    testList "A grounded narrative cites a figure read through a declared view" [
        bucketTests
        columnTests
        onePassTests
        cutRangeTests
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
        viewFigureTests
    ]