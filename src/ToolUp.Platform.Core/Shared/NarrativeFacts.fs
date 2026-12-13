// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The references a narrative cites, as one typed algebra.
///
/// The wiring that turns a knowledge bank of prose and a fact base from
/// two parallel stores into one graph (plan D4): a narrative *references*
/// what it states (an `InlineSpan.Metric`'s optional reference, a chart
/// `Component`'s `factRefs` binding) rather than copying it, so citing a
/// narrative transitively cites its references and a superseded fact
/// mechanically identifies every stale narrative that quotes it.
///
/// This module is the pure, dependency-free walk over that reference set:
/// it collects the references a document / section cites, reads each as a
/// `CitationRef` of one of seven kinds, writes a set of them into chunk
/// metadata and reads it back, and — given a set of ids known to be
/// superseded — flags the citing document for staleness. Flagging only: a
/// superseded fact never rewrites a narrative (plan D4). References are
/// opaque strings, so this module takes no dependency on the fact
/// companion's types (GP 1); a caller holding the fact store resolves the
/// supersession heads and passes them in.
module ToolUp.Platform.Narrative.NarrativeFacts

/// A narrative flagged as potentially stale because it cites a fact that
/// has been superseded. Discovery / flagging only (plan D4) — the
/// document is never rewritten. `SupersededByFactId` is the id that
/// superseded the cited fact (its lineage's current head) when the caller
/// knew it, `None` otherwise.
type StaleNarrativeFlag = {
    /// The superseded fact id the narrative cites.
    SupersededFactId: string
    /// The fact that superseded it (the lineage's current head), when known.
    SupersededByFactId: string option
}

/// The `Component` prop carrying the references a chart draws from: a list
/// separated by commas, semicolons or whitespace.
[<Literal>]
let FactRefsProp = "factRefs"

/// The `Component` prop a redacted chart names its withheld bindings in.
[<Literal>]
let WithheldProp = "withheld"

/// The references a `Component`'s `factRefs` value binds, in order.
let componentReferences (value: string) : string list =
    value.Split([| ','; ' '; ';'; '\n'; '\r'; '\t' |], System.StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray

/// One reference a narrative cites, by kind. A Fact is cited by its bare id;
/// every other kind is written `<kind>:<id>`, and a query commitment of a
/// session `session:<session id>:<commitment>`. The union is closed: a
/// reference of any other kind does not read as a `CitationRef`, and a door
/// that judges citations refuses it.
[<RequireQualifiedAccess>]
type CitationRef =
    /// A Fact, by its content-addressed id.
    | Fact of factId: string
    /// An authorised calculation (`calc:<id>`).
    | Calc of id: string
    /// A declared or model-backed forecast (`fcst:<id>`).
    | Forecast of id: string
    /// A published model output (`mfact:<id>`).
    | ModelledFact of id: string
    /// A point read through a declared view (`view:<id>`).
    | View of id: string
    /// A passage of a declared knowledge collection (`knowledge:<id>`).
    | Knowledge of id: string
    /// A query commitment within a session
    /// (`session:<session id>:<commitment>`). A session id carries no `:`.
    | Session of sessionId: string * commitment: string

/// The spelling, parsing and metadata codec of `CitationRef`.
[<RequireQualifiedAccess>]
module CitationRef =

    /// The kind name of a Fact reference.
    [<Literal>]
    let FactKind = NarrativeCitation.FactKind

    /// The prefix of an authorised calculation.
    [<Literal>]
    let CalcKind = "calc"

    /// The prefix of a forecast.
    [<Literal>]
    let ForecastKind = "fcst"

    /// The prefix of a published model output.
    [<Literal>]
    let ModelledFactKind = "mfact"

    /// The prefix of a view point.
    [<Literal>]
    let ViewKind = "view"

    /// The prefix of a knowledge passage.
    [<Literal>]
    let KnowledgeKind = NarrativeCitation.KnowledgeKind

    /// The prefix of a session's query commitment.
    [<Literal>]
    let SessionKind = "session"

    /// The kind name of `citation`: `fact` for a Fact, else its prefix.
    let kind (citation: CitationRef) : string =
        match citation with
        | CitationRef.Fact _ -> FactKind
        | CitationRef.Calc _ -> CalcKind
        | CitationRef.Forecast _ -> ForecastKind
        | CitationRef.ModelledFact _ -> ModelledFactKind
        | CitationRef.View _ -> ViewKind
        | CitationRef.Knowledge _ -> KnowledgeKind
        | CitationRef.Session _ -> SessionKind

    /// The reference as a narrative writes it: the bare id of a Fact,
    /// `<kind>:<id>` for every other kind.
    let render (citation: CitationRef) : string =
        match citation with
        | CitationRef.Fact id -> id
        | CitationRef.Session(sessionId, commitment) -> sprintf "%s:%s:%s" SessionKind sessionId commitment
        | CitationRef.Calc id
        | CitationRef.Forecast id
        | CitationRef.ModelledFact id
        | CitationRef.View id
        | CitationRef.Knowledge id -> kind citation + ":" + id

    /// Read a reference as a narrative writes it. `None` for an empty
    /// reference, a kind outside the seven, a kind with an empty id, and a
    /// session reference without both its session id and its commitment.
    let tryParse (reference: string) : CitationRef option =
        if System.String.IsNullOrWhiteSpace reference then
            None
        else
            match reference.IndexOf ':' with
            | -1 -> Some(CitationRef.Fact reference)
            | 0 -> None
            | i ->
                let id = reference.Substring(i + 1)

                match reference.Substring(0, i) with
                | _ when id = "" -> None
                | CalcKind -> Some(CitationRef.Calc id)
                | ForecastKind -> Some(CitationRef.Forecast id)
                | ModelledFactKind -> Some(CitationRef.ModelledFact id)
                | ViewKind -> Some(CitationRef.View id)
                | KnowledgeKind -> Some(CitationRef.Knowledge id)
                | SessionKind ->
                    match id.IndexOf ':' with
                    | j when j > 0 && j < id.Length - 1 ->
                        Some(CitationRef.Session(id.Substring(0, j), id.Substring(j + 1)))
                    | _ -> None
                | _ -> None

    /// Each of `references` read, in order: the citations, and the references
    /// that do not read as one.
    let parseAll (references: string seq) : CitationRef list * string list =
        let read = references |> List.ofSeq |> List.map (fun r -> r, tryParse r)

        read |> List.choose snd, read |> List.filter (snd >> Option.isNone) |> List.map fst

    let private escape (reference: string) =
        reference.Replace("%", "%25").Replace(",", "%2C")

    let private unescape (entry: string) =
        entry.Replace("%2C", ",").Replace("%2c", ",").Replace("%25", "%")

    /// `citations` as chunk metadata writes them (`ChunkMetadata.FactRefsKey`):
    /// each rendered, `%` and `,` escaped, joined by `,`. A list of bare Fact
    /// ids is written exactly as the comma-separated list it always was.
    let encodeMetadata (citations: CitationRef list) : string =
        citations |> List.map (render >> escape) |> String.concat ","

    /// Chunk metadata read back: each entry's reference, and whether it reads
    /// as a citation (`Ok`) or not (`Error` with the reference). Reads both
    /// what `encodeMetadata` writes and the bare comma-separated Fact ids a
    /// chunk indexed before it carried other kinds.
    let decodeMetadata (value: string) : Result<CitationRef, string> list =
        value.Split([| ',' |], System.StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray
        |> List.map (fun entry -> entry.Trim())
        |> List.filter (fun entry -> entry <> "")
        |> List.map (fun entry ->
            let reference = unescape entry

            match tryParse reference with
            | Some citation -> Ok citation
            | None -> Error reference)

/// The references one inline span cites (recursing into `Link` content).
/// Only a `Metric` with `Some factRef` contributes.
let rec factRefsInSpan (span: InlineSpan) : string list =
    match span with
    | Metric(_, _, Some factRef) -> [ factRef ]
    | Metric(_, _, None) -> []
    | Link(_, spans) -> spans |> List.collect factRefsInSpan
    | Text _
    | Emphasis _
    | Strong _
    | Code _
    | Image _
    | Br -> []

/// The references one block element cites, recursing through every
/// span-bearing and element-bearing case (list bodies, table cells, card /
/// accordion / tab nested bodies) and reading a chart `Component`'s
/// `factRefs` binding.
let rec factRefsInElement (element: NarrativeElement) : string list =
    match element with
    | Paragraph spans
    | Heading(_, spans)
    | Callout(_, spans)
    | Blockquote(_, spans) -> spans |> List.collect factRefsInSpan
    | BulletList items
    | OrderedList items -> items |> List.collect (List.collect factRefsInSpan)
    | KeyValueGrid pairs -> pairs |> List.collect (fun (_, spans) -> spans |> List.collect factRefsInSpan)
    | Table(_, rows) -> rows |> List.collect (List.collect (List.collect factRefsInSpan))
    | Card spec -> spec.Body |> List.collect factRefsInElement
    | Accordion panels
    | Tabs panels -> panels |> List.collect (fun (_, body) -> body |> List.collect factRefsInElement)
    | CodeBlock _
    | Divider
    | Video _
    | Audio _
    | ImageGallery _
    | Embed _ -> []
    | Component(_, props) ->
        match props.TryFind FactRefsProp with
        | Some value -> componentReferences value
        | None -> []

/// The distinct references cited anywhere in one section.
let factRefsInSection (section: NarrativeSection) : Set<string> =
    section.Elements |> List.collect factRefsInElement |> Set.ofList

/// The distinct references cited anywhere in a document.
let factRefs (document: NarrativeDocument) : Set<string> =
    document.Sections
    |> List.collect (fun s -> s.Elements |> List.collect factRefsInElement)
    |> Set.ofList

/// Whether a document cites the given reference, in a `Metric` span or a
/// chart binding.
let cites (factId: string) (document: NarrativeDocument) : bool =
    factRefs document |> Set.contains factId

/// Flag every superseded fact a document cites. `supersededBy` maps each
/// known-superseded fact id to the id that superseded it (its lineage's
/// current head), or `None` when the caller doesn't know the head. The
/// result carries one flag per cited-and-superseded fact; a document that
/// cites none returns `[]`. Flagging only — the document is never rewritten
/// (plan D4).
let staleFlags (supersededBy: Map<string, string option>) (document: NarrativeDocument) : StaleNarrativeFlag list =
    let cited = factRefs document

    supersededBy
    |> Map.toList
    |> List.filter (fun (factId, _) -> cited.Contains factId)
    |> List.map (fun (factId, head) -> {
        SupersededFactId = factId
        SupersededByFactId = head
    })

// ─── Disclosure redaction ────────────────────────────────────────────
//
// The tool-result egress door: a narrative returned to the AI model as a
// tool result must not carry the *value* of a fact the disclosure gate
// denied. The walk below replaces each denied `Metric` span's value with a
// non-disclosive marker naming the policy — a typed refusal, not an empty
// result, so the model can explain *that* a value exists but is restricted
// without ever seeing it. The span keeps its label and fact ref (ids are
// content hashes, not values), so transitive citation stays intact. A chart
// cannot keep a denied binding — it would draw the value — so the binding
// is dropped from its `factRefs` and named in its `withheld` prop instead,
// the chart and its other props unchanged.
// Fact-companion-free like the rest of this module: `denied` maps opaque
// fact ids to the policy ref that denied them.

/// The marker a denied `Metric` span's value is replaced with. Names the
/// policy, never the value.
let notDisclosableMarker (policyRef: string) : string =
    sprintf "[not disclosable under policy %s]" policyRef

/// Redact one inline span (recursing into `Link` content). Only a `Metric`
/// whose `factRef` appears in `denied` changes.
let rec redactSpan (denied: Map<string, string>) (span: InlineSpan) : InlineSpan =
    match span with
    | Metric(label, _, Some factRef) ->
        match denied.TryFind factRef with
        | Some policyRef -> Metric(label, notDisclosableMarker policyRef, Some factRef)
        | None -> span
    | Link(href, spans) -> Link(href, spans |> List.map (redactSpan denied))
    | Metric(_, _, None)
    | Text _
    | Emphasis _
    | Strong _
    | Code _
    | Image _
    | Br -> span

/// `element` with `span` applied to every inline span it holds directly and
/// `child` to every element it nests, through every span-bearing and
/// element-bearing case — the write twin of `factRefsInElement`, so the
/// walks over a document cover the same cases and cannot drift. A leaf
/// carrying no span, and a `Component`, are returned unchanged: a component's
/// references are a prop, which each walk treats on its own terms.
let private mapElementParts
    (span: InlineSpan -> InlineSpan)
    (child: NarrativeElement -> NarrativeElement)
    (element: NarrativeElement)
    : NarrativeElement =
    let spans = List.map span

    match element with
    | Paragraph s -> Paragraph(spans s)
    | Heading(level, s) -> Heading(level, spans s)
    | Callout(kind, s) -> Callout(kind, spans s)
    | Blockquote(cite, s) -> Blockquote(cite, spans s)
    | BulletList items -> BulletList(items |> List.map spans)
    | OrderedList items -> OrderedList(items |> List.map spans)
    | KeyValueGrid pairs -> KeyValueGrid(pairs |> List.map (fun (k, s) -> k, spans s))
    | Table(header, rows) -> Table(header, rows |> List.map (List.map spans))
    | Card spec ->
        Card {
            spec with
                Body = spec.Body |> List.map child
        }
    | Accordion panels -> Accordion(panels |> List.map (fun (t, body) -> t, body |> List.map child))
    | Tabs panels -> Tabs(panels |> List.map (fun (t, body) -> t, body |> List.map child))
    | CodeBlock _
    | Divider
    | Video _
    | Audio _
    | ImageGallery _
    | Embed _
    | Component _ -> element

/// `document` with `element` applied to every top-level element of every
/// section.
let private mapElements (element: NarrativeElement -> NarrativeElement) (document: NarrativeDocument) = {
    document with
        Sections =
            document.Sections
            |> List.map (fun section -> {
                section with
                    Elements = section.Elements |> List.map element
            })
}

/// Redact one block element, recursing through every span-bearing and
/// element-bearing case. A chart bound to a denied reference drops the
/// binding and names it in its `withheld` prop.
let rec redactElement (denied: Map<string, string>) (element: NarrativeElement) : NarrativeElement =
    match element with
    | Component(name, props) ->
        match props.TryFind FactRefsProp with
        | None -> element
        | Some value ->
            let bound = componentReferences value
            let refused = bound |> List.choose denied.TryFind |> List.distinct

            match refused with
            | [] -> element
            | refused ->
                let props =
                    match bound |> List.filter (denied.ContainsKey >> not) with
                    | [] -> props.Remove FactRefsProp
                    | kept -> props.Add(FactRefsProp, String.concat "," kept)

                Component(name, props.Add(WithheldProp, refused |> List.map notDisclosableMarker |> String.concat " "))
    | _ -> mapElementParts (redactSpan denied) (redactElement denied) element

/// Redact every denied fact value in a document. `denied` maps each denied
/// fact id to the policy ref that denied it; a document citing none of
/// them returns structurally unchanged.
let redactDeniedFacts (denied: Map<string, string>) (document: NarrativeDocument) : NarrativeDocument =
    if Map.isEmpty denied then
        document
    else
        mapElements (redactElement denied) document

// ─── Staleness marking ───────────────────────────────────────────────
//
// The read twin of `staleFlags`: a door serving a narrative that cites a
// superseded fact marks each `Metric` span citing one, keeping the stated
// value (it was disclosed; it is no longer the current figure) and
// appending the door's marker to it. Flagging only (plan D4): the stored
// narrative is never rewritten, and nothing but the span's stated value
// changes.

/// Mark one inline span (recursing into `Link` content). Only a `Metric`
/// whose `factRef` is in `stale` changes: `marker` is appended to its
/// stated value.
let rec private markStaleSpan (stale: Set<string>) (marker: string) (span: InlineSpan) : InlineSpan =
    match span with
    | Metric(label, value, Some factRef) when stale.Contains factRef -> Metric(label, value + marker, Some factRef)
    | Link(href, spans) -> Link(href, spans |> List.map (markStaleSpan stale marker))
    | Metric _
    | Text _
    | Emphasis _
    | Strong _
    | Code _
    | Image _
    | Br -> span

/// `document` with every `Metric` span citing a fact `flags` names marked:
/// `marker` appended to its stated value, the value itself kept. A chart
/// keeps its bindings. No flag returns `document` unchanged.
let markStale (marker: string) (flags: StaleNarrativeFlag list) (document: NarrativeDocument) : NarrativeDocument =
    match flags with
    | [] -> document
    | flags ->
        let stale = flags |> List.map _.SupersededFactId |> Set.ofList

        let rec element (e: NarrativeElement) =
            mapElementParts (markStaleSpan stale marker) element e

        mapElements element document