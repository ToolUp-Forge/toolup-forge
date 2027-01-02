// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The two paragraphs the writer adds because the format requires them:
/// the one that closes a table cell and the one that carries a section
/// break. Each is marked, and the importer drops a marked one, so a
/// document reads back with the blocks it was given.
module ToolUp.OpenXml.Tests.InProcess.WriterParagraphsTests

open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging
open Expecto
open ToolUp.OpenXml
open ToolUp.OpenXml.Tests
open ToolUp.OpenXml.Tests.InProcess.AdjacentTablesTests

// ─── Documents under test ────────────────────────────────────────

[<Literal>]
let private WordNamespace =
    "http://schemas.openxmlformats.org/wordprocessingml/2006/main"

/// Section properties that tell one section from the next.
let private pageOf (width: int) (height: int) =
    Some(
        sprintf
            "<w:sectPr xmlns:w=\"%s\"><w:pgSz w:w=\"%d\" w:h=\"%d\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/></w:sectPr>"
            WordNamespace
            width
            height
    )

/// Each section has a page of its own width, so a break that moved
/// shows.
let private sectioned (sections: Block list list) : DocModel = {
    DocModel.empty with
        Sections =
            sections
            |> List.mapi (fun i blocks -> {
                Blocks = blocks
                RawProperties = pageOf (10000 + i) 12000
            })
}

let private control =
    OpaqueBlock(
        sprintf
            "<w:sdt xmlns:w=\"%s\"><w:sdtPr><w:id w:val=\"12\"/></w:sdtPr><w:sdtContent><w:p><w:r><w:t>in control</w:t></w:r></w:p></w:sdtContent></w:sdt>"
            WordNamespace
    )

let private cellEndsInTable =
    DocModel.ofBlocks [ oneCellTable [ paragraph "in cell"; table "A" ]; paragraph "after" ]

let private sectionEndsInTable =
    sectioned [ [ paragraph "before"; table "A" ]; [ paragraph "after" ] ]

/// A name, the document, and how many paragraphs the writer marks in
/// it.
let private documents: (string * DocModel * int) list = [
    "a cell that ends in a table", cellEndsInTable, 1
    "a cell that holds one table and nothing else",
    DocModel.ofBlocks [ oneCellTable [ table "A" ]; paragraph "after" ],
    1
    "a cell that holds two tables and nothing else",
    DocModel.ofBlocks [ oneCellTable [ table "A"; table "B" ]; paragraph "after" ],
    2
    "a cell in a cell, each ending in a table",
    DocModel.ofBlocks [ oneCellTable [ oneCellTable [ table "A" ] ]; paragraph "after" ],
    2
    "a cell that ends in something carried opaquely",
    DocModel.ofBlocks [ oneCellTable [ paragraph "in cell"; control ]; paragraph "after" ],
    1
    "a cell with no blocks", DocModel.ofBlocks [ oneCellTable []; paragraph "after" ], 1
    "a section that ends in a table", sectionEndsInTable, 1
    "a section that ends in two tables, before one that starts with a table",
    sectioned [ [ table "A"; table "B" ]; [ table "C"; paragraph "after" ] ],
    2
    "two sections that each hold one table and nothing else",
    sectioned [ [ table "A" ]; [ table "B" ]; [ paragraph "after" ] ],
    2
    "a section that ends in something carried opaquely",
    sectioned [ [ paragraph "before"; control ]; [ paragraph "after" ] ],
    1
    "a first section with no blocks", sectioned [ []; [ paragraph "after" ] ], 1
    "a middle section with no blocks", sectioned [ [ paragraph "before" ]; []; [ paragraph "after" ] ], 1
    "a section that ends in a table whose cell ends in a table",
    sectioned [ [ oneCellTable [ table "A" ] ]; [ paragraph "after" ] ],
    2
]

// ─── Readers ─────────────────────────────────────────────────────

/// The width of each section's page, in the order the sections stand.
let private pages (model: DocModel) : string list =
    model.Sections
    |> List.map (fun section ->
        match section.RawProperties with
        | None -> "-"
        | Some raw ->
            let page =
                Wordprocessing.SectionProperties(raw).GetFirstChild<Wordprocessing.PageSize>()

            string page.Width.Value)

/// The paragraph that closes the first cell.
let private cellEnd (body: Wordprocessing.Body) : Wordprocessing.Paragraph =
    (body.Descendants<Wordprocessing.TableCell>() |> Seq.head).LastChild :?> Wordprocessing.Paragraph

/// The paragraph that carries the first section break.
let private sectionBreak (body: Wordprocessing.Body) : Wordprocessing.Paragraph =
    body.Elements<Wordprocessing.Paragraph>()
    |> Seq.find (fun p -> p.Descendants<Wordprocessing.SectionProperties>() |> Seq.isEmpty |> not)

/// The two added paragraphs: where each stands, a document that has
/// it, how to find it, and the document's shape with it returned as a
/// block holding this text.
let private added
    : (string * DocModel * (Wordprocessing.Body -> Wordprocessing.Paragraph) * (string -> string list)) list = [
    "the end of a cell",
    cellEndsInTable,
    cellEnd,
    (fun text -> [ sprintf "table('in cell' table('A') '%s') 'after'" text ])
    "a section break",
    sectionEndsInTable,
    sectionBreak,
    (fun text -> [ sprintf "'before' table('A') '%s'" text; "'after'" ])
]

/// The document after `edit` has changed the paragraph the writer
/// added to it.
let private reimportEdited
    (model: DocModel)
    (find: Wordprocessing.Body -> Wordprocessing.Paragraph)
    (edit: Wordprocessing.Paragraph -> unit)
    : DocModel =
    (Emit.toBytes model |> editBody (find >> edit) |> Import.fromBytes).Model

let private propertiesOf (p: Wordprocessing.Paragraph) : Wordprocessing.ParagraphProperties =
    if isNull p.ParagraphProperties then
        p.PrependChild(Wordprocessing.ParagraphProperties()) |> ignore

    p.ParagraphProperties

/// Edits that give the added paragraph something of the document's.
let private edits: (string * string * (Wordprocessing.Paragraph -> unit)) list = [
    "somebody typed into", "typed in Word", (fun p -> p.AppendChild(Fixtures.plainRun "typed in Word") |> ignore)

    "given a property",
    "",
    (fun p ->
        (propertiesOf p).Justification <-
            Wordprocessing.Justification(Val = EnumValue Wordprocessing.JustificationValues.Center))

    "given a bookmark",
    "",
    (fun p ->
        p.AppendChild(Wordprocessing.BookmarkStart(Id = StringValue "7", Name = StringValue "here"))
        |> ignore

        p.AppendChild(Wordprocessing.BookmarkEnd(Id = StringValue "7")) |> ignore)

    "whose mark is a tracked change",
    "",
    (fun p ->
        let mark = Wordprocessing.ParagraphMarkRunProperties()

        mark.AppendChild(Wordprocessing.Deleted(Id = StringValue "1", Author = StringValue "Reviewer"))
        |> ignore

        (propertiesOf p).ParagraphMarkRunProperties <- mark)
]

/// A caller's own last paragraph: bare, and with something on it.
let private callers: (string * ParagraphModel) list = [
    "empty", ParagraphModel.create []
    "with text", ParagraphModel.create [ Run.plain "end" ]
    "with a style",
    {
        ParagraphModel.create [] with
            StyleId = Some "Note"
    }
    "with properties",
    {
        ParagraphModel.create [] with
            RawProperties = Some(sprintf "<w:pPr xmlns:w=\"%s\"><w:jc w:val=\"center\"/></w:pPr>" WordNamespace)
    }
    "with a comment",
    {
        ParagraphModel.create [] with
            CommentIds = [ 0 ]
    }
    "whose mark is a tracked change",
    {
        ParagraphModel.create [] with
            MarkRevision = Some(Inserted { Author = "Reviewer"; Date = None })
    }
]

// ─── Tests ───────────────────────────────────────────────────────

let tests =
    testList "WriterParagraphs" [
        testList
            "writing then importing gives back the blocks written"
            (documents
             |> List.map (fun (name, model, _) -> test name {
                 let first = readBack model
                 Expect.equal (shapeOf first.Model) (shapeOf model) "the same blocks in the same sections"
                 Expect.equal (pages first.Model) (pages model) "each section break stands where it was written"

                 Expect.isEmpty
                     (first.Residue.Entries |> List.filter (fun entry -> entry.Disposition = Dropped))
                     "nothing is reported as lost"

                 Expect.equal (readBack first.Model).Model first.Model "a second round trip changes nothing"
             }))

        testList
            "the written document"
            (documents
             |> List.map (fun (name, model, marks) -> test name {
                 let bytes = Emit.toBytes model
                 let names = inBody bookmarks bytes

                 Expect.hasLength names marks "the writer marks each paragraph it adds"
                 Expect.equal (List.distinct names) names "each mark has a name of its own"

                 Expect.isEmpty
                     (Fixtures.validate bytes |> List.map _.Description)
                     "the package validates against the schema"

                 Expect.isTrue (Emit.toBytes model = bytes) "two writes give the same bytes"
             }))

        testList "a paragraph Word has saved is still dropped" [
            // Word gives the paragraph ids of its own and renumbers the
            // bookmark; it keeps the name.
            for place, model, find, _ in added do
                test place {
                    let saved =
                        reimportEdited model find (fun p ->
                            p.RsidParagraphAddition <- HexBinaryValue "001436BE"
                            p.RsidRunAdditionDefault <- HexBinaryValue "001436BE"
                            p.ParagraphId <- HexBinaryValue "79374A7A"
                            p.TextId <- HexBinaryValue "77777777"

                            for start in p.Elements<Wordprocessing.BookmarkStart>() do
                                start.Id <- StringValue "0"

                            for finish in p.Elements<Wordprocessing.BookmarkEnd>() do
                                finish.Id <- StringValue "0")

                    Expect.equal (shapeOf saved) (shapeOf model) "the same blocks"
                }
        ]

        testList "a caller's own paragraph survives" [
            for name, own in callers do
                test (sprintf "%s, at the end of a cell" name) {
                    let model =
                        DocModel.ofBlocks [ oneCellTable [ table "A"; Paragraph own ]; paragraph "after" ]

                    let bytes = Emit.toBytes model
                    Expect.isEmpty (inBody bookmarks bytes) "the writer adds no paragraph"
                    Expect.equal (shapeOf (Import.fromBytes bytes).Model) (shapeOf model) "the paragraph is returned"
                }

                test (sprintf "%s, at the end of a section" name) {
                    let model = sectioned [ [ table "A"; Paragraph own ]; [ paragraph "after" ] ]
                    let bytes = Emit.toBytes model
                    let back = (Import.fromBytes bytes).Model
                    Expect.isEmpty (inBody bookmarks bytes) "the writer adds no paragraph"
                    Expect.equal (shapeOf back) (shapeOf model) "the paragraph is returned"
                    Expect.equal (pages back) (pages model) "the section break stays"
                }
        ]

        testList "an added paragraph that now belongs to the document is returned" [
            for place, model, find, returned in added do
                for name, text, edit in edits do
                    test (sprintf "%s %s" place name) {
                        let back = reimportEdited model find edit
                        Expect.equal (shapeOf back) (returned text) "the paragraph is a block"
                        Expect.equal (pages back) (pages model) "the section breaks stay"
                    }

                test (sprintf "%s behind a paragraph somebody put before it" place) {
                    let back =
                        reimportEdited model find (fun p -> p.InsertBeforeSelf(Fixtures.paragraph "new") |> ignore)

                    // The writer would not add one here, and a section
                    // break would move onto the new paragraph.
                    Expect.equal
                        (shapeOf back)
                        (returned "" |> List.map _.Replace("table('A') ''", "table('A') 'new' ''"))
                        "both paragraphs are blocks"

                    Expect.equal (pages back) (pages model) "the section breaks stay"
                }

            test "the end of a cell that no longer ends it" {
                let back =
                    reimportEdited cellEndsInTable cellEnd (fun p ->
                        p.InsertAfterSelf(Fixtures.paragraph "new") |> ignore)

                Expect.equal
                    (shapeOf back)
                    [ "table('in cell' table('A') '' 'new') 'after'" ]
                    "both paragraphs are blocks"
            }

            test "a section break whose break is gone" {
                let back =
                    reimportEdited sectionEndsInTable sectionBreak (fun p -> p.ParagraphProperties.Remove())

                Expect.equal (shapeOf back) [ "'before' table('A') '' 'after'" ] "one section, with the paragraph in it"
            }
        ]

        testList "a package with no marks reads as it did" [
            for place, model, find, returned in added do
                test place {
                    let back =
                        reimportEdited model find (fun p ->
                            p.Elements<Wordprocessing.BookmarkStart>()
                            |> Seq.toArray
                            |> Array.iter _.Remove()

                            p.Elements<Wordprocessing.BookmarkEnd>() |> Seq.toArray |> Array.iter _.Remove())

                    Expect.equal (shapeOf back) (returned "") "the paragraph is returned, as an earlier version's was"
                    Expect.equal (pages back) (pages model) "the section breaks stay"
                }
        ]

        test "a document whose cells and sections end in paragraphs holds no mark" {
            let model =
                sectioned [
                    [ table "A"; paragraph "before" ]
                    [ oneCellTable [ table "B"; paragraph "end" ]; paragraph "between" ]
                    [ table "C" ]
                ]

            Expect.isEmpty (inBody bookmarks (Emit.toBytes model)) "no mark is written"
        }
    ]