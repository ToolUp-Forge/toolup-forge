// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Reporting.Tests.NarrativeEgressTests

open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.OpenXml
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Reporting
open ToolUp.Reporting.Docx
open ToolUp.Reporting.Tests.Fakes
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Jobs

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let private defaultWording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

module CitationGates = ToolUp.Platform.Tests.CitationGates

// ─── The Docx narrative egress path, through the handler ─────────────
//
// `NarrativeDocument → OOXML` is wired into `DocxReportRenderer`, and the
// API path once never reached it: the handler resolved every top-level
// `NarrativeValue` to a `TextValue` before any renderer ran, so a narrative exported as
// `.docx` through `IReportApi.Render` arrived as flattened markdown
// prose. The renderer half was complete and reachable only by a caller
// who bypassed the handler — which is to say, by a test.
//
// These cases are the ones that could not have been written in either
// package alone, which is why this pack exists: `ToolUp.Reporting.Server`
// (the handler) and `ToolUp.Reporting.Docx` (the renderer) do not
// reference each other, and neither should.
//
// What is asserted end-to-end, THROUGH the handler:
//
//   1. the structural path is reachable — native Word headings, tables
//      and list items come out, which flattened markdown text cannot
//      produce at any indentation;
//   2. the disclosure door still runs FIRST — the redacted value and
//      the appended "Withheld values" section are what the projection
//      sees, which is the invariant the handler establishes and the one
//      that would be worth breaking nothing to gain;
//   3. every other format is untouched (GP 11);
//   4. a renderer that does NOT declare structural expansion still
//      receives text, so keying the decision on the renderer rather
//      than on the format is not merely tidier — it is what keeps a
//      third-party `Docx` renderer working.

let private scopeId = "team-alpha"

/// The resolved scope of the shard `scopeId`, as the platform's scope
/// resolution mints it (container = shard id) — the pack stands in for the
/// middleware through the resolver's internal mint, as the platform pack does.
let private resolvedShard (scopeId: string) : ToolUp.Platform.ResolvedScope =
    ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.ofStorageScope {
        ScopeId = scopeId
        Container = scopeId
        Persist = true
    }

/// A narrative with structures a markdown flattening cannot reproduce
/// in a `.docx`: a real heading, a real table, real list items.
let private structuredNarrative: NarrativeDocument = {
    Title = "Quarterly Review"
    Subtitle = None
    Provenance = None
    Lang = None
    CanonicalUrl = None
    Sections = [
        {
            Id = "findings"
            Heading = "Findings"
            Subheading = None
            // Qualified throughout: `ToolUp.OpenXml` and
            // `ToolUp.Reporting` both put a `Paragraph` / `Table` /
            // `Text` in scope, and the last `open` would otherwise
            // silently win — the same class of defect the
            // `MarkdownRenderer` / `HtmlRenderer` note in
            // `ReportingCompose` records.
            Elements = [
                NarrativeElement.Paragraph [ InlineSpan.Text "Revenue held up." ]
                BulletList [ [ InlineSpan.Text "north was flat" ]; [ InlineSpan.Text "south grew" ] ]
                NarrativeElement.Table(
                    [ "Region", Left; "Value", Right ],
                    [ [ [ InlineSpan.Text "North" ]; [ InlineSpan.Text "42" ] ] ]
                )
                NarrativeElement.Paragraph [ Metric("Revenue", "1.2m", Some "fact-revenue") ]
            ]
        }
    ]
}

/// A one-paragraph .docx whose only content is a whole-paragraph
/// narrative token — the anchor the projection expands at.
let private anchorTemplate: ReportTemplate = {
    Id = "narrative-anchor"
    DisplayName = "Narrative anchor"
    Format = Docx
    Body = Emit.toBytes (DocModel.ofBlocks [ Block.Paragraph(ParagraphModel.create [ Run.plain "{{body}}" ]) ])
    Placeholders = [
        {
            Key = "body"
            DisplayName = "Body"
            Kind = PlaceholderKind.Text
            Required = true
        }
    ]
    Version = 1
}

/// A gate that denies exactly the named facts.
type private DenyingGate(denied: (string * string) list) =
    let denied = Map.ofList denied
    let mutable surfaces = []

    /// Every `(surface, factIds)` the gate was asked about — proof the
    /// door ran, and at which surface.
    member _.Consulted = List.rev surfaces

    interface IFactDisclosureGate with
        member _.Check(_: ToolUp.Platform.ResolvedScope, _: string, surface: FactEgressSurface, factIds: string list) = async {
            surfaces <- (surface, factIds) :: surfaces

            return
                factIds
                |> List.map (fun id ->
                    match denied.TryFind id with
                    | Some policyRef -> id, FactNotDisclosable policyRef
                    | None -> id, FactDisclosable)
                |> Map.ofList
        }

/// A renderer that records the values it was handed and emits nothing
/// interesting. The control for case 4: it claims `Docx` and declares
/// no structural expansion, exactly as a third-party renderer written
/// before structural expansion existed would.
type private RecordingFlatRenderer() =
    let mutable received: Map<string, PlaceholderValue> = Map.empty
    member _.Received = received

    interface IReportRenderer with
        member _.SupportedFormats = [ Docx ]
        member _.Name = "RecordingFlat"

        member _.Render(_, values) = async {
            received <- values
            return Ok(Encoding.UTF8.GetBytes "flat")
        }

let private importBlocks (bytes: byte[]) : Block list =
    (Import.fromBytes bytes).Model.Sections |> List.collect _.Blocks

let private allText (bytes: byte[]) =
    importBlocks bytes |> List.map Block.text |> String.concat "\n"

/// Build a report API over a registry containing exactly the supplied
/// renderer, with the anchor template seeded.
let private apiOver (renderer: IReportRenderer) (gate: ICitationDisclosureGate option) =
    let templates = InMemoryTemplateStore()
    templates.Seed(scopeId, anchorTemplate)

    let registry =
        ReportingCompose.buildDefaultRegistry ()
        |> ReportingCompose.withRenderer renderer

    let storeBlob: ReportApiHandler.StoreBlob =
        fun _ _ _ -> async { return Ok("unused", 1) }

    let audit: ReportApiHandler.AuditOnRender = fun _ -> async { return () }

    match gate with
    | Some gate ->
        ReportApiHandler.createWithDisclosureGate
            defaultWording
            gate
            "operator"
            templates
            registry
            storeBlob
            audit
            ReportApiConfig.defaults
            (resolvedShard scopeId)
    | None ->
        ReportApiHandler.create
            defaultWording
            "operator"
            templates
            registry
            storeBlob
            audit
            ReportApiConfig.defaults
            scopeId

let private renderThroughApi (api: IReportApi) (values: Map<string, PlaceholderValue>) =
    match api.Render(anchorTemplate.Id, values) |> Async.RunSynchronously with
    | Ok(RenderedInline(bytes, _)) -> bytes
    | Ok other -> failtestf "expected an inline render, got %A" other
    | Error e -> failtestf "render failed: %A" e

// ─── The email door ──────────────────────────────────────────────────
//
// A scheduled email's digest carries narrative text out of the deployment,
// so every figure in it is checked at the email surface, which is closed
// unless a policy names it. What is asserted is the bytes handed to the
// sink.

/// A gate deciding as a deployment's policy decides: `fact-revenue` is
/// restricted under `trading-figures`, which permits exactly `permits`;
/// every other fact is surfaceable. Records each surface it was asked at.
type private PolicyGate(permits: FactEgressSurface list) =
    let mutable consulted = []
    member _.Consulted = List.rev consulted

    interface IFactDisclosureGate with
        member _.Check(_: ToolUp.Platform.ResolvedScope, _: string, surface: FactEgressSurface, factIds: string list) = async {
            consulted <- surface :: consulted

            return
                factIds
                |> List.map (fun id ->
                    if id <> "fact-revenue" || List.contains surface permits then
                        id, FactDisclosable
                    else
                        id, FactNotDisclosable "trading-figures")
                |> Map.ofList
        }

let private digestTemplate: ReportTemplate = {
    Id = "digest-body"
    DisplayName = "Digest body"
    Format = Markdown
    Body = Encoding.UTF8.GetBytes "{{body}}"
    Placeholders = [
        {
            Key = "body"
            DisplayName = "Body"
            Kind = PlaceholderKind.Text
            Required = true
        }
    ]
    Version = 1
}

/// Run one scheduled delivery of `document`, with a digest of its findings,
/// under `disclosure` (the citation gate and its principal). The run's
/// result, the email handed to the sink, and the stored report's text.
let private digestRun (document: NarrativeDocument) (disclosure: (ICitationDisclosureGate * string) option) =
    let blobs = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()
    let subscriptions = ReportSubscriptionStore.create blobs
    let artefacts = DataObjectStore.DataObjectStore(blobs) :> IDataObjectStore
    let producers = ReportProducerRegistry()
    let templates = InMemoryTemplateStore()
    let sink = RecordingSink()
    templates.Seed(scopeId, digestTemplate)

    producers.Register(
        ReportProducer.create "egress.narrative" "Quarterly review" [] (fun _ _ -> async {
            ReportProducerRun.narrative document

            return
                Ok {
                    TemplateId = digestTemplate.Id
                    Values = Map [ "body", NarrativeValue document ]
                    FileNameStem = None
                }
        })
        |> ReportProducer.withSections [ "findings" ]
    )
    |> ignore

    let subscription =
        match
            ReportSubscriptionStore.validate
                producers
                None
                scopeId
                "egress"
                "operator"
                System.DateTimeOffset.UtcNow
                NeverRun
                {
                    DisplayName = "Quarterly review"
                    ProducerKey = "egress.narrative"
                    Parameters = Map.empty
                    Schedule = "0 6 * * 1"
                    RecipientUserIds = [ "alice" ]
                    Format = Markdown
                    Enabled = true
                    Digest =
                        Some {
                            Sections = [ "findings" ]
                            MaxCharacters = 4000
                            Further = []
                        }
                    TimeZone = None
                    Audience = None
                }
        with
        | Ok subscription -> subscription
        | Error e -> failtestf "the subscription was refused: %A" e

    subscriptions.Save(scopeId, subscription) |> Async.RunSynchronously |> ignore

    let handler =
        ReportSubscriptionJobHandler.create {
            Subscriptions = subscriptions
            Producers = producers
            Templates = templates
            Renderers = ReportingCompose.buildDefaultRegistry ()
            Artefacts = artefacts
            AddressBook = StubAddressBook [ "alice", scopeId ]
            Sink = sink
            Audit = AuditCollector().Callback
            Config = ReportApiConfig.defaults
            RetryPolicy = JobRetryPolicy.defaults
            Disclosure = disclosure
            PublicBaseUrl = None
            Audiences = None
            NoteWording = defaultWording
        }

    let result =
        handler.Execute(jobContext scopeId 1 (ReportSubscriptionJobHandler.encodePayload subscription.Id))
        |> Async.RunSynchronously

    let email =
        match sink.Emails with
        | [ _, email ] -> email
        | other -> failtestf "expected one email, got %A" other

    let stored =
        match
            artefacts.Get(scopeId, ReportSubscription.artefactObjectId subscription.Id)
            |> Async.RunSynchronously
        with
        | Ok(_, bytes) -> Encoding.UTF8.GetString bytes
        | Error e -> failtestf "no stored report: %A" e

    result, email, stored

/// `digestRun` of `structuredNarrative`, judged for "operator" by `gate`.
let private digestRunUnder (gate: ICitationDisclosureGate option) =
    digestRun structuredNarrative (gate |> Option.map (fun gate -> gate, "operator"))

/// The plain text and the HTML of an inline email, as handed to the sink.
let private bodiesOf (email: EmailEnvelope) =
    match email.Content with
    | InlineEmail(_, text, Some html) -> text, html
    | other -> failtestf "expected an inline email with an HTML body, got %A" other

// ─── Report rendering with no disclosure gate composed ───────────────
//
// A rendered report is a fact egress surface whether or not the deployment
// composes a gate. With none, nothing can clear a cited figure, so each is
// withheld under the marker the published page and the email digest name,
// through the same redaction the gated door applies. A narrative citing
// nothing, and a value that is not a narrative, render as before.

let private markdownAnchor: ReportTemplate = {
    anchorTemplate with
        Id = "markdown-anchor"
        Format = Markdown
        Body = Encoding.UTF8.GetBytes "{{body}}"
}

let private ungatedMarkdownApi () =
    let templates = InMemoryTemplateStore()
    templates.Seed(scopeId, markdownAnchor)

    ReportApiHandler.create
        defaultWording
        "operator"
        templates
        (ReportingCompose.buildDefaultRegistry ())
        (fun _ _ _ -> async { return Ok("unused", 1) })
        (fun _ -> async { return () })
        ReportApiConfig.defaults
        scopeId

let private renderMarkdown (api: IReportApi) (values: Map<string, PlaceholderValue>) =
    match api.Render(markdownAnchor.Id, values) |> Async.RunSynchronously with
    | Ok(RenderedInline(bytes, _)) -> Encoding.UTF8.GetString bytes
    | other -> failtestf "expected an inline markdown render, got %A" other

let private factFreeNarrative: NarrativeDocument = {
    structuredNarrative with
        Sections = [
            {
                Id = "findings"
                Heading = "Findings"
                Subheading = None
                Elements = [ NarrativeElement.Paragraph [ InlineSpan.Text "Revenue held up." ] ]
            }
        ]
}

// ─── Every citation kind, at the report API and the scheduled report ──
//
// Each door judges every citation a narrative carries by the citation gate,
// whatever its kind: a citation the gate refuses the reader is withheld under
// the gate's policy, one it admits is served, one of a kind no resolver is
// composed for and one the gate gives no verdict for are withheld.

/// A narrative whose findings state each `(value, reference)`, the value
/// cited by the reference.
let private citing (pairs: (string * string) list) : NarrativeDocument = {
    structuredNarrative with
        Sections = [
            {
                Id = "findings"
                Heading = "Findings"
                Subheading = None
                Elements = [
                    NarrativeElement.Paragraph(
                        InlineSpan.Text "The figures: "
                        :: (pairs
                            |> List.map (fun (value, reference) -> Metric("figure", value, Some reference)))
                    )
                ]
            }
        ]
}

/// The report API rendering markdown, judging through `gate` for `principal`.
let private gatedMarkdownApi (gate: ICitationDisclosureGate) (principal: string) =
    let templates = InMemoryTemplateStore()
    templates.Seed(scopeId, markdownAnchor)

    ReportApiHandler.createWithDisclosureGate
        defaultWording
        gate
        principal
        templates
        (ReportingCompose.buildDefaultRegistry ())
        (fun _ _ _ -> async { return Ok("unused", 1) })
        (fun _ -> async { return () })
        ReportApiConfig.defaults
        (resolvedShard scopeId)

/// What the report API rendered and the scheduled report stored and emailed
/// for a narrative citing `pairs`, judged for `principal` by `gate`.
let private throughEachDoor (gate: ICitationDisclosureGate) (principal: string) (pairs: (string * string) list) =
    let document = citing pairs

    let rendered =
        renderMarkdown (gatedMarkdownApi gate principal) (Map [ "body", NarrativeValue document ])

    let _, email, stored = digestRun document (Some(gate, principal))
    let text, html = bodiesOf email

    [
        "the report API's render", rendered
        "the scheduled report's file", stored
        "its email text", text
        "its email HTML", html
    ]

let private citationTests =
    testList "the report doors judge every citation kind" [
        for kind, citation in CitationGates.nonFactKinds do
            let reference = NarrativeFacts.CitationRef.render citation

            test $"a {kind} the gate refuses the reader is withheld at every report door" {
                let gate = CitationGates.admitting (Set.singleton "alice")

                for door, output in throughEachDoor gate "mallory" [ "7,321", reference ] do
                    Expect.isFalse (output.Contains "7,321") $"{door} withholds the {kind}"

                    Expect.stringContains
                        output
                        (NarrativeFacts.notDisclosableMarker CitationGates.RestrictedPolicy)
                        $"{door} names the gate's policy"

                Expect.equal
                    (gate.Asked |> List.map _.Surface |> List.distinct)
                    [ FactExport; FactEmail ]
                    "judged at the export surface, then the email surface"

                Expect.all gate.Asked (fun q -> q.Citations = [ citation ]) "asked about the citation itself"
            }

            test $"a {kind} the gate admits the reader to is served at every report door" {
                let gate = CitationGates.admitting (Set.singleton "alice")

                for door, output in throughEachDoor gate "alice" [ "7,321", reference ] do
                    Expect.stringContains output "7,321" $"{door} serves the {kind}"
                    Expect.isFalse (output.Contains "Withheld values") $"{door} appends nothing"
            }

        test "a kind no resolver is composed for is withheld at every report door" {
            // A gate composed over the fact disclosure gate alone judges Facts
            // and no other kind.
            let facts = CitationDisclosure.ofFactGate (DenyingGate [])

            for kind, citation in CitationGates.nonFactKinds do
                let reference = NarrativeFacts.CitationRef.render citation

                for door, output in throughEachDoor facts "alice" [ "7,321", reference; "1.2m", "fact-revenue" ] do
                    Expect.isFalse (output.Contains "7,321") $"{door} withholds the {kind}"
                    Expect.stringContains output "1.2m" $"{door} still serves the Fact the gate clears"

                    Expect.stringContains
                        output
                        (NarrativeFacts.notDisclosableMarker (
                            ReportApiHandler.markerRef (CitationDisclosure.uncomposed citation)
                        ))
                        $"{door} says no resolver judges a {kind}"
        }

        test "a citation the gate gives no verdict for is withheld at every report door" {
            let gate =
                CitationGates.answeringOnly (Set.singleton (NarrativeFacts.CitationRef.Fact "fact-answered"))

            for door, output in throughEachDoor gate "alice" [ "1,111", "fact-answered"; "2,222", "fact-unanswered" ] do
                Expect.stringContains output "1,111" $"{door} serves the citation the gate cleared"
                Expect.isFalse (output.Contains "2,222") $"{door} withholds the one it gave no verdict for"

                Expect.stringContains
                    output
                    (NarrativeFacts.notDisclosableMarker (ReportApiHandler.markerRef CitationVerdict.Unresolved))
                    $"{door} says it does not resolve"
        }
    ]

[<Tests>]
let tests =
    testList "Phase 575 spillover — the Docx narrative egress path" [

        test "a narrative rendered THROUGH the report API produces native Word structures" {
            let api = apiOver (DocxReportRenderer.create ()) None

            let bytes =
                renderThroughApi api (Map [ "body", NarrativeValue structuredNarrative ])

            let blocks = importBlocks bytes

            // The three assertions a flattened markdown string could not
            // satisfy at any indentation: a real heading block, a real
            // table block, real list items.
            Expect.isTrue
                (blocks
                 |> List.exists (function
                     | Block.Heading _ -> true
                     | _ -> false))
                "the narrative's section heading became a Word heading block"

            Expect.isTrue
                (blocks
                 |> List.exists (function
                     | Block.Table _ -> true
                     | _ -> false))
                "and its table became a native Word table, not tab-separated text"

            Expect.isTrue
                (blocks
                 |> List.exists (function
                     | Block.ListItem _ -> true
                     | _ -> false))
                "and its bullets became list items"

            let text = allText bytes
            Expect.stringContains text "Revenue held up." "the prose is present"

            Expect.isFalse
                (text.Contains "## " || text.Contains "- north was flat")
                "and no markdown syntax leaked in — which is what the flattened path produced"
        }

        test "the disclosure door still runs FIRST, and its redaction reaches the structural projection" {
            let gate = DenyingGate [ "fact-revenue", "policy/confidential" ]

            let api =
                apiOver (DocxReportRenderer.create ()) (Some(CitationDisclosure.ofFactGate gate))

            let bytes =
                renderThroughApi api (Map [ "body", NarrativeValue structuredNarrative ])

            Expect.equal
                (gate.Consulted |> List.map fst)
                [ FactExport ]
                "the gate was consulted exactly once, at the FactExport surface"

            Expect.equal (gate.Consulted |> List.collect snd) [ "fact-revenue" ] "with the fact the narrative cites"

            let text = allText bytes

            Expect.isFalse (text.Contains "1.2m") "the denied value is not in the emitted document"

            Expect.stringContains
                text
                (NarrativeFacts.notDisclosableMarker "policy/confidential")
                "it was replaced by the policy-naming marker"

            Expect.stringContains
                text
                "Withheld values"
                "and the door's withheld-values section survived the structural projection as an ordinary section"
        }

        test "a chart bound to a withheld fact puts none of its values in the Word document" {
            let chart (points: string) (references: string) =
                NarrativeElement.Component(
                    "chart",
                    Map [
                        "chart.kind", "line"
                        "chart.points", points
                        NarrativeFacts.FactRefsProp, references
                    ]
                )

            let document = {
                structuredNarrative with
                    Sections =
                        structuredNarrative.Sections
                        |> List.map (fun section -> {
                            section with
                                Elements = [
                                    chart "Jan=4417;Feb=5528" "fact-open,fact-revenue"
                                    chart "Mar=7741" "fact-open"
                                ]
                        })
            }

            let handed = ResizeArray<Map<string, string>>()

            // One renderer prints a chart's props, the other is asked to draw it.
            let drawing: ReportComponentRegistry =
                fun _ props ->
                    handed.Add props
                    ComponentFallback

            for renderer in
                [
                    DocxReportRenderer.create ()
                    DocxReportRenderer.createWithComponents drawing
                ] do
                let api =
                    apiOver
                        renderer
                        (Some(CitationDisclosure.ofFactGate (DenyingGate [ "fact-revenue", "policy/confidential" ])))

                let text = allText (renderThroughApi api (Map [ "body", NarrativeValue document ]))

                for value in [ "4417"; "5528" ] do
                    Expect.isFalse (text.Contains value) $"the withheld value {value} is not in the document"

                Expect.stringContains text "7741" "a chart whose references are cleared keeps its values"

                Expect.stringContains
                    text
                    (NarrativeFacts.notDisclosableMarker "policy/confidential")
                    "the withheld chart says why"

            let drawn = handed |> Seq.collect Map.values |> String.concat "\n"
            Expect.isFalse (drawn.Contains "4417") "nor is it handed to a renderer to draw"
            Expect.stringContains drawn "7741" "as the cleared chart is"
        }

        test "a renderer that declares no structural expansion still receives flattened text" {
            let flat = RecordingFlatRenderer()
            let api = apiOver flat None

            renderThroughApi api (Map [ "body", NarrativeValue structuredNarrative ])
            |> ignore

            match flat.Received.TryFind "body" with
            | Some(TextValue text) ->
                Expect.stringContains text "Revenue held up." "the narrative arrived as its markdown projection"
            | other ->
                failtestf
                    "a renderer declaring no structural expansion must still receive TextValue — got %A. Keying this on the FORMAT rather than the renderer would break every third-party Docx renderer on upgrade."
                    other
        }

        test "the Docx renderer declares Docx and only Docx as structurally expanded" {
            match box (DocxReportRenderer.create ()) with
            | :? IStructuralNarrativeRenderer as structural ->
                Expect.equal
                    structural.StructuralNarrativeFormats
                    [ Docx ]
                    "the declaration is the renderer's own, and matches what it actually expands"
            | _ -> failtest "DocxReportRenderer must declare IStructuralNarrativeRenderer, or the API path flattens"
        }

        test "a values map with no narrative is untouched, and non-narrative formats are unchanged" {
            let api = apiOver (DocxReportRenderer.create ()) None
            let bytes = renderThroughApi api (Map [ "body", TextValue "just text" ])

            Expect.stringContains (allText bytes) "just text" "a scalar substitution is unaffected"

            // The Markdown renderer declares no structural expansion, so
            // a narrative bound for it still flattens to text (GP 11).
            Expect.stringContains
                (renderMarkdown (ungatedMarkdownApi ()) (Map [ "body", NarrativeValue structuredNarrative ]))
                "Revenue held up."
                "the markdown path still renders the narrative as text"
        }

        test "a figure under a policy that does not name the email surface never reaches the sink, in text or HTML" {
            let gate = PolicyGate [ FactExport; FactNarrativePublication ]

            let result, email, stored =
                digestRunUnder (Some(CitationDisclosure.ofFactGate gate))

            let text, html = bodiesOf email

            for body, form in [ text, "text"; html, "HTML" ] do
                Expect.isFalse (body.Contains "1.2m") $"the withheld figure is absent from the {form} body"

                Expect.stringContains
                    body
                    "[not disclosable under policy trading-figures]"
                    $"and the {form} body names the policy, as every other door does"

            Expect.stringContains text "Revenue held up." "the prose the policy does not govern still leaves"
            Expect.contains gate.Consulted FactEmail "the digest was checked at the email surface"

            Expect.stringContains
                stored
                "1.2m"
                "the export the policy permits is unaffected: permitting a document is not permitting an email"

            match result with
            | SuccessWithWarning warning ->
                Expect.stringContains warning "withheld 1 figure" "the run row says a figure was withheld"
            | other -> failtestf "expected a success with a warning, got %A" other
        }

        test "the same figure under a policy that names the email surface reaches the sink" {
            let gate = PolicyGate [ FactExport; FactEmail ]
            let result, email, _ = digestRunUnder (Some(CitationDisclosure.ofFactGate gate))
            let text, html = bodiesOf email

            Expect.stringContains text "Revenue = 1.2m" "the permitted figure leaves in the text body"
            Expect.stringContains html "1.2m" "and in the HTML body"
            Expect.equal result Success "nothing was withheld, so nothing is said"
        }

        test "with no disclosure gate composed, no cited figure leaves by email" {
            let _, email, _ = digestRunUnder None
            let text, html = bodiesOf email

            for body in [ text; html ] do
                Expect.isFalse (body.Contains "1.2m") "the figure is withheld"

                Expect.stringContains
                    body
                    $"[not disclosable under policy {FactDisclosureVerdict.NoDisclosureGateRef}]"
                    "naming why"
        }

        test "with no disclosure gate composed, the scheduled report's file withholds each cited figure" {
            let _, _, stored = digestRunUnder None

            Expect.isFalse (stored.Contains "1.2m") "the figure is withheld from the stored report"

            Expect.stringContains
                stored
                (NarrativeFacts.notDisclosableMarker FactDisclosureVerdict.NoDisclosureGateRef)
                "naming why, with the marker every door uses"

            Expect.stringContains stored "Revenue held up." "the prose the figure sits in still renders"
        }

        test "a report rendered through the report API withholds each cited figure, structurally" {
            let api = apiOver (DocxReportRenderer.create ()) None

            let text =
                allText (renderThroughApi api (Map [ "body", NarrativeValue structuredNarrative ]))

            Expect.isFalse (text.Contains "1.2m") "the cited figure is withheld"

            Expect.stringContains
                text
                (NarrativeFacts.notDisclosableMarker FactDisclosureVerdict.NoDisclosureGateRef)
                "it was replaced by the marker naming why"

            Expect.stringContains text "Withheld values" "the withheld-values section the gated door appends"
            Expect.stringContains text "fact-revenue" "naming the withheld fact"
            Expect.stringContains text "Revenue held up." "the prose the figure sits in still renders"
        }

        test "a report rendered as text withholds each cited figure" {
            let text =
                renderMarkdown (ungatedMarkdownApi ()) (Map [ "body", NarrativeValue structuredNarrative ])

            Expect.isFalse (text.Contains "1.2m") "the cited figure is withheld"

            Expect.stringContains
                text
                (NarrativeFacts.notDisclosableMarker FactDisclosureVerdict.NoDisclosureGateRef)
                "naming why"

            Expect.stringContains text "Withheld values" "with the withheld-values section"
        }

        test "a narrative citing nothing renders as before: byte-identical to its own projection" {
            let api = ungatedMarkdownApi ()

            let asNarrative =
                renderMarkdown api (Map [ "body", NarrativeValue factFreeNarrative ])

            let asText =
                renderMarkdown api (Map [ "body", TextValue(NarrativeMarkdown.render factFreeNarrative) ])

            Expect.equal asNarrative asText "nothing cited, nothing withheld, nothing appended"
            Expect.isFalse (asNarrative.Contains "Withheld values") "no withheld-values section"
        }

        test "a value that is not a narrative renders as before" {
            let text =
                renderMarkdown (ungatedMarkdownApi ()) (Map [ "body", TextValue "1.2m as typed" ])

            Expect.equal text "1.2m as typed" "a scalar substitution is not a citation"
        }

        citationTests
    ]

// ─── The component-registry compose surface ──────────────────────────
//
// `DocxReportRenderer.createWith` took a component registry and nothing
// in `ReportingCompose` offered a place to declare one, so every
// deployment reached for the no-argument `create ()` and every narrative
// `Component` block silently took its data-table degradation: the seam
// existed with nothing plugged into it.
//
// The registry could not simply be declared in `ReportingCompose` —
// Reporting must not name a rendering companion (GP 1), and the compose
// module cannot reference a sub-companion without inverting the
// dependency. So the compose surface names a FUNCTION SHAPE, and the
// sub-companion supplies a factory of that shape.

let private componentNarrative (name: string) : NarrativeDocument = {
    Title = "With a component"
    Subtitle = None
    Provenance = None
    Lang = None
    CanonicalUrl = None
    Sections = [
        {
            Id = "s"
            Heading = "Section"
            Subheading = None
            Elements = [ NarrativeElement.Component(name, Map [ "series", "a=1;b=2" ]) ]
        }
    ]
}

[<Tests>]
let componentTests =
    testList "Phase 575 spillover — the component-registry compose surface" [

        test "the adapter maps every Core result case onto the projection's own" {
            let registry: ReportComponentRegistry =
                fun name _ ->
                    match name with
                    | "svg" -> ComponentSvg "<svg/>"
                    | "image" -> ComponentImage([| 1uy; 2uy |], "image/png")
                    | _ -> ComponentFallback

            let adapted = DocxReportRenderer.ofComponentRegistry registry

            Expect.equal
                (adapted "svg" Map.empty)
                (NarrativeOoxml.ComponentResult.Svg "<svg/>")
                "an SVG result crosses the adapter unchanged"

            Expect.equal
                (adapted "image" Map.empty)
                (NarrativeOoxml.ComponentResult.Image([| 1uy; 2uy |], "image/png"))
                "and so does a raster one"

            Expect.equal
                (adapted "anything-else" Map.empty)
                NarrativeOoxml.Fallback
                "and declining maps onto the degradation, never an error"
        }

        test "the default compose registers nothing, and components degrade exactly as Phase 575 shipped" {
            let registry =
                ReportingCompose.buildRegistryWith {
                    ReportingCompose.ReportingComposeOptions.defaults with
                        ComponentAwareRenderers = [ DocxReportRenderer.createWithComponents ]
                }

            let renderer =
                match registry.Route Docx with
                | Ok renderer -> renderer
                | Error e -> failtestf "the Docx renderer was not composed: %A" e

            let bytes =
                match
                    renderer.Render(anchorTemplate, Map [ "body", NarrativeValue(componentNarrative "chart") ])
                    |> Async.RunSynchronously
                with
                | Ok bytes -> bytes
                | Error e -> failtestf "render failed: %A" e

            // The degradation, not an error and not a blank: the same
            // thing `create ()` produces.
            Expect.isNonEmpty (importBlocks bytes) "the document still has content"
            Expect.isFalse (allText bytes |> System.String.IsNullOrWhiteSpace) "and it is not blank"
        }

        test "a declared registry reaches the composed renderer" {
            let mutable asked = []

            let chartRegistry: ReportComponentRegistry =
                fun name props ->
                    asked <- (name, props) :: asked
                    ComponentSvg "<svg xmlns=\"http://www.w3.org/2000/svg\"><rect/></svg>"

            let registry =
                ReportingCompose.buildRegistryWith {
                    ReportingCompose.ReportingComposeOptions.defaults with
                        NarrativeComponents = chartRegistry
                        ComponentAwareRenderers = [ DocxReportRenderer.createWithComponents ]
                }

            let renderer =
                match registry.Route Docx with
                | Ok renderer -> renderer
                | Error e -> failtestf "the Docx renderer was not composed: %A" e

            renderer.Render(anchorTemplate, Map [ "body", NarrativeValue(componentNarrative "chart") ])
            |> Async.RunSynchronously
            |> ignore

            Expect.equal
                (asked |> List.map fst)
                [ "chart" ]
                "the composed registry was consulted for the narrative's component block"

            Expect.equal
                (asked |> List.map snd)
                [ Map [ "series", "a=1;b=2" ] ]
                "with the block's own props — this is the seam that was declared and never plugged in"
        }

        test "plain renderers and component-aware factories compose together" {
            let flat = RecordingFlatRenderer()

            let registry =
                ReportingCompose.buildRegistryWith {
                    ReportingCompose.ReportingComposeOptions.defaults with
                        Renderers = [ flat ]
                        ComponentAwareRenderers = [ DocxReportRenderer.createWithComponents ]
                }

            // Both claim Docx; last-registered wins per the registry's
            // documented rule, and the component-aware factories are
            // applied after the plain list.
            Expect.isOk (registry.Route Docx) "a Docx renderer is composed"
            Expect.isOk (registry.Route Markdown) "and the zero-dep defaults are still there"
            Expect.isOk (registry.Route Html) "both of them"
        }
    ]