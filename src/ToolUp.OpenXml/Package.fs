// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Package / parts plumbing over `DocumentFormat.OpenXml.Packaging` —
/// the shared layer every OOXML consumer otherwise re-derives:
/// open / create a Wordprocessing package, reach (or create) the
/// main, styles, numbering and comments parts with the relationship
/// wiring handled. `Import` and `Emit` sit on these helpers; they
/// are public because consumers doing lower-level OOXML work need
/// exactly the same plumbing.
///
/// These helpers hand back live OpenXml SDK part objects — they are
/// the plumbing tier, not the model tier. The structural model
/// (`DocModel`) never carries any of them (GP 12 rule 1).
module ToolUp.OpenXml.Package

open System
open System.IO
open System.IO.Compression
open System.IO.Packaging
open System.Text
open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging

// ─── Relationship ids ────────────────────────────────────────────
//
// Every relationship the writer adds carries one of these ids. Left to
// itself the packaging library mints a random id, which lands in the
// `.rels` entry, so two writes of one document would differ in bytes
// and agree in everything else. The `rTu` prefix keeps them clear of
// the library's own ids (`R<hex>`) and of Word's (`rId<n>`), which raw
// content carried through from an import may still name.

[<Literal>]
let private MainPartId = "rTuMain"

[<Literal>]
let private StylesPartId = "rTuStyles"

[<Literal>]
let private NumberingPartId = "rTuNumbering"

[<Literal>]
let private CommentsPartId = "rTuComments"

/// The id for the next custom part: `rTuPart<n>`, `n` being the lowest
/// number no package-root relationship holds.
let private nextCustomPartId (package: System.IO.Packaging.Package) : string =
    Seq.initInfinite (fun index -> sprintf "rTuPart%d" (index + 1))
    |> Seq.find (package.RelationshipExists >> not)

// ─── Package bytes ───────────────────────────────────────────────

/// The time every zip entry carries: the earliest one the zip format
/// can hold, which is also the time Word writes.
let private entryTime = DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero)

/// Rewrite a finished package so that its bytes follow from the names
/// and the content of its entries alone: entries in ordinal name order,
/// each under one fixed time and one compression level. No entry's
/// content changes, and neither the order nor the time of an entry
/// means anything to a reader. The compressor and the zip header are
/// the runtime's, so the same bytes are promised within one .NET
/// version and operating system, not across them.
///
/// `Emit` and `attachCustomParts` already apply this. Call it after
/// editing a written package (`openEdit`, then a picture or a part of
/// your own), because saving an edit writes the current time again.
/// Dispose the document first, then pass its bytes.
///
/// It does not rename anything. A relationship added without an id gets
/// a random one from the packaging library, so give each part you add
/// an id of your own.
let normalise (packageBytes: byte[]) : byte[] =
    use source = new MemoryStream(packageBytes)
    use output = new MemoryStream()

    (use original = new ZipArchive(source, ZipArchiveMode.Read)
     use rewritten = new ZipArchive(output, ZipArchiveMode.Create, true)

     let entries =
         original.Entries
         |> List.ofSeq
         |> List.sortWith (fun left right -> String.CompareOrdinal(left.FullName, right.FullName))

     for entry in entries do
         let copy = rewritten.CreateEntry(entry.FullName, CompressionLevel.Optimal)
         copy.LastWriteTime <- entryTime
         use content = entry.Open()
         use target = copy.Open()
         content.CopyTo target)

    output.ToArray()

/// `normalise` over a package held on a stream, in place.
let internal normaliseStream (stream: Stream) : unit =
    use buffer = new MemoryStream()
    stream.Position <- 0L
    stream.CopyTo buffer
    let normalised = normalise (buffer.ToArray())
    stream.Position <- 0L
    stream.SetLength 0L
    stream.Write(normalised, 0, normalised.Length)

// ─── Opening and creating ────────────────────────────────────────

/// Open an existing `.docx` read-only. The caller owns disposal of
/// the returned document (and the stream outlives it).
let openRead (stream: Stream) : WordprocessingDocument =
    WordprocessingDocument.Open(stream, false)

/// Open an existing `.docx` for in-place editing.
let openEdit (stream: Stream) : WordprocessingDocument =
    WordprocessingDocument.Open(stream, true)

/// Create a new `.docx` package on the stream with an initialised
/// main part (`w:document/w:body`). The caller owns disposal.
let create (stream: Stream) : WordprocessingDocument =
    let doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document)

    let main = doc.AddMainDocumentPart()
    doc.ChangeIdOfPart(main, MainPartId) |> ignore
    // Explicit append: the `Document(child)` ctor overload set
    // resolves a single composite argument to IEnumerable and copies
    // the child's children instead of attaching the child.
    let document = Wordprocessing.Document()
    document.AppendChild(Wordprocessing.Body()) |> ignore
    main.Document <- document
    doc

/// The main document part. Present on every well-formed `.docx`;
/// raises a descriptive error rather than a null-reference for a
/// package that lacks one.
let mainPart (doc: WordprocessingDocument) : MainDocumentPart =
    match doc.MainDocumentPart with
    | null -> failwith "Package has no main document part — not a WordprocessingML document."
    | part -> part

/// The styles part, when the document has one.
let stylesPart (doc: WordprocessingDocument) : StyleDefinitionsPart option =
    match (mainPart doc).StyleDefinitionsPart with
    | null -> None
    | part -> Some part

/// The styles part, creating (and wiring the relationship for) an
/// empty one when absent.
let ensureStylesPart (doc: WordprocessingDocument) : StyleDefinitionsPart =
    match stylesPart doc with
    | Some part -> part
    | None ->
        let part = (mainPart doc).AddNewPart<StyleDefinitionsPart> StylesPartId
        part.Styles <- Wordprocessing.Styles()
        part

/// The numbering part, when the document has one.
let numberingPart (doc: WordprocessingDocument) : NumberingDefinitionsPart option =
    match (mainPart doc).NumberingDefinitionsPart with
    | null -> None
    | part -> Some part

/// The numbering part, creating an empty one when absent.
let ensureNumberingPart (doc: WordprocessingDocument) : NumberingDefinitionsPart =
    match numberingPart doc with
    | Some part -> part
    | None ->
        let part = (mainPart doc).AddNewPart<NumberingDefinitionsPart> NumberingPartId
        part.Numbering <- Wordprocessing.Numbering()
        part

/// The comments part, when the document has one.
let commentsPart (doc: WordprocessingDocument) : WordprocessingCommentsPart option =
    match (mainPart doc).WordprocessingCommentsPart with
    | null -> None
    | part -> Some part

/// The comments part, creating an empty one when absent.
let ensureCommentsPart (doc: WordprocessingDocument) : WordprocessingCommentsPart =
    match commentsPart doc with
    | Some part -> part
    | None ->
        let part = (mainPart doc).AddNewPart<WordprocessingCommentsPart> CommentsPartId
        part.Comments <- Wordprocessing.Comments()
        part

// ─── Out-of-band custom parts (OPC level) ────────────────────────
//
// Custom parts are arbitrary extra package parts the document
// vocabulary does not model — a structured sidecar payload the caller
// attaches and reads back. They sit at the OPC layer (a part + a
// content-type override + a package-root relationship), not inside
// w:document, so they are manipulated directly over
// `System.IO.Packaging` rather than through the WordprocessingML SDK
// object tree. Emission attaches them after the SDK has finalised the
// document parts; import surfaces them as `ExtendedPart`s the SDK
// preserves for any root relationship it does not itself recognise.

let private attachParts (stream: Stream) (parts: CustomPart list) : unit =
    stream.Position <- 0L

    use package =
        System.IO.Packaging.Package.Open(stream, FileMode.Open, FileAccess.ReadWrite)

    for part in parts do
        let partUri = PackUriHelper.CreatePartUri(Uri(part.PartUri, UriKind.Relative))

        // Replace-by-URI: drop any root relationship already
        // targeting this URI and the part itself, so a re-emit
        // dedupes instead of stacking duplicates.
        package.GetRelationships()
        |> Seq.filter (fun rel ->
            rel.TargetMode = TargetMode.Internal
            && PackUriHelper.ResolvePartUri(rel.SourceUri, rel.TargetUri) = partUri)
        |> Seq.toArray
        |> Array.iter (fun rel -> package.DeleteRelationship rel.Id)

        if package.PartExists partUri then
            package.DeletePart partUri

        let opcPart = package.CreatePart(partUri, part.ContentType)
        let bytes = Encoding.UTF8.GetBytes part.Content
        use partStream = opcPart.GetStream(FileMode.Create, FileAccess.Write)
        partStream.Write(bytes, 0, bytes.Length)

        package.CreateRelationship(partUri, TargetMode.Internal, part.RelationshipType, nextCustomPartId package)
        |> ignore

/// Attach each custom part to an already-written `.docx` package on
/// the stream: one part at its verbatim `PartUri`, a content-type
/// override in `[Content_Types].xml`, and a package-root relationship
/// (`TargetMode=Internal`) of the given `RelationshipType`. Existing
/// document parts and relationships are untouched (purely additive).
/// Re-emitting a part whose URI already exists replaces the part and
/// dedupes its root relationship rather than duplicating either, so a
/// `CustomPart list` carrying the same URI twice keeps the last.
///
/// The stream must be readable, seekable and writable; it is left open
/// and holds the normalised package (see `normalise`) on return. An
/// empty list leaves the stream untouched.
let attachCustomParts (stream: Stream) (parts: CustomPart list) : unit =
    match parts with
    | [] -> ()
    | _ ->
        attachParts stream parts
        normaliseStream stream

/// Read every out-of-band custom part the package carries — the parts
/// reached by a package-root relationship the WordprocessingML SDK
/// does not itself recognise, which it preserves as `ExtendedPart`s.
/// The standard document, styles, numbering, comments and
/// core/extended-properties parts are SDK-typed parts and are excluded.
let readCustomParts (doc: WordprocessingDocument) : CustomPart list =
    doc.Parts
    |> Seq.choose (fun pair ->
        match pair.OpenXmlPart with
        | :? ExtendedPart as ext ->
            use partStream = ext.GetStream(FileMode.Open, FileAccess.Read)
            use reader = new StreamReader(partStream, Encoding.UTF8)

            Some {
                PartUri = ext.Uri.ToString()
                ContentType = ext.ContentType
                RelationshipType = ext.RelationshipType
                Content = reader.ReadToEnd()
            }
        | _ -> None)
    |> List.ofSeq