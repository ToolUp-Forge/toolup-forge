// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The package bounds every Office open is held to. The bomb fixtures are
/// generated here, never committed: an ordinary document of each format
/// whose main part is rewritten to carry 64 MiB of XML whitespace after its
/// declaration, so the package stays a valid document and compresses about
/// a thousand to one.
module ToolUp.OpenXml.Tests.PackageBoundsTests

open System
open System.IO
open System.IO.Compression
open System.Text
open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging
open Expecto
open ToolUp.OpenXml.PackageBounds
open KnowledgeBase

// ─── Fixtures ─────────────────────────────────────────────────────

let private xlsx () : byte[] =
    use stream = new MemoryStream()

    do
        use doc = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook)
        let workbookPart = doc.AddWorkbookPart()
        workbookPart.Workbook <- Spreadsheet.Workbook()
        let worksheetPart = workbookPart.AddNewPart<WorksheetPart>()
        let data = Spreadsheet.SheetData()

        for r, cells in List.indexed [ [ "1"; "2" ]; [ "3"; "4" ] ] do
            let row = Spreadsheet.Row(RowIndex = UInt32Value(uint32 (r + 1)))

            for c, value in List.indexed cells do
                let reference = sprintf "%c%d" (char (int 'A' + c)) (r + 1)

                row.AppendChild(
                    Spreadsheet.Cell(CellReference = StringValue reference, CellValue = Spreadsheet.CellValue(value))
                )
                |> ignore

            data.AppendChild row |> ignore

        let worksheet = Spreadsheet.Worksheet()
        worksheet.AppendChild data |> ignore
        worksheetPart.Worksheet <- worksheet
        let sheets = Spreadsheet.Sheets()

        sheets.AppendChild(
            Spreadsheet.Sheet(
                Id = StringValue(workbookPart.GetIdOfPart worksheetPart),
                SheetId = UInt32Value 1u,
                Name = StringValue "data"
            )
        )
        |> ignore

        workbookPart.Workbook.AppendChild sheets |> ignore
        workbookPart.Workbook.Save()

    stream.ToArray()

let private pptx () : byte[] =
    use stream = new MemoryStream()

    do
        use doc = PresentationDocument.Create(stream, PresentationDocumentType.Presentation)
        let presentationPart = doc.AddPresentationPart()
        let slidePart = presentationPart.AddNewPart<SlidePart>("rId1")
        let run = Drawing.Run()
        run.AppendChild(Drawing.Text(Text = "A slide with enough words")) |> ignore
        let paragraph = Drawing.Paragraph()
        paragraph.AppendChild run |> ignore
        let textBody = Presentation.TextBody()
        textBody.AppendChild(Drawing.BodyProperties()) |> ignore
        textBody.AppendChild paragraph |> ignore
        let shape = Presentation.Shape()
        shape.AppendChild(Presentation.ShapeProperties()) |> ignore
        shape.AppendChild textBody |> ignore
        let tree = Presentation.ShapeTree()
        tree.AppendChild shape |> ignore
        let commonSlideData = Presentation.CommonSlideData()
        commonSlideData.AppendChild tree |> ignore
        let slide = Presentation.Slide()
        slide.AppendChild commonSlideData |> ignore
        slidePart.Slide <- slide
        slidePart.Slide.Save()
        let slideIds = Presentation.SlideIdList()

        slideIds.AppendChild(Presentation.SlideId(Id = UInt32Value 256u, RelationshipId = StringValue "rId1"))
        |> ignore

        let presentation = Presentation.Presentation()
        presentation.AppendChild slideIds |> ignore
        presentationPart.Presentation <- presentation
        presentationPart.Presentation.Save()

    stream.ToArray()

let private docx () : byte[] = Fixtures.buildKnowledgeBaseDocx ()

/// The 64 MiB of whitespace a bomb's main part carries.
let private bombPadding = 64L * 1024L * 1024L

/// `package` with the entry `partName` rewritten to carry `padding` bytes of
/// XML whitespace after its declaration.
let private inflate (partName: string) (padding: int64) (package: byte[]) : byte[] =
    use stream = new MemoryStream()
    stream.Write(package, 0, package.Length)

    do
        use archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen = true)
        let entry = archive.GetEntry partName

        let original =
            use reader = new StreamReader(entry.Open())
            reader.ReadToEnd()

        entry.Delete()
        let declarationEnd = max 0 (original.IndexOf "?>" + 2)
        use out = archive.CreateEntry(partName, CompressionLevel.Optimal).Open()
        let write (text: string) = out.Write(Encoding.UTF8.GetBytes text)
        write (original.Substring(0, declarationEnd))
        let spaces = Array.create (1024 * 1024) (byte ' ')
        let mutable written = 0L

        while written < padding do
            let count = int (min (int64 spaces.Length) (padding - written))
            out.Write(spaces, 0, count)
            written <- written + int64 count

        write (original.Substring declarationEnd)

    stream.ToArray()

/// One bomb per format: the format's extension, its bomb, and the ordinary
/// document it was inflated from.
let private formats =
    lazy
        [
            "docx", docx (), "word/document.xml"
            "xlsx", xlsx (), "xl/worksheets/sheet1.xml"
            "pptx", pptx (), "ppt/slides/slide1.xml"
        ]
        |> List.map (fun (ext, ordinary, mainPart) ->
            let actualPart =
                use archive = new ZipArchive(new MemoryStream(ordinary), ZipArchiveMode.Read)

                archive.Entries
                |> Seq.map _.FullName
                |> Seq.find (fun name ->
                    name = mainPart
                    || (name.EndsWith ".xml"
                        && name.Contains(Path.GetDirectoryName(mainPart).Replace('\\', '/'))))

            ext, inflate actualPart bombPadding ordinary, ordinary)

let private scanBytes (limits: PackageLimits) (bytes: byte[]) =
    use stream = new MemoryStream(bytes, writable = false)
    scan limits stream

/// Bytes this thread allocates while `f` runs.
let private allocatedBy (f: unit -> 'T) : 'T * int64 =
    let before = GC.GetAllocatedBytesForCurrentThread()
    let result = f ()
    result, GC.GetAllocatedBytesForCurrentThread() - before

let private isRatio (result: Result<'T, PackageViolation>) =
    match result with
    | Error(PackageViolation.RatioExceeded _) -> true
    | _ -> false

let private extractParts (mode: SharedTypes.DocxExtractionMode) (fileName: string) (bytes: byte[]) =
    let ocr = ToolUp.RAG.NoOpDocUnderstanding.createOcrProvider ()
    let tables = ToolUp.RAG.NoOpDocUnderstanding.createTableExtractor ()

    ServerExtractors.extractParts (ServerExtractors.ExtractDeps.composed ocr tables mode) fileName bytes
    |> Async.RunSynchronously

// ─── Tests ────────────────────────────────────────────────────────

let tests =
    testList "PackageBounds" [
        testCase "an ordinary document of each format passes the default bounds" (fun () ->
            for ext, _, ordinary in formats.Value do
                Expect.equal (scanBytes PackageLimits.defaults ordinary) (Ok()) (sprintf "the ordinary %s" ext))

        testCase "each format's bomb is refused on its ratio, with bounded memory" (fun () ->
            for ext, bomb, _ in formats.Value do
                Expect.isLessThan bomb.LongLength (1024L * 1024L) (sprintf "the %s bomb is small on disk" ext)

                let verdict, allocated =
                    allocatedBy (fun () -> scanBytes PackageLimits.defaults bomb)

                Expect.isTrue (isRatio verdict) (sprintf "the %s bomb is refused on its ratio: %A" ext verdict)
                // The scan decompresses into one reused buffer and keeps nothing.
                Expect.isLessThan
                    allocated
                    (4L * 1024L * 1024L)
                    (sprintf "the %s scan allocated %d bytes" ext allocated))

        testCase "each bounded open refuses its format's bomb and opens the ordinary document" (fun () ->
            let check name (opened: Result<#IDisposable, PackageViolation>) shouldOpen =
                match opened with
                | Ok document ->
                    document.Dispose()
                    Expect.isTrue shouldOpen (sprintf "%s opened" name)
                | Error violation -> Expect.isFalse shouldOpen (sprintf "%s refused: %A" name violation)

            for ext, bomb, ordinary in formats.Value do
                for bytes, shouldOpen in [ bomb, false; ordinary, true ] do
                    use stream = new MemoryStream(bytes, writable = false)

                    match ext with
                    | "docx" -> check ext (openWordprocessing PackageLimits.defaults stream) shouldOpen
                    | "xlsx" -> check ext (openSpreadsheet PackageLimits.defaults stream) shouldOpen
                    | _ -> check ext (openPresentation PackageLimits.defaults stream) shouldOpen)

        testCase "the part limit names the part, and the total limit is reported as such" (fun () ->
            let bomb =
                formats.Value
                |> List.pick (fun (ext, b, _) -> if ext = "docx" then Some b else None)

            match
                scanBytes
                    {
                        PackageLimits.defaults with
                            MaxPartBytes = 1024L * 1024L
                    }
                    bomb
            with
            | Error(PackageViolation.PartTooLarge(part, 1048576L)) ->
                Expect.equal part "word/document.xml" "the inflated part is named"
            | other -> failtestf "expected PartTooLarge, got %A" other

            match
                scanBytes
                    {
                        PackageLimits.defaults with
                            MaxTotalBytes = 2L * 1024L * 1024L
                    }
                    bomb
            with
            | Error(PackageViolation.TotalTooLarge 2097152L) -> ()
            | other -> failtestf "expected TotalTooLarge, got %A" other)

        testCase "the entry limit counts the package's entries" (fun () ->
            match
                scanBytes
                    {
                        PackageLimits.defaults with
                            MaxEntries = 2
                    }
                    (docx ())
            with
            | Error(PackageViolation.TooManyEntries(entries, 2)) -> Expect.isGreaterThan entries 2 "the count"
            | other -> failtestf "expected TooManyEntries, got %A" other)

        testCase "a small package is never refused on its ratio, whatever its ratio" (fun () ->
            let small = inflate "word/document.xml" (2L * 1024L * 1024L) (docx ())
            Expect.equal (scanBytes PackageLimits.defaults small) (Ok()) "under the ratio floor")

        testCase "bytes that are not a zip are left to the SDK's own refusal, and the position is restored" (fun () ->
            use stream = new MemoryStream(Encoding.UTF8.GetBytes "not a package at all")
            stream.Position <- 4L
            Expect.equal (scan PackageLimits.defaults stream) (Ok()) "not refused by the scan"
            Expect.equal stream.Position 4L "position restored"

            use package = new MemoryStream(docx ())
            Expect.equal (scan PackageLimits.defaults package) (Ok()) "an ordinary package"
            Expect.equal package.Position 0L "position restored after a full scan")

        testCase "readBounded keeps a stream within its limit and refuses one past it" (fun () ->
            let bytes = Array.create 1000 1uy
            Expect.equal (readBounded (new MemoryStream(bytes)) 1000L) (Some bytes) "at the limit"
            Expect.equal (readBounded (new MemoryStream(bytes)) 999L) None "one past it")

        testCase
            "a knowledge-base extraction refuses each format's bomb as one typed part, and the document fails naming the bound"
            (fun () ->
                let modes = [
                    SharedTypes.DocxExtractionMode.Flat
                    SharedTypes.DocxExtractionMode.Structured
                ]

                for ext, bomb, _ in formats.Value do
                    for mode in modes do
                        let fileName = sprintf "bomb.%s" ext
                        let parts = extractParts mode fileName bomb

                        match parts with
                        | [ ServerExtractors.Refused(PackageViolation.RatioExceeded _) ] -> ()
                        | other -> failtestf "%s (%A): expected one Refused part, got %A" ext mode other

                        match ServerExtractors.emptyExtractionStatus fileName parts with
                        | SharedTypes.Failed reason ->
                            Expect.stringContains reason "decompression bomb" (sprintf "%s names the bound" ext)
                        | other -> failtestf "%s: expected Failed, got %A" ext other)

        testCase "an ordinary document of each format still extracts" (fun () ->
            for ext, _, ordinary in formats.Value do
                let parts =
                    extractParts SharedTypes.DocxExtractionMode.Flat (sprintf "ordinary.%s" ext) ordinary

                Expect.isFalse
                    (parts
                     |> List.exists (function
                         | ServerExtractors.Refused _ -> true
                         | _ -> false))
                    (sprintf "the ordinary %s is not refused" ext)

                Expect.isNonEmpty parts (sprintf "the ordinary %s yields parts" ext))

        testCase
            "a tabular read of the xlsx bomb yields one Error naming the bound, and an ordinary workbook reads"
            (fun () ->
                let bomb, ordinary =
                    formats.Value
                    |> List.pick (fun (ext, b, o) -> if ext = "xlsx" then Some(b, o) else None)

                match
                    ToolUp.Tabular.Xlsx.readRows (ToolUp.Tabular.SheetSelection.Index 0) (new MemoryStream(bomb))
                    |> List.ofSeq
                with
                | [ Error message ] -> Expect.stringContains message "decompression bomb" "the bound is named"
                | other -> failtestf "expected one Error, got %A" other

                let rows =
                    ToolUp.Tabular.Xlsx.readRows (ToolUp.Tabular.SheetSelection.Index 0) (new MemoryStream(ordinary))
                    |> List.ofSeq

                Expect.equal rows.Length 2 "both rows read"
                Expect.isTrue (rows |> List.forall Result.isOk) "every row is Ok")
    ]