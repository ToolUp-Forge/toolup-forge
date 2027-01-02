// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Two tables that follow each other. Word joins two table elements
/// with nothing between them into one table, so the writer puts a
/// separator there and the importer drops it again.
module ToolUp.OpenXml.Tests.InProcess.AdjacentTablesTests

open System.IO
open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging
open Expecto
open ToolUp.OpenXml
open ToolUp.OpenXml.Tests

// ─── Documents under test ────────────────────────────────────────

let paragraph (text: string) =
    Paragraph(ParagraphModel.create [ Run.plain text ])

let emptyParagraph = Paragraph(ParagraphModel.create [])

let oneCellTable (blocks: Block list) =
    Table {
        Rows = [
            {
                Cells = [
                    {
                        Blocks = blocks
                        RawProperties = None
                    }
                ]
                RawProperties = None
            }
        ]
        RawProperties = None
        RawGrid = None
    }

let table (name: string) = oneCellTable [ paragraph name ]

/// The blocks as they stand in the body, and the same blocks inside a
/// table cell.
let private places: (string * (Block list -> Block list)) list = [
    "in the body", id
    "in a cell", (fun blocks -> [ oneCellTable blocks ])
]

/// Every case ends in a paragraph, so the separator is the only mark
/// in it: `WriterParagraphsTests` covers a cell that ends in a table.
let private runs: (string * Block list) list = [
    "two tables", [ table "A"; table "B"; paragraph "end" ]
    "three tables", [ paragraph "start"; table "A"; table "B"; table "C"; paragraph "end" ]
]

let private documents =
    runs
    |> List.collect (fun (run, blocks) ->
        places
        |> List.map (fun (place, put) -> sprintf "%s %s" run place, DocModel.ofBlocks (put blocks)))

// ─── Readers ─────────────────────────────────────────────────────

/// The blocks as nested kinds and text: what a caller wrote, without
/// the table properties an import fills in.
let rec shape (blocks: Block list) : string =
    blocks
    |> List.map (function
        | Table t ->
            t.Rows
            |> List.collect _.Cells
            |> List.map (fun cell -> shape cell.Blocks)
            |> String.concat "|"
            |> sprintf "table(%s)"
        | Paragraph p -> sprintf "'%s'" (ParagraphModel.text p)
        | OpaqueBlock _ -> "opaque"
        | other -> sprintf "%A" other)
    |> String.concat " "

let shapeOf (model: DocModel) =
    model.Sections |> List.map (fun section -> shape section.Blocks)

let readBack (model: DocModel) : ImportedDocument = Import.fromBytes (Emit.toBytes model)

/// What `read` makes of the written body.
let inBody (read: Wordprocessing.Body -> 'a) (bytes: byte[]) : 'a =
    use stream = new MemoryStream(bytes)
    use doc = Package.openRead stream
    read doc.MainDocumentPart.Document.Body

/// The package after `edit` has changed its body.
let editBody (edit: Wordprocessing.Body -> unit) (bytes: byte[]) : byte[] =
    use stream = new MemoryStream()
    stream.Write(bytes, 0, bytes.Length)

    (use doc = Package.openEdit stream
     edit doc.MainDocumentPart.Document.Body
     doc.MainDocumentPart.Document.Save())

    stream.ToArray()

/// The elements, other than tables, that stand alone between two
/// tables.
let private betweenTables (body: Wordprocessing.Body) : OpenXmlElement list =
    body.Descendants<Wordprocessing.Table>()
    |> Seq.map _.NextSibling()
    |> Seq.filter (fun next ->
        not (isNull next)
        && not (next :? Wordprocessing.Table)
        && next.NextSibling() :? Wordprocessing.Table)
    |> List.ofSeq

let private joinedTables (body: Wordprocessing.Body) : int =
    body.Descendants<Wordprocessing.Table>()
    |> Seq.filter (fun t -> t.NextSibling() :? Wordprocessing.Table)
    |> Seq.length

let bookmarks (body: Wordprocessing.Body) : string list =
    body.Descendants<Wordprocessing.BookmarkStart>()
    |> Seq.map _.Name.Value
    |> List.ofSeq

let private twoTables = DocModel.ofBlocks [ table "A"; table "B"; paragraph "end" ]

/// The two-table package with its separator replaced by this XML.
let private withSeparatorXml (xml: string) : byte[] =
    Emit.toBytes twoTables
    |> editBody (fun body ->
        let separator = betweenTables body |> List.exactlyOne
        let holder = Wordprocessing.Body xml
        let replacement = holder.FirstChild
        replacement.Remove()
        separator.InsertAfterSelf replacement |> ignore
        separator.Remove())

/// The two-table package with its separator changed in place.
let private withSeparatorEdited (edit: Wordprocessing.Paragraph -> unit) : byte[] =
    Emit.toBytes twoTables
    |> editBody (fun body -> betweenTables body |> List.exactlyOne :?> Wordprocessing.Paragraph |> edit)

// ─── Tests ───────────────────────────────────────────────────────

let tests =
    testList "AdjacentTables" [
        testList
            "the written document keeps them apart"
            (documents
             |> List.map (fun (name, model) -> test name {
                 let bytes = Emit.toBytes model

                 Expect.equal (inBody joinedTables bytes) 0 "no table element is followed by another one"

                 Expect.isEmpty
                     (Fixtures.validate bytes |> List.map _.Description)
                     "the package validates against the schema"
             }))

        testList
            "writing then importing gives back the blocks written"
            (documents
             |> List.map (fun (name, model) -> test name {
                 let separators = inBody (betweenTables >> List.length) (Emit.toBytes model)
                 Expect.isGreaterThan separators 0 "the document holds a separator to drop"

                 let first = readBack model
                 Expect.equal (shapeOf first.Model) (shapeOf model) "the same blocks"
                 Expect.isTrue (ResidueReport.isEmpty first.Residue) "nothing is reported as lost"

                 Expect.equal (readBack first.Model).Model first.Model "a second round trip changes nothing"
             }))

        test "each separator in a document carries a mark of its own" {
            let model =
                DocModel.ofBlocks [ table "A"; oneCellTable [ table "B"; table "C"; paragraph "end" ]; table "D" ]

            Expect.equal
                (inBody bookmarks (Emit.toBytes model) |> List.sort)
                [ "_TuTableSeparator1"; "_TuTableSeparator2"; "_TuTableSeparator3" ]
                "three separators under three names"
        }

        test "two writes give the same bytes" {
            for name, model in documents do
                Expect.isGreaterThan
                    (inBody (betweenTables >> List.length) (Emit.toBytes model))
                    0
                    (sprintf "%s: the document holds a separator" name)

                Expect.isTrue (Emit.toBytes model = Emit.toBytes model) (sprintf "%s: the same bytes" name)
        }

        test "a separator Word has saved is still dropped" {
            // Word gives the paragraph ids of its own, drops the zero it
            // takes for the default and renumbers the bookmark.
            let saved =
                withSeparatorXml (
                    "<w:body xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">"
                    + "<w:p w:rsidR=\"00F109EC\" w:rsidRDefault=\"00F109EC\"><w:pPr>"
                    + "<w:spacing w:after=\"0\" w:line=\"1\" w:lineRule=\"exact\"/></w:pPr>"
                    + "<w:bookmarkStart w:id=\"0\" w:name=\"_TuTableSeparator1\"/><w:bookmarkEnd w:id=\"0\"/></w:p>"
                    + "</w:body>"
                )

            Expect.equal (shapeOf (Import.fromBytes saved).Model) (shapeOf twoTables) "the same blocks"
        }

        testList "only the separator is dropped" [
            for place, put in places do
                test (sprintf "a caller's own empty paragraph between two tables, %s" place) {
                    let model =
                        DocModel.ofBlocks (put [ table "A"; emptyParagraph; table "B"; paragraph "end" ])

                    let bytes = Emit.toBytes model
                    Expect.isEmpty (inBody bookmarks bytes) "the writer adds no separator"
                    Expect.equal (shapeOf (Import.fromBytes bytes).Model) (shapeOf model) "the paragraph survives"
                }

            test "a caller's paragraph with the separator's own properties" {
                let properties =
                    Emit.toBytes twoTables
                    |> inBody (fun body ->
                        (betweenTables body |> List.exactlyOne :?> Wordprocessing.Paragraph)
                            .ParagraphProperties.OuterXml)

                let lookalike =
                    Paragraph {
                        ParagraphModel.create [] with
                            RawProperties = Some properties
                    }

                let model = DocModel.ofBlocks [ table "A"; lookalike; table "B"; paragraph "end" ]

                Expect.equal (shapeOf (readBack model).Model) (shapeOf model) "the paragraph survives"
            }

            test "a separator somebody typed into is a paragraph of the document" {
                let typed =
                    withSeparatorEdited (fun p -> p.AppendChild(Fixtures.plainRun "typed in Word") |> ignore)

                Expect.equal
                    (shapeOf (Import.fromBytes typed).Model)
                    [ "table('A') 'typed in Word' table('B') 'end'" ]
                    "the text survives"
            }

            test "a separator given a section break still breaks the section" {
                let broken =
                    withSeparatorEdited (fun p ->
                        p.ParagraphProperties.AppendChild(Wordprocessing.SectionProperties()) |> ignore)

                Expect.equal
                    (shapeOf (Import.fromBytes broken).Model)
                    [ "table('A') ''"; "table('B') 'end'" ]
                    "two sections"
            }

            test "a separator beside something the model carries opaquely still keeps the tables apart" {
                // Word can end a bookmark of the reader's between the
                // table and the separator, and it joins two tables that
                // have only such a marker between them.
                let bookmarked =
                    withSeparatorEdited (fun p ->
                        p.InsertBeforeSelf(Wordprocessing.BookmarkEnd(Id = StringValue "7")) |> ignore)

                let rewritten = Emit.toBytes (Import.fromBytes bookmarked).Model

                Expect.equal
                    (inBody (fun body -> body.ChildElements |> Seq.map _.LocalName |> List.ofSeq) rewritten)
                    [ "tbl"; "bookmarkEnd"; "p"; "tbl"; "p" ]
                    "a paragraph still stands between them"
            }

            test "a separator whose paragraph mark is a tracked change keeps the change" {
                let tracked =
                    withSeparatorEdited (fun p ->
                        let mark = Wordprocessing.ParagraphMarkRunProperties()

                        mark.AppendChild(Wordprocessing.Deleted(Id = StringValue "1", Author = StringValue "Reviewer"))
                        |> ignore

                        p.ParagraphProperties.AppendChild mark |> ignore)

                Expect.equal
                    (shapeOf (Import.fromBytes tracked).Model)
                    [ "table('A') '' table('B') 'end'" ]
                    "the paragraph is returned"
            }
        ]

        test "a package with two tables and nothing between them still reads as two" {
            let bare =
                Emit.toBytes twoTables
                |> editBody (fun body -> betweenTables body |> List.iter _.Remove())

            Expect.equal (inBody joinedTables bare) 1 "the package is the shape an earlier version wrote"
            Expect.equal (shapeOf (Import.fromBytes bare).Model) (shapeOf twoTables) "the same blocks"
        }

        test "a document with no two tables in a row holds no separator" {
            let model =
                DocModel.ofBlocks [
                    table "A"
                    paragraph "between"
                    oneCellTable [ table "B"; paragraph "between"; table "C" ]
                ]

            Expect.equal
                (inBody bookmarks (Emit.toBytes model))
                [ "_TuCellEnd1" ]
                "the one mark is on the paragraph that closes the cell"
        }
    ]