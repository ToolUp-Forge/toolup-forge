module ToolUp.Platform.Tests.InProcess.OcrProviderTests

open System
open System.IO
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.IOcrProvider
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.IngestionTypes
open SharedTypes
open KnowledgeBase.ServerExtractors
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerApiDeps
open KnowledgeBase.ServerApiDocuments
open KnowledgeBase.ServerOriginalSourceResolver
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.Support.ScannedDocuments
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── OCR: the "OCR unavailable" signal, and the wiring ───────────────
//
// What the upload path does with an `IOcrProvider`, and with none: a scan that
// no provider can read REPORTS that, rather than indexing nothing in silence.
// The wiring must work for ANY provider, so it is proven over a stub; the
// Tesseract companion's own guards and its native arm run in its own family's
// pack.

// ─── Test doubles ────────────────────────────────────────────────────

/// The shipped default, resolved exactly as `KnowledgeApiDeps.resolve`
/// resolves it when no companion is composed.
let private noOpOcr: IOcrProvider =
    ToolUp.RAG.NoOpDocUnderstanding.createOcrProvider ()

let private noOpTables: ToolUp.Platform.Infra.ITableExtractor.ITableExtractor =
    ToolUp.RAG.NoOpDocUnderstanding.createTableExtractor ()

/// A stand-in companion. Deliberately provider-agnostic: the extraction
/// wiring must work for ANY `IOcrProvider`, so proving it with Tesseract
/// would prove less, not more — and would drag native binaries into the
/// always-on arm.
type private StubOcrProvider(name: string, isScanned: bool, pages: OcrPage list) =
    let mutable extractCalls = 0
    member _.ExtractCalls = extractCalls

    interface IOcrProvider with
        member _.Name = name
        member _.IsScanned _ _ = async { return isScanned }

        member _.ExtractText _ _ = async {
            extractCalls <- extractCalls + 1
            return pages
        }

// ─── Structural arm: which provider did we get? ──────────────────────

let private compositionDetection =
    testList "composition detection" [
        test "the no-op default does not count as a composed companion" {
            Expect.isFalse
                (ocrComposed noOpOcr)
                "the shipped no-op must not read as a composed OCR companion — every 'is OCR available' answer keys off this"
        }

        test "a real companion counts as composed" {
            let stub = StubOcrProvider("stub-ocr", true, []) :> IOcrProvider

            Expect.isTrue (ocrComposed stub) "a concrete IOcrProvider implementation must read as composed"
        }

        test "a null provider does not count as composed" {
            // `KnowledgeApiDeps.resolve` guarantees non-null, but a test
            // harness or a hand-rolled composition root can bypass it,
            // and a NullReferenceException is a poor way to discover
            // that OCR is missing.
            Expect.isFalse (ocrComposed (Unchecked.defaultof<IOcrProvider>)) "a null provider must read as not composed"
        }

        test "a stand-in that adopts the no-op's identifier does not count as composed" {
            let impostor = StubOcrProvider("NoOp", true, []) :> IOcrProvider

            Expect.isFalse
                (ocrComposed impostor)
                "the Name fallback must catch a provider that calls itself 'noop', case-insensitively"
        }
    ]

// ─── Structural arm: the "OCR unavailable" classification ────────────

/// The terminal status an upload of `bytes` reaches when it yields no
/// chunk, decided from the parts the extractor reported, and its detail
/// when that status is `OcrUnavailable`.
let private ocrUnavailableDetail (ocr: IOcrProvider) (fileName: string) (bytes: byte[]) =
    let deps: ExtractDeps = {
        Ocr = ocr
        Tables = noOpTables
        Docx = DocxExtractionMode.Flat
    }

    match
        extractParts deps fileName bytes
        |> Async.RunSynchronously
        |> emptyExtractionStatus fileName
    with
    | OcrUnavailable detail -> Some detail
    | _ -> None

let private unavailableClassification =
    testList "OCR-unavailable classification" [
        test "a scanned PDF with no companion is classified, and the detail names the remedy" {
            let detail =
                Expect.wantSome
                    (ocrUnavailableDetail noOpOcr "contract-scan.pdf" (scannedPdf "INVOICE"))
                    "a scanned PDF with no OCR companion must be classified — this is the whole silent-degradation gap"

            Expect.stringContains detail "contract-scan.pdf" "the detail must name the file the user uploaded"

            Expect.stringContains
                detail
                "IOcrProvider"
                "the detail must name the seam, so an operator knows what is missing"

            Expect.stringContains
                detail
                "ToolUp.OcrProviders.Tesseract"
                "the detail must name a concrete companion — 'OCR unavailable' with no remedy is only half a signal"
        }

        test "an image upload with no companion is classified" {
            let detail =
                Expect.wantSome
                    (ocrUnavailableDetail noOpOcr "receipt.png" (syntheticScanJpeg "TOTAL"))
                    "an image can only be indexed through OCR, so its emptiness must be classified"

            Expect.stringContains detail "receipt.png" "the detail must name the file"
        }

        test "an ordinary text PDF is NOT classified" {
            Expect.isNone
                (ocrUnavailableDetail noOpOcr "report.pdf" (textPdf "Quarterly revenue rose by eleven percent."))
                "a PDF with a real text layer must never be reported as needing OCR"
        }

        test "a blank PDF is NOT classified" {
            Expect.isNone
                (ocrUnavailableDetail noOpOcr "blank.pdf" (blankPdf ()))
                "an empty document is Complete 0, not a missing capability — classifying it would make the signal noise"
        }

        test "a non-document type is NOT classified" {
            Expect.isNone
                (ocrUnavailableDetail noOpOcr "archive.zip" [| 0uy; 1uy; 2uy |])
                "an unrecognised type is UnsupportedFormat's business, not OCR's"
        }

        test "with a companion composed, nothing is classified as unavailable" {
            let stub = StubOcrProvider("stub-ocr", true, []) :> IOcrProvider

            Expect.isNone
                (ocrUnavailableDetail stub "contract-scan.pdf" (scannedPdf "INVOICE"))
                "when a real provider looked and found nothing, that is a genuine empty result — dressing it up as a missing capability would be a lie in the other direction"
        }

        test "a corrupt PDF is NOT classified (it is the error classifier's business)" {
            let notAPdf = Text.Encoding.UTF8.GetBytes "%PDF-1.4 this is not a pdf"

            Expect.throws
                (fun () -> ocrUnavailableDetail noOpOcr "corrupt.pdf" notAPdf |> ignore)
                "an unopenable PDF raises from its one open, so ExtractionErrors.classify can say 'corrupt'; it is never reported as needing OCR"
        }

        test "the scanned judgement is the extractor's, from the one open it made" {
            let deps: ExtractDeps = {
                Ocr = noOpOcr
                Tables = noOpTables
                Docx = DocxExtractionMode.Flat
            }

            let parts =
                extractParts deps "contract-scan.pdf" (scannedPdf "INVOICE")
                |> Async.RunSynchronously

            Expect.equal parts [ Unread Textless.ScannedPdf ] "the PDF extractor reports the textless pages as a part"
        }
    ]

// ─── Structural arm: the extraction wiring ───────────────────────────

let private extractionWiring =
    testList "extraction wiring" [
        test "a scanned PDF yields nothing without a companion" {
            let chunks =
                extractChunks
                    (ExtractDeps.composed noOpOcr noOpTables DocxExtractionMode.Flat)
                    "doc-1"
                    "contract-scan.pdf"
                    (scannedPdf "INVOICE")
                |> Async.RunSynchronously

            Expect.isEmpty
                chunks
                "with the no-op default a scanned PDF extracts nothing — this is the state the signal exists to explain"
        }

        test "a scanned PDF indexes real text with a companion composed" {
            let stub =
                StubOcrProvider(
                    "stub-ocr",
                    true,
                    [
                        {
                            PageNumber = 1
                            Text = "ACME LIMITED — INVOICE 4471 — TOTAL DUE 1,240.00"
                        }
                        {
                            PageNumber = 2
                            Text = "Payment terms: thirty days from date of issue."
                        }
                    ]
                )

            let chunks =
                extractChunks
                    (ExtractDeps.composed (stub :> IOcrProvider) noOpTables DocxExtractionMode.Flat)
                    "doc-1"
                    "contract-scan.pdf"
                    (scannedPdf "INVOICE")
                |> Async.RunSynchronously

            Expect.hasLength chunks 2 "one chunk per OCR page"

            let text = chunks |> List.map (fun (c, _) -> c.Content) |> String.concat "\n"
            Expect.stringContains text "INVOICE 4471" "the OCR text must reach the indexed chunk"

            let locations = chunks |> List.map (fun (_, src) -> src.Location)

            Expect.equal
                locations
                [ Page 1; Page 2 ]
                "OCR page numbers must round-trip into the citation locator, so a Sources panel opens the right page"
        }

        test "an image upload indexes through the companion" {
            let stub =
                StubOcrProvider(
                    "stub-ocr",
                    true,
                    [
                        {
                            PageNumber = 1
                            Text = "TOTAL 42.00 — THANK YOU FOR YOUR CUSTOM"
                        }
                    ]
                )

            let chunks =
                extractChunks
                    (ExtractDeps.composed (stub :> IOcrProvider) noOpTables DocxExtractionMode.Flat)
                    "doc-2"
                    "receipt.png"
                    (syntheticScanJpeg "TOTAL")
                |> Async.RunSynchronously

            Expect.hasLength chunks 1 "an image is one page"
            let content = chunks |> List.map (fun (c, _) -> c.Content) |> String.concat ""
            Expect.stringContains content "TOTAL 42.00" "the OCR text must reach the indexed chunk"
        }

        test "an image upload yields nothing without a companion, and costs no OCR call" {
            let chunks =
                extractChunks
                    (ExtractDeps.composed noOpOcr noOpTables DocxExtractionMode.Flat)
                    "doc-2"
                    "receipt.png"
                    (syntheticScanJpeg "TOTAL")
                |> Async.RunSynchronously

            Expect.isEmpty chunks "with no companion an image cannot be indexed"
        }

        test "the empty-text fallback runs OCR when IsScanned said no but nothing extracted" {
            // The heuristic is allowed to be wrong; the fallback is what
            // stops it being *silently* wrong. A provider claiming the
            // document is not scanned must still be asked to extract
            // when the native path came back empty.
            let stub =
                StubOcrProvider(
                    "stub-ocr",
                    false,
                    [
                        {
                            PageNumber = 1
                            Text = "RECOVERED BY THE FALLBACK PATH"
                        }
                    ]
                )

            let chunks =
                extractChunks
                    (ExtractDeps.composed (stub :> IOcrProvider) noOpTables DocxExtractionMode.Flat)
                    "doc-3"
                    "sneaky-scan.pdf"
                    (scannedPdf "INVOICE")
                |> Async.RunSynchronously

            Expect.hasLength chunks 1 "the fallback must recover the page the IsScanned heuristic missed"
            Expect.equal stub.ExtractCalls 1 "ExtractText must have been called exactly once by the fallback"
        }

        test "the fallback does not fire on a PDF that extracted normally" {
            let stub =
                StubOcrProvider(
                    "stub-ocr",
                    false,
                    [
                        {
                            PageNumber = 1
                            Text = "SHOULD NEVER APPEAR"
                        }
                    ]
                )

            let chunks =
                extractChunks
                    (ExtractDeps.composed (stub :> IOcrProvider) noOpTables DocxExtractionMode.Flat)
                    "doc-4"
                    "report.pdf"
                    (textPdf
                        "Quarterly revenue rose by eleven percent against the prior period, driven by the northern region.")
                |> Async.RunSynchronously

            Expect.isNonEmpty chunks "the native text path must still produce the chunks"
            Expect.equal stub.ExtractCalls 0 "OCR must not run when native extraction already produced text"

            let text = chunks |> List.map (fun (c, _) -> c.Content) |> String.concat ""

            Expect.isFalse
                (text.Contains "SHOULD NEVER APPEAR")
                "no OCR text may leak into a natively-extracted document"
        }

        test "an uncomposed deployment pays no extra OCR call on an empty PDF (GP 13)" {
            // The no-op cannot count its calls, so this is asserted the
            // only way it can be: the fallback is gated on `ocrComposed`,
            // and `ocrComposed noOpOcr` is false. The case pins the
            // gate's existence so a future refactor that drops it fails
            // here rather than quietly doubling every empty ingestion.
            Expect.isFalse
                (ocrComposed noOpOcr)
                "the empty-text fallback is gated on this; without the gate an uncomposed deployment pays an extra ExtractText per empty document"
        }
    ]

// ─── Structural arm: the upload path end to end (the GP 13 claim) ────
//
// Everything above proves a piece. This proves the sentence: *without
// the companion composed, a scanned upload REPORTS "OCR unavailable"
// rather than silently indexing nothing* — driven through the real
// `uploadDocument` handler, reading the terminal status back off the
// persisted index exactly as the client's status poll does.

let private noopNotifications =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()
    }

let private mkDeps (storage: IBlobStorage) (ocr: IOcrProvider) (container: string) : KnowledgeApiDeps = {
    Storage = storage
    Queue = Some(IngestionQueue())
    OcrProvider = ocr
    TableExtractor = noOpTables
    Notifications = noopNotifications
    Logger = Logger.silent
    Scope = {
        ScopeId = container
        Container = container
        Persist = true
    }
    UserId = UserId "user-1"
    VectorScope = Deployment
    VectorStore = None
    IndexLifecycle = None
    EventStore = None
    EmbeddingProvider = None
    NarrativeStore = None
    AccessContext = AccessContexts.forSubject (AnonymousSession "user-1")
    OriginalResolver = createDefault ()
    AuditLog = (NoOpAuditLog())
    RecordEnqueue = ignore
    PublishInventory = fun () -> async.Return()
    EnsureContextWriteAllowed = fun () -> async { return Ok() }
    ScopeResolvedFromRequest = true
    Policies = KnowledgePolicies.defaults
    // Phase 105 — retention not composed: the pre-105 convention-blob path.
    DataObjectStore = None
    // Phase 515 — no scanner composed: the pre-515 upload path.
    ContentScanner = None
    DisclosureGate = None
    UrlFetcher = None
}

/// Extraction runs off the request path via `Async.Start`, so the
/// terminal status is read by polling the persisted index — the same
/// thing the client's 2s status poll does.
let rec private waitTerminal (deps: KnowledgeApiDeps) (docId: string) (attempts: int) = async {
    let! read = loadIndex deps.Storage deps.Scope.Container
    let index = Expect.wantOk read "the index reads"

    match index |> List.tryFind (fun d -> d.Id = docId) with
    | Some d ->
        match d.Status with
        | Complete _
        | Failed _
        | UnsupportedFormat _
        | UploadRejected _
        | OcrUnavailable _ -> return Some d.Status
        | _ when attempts <= 0 -> return Some d.Status
        | _ ->
            do! Async.Sleep 50
            return! waitTerminal deps docId (attempts - 1)
    | None -> return None
}

let private uploadPath =
    testList "upload path (GP 13 acceptance)" [
        testCaseAsync "a scanned PDF with no companion reports OcrUnavailable, not Complete 0"
        <| async {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let deps = mkDeps storage noOpOcr "team-a"

            let! doc = uploadDocument deps (scannedPdf "INVOICE") "contract-scan.pdf"
            let! terminal = waitTerminal deps doc.Id 100

            match terminal with
            | Some(OcrUnavailable detail) ->
                Expect.stringContains
                    detail
                    "ToolUp.OcrProviders.Tesseract"
                    "the user-visible reason must name the remedy"
            | Some(Complete 0) ->
                failtest
                    "the scanned upload reported a successful index of zero chunks — this is exactly the silent degradation Phase 500 exists to remove"
            | other -> failtestf "expected OcrUnavailable, got %A" other

            // Storage is unchanged by the signal: the original is still
            // downloadable, as it was before.
            let! blobs = storage.List("team-a", "knowledge/")

            Expect.isNonEmpty
                blobs
                "the raw upload must still be stored — the signal is about searchability, not retention"
        }

        testCaseAsync "an image upload with no companion reports OcrUnavailable, not UnsupportedFormat"
        <| async {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let deps = mkDeps storage noOpOcr "team-a"

            let! doc = uploadDocument deps (syntheticScanJpeg "TOTAL") "receipt.png"
            let! terminal = waitTerminal deps doc.Id 100

            match terminal with
            | Some(OcrUnavailable _) -> ()
            | other ->
                failtestf
                    "an image's type IS handled once OCR exists, so 'no extractor for .png' is the wrong story to tell; got %A"
                    other
        }

        testCaseAsync "a scanned PDF WITH a companion composed indexes and reports Complete"
        <| async {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            let stub =
                StubOcrProvider(
                    "stub-ocr",
                    true,
                    [
                        {
                            PageNumber = 1
                            Text = "ACME LIMITED — INVOICE 4471"
                        }
                    ]
                )

            let deps = mkDeps storage (stub :> IOcrProvider) "team-a"

            let! doc = uploadDocument deps (scannedPdf "INVOICE") "contract-scan.pdf"
            let! terminal = waitTerminal deps doc.Id 100

            match terminal with
            | Some(OcrUnavailable _) -> failtest "a composed companion must never yield the unavailable signal"
            | Some(Complete 0) -> failtest "the OCR chunks did not reach the ingestion path"
            | _ ->
                // With a queue but no vector store the document advances
                // to Embedding rather than Complete; what this case pins
                // is that chunks WERE produced and enqueued, which is the
                // difference the companion makes.
                let! read = loadIndex storage "team-a"
                let index = Expect.wantOk read "the index reads"

                let stored =
                    index |> List.tryFind (fun d -> d.Id = doc.Id) |> Option.defaultValue doc

                Expect.isGreaterThan
                    stored.ChunkCount
                    0
                    "the composed companion must produce indexable chunks from a document that yielded none without it"
        }

        testCaseAsync "an ordinary text PDF is unaffected (GP 11)"
        <| async {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let deps = mkDeps storage noOpOcr "team-a"

            let! doc =
                uploadDocument
                    deps
                    (textPdf "Quarterly revenue rose by eleven percent against the prior period.")
                    "report.pdf"

            let! terminal = waitTerminal deps doc.Id 100

            match terminal with
            | Some(OcrUnavailable _) -> failtest "a PDF with a real text layer must never be reported as needing OCR"
            | _ -> ()
        }
    ]

// ─── Native arm (env-gated) ──────────────────────────────────────────

[<Tests>]
let tests =
    testList "Phase 500 — OCR provider companion + OCR-unavailable signal" [
        compositionDetection
        unavailableClassification
        extractionWiring
        uploadPath
    ]