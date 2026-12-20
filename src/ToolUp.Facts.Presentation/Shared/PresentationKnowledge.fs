// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts.Presentation

open System
open System.Text
open ToolUp.Platform.AI
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes

/// An indexable Knowledge Base projection of a visual `PresentationBlock`:
/// its structured `NarrativeSection`, an immediately-indexable `TextChunk`
/// stamped with seven-kind `CitationRef` metadata and canonical replayable
/// `PresentationRequest` JSON, its `heading_path` breadcrumbs, its resolved
/// citations, and its parsed `PresentationRequest` when applicable.
type PresentationKnowledgeSection = {
    /// Stable section identifier suitable for `NarrativeSection.Id` and `#anchor` links.
    SectionId: string
    /// Human-readable section heading derived from the request title or table/metric provenance.
    Heading: string
    /// Ancestor heading breadcrumb path (`heading_path`), outermost heading first.
    HeadingPath: string list
    /// Structured `NarrativeSection` ready for `NarrativeDocument` Knowledge Base commit.
    Section: NarrativeSection
    /// Indexable `TextChunk` carrying `_factRefs`, `_headingPath`, `_presentationKind`,
    /// and `_presentationRequest`.
    Chunk: TextChunk
    /// Seven-kind `CitationRef`s governing disclosure of this visual block.
    Citations: NarrativeFacts.CitationRef list
    /// Canonical request JSON carried on the block (`BlockProvenance.Request`).
    RequestJson: string
    /// Parsed `PresentationRequest` when the block was drawn from a `PresentationRequest`.
    Request: PresentationRequest option
    /// Withheld-policy counts, refusals, annotations, and gap notes carried on the block.
    Notes: string list
}

/// Projects `PresentationBlock`s and `BlockProvenance` records into indexable
/// Knowledge Base sections carrying seven-kind `CitationRef` disclosure metadata
/// and lossless replayable `PresentationRequest` JSON. Compiled by both .NET and Fable.
[<RequireQualifiedAccess>]
module PresentationKnowledge =

    /// Reserved metadata key carrying the canonical replayable `PresentationRequest` JSON.
    [<Literal>]
    let PresentationRequestKey = "_presentationRequest"

    /// Reserved metadata key carrying `BlockProvenance.Kind` (`"trend"`, `"breakdown"`, `"comparison"`, `"table"`, `"pipeline"`).
    [<Literal>]
    let PresentationKindKey = "_presentationKind"

    /// Reserved metadata key carrying the JSON-encoded `heading_path` breadcrumb list.
    [<Literal>]
    let HeadingPathKey = "_headingPath"

    /// Component name used when embedding a projected presentation block inside a `NarrativeSection`.
    [<Literal>]
    let NarrativeComponentName = "presentation-block"

    /// Component prop key carrying the replayable `PresentationRequest` JSON inside `NarrativeElement.Component`.
    [<Literal>]
    let ComponentRequestProp = "presentationRequest"

    /// Component prop key carrying the presentation kind inside `NarrativeElement.Component`.
    [<Literal>]
    let ComponentKindProp = "presentationKind"

    let private slugify (text: string) : string =
        if String.IsNullOrWhiteSpace text then
            "presentation-block"
        else
            let sb = StringBuilder()
            let mutable prevDash = false

            for ch in text.Trim().ToLowerInvariant() do
                if Char.IsLetterOrDigit ch then
                    sb.Append ch |> ignore
                    prevDash <- false
                elif
                    (ch = ' ' || ch = '-' || ch = '_' || ch = '/' || ch = '.')
                    && not prevDash
                    && sb.Length > 0
                then
                    sb.Append '-' |> ignore
                    prevDash <- true

            let s = sb.ToString().Trim('-')
            if s.Length = 0 then "presentation-block" else s

    let private escapeJsonString (value: string) : string =
        let sb = StringBuilder()
        sb.Append '"' |> ignore

        for ch in value do
            match ch with
            | '"' -> sb.Append "\\\"" |> ignore
            | '\\' -> sb.Append "\\\\" |> ignore
            | '\b' -> sb.Append "\\b" |> ignore
            | '\f' -> sb.Append "\\f" |> ignore
            | '\n' -> sb.Append "\\n" |> ignore
            | '\r' -> sb.Append "\\r" |> ignore
            | '\t' -> sb.Append "\\t" |> ignore
            | c when int c < 0x20 ->
                let code = int c

                let hex (n: int) =
                    let d = n &&& 0xF
                    char (if d < 10 then int '0' + d else int 'a' + (d - 10))

                sb
                    .Append("\\u")
                    .Append(hex (code >>> 12))
                    .Append(hex (code >>> 8))
                    .Append(hex (code >>> 4))
                    .Append(hex code)
                |> ignore
            | c -> sb.Append c |> ignore

        sb.Append '"' |> ignore
        sb.ToString()

    let private encodeJsonStringArray (items: string list) : string =
        "[" + (items |> List.map escapeJsonString |> String.concat ",") + "]"

    let private deriveHeading (parsedReq: PresentationRequest option) (provenance: BlockProvenance) : string =
        match parsedReq with
        | Some req -> PresentationRequest.title req
        | None ->
            if
                not (String.IsNullOrWhiteSpace provenance.Metric)
                && not (String.IsNullOrWhiteSpace provenance.TableId)
            then
                sprintf "%s (%s)" provenance.Metric provenance.TableId
            elif not (String.IsNullOrWhiteSpace provenance.TableId) then
                sprintf "%s %s" provenance.Kind provenance.TableId
            elif not (String.IsNullOrWhiteSpace provenance.Kind) then
                sprintf "Presentation %s" provenance.Kind
            else
                "Presentation block"

    let private collectNotes (rawNotes: string list) (provenance: BlockProvenance) : string list =
        let cleaned =
            rawNotes
            |> List.filter (fun n -> not (String.IsNullOrWhiteSpace n))
            |> List.map _.Trim()

        let withheldNotes =
            provenance.Withheld
            |> List.filter (fun w -> w.Count > 0 && not (String.IsNullOrWhiteSpace w.PolicyRef))
            |> List.choose (fun w ->
                let alreadyMentioned = cleaned |> List.exists (fun n -> n.Contains w.PolicyRef)

                if alreadyMentioned then
                    None
                else
                    Some(sprintf "Withheld points under disclosure policy %s." w.PolicyRef))

        (cleaned @ withheldNotes) |> List.distinct

    let private summaryLines
        (heading: string)
        (headingPath: string list)
        (parsedReq: PresentationRequest option)
        (provenance: BlockProvenance)
        (notes: string list)
        : string * string =
        let kindLabel =
            if String.IsNullOrWhiteSpace provenance.Kind then
                "presentation"
            else
                provenance.Kind

        let leadSentence =
            match parsedReq with
            | Some req ->
                let metrics = String.concat ", " req.Metrics

                let subjectClause =
                    match req.SubjectLevel, req.SubjectPrefix with
                    | Some lvl, [] -> sprintf " by %s" lvl
                    | Some lvl, prefix -> sprintf " by %s under %s" lvl (String.concat "/" prefix)
                    | None, [] -> ""
                    | None, prefix -> sprintf " under %s" (String.concat "/" prefix)

                let viewClause =
                    match req.View with
                    | Some v -> sprintf " via view %s" v.ViewId
                    | None -> ""

                let periodClause =
                    let p = PresentationRequest.periodText req

                    if String.IsNullOrWhiteSpace p then
                        ""
                    else
                        sprintf " (%s)" p

                sprintf
                    "%s — %s presentation of %s from table %s%s%s%s."
                    heading
                    kindLabel
                    metrics
                    req.TableId
                    subjectClause
                    viewClause
                    periodClause
            | None ->
                let periodClause =
                    if String.IsNullOrWhiteSpace provenance.Period then
                        ""
                    else
                        sprintf " (%s)" provenance.Period

                sprintf
                    "%s — %s presentation of %s from table %s%s."
                    heading
                    kindLabel
                    provenance.Metric
                    provenance.TableId
                    periodClause

        let annotationLines =
            match parsedReq with
            | Some req ->
                req.Annotations
                |> List.filter (fun a -> not (String.IsNullOrWhiteSpace a.Label))
                |> List.map (fun a -> sprintf "Annotation (%s): %s" (PresentationDay.iso a.On) (a.Label.Trim()))
            | None -> []

        let breadcrumbHeader =
            if headingPath.IsEmpty then
                sprintf "[Presentation — %s]" heading
            else
                sprintf "[Presentation — %s]" (String.concat " > " headingPath)

        let bodyParts = [
            yield breadcrumbHeader
            yield leadSentence
            for ann in annotationLines do
                yield ann
            for note in notes do
                yield "Note: " + note
        ]

        leadSentence, String.concat "\n" bodyParts

    /// Project `provenance` and `notes` under `ancestorHeadings` with `additionalCitations`
    /// into a `PresentationKnowledgeSection`.
    let ofProvenance
        (ancestorHeadings: string list)
        (additionalCitations: NarrativeFacts.CitationRef list)
        (notes: string list)
        (provenance: BlockProvenance)
        : PresentationKnowledgeSection =
        let parsedReq =
            if String.IsNullOrWhiteSpace provenance.Request then
                None
            else
                match PresentationRequest.ofJson provenance.Request with
                | Ok req -> Some req
                | Error _ -> None

        let canonicalRequestJson =
            match parsedReq with
            | Some req -> PresentationRequest.toJson req
            | None ->
                if isNull provenance.Request then
                    ""
                else
                    provenance.Request.Trim()

        let heading = deriveHeading parsedReq provenance

        let cleanAncestors =
            ancestorHeadings
            |> List.filter (fun h -> not (String.IsNullOrWhiteSpace h))
            |> List.map _.Trim()

        let headingPath =
            match List.tryLast cleanAncestors with
            | Some last when last = heading -> cleanAncestors
            | _ -> cleanAncestors @ [ heading ]

        let citations =
            (Provenance.citations provenance @ additionalCitations) |> List.distinct

        let allNotes = collectNotes notes provenance

        let leadSentence, chunkText =
            summaryLines heading headingPath parsedReq provenance allNotes

        let sectionId = slugify heading

        let componentProps =
            let baseProps = [
                if not (String.IsNullOrWhiteSpace provenance.Kind) then
                    ComponentKindProp, provenance.Kind
                if not (String.IsNullOrWhiteSpace canonicalRequestJson) then
                    ComponentRequestProp, canonicalRequestJson
                "summary", chunkText
                if not citations.IsEmpty then
                    NarrativeFacts.FactRefsProp,
                    (citations |> List.map NarrativeFacts.CitationRef.render |> String.concat ",")
            ]

            Map.ofList baseProps

        let elements = [
            yield NarrativeElement.Paragraph [ InlineSpan.Text leadSentence ]
            if not allNotes.IsEmpty then
                yield NarrativeElement.BulletList(allNotes |> List.map (fun n -> [ InlineSpan.Text n ]))
            yield NarrativeElement.Component(NarrativeComponentName, componentProps)
        ]

        let section: NarrativeSection = {
            Id = sectionId
            Heading = heading
            Subheading =
                if String.IsNullOrWhiteSpace provenance.Period then
                    None
                else
                    Some provenance.Period
            Elements = elements
        }

        let chunkMeta =
            [
                ChunkMetadata.OriginKey, ChunkOrigin.toMetadataValue ChunkOrigin.Narrative
                ChunkMetadata.LocationHintKey, heading
                if not headingPath.IsEmpty then
                    HeadingPathKey, encodeJsonStringArray headingPath
                if not (String.IsNullOrWhiteSpace provenance.Kind) then
                    PresentationKindKey, provenance.Kind
                if not (String.IsNullOrWhiteSpace canonicalRequestJson) then
                    PresentationRequestKey, canonicalRequestJson
                if not citations.IsEmpty then
                    ChunkMetadata.FactRefsKey, NarrativeFacts.CitationRef.encodeMetadata citations
            ]
            |> Map.ofList

        {
            SectionId = sectionId
            Heading = heading
            HeadingPath = headingPath
            Section = section
            Chunk = {
                Content = chunkText
                Metadata = chunkMeta
            }
            Citations = citations
            RequestJson = canonicalRequestJson
            Request = parsedReq
            Notes = allNotes
        }

    /// Project a built `PresentationBlock` with optional ancestor headings and additional
    /// seven-kind `CitationRef`s into an indexable `PresentationKnowledgeSection`.
    let toKnowledgeSectionWith
        (ancestorHeadings: string list)
        (additionalCitations: NarrativeFacts.CitationRef list)
        (block: PresentationBlock<'Msg>)
        : PresentationKnowledgeSection =
        ofProvenance ancestorHeadings additionalCitations block.Notes block.Provenance

    /// Project a built `PresentationBlock` into an indexable `PresentationKnowledgeSection`
    /// carrying its cited references (`Provenance.citations`) and replayable `PresentationRequest`.
    let toKnowledgeSection (block: PresentationBlock<'Msg>) : PresentationKnowledgeSection =
        toKnowledgeSectionWith [] [] block

    /// Project an ordered list of `(ancestorHeadings, block)` visual blocks from a page
    /// under `pageTitle` into indexable `PresentationKnowledgeSection`s.
    let ofPageBlocks
        (pageTitle: string)
        (blocks: (string list * PresentationBlock<'Msg>) list)
        : PresentationKnowledgeSection list =
        let root =
            if String.IsNullOrWhiteSpace pageTitle then
                []
            else
                [ pageTitle.Trim() ]

        blocks
        |> List.map (fun (headings, block) -> toKnowledgeSectionWith (root @ headings) [] block)

    /// Assemble a `NarrativeDocument` from projected `PresentationKnowledgeSection`s
    /// so a visual page or dashboard commits directly through `ingestNarrative`.
    let toNarrativeDocument
        (title: string)
        (provenance: NarrativeProvenance option)
        (sections: PresentationKnowledgeSection list)
        : NarrativeDocument =
        {
            Title = title
            Subtitle = None
            Sections = sections |> List.map _.Section
            Provenance = provenance
            Lang = None
            CanonicalUrl = None
        }

    /// Read and decode the replayable `PresentationRequest` from a retrieved chunk's
    /// metadata (`_presentationRequest`). Returns `None` when the chunk carries no
    /// presentation request metadata.
    let tryReplayRequest
        (metadata: Map<string, string>)
        : Result<PresentationRequest, PresentationRequestError> option =
        match metadata.TryFind PresentationRequestKey with
        | None -> None
        | Some json when String.IsNullOrWhiteSpace json -> None
        | Some json -> Some(PresentationRequest.ofJson json)

/// Type augmentation surfacing `.ToKnowledgeSection(...)` directly on `PresentationBlock<'Msg>`.
[<AutoOpen>]
module PresentationKnowledgeExtensions =

    type PresentationBlock<'Msg> with

        /// Project this visual block into an indexable Knowledge Base section carrying
        /// its seven-kind `CitationRef`s and replayable `PresentationRequest` metadata.
        member this.ToKnowledgeSection
            (?ancestorHeadings: string list, ?additionalCitations: NarrativeFacts.CitationRef list)
            : PresentationKnowledgeSection =
            PresentationKnowledge.toKnowledgeSectionWith
                (defaultArg ancestorHeadings [])
                (defaultArg additionalCitations [])
                this