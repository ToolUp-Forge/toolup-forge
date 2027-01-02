// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The writer gives the same package bytes for the same document, and
/// `Package.normalise` gives the same guarantee to a caller that edits
/// a written package.
module ToolUp.OpenXml.Tests.InProcess.DeterministicPackageTests

open System
open System.IO
open System.IO.Compression
open System.Threading
open System.Xml.Linq
open Expecto
open DocumentFormat.OpenXml.Packaging
open ToolUp.OpenXml
open ToolUp.OpenXml.Tests
open ToolUp.OpenXml.Tests.Corpus

// ─── Documents under test ────────────────────────────────────────

let private when' = DateTimeOffset(2026, 6, 12, 10, 0, 0, TimeSpan.Zero)

/// A complete one-pixel PNG.
let private png =
    Convert.FromBase64String
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="

let private svg =
    "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 40 20\"><rect width=\"40\" height=\"20\"/></svg>"

let private paragraph (text: string) =
    ParagraphModel.create [ Run.plain text ]

/// Styles (a heading), numbering (a list item) and comments: every
/// part the writer adds beside the main one.
let private fuller: DocModel = {
    DocModel.ofBlocks [
        Heading(1, paragraph "Title")
        Paragraph {
            paragraph "Commented text" with
                CommentIds = [ 0 ]
        }
        ListItem({ NumberingId = 1; Level = 0 }, paragraph "First item")
        Table {
            Rows = [
                {
                    Cells = [
                        {
                            Blocks = [ Paragraph(paragraph "Cell") ]
                            RawProperties = None
                        }
                    ]
                    RawProperties = None
                }
            ]
            RawProperties = None
            RawGrid = None
        }
    ] with
        Comments = [
            {
                Id = 0
                Author = "Reviewer"
                Initials = Some "R"
                Date = Some when'
                Text = "A comment"
            }
        ]
}

let private withPictures: DocModel = {
    fuller with
        Sections =
            fuller.Sections
            @ [
                Section.create [
                    Figures.image png "image/png" Intrinsic
                    Figures.svg svg Intrinsic (Some png)
                ]
            ]
}

let private customPart (name: string) : CustomPart = {
    PartUri = sprintf "/myapp/%s.xml" name
    ContentType = "application/vnd.myapp.sidecar+xml"
    RelationshipType = "http://example.test/relationships/sidecar"
    Content = sprintf "<sidecar name=\"%s\"/>" name
}

let private customParts = [ customPart "tree"; customPart "meta" ]

let private redline () : byte[] =
    let edits = {
        Author = { Name = "Reviewer"; Initials = None }
        Timestamp = when'
        Edits = [
            ReplaceText({ Section = 0; Block = 1 }, "Commented", "Marked")
            AddComment({ Section = 0; Block = 0 }, "A second comment")
        ]
    }

    match Revisions.applyTracked edits withPictures with
    | Ok revised -> Emit.toBytes revised
    | Error problem -> failtestf "the fixture edit must apply: %A" problem

/// A caller that opens a written package, changes the body, adds two
/// pictures of its own and saves.
let private editedPackage (written: byte[]) : byte[] =
    use stream = new MemoryStream()
    stream.Write(written, 0, written.Length)

    (use doc = Package.openEdit stream
     let main = Package.mainPart doc

     for ordinal in 1..2 do
         let picture = main.AddImagePart(ImagePartType.Png, sprintf "rEdited%d" ordinal)
         use payload = new MemoryStream(png)
         picture.FeedData payload

     main.Document.Body.AppendChild(DocumentFormat.OpenXml.Wordprocessing.Paragraph())
     |> ignore

     main.Document.Save())

    stream.ToArray()

/// Emitted once, before either edit: the edits are what is compared.
let private written = lazy (Emit.toBytes withPictures)

let private cases: (string * (unit -> byte[])) list = [
    "an empty document", (fun () -> Emit.toBytes DocModel.empty)
    "styles, numbering and comments", (fun () -> Emit.toBytes fuller)
    "pictures", (fun () -> Emit.toBytes withPictures)
    "custom parts", (fun () -> Emit.toBytesWith customParts withPictures)
    "tracked changes", redline
    "a document read back and written again", (fun () -> Emit.toBytes (Import.fromBytes written.Value).Model)
    "a written package the caller edited", (fun () -> Package.normalise (editedPackage written.Value))
]

/// Every case written twice, with one wait between the two rounds. A
/// zip entry's time has a two-second grain, so a shorter wait could
/// let two clock readings agree.
let private rounds =
    lazy
        (let round () =
            cases |> List.map (fun (_, write) -> write ())

         let first = round ()
         Thread.Sleep 3000
         List.zip first (round ()))

// ─── Package readers ─────────────────────────────────────────────

let private entriesOf (bytes: byte[]) : (string * DateTime * byte[]) list =
    use stream = new MemoryStream(bytes)
    use archive = new ZipArchive(stream, ZipArchiveMode.Read)

    archive.Entries
    |> Seq.map (fun entry ->
        use content = entry.Open()
        use buffer = new MemoryStream()
        content.CopyTo buffer
        entry.FullName, entry.LastWriteTime.DateTime, buffer.ToArray())
    |> List.ofSeq

let private contentsOf (bytes: byte[]) =
    entriesOf bytes
    |> List.map (fun (name, _, content) -> name, content)
    |> List.sortBy fst

/// Target and id of every relationship in one `.rels` entry.
let private relationshipsIn (entryName: string) (bytes: byte[]) : (string * string) list =
    entriesOf bytes
    |> List.filter (fun (name, _, _) -> name = entryName)
    |> List.collect (fun (_, _, content) ->
        use stream = new MemoryStream(content)

        (XDocument.Load stream).Root.Elements()
        |> Seq.map (fun rel -> rel.Attribute(XName.Get "Target").Value, rel.Attribute(XName.Get "Id").Value)
        |> List.ofSeq)

/// The same entries in the opposite order, with the current time and
/// no compression.
let private repackedBackwards (bytes: byte[]) : byte[] =
    use output = new MemoryStream()

    (use archive = new ZipArchive(output, ZipArchiveMode.Create, true)

     for name, _, content in List.rev (entriesOf bytes) do
         use entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open()
         entry.Write(content, 0, content.Length))

    output.ToArray()

// ─── Tests ───────────────────────────────────────────────────────

let tests =
    testList "DeterministicPackage" [
        testList
            "two writes some seconds apart give the same bytes"
            (cases
             |> List.mapi (fun index (name, _) -> test name {
                 let first, second = rounds.Value[index]

                 Expect.equal (contentsOf second) (contentsOf first) "the entries' content is the same"
                 Expect.isTrue (second = first) "the package bytes are the same"
             }))

        test "every entry carries the one fixed time" {
            for bytes, _ in rounds.Value do
                for name, time, _ in entriesOf bytes do
                    Expect.equal time (DateTime(1980, 1, 1)) (sprintf "the time of %s" name)
        }

        test "every relationship id the writer chooses follows from the document" {
            let bytes = Emit.toBytesWith customParts withPictures

            Expect.equal
                (relationshipsIn "_rels/.rels" bytes)
                [
                    "/word/document.xml", "rTuMain"
                    "/myapp/tree.xml", "rTuPart1"
                    "/myapp/meta.xml", "rTuPart2"
                ]
                "the package root's relationships"

            Expect.equal
                (relationshipsIn "word/_rels/document.xml.rels" bytes)
                [
                    "/word/styles.xml", "rTuStyles"
                    "/word/numbering.xml", "rTuNumbering"
                    "/word/comments.xml", "rTuComments"
                    "/media/image.png", "rTuFigImg1"
                    "/media/image.svg", "rTuFigSvg2"
                    "/media/image2.png", "rTuFigFbk2"
                ]
                "the main part's relationships"
        }

        test "a custom part attached later takes an id no relationship holds" {
            use stream = new MemoryStream()
            Emit.toStreamWith customParts fuller stream
            // Replaces the first part, whose id is then free, and adds one.
            Package.attachCustomParts stream [ customPart "tree"; customPart "third" ]

            Expect.equal
                (relationshipsIn "_rels/.rels" (stream.ToArray()) |> List.sort)
                [
                    "/myapp/meta.xml", "rTuPart2"
                    "/myapp/third.xml", "rTuPart3"
                    "/myapp/tree.xml", "rTuPart1"
                    "/word/document.xml", "rTuMain"
                ]
                "three custom parts under three ids"
        }

        test "the stream and byte entry points agree, and a longer stream is cut to the package" {
            use stream = new MemoryStream()
            stream.Write(Array.create 200000 0xFFuy, 0, 200000)
            Emit.toStreamWith customParts withPictures stream
            Expect.isTrue (stream.ToArray() = Emit.toBytesWith customParts withPictures) "with custom parts"

            Emit.toStream withPictures stream
            Expect.isTrue (stream.ToArray() = Emit.toBytes withPictures) "without custom parts"
            Expect.equal stream.Position stream.Length "the stream is left at the package's end"
        }

        testList "normalise" [
            test "a written package is already normalised" {
                let bytes = Emit.toBytesWith customParts withPictures
                Expect.isTrue (Package.normalise bytes = bytes) "a second pass changes nothing"
            }

            test "the bytes follow from the entries' names and content alone" {
                let bytes = Emit.toBytes withPictures
                let repacked = repackedBackwards bytes

                Expect.isFalse (repacked = bytes) "the repacked container differs"
                Expect.isTrue (Package.normalise repacked = bytes) "and normalises to the same bytes"
            }

            test "an edited package keeps every part it was given and stays valid" {
                let edited = editedPackage written.Value
                let normalised = Package.normalise edited

                Expect.equal (contentsOf normalised) (contentsOf edited) "no entry's content moves"
                Expect.isEmpty (Fixtures.validate normalised) "the package validates"
            }

            test "two different documents still give different bytes" {
                Expect.isFalse
                    (Emit.toBytes (DocModel.ofBlocks [ Paragraph(paragraph "one") ]) = Emit.toBytes (
                        DocModel.ofBlocks [ Paragraph(paragraph "two") ]
                    ))
                    "the writer has not been made constant"
            }
        ]

        // The corpus packages are built by the packaging library alone,
        // with random ids and the current time, which is the shape every
        // package written before this guarantee has.
        testList
            "a package reads the same whether or not it is normalised"
            (CorpusFixtures.all
             |> List.map (fun fixture -> test fixture.Name {
                 let package = fixture.Build()
                 let before = Import.fromBytes package
                 let after = Import.fromBytes (Package.normalise package)

                 Expect.equal after before "the import is unchanged"
             }))
    ]