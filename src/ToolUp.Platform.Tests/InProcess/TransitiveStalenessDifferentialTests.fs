// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.TransitiveStalenessDifferentialTests

open System
open Expecto

// Bind the Custard-extracted F* oracle before opening production namespaces so
// every `Proved.*` call resolves unambiguously to
// `proofs/oracle/custard/TransitiveStaleness.fs`.
module Proved = TransitiveStaleness

open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative
open ToolUp.Platform.Testing
open ToolUp.Platform.VectorKnowledgeTypes

module Bridge = NarrativeSupersession.TransitiveStalenessBridge

// ─── Bridges between production types and the Custard oracle ─────────

let private toModelOpt (o: 'a option) : Proved.opt<'a> =
    match o with
    | None -> Proved.ONone
    | Some x -> Proved.OSome x

let private ofModelOpt (o: Proved.opt<'a>) : 'a option =
    match o with
    | Proved.ONone -> None
    | Proved.OSome x -> Some x

let private toModelPair (a: 'a, b: 'b) : Proved.pair<'a, 'b> = { Proved.first = a; second = b }

let private ofModelPair (p: Proved.pair<'a, 'b>) : 'a * 'b = p.first, p.second

let private toModelPropsFromList (pairs: (string * string) list) : Proved.prop_entry list =
    pairs |> List.map (fun (k, v) -> { Proved.prop_key = k; prop_val = v })

let private ofModelPropsToList (entries: Proved.prop_entry list) : (string * string) list =
    entries |> List.map (fun e -> e.prop_key, e.prop_val)

let private toModelProps (m: Map<string, string>) : Proved.prop_entry list = m |> Map.toList |> toModelPropsFromList

let private ofModelProps (entries: Proved.prop_entry list) : Map<string, string> =
    entries |> ofModelPropsToList |> Map.ofList

let private toModelCitation (c: NarrativeFacts.CitationRef) : Proved.citation_ref =
    match c with
    | NarrativeFacts.CitationRef.Fact id -> Proved.CRFact id
    | NarrativeFacts.CitationRef.Calc id -> Proved.CRCalc id
    | NarrativeFacts.CitationRef.Forecast id -> Proved.CRForecast id
    | NarrativeFacts.CitationRef.ModelledFact id -> Proved.CRModelledFact id
    | NarrativeFacts.CitationRef.View id -> Proved.CRView id
    | NarrativeFacts.CitationRef.Knowledge id -> Proved.CRKnowledge id
    | NarrativeFacts.CitationRef.Session(s, m) -> Proved.CRSession(s, m)

let private ofModelCitation (c: Proved.citation_ref) : NarrativeFacts.CitationRef =
    match c with
    | Proved.CRFact id -> NarrativeFacts.CitationRef.Fact id
    | Proved.CRCalc id -> NarrativeFacts.CitationRef.Calc id
    | Proved.CRForecast id -> NarrativeFacts.CitationRef.Forecast id
    | Proved.CRModelledFact id -> NarrativeFacts.CitationRef.ModelledFact id
    | Proved.CRView id -> NarrativeFacts.CitationRef.View id
    | Proved.CRKnowledge id -> NarrativeFacts.CitationRef.Knowledge id
    | Proved.CRSession(s, m) -> NarrativeFacts.CitationRef.Session(s, m)

let private toModelAlignment (a: TableAlignment) : Proved.table_alignment =
    match a with
    | Left -> Proved.AlignLeft
    | Right -> Proved.AlignRight
    | Center -> Proved.AlignCenter

let private ofModelAlignment (a: Proved.table_alignment) : TableAlignment =
    match a with
    | Proved.AlignLeft -> Left
    | Proved.AlignRight -> Right
    | Proved.AlignCenter -> Center

let private toModelSeverity (s: Severity) : Proved.severity =
    match s with
    | Info -> Proved.SevInfo
    | Notice -> Proved.SevNotice
    | Warning -> Proved.SevWarning
    | Critical -> Proved.SevCritical

let private ofModelSeverity (s: Proved.severity) : Severity =
    match s with
    | Proved.SevInfo -> Info
    | Proved.SevNotice -> Notice
    | Proved.SevWarning -> Warning
    | Proved.SevCritical -> Critical

let private toModelMediaSource (m: MediaSource) : Proved.media_source = {
    Proved.msrc_src = m.Src
    msrc_type = toModelOpt m.Type
}

let private ofModelMediaSource (m: Proved.media_source) : MediaSource = {
    Src = m.msrc_src
    Type = ofModelOpt m.msrc_type
}

let private toModelMediaTrack (t: MediaTrack) : Proved.media_track = {
    Proved.mtrk_src = t.Src
    mtrk_kind = t.Kind
    mtrk_label = t.Label
    mtrk_srclang = toModelOpt t.SrcLang
    mtrk_is_default = t.IsDefault
}

let private ofModelMediaTrack (t: Proved.media_track) : MediaTrack = {
    Src = t.mtrk_src
    Kind = t.mtrk_kind
    Label = t.mtrk_label
    SrcLang = ofModelOpt t.mtrk_srclang
    IsDefault = t.mtrk_is_default
}

let private toModelVideo (v: VideoSpec) : Proved.video_spec = {
    Proved.vspec_sources = v.Sources |> List.map toModelMediaSource
    vspec_poster = toModelOpt v.Poster
    vspec_tracks = v.Tracks |> List.map toModelMediaTrack
    vspec_caption = toModelOpt v.Caption
}

let private ofModelVideo (v: Proved.video_spec) : VideoSpec = {
    Sources = v.vspec_sources |> List.map ofModelMediaSource
    Poster = ofModelOpt v.vspec_poster
    Tracks = v.vspec_tracks |> List.map ofModelMediaTrack
    Caption = ofModelOpt v.vspec_caption
}

let private toModelAudio (a: AudioSpec) : Proved.audio_spec = {
    Proved.aspec_sources = a.Sources |> List.map toModelMediaSource
    aspec_tracks = a.Tracks |> List.map toModelMediaTrack
    aspec_caption = toModelOpt a.Caption
}

let private ofModelAudio (a: Proved.audio_spec) : AudioSpec = {
    Sources = a.aspec_sources |> List.map ofModelMediaSource
    Tracks = a.aspec_tracks |> List.map ofModelMediaTrack
    Caption = ofModelOpt a.aspec_caption
}

let private toModelImageSpec (i: ImageSpec) : Proved.image_spec = {
    Proved.ispec_src = i.Src
    ispec_alt = i.Alt
    ispec_caption = toModelOpt i.Caption
    ispec_href = toModelOpt i.Href
}

let private ofModelImageSpec (i: Proved.image_spec) : ImageSpec = {
    Src = i.ispec_src
    Alt = i.ispec_alt
    Caption = ofModelOpt i.ispec_caption
    Href = ofModelOpt i.ispec_href
}

let private toModelEmbed (e: EmbedSpec) : Proved.embed_spec = {
    Proved.espec_url = e.Url
    espec_title = e.Title
    espec_aspect_ratio = toModelOpt e.AspectRatio
}

let private ofModelEmbed (e: Proved.embed_spec) : EmbedSpec = {
    Url = e.espec_url
    Title = e.espec_title
    AspectRatio = ofModelOpt e.espec_aspect_ratio
}

let rec private toModelSpan (sp: InlineSpan) : Proved.inline_span =
    match sp with
    | Text t -> Proved.SpText t
    | Emphasis t -> Proved.SpEmphasis t
    | Strong t -> Proved.SpStrong t
    | Metric(l, v, r) -> Proved.SpMetric(l, v, toModelOpt r)
    | Code t -> Proved.SpCode t
    | Link(href, sps) -> Proved.SpLink(href, sps |> List.map toModelSpan)
    | Image(src, alt, title) -> Proved.SpImage(src, alt, toModelOpt title)
    | Br -> Proved.SpBr

let rec private ofModelSpan (sp: Proved.inline_span) : InlineSpan =
    match sp with
    | Proved.SpText t -> Text t
    | Proved.SpEmphasis t -> Emphasis t
    | Proved.SpStrong t -> Strong t
    | Proved.SpMetric(l, v, r) -> Metric(l, v, ofModelOpt r)
    | Proved.SpCode t -> Code t
    | Proved.SpLink(href, sps) -> Link(href, sps |> List.map ofModelSpan)
    | Proved.SpImage(src, alt, title) -> Image(src, alt, ofModelOpt title)
    | Proved.SpBr -> Br

let rec private toModelElement (el: NarrativeElement) : Proved.narrative_element =
    let sps = List.map toModelSpan

    match el with
    | Paragraph s -> Proved.ElParagraph(sps s)
    | Heading(lvl, s) -> Proved.ElHeading(bigint lvl, sps s)
    | BulletList rows -> Proved.ElBulletList(rows |> List.map sps)
    | OrderedList rows -> Proved.ElOrderedList(rows |> List.map sps)
    | KeyValueGrid pairs -> Proved.ElKeyValueGrid(pairs |> List.map (fun (k, s) -> toModelPair (k, sps s)))
    | Table(cols, rows) ->
        Proved.ElTable(
            cols |> List.map (fun (h, a) -> toModelPair (h, toModelAlignment a)),
            rows |> List.map (List.map sps)
        )
    | Callout(sev, s) -> Proved.ElCallout(toModelSeverity sev, sps s)
    | CodeBlock(lang, code) -> Proved.ElCodeBlock(toModelOpt lang, code)
    | Blockquote(cite, s) -> Proved.ElBlockquote(toModelOpt cite, sps s)
    | Divider -> Proved.ElDivider
    | Video v -> Proved.ElVideo(toModelVideo v)
    | Audio a -> Proved.ElAudio(toModelAudio a)
    | ImageGallery imgs -> Proved.ElImageGallery(imgs |> List.map toModelImageSpec)
    | Embed e -> Proved.ElEmbed(toModelEmbed e)
    | Card c ->
        Proved.ElCard(
            toModelOpt c.Heading,
            c.Image |> Option.map toModelImageSpec |> toModelOpt,
            c.Body |> List.map toModelElement
        )
    | Accordion panels ->
        Proved.ElAccordion(
            panels
            |> List.map (fun (t, body) -> toModelPair (t, body |> List.map toModelElement))
        )
    | Tabs panels ->
        Proved.ElTabs(
            panels
            |> List.map (fun (t, body) -> toModelPair (t, body |> List.map toModelElement))
        )
    | Component(name, props) -> Proved.ElComponent(name, toModelProps props)

let rec private ofModelElement (el: Proved.narrative_element) : NarrativeElement =
    let sps = List.map ofModelSpan

    match el with
    | Proved.ElParagraph s -> Paragraph(sps s)
    | Proved.ElHeading(lvl, s) -> Heading(int lvl, sps s)
    | Proved.ElBulletList rows -> BulletList(rows |> List.map sps)
    | Proved.ElOrderedList rows -> OrderedList(rows |> List.map sps)
    | Proved.ElKeyValueGrid pairs ->
        KeyValueGrid(
            pairs
            |> List.map (fun p ->
                let k, s = ofModelPair p
                k, sps s)
        )
    | Proved.ElTable(cols, rows) ->
        Table(
            cols
            |> List.map (fun p ->
                let h, a = ofModelPair p
                h, ofModelAlignment a),
            rows |> List.map (List.map sps)
        )
    | Proved.ElCallout(sev, s) -> Callout(ofModelSeverity sev, sps s)
    | Proved.ElCodeBlock(lang, code) -> CodeBlock(ofModelOpt lang, code)
    | Proved.ElBlockquote(cite, s) -> Blockquote(ofModelOpt cite, sps s)
    | Proved.ElDivider -> Divider
    | Proved.ElVideo v -> Video(ofModelVideo v)
    | Proved.ElAudio a -> Audio(ofModelAudio a)
    | Proved.ElImageGallery imgs -> ImageGallery(imgs |> List.map ofModelImageSpec)
    | Proved.ElEmbed e -> Embed(ofModelEmbed e)
    | Proved.ElCard(heading, img, body) ->
        Card {
            Heading = ofModelOpt heading
            Image = img |> ofModelOpt |> Option.map ofModelImageSpec
            Body = body |> List.map ofModelElement
        }
    | Proved.ElAccordion panels ->
        Accordion(
            panels
            |> List.map (fun p ->
                let t, body = ofModelPair p
                t, body |> List.map ofModelElement)
        )
    | Proved.ElTabs panels ->
        Tabs(
            panels
            |> List.map (fun p ->
                let t, body = ofModelPair p
                t, body |> List.map ofModelElement)
        )
    | Proved.ElComponent(name, props) -> Component(name, ofModelProps props)

let private toModelSection (s: NarrativeSection) : Proved.narrative_section = {
    Proved.nsec_id = s.Id
    nsec_heading = s.Heading
    nsec_subheading = toModelOpt s.Subheading
    nsec_elements = s.Elements |> List.map toModelElement
}

let private ofModelSection (s: Proved.narrative_section) : NarrativeSection = {
    Id = s.nsec_id
    Heading = s.nsec_heading
    Subheading = ofModelOpt s.nsec_subheading
    Elements = s.nsec_elements |> List.map ofModelElement
}

let private toModelProvenance (p: NarrativeProvenance) : Proved.narrative_provenance = {
    Proved.nprov_module_id = p.ModuleId
    nprov_page_route = toModelOpt p.PageRoute
    nprov_generated_at_ticks = bigint p.GeneratedAt.UtcTicks
    nprov_settings_key = p.SettingsKey
    nprov_settings_display = toModelPropsFromList p.SettingsDisplay
}

let private ofModelProvenance (p: Proved.narrative_provenance) : NarrativeProvenance = {
    ModuleId = p.nprov_module_id
    PageRoute = ofModelOpt p.nprov_page_route
    GeneratedAt = DateTimeOffset(int64 p.nprov_generated_at_ticks, TimeSpan.Zero)
    SettingsKey = p.nprov_settings_key
    SettingsDisplay = ofModelPropsToList p.nprov_settings_display
}

let private toModelDocument (doc: NarrativeDocument) : Proved.narrative_document = {
    Proved.ndoc_title = doc.Title
    ndoc_subtitle = toModelOpt doc.Subtitle
    ndoc_sections = doc.Sections |> List.map toModelSection
    ndoc_provenance = doc.Provenance |> Option.map toModelProvenance |> toModelOpt
    ndoc_lang = toModelOpt doc.Lang
    ndoc_canonical_url = toModelOpt doc.CanonicalUrl
}

let private ofModelDocument (doc: Proved.narrative_document) : NarrativeDocument = {
    Title = doc.ndoc_title
    Subtitle = ofModelOpt doc.ndoc_subtitle
    Sections = doc.ndoc_sections |> List.map ofModelSection
    Provenance = doc.ndoc_provenance |> ofModelOpt |> Option.map ofModelProvenance
    Lang = ofModelOpt doc.ndoc_lang
    CanonicalUrl = ofModelOpt doc.ndoc_canonical_url
}

let private toModelFactNode (n: NarrativeFacts.BitemporalFactNode) : Proved.bitemporal_fact_node = {
    Proved.bfn_fact_id = n.FactId
    bfn_as_of_ticks = bigint n.AsOfTicks
    bfn_superseded_by = toModelOpt n.SupersededBy
    bfn_rendering = toModelOpt n.Rendering
    bfn_disclosable = n.Disclosable
}

let private ofModelFactNode (n: Proved.bitemporal_fact_node) : NarrativeFacts.BitemporalFactNode = {
    FactId = n.bfn_fact_id
    AsOfTicks = int64 n.bfn_as_of_ticks
    SupersededBy = ofModelOpt n.bfn_superseded_by
    Rendering = ofModelOpt n.bfn_rendering
    Disclosable = n.bfn_disclosable
}

let private toModelMovedSource (m: NarrativeFacts.BitemporalMovedSource) : Proved.bitemporal_moved_source = {
    Proved.bms_moved_at_ticks = bigint m.MovedAtTicks
    bms_detail = toModelOpt m.Detail
}

let private toModelSnapshot (snap: NarrativeFacts.CitationStalenessSnapshot) : Proved.citation_staleness_snapshot = {
    Proved.snap_facts =
        snap.Facts
        |> Map.toList
        |> List.map (fun (k, n) -> toModelFactNode { n with FactId = k })
    snap_derived_inputs =
        snap.DerivedInputs
        |> Map.toList
        |> List.map (fun (c, fids) -> {
            Proved.die_citation = toModelCitation c
            die_fact_ids = fids
        })
    snap_moved_views =
        snap.MovedViews
        |> Map.toList
        |> List.map (fun (r, m) -> {
            Proved.mse_reference = r
            mse_moved = toModelMovedSource m
        })
    snap_superseded_knowledge =
        snap.SupersededKnowledge
        |> Map.toList
        |> List.map (fun (r, m) -> {
            Proved.mse_reference = r
            mse_moved = toModelMovedSource m
        })
}

let private ofModelNotice (n: Proved.restatement_notice) : NarrativeFacts.RestatementNotice =
    match n with
    | Proved.RNFactSuperseded(oldId, headId, rend) ->
        NarrativeFacts.RestatementNotice.FactSuperseded(oldId, headId, ofModelOpt rend)
    | Proved.RNFactRestatementWithheld count -> NarrativeFacts.RestatementNotice.FactRestatementWithheld(int count)
    | Proved.RNViewMoved(cited, detail) -> NarrativeFacts.RestatementNotice.ViewMoved(cited, ofModelOpt detail)
    | Proved.RNKnowledgeSuperseded(cited, detail) ->
        NarrativeFacts.RestatementNotice.KnowledgeSuperseded(cited, ofModelOpt detail)

// ─── Deterministic corpus generators (18 elements, 8 spans, 7 kinds) ─

let private sevenKindCatalog: string array = [|
    "f-rev-q1"
    "f-rev-q2"
    "f-margin-north"
    "f-cost-ops"
    "calc:gross_margin@1.0.0/north"
    "calc:unit_cost@2.1.0/emea"
    "fcst:demand_baseline@3/2027-Q1"
    "fcst:churn_band@1/segment-a"
    "mfact:elasticity_prior@2/retail"
    "mfact:seasonality_index@4/emea"
    "view:regional_summary@1.2.0/net_rev"
    "view:cohort_retention@2.0.0/m12"
    "knowledge:policies/disclosure-guide@1~a1b2c3d4#0"
    "knowledge:playbooks/pricing-rules@3~9f8e7d6c#4"
    "session:sess-alpha-01:commit-7f3a91"
    "session:sess-beta-02:commit-44c0de:sub-2"
|]

let private pickRef (seed: int) : string =
    sevenKindCatalog.[abs seed % sevenKindCatalog.Length]

let private buildSpan (seed: int) : InlineSpan =
    match abs seed % 9 with
    | 0 -> Text(sprintf "Commentary segment %d" seed)
    | 1 -> Emphasis(sprintf "highlighted-%d" seed)
    | 2 -> Strong(sprintf "key-driver-%d" seed)
    | 3 -> Metric(sprintf "Metric-%d" seed, sprintf "%d.4%%" (10 + (abs seed % 80)), Some(pickRef seed))
    | 4 -> Metric(sprintf "Unbound-%d" seed, sprintf "%d" (abs seed % 500), None)
    | 5 -> Code(sprintf "metric_code_%d" (abs seed % 17))
    | 6 ->
        Link(
            sprintf "https://example.org/report/%d" (abs seed % 25),
            [
                Text "See "
                Emphasis "figure "
                Metric(sprintf "Linked-%d" seed, sprintf "£%d" (100 + (abs seed % 900)), Some(pickRef (seed + 3)))
                Br
            ]
        )
    | 7 ->
        Image(
            sprintf "/assets/chart-%d.svg" (abs seed % 12),
            sprintf "Chart %d alt text" seed,
            if seed % 2 = 0 then Some(sprintf "Chart %d" seed) else None
        )
    | _ -> Br

let private buildSpans (seed: int) (count: int) : InlineSpan list = [
    for i in 0 .. count - 1 -> buildSpan (seed * 7 + i * 3 + 1)
]

let private joinDelim (seed: int) : string =
    match abs seed % 6 with
    | 0 -> ","
    | 1 -> " "
    | 2 -> "; "
    | 3 -> "\n"
    | 4 -> "\r\n\t"
    | _ -> " ,;\t"

let private buildComponentProps (seed: int) : Map<string, string> =
    let r1 = pickRef seed
    let r2 = pickRef (seed + 5)
    let r3 = pickRef (seed + 11)
    let sep1 = joinDelim seed
    let sep2 = joinDelim (seed + 2)

    let baseProps = [
        "chart.kind", (if seed % 2 = 0 then "bar" else "line")
        "chart.title", sprintf "Panel %d" seed
        "chart.points", sprintf "Jan=%d;Feb=%d" seed (seed + 1)
        "axis", "left"
    ]

    let withFactRefs =
        match abs seed % 5 with
        | 0 -> baseProps
        | 1 -> (NarrativeFacts.FactRefsProp, r1) :: baseProps
        | 2 -> (NarrativeFacts.FactRefsProp, r1 + sep1 + r2) :: baseProps
        | 3 ->
            (NarrativeFacts.FactRefsProp, sep1 + r1 + sep2 + r2 + sep1 + r3 + sep2)
            :: baseProps
        | _ ->
            (NarrativeFacts.FactRefsProp, r2 + "," + r1)
            :: (NarrativeFacts.WithheldProp, "prior-marker")
            :: baseProps

    Map.ofList withFactRefs

let rec private buildElement (depth: int) (kindIdx: int) (seed: int) : NarrativeElement =
    let leafKind = abs kindIdx % 18

    let effectiveKind =
        if depth <= 0 && (leafKind = 14 || leafKind = 15 || leafKind = 16) then
            17
        else
            leafKind

    match effectiveKind with
    | 0 -> Paragraph(buildSpans seed 4)
    | 1 -> Heading(3 + (abs seed % 2), buildSpans (seed + 1) 3)
    | 2 -> BulletList [ buildSpans seed 2; buildSpans (seed + 2) 3 ]
    | 3 -> OrderedList [ buildSpans (seed + 1) 3; buildSpans (seed + 4) 2 ]
    | 4 -> KeyValueGrid [ "Primary", buildSpans seed 2; "Secondary", buildSpans (seed + 3) 3 ]
    | 5 ->
        let cols = [ "Segment", Left; "Figure", Right; "Status", Center ]

        let rows = [
            [ buildSpans seed 1; buildSpans (seed + 1) 2; buildSpans (seed + 2) 2 ]
            [ buildSpans (seed + 3) 2; buildSpans (seed + 4) 2; [ Br ] ]
        ]

        Table(cols, rows)
    | 6 ->
        let sev =
            match abs seed % 4 with
            | 0 -> Info
            | 1 -> Notice
            | 2 -> Warning
            | _ -> Critical

        Callout(sev, buildSpans seed 3)
    | 7 -> CodeBlock((if seed % 2 = 0 then Some "fsharp" else None), sprintf "let sample%d = %d" (abs seed % 50) seed)
    | 8 ->
        Blockquote(
            (if seed % 2 = 0 then
                 Some(sprintf "Source %d" (abs seed % 9))
             else
                 None),
            buildSpans (seed + 2) 3
        )
    | 9 -> Divider
    | 10 ->
        Video {
            Sources = [
                {
                    Src = sprintf "/media/clip-%d.mp4" (abs seed % 8)
                    Type = Some "video/mp4"
                }
            ]
            Poster = if seed % 2 = 0 then Some "/media/poster.png" else None
            Tracks = [
                {
                    Src = "/media/en.vtt"
                    Kind = "captions"
                    Label = "English"
                    SrcLang = Some "en"
                    IsDefault = true
                }
            ]
            Caption = Some(sprintf "Walkthrough %d" seed)
        }
    | 11 ->
        Audio {
            Sources = [
                {
                    Src = sprintf "/media/brief-%d.mp3" (abs seed % 8)
                    Type = Some "audio/mpeg"
                }
            ]
            Tracks = [
                {
                    Src = "/media/transcript.vtt"
                    Kind = "captions"
                    Label = "Transcript"
                    SrcLang = Some "en-GB"
                    IsDefault = true
                }
            ]
            Caption = if seed % 2 = 0 then Some "Audio summary" else None
        }
    | 12 ->
        ImageGallery [
            {
                Src = sprintf "/img/g1-%d.png" (abs seed % 10)
                Alt = "First panel"
                Caption = Some "Panel A"
                Href = None
            }
            {
                Src = sprintf "/img/g2-%d.png" (abs seed % 10)
                Alt = "Second panel"
                Caption = None
                Href = Some "/img/g2-full.png"
            }
        ]
    | 13 ->
        Embed {
            Url = sprintf "https://charts.example.org/embed/%d" (abs seed % 20)
            Title = sprintf "Interactive view %d" seed
            AspectRatio = if seed % 2 = 0 then Some "16:9" else None
        }
    | 14 ->
        Card {
            Heading = if seed % 2 = 0 then Some(sprintf "Card %d" seed) else None
            Image =
                if seed % 3 = 0 then
                    Some {
                        Src = "/img/lead.png"
                        Alt = "Lead visual"
                        Caption = None
                        Href = None
                    }
                else
                    None
            Body = [
                buildElement (depth - 1) (seed + 1) (seed + 3)
                buildElement (depth - 1) 17 (seed + 7)
            ]
        }
    | 15 ->
        Accordion [
            "Summary Panel",
            [
                buildElement (depth - 1) (seed + 2) (seed + 5)
                buildElement (depth - 1) 14 (seed + 9)
            ]
            "Detail Panel", [ buildElement (depth - 1) 17 (seed + 11) ]
        ]
    | 16 ->
        Tabs [
            "Regional",
            [
                buildElement (depth - 1) 15 (seed + 4)
                buildElement (depth - 1) 5 (seed + 6)
            ]
            "Chart", [ buildElement (depth - 1) 17 (seed + 13) ]
        ]
    | _ -> Component(sprintf "chart-widget-%d" (abs seed % 6), buildComponentProps seed)

let private buildDocument (idx: int) : NarrativeDocument =
    let k1 = idx % 18
    let k2 = (idx * 5 + 3) % 18
    let k3 = (idx * 11 + 14) % 18
    let depth = 1 + (idx % 3)

    let prov =
        if idx % 2 = 0 then
            Some {
                ModuleId = "analytics-overview"
                PageRoute = if idx % 4 = 0 then Some "/analytics/q2" else None
                GeneratedAt = DateTimeOffset(2026, 6, 1 + (idx % 25), 12, 0, 0, TimeSpan.Zero)
                SettingsKey = sprintf "region=north;run=%d" idx
                SettingsDisplay = [ "Region", "North"; "Run", string idx ]
            }
        else
            None

    {
        Title = sprintf "Analytical Review %d" idx
        Subtitle = if idx % 3 = 0 then Some(sprintf "Edition %d" idx) else None
        Sections = [
            {
                Id = sprintf "sec-a-%d" idx
                Heading = "Primary Findings"
                Subheading = if idx % 2 = 0 then Some "Key indicators" else None
                Elements = [ buildElement depth k1 (idx * 3 + 1); buildElement depth k2 (idx * 7 + 2) ]
            }
            {
                Id = sprintf "sec-b-%d" idx
                Heading = "Supporting Evidence"
                Subheading = None
                Elements = [ buildElement depth k3 (idx * 13 + 5); buildElement depth 17 (idx * 17 + 9) ]
            }
        ]
        Provenance = prov
        Lang = if idx % 2 = 0 then Some "en-GB" else None
        CanonicalUrl =
            if idx % 5 = 0 then
                Some(sprintf "https://example.org/reviews/%d" idx)
            else
                None
    }

let private buildDeniedMap (idx: int) : Map<string, string> =
    match idx % 6 with
    | 0 -> Map.empty
    | 1 -> Map.ofList [ "f-never-cited-anywhere", "UnusedPolicy" ]
    | 2 -> Map.ofList [ pickRef idx, "Internal"; pickRef (idx + 5), "Restricted-Tier1" ]
    | 3 ->
        Map.ofList [
            pickRef idx, "PolicyA"
            pickRef (idx + 3), "PolicyB"
            pickRef (idx + 11), "PolicyA"
        ]
    | 4 ->
        sevenKindCatalog
        |> Array.mapi (fun i r -> r, (if i % 2 = 0 then "Internal" else "Confidential"))
        |> Map.ofArray
    | _ ->
        Map.ofList [
            "f-rev-q1", "Internal"
            "calc:gross_margin@1.0.0/north", "DeskOnly"
            "mfact:elasticity_prior@2/retail", "ModelHold"
            "session:sess-alpha-01:commit-7f3a91", "SessionRestricted"
        ]

// ─── Defect F1 go-red mutants (omitted `Component` traversal) ────────

let rec private factRefsInElementOmittingComponent (el: NarrativeElement) : string list =
    let spanRefs (sp: InlineSpan) =
        let rec loop s =
            match s with
            | Metric(_, _, Some r) -> [ r ]
            | Link(_, sps) -> sps |> List.collect loop
            | _ -> []

        loop sp

    match el with
    | Paragraph sps
    | Heading(_, sps)
    | Callout(_, sps)
    | Blockquote(_, sps) -> sps |> List.collect spanRefs
    | BulletList rows
    | OrderedList rows -> rows |> List.collect (List.collect spanRefs)
    | KeyValueGrid pairs -> pairs |> List.collect (fun (_, sps) -> sps |> List.collect spanRefs)
    | Table(_, rows) -> rows |> List.collect (List.collect (List.collect spanRefs))
    | Card c -> c.Body |> List.collect factRefsInElementOmittingComponent
    | Accordion panels
    | Tabs panels ->
        panels
        |> List.collect (fun (_, body) -> body |> List.collect factRefsInElementOmittingComponent)
    | CodeBlock _
    | Divider
    | Video _
    | Audio _
    | ImageGallery _
    | Embed _
    | Component _ -> []

let private evaluateDocumentMutantOmittingComponent
    (asOfTicks: int64 option)
    (snapshot: NarrativeFacts.CitationStalenessSnapshot)
    (doc: NarrativeDocument)
    : NarrativeFacts.RestatementNotice list =
    let mutantCitations =
        doc.Sections
        |> List.collect (fun s -> s.Elements |> List.collect factRefsInElementOmittingComponent)
        |> List.choose NarrativeFacts.CitationRef.tryParse
        |> List.distinct

    NarrativeFacts.CitationStaleness.evaluateCitations asOfTicks snapshot mutantCitations

let private redactDeniedFactsMutantOmittingComponent
    (denied: Map<string, string>)
    (doc: NarrativeDocument)
    : NarrativeDocument =
    if Map.isEmpty denied then
        doc
    else
        let rec redactSpan sp =
            match sp with
            | Metric(label, _, Some r) ->
                match denied.TryFind r with
                | Some pol -> Metric(label, NarrativeFacts.notDisclosableMarker pol, Some r)
                | None -> sp
            | Link(href, sps) -> Link(href, sps |> List.map redactSpan)
            | _ -> sp

        let rec redactEl el =
            let spans = List.map redactSpan

            match el with
            | Paragraph s -> Paragraph(spans s)
            | Heading(l, s) -> Heading(l, spans s)
            | BulletList rows -> BulletList(rows |> List.map spans)
            | OrderedList rows -> OrderedList(rows |> List.map spans)
            | KeyValueGrid pairs -> KeyValueGrid(pairs |> List.map (fun (k, s) -> k, spans s))
            | Table(cols, rows) -> Table(cols, rows |> List.map (List.map spans))
            | Callout(sev, s) -> Callout(sev, spans s)
            | Blockquote(cite, s) -> Blockquote(cite, spans s)
            | Card c ->
                Card {
                    c with
                        Body = c.Body |> List.map redactEl
                }
            | Accordion panels -> Accordion(panels |> List.map (fun (t, b) -> t, b |> List.map redactEl))
            | Tabs panels -> Tabs(panels |> List.map (fun (t, b) -> t, b |> List.map redactEl))
            | CodeBlock _
            | Divider
            | Video _
            | Audio _
            | ImageGallery _
            | Embed _
            | Component _ -> el

        {
            doc with
                Sections =
                    doc.Sections
                    |> List.map (fun s -> {
                        s with
                            Elements = s.Elements |> List.map redactEl
                    })
        }

// ─── Differential test suite ─────────────────────────────────────────

[<Tests>]
let transitiveStalenessOracleTests =
    testList "TransitiveStaleness - the proved transitive staleness and redaction model as oracle" [

        testCase
            "utf-16 whitespace and component separator predicates and seven-kind CitationRef parse/render agree with the Custard oracle across all 65536 BMP code units"
        <| fun () ->
            for code in 0..65535 do
                let ch = char code
                let sysWs = Char.IsWhiteSpace ch
                let bridgeWs = Bridge.isBmpWhitespace ch
                let oracleWs = Proved.is_ws ch

                if sysWs <> oracleWs || bridgeWs <> oracleWs then
                    Expect.equal (sysWs, bridgeWs) (oracleWs, oracleWs) (sprintf "whitespace mismatch at U+%04X" code)

                let expectedSep =
                    ch = ',' || ch = ' ' || ch = ';' || ch = '\n' || ch = '\r' || ch = '\t'

                let bridgeSep = Bridge.isComponentSeparator ch
                let oracleSep = Proved.is_comp_sep ch

                if expectedSep <> oracleSep || bridgeSep <> oracleSep then
                    Expect.equal
                        (expectedSep, bridgeSep)
                        (oracleSep, oracleSep)
                        (sprintf "component separator mismatch at U+%04X" code)

            let rawComponentStrings =
                [
                    ""
                    "   \t\r\n  "
                    ",; \t\n\r"
                    "f-1"
                    "f-1,f-2,f-3"
                    "  f-1 , calc:gm@1/n ; fcst:d@2/q1 \n mfact:el@1/r \r\n\t view:v@1/c , knowledge:k/d@1~ab#0 ; session:s1:c1:extra  "
                    "session:s-1:c-1,,session:s-2:c-2;;calc:x:1"
                ]
                @ [
                    for i in 0..120 ->
                        let a = pickRef i
                        let b = pickRef (i + 3)
                        let c = pickRef (i + 9)

                        joinDelim i
                        + a
                        + joinDelim (i + 1)
                        + b
                        + joinDelim (i + 2)
                        + c
                        + joinDelim (i + 4)
                ]

            for raw in rawComponentStrings do
                let prodTokens = NarrativeFacts.componentReferences raw
                let kernelTokens = Bridge.componentReferencesKernel raw
                let oracleTokens = Proved.component_references raw
                Expect.equal prodTokens oracleTokens (sprintf "componentReferences disagreed on %A" raw)
                Expect.equal kernelTokens oracleTokens (sprintf "componentReferencesKernel disagreed on %A" raw)

                if not prodTokens.IsEmpty then
                    let rejoined = String.concat "," prodTokens

                    Expect.equal
                        (NarrativeFacts.componentReferences rejoined)
                        prodTokens
                        "comma-join roundtrip in production"

                    Expect.equal
                        (Proved.component_references (Proved.join_strings "," oracleTokens))
                        oracleTokens
                        "comma-join roundtrip in Custard"

            let citationInputs =
                [
                    ""
                    "   "
                    "\u00A0\u2000\u3000"
                    ":"
                    ":trailing"
                    "calc:"
                    "fcst:"
                    "mfact:"
                    "view:"
                    "knowledge:"
                    "session:"
                    "session:only-one-part"
                    "session::missing-session"
                    "session:missing-commit:"
                    "unknown:identifier"
                    "FACT:upper-prefix"
                    "plain-fact-id"
                    "fact-with-dashes_and.dots/2026"
                    "calc:margin@1.0.0/north:extra"
                    "fcst:rev@2/2027-Q1"
                    "mfact:bayesian_prior@4/uk"
                    "view:exec_table@1.2.0/net"
                    "knowledge:col/doc@2~deadbeef#12"
                    "session:sess-01:commit-sha256-abc"
                    "session:sess-02:commit:with:nested:colons"
                    "calc:   "
                    "session: : "
                ]
                @ (Array.toList sevenKindCatalog)
                @ [
                    for i in 0..160 ->
                        match i % 8 with
                        | 0 -> sprintf "fact-%d" i
                        | 1 -> sprintf "calc:model_%d@1.0/col_%d" i (i % 7)
                        | 2 -> sprintf "fcst:series_%d@%d/h1" i (1 + (i % 5))
                        | 3 -> sprintf "mfact:latent_%d@%d/seg" i (1 + (i % 4))
                        | 4 -> sprintf "view:grid_%d@2.0/field_%d" i (i % 9)
                        | 5 -> sprintf "knowledge:kb_%d/doc@%d~hash%d#%d" (i % 5) (1 + (i % 6)) i (i % 11)
                        | 6 -> sprintf "session:s-%d:commit-%d" i (i * 17)
                        | _ -> sprintf "invalid_%d:payload_%d" i i
                ]

            for raw in citationInputs do
                let prodParsed = NarrativeFacts.CitationRef.tryParse raw
                let kernelParsed = Bridge.tryParseCitationRefKernel raw

                let oracleParsed =
                    Proved.try_parse_citation_ref raw |> ofModelOpt |> Option.map ofModelCitation

                Expect.equal prodParsed oracleParsed (sprintf "CitationRef.tryParse disagreed on %A" raw)
                Expect.equal kernelParsed oracleParsed (sprintf "tryParseCitationRefKernel disagreed on %A" raw)

                match prodParsed with
                | None -> ()
                | Some c ->
                    let mc = toModelCitation c

                    Expect.isTrue
                        (Proved.valid_citation_ref mc)
                        (sprintf "parsed ref must satisfy valid_citation_ref: %A" raw)

                    let prodRendered = NarrativeFacts.CitationRef.render c
                    let oracleRendered = Proved.render_citation_ref mc
                    Expect.equal prodRendered raw "production render(tryParse r) = r"
                    Expect.equal oracleRendered raw "oracle render(tryParse r) = r"

                    Expect.equal
                        (NarrativeFacts.CitationRef.tryParse prodRendered)
                        (Some c)
                        "production tryParse(render c) = Some c"

                    Expect.equal
                        (Proved.try_parse_citation_ref oracleRendered)
                        (Proved.OSome mc)
                        "oracle tryParse(render c) = OSome c"

        testCase
            "factRefs extraction and shape-preserving redactDeniedFacts agree with the Custard oracle over 320+ nested 18-element and 8-span NarrativeDocument trees"
        <| fun () ->
            let mutable checkedCount = 0

            for idx in 0..335 do
                let doc = buildDocument idx
                let denied = buildDeniedMap idx
                let modelDoc = toModelDocument doc
                let modelDenied = toModelProps denied

                // Bidirectional AST round-trip fidelity
                Expect.equal (Bridge.roundtripClosedDocument doc) doc "ClosedDocument roundtrip"
                Expect.equal (ofModelDocument modelDoc) doc "Custard narrative_document roundtrip"

                // Citation & reference extraction parity across all 18 elements and 8 spans
                let prodRefSet = NarrativeFacts.factRefs doc
                let kernelRefList = Bridge.factRefsInDocumentKernel doc
                let oracleRefList = Proved.fact_refs_in_document modelDoc
                Expect.equal kernelRefList oracleRefList (sprintf "factRefs list order mismatch on doc %d" idx)
                Expect.equal prodRefSet (Set.ofList oracleRefList) (sprintf "factRefs set mismatch on doc %d" idx)

                let prodCitations = NarrativeFacts.CitationStaleness.citationsInDocument doc
                let kernelCitations = Bridge.citationsInDocumentKernel doc

                let oracleCitations =
                    Proved.citations_in_document modelDoc |> List.map ofModelCitation

                Expect.equal prodCitations oracleCitations (sprintf "citationsInDocument mismatch on doc %d" idx)

                Expect.equal
                    kernelCitations
                    oracleCitations
                    (sprintf "citationsInDocumentKernel mismatch on doc %d" idx)

                // Redaction parity & proved invariants
                let prodRedacted = NarrativeFacts.redactDeniedFacts denied doc
                let kernelRedactedDoc = Bridge.redactDeniedFactsKernel denied doc

                let oracleRedactedModel = Proved.redact_denied_facts modelDenied modelDoc
                let oracleRedactedDoc = ofModelDocument oracleRedactedModel

                Expect.equal
                    prodRedacted
                    oracleRedactedDoc
                    (sprintf "redactDeniedFacts disagreed with Custard on doc %d" idx)

                Expect.equal
                    kernelRedactedDoc
                    oracleRedactedDoc
                    (sprintf "redactDeniedFactsKernel disagreed with Custard on doc %d" idx)

                // Headline Theorem 2 boolean invariants evaluated directly on the Custard output
                Expect.isTrue
                    (Proved.same_doc_shape modelDenied modelDoc oracleRedactedModel)
                    (sprintf "same_doc_shape failed on doc %d" idx)

                Expect.isTrue
                    (Proved.all_denied_metrics_masked modelDenied oracleRedactedModel)
                    (sprintf "all_denied_metrics_masked failed on doc %d" idx)

                let survivingUnmasked =
                    Proved.unmasked_refs_in_document modelDenied oracleRedactedModel

                let survivingCompRefs = Proved.component_refs_in_document oracleRedactedModel

                let survivingActive =
                    Proved.extract_active_citations modelDenied oracleRedactedModel

                Expect.isTrue
                    (survivingUnmasked |> List.forall (fun r -> not (denied.ContainsKey r)))
                    "zero denied refs survive in unmasked_refs_in_document"

                let expectedKeptCompRefs =
                    Proved.component_refs_in_document modelDoc
                    |> List.filter (fun r -> not (denied.ContainsKey r))

                Expect.equal
                    survivingCompRefs
                    expectedKeptCompRefs
                    "non-denied Component factRefs survive in exact order and denied bindings are scrubbed"

                Expect.isTrue
                    (survivingActive
                     |> List.forall (fun c -> not (denied.ContainsKey(Proved.render_citation_ref c))))
                    "zero denied citations survive in extract_active_citations"

                // Zero-denied identity
                if oracleRefList |> List.forall (fun r -> not (denied.ContainsKey r)) then
                    Expect.equal prodRedacted doc "zero-denied identity in production"
                    Expect.equal oracleRedactedModel modelDoc "zero-denied identity in Custard"

                // Second-pass strict idempotence
                Expect.equal
                    (NarrativeFacts.redactDeniedFacts denied prodRedacted)
                    prodRedacted
                    "second-pass redaction idempotence in production"

                Expect.equal
                    (Proved.redact_denied_facts modelDenied oracleRedactedModel)
                    oracleRedactedModel
                    "second-pass redaction idempotence in Custard"

                checkedCount <- checkedCount + 1

            Expect.isTrue (checkedCount >= 320) "exercised 320+ nested 18-element NarrativeDocument trees"

        testCase
            "seven-kind CitationStaleness DAG evaluation, bitemporal AsOf cutoffs, cycles, and withheld heads agree with the Custard oracle over 180+ adversarial snapshots"
        <| fun () ->
            let mkFactNode
                (factId: string)
                (asOfTicks: int64)
                (supersededBy: string option)
                (rendering: string option)
                (disclosable: bool)
                : NarrativeFacts.BitemporalFactNode =
                {
                    FactId = factId
                    AsOfTicks = asOfTicks
                    SupersededBy = supersededBy
                    Rendering = rendering
                    Disclosable = disclosable
                }

            let mkMovedSource (movedAtTicks: int64) (detail: string option) : NarrativeFacts.BitemporalMovedSource = {
                MovedAtTicks = movedAtTicks
                Detail = detail
            }

            let buildSnapshotScenario (idx: int) =
                let t1 = 100L + int64 (idx % 5) * 10L
                let t2 = 200L + int64 (idx % 7) * 10L
                let t3 = 300L + int64 (idx % 9) * 10L
                let tFuture = 500L

                // Fact graph covering: linear 3-hop chain, 2-cycle, self-loop, dangling edge,
                // withheld terminal head, future restatement, and map-key vs FactId mismatch.
                let facts =
                    Map.ofList [
                        "f-fresh", mkFactNode "f-fresh" t1 None (Some "£100") true
                        "f-chain-1",
                        mkFactNode
                            (if idx % 4 = 0 then "mismatched-inner-id" else "f-chain-1")
                            t1
                            (Some "f-chain-2")
                            (Some "£200")
                            true
                        "f-chain-2", mkFactNode "f-chain-2" t2 (Some "f-chain-3") (Some "£220") (idx % 3 <> 0)
                        "f-chain-3",
                        mkFactNode
                            "f-chain-3"
                            (if idx % 5 = 0 then tFuture else t3)
                            None
                            (if idx % 2 = 0 then
                                 Some(sprintf "£%d" (250 + idx))
                             else
                                 None)
                            (idx % 2 = 0)
                        "f-cyc-a", mkFactNode "f-cyc-a" t1 (Some "f-cyc-b") (Some "10%") true
                        "f-cyc-b", mkFactNode "f-cyc-b" t2 (Some "f-cyc-a") (Some "12%") (idx % 4 <> 1)
                        "f-self", mkFactNode "f-self" t1 (Some "f-self") (Some "1.0x") true
                        "f-dangling", mkFactNode "f-dangling" t1 (Some "f-missing-target") (Some "42") true
                        "f-secret-src", mkFactNode "f-secret-src" t1 (Some "f-secret-head") (Some "£50") true
                        "f-secret-head", mkFactNode "f-secret-head" t2 None (Some(sprintf "SECRET-%d" idx)) false
                    ]

                let cFactFresh = NarrativeFacts.CitationRef.Fact "f-fresh"
                let cFactChain = NarrativeFacts.CitationRef.Fact "f-chain-1"
                let cFactSelf = NarrativeFacts.CitationRef.Fact "f-self"
                let cFactCycle = NarrativeFacts.CitationRef.Fact "f-cyc-a"
                let cFactDangling = NarrativeFacts.CitationRef.Fact "f-dangling"
                let cCalc = NarrativeFacts.CitationRef.Calc(sprintf "gm@1/%d" (idx % 6))
                let cFcst = NarrativeFacts.CitationRef.Forecast(sprintf "demand@2/%d" (idx % 6))
                let cMfact = NarrativeFacts.CitationRef.ModelledFact(sprintf "prior@1/%d" (idx % 6))
                let cView = NarrativeFacts.CitationRef.View(sprintf "summary@1/%d" (idx % 6))

                let cKnow =
                    NarrativeFacts.CitationRef.Knowledge(sprintf "policies/doc-%d@1~aa#0" (idx % 6))

                let cSess = NarrativeFacts.CitationRef.Session(sprintf "s-%d" (idx % 6), "commit-1")

                let derived =
                    Map.ofList [
                        cCalc,
                        (if idx % 2 = 0 then
                             [ "f-chain-1"; "f-fresh" ]
                         else
                             [ "f-fresh" ])
                        cFcst, (if idx % 3 = 0 then [ "f-secret-src" ] else [ "f-self" ])
                        cMfact,
                        (match idx % 4 with
                         | 0 -> [ "f-cyc-a" ]
                         | 1 -> [ "f-dangling" ]
                         | 2 -> [ "f-chain-1"; "f-secret-src" ]
                         | _ -> [ "f-fresh" ])
                        cView, (if idx % 5 = 0 then [ "f-chain-2" ] else [])
                        cSess,
                        (if idx % 3 = 1 then
                             [ "f-secret-src"; "f-chain-1" ]
                         else
                             [ "f-fresh" ])
                    ]

                let movedViews =
                    [
                        if idx % 2 = 0 then
                            yield NarrativeFacts.CitationRef.render cCalc, mkMovedSource t2 (Some "calc:gm@2")
                        if idx % 3 = 0 then
                            yield NarrativeFacts.CitationRef.render cFcst, mkMovedSource t3 None
                        if idx % 4 = 0 then
                            yield NarrativeFacts.CitationRef.render cMfact, mkMovedSource t2 (Some "mfact:prior@2")
                        if idx % 5 = 0 then
                            yield NarrativeFacts.CitationRef.render cView, mkMovedSource tFuture (Some "view:summary@2")
                        if idx % 3 = 2 then
                            yield NarrativeFacts.CitationRef.render cSess, mkMovedSource t2 (Some "session-rebound")
                        // Non-movable kinds in MovedViews must be ignored by both production and Custard
                        yield "f-fresh", mkMovedSource t1 (Some "ignored-fact-in-moved-views")
                        yield
                            NarrativeFacts.CitationRef.render cKnow,
                            mkMovedSource t1 (Some "ignored-knowledge-in-moved-views")
                    ]
                    |> Map.ofList

                let supersededKnowledge =
                    [
                        if idx % 2 = 1 then
                            yield
                                NarrativeFacts.CitationRef.render cKnow,
                                mkMovedSource t2 (Some(sprintf "knowledge:policies/doc-%d@2~bb" (idx % 6)))
                        // Non-knowledge entry in SupersededKnowledge must be ignored
                        yield
                            NarrativeFacts.CitationRef.render cView,
                            mkMovedSource t1 (Some "ignored-view-in-knowledge-map")
                    ]
                    |> Map.ofList

                let snap: NarrativeFacts.CitationStalenessSnapshot = {
                    Facts = facts
                    DerivedInputs = derived
                    MovedViews = movedViews
                    SupersededKnowledge = supersededKnowledge
                }

                let allSeven = [
                    cFactFresh
                    cFactChain
                    cFactSelf
                    cFactCycle
                    cFactDangling
                    cCalc
                    cFcst
                    cMfact
                    cView
                    cKnow
                    cSess
                ]

                let chosenCitations =
                    allSeven
                    |> List.mapi (fun i c -> i, c)
                    |> List.choose (fun (i, c) ->
                        if (idx + i) % 2 = 0 || i = (idx % allSeven.Length) then
                            Some c
                        else
                            None)

                let cutoff =
                    match idx % 5 with
                    | 0 -> None
                    | 1 -> Some(t1 - 10L)
                    | 2 -> Some t1
                    | 3 -> Some t2
                    | _ -> Some t3

                snap, chosenCitations, cutoff, tFuture

            let mutable scenarioCount = 0

            for idx in 0..189 do
                let snap, citations, cutoff, tFuture = buildSnapshotScenario idx
                let modelSnap = toModelSnapshot snap
                let modelCutoff = cutoff |> Option.map bigint |> toModelOpt
                let modelCitations = citations |> List.map toModelCitation

                // 1. Reachable fact IDs across all 7 citation kinds
                let prodReachable =
                    NarrativeFacts.CitationStaleness.reachableFactIds snap.DerivedInputs citations

                let kernelReachable = Bridge.reachableFactIdsKernel snap citations

                let oracleReachable =
                    Proved.reachable_fact_ids modelSnap.snap_derived_inputs modelCitations

                Expect.equal prodReachable oracleReachable (sprintf "reachableFactIds mismatch on scenario %d" idx)

                Expect.equal
                    kernelReachable
                    oracleReachable
                    (sprintf "reachableFactIdsKernel mismatch on scenario %d" idx)

                // 2. Effective head resolution on every fact in the snapshot + unknown id
                for fid in "f-unknown" :: (snap.Facts |> Map.toList |> List.map fst) do
                    let prodHead =
                        NarrativeFacts.CitationStaleness.resolveEffectiveHead cutoff snap.Facts fid

                    let kernelHead = Bridge.resolveEffectiveHeadKernel cutoff snap fid

                    let oracleHead =
                        Proved.resolve_effective_head modelCutoff modelSnap.snap_facts fid
                        |> ofModelOpt
                        |> Option.map ofModelFactNode

                    Expect.equal
                        prodHead
                        oracleHead
                        (sprintf "resolveEffectiveHead(%s) mismatch on scenario %d" fid idx)

                    Expect.equal
                        kernelHead
                        oracleHead
                        (sprintf "resolveEffectiveHeadKernel(%s) mismatch on scenario %d" fid idx)

                // 3. evaluateCitations + isStaleAt + Headline Theorem 1 iff spec
                let prodNotices =
                    NarrativeFacts.CitationStaleness.evaluateCitations cutoff snap citations

                let kernelNotices = Bridge.evaluateCitationsKernel cutoff snap citations

                let oracleNotices =
                    Proved.evaluate_citations modelCutoff modelSnap modelCitations
                    |> List.map ofModelNotice

                Expect.equal prodNotices oracleNotices (sprintf "evaluateCitations mismatch on scenario %d" idx)
                Expect.equal kernelNotices oracleNotices (sprintf "evaluateCitationsKernel mismatch on scenario %d" idx)

                let prodStale = NarrativeFacts.CitationStaleness.isStaleAt cutoff snap citations
                let oracleStale = Proved.is_stale_at modelCutoff modelSnap modelCitations
                let specStale = Proved.stale_at_spec modelCutoff modelSnap modelCitations
                Expect.equal prodStale oracleStale (sprintf "isStaleAt mismatch on scenario %d" idx)

                Expect.equal
                    oracleStale
                    specStale
                    (sprintf "staleness_iff_transitive_superseder spec mismatch on scenario %d" idx)

                Expect.equal (not prodNotices.IsEmpty) specStale "notices non-empty iff stale_at_spec"

                // 4. Withheld-head secret-rendering noninterference
                let snapPerturbedSecrets = {
                    snap with
                        Facts =
                            snap.Facts
                            |> Map.map (fun _ n ->
                                if n.Disclosable then
                                    n
                                else
                                    {
                                        n with
                                            Rendering = Some(sprintf "TOP-SECRET-MUTATED-%d" (idx * 997))
                                    })
                }

                let prodPerturbed =
                    NarrativeFacts.CitationStaleness.evaluateCitations cutoff snapPerturbedSecrets citations

                let oraclePerturbed =
                    Proved.evaluate_citations modelCutoff (toModelSnapshot snapPerturbedSecrets) modelCitations
                    |> List.map ofModelNotice

                Expect.equal prodPerturbed prodNotices "withheld head Rendering never leaks into production notices"
                Expect.equal oraclePerturbed oracleNotices "withheld head Rendering never leaks into Custard notices"

                // 5. Historical cutoff replay invariance under future restatements (AsOfTicks > cutoff)
                match cutoff with
                | None -> ()
                | Some cTicks when cTicks < tFuture ->
                    let futureNode: NarrativeFacts.BitemporalFactNode = {
                        FactId = "f-future-restatement"
                        AsOfTicks = tFuture + 100L
                        SupersededBy = None
                        Rendering = Some "£999999"
                        Disclosable = true
                    }

                    let snapWithFuture = {
                        snap with
                            Facts =
                                snap.Facts
                                |> Map.add "f-future-restatement" futureNode
                                |> Map.change
                                    "f-fresh"
                                    (Option.map (fun n -> {
                                        n with
                                            SupersededBy = Some "f-future-restatement"
                                    }))
                    }

                    Expect.equal
                        (NarrativeFacts.CitationStaleness.evaluateCitations cutoff snapWithFuture citations)
                        prodNotices
                        "future restatement after AsOf cutoff is invisible in production"

                    Expect.equal
                        (Proved.evaluate_citations modelCutoff (toModelSnapshot snapWithFuture) modelCitations
                         |> List.map ofModelNotice)
                        oracleNotices
                        "future restatement after AsOf cutoff is invisible in Custard"
                | _ -> ()

                // 6. Document-level staleness across nested Card -> Tabs -> Component + Metric spans
                let docForSnap: NarrativeDocument = {
                    Title = sprintf "DAG Document %d" idx
                    Subtitle = None
                    Sections = [
                        {
                            Id = "s-dag"
                            Heading = "DAG Section"
                            Subheading = None
                            Elements = [
                                Paragraph(
                                    citations
                                    |> List.truncate 2
                                    |> List.mapi (fun i c ->
                                        Metric(sprintf "M%d" i, "100", Some(NarrativeFacts.CitationRef.render c)))
                                )
                                Card {
                                    Heading = Some "Nested Card"
                                    Image = None
                                    Body = [
                                        Tabs [
                                            "Tab-1",
                                            [
                                                Component(
                                                    "dag-chart",
                                                    Map.ofList [
                                                        NarrativeFacts.FactRefsProp,
                                                        citations
                                                        |> List.skip (min 2 citations.Length)
                                                        |> List.map NarrativeFacts.CitationRef.render
                                                        |> String.concat ";"
                                                    ]
                                                )
                                            ]
                                        ]
                                    ]
                                }
                            ]
                        }
                    ]
                    Provenance = None
                    Lang = None
                    CanonicalUrl = None
                }

                let prodDocNotices =
                    NarrativeFacts.CitationStaleness.evaluateDocument cutoff snap docForSnap

                let modelDoc = toModelDocument docForSnap

                let oracleDocNotices =
                    Proved.evaluate_document modelCutoff modelSnap modelDoc
                    |> List.map ofModelNotice

                let oracleDocSpec = Proved.document_stale_at_spec modelCutoff modelSnap modelDoc
                Expect.equal prodDocNotices oracleDocNotices (sprintf "evaluateDocument mismatch on scenario %d" idx)

                Expect.equal
                    (not prodDocNotices.IsEmpty)
                    oracleDocSpec
                    "evaluateDocument non-empty iff document_stale_at_spec"

                scenarioCount <- scenarioCount + 1

            Expect.isTrue (scenarioCount >= 180) "exercised 180+ adversarial seven-kind DAG snapshots"

        testCaseAsync
            "NarrativeSupersession.restatementsIn with IBitemporalCitationInspector agrees with the Custard oracle across withheld sets, AsOf timestamps, and all seven citation kinds"
        <| async {
            let scope = TestScope.resolved "team-1640-restatements"
            let tBase = DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero)
            let tMid = tBase.AddHours 2.0
            let tLate = tBase.AddHours 5.0

            let mkNode
                (factId: string)
                (asOfTicks: int64)
                (supersededBy: string option)
                (rendering: string option)
                (disclosable: bool)
                : NarrativeFacts.BitemporalFactNode =
                {
                    FactId = factId
                    AsOfTicks = asOfTicks
                    SupersededBy = supersededBy
                    Rendering = rendering
                    Disclosable = disclosable
                }

            let mkMoved (movedAtTicks: int64) (detail: string option) : NarrativeFacts.BitemporalMovedSource = {
                MovedAtTicks = movedAtTicks
                Detail = detail
            }

            let snapshot: NarrativeFacts.CitationStalenessSnapshot = {
                Facts =
                    Map.ofList [
                        "f-direct-1", mkNode "f-direct-1" tBase.UtcTicks (Some "f-direct-2") (Some "£100") true
                        "f-direct-2", mkNode "f-direct-2" tMid.UtcTicks None (Some "£115") true
                        "f-mfact-in-1", mkNode "f-mfact-in-1" tBase.UtcTicks (Some "f-mfact-in-2") (Some "0.42") true
                        "f-mfact-in-2", mkNode "f-mfact-in-2" tLate.UtcTicks None (Some "0.51") false
                        "f-sess-in-1", mkNode "f-sess-in-1" tBase.UtcTicks (Some "f-sess-in-2") (Some "10") true
                        "f-sess-in-2", mkNode "f-sess-in-2" tMid.UtcTicks None (Some "12") true
                    ]
                DerivedInputs =
                    Map.ofList [
                        NarrativeFacts.CitationRef.Calc "gm@1/n", [ "f-direct-1" ]
                        NarrativeFacts.CitationRef.Forecast "fc@1/q3", [ "f-direct-2" ]
                        NarrativeFacts.CitationRef.ModelledFact "mf@1/seg", [ "f-mfact-in-1" ]
                        NarrativeFacts.CitationRef.View "vw@1/rev", [ "f-direct-2" ]
                        NarrativeFacts.CitationRef.Session("sess-9", "c-1"), [ "f-sess-in-1" ]
                    ]
                MovedViews =
                    Map.ofList [
                        "mfact:mf@1/seg", mkMoved tMid.UtcTicks (Some "mfact:mf@2/seg")
                        "session:sess-9:c-1", mkMoved tLate.UtcTicks (Some "session:sess-9:c-2")
                    ]
                SupersededKnowledge =
                    Map.ofList [
                        "knowledge:guides/ops@1~h1#0", mkMoved tMid.UtcTicks (Some "knowledge:guides/ops@2~h2")
                    ]
            }

            let doc: NarrativeDocument = {
                Title = "Seven-Kind Inspection Brief"
                Subtitle = Some "Cross-surface"
                Sections = [
                    {
                        Id = "s-main"
                        Heading = "Summary"
                        Subheading = None
                        Elements = [
                            Paragraph [
                                Metric("Direct", "£100", Some "f-direct-1")
                                Metric("Calc", "32%", Some "calc:gm@1/n")
                                Metric("Forecast", "£120", Some "fcst:fc@1/q3")
                            ]
                            Accordion [
                                "Nested Sources",
                                [
                                    Card {
                                        Heading = Some "Model & Session"
                                        Image = None
                                        Body = [
                                            Component(
                                                "multi-source-chart",
                                                Map.ofList [
                                                    NarrativeFacts.FactRefsProp,
                                                    "mfact:mf@1/seg,view:vw@1/rev;knowledge:guides/ops@1~h1#0 session:sess-9:c-1"
                                                    "title", "Combined Series"
                                                ]
                                            )
                                        ]
                                    }
                                ]
                            ]
                        ]
                    }
                ]
                Provenance = None
                Lang = Some "en-GB"
                CanonicalUrl = None
            }

            let mutable inspectCalls = 0

            let inspector =
                { new NarrativeSupersession.IBitemporalCitationInspector with
                    member _.Inspect(reqScope, principal, surface, _asOf, citations) = async {
                        inspectCalls <- inspectCalls + 1
                        Expect.equal reqScope scope "scope forwarded to inspector"
                        Expect.equal principal "analyst" "principal forwarded to inspector"
                        Expect.equal surface FactBrowse "surface forwarded to inspector"

                        let verdicts =
                            citations
                            |> List.map (fun c -> c, NarrativeSupersession.BitemporalCitationVerdict.Admitted)
                            |> Map.ofList

                        return {
                            NarrativeSupersession.BitemporalCitationInspection.Verdicts = verdicts
                            Snapshot = snapshot
                        }
                    }
                }

            let allRendered = [
                "f-direct-1"
                "calc:gm@1/n"
                "fcst:fc@1/q3"
                "mfact:mf@1/seg"
                "view:vw@1/rev"
                "knowledge:guides/ops@1~h1#0"
                "session:sess-9:c-1"
            ]

            let withheldSets = [
                Set.empty
                Set.ofList [ "f-direct-1" ]
                Set.ofList [ "f-direct-1"; "calc:gm@1/n" ]
                Set.ofList [ "mfact:mf@1/seg"; "knowledge:guides/ops@1~h1#0" ]
                Set.ofList [ "session:sess-9:c-1"; "mfact:mf@1/seg"; "f-direct-1"; "calc:gm@1/n" ]
                Set.ofList allRendered
            ]

            let asOfOptions = [
                None
                Some(tBase.AddMinutes -15.0)
                Some tBase
                Some tMid
                Some(tMid.AddHours 1.0)
                Some tLate
                Some(tLate.AddHours 3.0)
            ]

            let modelDoc = toModelDocument doc
            let modelSnap = toModelSnapshot snapshot

            for withheld in withheldSets do
                for asOf in asOfOptions do
                    let callsBefore = inspectCalls

                    let! prodNotices =
                        NarrativeSupersession.restatementsIn inspector scope "analyst" FactBrowse asOf withheld doc

                    let withheldList = Set.toList withheld
                    let asOfTicks = asOf |> Option.map (fun d -> d.ToUniversalTime().Ticks)

                    let kernelNotices = Bridge.restatementsInKernel withheldList asOfTicks snapshot doc

                    let oracleNotices =
                        Proved.restatements_in_document
                            withheldList
                            (asOfTicks |> Option.map bigint |> toModelOpt)
                            modelSnap
                            modelDoc
                        |> List.map ofModelNotice

                    Expect.equal
                        prodNotices
                        oracleNotices
                        "NarrativeSupersession.restatementsIn agrees with Custard oracle"

                    Expect.equal kernelNotices oracleNotices "restatementsInKernel agrees with Custard oracle"

                    if withheld = Set.ofList allRendered then
                        Expect.equal inspectCalls callsBefore "inspector is not called when all citations are withheld"
                        Expect.isEmpty prodNotices "all-withheld document emits zero restatement notices"
        }

        testCase
            "go-red mutant 1: Defect F1 staleness evaluator omitting Component traversal misses nested chart supersession and is caught by the Custard staleness differential"
        <| fun () ->
            let doc: NarrativeDocument = {
                Title = "Regional Margin Dashboard"
                Subtitle = Some "Q2 Review"
                Sections = [
                    {
                        Id = "sec-dashboard"
                        Heading = "Executive Overview"
                        Subheading = None
                        Elements = [
                            Paragraph [
                                Text "Current headline figure remains "
                                Metric("Current Anchor", "£500", Some "f-current")
                                Text "."
                            ]
                            Card {
                                Heading = Some "Breakdown Container"
                                Image = None
                                Body = [
                                    Accordion [
                                        "Segment Charts",
                                        [
                                            Tabs [
                                                "Margin Series",
                                                [
                                                    Component(
                                                        "bar-chart",
                                                        Map.ofList [
                                                            NarrativeFacts.FactRefsProp,
                                                            "f-chart-stale,mfact:margin_proj@1/north"
                                                            "title", "North Margin Trajectory"
                                                        ]
                                                    )
                                                ]
                                            ]
                                        ]
                                    ]
                                ]
                            }
                        ]
                    }
                ]
                Provenance = None
                Lang = Some "en-GB"
                CanonicalUrl = None
            }

            let mkNode
                (factId: string)
                (asOfTicks: int64)
                (supersededBy: string option)
                (rendering: string option)
                (disclosable: bool)
                : NarrativeFacts.BitemporalFactNode =
                {
                    FactId = factId
                    AsOfTicks = asOfTicks
                    SupersededBy = supersededBy
                    Rendering = rendering
                    Disclosable = disclosable
                }

            let snapshot: NarrativeFacts.CitationStalenessSnapshot = {
                Facts =
                    Map.ofList [
                        "f-current", mkNode "f-current" 100L None (Some "£500") true
                        "f-chart-stale", mkNode "f-chart-stale" 100L (Some "f-chart-v2") (Some "£310") true
                        "f-chart-v2", mkNode "f-chart-v2" 200L None (Some "£345") true
                        "f-proj-in-1", mkNode "f-proj-in-1" 100L (Some "f-proj-in-2") (Some "14%") true
                        "f-proj-in-2", mkNode "f-proj-in-2" 220L None (Some "16.5%") true
                    ]
                DerivedInputs =
                    Map.ofList [
                        NarrativeFacts.CitationRef.ModelledFact "margin_proj@1/north", [ "f-proj-in-1" ]
                    ]
                MovedViews = Map.empty
                SupersededKnowledge = Map.empty
            }

            let modelDoc = toModelDocument doc
            let modelSnap = toModelSnapshot snapshot

            let oracleNotices =
                Proved.evaluate_document Proved.ONone modelSnap modelDoc
                |> List.map ofModelNotice

            let prodNotices =
                NarrativeFacts.CitationStaleness.evaluateDocument None snapshot doc

            let mutantNotices = evaluateDocumentMutantOmittingComponent None snapshot doc

            let oracleMutantNotices =
                Proved.evaluate_document_omitting_component Proved.ONone modelSnap modelDoc
                |> List.map ofModelNotice

            let expected = [
                NarrativeFacts.RestatementNotice.FactSuperseded("f-chart-stale", "f-chart-v2", Some "£345")
                NarrativeFacts.RestatementNotice.FactSuperseded("f-proj-in-1", "f-proj-in-2", Some "16.5%")
            ]

            Expect.equal
                prodNotices
                expected
                "shipped evaluator flags both direct and ModelledFact supersessions inside nested Component"

            Expect.equal prodNotices oracleNotices "shipped evaluator agrees with proved Custard evaluate_document"
            Expect.isEmpty mutantNotices "Defect F1 omitted-Component mutant falsely reports document fresh"

            Expect.equal
                mutantNotices
                oracleMutantNotices
                "Defect F1 mutant matches F* constructive witness evaluate_document_omitting_component"

            Expect.notEqual mutantNotices oracleNotices "differential comparison catches Defect F1 staleness mutant"

        testCase
            "go-red mutant 2: Defect F1 redactor omitting Component traversal leaks denied factRefs bindings inside nested containers and is caught by the Custard redaction differential"
        <| fun () ->
            let doc: NarrativeDocument = {
                Title = "Regional Disclosure Brief"
                Subtitle = Some "Q2"
                Sections = [
                    {
                        Id = "sec-disclosure"
                        Heading = "Margin Breakdown"
                        Subheading = None
                        Elements = [
                            Paragraph [ Text "Headline margin: "; Metric("Margin", "42.7%", Some "f-secret") ]
                            Card {
                                Heading = Some "Region Card"
                                Image = None
                                Body = [
                                    Tabs [
                                        "Breakdown",
                                        [
                                            Component(
                                                "bar-chart",
                                                Map.ofList [
                                                    NarrativeFacts.FactRefsProp,
                                                    "f-open,f-secret;session:sess-1:commit-secret"
                                                    "chart.title", "Margin by Region"
                                                    "chart.points", "North=42.7"
                                                ]
                                            )
                                        ]
                                    ]
                                ]
                            }
                        ]
                    }
                ]
                Provenance = None
                Lang = Some "en-GB"
                CanonicalUrl = None
            }

            let denied =
                Map.ofList [ "f-secret", "Internal"; "session:sess-1:commit-secret", "SessionRestricted" ]

            let modelDoc = toModelDocument doc
            let modelDenied = toModelProps denied

            let oracleRedactedModel = Proved.redact_denied_facts modelDenied modelDoc
            let oracleRedactedDoc = ofModelDocument oracleRedactedModel
            let prodRedacted = NarrativeFacts.redactDeniedFacts denied doc
            let mutantRedacted = redactDeniedFactsMutantOmittingComponent denied doc
            let mutantRedactedModel = toModelDocument mutantRedacted

            let oracleMutantModel =
                Proved.redact_denied_facts_omitting_component modelDenied modelDoc

            Expect.equal
                prodRedacted
                oracleRedactedDoc
                "shipped redactor agrees with proved Custard redact_denied_facts"

            Expect.equal
                mutantRedactedModel
                oracleMutantModel
                "Defect F1 mutant matches F* constructive witness redact_denied_facts_omitting_component"

            // Mutant masks inline Metric("42.7%") yet leaks both denied bindings in Component factRefs
            Expect.isTrue
                (Proved.all_denied_metrics_masked modelDenied mutantRedactedModel)
                "mutant still masks inline Metric spans, showing why metric-only tests missed Defect F1"

            let mutantSurvivingCompRefs = Proved.component_refs_in_document mutantRedactedModel
            Expect.contains mutantSurvivingCompRefs "f-secret" "Defect F1 mutant leaks f-secret in Component factRefs"

            Expect.contains
                mutantSurvivingCompRefs
                "session:sess-1:commit-secret"
                "Defect F1 mutant leaks denied session ref in Component factRefs"

            Expect.notEqual mutantRedacted oracleRedactedDoc "Custard redaction differential catches Defect F1 mutant"

            // Shipped redactor scrubs both denied bindings, keeps f-open and title, stamps withheld, and preserves shape
            Expect.equal
                (Proved.component_refs_in_document oracleRedactedModel)
                [ "f-open" ]
                "sound redactor retains only f-open in Component factRefs"

            Expect.equal
                (Proved.unmasked_refs_in_document modelDenied (toModelDocument prodRedacted))
                [ "f-open" ]
                "zero denied references remain unmasked anywhere in shipped redacted document"

            Expect.isTrue
                (Proved.same_doc_shape modelDenied modelDoc (toModelDocument prodRedacted))
                "shipped redactor preserves Card -> Tabs -> Component document shape"
    ]