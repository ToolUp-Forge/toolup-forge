// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DeckExportSeamTests

// The chart export bundle: the positional keying rule
// (including a nested container and two identical blocks), the
// per-block typed refusals that keep a bundle partial rather than
// failed, determinism with its falsifier, and the pin that the
// bundle runs the one `FactExport` door rather than a second one.

open System.IO
open System.Net
open System.Text
open System.Xml.Linq
open Expecto
open ToolUp.InterPlatform
open ToolUp.PublicRendering
open ToolUp.Reporting
open ToolUp.Reporting.IReportTemplateStore
open ToolUp.Reporting.RendererRegistry
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let private defaultWording: ToolUp.Platform.Compose.NarrativeNoteWording = {
    Translations = ToolUp.Platform.Compose.DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

module CitationGates = ToolUp.Platform.Tests.CitationGates

// ─── The deck-export seam ────────────────────────────────────────────
//
// Two halves, and this pack holds each to a different bar.
//
// **The routing half** is a refusal, so what is worth asserting is not
// that it fails but HOW. `NoRendererForFormat` and
// `FormatServedByDeckTier` are both failures and both typed, and only one
// of them tells the truth: the first sends a consumer looking for a
// package that deliberately does not exist. The pack therefore pins the
// case, pins that a registered deck renderer does not change it (routing
// away is unconditional — "never token-filled" is control flow here, not
// a convention), and pins that the message says where decks come from.
//
// **The handoff half** is a promise of determinism, and a determinism
// test that renders through a stub proves the stub. So the artifact tests
// drive the REAL chart grammar — `NarrativeCharts.renderSvgDocument`, the
// file form of the marks published pages draw — and the conformance case pins
// `ChartArtifact.props` against the grammar's OWN projector
// (`NarrativeFromData.chart`), which is what keeps the reproduced prop
// encoding a shared surface rather than a second grammar that agrees
// today.

// ── the real chart grammar, wired as a composition would wire it ─────

/// The composition-supplied bridge from the handoff contract to the
/// deployment's own deterministic chart renderer. Verbatim the shape the
/// `ChartArtifact` module header documents.
let svgRenderer: ChartArtifactRenderer = {
    MediaType = "image/svg+xml"
    Render = NarrativeCharts.renderSvgDocument >> Encoding.UTF8.GetBytes
}

/// The wiring the header of `PeerViewContract.fs` documents: every requested
/// series in one artefact.
let peerSvgRenderer: PeerViewRenderer = {
    MediaType = "image/svg+xml"
    Render =
        fun bags ->
            let rows =
                bags
                |> List.mapi (fun row bag ->
                    let chart = NarrativeCharts.renderSvgDocument bag
                    let name = WebUtility.HtmlEncode bag[PeerView.TitleProp]
                    $"<g transform=\"translate(0 {180 * row})\">{chart}<text x=\"12\" y=\"172\" font-size=\"12\">{name}</text></g>")
                |> String.concat ""

            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 320 {180 * bags.Length}\">{rows}</svg>"
            |> Encoding.UTF8.GetBytes
}

let svgNs = XNamespace.Get "http://www.w3.org/2000/svg"

/// The bytes read as a standalone file: well-formed XML whose root is an
/// `svg` element in the SVG namespace, or the test fails.
let svgRoot (bytes: byte[]) : XElement =
    use stream = new MemoryStream(bytes)
    let root = XDocument.Load(stream).Root
    Expect.equal root.Name (svgNs + "svg") "the root is svg in the SVG namespace"
    root

let private series = [
    { Label = "Jan"; Value = 10.0 }
    { Label = "Feb"; Value = 20.0 }
    { Label = "Mar"; Value = 15.0 }
]

let private boundSpec: ChartArtifactSpec = {
    Kind = "bar"
    Title = Some "Revenue"
    Points = series
    Binding = {
        ArtifactKey = Some "result-8f2c"
        DatasetVintage = Some "dataset-v17"
    }
}

let private unboundSpec: ChartArtifactSpec = {
    boundSpec with
        Binding = {
            ArtifactKey = None
            DatasetVintage = None
        }
}

// ── The same three bindings, said in both vocabularies ───────────────
//
// The two surfaces reproduce the grammar rather than share a type (GP 1),
// so a conformance case has to state each binding twice — which is the
// point: if the halves ever disagree about what a binding IS, the pairing
// below is where it shows.

let private keyOnlyBinding: ChartBinding = {
    ArtifactKey = Some "result-8f2c"
    DatasetVintage = None
}

let private projectorBound: NarrativeFromData.ChartBinding = {
    ArtifactKey = Some "result-8f2c"
    DatasetVintage = Some "dataset-v17"
}

let private projectorKeyOnly: NarrativeFromData.ChartBinding = {
    ArtifactKey = Some "result-8f2c"
    DatasetVintage = None
}

// ── a template store carrying exactly one template ───────────────────

let private storeWith (template: ReportTemplate) =
    { new IReportTemplateStore with
        member _.List _ = async.Return [ template ]

        member _.Get(_, id) =
            async.Return(if id = template.Id then Some template else None)

        member _.Save(_, _, t) = async.Return(Ok t)
        member _.Delete(_, _, _) = async.Return(Ok())
    }

let private templateOf (format: TemplateFormat) : ReportTemplate = {
    Id = "tpl-647"
    DisplayName = "Quarterly deck"
    Format = format
    Body = Encoding.UTF8.GetBytes "{{title}}"
    Placeholders = []
    Version = 1
}

/// A renderer that claims `Pptx` — the "somebody wired a deck renderer
/// anyway" fixture. Its body is never reached; that is the assertion.
let private deckRendererClaimingPptx =
    { new IReportRenderer with
        member _.SupportedFormats = [ Pptx ]
        member _.Name = "ThirdPartyDeckRenderer"

        member _.Render(_, _) =
            async.Return(Ok(Encoding.UTF8.GetBytes "token-filled deck"))
    }

let private renderThrough (registry: RendererRegistry) (format: TemplateFormat) = async {
    let api =
        ReportApiHandler.create
            defaultWording
            "user-647"
            (storeWith (templateOf format))
            registry
            (fun _ _ _ -> async.Return(Ok("blob", 1)))
            (fun _ -> async.Return())
            ReportApiConfig.defaults
            "scope-647"

    return! api.Render("tpl-647", Map.empty)
}

let tests =
    testList "Phase 647 Deck export seam" [

        // ── routing posture ──────────────────────────────────────────

        test "Pptx is declared deck-tier-served and is the only such format" {
            Expect.isTrue (DeckExport.isServed Pptx) "Pptx routes to the deck tier"
            Expect.equal DeckExport.servedFormats [ Pptx ] "exactly one deck-tier format today"

            for format in [ Markdown; Html; Pdf; Docx; Xlsx ] do
                Expect.isFalse (DeckExport.isServed format) (sprintf "%A is an ordinary renderer format" format)
        }

        test "the default registry routes Pptx to the deck tier, not to a missing package" {
            let registry = ReportingCompose.buildDefaultRegistry ()

            match registry.Route Pptx with
            | Error(FormatServedByDeckTier fmt) -> Expect.equal fmt Pptx "the refusal names the requested format"
            | Error other -> failtestf "expected FormatServedByDeckTier, got %A" other
            | Ok renderer -> failtestf "expected a refusal, got renderer %s" renderer.Name
        }

        test "a registered Pptx renderer does not change the routing" {
            // The load-bearing case. If `Route` consulted the registry
            // first, this would resolve `ThirdPartyDeckRenderer` and the
            // Track-A path would quietly become a token-fill deck
            // renderer — the outcome the whole posture exists to refuse.
            let registry =
                ReportingCompose.buildDefaultRegistry ()
                |> ReportingCompose.withRenderer deckRendererClaimingPptx

            Expect.isSome (registry.TryResolve Pptx) "fixture precondition: the renderer IS registered"

            match registry.Route Pptx with
            | Error(FormatServedByDeckTier _) -> ()
            | Error other -> failtestf "expected FormatServedByDeckTier, got %A" other
            | Ok renderer -> failtestf "routing resolved a deck renderer (%s) — it must not" renderer.Name
        }

        test "an ordinary unregistered format still refuses NoRendererForFormat" {
            // The other side of the distinction: routing away is scoped
            // to the deck tier and has not swallowed the ordinary
            // missing-PackageReference signal.
            let registry = ReportingCompose.buildDefaultRegistry ()

            match registry.Route Docx with
            | Error(NoRendererForFormat fmt) -> Expect.equal fmt Docx "names the unresolved format"
            | Error other -> failtestf "expected NoRendererForFormat, got %A" other
            | Ok renderer -> failtestf "expected a refusal, got renderer %s" renderer.Name
        }

        test "the deck-tier refusal message points at the deck tier, not at a package" {
            let message = RenderError.toMessage (FormatServedByDeckTier Pptx)

            Expect.stringContains message "deck" "the message names deck output"

            Expect.isFalse
                (message.Contains "No renderer registered")
                "must not read as a missing-PackageReference failure"
        }

        test "rendering a Pptx template through the report API refuses at the routing step" {
            let outcome =
                renderThrough (ReportingCompose.buildDefaultRegistry ()) Pptx
                |> Async.RunSynchronously

            match outcome with
            | Error(Renderer(FormatServedByDeckTier fmt)) -> Expect.equal fmt Pptx "refusal carries the format"
            | other -> failtestf "expected Renderer(FormatServedByDeckTier Pptx), got %A" other
        }

        test "rendering an ordinary template is untouched by the routing change" {
            // GP 11 — the pre-647 render path still renders.
            let outcome =
                renderThrough (ReportingCompose.buildDefaultRegistry ()) Markdown
                |> Async.RunSynchronously

            match outcome with
            | Ok(RenderedInline(bytes, _)) -> Expect.isGreaterThan bytes.Length 0 "produced bytes"
            | other -> failtestf "expected an inline render, got %A" other
        }

        // ── chart-artifact handoff ───────────────────────────────────

        test "props agree with the chart grammar's own projector" {
            // The conformance pin. `ChartArtifact.props` reproduces the
            // grammar's prop keys and point encoding (companion isolation
            // — GP 1); this asserts the reproduction rather than trusting
            // the comment that says so.
            //
            // It is widened across the binding axis, because the
            // binding props are exactly where two reproductions of one
            // grammar drift: a half binding, or an empty prop standing in
            // for an absent one, agrees on the unbound case and disagrees
            // on every real document.
            let kinds = [
                "line", NarrativeFromData.Line, Some "Revenue"
                "bar", NarrativeFromData.Bar, Some "Revenue"
                "area", NarrativeFromData.Area, None
            ]

            let bindings = [
                "bound", boundSpec.Binding, projectorBound
                "key-only", keyOnlyBinding, projectorKeyOnly
                "unbound", unboundSpec.Binding, NarrativeFromData.noBinding
            ]

            for token, kind, title in kinds do
                for label, mineBinding, grammarBinding in bindings do
                    let spec = {
                        boundSpec with
                            Kind = token
                            Title = title
                            Binding = mineBinding
                    }

                    let mine = ChartArtifact.props spec

                    let grammar =
                        match
                            NarrativeFromData.chartWith
                                grammarBinding
                                kind
                                title
                                (series |> List.map (fun p -> p.Label, p.Value))
                        with
                        | ToolUp.Platform.Narrative.Component("chart", props) -> props
                        | other -> failtestf "expected a chart Component, got %A" other

                    Expect.equal mine grammar (sprintf "prop bags agree for %s / %s" token label)

                    Expect.equal
                        (ChartArtifact.bindingOf mine)
                        spec.Binding
                        (sprintf "the artifact side reads its own props back for %s / %s" token label)
        }

        test "an unbound spec's props are byte-identical to the pre-binding bag" {
            // GP 11 from the artifact side: a consumer that never fills a
            // binding hands the renderer exactly the bag it handed before.
            let props = ChartArtifact.props unboundSpec

            Expect.equal
                (props |> Map.toList |> List.map fst)
                [ ChartArtifact.KindProp; ChartArtifact.PointsProp; ChartArtifact.TitleProp ]
                "three keys, exactly as before Phase 649"
        }

        test "a chart renders deterministically — same spec, byte-identical artifact" {
            let first = ChartArtifact.render svgRenderer boundSpec
            let second = ChartArtifact.render svgRenderer boundSpec

            Expect.isGreaterThan first.Content.Length 0 "the grammar produced bytes"
            Expect.equal first.Content second.Content "two renders are byte-identical"
            Expect.equal first.ContentHash second.ContentHash "and hash identically"
            Expect.stringStarts first.ContentHash "sha256:" "content-address shape"
            Expect.equal first.ContentHash (ChartArtifact.contentHash first.Content) "the hash is over its own bytes"
        }

        test "a changed series changes the artifact hash" {
            // The falsifier for the determinism case above: identical
            // hashes are only evidence if a different input produces a
            // different one.
            let changed = {
                boundSpec with
                    Points = { Label = "Jan"; Value = 11.0 } :: List.tail series
            }

            let a = ChartArtifact.render svgRenderer boundSpec
            let b = ChartArtifact.render svgRenderer changed
            Expect.notEqual a.ContentHash b.ContentHash "a different series is a different artifact"
        }

        test "a bound chart's metadata carries its grammar identity and both provenance refs" {
            let artifact = ChartArtifact.render svgRenderer boundSpec
            let meta = artifact.Metadata

            Expect.equal artifact.MediaType "image/svg+xml" "the renderer's declared media type rides along"
            Expect.equal meta.Grammar ChartArtifact.Grammar "grammar identity stamped"
            Expect.equal meta.GrammarVersion ChartArtifact.GrammarVersion "prop-format version stamped"
            Expect.equal meta.Kind "bar" "kind carried"
            Expect.equal meta.Title (Some "Revenue") "title carried"
            Expect.equal meta.PointCount 3 "point count carried"
            Expect.equal meta.ArtifactKey (Some "result-8f2c") "artifact key carried"
            Expect.equal meta.DatasetVintage (Some "dataset-v17") "dataset vintage carried"
            Expect.isTrue (ChartArtifact.isBound meta) "a fully-bound chart reports bound"
        }

        test "an unbound or half-bound chart does not report bound" {
            let unbound = (ChartArtifact.render svgRenderer unboundSpec).Metadata
            Expect.isFalse (ChartArtifact.isBound unbound) "no binding is not a binding"

            let keyOnly = {
                unbound with
                    ArtifactKey = Some "result-8f2c"
            }

            Expect.isFalse (ChartArtifact.isBound keyOnly) "a key without a vintage is half an answer"

            let vintageOnly = {
                unbound with
                    DatasetVintage = Some "dataset-v17"
            }

            Expect.isFalse (ChartArtifact.isBound vintageOnly) "a vintage without a key is the other half"
        }

        test "metadata is derivable without rendering" {
            // So an export tier can gate on the binding before paying for
            // the render.
            let meta = ChartArtifact.metadata boundSpec
            Expect.equal meta (ChartArtifact.render svgRenderer boundSpec).Metadata "same metadata either way"
        }
    ]

// ─── The chart export bundle ─────────────────────────────────────────
//
// 647 could render one chart a tier already had a spec for; 649 put the
// binding on the block. The bundle is the pairing: a document plus a
// block-keyed collection of its rendered artifacts, in one call.
//
// Three things are worth pinning and they are not the same kind of claim.
//
// **The keying rule** is a contract with a consumer that will recompute
// it, so the pack fixes the walk order explicitly — including the two
// cases a reimplementation gets wrong: a chart nested in a container
// (depth-first at the point the container appears, not appended after its
// siblings) and two IDENTICAL chart blocks (distinguishable only because
// the key is positional).
//
// **Partiality** is a promise about failure, so it is tested by failing:
// a block with no series and a renderer that raises on one block both
// leave the other artifacts in the bundle and name themselves typed.
//
// **The disclosure discipline** is the claim that a bundle is an export
// surface rather than a side door. What proves it is not that a gate
// exists but that the SAME door ran — so the gate stub records the
// surface it was asked about, and the denied value's marker is asserted
// in the bundle's own document.

let private points = series |> List.map (fun p -> p.Label, p.Value)

let private chartBlockBound =
    NarrativeFromData.chartWith projectorBound NarrativeFromData.Bar (Some "Revenue") points

let private chartBlockUnbound =
    NarrativeFromData.chart NarrativeFromData.Line (Some "Sessions") points

let private chartBlockNoSeries =
    NarrativeFromData.chart NarrativeFromData.Area (Some "Pending") []

let private propsOf (element: NarrativeElement) : Map<string, string> =
    match element with
    | Component("chart", props) -> props
    | other -> failtestf "expected a chart Component, got %A" other

let private sectionOf (id: string) (elements: NarrativeElement list) : NarrativeSection = {
    Id = id
    Heading = id
    Subheading = None
    Elements = elements
}

let private documentOf (sections: NarrativeSection list) : NarrativeDocument = {
    Title = "Quarterly review"
    Subtitle = None
    Sections = sections
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

/// Three chart blocks: one at section top level, one nested inside a
/// card, and one byte-identical to the first. The nesting and the
/// duplicate are the two cases the keying rule has to answer.
let private bundleDocument =
    documentOf [
        sectionOf "intro" [ Paragraph [ Text "Revenue rose." ]; chartBlockBound ]
        sectionOf "detail" [
            Card {
                Heading = Some "Nested"
                Image = None
                Body = [ chartBlockUnbound ]
            }
            chartBlockBound
        ]
    ]

/// A renderer that raises on bar charts — the "one block fails" fixture.
/// Everything else renders through the real grammar, so what the partial
/// bundle keeps is genuine output rather than a stub's.
let private failsOnBars: ChartArtifactRenderer = {
    MediaType = svgRenderer.MediaType
    Render =
        fun props ->
            if props.TryFind ChartArtifact.KindProp = Some "bar" then
                failwith "this deployment draws no bars"
            else
                svgRenderer.Render props
}

/// A document whose prose quotes a fact — the disclosure fixture.
let private factDocument =
    documentOf [
        sectionOf "figures" [
            Paragraph [ Metric("Revenue", "1200000", Some "fact-restricted") ]
            chartBlockBound
        ]
    ]

/// A document whose prose states each `(value, reference)`, the value cited
/// by the reference.
let private citingDocument (pairs: (string * string) list) =
    documentOf [
        sectionOf "figures" [
            Paragraph(
                pairs
                |> List.map (fun (value, reference) -> Metric("figure", value, Some reference))
            )
        ]
    ]

/// A gate with preset verdicts that records which egress surface it was
/// asked about — the recording is the assertion, since "a gate ran" is
/// weaker than "the export door ran".
type private RecordingGate(verdicts: Map<string, FactDisclosureVerdict>) =
    let mutable surfaces: FactEgressSurface list = []

    member _.Surfaces = List.rev surfaces

    interface IFactDisclosureGate with
        member _.Check(_: ToolUp.Platform.ResolvedScope, _: string, surface: FactEgressSurface, factIds: string list) = async {
            surfaces <- surface :: surfaces

            return
                factIds
                |> List.distinct
                |> List.map (fun id ->
                    id, (verdicts.TryFind id |> Option.defaultValue (FactNotDisclosable "unknown-fact")))
                |> Map.ofList
        }

let private metricValues (document: NarrativeDocument) : string list =
    document.Sections
    |> List.collect (fun section ->
        section.Elements
        |> List.collect (function
            | Paragraph spans -> spans
            | _ -> []))
    |> List.choose (function
        | Metric(_, value, _) -> Some value
        | _ -> None)

let bundleTests =
    testList "Phase 650 Chart export bundle" [

        // ── the keying rule ──────────────────────────────────────────

        test "blocks are keyed by document-order position, descending into containers" {
            let blocks = ChartExportBundle.blocks bundleDocument

            Expect.equal
                (blocks |> List.map _.Key)
                [ "chart:0"; "chart:1"; "chart:2" ]
                "positional keys in document order"

            Expect.equal
                (blocks |> List.map _.Ordinal |> List.map ChartExportBundle.keyFor)
                (blocks |> List.map _.Key)
                "keyFor is the function the walk keys with — a consumer needs no other"

            // The nested chart sits at ordinal 1, i.e. BEFORE the
            // top-level chart that follows its card. A walk that appended
            // container bodies after their siblings would key these two
            // the other way round and every artifact would pair with the
            // wrong block.
            Expect.equal
                (blocks[1] |> _.Props)
                (propsOf chartBlockUnbound)
                "the card's chart is walked where the card sits"

            Expect.equal
                (blocks |> List.map _.SectionId)
                [ "intro"; "detail"; "detail" ]
                "each block reports the section it renders under, nested or not"
        }

        test "two identical chart blocks are distinguishable" {
            // The reason the key is positional rather than derived from
            // content: a document may legitimately draw the same chart
            // twice, and a content-derived key would collapse them into
            // one entry.
            let blocks = ChartExportBundle.blocks bundleDocument

            Expect.equal blocks[0].Props blocks[2].Props "fixture precondition: the two blocks ARE identical"
            Expect.notEqual blocks[0].Key blocks[2].Key "and they still key apart"
        }

        test "a reconstructed spec round-trips to the block's own prop bag" {
            // The conformance pin for the read half. `specOf` decodes what
            // `ChartArtifact.props` encodes, so a canonically projected
            // block must survive the round trip byte-for-byte — otherwise
            // the artifact would be rendered from a bag that is not the
            // one the page draws from, which is the second-grammar failure
            // the whole seam is arranged to avoid.
            for block in ChartExportBundle.blocks bundleDocument do
                Expect.equal
                    (ChartArtifact.props (ChartExportBundle.specOf block.Props))
                    block.Props
                    (sprintf "%s round-trips" block.Key)

            let empty = propsOf chartBlockNoSeries

            Expect.equal (ChartArtifact.props (ChartExportBundle.specOf empty)) empty "an empty series round-trips too"

            // And the binding is read by the one binding reader, not a second one.
            Expect.equal
                (ChartExportBundle.specOf (propsOf chartBlockBound)).Binding
                (ChartArtifact.bindingOf (propsOf chartBlockBound))
                "one binding reader, not two"
        }

        // ── the pairing ──────────────────────────────────────────────

        test "one call pairs the document with an artifact per chart block" {
            let bundle = ChartExportBundle.ofDocument svgRenderer bundleDocument

            Expect.equal bundle.Document bundleDocument "the document rides along unchanged"

            Expect.equal
                (bundle.Charts |> Map.toList |> List.map fst)
                [ "chart:0"; "chart:1"; "chart:2" ]
                "every chart block is keyed into the collection"

            Expect.isEmpty bundle.Gaps "nothing refused"
            Expect.isTrue (ChartExportBundle.isComplete bundle) "so the bundle is complete"

            for key, artifact in Map.toList bundle.Charts do
                Expect.isGreaterThan artifact.Content.Length 0 (sprintf "%s produced bytes" key)
                Expect.equal artifact.MediaType "image/svg+xml" (sprintf "%s carries the renderer's media type" key)
                Expect.equal artifact.Metadata.Grammar ChartArtifact.Grammar (sprintf "%s stamps the grammar" key)
        }

        test "each artifact carries the binding its block declared" {
            // The binding props are what the bundle carries through: a
            // tier reading the artifact recovers the same two identifiers
            // the block declares, without holding the document open.
            let bundle = ChartExportBundle.ofDocument svgRenderer bundleDocument
            let bound = bundle.Charts["chart:0"].Metadata
            let unbound = bundle.Charts["chart:1"].Metadata

            Expect.equal bound.Kind "bar" "kind read off the block"
            Expect.equal bound.Title (Some "Revenue") "title read off the block"
            Expect.equal bound.PointCount 3 "series decoded"
            Expect.equal bound.ArtifactKey (Some "result-8f2c") "artifact key carried through"
            Expect.equal bound.DatasetVintage (Some "dataset-v17") "dataset vintage carried through"
            Expect.isTrue (ChartArtifact.isBound bound) "a bound block yields a bound artifact"

            Expect.equal unbound.ArtifactKey None "an unbound block declares nothing"
            Expect.equal unbound.DatasetVintage None "in both fields"
            Expect.isFalse (ChartArtifact.isBound unbound) "and does not report bound"
        }

        // ── determinism ──────────────────────────────────────────────

        test "the same document yields a byte-identical bundle" {
            let first = ChartExportBundle.ofDocument svgRenderer bundleDocument
            let second = ChartExportBundle.ofDocument svgRenderer bundleDocument

            Expect.equal first second "two bundlings of one document are equal"

            Expect.equal
                (first.Charts |> Map.map (fun _ a -> a.ContentHash))
                (second.Charts |> Map.map (fun _ a -> a.ContentHash))
                "every artifact hashes identically"

            // The two identical blocks draw identical bytes — determinism
            // is a property of the spec, not of the position.
            Expect.equal
                first.Charts["chart:0"].ContentHash
                first.Charts["chart:2"].ContentHash
                "identical blocks render identically"
        }

        test "a changed series changes exactly the artifact it belongs to" {
            // The falsifier. Identical bundles are only evidence if a
            // different document produces a different one — and the change
            // must be local, or the "hash" is a document stamp rather than
            // a content address.
            let changedSeries = [ "Jan", 11.0; "Feb", 20.0; "Mar", 15.0 ]

            let changed =
                documentOf [
                    sectionOf "intro" [
                        Paragraph [ Text "Revenue rose." ]
                        NarrativeFromData.chartWith projectorBound NarrativeFromData.Bar (Some "Revenue") changedSeries
                    ]
                    sectionOf "detail" [
                        Card {
                            Heading = Some "Nested"
                            Image = None
                            Body = [ chartBlockUnbound ]
                        }
                        chartBlockBound
                    ]
                ]

            let before = ChartExportBundle.ofDocument svgRenderer bundleDocument
            let after = ChartExportBundle.ofDocument svgRenderer changed

            Expect.notEqual before after "a different document is a different bundle"

            Expect.notEqual
                before.Charts["chart:0"].ContentHash
                after.Charts["chart:0"].ContentHash
                "the changed block's artifact changed"

            Expect.equal
                before.Charts["chart:1"].ContentHash
                after.Charts["chart:1"].ContentHash
                "and no other block's did"
        }

        // ── partiality ───────────────────────────────────────────────

        test "a block with no series is a named gap, not a failed bundle" {
            let document =
                documentOf [
                    sectionOf "intro" [ chartBlockBound ]
                    sectionOf "empty" [ chartBlockNoSeries ]
                ]

            let bundle = ChartExportBundle.ofDocument svgRenderer document

            Expect.equal
                (bundle.Charts |> Map.toList |> List.map fst)
                [ "chart:0" ]
                "the renderable block still rendered"

            match bundle.Gaps with
            | [ gap ] ->
                Expect.equal gap.Key "chart:1" "the gap names the block"
                Expect.equal gap.Ordinal 1 "and its ordinal"
                Expect.equal gap.SectionId "empty" "and where to find it"
                Expect.equal gap.Refusal ChartBlockHasNoSeries "typed as the refusal it is"
            | other -> failtestf "expected exactly one gap, got %A" other

            Expect.isFalse (ChartExportBundle.isComplete bundle) "an incomplete bundle says so"
            Expect.equal bundle.Document document "and still carries the whole document"
        }

        test "a block's points that are not finite are skipped, and a block of nothing else has no series" {
            let chartOf points =
                Component("chart", Map [ "chart.kind", "bar"; "chart.points", points ])

            let document =
                documentOf [
                    sectionOf "intro" [ chartOf "Jan=10;Feb=NaN;Mar=Infinity"; chartOf "Jan=NaN;Feb=-Infinity" ]
                ]

            Expect.equal
                (ChartExportBundle.blocks document
                 |> List.map (fun block -> (ChartExportBundle.specOf block.Props).Points))
                [ [ { Label = "Jan"; Value = 10.0 } ]; [] ]
                "only the points the grammar draws"

            Expect.equal
                ((ChartExportBundle.ofDocument svgRenderer document).Gaps
                 |> List.map (fun gap -> gap.Key, gap.Refusal))
                [ "chart:1", ChartBlockHasNoSeries ]
                "a block the grammar draws as empty is a named gap"
        }

        test "a renderer that raises on one block does not lose the others" {
            // The load-bearing partiality case: the renderer belongs to
            // the deployment, so one failing chart must not deny an export
            // tier the ten that worked.
            let bundle = ChartExportBundle.ofDocument failsOnBars bundleDocument

            Expect.equal (bundle.Charts |> Map.toList |> List.map fst) [ "chart:1" ] "the line chart survived"

            Expect.equal
                (bundle.Gaps |> List.map _.Key)
                [ "chart:0"; "chart:2" ]
                "both bar blocks are gaps, in document order"

            for gap in bundle.Gaps do
                match gap.Refusal with
                | ChartRendererFailed reason ->
                    Expect.stringContains reason "draws no bars" "the renderer's own message is carried, not invented"
                | other -> failtestf "expected ChartRendererFailed, got %A" other
        }

        // ── disclosure discipline ────────────────────────────────────

        test "the gated bundle runs the same FactExport door the render path runs" {
            let gate =
                RecordingGate(Map.ofList [ "fact-restricted", FactNotDisclosable "restricted-policy" ])

            let bundle =
                NarrativeExportBundle.createWithDisclosureGate
                    defaultWording
                    (ToolUp.Platform.Compose.CitationDisclosure.ofFactGate gate)
                    "principal-650"
                    svgRenderer
                    (TestScope.resolved "scope-650")
                    factDocument
                |> Async.RunSynchronously

            Expect.equal gate.Surfaces [ FactExport ] "checked once, at the export surface — not a bundle-specific door"

            Expect.contains
                (metricValues bundle.Document)
                (NarrativeFacts.notDisclosableMarker "restricted-policy")
                "the denied value is redacted in the bundle's own document"

            Expect.isTrue
                (bundle.Document.Sections
                 |> List.exists (fun section -> section.Id = "withheld-values"))
                "and the withheld-values note travels with it"

            Expect.equal (bundle.Charts |> Map.toList |> List.map fst) [ "chart:0" ] "the pairing survives the door"

            Expect.equal
                (ChartExportBundle.blocks bundle.Document |> List.map _.Key)
                (bundle.Charts |> Map.toList |> List.map fst)
                "and the keys index the DISCLOSED document, which is the one the bundle carries"
        }

        test "a chart bound to a withheld reference carries and draws none of its values" {
            // The bundle hands its caller the document and a picture of every
            // chart in it, so a value is refused only when it is in neither. A
            // point names no reference, so one refusal withholds the series.
            let chartCiting (points: (string * float) list) (references: string) =
                Component(
                    "chart",
                    propsOf (NarrativeFromData.chart NarrativeFromData.Line (Some "Revenue") points)
                    |> Map.add NarrativeFacts.FactRefsProp references
                )

            let document =
                documentOf [
                    sectionOf "figures" [
                        chartCiting [ "Jan", 4417.0; "Feb", 5528.0 ] "fact-open,fact-restricted"
                        Card {
                            Heading = None
                            Image = None
                            Body = [ chartCiting [ "Mar", 6639.0 ] "fact-restricted" ]
                        }
                        chartCiting [ "Apr", 7741.0 ] "fact-open"
                    ]
                ]

            let drawn = ResizeArray<Map<string, string>>()

            let renderer = {
                svgRenderer with
                    Render =
                        fun props ->
                            drawn.Add props
                            svgRenderer.Render props
            }

            let gate =
                RecordingGate(
                    Map.ofList [
                        "fact-restricted", FactNotDisclosable "restricted-policy"
                        "fact-open", FactDisclosable
                    ]
                )

            let bundle =
                NarrativeExportBundle.createWithDisclosureGate
                    defaultWording
                    (ToolUp.Platform.Compose.CitationDisclosure.ofFactGate gate)
                    "principal-650"
                    renderer
                    (TestScope.resolved "scope-650")
                    document
                |> Async.RunSynchronously

            let carried =
                ChartExportBundle.blocks bundle.Document
                |> List.map _.Props
                |> List.append (List.ofSeq drawn)
                |> List.collect Map.toList
                |> List.map (fun (key, value) -> $"{key}: {value}")
                |> String.concat "\n"

            for value in [ "4417"; "5528"; "6639" ] do
                Expect.isFalse (carried.Contains value) $"the withheld value {value} is in no part of the bundle"

            Expect.stringContains carried "7741" "a chart whose references are all cleared keeps its values"

            Expect.equal
                (bundle.Charts |> Map.toList |> List.map fst)
                [ "chart:2" ]
                "only the cleared chart is drawn, under the key of its place in the document"

            Expect.equal
                (bundle.Gaps |> List.map (fun gap -> gap.Key, gap.Refusal))
                [ "chart:0", ChartBlockHasNoSeries; "chart:1", ChartBlockHasNoSeries ]
                "each withheld chart is a named gap"

            for block in ChartExportBundle.blocks bundle.Document |> List.truncate 2 do
                Expect.equal
                    (block.Props.TryFind NarrativeFacts.WithheldProp)
                    (Some(NarrativeFacts.notDisclosableMarker "restricted-policy"))
                    $"{block.Key} says why it has none"
        }

        test "a gate that permits everything leaves the document unchanged" {
            // The falsifier for the case above — and GP 11 from the
            // disclosure side: a deployment whose facts are all
            // disclosable gets the ungated bundle exactly.
            let gate = RecordingGate(Map.ofList [ "fact-restricted", FactDisclosable ])

            let gated =
                NarrativeExportBundle.createWithDisclosureGate
                    defaultWording
                    (ToolUp.Platform.Compose.CitationDisclosure.ofFactGate gate)
                    "principal-650"
                    svgRenderer
                    (TestScope.resolved "scope-650")
                    factDocument
                |> Async.RunSynchronously

            Expect.equal
                gated
                (ChartExportBundle.ofDocument svgRenderer factDocument)
                "an all-disclosable document bundles identically"
        }

        test "with no gate, the bundle withholds every citation" {
            // Nothing can clear a citation for export with no gate composed,
            // so the bundle carries no cited figure, as every other door.
            let bundle =
                NarrativeExportBundle.create defaultWording svgRenderer factDocument
                |> Async.RunSynchronously

            Expect.isFalse
                (metricValues bundle.Document |> List.contains "1200000")
                "the cited figure is not in the bundle"

            Expect.contains
                (metricValues bundle.Document)
                (NarrativeFacts.notDisclosableMarker FactDisclosureVerdict.NoDisclosureGateRef)
                "it is withheld under the marker every door names"

            Expect.isTrue
                (bundle.Document.Sections
                 |> List.exists (fun section -> section.Id = "withheld-values"))
                "and the withheld-values note travels with it"
        }

        test "with no gate, a document citing nothing bundles unchanged" {
            let plain = bundleDocument

            let bundle =
                NarrativeExportBundle.create defaultWording svgRenderer plain
                |> Async.RunSynchronously

            Expect.equal
                bundle
                (ChartExportBundle.ofDocument svgRenderer plain)
                "nothing cited, nothing withheld, nothing appended"
        }

        // ── every citation kind ──────────────────────────────────────

        for kind, citation in CitationGates.nonFactKinds do
            let reference = NarrativeFacts.CitationRef.render citation

            test $"a {kind} the gate refuses the caller is withheld from the bundle" {
                let gate = CitationGates.admitting (Set.singleton "principal-650")

                let bundle =
                    NarrativeExportBundle.createWithDisclosureGate
                        defaultWording
                        gate
                        "principal-other"
                        svgRenderer
                        (TestScope.resolved "scope-650")
                        (citingDocument [ "7321", reference ])
                    |> Async.RunSynchronously

                Expect.isFalse (metricValues bundle.Document |> List.contains "7321") $"the {kind} is withheld"

                Expect.contains
                    (metricValues bundle.Document)
                    (NarrativeFacts.notDisclosableMarker CitationGates.RestrictedPolicy)
                    "under the gate's policy"

                Expect.equal
                    (gate.Asked |> List.map (fun q -> q.Surface, q.Citations))
                    [ FactExport, [ citation ] ]
                    "judged once, at the export surface"
            }

            test $"a {kind} the gate admits the caller to is served in the bundle" {
                let gate = CitationGates.admitting (Set.singleton "principal-650")
                let document = citingDocument [ "7321", reference ]

                let bundle =
                    NarrativeExportBundle.createWithDisclosureGate
                        defaultWording
                        gate
                        "principal-650"
                        svgRenderer
                        (TestScope.resolved "scope-650")
                        document
                    |> Async.RunSynchronously

                Expect.equal
                    bundle
                    (ChartExportBundle.ofDocument svgRenderer document)
                    $"the {kind} is served unchanged"
            }

        test "a kind no resolver is composed for is withheld from the bundle" {
            // The fact tier's own citation gate, with no kind composed beside it.
            let gate =
                CitationDoorFixtures.factTierGate
                    (CitationDoorFixtures.presetFacts (Map.ofList [ "fact-open", FactDisclosable ]))
                    []

            for kind, citation in CitationGates.nonFactKinds do
                let bundle =
                    NarrativeExportBundle.createWithDisclosureGate
                        defaultWording
                        gate
                        "principal-650"
                        svgRenderer
                        (TestScope.resolved "scope-650")
                        (citingDocument [ "7321", NarrativeFacts.CitationRef.render citation; "1200000", "fact-open" ])
                    |> Async.RunSynchronously

                Expect.isFalse (metricValues bundle.Document |> List.contains "7321") $"the {kind} is withheld"
                Expect.contains (metricValues bundle.Document) "1200000" "the Fact the gate clears is served"
        }

        test "a citation the gate gives no verdict for is withheld from the bundle" {
            let gate =
                CitationGates.answeringOnly (Set.singleton (NarrativeFacts.CitationRef.Fact "fact-answered"))

            let bundle =
                NarrativeExportBundle.createWithDisclosureGate
                    defaultWording
                    gate
                    "principal-650"
                    svgRenderer
                    (TestScope.resolved "scope-650")
                    (citingDocument [ "1111", "fact-answered"; "2222", "fact-unanswered" ])
                |> Async.RunSynchronously

            Expect.contains (metricValues bundle.Document) "1111" "the citation the gate cleared is served"
            Expect.isFalse (metricValues bundle.Document |> List.contains "2222") "the unanswered one is withheld"
        }
    ]