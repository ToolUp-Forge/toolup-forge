// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.NarrativeChartsTests

open System.Globalization
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml.Linq
open Expecto
open Giraffe.ViewEngine
open ToolUp.InterPlatform
open ToolUp.Reporting
open ToolUp.Platform.Narrative
open ToolUp.PublicRendering
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.InProcess.DeckExportSeamTests

// ─── Phase 94 — Narrative chart projector + inline-SVG renderer ──────
//
// The projector (NarrativeFromData.chart) emits a Component("chart", …)
// block; the renderer (NarrativeCharts.renderChart) turns it into
// deterministic inline SVG. Coverage: prop encoding, per-kind SVG marks,
// byte-stable determinism, empty-data degradation, the chartTable data
// fallback, and the end-to-end render through the component registry.
//
// ─── Phase 649 — the binding props ───────────────────────────────────
//
// A chart block declares WHICH governed results it visualises, through
// two optional props. Three things are worth pinning and one of them is
// the absence: an unbound chart must emit exactly the pre-649 bag, or
// every document that never opts in changes shape (GP 11). The other two
// are that a declared binding survives the wire — additive props ride the
// existing `Map<string, string>` serialisation, which is a claim about
// the codec and so is verified rather than assumed — and that it changes
// no drawn byte, because a binding is a claim a reader resolves, not a
// mark on the canvas.

let private norm (s: string) = s.Replace("\r\n", "\n")

let private docWith (elements: NarrativeElement list) : NarrativeDocument = {
    Title = "T"
    Subtitle = None
    Sections = [
        {
            Id = "s"
            Heading = "H"
            Subheading = None
            Elements = elements
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private series = [ "Jan", 10.0; "Feb", 20.0; "Mar", 15.0 ]

let private jsonOptions = PlatformJson.options

let private binding: NarrativeFromData.ChartBinding = {
    ArtifactKey = Some "result-8f2c"
    DatasetVintage = Some "dataset-v17"
}

let private propsOf (el: NarrativeElement) =
    match el with
    | Component("chart", props) -> props
    | other -> failtestf "expected a chart Component, got %A" other

let private renderProps (el: NarrativeElement) =
    match el with
    | Component("chart", props) -> RenderView.AsString.htmlNode (NarrativeCharts.renderChart props)
    | other -> failtestf "expected a chart Component, got %A" other

type private Bar = {
    X: float
    Y: float
    Width: float
    Height: float
} with

    member bar.Right = bar.X + bar.Width
    member bar.Bottom = bar.Y + bar.Height

let private bar x y width height = {
    X = x
    Y = y
    Width = width
    Height = height
}

let private number (s: string) =
    System.Double.Parse(s, CultureInfo.InvariantCulture)

let private renderValues kind (values: float list) =
    values
    |> List.mapi (fun i v -> sprintf "P%d" i, v)
    |> NarrativeFromData.chart kind None
    |> renderProps

/// The drawn bars, read back from the rendered bytes in document order.
let private barsOf (values: float list) : Bar list =
    let html = renderValues NarrativeFromData.Bar values

    let bars =
        Regex.Matches(
            html,
            "<rect class=\"tu-chart__bar\" x=\"([^\"]+)\" y=\"([^\"]+)\" width=\"([^\"]+)\" height=\"([^\"]+)\""
        )
        |> Seq.map (fun m ->
            bar
                (number m.Groups[1].Value)
                (number m.Groups[2].Value)
                (number m.Groups[3].Value)
                (number m.Groups[4].Value))
        |> List.ofSeq

    Expect.equal (List.length bars) (List.length values) "one bar per point"
    bars

/// The y of the axis line, which a bar chart draws at its zero.
let private axisOf (values: float list) : float =
    let html = renderValues NarrativeFromData.Bar values
    let m = Regex.Match(html, "tu-chart__axis\" x1=\"[^\"]+\" y1=\"([^\"]+)\"")
    Expect.isTrue m.Success "the axis line is drawn"
    number m.Groups[1].Value

let private close (actual: float) (expected: float) message =
    Expect.floatClose { absolute = 0.001; relative = 0.0 } actual expected message

let private expectInsideCanvas (bars: Bar list) =
    for b in bars do
        Expect.isTrue
            (b.X >= 0.0 && b.Y >= 0.0 && b.Right <= 320.0 && b.Bottom <= 160.0)
            (sprintf "%A lies wholly inside the 320 by 160 view box" b)

/// The SVG children of an element with one local name.
let private childrenOf (name: string) (parent: XElement) =
    parent.Elements(svgNs + name) |> List.ofSeq

/// A chart artefact made by the wiring the reporting guide documents.
let private artifactBytes (kind: string) (title: string option) (points: (string * float) list) : byte[] =
    (ChartArtifact.render svgRenderer {
        Kind = kind
        Title = title
        Points = points |> List.map (fun (label, value) -> { Label = label; Value = value })
        Binding = {
            ArtifactKey = None
            DatasetVintage = None
        }
    })
        .Content

let tests =
    testList "Phase 94 Narrative charts" [

        test "chart projector emits a Component carrying kind + encoded points" {
            match NarrativeFromData.chart NarrativeFromData.Bar (Some "Revenue") series with
            | Component("chart", props) ->
                Expect.equal (props.TryFind "chart.kind") (Some "bar") "kind encoded"
                Expect.equal (props.TryFind "chart.title") (Some "Revenue") "title encoded"
                Expect.equal (props.TryFind "chart.points") (Some "Jan=10;Feb=20;Mar=15") "points encoded label=value;…"
            | other -> failtestf "expected a chart Component, got %A" other
        }

        test "line chart renders deterministic inline SVG (byte-identical across runs)" {
            let el = NarrativeFromData.chart NarrativeFromData.Line (Some "Revenue") series
            let h1 = norm (renderProps el)
            let h2 = norm (renderProps el)
            Expect.equal h1 h2 "two renders are byte-identical (prerender-safe)"
            Expect.stringContains h1 "<svg" "emits inline svg"
            Expect.stringContains h1 "viewBox=\"0 0 320.0 160.0\"" "fixed viewBox"
            Expect.stringContains h1 "tu-chart__line" "line mark + class hook"
            Expect.stringContains h1 "Revenue" "caption rendered"
            Expect.isFalse (h1.Contains "<script") "no JavaScript"
        }

        test "bar chart renders rect marks; area chart renders a polygon" {
            let bar = renderProps (NarrativeFromData.chart NarrativeFromData.Bar None series)
            let area = renderProps (NarrativeFromData.chart NarrativeFromData.Area None series)
            Expect.stringContains bar "tu-chart__bar" "bar marks"
            Expect.stringContains bar "<rect" "bar uses rects"
            Expect.stringContains area "tu-chart__area" "area mark"
            Expect.stringContains area "polygon" "area uses a closed polygon"
        }

        test "empty data degrades to a labelled placeholder, not a broken SVG" {
            let html =
                renderProps (NarrativeFromData.chart NarrativeFromData.Line (Some "Empty") [])

            Expect.stringContains html "No chart data." "empty-state text"
            Expect.isFalse (html.Contains "<svg") "no svg emitted for empty data"
        }

        test "sparkline is a captionless line chart" {
            match NarrativeFromData.sparkline series with
            | Component("chart", props) ->
                Expect.equal (props.TryFind "chart.kind") (Some "line") "line kind"
                Expect.isNone (props.TryFind "chart.title") "no caption"
            | other -> failtestf "expected a chart Component, got %A" other
        }

        test "chartTable gives a data-fidelity Table fallback" {
            match NarrativeFromData.chartTable "Month" "Revenue" series with
            | Table(cols, rows) ->
                Expect.equal (List.map fst cols) [ "Month"; "Revenue" ] "labelled columns"
                Expect.equal (List.length rows) 3 "one row per point"
                Expect.equal rows[0] [ [ Text "Jan" ]; [ Text "10" ] ] "label + value cell"
            | other -> failtestf "expected a Table, got %A" other
        }

        test "end-to-end: a chart renders through the component registry in a document" {
            let doc =
                docWith [ NarrativeFromData.chart NarrativeFromData.Line (Some "Trend") series ]

            let options = NarrativeLayout.richRenderOptions Set.empty NarrativeCharts.registry
            let html = NarrativeHtml.renderWith options doc
            Expect.stringContains html "tu-chart__line" "chart SVG rendered into the document body"
            Expect.stringContains html "Trend" "caption present"
        }

        test "an unregistered chart renderer degrades to the safe placeholder" {
            // No chart renderer registered → SDK placeholder, not a crash.
            let doc = docWith [ NarrativeFromData.chart NarrativeFromData.Line None series ]
            let html = NarrativeHtml.render doc
            Expect.isFalse (html.Contains "tu-chart__line") "no SVG without the registry"
            Expect.stringContains html "narrative-component--unresolved" "safe placeholder fires"
        }

        // ─── Phase 649 — binding props ───────────────────────────────

        test "an unbound chart emits exactly the pre-binding prop bag" {
            // The byte-stability pin. Stated as the WHOLE key set rather
            // than as "the binding keys are absent", so a future prop
            // added without a decision fails here too.
            let props =
                propsOf (NarrativeFromData.chart NarrativeFromData.Bar (Some "Revenue") series)

            Expect.equal
                (props |> Map.toList |> List.map fst)
                [ "chart.kind"; "chart.points"; "chart.title" ]
                "three keys, exactly as before Phase 649"

            Expect.equal
                (NarrativeFromData.chartWith NarrativeFromData.noBinding NarrativeFromData.Bar (Some "Revenue") series)
                (NarrativeFromData.chart NarrativeFromData.Bar (Some "Revenue") series)
                "chartWith noBinding is the unbound projector"
        }

        test "a bound chart declares its binding as props, recoverable by any reader" {
            let props =
                propsOf (NarrativeFromData.chartWith binding NarrativeFromData.Bar (Some "Revenue") series)

            Expect.equal (props.TryFind "chart.artifactKey") (Some "result-8f2c") "artifact key declared"
            Expect.equal (props.TryFind "chart.datasetVintage") (Some "dataset-v17") "dataset vintage declared"
            Expect.equal (props.TryFind "chart.kind") (Some "bar") "the pre-existing props are untouched"
            Expect.equal (NarrativeFromData.chartBinding props) binding "the reader recovers what was declared"
        }

        test "a half binding declares only the member it has" {
            // Half a binding is a legitimate state to DECLARE (a policy
            // that requires both is the consumer's, not the projector's);
            // what must not happen is an empty prop standing in for the
            // missing member, which would read as "bound to nothing".
            let keyOnly: NarrativeFromData.ChartBinding = {
                ArtifactKey = Some "result-8f2c"
                DatasetVintage = None
            }

            let props =
                propsOf (NarrativeFromData.chartWith keyOnly NarrativeFromData.Line None series)

            Expect.equal (props.TryFind "chart.artifactKey") (Some "result-8f2c") "the declared half rides"
            Expect.isNone (props.TryFind "chart.datasetVintage") "the absent half emits no prop at all"
            Expect.equal (NarrativeFromData.chartBinding props) keyOnly "and reads back as the same half"
        }

        test "a chart block with no binding props reads back as unbound" {
            let props = propsOf (NarrativeFromData.chart NarrativeFromData.Line None series)

            Expect.equal
                (NarrativeFromData.chartBinding props)
                NarrativeFromData.noBinding
                "absent props are 'declares no binding', not 'unknown'"
        }

        test "the binding survives the narrative wire round-trip" {
            // Additive props ride the existing Map<string, string>
            // serialisation — the claim the phase makes about the codec,
            // verified against the codec rather than assumed.
            let doc =
                docWith [
                    NarrativeFromData.chartWith binding NarrativeFromData.Bar (Some "Revenue") series
                ]

            let json = JsonSerializer.Serialize(doc, jsonOptions)
            let back = JsonSerializer.Deserialize<NarrativeDocument>(json, jsonOptions)
            Expect.equal back doc "the bound document round-trips to an equal value"

            match back.Sections[0].Elements with
            | [ Component("chart", props) ] ->
                Expect.equal (NarrativeFromData.chartBinding props) binding "the binding is recoverable after the wire"
            | other -> failtestf "expected one chart Component, got %A" other
        }

        test "an unbound chart round-trips unchanged too" {
            let doc = docWith [ NarrativeFromData.chart NarrativeFromData.Line None series ]
            let json = JsonSerializer.Serialize(doc, jsonOptions)
            let back = JsonSerializer.Deserialize<NarrativeDocument>(json, jsonOptions)
            Expect.equal back doc "the unbound document round-trips to an equal value"

            Expect.isFalse (json.Contains "chart.artifactKey") "no binding key reaches the wire when none was declared"
        }

        test "declaring a binding changes no drawn byte" {
            // The renderer reads three keys and draws from those; a
            // binding is a claim a reader resolves, not a mark. So a
            // published page is byte-identical whether or not the block
            // says where its numbers came from.
            let unbound =
                renderProps (NarrativeFromData.chart NarrativeFromData.Bar (Some "Revenue") series)

            let bound =
                renderProps (NarrativeFromData.chartWith binding NarrativeFromData.Bar (Some "Revenue") series)

            Expect.equal (norm bound) (norm unbound) "the SVG is unchanged by the declaration"
        }

        // ─── Bars: whole, in a band each, measured from zero ─────────

        for values in [ [ 10.0; 20.0 ]; [ 1.0; 2.0; 3.0; 4.0; 5.0 ] ] do
            test (sprintf "every one of %d bars lies wholly inside the view box, clear of the next" values.Length) {
                let bars = barsOf values
                expectInsideCanvas bars

                for left, right in List.pairwise bars do
                    Expect.isLessThan left.Right right.X "neighbouring bars do not touch"
            }

            test (sprintf "every one of %d non-zero values has a bar with a height" values.Length) {
                for b in barsOf values do
                    Expect.isGreaterThan b.Height 0.0 "a non-zero value is drawn"
            }

        test "two values in the ratio two to one have heights in that ratio" {
            let bars = barsOf [ 10.0; 20.0 ]
            close bars[1].Height (2.0 * bars[0].Height) "20 is drawn twice as high as 10"
        }

        test "a value too small for the scale still draws the smallest height" {
            let bars = barsOf [ 1.0; -1.0; 1_000_000.0 ]
            expectInsideCanvas bars
            close bars[0].Height 0.1 "the smallest height a coordinate can state"
            close bars[1].Height 0.1 "below zero too"
        }

        test "a single bar is centred and takes the whole plot height" {
            Expect.equal (barsOf [ 5.0 ]) [ bar 71.2 12.0 177.6 136.0 ] "one band, full height"
        }

        test "mixed signs share a zero inside the plot: positives stand on it, negatives hang below it" {
            let values = [ 10.0; -5.0; 0.0 ]
            let zero = axisOf values
            let bars = barsOf values
            expectInsideCanvas bars
            close zero 102.7 "two thirds of the way down the plot"
            close bars[0].Bottom zero "the positive bar stands on zero"
            close bars[1].Y zero "the negative bar hangs from zero"
            Expect.isGreaterThan bars[1].Height 0.0 "the negative bar has a height"
            // Each height is rounded to one decimal on its own.
            Expect.floatClose
                { absolute = 0.11; relative = 0.0 }
                bars[0].Height
                (2.0 * bars[1].Height)
                "10 is drawn twice as long as -5"

            close bars[2].Height 0.0 "zero has no height"
        }

        test "all-negative values hang from a zero at the top of the plot" {
            let values = [ -10.0; -20.0 ]
            let bars = barsOf values
            expectInsideCanvas bars
            close (axisOf values) 12.0 "zero is the top of the plot"

            for b in bars do
                close b.Y 12.0 "every bar starts at zero"

            close bars[0].Height 68.0 "-10"
            close bars[1].Height 136.0 "-20 reaches the bottom of the plot"
        }

        test "all-zero values draw bars of no height on an axis at the bottom of the plot" {
            let values = [ 0.0; 0.0 ]
            close (axisOf values) 148.0 "zero is the bottom of the plot"

            for b in barsOf values do
                close b.Height 0.0 "nothing to show"
                close b.Y 148.0 "on the axis"
        }

        test "line, area, bar and empty charts keep their exact page bytes" {
            let expected kind axisY marks =
                sprintf
                    "<figure class=\"tu-chart tu-chart--%s\"><svg class=\"tu-chart__svg tu-chart__svg--%s\" viewBox=\"0 0 320.0 160.0\" role=\"img\" preserveAspectRatio=\"none\"><line class=\"tu-chart__axis\" x1=\"12.0\" y1=\"%s\" x2=\"308.0\" y2=\"%s\" stroke=\"currentColor\"></line>%s</svg><figcaption class=\"tu-chart__caption\">Revenue</figcaption></figure>"
                    kind
                    kind
                    axisY
                    axisY
                    marks

            let polyline =
                "<polyline class=\"tu-chart__line\" points=\"12.0,148.0 160.0,12.0 308.0,80.0\" fill=\"none\" stroke=\"currentColor\"></polyline>"

            let polygon =
                "<polygon class=\"tu-chart__area\" points=\"12.0,148.0 160.0,12.0 308.0,80.0 308.0,148.0 12.0,148.0\" fill=\"currentColor\"></polygon>"

            let rects =
                "<rect class=\"tu-chart__bar\" x=\"31.7\" y=\"80.0\" width=\"59.2\" height=\"68.0\" fill=\"currentColor\"></rect><rect class=\"tu-chart__bar\" x=\"130.4\" y=\"12.0\" width=\"59.2\" height=\"136.0\" fill=\"currentColor\"></rect><rect class=\"tu-chart__bar\" x=\"229.1\" y=\"46.0\" width=\"59.2\" height=\"102.0\" fill=\"currentColor\"></rect>"

            let page kind points =
                renderProps (NarrativeFromData.chart kind (Some "Revenue") points)

            Expect.equal (page NarrativeFromData.Line series) (expected "line" "148.0" polyline) "line bytes"

            Expect.equal
                (page NarrativeFromData.Area series)
                (expected "area" "148.0" (polygon + polyline))
                "area bytes"

            Expect.equal (page NarrativeFromData.Bar series) (expected "bar" "148.0" rects) "bar bytes"

            Expect.equal
                (page NarrativeFromData.Bar [])
                "<figure class=\"tu-chart tu-chart--empty\"><figcaption class=\"tu-chart__caption\">Revenue</figcaption>No chart data.</figure>"
                "empty bytes"
        }

        // ─── The chart as a file of its own ──────────────────────────

        for kind, mark in [ "line", "polyline"; "area", "polygon"; "bar", "rect" ] do
            test (sprintf "the artefact of a chart of kind %s is an SVG document with its title inside" kind) {
                let root = svgRoot (artifactBytes kind (Some "Revenue") series)
                Expect.equal (childrenOf "title" root |> List.map _.Value) [ "Revenue" ] "one title, in the root"
                Expect.isNonEmpty (childrenOf mark root) "the marks are SVG elements too"
            }

            test (sprintf "the artefact of a chart of kind %s carries exactly the marks the page draws" kind) {
                let marks =
                    let page =
                        NarrativeCharts.renderChart (Map [ "chart.kind", kind; "chart.points", "Jan=10;Feb=20;Mar=15" ])
                        |> RenderView.AsString.htmlNode

                    Regex.Match(page, "<svg[^>]*>(.+)</svg>").Groups[1].Value

                Expect.isNotEmpty marks "fixture precondition: the page draws marks"

                let document = Encoding.UTF8.GetString(artifactBytes kind None series)
                svgRoot (Encoding.UTF8.GetBytes document) |> ignore
                Expect.stringEnds document (">" + marks + "</svg>") "the same marks, and nothing drawn beside them"
            }

        test "a chart artefact states its own size and ink, which no page supplies" {
            let root = svgRoot (artifactBytes "line" None series)

            let attribute name =
                root.Attribute(XName.Get name) |> Option.ofObj |> Option.map _.Value

            Expect.equal (attribute "width") (Some "320.0") "a width"
            Expect.equal (attribute "height") (Some "160.0") "a height"
            Expect.equal (attribute "viewBox") (Some "0 0 320.0 160.0") "the page's canvas"
            Expect.equal (attribute "color") (Some "#000000") "the colour currentColor resolves to"
            Expect.isEmpty (childrenOf "title" root) "an untitled chart declares no title"
        }

        test "a chart with nothing to draw is still an SVG document, and says so" {
            let empty = [
                "no points", artifactBytes "bar" (Some "Revenue") []
                "malformed points",
                svgRenderer.Render(
                    Map [
                        "chart.kind", "bar"
                        "chart.title", "Revenue"
                        "chart.points", "=1;Jan;Feb=x"
                    ]
                )
                "no points prop", svgRenderer.Render(Map [ "chart.title", "Revenue" ])
            ]

            for case, bytes in empty do
                let root = svgRoot bytes
                Expect.equal (childrenOf "title" root |> List.map _.Value) [ "Revenue" ] (case + ": titled")
                Expect.equal (childrenOf "text" root |> List.map _.Value) [ "No chart data." ] (case + ": says so")
        }

        test "a chart whose series was withheld says why in the marks' place" {
            let cited =
                propsOf (NarrativeFromData.chart NarrativeFromData.Bar (Some "Revenue") series)
                |> Map.add NarrativeFacts.FactRefsProp "f1"

            match NarrativeFacts.redactElement (Map.ofList [ "f1", "Internal" ]) (Component("chart", cited)) with
            | Component("chart", props) ->
                let marker = NarrativeFacts.notDisclosableMarker "Internal"

                Expect.equal
                    (norm (RenderView.AsString.htmlNode (NarrativeCharts.renderChart props)))
                    $"<figure class=\"tu-chart tu-chart--empty\"><figcaption class=\"tu-chart__caption\">Revenue</figcaption>{marker}</figure>"
                    "the page form: the title and the marker"

                let root = svgRoot (Encoding.UTF8.GetBytes(NarrativeCharts.renderSvgDocument props))
                Expect.equal (childrenOf "title" root |> List.map _.Value) [ "Revenue" ] "the document form: titled"
                Expect.equal (childrenOf "text" root |> List.map _.Value) [ marker ] "and it says why"
            | other -> failtestf "expected a chart, got %A" other
        }

        test "the props a redacted chart keeps are the grammar's kind and title" {
            let spec: ChartArtifactSpec = {
                Kind = "bar"
                Title = Some "Revenue"
                Points = [ { Label = "Jan"; Value = 10.0 } ]
                Binding = {
                    ArtifactKey = Some "result-1"
                    DatasetVintage = Some "sales@4"
                }
            }

            let whole = ChartArtifact.props spec |> Map.add NarrativeFacts.FactRefsProp "f1"

            match NarrativeFacts.redactElement (Map.ofList [ "f1", "Internal" ]) (Component("chart", whole)) with
            | Component(_, props) ->
                Expect.equal
                    props
                    (ChartArtifact.props {
                        spec with
                            Points = []
                            Binding = {
                                ArtifactKey = None
                                DatasetVintage = None
                            }
                     }
                     |> Map.remove ChartArtifact.PointsProp
                     |> Map.add NarrativeFacts.WithheldProp (NarrativeFacts.notDisclosableMarker "Internal"))
                    "read from the grammar's own projection, so a renamed key fails here"
            | other -> failtestf "expected a chart, got %A" other
        }

        // ─── Values that are not finite ──────────────────────────────

        for kind, mark, drawn in [ "line", "<polyline", 1; "area", "<polygon", 1; "bar", "<rect", 3 ] do
            test (sprintf "a chart of kind %s drops the points that are not finite and draws the rest" kind) {
                let forms points =
                    let props = Map [ "chart.kind", kind; "chart.points", points ]

                    [
                        "page", RenderView.AsString.htmlNode (NarrativeCharts.renderChart props)
                        "document", NarrativeCharts.renderSvgDocument props
                    ]

                // 1e999 is a well-formed number too large for a float, so it
                // parses to an infinity.
                let mixed = forms "A=10;B=NaN;C=20;D=Infinity;E=-Infinity;F=1e999;G=15"

                for form, markup in mixed do
                    Expect.isFalse (markup.Contains "NaN") (form + ": no NaN reaches the markup")
                    Expect.isFalse (markup.Contains "Infinity") (form + ": no infinity reaches the markup")
                    Expect.equal (Regex.Matches(markup, mark).Count) drawn (form + ": the finite points still draw")

                Expect.equal mixed (forms "A=10;C=20;G=15") "exactly the chart of the finite points"
            }

            test (sprintf "a chart of kind %s with only points that are not finite is drawn as an empty one" kind) {
                let props points =
                    Map [ "chart.kind", kind; "chart.title", "Revenue"; "chart.points", points ]

                let nonFinite, empty = props "A=NaN;B=Infinity;C=-Infinity", props ""

                Expect.equal
                    (RenderView.AsString.htmlNode (NarrativeCharts.renderChart nonFinite))
                    (RenderView.AsString.htmlNode (NarrativeCharts.renderChart empty))
                    "the page form of empty data"

                let document = NarrativeCharts.renderSvgDocument nonFinite
                Expect.equal document (NarrativeCharts.renderSvgDocument empty) "the document form of empty data"
                Expect.stringContains document "No chart data." "which says so"
            }

        // ─── Finite values near the largest a float holds ────────────

        // Each series is drawn again with its huge values brought down to an
        // ordinary size. The proportions are the same, so the bytes must be.
        let hugeSeries = [
            "a range wider than a float holds", "A=1.7e308;B=-1.7e308;C=0", "A=1.7;B=-1.7;C=0"
            "one huge value beside ordinary ones", "A=10;B=1.7e308;C=-5", "A=10;B=1.7e30;C=-5"
            "one huge negative value beside ordinary ones", "A=10;B=-1.7e308;C=-5", "A=10;B=-1.7e30;C=-5"
            "a huge value beside the smallest one", "A=1.7e308;B=5e-324;C=-5e-324", "A=1.7;B=5e-324;C=-5e-324"
        ]

        for kind in [ "line"; "area"; "bar" ] do
            for case, points, ordinary in hugeSeries do
                test (sprintf "a chart of kind %s over %s is drawn to scale" kind case) {
                    let forms points =
                        let props = Map [ "chart.kind", kind; "chart.points", points ]

                        [
                            "page", RenderView.AsString.htmlNode (NarrativeCharts.renderChart props)
                            "document", NarrativeCharts.renderSvgDocument props
                        ]

                    let drawn = forms points

                    for form, markup in drawn do
                        Expect.isFalse (markup.Contains "NaN") (form + ": no NaN reaches the markup")
                        Expect.isFalse (markup.Contains "Infinity") (form + ": no infinity reaches the markup")

                    Expect.equal drawn (forms ordinary) "the chart of the same proportions at an ordinary size"
                }

        test "a title no XML file may carry as written still gives an SVG document" {
            let loneSurrogate = System.String(char 0xD800, 1)
            let title = "A < B & \"C\" \u0001\uFFFF é \U0001F600" + loneSurrogate
            let root = svgRoot (artifactBytes "line" (Some title) series)

            Expect.equal
                (childrenOf "title" root |> List.map _.Value)
                [ "A < B & \"C\" \uFFFD\uFFFD é \U0001F600\uFFFD" ]
                "markup is escaped, and a character XML forbids is replaced"
        }

        test "a peer view of several series is one SVG document holding a chart for each" {
            let bag name : PeerViewSeries = {
                Name = name
                Points = [ { Label = "w1"; Value = 1.0 }; { Label = "w2"; Value = 2.0 } ]
            }

            let root =
                [ bag "spend"; bag "clicks" ]
                |> List.map (PeerView.chartProps "line")
                |> peerSvgRenderer.Render
                |> svgRoot

            let charts = root.Descendants(svgNs + "svg") |> List.ofSeq

            Expect.equal
                (charts |> List.collect (childrenOf "title") |> List.map _.Value)
                [ "spend"; "clicks" ]
                "each series is a titled chart, in request order"

            Expect.equal
                (childrenOf "g" root |> List.collect (childrenOf "text") |> List.map _.Value)
                [ "spend"; "clicks" ]
                "and its name is drawn"
        }
    ]