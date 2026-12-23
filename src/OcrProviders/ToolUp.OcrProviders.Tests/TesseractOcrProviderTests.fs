// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.OcrProviders.Tests.TesseractOcrProviderTests

open System
open System.IO
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra.IOcrProvider
open ToolUp.RAG.OcrProviders.Tesseract.TesseractOcrProvider
open ToolUp.Platform.Tests.Support.ScannedDocuments
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// The Tesseract companion's own guards, and a native arm over the real engine
// and a synthesised scan, Pending without `TOOLUP_TESSDATA`.

[<Literal>]
let private TessDataEnvVar = "TOOLUP_TESSDATA"

let private tessDataPath =
    match Environment.GetEnvironmentVariable TessDataEnvVar with
    | null
    | "" -> None
    | path -> Some path

/// Assert `f` raises and that the message NAMES the problem. For a
/// fail-loud companion the message text IS the behaviour under test —
/// an error at the right moment that says nothing useful is only
/// marginally better than one at the wrong moment.
let private expectRaisesNaming (fragment: string) (message: string) (f: unit -> unit) =
    let caught =
        try
            f ()
            None
        with ex ->
            Some ex

    match caught with
    | None -> failtestf "%s — expected an exception naming '%s'; none was raised" message fragment
    | Some ex -> Expect.stringContains ex.Message fragment message

let private tesseractOptions =
    testList "Tesseract options" [
        test "the default options validate" {
            match TesseractOcrOptions.validate (TesseractOcrOptions.forTessData "/tessdata") with
            | Ok() -> ()
            | Error problem -> failtestf "the shipped defaults must validate; got: %s" problem
        }

        test "every invalid lever is reported, not just the first" {
            let broken = {
                TesseractOcrOptions.forTessData "" with
                    Language = ""
                    MaxPages = 0
                    DocumentTimeout = TimeSpan.Zero
                    MaxConcurrency = 0
                    MaxDocumentBytes = 0L
            }

            match TesseractOcrOptions.validate broken with
            | Ok() -> failtest "wholly invalid options must not validate"
            | Error problem ->
                for lever in
                    [
                        "TessDataPath"
                        "Language"
                        "MaxPages"
                        "DocumentTimeout"
                        "MaxConcurrency"
                        "MaxDocumentBytes"
                    ] do
                    Expect.stringContains
                        problem
                        lever
                        (sprintf "an operator fixing a config wants every problem at once; '%s' was not reported" lever)
        }

        test "a '+'-joined language spec splits into its languages" {
            let options = {
                TesseractOcrOptions.forTessData "/tessdata" with
                    Language = "eng+deu + fra"
            }

            Expect.equal
                (TesseractOcrOptions.languages options)
                [ "eng"; "deu"; "fra" ]
                "each named language needs its own .traineddata, so each must be enumerable"
        }
    ]

let private tesseractFailLoud =
    testList "Tesseract fail-loud create" [
        test "a missing tessdata directory fails at create, naming the path and the remedy" {
            let absent =
                Path.Combine(Path.GetTempPath(), "toolup-tessdata-" + Guid.NewGuid().ToString("N"))

            expectRaisesNaming absent "create must name the directory it could not find" (fun () ->
                create (TesseractOcrOptions.forTessData absent) |> ignore)

            expectRaisesNaming "traineddata" "create must name what the directory is supposed to contain" (fun () ->
                create (TesseractOcrOptions.forTessData absent) |> ignore)
        }

        test "a tessdata directory missing the language file fails at create, naming the file" {
            use empty = TempDir.create "tessdata"

            expectRaisesNaming "deu.traineddata" "create must name the specific language file that is absent" (fun () ->
                create {
                    TesseractOcrOptions.forTessData empty.Path with
                        Language = "deu"
                }
                |> ignore)
        }

        test "invalid options fail at create, before any filesystem or native probe" {
            expectRaisesNaming
                "MaxConcurrency"
                "option validation must run first — it is the cheapest check and the one most likely to be wrong"
                (fun () ->
                    create {
                        TesseractOcrOptions.forTessData "/tessdata" with
                            MaxConcurrency = 0
                    }
                    |> ignore)
        }
    ]

let private tesseractMime =
    testList "Tesseract MIME classification" [
        test "image types are recognised" {
            for mimeType in [ "image/png"; "image/jpeg"; "IMAGE/TIFF"; "image/png; charset=binary" ] do
                Expect.isTrue (Mime.isImage mimeType) (sprintf "'%s' must classify as an image" mimeType)
        }

        test "pdf is recognised and is not an image" {
            Expect.isTrue (Mime.isPdf "application/pdf") "application/pdf must classify as a PDF"
            Expect.isFalse (Mime.isImage "application/pdf") "a PDF is not a single image"
        }

        test "an unsupported type is neither" {
            Expect.isFalse (Mime.isSupported "application/zip") "OCR has nothing to offer a zip archive"
        }
    ]

let private nativeArm =
    match tessDataPath with
    | None ->
        testList "native Tesseract" [
            ptest "requires TOOLUP_TESSDATA (a directory holding eng.traineddata)" { () }
        ]
    | Some path ->
        testList "native Tesseract" [
            test "create succeeds against real tessdata and reports its language" {
                use provider = create (TesseractOcrOptions.forTessData path) :?> IDisposable

                let named = provider :?> IOcrProvider
                Expect.equal named.Name "tesseract-eng" "the provider must identify itself by engine and language"
            }

            test "IsScanned discriminates a scan from a text PDF" {
                let provider = create (TesseractOcrOptions.forTessData path)

                Expect.isTrue
                    (provider.IsScanned (scannedPdf "INVOICE") "application/pdf"
                     |> Async.RunSynchronously)
                    "an image-only PDF must read as scanned"

                Expect.isFalse
                    (provider.IsScanned (textPdf "Quarterly revenue rose by eleven percent.") "application/pdf"
                     |> Async.RunSynchronously)
                    "a PDF with a real text layer must not read as scanned"

                Expect.isTrue
                    (provider.IsScanned (syntheticScanJpeg "TOTAL") "image/jpeg"
                     |> Async.RunSynchronously)
                    "an image upload has no text layer by construction"
            }

            test "a scanned PDF yields real text end to end" {
                let provider = create (TesseractOcrOptions.forTessData path)

                let pages =
                    provider.ExtractText (scannedPdf "INVOICE") "application/pdf"
                    |> Async.RunSynchronously

                Expect.isNonEmpty pages "OCR must recover at least one page from the synthesised scan"

                let text = pages |> List.map _.Text |> String.concat " "

                Expect.stringContains
                    (text.ToUpperInvariant())
                    "INVOICE"
                    "the word rendered into the scan must come back out of OCR"
            }

            test "an oversized document is refused rather than partially processed" {
                let provider =
                    create {
                        TesseractOcrOptions.forTessData path with
                            MaxDocumentBytes = 16L
                    }

                expectRaisesNaming
                    "MaxDocumentBytes"
                    "the size guard must refuse loudly, naming the lever the operator would raise"
                    (fun () ->
                        provider.ExtractText (scannedPdf "INVOICE") "application/pdf"
                        |> Async.RunSynchronously
                        |> ignore)
            }
        ]

let tests =
    testList "Phase 500 — OCR provider companion + OCR-unavailable signal" [
        tesseractOptions
        tesseractFailLoud
        tesseractMime
        nativeArm
    ]