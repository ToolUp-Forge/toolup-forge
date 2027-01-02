// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Deterministic server-side inline-SVG chart renderer.
///
/// The render half of the chart projector: a pure `props -> XmlNode`
/// renderer for the `Component("chart", …)` blocks that
/// [`NarrativeFromData.chart`](NarrativeFromData.fs) emits. It is
/// registered into a `NarrativeLayout.ComponentRegistry` (the sanctioned
/// Narrative type-erasure seam from Phase 87 — no `NarrativeElement` DU
/// fork) and produces inline SVG with **no JavaScript**, so a chart
/// prerenders and hydrates byte-identically (the prerender-determinism
/// rule) and carries no charting-vendor dependency (GP 2).
///
/// Wiring (consumer side):
///
/// ```fsharp
/// open ToolUp.PublicRendering
///
/// let layout =
///     NarrativeLayout.renderBodyWith Set.empty NarrativeCharts.registry
/// // or merge NarrativeCharts.registry into a larger component registry
/// ```
///
/// The registry draws a chart into a page. A chart that leaves the page as a
/// file is `NarrativeCharts.renderSvgDocument`, which draws the same marks.
///
/// The on-the-wire prop format (mirrored by `NarrativeFromData.chart`):
///   - `"chart.kind"`   — `"line"` | `"bar"` | `"area"` (default `"line"`)
///   - `"chart.title"`  — optional visible caption
///   - `"chart.points"` — `"label=value;label=value;…"`, value parsed as
///                        an `InvariantCulture` float; malformed points,
///                        and values that are not finite, are skipped.
///                        Labels must not contain `;` or `=`.
///
/// A block may declare further props — the optional binding props
/// (`"chart.artifactKey"` / `"chart.datasetVintage"`) are the shipped
/// case. This renderer reads the three keys above and, where there are no
/// points, the `"withheld"` prop redaction leaves; it draws nothing from
/// the rest, deliberately: a binding is a claim a reader resolves, not a
/// mark on the canvas, so declaring one leaves the SVG byte-identical.
namespace ToolUp.PublicRendering

open System
open System.Globalization
open System.Xml
open Giraffe.ViewEngine
open ToolUp.Platform.Narrative

module NarrativeCharts =

    let private inv = CultureInfo.InvariantCulture

    /// Component block name this renderer claims.
    [<Literal>]
    let ComponentName = "chart"

    [<Literal>]
    let private KeyKind = "chart.kind"

    [<Literal>]
    let private KeyTitle = "chart.title"

    [<Literal>]
    let private KeyPoints = "chart.points"

    /// Decode `"label=value;…"` into ordered `(label, value)` points,
    /// skipping malformed entries and values that are not finite, which have
    /// no place on the canvas. Deterministic; no culture-sensitive
    /// parsing.
    let private decodePoints (raw: string) : (string * float) list =
        if String.IsNullOrWhiteSpace raw then
            []
        else
            raw.Split(';')
            |> Array.toList
            |> List.choose (fun seg ->
                let eq = seg.IndexOf('=')

                if eq <= 0 then
                    None
                else
                    let label = seg.Substring(0, eq).Trim()
                    let valueText = seg.Substring(eq + 1).Trim()

                    match Double.TryParse(valueText, NumberStyles.Float, inv) with
                    | true, v when Double.IsFinite v -> Some(label, v)
                    | _ -> None)

    // Fixed canvas — a stable viewBox keeps the SVG responsive (the
    // layout's CSS scales it) while every coordinate is computed
    // deterministically below.
    [<Literal>]
    let private W = 320.0

    [<Literal>]
    let private H = 160.0

    [<Literal>]
    let private Pad = 12.0

    let private plotW = W - 2.0 * Pad
    let private plotH = H - 2.0 * Pad

    let private fmt (n: float) : string =
        // One-decimal, InvariantCulture — byte-stable coordinates.
        Math.Round(n, 1).ToString("0.0", inv)

    let private viewBox = sprintf "0 0 %s %s" (fmt W) (fmt H)

    /// What to multiply the values by before they are measured, so that
    /// neither their range nor the plot height times it overflows. It is one,
    /// which changes nothing, unless a value is near the largest a float
    /// holds. Otherwise it is a power of two, which keeps the proportions
    /// exact, and 512 is the smallest that leaves room for a plot height of
    /// 136 over a range of twice the largest float.
    let private prescale (values: float list) : float =
        if values |> List.exists (fun v -> abs v > 1e300) then
            1.0 / 512.0
        else
            1.0

    /// Map values to the plot coordinates of a line or an area. x is evenly
    /// spaced from edge to edge of the plot; y inverts the value range into
    /// the plot height (a flat series renders at the vertical midpoint).
    let private project (points: (string * float) list) : (float * float) list =
        let n = List.length points
        let values = points |> List.map snd
        let scale = prescale values
        let values = values |> List.map (fun v -> v * scale)
        let lo = List.min values
        let hi = List.max values
        let span = hi - lo

        values
        |> List.mapi (fun i v ->
            let x =
                if n = 1 then
                    W / 2.0
                else
                    Pad + plotW * float i / float (n - 1)

            let y =
                if span = 0.0 then
                    Pad + plotH / 2.0
                else
                    Pad + plotH * (1.0 - (v - lo) / span)

            x, y)

    let private axis (y: float) =
        tag "line" [
            _class "tu-chart__axis"
            attr "x1" (fmt Pad)
            attr "y1" (fmt y)
            attr "x2" (fmt (W - Pad))
            attr "y2" (fmt y)
            attr "stroke" "currentColor"
        ] []

    let private renderLine (close: bool) (coords: (float * float) list) =
        let pts =
            coords
            |> List.map (fun (x, y) -> sprintf "%s,%s" (fmt x) (fmt y))
            |> String.concat " "

        if close then
            let (x0, _) = List.head coords
            let (xn, _) = List.last coords
            let baseline = fmt (H - Pad)
            let poly = sprintf "%s %s,%s %s,%s" pts (fmt xn) baseline (fmt x0) baseline
            tag "polygon" [ _class "tu-chart__area"; attr "points" poly; attr "fill" "currentColor" ] []
        else
            tag "polyline" [
                _class "tu-chart__line"
                attr "points" pts
                attr "fill" "none"
                attr "stroke" "currentColor"
            ] []

    /// The axis at zero, and one bar per value measured from it. The plot is
    /// split into one equal band per value, with the bar centred in its band.
    /// The scale always includes zero: zero is the bottom of the plot when no
    /// value is negative, the top when none is positive, and otherwise lies
    /// between, with the negative bars hanging below it. A zero value draws a
    /// bar of no height; any other value draws at least the smallest height a
    /// coordinate can state.
    let private renderBars (values: float list) : XmlNode list =
        let scale = prescale values
        let hi = scale * max 0.0 (List.max values)
        let span = hi - scale * min 0.0 (List.min values)
        let bandW = plotW / float (List.length values)
        let barW = bandW * 0.6

        // Rounded before the bars are placed, so that a bar's drawn edge
        // meets the drawn axis exactly.
        let zero =
            if span = 0.0 then
                H - Pad
            else
                Math.Round(Pad + plotH * hi / span, 1)

        let bars =
            values
            |> List.mapi (fun i v ->
                let height =
                    if v = 0.0 then
                        0.0
                    else
                        max 0.1 (Math.Round(plotH * (scale * abs v) / span, 1))

                tag "rect" [
                    _class "tu-chart__bar"
                    attr "x" (fmt (Pad + bandW * (float i + 0.5) - barW / 2.0))
                    attr "y" (fmt (if v > 0.0 then zero - height else zero))
                    attr "width" (fmt barW)
                    attr "height" (fmt height)
                    attr "fill" "currentColor"
                ] [])

        axis zero :: bars

    /// Everything drawn on the canvas for a non-empty series: the axis, then
    /// the marks of the chart kind.
    let private renderMarks (kind: string) (points: (string * float) list) : XmlNode list =
        match kind with
        | "bar" -> points |> List.map snd |> renderBars
        | "area" ->
            let coords = project points
            [ axis (H - Pad); renderLine true coords; renderLine false coords ]
        | _ -> [ axis (H - Pad); renderLine false (project points) ]

    [<Literal>]
    let private NoData = "No chart data."

    /// What stands where the marks would: why the series is withheld, for a
    /// block redaction took it from.
    let private emptyText (props: Map<string, string>) : string =
        props.TryFind NarrativeFacts.WithheldProp |> Option.defaultValue NoData

    /// The kind, the title where there is one to show, and the points.
    let private readProps (props: Map<string, string>) : string * string option * (string * float) list =
        props.TryFind KeyKind |> Option.defaultValue "line",
        props.TryFind KeyTitle |> Option.filter (fun t -> t <> ""),
        props.TryFind KeyPoints |> Option.defaultValue "" |> decodePoints

    /// The pure `props -> XmlNode` renderer registered for the `"chart"`
    /// component. Empty / malformed data degrades to a labelled
    /// placeholder rather than a broken SVG, and a withheld series to the
    /// marker naming the policy.
    let renderChart (props: Map<string, string>) : XmlNode =
        let kind, title, points = readProps props

        let titleNode =
            title
            |> Option.toList
            |> List.map (fun t -> tag "figcaption" [ _class "tu-chart__caption" ] [ encodedText t ])

        if List.isEmpty points then
            figure [ _class "tu-chart tu-chart--empty" ] (titleNode @ [ encodedText (emptyText props) ])
        else
            let svg =
                tag
                    "svg"
                    [
                        _class (sprintf "tu-chart__svg tu-chart__svg--%s" kind)
                        attr "viewBox" viewBox
                        attr "role" "img"
                        attr "preserveAspectRatio" "none"
                    ]
                    (renderMarks kind points)

            figure [ _class (sprintf "tu-chart tu-chart--%s" kind) ] (svg :: titleNode)

    /// Text as an XML file can carry it: a character XML forbids becomes
    /// U+FFFD. Markup is escaped, and a lone surrogate replaced, by the view
    /// engine.
    let private xmlText (s: string) : XmlNode =
        s
        |> String.map (fun c ->
            if XmlConvert.IsXmlChar c || Char.IsSurrogate c then
                c
            else
                '\uFFFD')
        |> encodedText

    /// The chart as an SVG document: the text of a file that opens on its own
    /// under `image/svg+xml`, to be encoded as UTF-8. It carries the same marks
    /// as `renderChart`, and what a page would have supplied around them:
    ///
    ///   - **The root** is `svg`, in the SVG namespace, 320 by 160 user units.
    ///     It has no XML declaration, so it can also be placed whole inside
    ///     another SVG document.
    ///   - **The title**, where the chart has one, is the root's `title`. That
    ///     names the chart to a reader's software; it is not drawn, so a
    ///     surface that wants a visible caption sets its own.
    ///   - **The ink.** On a page `currentColor` is the colour of the text
    ///     around the chart. A file has no text around it, so the root sets the
    ///     colour itself, to black.
    ///
    /// Empty or malformed data gives an SVG document that says there is no
    /// chart data, or why the series is withheld. The result is an SVG
    /// document for every prop bag.
    ///
    /// It returns text and not a node so that it cannot be registered as a
    /// page component: `renderChart` is the page's form.
    let renderSvgDocument (props: Map<string, string>) : string =
        let kind, title, points = readProps props

        let titleNode =
            title |> Option.toList |> List.map (fun t -> tag "title" [] [ xmlText t ])

        let drawn =
            if List.isEmpty points then
                [
                    tag "text" [
                        attr "x" (fmt (W / 2.0))
                        attr "y" (fmt (H / 2.0))
                        attr "text-anchor" "middle"
                        attr "font-family" "sans-serif"
                        attr "font-size" "12"
                        attr "fill" "currentColor"
                    ] [ xmlText (emptyText props) ]
                ]
            else
                renderMarks kind points

        tag
            "svg"
            [
                attr "xmlns" "http://www.w3.org/2000/svg"
                attr "width" (fmt W)
                attr "height" (fmt H)
                attr "viewBox" viewBox
                attr "role" "img"
                attr "color" "#000000"
            ]
            (titleNode @ drawn)
        |> RenderView.AsString.xmlNode

    /// A `NarrativeLayout.ComponentRegistry` containing just the chart
    /// renderer. Merge it into a deployment's registry, or pass it
    /// straight to `NarrativeLayout.renderBodyWith` /
    /// `NarrativeLayout.richRenderOptions`.
    let registry: NarrativeLayout.ComponentRegistry =
        Map.ofList [ ComponentName, renderChart ]