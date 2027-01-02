// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Structure-preserving import: `.docx` → `DocModel` + `ResidueReport`.
///
/// Everything inside the model's vocabulary (headings, paragraphs of
/// styled runs, tables, list items, comments, tracked changes,
/// section properties) is captured as typed values; property bags
/// the model does not decompose (`w:pPr` / `w:rPr` / `w:sectPr` /
/// table properties / the styles and numbering parts) are carried as
/// verbatim OuterXml strings so emission re-attaches them unchanged.
/// Everything OUTSIDE the vocabulary lands in the residue report —
/// a first-class return value, never a log line: block-level
/// strangers are carried opaquely (round-trip safe), inline
/// strangers the run list cannot host are reported as dropped.
///
/// Deliberately not reported: spec noise with no document content —
/// `w:proofErr` spell-check markers, `w:lastRenderedPageBreak`
/// pagination hints, `w:bookmarkEnd` (each bookmark is reported
/// once, at its `w:bookmarkStart`), and the paragraphs `Emit` adds
/// for the format's sake, which are not blocks of the document.
module ToolUp.OpenXml.Import

open System
open System.IO
open System.Text
open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging

// ─── Small value helpers over OpenXml simple types ───────────────

let private stringValue (v: StringValue) : string option =
    if isNull (box v) || isNull v.Value then
        None
    else
        Some v.Value

let private parseId (id: StringValue) : int option =
    stringValue id
    |> Option.bind (fun s ->
        match Int32.TryParse s with
        | true, v -> Some v
        | _ -> None)

let private dateValue (v: DateTimeValue) : DateTimeOffset option =
    if isNull (box v) || not v.HasValue then
        None
    else
        Some(DateTimeOffset(DateTime.SpecifyKind(v.Value, DateTimeKind.Utc)))

/// `w:b` / `w:i` / `w:strike` toggles: present with no `w:val`
/// means on; an explicit `w:val` decides.
let private onOff (element: Wordprocessing.OnOffType) : bool =
    not (isNull (box element))
    && (isNull (box element.Val) || not element.Val.HasValue || element.Val.Value)

let private underlineOn (u: Wordprocessing.Underline) : bool =
    not (isNull (box u))
    && (isNull (box u.Val)
        || not u.Val.HasValue
        || u.Val.Value <> Wordprocessing.UnderlineValues.None)

let private qualifiedName (el: OpenXmlElement) : string =
    if String.IsNullOrEmpty el.Prefix then
        el.LocalName
    else
        sprintf "%s:%s" el.Prefix el.LocalName

let private revisionInfo (author: StringValue) (date: DateTimeValue) : RevisionInfo = {
    Author = stringValue author |> Option.defaultValue ""
    Date = dateValue date
}

// ─── Run import ──────────────────────────────────────────────────

let private importFormatting (rPr: Wordprocessing.RunProperties) : RunFormatting =
    match rPr with
    | null -> RunFormatting.none
    | props -> {
        Bold = onOff props.Bold
        Italic = onOff props.Italic
        Underline = underlineOn props.Underline
        Strikethrough = onOff props.Strike
        StyleId =
            match props.RunStyle with
            | null -> None
            | style -> stringValue style.Val
        RawProperties = Some props.OuterXml
      }

/// Import one `w:r`. Returns `None` for runs that contribute no
/// text (their unmodelled content, if any, is already in the
/// residue). `noteCommentId` reports `w:commentReference` anchors
/// up to the owning paragraph.
let private importRun
    (residue: ResizeArray<ResidueEntry>)
    (location: string)
    (noteCommentId: int -> unit)
    (revision: RevisionMark option)
    (r: Wordprocessing.Run)
    : Run option =
    let text = StringBuilder()

    for child in r.ChildElements do
        match child with
        | :? Wordprocessing.RunProperties -> ()
        | :? Wordprocessing.Text as t -> text.Append t.Text |> ignore
        | :? Wordprocessing.DeletedText as t -> text.Append t.Text |> ignore
        | :? Wordprocessing.TabChar -> text.Append '\t' |> ignore
        | :? Wordprocessing.Break -> text.Append '\n' |> ignore
        | :? Wordprocessing.CarriageReturn -> text.Append '\n' |> ignore
        | :? Wordprocessing.CommentReference as cr -> parseId cr.Id |> Option.iter noteCommentId
        | :? Wordprocessing.LastRenderedPageBreak -> ()
        | other ->
            residue.Add {
                ElementKind = qualifiedName other
                Location = location
                Reason = "inline run content outside the model's vocabulary"
                Disposition = Dropped
            }

    let content = text.ToString()

    if content = "" then
        None
    else
        Some {
            Text = content
            Formatting = importFormatting r.RunProperties
            Revision = revision
        }

// ─── Paragraph import ────────────────────────────────────────────

let private paragraphMarkRevision (pPr: Wordprocessing.ParagraphProperties) : RevisionMark option =
    match pPr with
    | null -> None
    | props ->
        match props.ParagraphMarkRunProperties with
        | null -> None
        | markProps ->
            let inserted = markProps.Elements<Wordprocessing.Inserted>() |> Seq.tryHead
            let deleted = markProps.Elements<Wordprocessing.Deleted>() |> Seq.tryHead

            match inserted, deleted with
            | Some ins, _ -> Some(Inserted(revisionInfo ins.Author ins.Date))
            | _, Some del -> Some(Deleted(revisionInfo del.Author del.Date))
            | None, None -> None

/// The paragraph's captured `w:pPr` with everything the model
/// DECOMPOSES stripped out, so each such fact has exactly one carrier
/// in the model. Two things qualify, for one reason:
///
/// * `w:sectPr` — section properties are modelled on `Section`.
/// * the `w:pPr/w:rPr` revision element `MarkRevision` captured
///   (Phase 736) — `w:ins` when the mark imported as `Inserted`,
///   `w:del` when it imported as `Deleted`.
///
/// The reason is emission: `Emit` re-attaches this payload verbatim
/// AND lowers the typed field on top of it, so anything left in both
/// places is written TWICE. For the paragraph mark that produced a
/// `w:rPr` with two `w:ins` children — schema-invalid, and growing by
/// one on every further round trip.
///
/// Only the captured KIND is removed. A `w:rPr` may legitimately carry
/// a `w:ins` and a `w:del` together (`EG_ParaRPrTrackChanges` is a
/// sequence of optionals, not a choice) while `MarkRevision` carries
/// one; stripping both would turn a duplication defect into a loss.
/// Everything else in the bag — including a `w:rPr` left with no
/// children — stays verbatim in its original position, which is what
/// keeps emission's re-attachment schema-ordered.
let private paragraphRawProperties
    (mark: RevisionMark option)
    (pPr: Wordprocessing.ParagraphProperties)
    : string option =
    match pPr with
    | null -> None
    | props ->
        let clone = props.CloneNode(true) :?> Wordprocessing.ParagraphProperties

        clone.Elements<Wordprocessing.SectionProperties>()
        |> Seq.toArray
        |> Array.iter _.Remove()

        match clone.ParagraphMarkRunProperties, mark with
        | null, _
        | _, None -> ()
        | markProps, Some(Inserted _) ->
            markProps.Elements<Wordprocessing.Inserted>()
            |> Seq.toArray
            |> Array.iter _.Remove()
        | markProps, Some(Deleted _) ->
            markProps.Elements<Wordprocessing.Deleted>()
            |> Seq.toArray
            |> Array.iter _.Remove()

        if clone.HasChildren then Some clone.OuterXml else None

let private numberingReference (pPr: Wordprocessing.ParagraphProperties) : NumberingRef option =
    match pPr with
    | null -> None
    | props ->
        match props.NumberingProperties with
        | null -> None
        | numbering ->
            let numId =
                match numbering.NumberingId with
                | null -> None
                | nid ->
                    if isNull (box nid.Val) || not nid.Val.HasValue then
                        None
                    else
                        Some nid.Val.Value

            numId
            |> Option.map (fun id ->
                let level =
                    match numbering.NumberingLevelReference with
                    | null -> 0
                    | levelRef ->
                        if isNull (box levelRef.Val) || not levelRef.Val.HasValue then
                            0
                        else
                            levelRef.Val.Value

                { NumberingId = id; Level = level })

/// Import one `w:p`: the paragraph model and its numbering reference
/// (for list-item classification).
let private importParagraph
    (residue: ResizeArray<ResidueEntry>)
    (locationPrefix: string)
    (p: Wordprocessing.Paragraph)
    : ParagraphModel * NumberingRef option =
    let pPr = p.ParagraphProperties

    let styleId =
        match pPr with
        | null -> None
        | props ->
            match props.ParagraphStyleId with
            | null -> None
            | style -> stringValue style.Val

    let runs = ResizeArray<Run>()
    let commentIds = ResizeArray<int>()
    let mutable runIndex = 0

    let noteCommentId (id: int) =
        if not (commentIds.Contains id) then
            commentIds.Add id

    let addRun (revision: RevisionMark option) (r: Wordprocessing.Run) =
        runIndex <- runIndex + 1
        let location = sprintf "%s, run %d" locationPrefix runIndex

        importRun residue location noteCommentId revision r |> Option.iter runs.Add

    for child in p.ChildElements do
        match child with
        | :? Wordprocessing.ParagraphProperties -> ()
        | :? Wordprocessing.Run as r -> addRun None r
        | :? Wordprocessing.InsertedRun as ins ->
            let mark = Inserted(revisionInfo ins.Author ins.Date)

            for inner in ins.Elements<Wordprocessing.Run>() do
                addRun (Some mark) inner
        | :? Wordprocessing.DeletedRun as del ->
            let mark = Deleted(revisionInfo del.Author del.Date)

            for inner in del.Elements<Wordprocessing.Run>() do
                addRun (Some mark) inner
        | :? Wordprocessing.Hyperlink as link ->
            residue.Add {
                ElementKind = "w:hyperlink"
                Location = locationPrefix
                Reason = "hyperlink wrapper flattened to its text runs; the link target is not modelled"
                Disposition = Dropped
            }

            for inner in link.Elements<Wordprocessing.Run>() do
                addRun None inner
        | :? Wordprocessing.CommentRangeStart as start -> parseId start.Id |> Option.iter noteCommentId
        | :? Wordprocessing.CommentRangeEnd -> ()
        | :? Wordprocessing.BookmarkStart as bookmark ->
            let name = stringValue bookmark.Name |> Option.defaultValue "?"

            residue.Add {
                ElementKind = "w:bookmarkStart"
                Location = locationPrefix
                Reason = sprintf "bookmark \"%s\" is not modelled" name
                Disposition = Dropped
            }
        | :? Wordprocessing.BookmarkEnd -> ()
        | :? Wordprocessing.ProofError -> ()
        | other ->
            residue.Add {
                ElementKind = qualifiedName other
                Location = locationPrefix
                Reason = "inline element outside the model's vocabulary at a position the model cannot carry opaquely"
                Disposition = Dropped
            }

    // The mark is resolved BEFORE the verbatim payload, because it is
    // what decides which revision element that payload must not keep.
    let markRevision = paragraphMarkRevision pPr

    let paragraph = {
        Runs = List.ofSeq runs
        StyleId = styleId
        RawProperties = paragraphRawProperties markRevision pPr
        MarkRevision = markRevision
        CommentIds = List.ofSeq commentIds
    }

    paragraph, numberingReference pPr

// ─── The paragraphs the writer adds ──────────────────────────────

/// Names the bookmark that marks the separator paragraph `Emit` writes
/// between two tables; a number follows, because Word keeps one
/// bookmark of a name. A bookmark is the mark because Word keeps it
/// when it saves the file, which it does not do for a paragraph's
/// revision-save or paragraph id, and because `ParagraphModel` cannot
/// hold one, so no paragraph a caller wrote carries it. The leading
/// underscore hides it from Word's bookmark list.
[<Literal>]
let internal TableSeparatorBookmark = "_TuTableSeparator"

/// Marks, in the same way, the paragraph `Emit` closes a table cell
/// with where the cell's blocks do not end in one.
[<Literal>]
let internal CellEndBookmark = "_TuCellEnd"

/// Marks, in the same way, the paragraph `Emit` puts a section break
/// on where the section's blocks do not end in one.
[<Literal>]
let internal SectionBreakBookmark = "_TuSectionBreak"

/// Whether a paragraph carries this mark and nothing of the document,
/// as written or as Word saved it. `ownProperties` says whether its
/// properties are still the writer's.
///
/// Each of the three below is dropped only where `Emit` would write it
/// again. One that somebody has since typed into or marked as a tracked
/// change imports as a paragraph, and so does one that stands elsewhere
/// now.
let private holdsOnlyMark
    (mark: string)
    (ownProperties: Wordprocessing.ParagraphProperties -> bool)
    (p: Wordprocessing.Paragraph)
    : bool =
    let marked (bookmark: Wordprocessing.BookmarkStart) =
        stringValue bookmark.Name
        |> Option.exists (fun name -> name.StartsWith(mark, StringComparison.Ordinal))

    p.Elements<Wordprocessing.BookmarkStart>() |> Seq.exists marked
    && p.ChildElements
       |> Seq.forall (function
           | :? Wordprocessing.ParagraphProperties as props -> ownProperties props
           | :? Wordprocessing.BookmarkStart as bookmark -> marked bookmark
           | other -> other :? Wordprocessing.BookmarkEnd)

/// The section break a paragraph carries, if it does.
let private sectionBreakOf (p: Wordprocessing.Paragraph) : Wordprocessing.SectionProperties option =
    p.ParagraphProperties
    |> Option.ofObj
    |> Option.bind (fun props -> Option.ofObj props.SectionProperties)

/// The separator: directly between two tables, with no section break
/// and no tracked change on its mark. Word may have rewritten the rest
/// of its properties.
let private isTableSeparator (p: Wordprocessing.Paragraph) : bool =
    p.PreviousSibling() :? Wordprocessing.Table
    && p.NextSibling() :? Wordprocessing.Table
    && p
       |> holdsOnlyMark TableSeparatorBookmark (fun props ->
           isNull props.SectionProperties && (paragraphMarkRevision props).IsNone)

/// The end of a cell: the cell's last element, behind something other
/// than a paragraph, and with no properties.
let private isCellEnd (p: Wordprocessing.Paragraph) : bool =
    p.Parent :? Wordprocessing.TableCell
    && isNull (p.NextSibling())
    && not (p.PreviousSibling() :? Wordprocessing.Paragraph)
    && p |> holdsOnlyMark CellEndBookmark (fun props -> not props.HasChildren)

/// The section break: the break is its only property, and no paragraph
/// of the same section stands before it. Where one does, dropping this
/// one would move the break onto that one.
let private isSectionBreak (p: Wordprocessing.Paragraph) : bool =
    (sectionBreakOf p).IsSome
    && (match p.PreviousSibling() with
        | :? Wordprocessing.Paragraph as before -> (sectionBreakOf before).IsSome
        | _ -> true)
    && p
       |> holdsOnlyMark SectionBreakBookmark (fun props -> props.ChildElements.Count = 1)

// ─── Block / table import (mutually recursive via cells) ─────────

let rec private importTable
    (residue: ResizeArray<ResidueEntry>)
    (locationPrefix: string)
    (t: Wordprocessing.Table)
    : TableModel =
    let rows = ResizeArray<TableRow>()
    let mutable rawProperties = None
    let mutable rawGrid = None

    for child in t.ChildElements do
        match child with
        | :? Wordprocessing.TableProperties as props -> rawProperties <- Some props.OuterXml
        | :? Wordprocessing.TableGrid as grid -> rawGrid <- Some grid.OuterXml
        | :? Wordprocessing.TableRow as tr ->
            let rowLocation = sprintf "%s, row %d" locationPrefix (rows.Count + 1)
            let cells = ResizeArray<TableCell>()
            let mutable rowProps = None

            for rowChild in tr.ChildElements do
                match rowChild with
                | :? Wordprocessing.TableRowProperties as props -> rowProps <- Some props.OuterXml
                | :? Wordprocessing.TableCell as tc ->
                    let cellLocation = sprintf "%s, cell %d" rowLocation (cells.Count + 1)
                    let blocks = ResizeArray<Block>()
                    let mutable cellProps = None

                    for cellChild in tc.ChildElements do
                        match cellChild with
                        | :? Wordprocessing.TableCellProperties as props -> cellProps <- Some props.OuterXml
                        | other ->
                            let blockLocation = sprintf "%s, block %d" cellLocation (blocks.Count + 1)

                            importBlockElement residue blockLocation other |> Option.iter blocks.Add

                    cells.Add {
                        Blocks = List.ofSeq blocks
                        RawProperties = cellProps
                    }
                | other ->
                    residue.Add {
                        ElementKind = qualifiedName other
                        Location = rowLocation
                        Reason = "table-row content outside the model's vocabulary"
                        Disposition = Dropped
                    }

            rows.Add {
                Cells = List.ofSeq cells
                RawProperties = rowProps
            }
        | other ->
            residue.Add {
                ElementKind = qualifiedName other
                Location = locationPrefix
                Reason = "table content outside the model's vocabulary"
                Disposition = Dropped
            }

    {
        Rows = List.ofSeq rows
        RawProperties = rawProperties
        RawGrid = rawGrid
    }

/// Classify one body-level (or cell-level) element. `None` for the
/// elements that produce no block: the body-level `w:sectPr`, handled
/// by the caller, and the paragraphs the writer adds.
and private importBlockElement
    (residue: ResizeArray<ResidueEntry>)
    (location: string)
    (el: OpenXmlElement)
    : Block option =
    match el with
    | :? Wordprocessing.Paragraph as p when isTableSeparator p || isCellEnd p || isSectionBreak p -> None
    | :? Wordprocessing.Paragraph as p ->
        let paragraph, numbering = importParagraph residue location p
        Some(Block.classify numbering paragraph)
    | :? Wordprocessing.Table as t -> Some(Table(importTable residue location t))
    | :? Wordprocessing.SectionProperties -> None
    | other ->
        residue.Add {
            ElementKind = qualifiedName other
            Location = location
            Reason = "block-level element outside the model's vocabulary; carried verbatim"
            Disposition = CarriedOpaque
        }

        Some(OpaqueBlock other.OuterXml)

// ─── Part imports ────────────────────────────────────────────────

let private importComments (main: MainDocumentPart) : Comment list =
    match main.WordprocessingCommentsPart with
    | null -> []
    | part ->
        match part.Comments with
        | null -> []
        | comments ->
            comments.Elements<Wordprocessing.Comment>()
            |> Seq.choose (fun c ->
                parseId c.Id
                |> Option.map (fun id -> {
                    Id = id
                    Author = stringValue c.Author |> Option.defaultValue ""
                    Initials = stringValue c.Initials
                    Date = dateValue c.Date
                    Text =
                        c.Elements<Wordprocessing.Paragraph>()
                        |> Seq.map _.InnerText
                        |> String.concat "\n"
                }))
            |> List.ofSeq

let private importStyles (main: MainDocumentPart) : StyleDefinitions =
    match main.StyleDefinitionsPart with
    | null -> StyleDefinitions.empty
    | part ->
        match part.Styles with
        | null -> StyleDefinitions.empty
        | styles ->
            let infos =
                styles.Elements<Wordprocessing.Style>()
                |> Seq.choose (fun s ->
                    stringValue s.StyleId
                    |> Option.map (fun styleId -> {
                        StyleId = styleId
                        Name =
                            match s.StyleName with
                            | null -> None
                            | name -> stringValue name.Val
                        Type =
                            if isNull (box s.Type) || not s.Type.HasValue then
                                None
                            else
                                Some s.Type.InnerText
                        BasedOn =
                            match s.BasedOn with
                            | null -> None
                            | basedOn -> stringValue basedOn.Val
                    }))
                |> List.ofSeq

            {
                Styles = infos
                RawXml = Some styles.OuterXml
            }

let private importNumbering (main: MainDocumentPart) : NumberingDefinitions =
    match main.NumberingDefinitionsPart with
    | null -> NumberingDefinitions.empty
    | part ->
        match part.Numbering with
        | null -> NumberingDefinitions.empty
        | numbering ->
            let instances =
                numbering.Elements<Wordprocessing.NumberingInstance>()
                |> Seq.choose (fun n ->
                    if isNull (box n.NumberID) || not n.NumberID.HasValue then
                        None
                    else
                        Some {
                            NumberingId = n.NumberID.Value
                            AbstractNumberingId =
                                match n.AbstractNumId with
                                | null -> None
                                | abstractId ->
                                    if isNull (box abstractId.Val) || not abstractId.Val.HasValue then
                                        None
                                    else
                                        Some abstractId.Val.Value
                        })
                |> List.ofSeq

            {
                Instances = instances
                RawXml = Some numbering.OuterXml
            }

// ─── Entry points ────────────────────────────────────────────────

/// Import a `.docx` from a stream. The stream must be readable and
/// positioned at the package start; it is not disposed.
let fromStream (stream: Stream) : ImportedDocument =
    use doc = Package.openRead stream
    let main = Package.mainPart doc

    let body =
        match main.Document with
        | null -> failwith "Main document part has no w:document content."
        | document ->
            match document.Body with
            | null -> failwith "w:document has no w:body."
            | body -> body

    let residue = ResizeArray<ResidueEntry>()
    let sections = ResizeArray<Section>()
    let blocks = ResizeArray<Block>()

    let closeSection (rawSectPr: string option) =
        sections.Add {
            Blocks = List.ofSeq blocks
            RawProperties = rawSectPr
        }

        blocks.Clear()

    for child in body.ChildElements do
        match child with
        | :? Wordprocessing.SectionProperties as sectPr ->
            // The final section's properties sit directly under
            // w:body; intermediate section breaks ride a paragraph.
            closeSection (Some sectPr.OuterXml)
        | el ->
            let location =
                sprintf "section %d, block %d" (sections.Count + 1) (blocks.Count + 1)

            importBlockElement residue location el |> Option.iter blocks.Add

            match el with
            | :? Wordprocessing.Paragraph as p ->
                sectionBreakOf p
                |> Option.iter (fun sectPr -> closeSection (Some sectPr.OuterXml))
            | _ -> ()

    if blocks.Count > 0 || sections.Count = 0 then
        closeSection None

    {
        Model = {
            Sections = List.ofSeq sections
            Styles = importStyles main
            Numbering = importNumbering main
            Comments = importComments main
        }
        Residue = { Entries = List.ofSeq residue }
        CustomParts = Package.readCustomParts doc
    }

/// Import a `.docx` from raw bytes.
let fromBytes (bytes: byte[]) : ImportedDocument =
    use stream = new MemoryStream(bytes)
    fromStream stream