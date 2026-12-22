// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.ScannedDocuments

open SkiaSharp
open UglyToad.PdfPig.Core
open UglyToad.PdfPig.Fonts.Standard14Fonts
open UglyToad.PdfPig.Writer

// Documents synthesised at run time rather than checked in: SkiaSharp makes the
// raster, PdfPig's writer wraps it in a PDF. A binary fixture in the tree would
// be opaque to review and would drift silently from what the extractor does.

/// A JPEG carrying `text` drawn large and black on white — the raster a
/// scanner would produce. Used both as a standalone image upload and as
/// the sole content of the scanned-PDF fixture.
let syntheticScanJpeg (text: string) : byte[] =
    let width, height = 1200, 400
    let info = SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)
    use bitmap = new SKBitmap(info)
    use canvas = new SKCanvas(bitmap)
    canvas.Clear SKColors.White

    use paint = new SKPaint()
    paint.Color <- SKColors.Black
    paint.IsAntialias <- true

    use font = new SKFont(SKTypeface.Default, 140.0f)
    canvas.DrawText(text, 60.0f, 260.0f, font, paint)
    canvas.Flush()

    use image = SKImage.FromBitmap bitmap
    use data = image.Encode(SKEncodedImageFormat.Jpeg, 92)
    data.ToArray()

/// A PDF whose single page carries one full-page image and no text
/// layer at all — structurally what a scanner emits.
let scannedPdf (text: string) : byte[] =
    use builder = new PdfDocumentBuilder()
    let page = builder.AddPage(612.0, 792.0)

    page.AddJpeg(syntheticScanJpeg text, PdfRectangle(50.0, 400.0, 550.0, 700.0))
    |> ignore

    builder.Build()

/// An ordinary text PDF — the control. The probe must NOT claim this one
/// needs OCR.
let textPdf (body: string) : byte[] =
    use builder = new PdfDocumentBuilder()
    let font = builder.AddStandard14Font Standard14Font.Helvetica
    let page = builder.AddPage(612.0, 792.0)
    page.AddText(body, 12.0, PdfPoint(50.0, 700.0), font) |> ignore
    builder.Build()

/// A PDF with neither text nor images. The probe must NOT claim this one
/// needs OCR either — it is a genuinely empty document, and reporting
/// every empty file as "OCR unavailable" would turn a precise signal
/// into noise.
let blankPdf () : byte[] =
    use builder = new PdfDocumentBuilder()
    builder.AddPage(612.0, 792.0) |> ignore
    builder.Build()