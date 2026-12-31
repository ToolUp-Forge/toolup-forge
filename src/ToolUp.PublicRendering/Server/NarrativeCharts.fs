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
/// The on-the-wire prop format (mirrored by `NarrativeFromData.chart`):
///   - `"chart.kind"`   — `"line"` | `"bar"` | `"area"` (default `"line"`)
///   - `"chart.title"`  — optional visible caption
///   - `"chart.points"` — `"label=value;label=value;…"`, value parsed as
///                        an `InvariantCulture` float; malformed points
///                        are skipped. Labels must not contain `;` or `=`.
///
/// A block may declare further props — the optional binding props
/// (`"chart.artifactKey"` / `"chart.datasetVintage"`, Phase 649) are the
/// shipped case. This renderer reads only the three keys above and draws
/// nothing from the rest, deliberately: a binding is a claim a reader
/// resolves, not a mark on the canvas, so declaring one leaves the SVG
/// byte-identical.
namespace ToolUp.PublicRendering

open System
open System.Globalization
open Giraffe.ViewEngine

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
    /// skipping malformed entries. Deterministic; no culture-sensitive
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
                    | true, v -> Some(label, v)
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

    /// Map values to the plot coordinates of a line or an area. x is evenly
    /// spaced from edge to edge of the plot; y inverts the value range into
    /// the plot height (a flat series renders at the vertical midpoint).
    let private project (points: (string * float) list) : (float * float) list =
        let n = List.length points
        let values = points |> List.map snd
        let lo = List.min values
        let hi = List.max values
        let span = hi - lo

        points
        |> List.mapi (fun i (_, v) ->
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
        let hi = max 0.0 (List.max values)
        let span = hi - min 0.0 (List.min values)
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
                        max 0.1 (Math.Round(plotH * abs v / span, 1))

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

    /// The pure `props -> XmlNode` renderer registered for the `"chart"`
    /// component. Empty / malformed data degrades to a labelled
    /// placeholder rather than a broken SVG.
    let renderChart (props: Map<string, string>) : XmlNode =
        let kind = props.TryFind KeyKind |> Option.defaultValue "line"
        let title = props.TryFind KeyTitle
        let points = props.TryFind KeyPoints |> Option.defaultValue "" |> decodePoints

        let titleNode =
            match title with
            | Some t when t <> "" -> [ tag "figcaption" [ _class "tu-chart__caption" ] [ encodedText t ] ]
            | _ -> []

        if List.isEmpty points then
            figure [ _class "tu-chart tu-chart--empty" ] (titleNode @ [ encodedText "No chart data." ])
        else
            let svg =
                tag
                    "svg"
                    [
                        _class (sprintf "tu-chart__svg tu-chart__svg--%s" kind)
                        attr "viewBox" (sprintf "0 0 %s %s" (fmt W) (fmt H))
                        attr "role" "img"
                        attr "preserveAspectRatio" "none"
                    ]
                    (renderMarks kind points)

            figure [ _class (sprintf "tu-chart tu-chart--%s" kind) ] (svg :: titleNode)

    /// A `NarrativeLayout.ComponentRegistry` containing just the chart
    /// renderer. Merge it into a deployment's registry, or pass it
    /// straight to `NarrativeLayout.renderBodyWith` /
    /// `NarrativeLayout.richRenderOptions`.
    let registry: NarrativeLayout.ComponentRegistry =
        Map.ofList [ ComponentName, renderChart ]