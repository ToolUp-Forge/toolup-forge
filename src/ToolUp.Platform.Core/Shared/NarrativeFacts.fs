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

// ─── Bitemporal narrative versioning & structured restatement algebra ────────

/// One immutable document/narrative version's bitemporal visibility window in
/// UTC ticks, suitable for pure transaction-time (`AsOf`) and valid-time
/// (`ValidFrom` / `ValidTo`) filtering.
type BitemporalVersionWindow = {
    /// 1-based lineage version number.
    Version: int
    /// Transaction timestamp (UTC ticks) when this version was committed.
    AsOfTicks: int64
    /// Optional valid-time start (UTC ticks) of the report/narrative period.
    ValidFromTicks: int64 option
    /// Optional valid-time end (UTC ticks) of the report/narrative period.
    ValidToTicks: int64 option
    /// Transaction timestamp (UTC ticks) when a later version superseded this one.
    SupersededAtTicks: int64 option
}

/// Pure bitemporal visibility predicate over `BitemporalVersionWindow`.
[<RequireQualifiedAccess>]
module BitemporalVersionWindow =

    /// Whether valid-time window `[wFrom, wTo]` satisfies optional query bounds
    /// `[qFrom, qTo]`. When the query specifies at least one valid-time bound,
    /// an undated version (carrying neither `ValidFromTicks` nor `ValidToTicks`)
    /// is excluded; dated versions match by interval overlap.
    let validTimeMatches
        (queryValidFromTicks: int64 option)
        (queryValidToTicks: int64 option)
        (versionValidFromTicks: int64 option)
        (versionValidToTicks: int64 option)
        : bool =
        match queryValidFromTicks, queryValidToTicks with
        | None, None -> true
        | _ when versionValidFromTicks.IsNone && versionValidToTicks.IsNone -> false
        | qFromOpt, qToOpt ->
            let afterLower =
                match qFromOpt, versionValidToTicks with
                | Some qFrom, Some vTo -> vTo >= qFrom
                | Some qFrom, None ->
                    match versionValidFromTicks with
                    | Some vFrom -> vFrom >= qFrom
                    | None -> false
                | None, _ -> true

            let beforeUpper =
                match qToOpt, versionValidFromTicks with
                | Some qTo, Some vFrom -> vFrom <= qTo
                | Some qTo, None ->
                    match versionValidToTicks with
                    | Some vTo -> vTo <= qTo
                    | None -> false
                | None, _ -> true

            afterLower && beforeUpper

    /// Whether version `window` is visible at transaction time `asOfTicks`
    /// (`None` = current head `SupersededAtTicks.IsNone`; `Some t` =
    /// `AsOfTicks <= t && (SupersededAtTicks.IsNone || SupersededAtTicks > t)`)
    /// and within optional valid-time bounds `[validFromTicks, validToTicks]`.
    let isVisibleAt
        (asOfTicks: int64 option)
        (validFromTicks: int64 option)
        (validToTicks: int64 option)
        (window: BitemporalVersionWindow)
        : bool =
        let txVisible =
            match asOfTicks with
            | None -> window.SupersededAtTicks.IsNone
            | Some cutoff ->
                window.AsOfTicks <= cutoff
                && (match window.SupersededAtTicks with
                    | None -> true
                    | Some sup -> sup > cutoff)

        txVisible
        && validTimeMatches validFromTicks validToTicks window.ValidFromTicks window.ValidToTicks

/// Helpers for attaching valid-time period bounds to `NarrativeProvenance`,
/// naming version-isolated chunk ids, and stamping/evaluating chunk bitemporal
/// metadata without mutating existing record definitions.
[<RequireQualifiedAccess>]
module NarrativeTemporal =

    /// Chunk metadata key holding the catalog scope / container of a versioned document.
    [<Literal>]
    let KbScopeKey = "_kbScope"

    /// Chunk metadata key holding the stable lineage document id.
    [<Literal>]
    let DocIdKey = "_docId"

    /// Chunk metadata key holding the 1-based integer document version.
    [<Literal>]
    let DocVersionKey = "_docVersion"

    /// Chunk metadata key holding the version's transaction-time `AsOf` in UTC ticks.
    [<Literal>]
    let AsOfTicksKey = "_asOfTicks"

    /// Chunk metadata key holding the version's optional valid-time start in UTC ticks.
    [<Literal>]
    let ValidFromTicksKey = "_validFromTicks"

    /// Chunk metadata key holding the version's optional valid-time end in UTC ticks.
    [<Literal>]
    let ValidToTicksKey = "_validToTicks"

    /// Chunk metadata key holding the optional supersession timestamp in UTC ticks.
    [<Literal>]
    let SupersededAtTicksKey = "_supersededAtTicks"

    /// `NarrativeProvenance.SettingsDisplay` key storing valid-time start ISO-8601 UTC text.
    [<Literal>]
    let ValidFromDisplayKey = "_validFrom"

    /// `NarrativeProvenance.SettingsDisplay` key storing valid-time end ISO-8601 UTC text.
    [<Literal>]
    let ValidToDisplayKey = "_validTo"

    [<Literal>]
    let private VersionMarker = ":v:"

    let private tryParseDto (raw: string) : System.DateTimeOffset option =
        if System.String.IsNullOrWhiteSpace raw then
            None
        else
            match
                System.DateTimeOffset.TryParse(
                    raw.Trim(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    ||| System.Globalization.DateTimeStyles.AdjustToUniversal
                )
            with
            | true, dto -> Some dto
            | false, _ -> None

    let private tryParseInt64 (raw: string) : int64 option =
        match System.Int64.TryParse raw with
        | true, v -> Some v
        | false, _ -> None

    let private tryParseInt32 (raw: string) : int option =
        match System.Int32.TryParse raw with
        | true, v when v >= 1 -> Some v
        | _ -> None

    /// Attach optional valid-time `[validFrom, validTo]` bounds to `provenance`
    /// via `SettingsDisplay` without altering `SettingsKey` provenance deduplication.
    let withValidPeriod
        (validFrom: System.DateTimeOffset option)
        (validTo: System.DateTimeOffset option)
        (provenance: NarrativeProvenance)
        : NarrativeProvenance =
        let cleaned =
            provenance.SettingsDisplay
            |> List.filter (fun (k, _) -> k <> ValidFromDisplayKey && k <> ValidToDisplayKey)

        let extras = [
            match validFrom with
            | Some vf -> ValidFromDisplayKey, vf.ToUniversalTime().ToString("O")
            | None -> ()
            match validTo with
            | Some vt -> ValidToDisplayKey, vt.ToUniversalTime().ToString("O")
            | None -> ()
        ]

        {
            provenance with
                SettingsDisplay = cleaned @ extras
        }

    /// Extract optional `(ValidFrom, ValidTo)` valid-time bounds from `provenance`.
    let tryValidPeriod (provenance: NarrativeProvenance) : System.DateTimeOffset option * System.DateTimeOffset option =
        let tryFindKey (names: string list) =
            provenance.SettingsDisplay
            |> List.tryPick (fun (k, v) ->
                if
                    names
                    |> List.exists (fun n -> System.String.Equals(k, n, System.StringComparison.OrdinalIgnoreCase))
                then
                    tryParseDto v
                else
                    None)

        let explicitFrom = tryFindKey [ ValidFromDisplayKey; "validFrom"; "periodFrom" ]
        let explicitTo = tryFindKey [ ValidToDisplayKey; "validTo"; "periodTo" ]

        if explicitFrom.IsSome || explicitTo.IsSome then
            explicitFrom, explicitTo
        else
            let fromRange =
                provenance.SettingsDisplay
                |> List.tryPick (fun (k, v) ->
                    if
                        System.String.Equals(k, "period", System.StringComparison.OrdinalIgnoreCase)
                        && v.Contains ".."
                    then
                        let idx = v.IndexOf("..", System.StringComparison.Ordinal)
                        let left = tryParseDto (v.Substring(0, idx))
                        let right = tryParseDto (v.Substring(idx + 2))

                        if left.IsSome || right.IsSome then
                            Some(left, right)
                        else
                            None
                    else
                        None)

            match fromRange with
            | Some pair -> pair
            | None -> None, None

    /// Return `(AsOf, ValidFrom, ValidTo)` for `provenance`, reading `AsOf`
    /// from `provenance.GeneratedAt` (UTC) and valid-time bounds via `tryValidPeriod`.
    let windowOf
        (provenance: NarrativeProvenance)
        : System.DateTimeOffset * System.DateTimeOffset option * System.DateTimeOffset option =
        let validFrom, validTo = tryValidPeriod provenance
        provenance.GeneratedAt.ToUniversalTime(), validFrom, validTo

    /// Build a version-isolated document prefix `{docId}:v:{version}` so each
    /// narrative version's chunks coexist in dense and sparse indexes for
    /// historical `AsOf` replay while keeping `ChunkId.tryParse` parent-child
    /// resolution intact within each version.
    let versionedDocumentId (docId: string) (version: int) : string =
        sprintf "%s%s%d" docId VersionMarker version

    /// Split `{docId}:v:{version}` back into `(docId, Some version)`, or
    /// `(rawDocId, None)` for unversioned document ids.
    let trySplitVersionedDocumentId (rawDocId: string) : string * int option =
        if isNull rawDocId then
            "", None
        else
            let at = rawDocId.LastIndexOf(VersionMarker, System.StringComparison.Ordinal)

            if at <= 0 then
                rawDocId, None
            else
                match tryParseInt32 (rawDocId.Substring(at + VersionMarker.Length)) with
                | Some v -> rawDocId.Substring(0, at), Some v
                | None -> rawDocId, None

    /// Stamp bitemporal lineage and window keys onto chunk `metadata`.
    let stampVersionMetadata
        (kbScope: string)
        (docId: string)
        (version: int)
        (asOf: System.DateTimeOffset)
        (validFrom: System.DateTimeOffset option)
        (validTo: System.DateTimeOffset option)
        (supersededAt: System.DateTimeOffset option)
        (metadata: Map<string, string>)
        : Map<string, string> =
        let baseMeta =
            metadata
                .Add(KbScopeKey, kbScope)
                .Add(DocIdKey, docId)
                .Add(DocVersionKey, string version)
                .Add(AsOfTicksKey, string (asOf.ToUniversalTime().Ticks))

        let withFrom =
            match validFrom with
            | Some vf -> baseMeta.Add(ValidFromTicksKey, string (vf.ToUniversalTime().Ticks))
            | None -> baseMeta.Remove ValidFromTicksKey

        let withTo =
            match validTo with
            | Some vt -> withFrom.Add(ValidToTicksKey, string (vt.ToUniversalTime().Ticks))
            | None -> withFrom.Remove ValidToTicksKey

        match supersededAt with
        | Some sup -> withTo.Add(SupersededAtTicksKey, string (sup.ToUniversalTime().Ticks))
        | None -> withTo.Remove SupersededAtTicksKey

    /// Extract `(kbScopeOpt, docId, version, fallbackWindow)` when `metadata`
    /// identifies a bitemporally versioned chunk.
    let tryReadChunkVersion
        (metadata: Map<string, string>)
        : (string option * string * int * BitemporalVersionWindow) option =
        match metadata.TryFind DocIdKey, metadata.TryFind DocVersionKey |> Option.bind tryParseInt32 with
        | Some docId, Some version ->
            let asOfTicks =
                metadata.TryFind AsOfTicksKey
                |> Option.bind tryParseInt64
                |> Option.defaultValue 0L

            let validFromTicks = metadata.TryFind ValidFromTicksKey |> Option.bind tryParseInt64
            let validToTicks = metadata.TryFind ValidToTicksKey |> Option.bind tryParseInt64

            let supersededTicks =
                metadata.TryFind SupersededAtTicksKey |> Option.bind tryParseInt64

            Some(
                metadata.TryFind KbScopeKey,
                docId,
                version,
                {
                    Version = version
                    AsOfTicks = asOfTicks
                    ValidFromTicks = validFromTicks
                    ValidToTicks = validToTicks
                    SupersededAtTicks = supersededTicks
                }
            )
        | _ -> None

    /// Evaluate temporal chunk metadata directly when no catalog ledger overrides it.
    /// Chunks carrying no temporal metadata remain visible for head and `AsOf`
    /// queries unless an explicit valid-time filter was requested.
    let metadataAdmits
        (asOfTicks: int64 option)
        (validFromTicks: int64 option)
        (validToTicks: int64 option)
        (metadata: Map<string, string>)
        : bool =
        match tryReadChunkVersion metadata with
        | Some(_, _, _, window) -> BitemporalVersionWindow.isVisibleAt asOfTicks validFromTicks validToTicks window
        | None ->
            let rawAsOf = metadata.TryFind AsOfTicksKey |> Option.bind tryParseInt64
            let rawFrom = metadata.TryFind ValidFromTicksKey |> Option.bind tryParseInt64
            let rawTo = metadata.TryFind ValidToTicksKey |> Option.bind tryParseInt64
            let rawSup = metadata.TryFind SupersededAtTicksKey |> Option.bind tryParseInt64

            if rawAsOf.IsNone && rawFrom.IsNone && rawTo.IsNone && rawSup.IsNone then
                validFromTicks.IsNone && validToTicks.IsNone
            else
                BitemporalVersionWindow.isVisibleAt asOfTicks validFromTicks validToTicks {
                    Version = 1
                    AsOfTicks = defaultArg rawAsOf 0L
                    ValidFromTicks = rawFrom
                    ValidToTicks = rawTo
                    SupersededAtTicks = rawSup
                }

/// Structured restatement or moved-source notice attached to a retrieved
/// passage without rewriting its original prose.
[<RequireQualifiedAccess>]
type RestatementNotice =
    /// A cited Fact (directly, via a chart `Component`'s `factRefs`, or
    /// transitively via `Calc`, `Forecast`, or `View` inputs) was superseded at
    /// or before the query's `AsOf` and the caller's disclosure gate admits the
    /// superseding head Fact.
    | FactSuperseded of supersededFactId: string * currentHeadFactId: string * currentRendering: string option
    /// One or more cited Facts were superseded at or before `AsOf`, but their
    /// superseding head Facts are withheld from the caller (or unresolvable):
    /// reports only the count so neither the restricted figure nor its head id leaks.
    | FactRestatementWithheld of count: int
    /// A cited declared view, calculation/forecast definition, or table-run
    /// Merkle watermark moved at or before `AsOf`.
    | ViewMoved of reference: string * detail: string option
    /// A cited knowledge collection passage moved to a later document version
    /// or content hash at or before `AsOf`.
    | KnowledgeSuperseded of citedReference: string * currentReference: string option

/// Rendering and lossless metadata serialisation for `RestatementNotice`.
[<RequireQualifiedAccess>]
module RestatementNotice =

    /// Chunk/match metadata key carrying encoded `RestatementNotice list` across
    /// pipeline stages without mutating `VectorMatch` record fields.
    [<Literal>]
    let MetadataKey = "_restatements"

    let private esc (s: string) =
        if isNull s then
            ""
        else
            s.Replace("%", "%25").Replace(";", "%3B").Replace("|", "%7C")

    let private unesc (s: string) =
        if isNull s then
            ""
        else
            s.Replace("%7C", "|").Replace("%7c", "|").Replace("%3B", ";").Replace("%3b", ";").Replace("%25", "%")

    let private encOpt (o: string option) =
        match o with
        | Some v -> "1:" + esc v
        | None -> "0:"

    let private decOpt (raw: string) : string option =
        if raw.StartsWith("1:", System.StringComparison.Ordinal) then
            Some(unesc (raw.Substring 2))
        else
            None

    /// Encode `notices` into a single deterministic metadata string.
    let encodeMetadata (notices: RestatementNotice list) : string =
        notices
        |> List.map (function
            | RestatementNotice.FactSuperseded(oldId, headId, rendering) ->
                sprintf "fact|%s|%s|%s" (esc oldId) (esc headId) (encOpt rendering)
            | RestatementNotice.FactRestatementWithheld count -> sprintf "withheld|%d" count
            | RestatementNotice.ViewMoved(reference, detail) -> sprintf "view|%s|%s" (esc reference) (encOpt detail)
            | RestatementNotice.KnowledgeSuperseded(citedRef, currentRef) ->
                sprintf "knowledge|%s|%s" (esc citedRef) (encOpt currentRef))
        |> String.concat ";"

    /// Decode a `RestatementNotice list` previously written by `encodeMetadata`.
    let decodeMetadata (raw: string) : RestatementNotice list =
        if System.String.IsNullOrWhiteSpace raw then
            []
        else
            raw.Split([| ';' |], System.StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray
            |> List.choose (fun entry ->
                let parts = entry.Split([| '|' |])

                match parts with
                | [| "fact"; oldId; headId; rend |] ->
                    Some(RestatementNotice.FactSuperseded(unesc oldId, unesc headId, decOpt rend))
                | [| "withheld"; cnt |] ->
                    match System.Int32.TryParse cnt with
                    | true, n when n > 0 -> Some(RestatementNotice.FactRestatementWithheld n)
                    | _ -> None
                | [| "view"; refStr; det |] -> Some(RestatementNotice.ViewMoved(unesc refStr, decOpt det))
                | [| "knowledge"; cited; cur |] -> Some(RestatementNotice.KnowledgeSuperseded(unesc cited, decOpt cur))
                | _ -> None)

    /// Format a single `RestatementNotice` as human- and model-readable clause text.
    let formatClause (notice: RestatementNotice) : string =
        match notice with
        | RestatementNotice.FactSuperseded(oldId, headId, Some rendering) ->
            sprintf "cited fact %s was superseded by %s (current value: %s)" oldId headId rendering
        | RestatementNotice.FactSuperseded(oldId, headId, None) ->
            sprintf "cited fact %s was superseded by %s" oldId headId
        | RestatementNotice.FactRestatementWithheld count ->
            sprintf "%d cited fact(s) were superseded; superseding figure(s) are not disclosable" count
        | RestatementNotice.ViewMoved(reference, Some detail) -> sprintf "cited source %s moved (%s)" reference detail
        | RestatementNotice.ViewMoved(reference, None) -> sprintf "cited source %s moved" reference
        | RestatementNotice.KnowledgeSuperseded(citedRef, Some currentRef) ->
            sprintf "cited knowledge passage %s was superseded by %s" citedRef currentRef
        | RestatementNotice.KnowledgeSuperseded(citedRef, None) ->
            sprintf "cited knowledge passage %s was superseded" citedRef

    /// Format a non-empty `RestatementNotice list` as a bracketed prompt header
    /// line; returns `None` when `notices` is empty so fresh passages render
    /// byte-for-byte unchanged.
    let formatBlock (notices: RestatementNotice list) : string option =
        match notices with
        | [] -> None
        | notices ->
            notices
            |> List.map formatClause
            |> String.concat "; "
            |> sprintf "[Restatement notice: %s]"
            |> Some

/// One bitemporal Fact node in a pure supersession lineage snapshot (`L1–L4`),
/// keyed by `FactId` with integer UTC ticks (`AsOfTicks`) so the evaluator is
/// pure, total, and directly extractable in F* (`TransitiveStaleness.fst`).
type BitemporalFactNode = {
    /// Content-addressed Fact identifier.
    FactId: string
    /// Transaction timestamp (UTC ticks) when this Fact was recorded.
    AsOfTicks: int64
    /// Immediate successor Fact identifier in the same lineage, when superseded.
    SupersededBy: string option
    /// Canonical value rendering of this Fact, when known.
    Rendering: string option
    /// Whether the retrieving caller's disclosure gate admits this Fact.
    Disclosable: bool
}

/// A moved view, calculation/forecast definition, table-run watermark, or
/// superseded knowledge reference with the transaction tick when it moved.
type BitemporalMovedSource = {
    /// Transaction timestamp (UTC ticks) when the source moved or was superseded,
    /// or `0L` when known moved at all observed instants.
    MovedAtTicks: int64
    /// Optional successor reference or movement detail when disclosable.
    Detail: string option
}

/// Closed, dependency-free snapshot of the seven-kind `CitationRef` dependency
/// DAG for bitemporal transitive staleness and restatement evaluation.
type CitationStalenessSnapshot = {
    /// Fact lineage nodes indexed by `FactId`.
    Facts: Map<string, BitemporalFactNode>
    /// Transitive underlying input `FactId`s for derived citations (`calc:`, `fcst:`, `view:`).
    DerivedInputs: Map<CitationRef, string list>
    /// Moved `view:` / `calc:` / `fcst:` / table-run watermark citations keyed by rendered reference.
    MovedViews: Map<string, BitemporalMovedSource>
    /// Superseded `knowledge:` citations keyed by rendered reference.
    SupersededKnowledge: Map<string, BitemporalMovedSource>
}

/// Pure bitemporal DAG staleness evaluator across all seven `CitationRef` kinds.
[<RequireQualifiedAccess>]
module CitationStaleness =

    /// An empty snapshot flagging nothing stale.
    let emptySnapshot: CitationStalenessSnapshot = {
        Facts = Map.empty
        DerivedInputs = Map.empty
        MovedViews = Map.empty
        SupersededKnowledge = Map.empty
    }

    /// Extract all well-formed `CitationRef`s cited anywhere in `document`
    /// (inline `Metric` spans, nested containers, and `Component` `factRefs`),
    /// preserving first-seen order.
    let citationsInDocument (document: NarrativeDocument) : CitationRef list =
        document.Sections
        |> List.collect (fun s -> s.Elements |> List.collect factRefsInElement)
        |> CitationRef.parseAll
        |> fst
        |> List.distinct

    /// Return all distinct underlying `FactId`s reachable directly (`Fact`) or
    /// transitively (`Calc`, `Forecast`, `View`) from `citations`.
    let reachableFactIds (derivedInputs: Map<CitationRef, string list>) (citations: CitationRef list) : string list =
        citations
        |> List.collect (fun citation ->
            match citation with
            | CitationRef.Fact factId -> [ factId ]
            | CitationRef.Calc _
            | CitationRef.Forecast _
            | CitationRef.View _ -> derivedInputs.TryFind citation |> Option.defaultValue []
            | CitationRef.ModelledFact _
            | CitationRef.Knowledge _
            | CitationRef.Session _ -> [])
        |> List.distinct

    /// Walk `facts` forward from `startFactId` along `SupersededBy` edges whose
    /// successor has `AsOfTicks <= cutoff` (or unconditionally when `asOfTicks = None`),
    /// terminating on cycles via `visited`.
    let resolveEffectiveHead
        (asOfTicks: int64 option)
        (facts: Map<string, BitemporalFactNode>)
        (startFactId: string)
        : BitemporalFactNode option =
        let rec loop (visited: Set<string>) (current: BitemporalFactNode) =
            match current.SupersededBy with
            | None -> current
            | Some nextId when visited.Contains nextId -> current
            | Some nextId ->
                match facts.TryFind nextId with
                | Some nextNode ->
                    let activeAtQuery =
                        match asOfTicks with
                        | None -> true
                        | Some cutoff -> nextNode.AsOfTicks <= cutoff

                    if activeAtQuery then
                        loop (visited.Add nextId) nextNode
                    else
                        current
                | None ->
                    match asOfTicks with
                    | None -> {
                        FactId = nextId
                        AsOfTicks = current.AsOfTicks
                        SupersededBy = None
                        Rendering = None
                        Disclosable = false
                      }
                    | Some _ -> current

        facts.TryFind startFactId
        |> Option.map (fun start -> loop (Set.singleton startFactId) start)

    /// Compute structured `RestatementNotice`s at `asOfTicks` for `citations`
    /// against `snapshot`. A Fact superseded *after* `asOfTicks` remains current
    /// at `asOfTicks` and produces no notice; a superseding head whose
    /// `Disclosable` flag is `false` increments the non-disclosive count notice.
    let evaluateCitations
        (asOfTicks: int64 option)
        (snapshot: CitationStalenessSnapshot)
        (citations: CitationRef list)
        : RestatementNotice list =
        let distinctCitations = List.distinct citations
        let reachableFacts = reachableFactIds snapshot.DerivedInputs distinctCitations

        let disclosedFactNotices = ResizeArray<RestatementNotice>()
        let mutable withheldCount = 0

        for factId in reachableFacts do
            match resolveEffectiveHead asOfTicks snapshot.Facts factId with
            | Some head when head.FactId <> factId ->
                if head.Disclosable then
                    disclosedFactNotices.Add(RestatementNotice.FactSuperseded(factId, head.FactId, head.Rendering))
                else
                    withheldCount <- withheldCount + 1
            | _ -> ()

        let withheldNotices =
            if withheldCount > 0 then
                [ RestatementNotice.FactRestatementWithheld withheldCount ]
            else
                []

        let movedActive (m: BitemporalMovedSource) =
            match asOfTicks with
            | None -> true
            | Some cutoff -> m.MovedAtTicks <= cutoff

        let viewNotices =
            distinctCitations
            |> List.choose (fun c ->
                match c with
                | CitationRef.View _
                | CitationRef.Calc _
                | CitationRef.Forecast _ ->
                    let rendered = CitationRef.render c

                    match snapshot.MovedViews.TryFind rendered with
                    | Some moved when movedActive moved -> Some(RestatementNotice.ViewMoved(rendered, moved.Detail))
                    | _ -> None
                | _ -> None)

        let knowledgeNotices =
            distinctCitations
            |> List.choose (fun c ->
                match c with
                | CitationRef.Knowledge _ ->
                    let rendered = CitationRef.render c

                    match snapshot.SupersededKnowledge.TryFind rendered with
                    | Some sup when movedActive sup ->
                        Some(RestatementNotice.KnowledgeSuperseded(rendered, sup.Detail))
                    | _ -> None
                | _ -> None)

        List.ofSeq disclosedFactNotices
        @ withheldNotices
        @ viewNotices
        @ knowledgeNotices

    /// Whether `citations` carry at least one active supersession or moved-source
    /// edge at `asOfTicks`.
    let isStaleAt (asOfTicks: int64 option) (snapshot: CitationStalenessSnapshot) (citations: CitationRef list) : bool =
        not (List.isEmpty (evaluateCitations asOfTicks snapshot citations))

    /// Compute structured `RestatementNotice`s at `asOfTicks` across all
    /// seven-kind `CitationRef`s in `document`.
    let evaluateDocument
        (asOfTicks: int64 option)
        (snapshot: CitationStalenessSnapshot)
        (document: NarrativeDocument)
        : RestatementNotice list =
        citationsInDocument document |> evaluateCitations asOfTicks snapshot