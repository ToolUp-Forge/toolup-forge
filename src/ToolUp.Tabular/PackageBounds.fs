// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Resource bounds on an Office package BEFORE the OpenXml SDK opens it.
///
/// A `.docx`, `.xlsx` or `.pptx` is a zip, and a zip says what it holds
/// about itself: a few kilobytes can declare, or simply stream, gigabytes
/// of XML. The SDK materialises whole parts, so an unbounded open of a
/// hostile upload is an out-of-memory in the process that opened it.
///
/// `scan` reads every entry once, through a bounded read that counts the
/// bytes the entry ACTUALLY decompresses to (the sizes the archive
/// declares are never trusted), and refuses the package the moment it
/// passes a limit: the entry count, one part's size, the total, or the
/// ratio of the total to the package's own length. Nothing it reads is
/// kept. The `open*` functions scan first and then open with
/// `OpenSettings.MaxCharactersInPart` set from the same limits, so a part
/// the scan admitted cannot be read past them either.
///
/// It lives in this companion because every Office reader in the SDK can
/// reach it here without a `ToolUp.Platform.*` vendor dependency (GP 1):
/// the knowledge base's extractors and the Excel data source already
/// reference it, and it adds no assembly reference of its own.
module ToolUp.Tabular.PackageBounds

open System
open System.IO
open System.IO.Compression
open DocumentFormat.OpenXml.Packaging

/// The limits a package is held to. Every field is a hard limit; `defaults`
/// states the values a caller gets without choosing.
type PackageLimits = {
    /// Maximum entries (parts, relationships, media) the package may hold.
    MaxEntries: int
    /// Maximum bytes any one entry may decompress to. Also the
    /// `MaxCharactersInPart` the SDK opens with: a part's characters never
    /// outnumber its bytes.
    MaxPartBytes: int64
    /// Maximum bytes every entry together may decompress to.
    MaxTotalBytes: int64
    /// Maximum ratio of the decompressed total to the package's own length.
    /// The lever that refuses a bomb whose parts are each modest.
    MaxCompressionRatio: float
}

module PackageLimits =
    /// A package that decompresses to no more than this is never refused on
    /// its ratio: whatever its ratio, it cannot exhaust memory, and a small
    /// document of repetitive XML legitimately compresses well.
    [<Literal>]
    let RatioFloorBytes = 16_777_216L

    /// 10,000 entries, 256 MiB per part, 1 GiB in total, 100:1. Generous
    /// for a real workbook, deck or document (a typical one compresses
    /// between 5:1 and 20:1) and hostile to a bomb, which compresses
    /// hundreds or thousands to one.
    let defaults: PackageLimits = {
        MaxEntries = 10_000
        MaxPartBytes = 268_435_456L
        MaxTotalBytes = 1_073_741_824L
        MaxCompressionRatio = 100.0
    }

/// Why a package was refused. Each case names the limit it passed.
[<RequireQualifiedAccess>]
type PackageViolation =
    /// The package holds more entries than `MaxEntries`.
    | TooManyEntries of entries: int * limit: int
    /// One entry decompressed past `MaxPartBytes`.
    | PartTooLarge of part: string * limit: int64
    /// The entries together decompressed past `MaxTotalBytes`.
    | TotalTooLarge of limit: int64
    /// The entries together decompressed past `MaxCompressionRatio` times
    /// the package's own length.
    | RatioExceeded of packageBytes: int64 * limit: float

module PackageViolation =
    /// One sentence naming what was refused and the limit it passed.
    let describe (violation: PackageViolation) : string =
        match violation with
        | PackageViolation.TooManyEntries(entries, limit) ->
            sprintf "the package holds %d entries, exceeding the %d-entry limit" entries limit
        | PackageViolation.PartTooLarge(part, limit) ->
            sprintf "the package part '%s' decompresses past the %d-byte part limit" part limit
        | PackageViolation.TotalTooLarge limit -> sprintf "the package decompresses past the %d-byte total limit" limit
        | PackageViolation.RatioExceeded(packageBytes, limit) ->
            sprintf
                "the package expands more than %.1f:1 from its %d bytes — refused as a decompression bomb"
                limit
                packageBytes

/// Copy at most `limit` bytes of `stream` into `sink`. Returns the bytes
/// copied, or `None` when the stream held more than `limit` — the copy
/// stops at the first read that passes it, so no more than one buffer past
/// the limit is ever decompressed.
let copyBounded (stream: Stream) (limit: int64) (sink: Stream) : int64 option =
    let buffer = Array.zeroCreate<byte> 81920
    let mutable total = 0L
    let mutable overrun = false
    let mutable finished = false

    while not finished do
        let read = stream.Read(buffer, 0, buffer.Length)

        if read <= 0 then
            finished <- true
        else
            total <- total + int64 read

            if total > limit then
                overrun <- true
                finished <- true
            else
                sink.Write(buffer, 0, read)

    if overrun then None else Some total

/// Read at most `limit` bytes of `stream`. Returns `None` when the stream
/// held more than `limit`.
let readBounded (stream: Stream) (limit: int64) : byte[] option =
    use buffer = new MemoryStream()
    copyBounded stream limit buffer |> Option.map (fun _ -> buffer.ToArray())

/// Check the package on `stream` against `limits` without opening it. The
/// stream must be seekable; its position is restored before this returns.
///
/// A stream that is not a readable zip is not refused here: the SDK's own
/// open refuses it with the error it always gave.
let scan (limits: PackageLimits) (stream: Stream) : Result<unit, PackageViolation> =
    let start = stream.Position
    let packageBytes = stream.Length - start

    let ratioCap =
        max PackageLimits.RatioFloorBytes (int64 (limits.MaxCompressionRatio * float packageBytes))

    try
        try
            use archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen = true)

            if archive.Entries.Count > limits.MaxEntries then
                Error(PackageViolation.TooManyEntries(archive.Entries.Count, limits.MaxEntries))
            else
                let totalCap = min limits.MaxTotalBytes ratioCap

                let totalViolation () =
                    if limits.MaxTotalBytes <= ratioCap then
                        PackageViolation.TotalTooLarge limits.MaxTotalBytes
                    else
                        PackageViolation.RatioExceeded(packageBytes, limits.MaxCompressionRatio)

                let readEntry (entry: ZipArchiveEntry) (budget: int64) =
                    use entryStream = entry.Open()
                    copyBounded entryStream budget Stream.Null

                let entries = archive.Entries |> Seq.toArray
                let mutable total = 0L
                let mutable verdict = Ok()
                let mutable index = 0

                while verdict = Ok() && index < entries.Length do
                    let entry = entries[index]
                    let remaining = totalCap - total

                    match readEntry entry (min limits.MaxPartBytes remaining) with
                    | Some read -> total <- total + read
                    | None when limits.MaxPartBytes <= remaining ->
                        verdict <- Error(PackageViolation.PartTooLarge(entry.FullName, limits.MaxPartBytes))
                    | None -> verdict <- Error(totalViolation ())

                    index <- index + 1

                verdict
        with :? InvalidDataException ->
            Ok()
    finally
        stream.Position <- start

/// The settings the SDK opens a scanned package with.
let openSettings (limits: PackageLimits) : OpenSettings =
    OpenSettings(MaxCharactersInPart = limits.MaxPartBytes)

let private bounded
    (limits: PackageLimits)
    (stream: Stream)
    (openWith: Stream -> OpenSettings -> 'Document)
    : Result<'Document, PackageViolation> =
    let seekable =
        if stream.CanSeek then
            stream
        else
            let copy = new MemoryStream()
            stream.CopyTo copy
            copy.Position <- 0L
            copy :> Stream

    scan limits seekable
    |> Result.map (fun () -> openWith seekable (openSettings limits))

/// Scan the package on `stream`, then open it read-only as a `.docx`. The
/// caller owns disposal of the document; the stream outlives it.
let openWordprocessing (limits: PackageLimits) (stream: Stream) : Result<WordprocessingDocument, PackageViolation> =
    bounded limits stream (fun s settings -> WordprocessingDocument.Open(s, false, settings))

/// Scan the package on `stream`, then open it read-only as an `.xlsx` /
/// `.xlsm`. The caller owns disposal of the document; the stream outlives it.
let openSpreadsheet (limits: PackageLimits) (stream: Stream) : Result<SpreadsheetDocument, PackageViolation> =
    bounded limits stream (fun s settings -> SpreadsheetDocument.Open(s, false, settings))

/// Scan the package on `stream`, then open it read-only as a `.pptx`. The
/// caller owns disposal of the document; the stream outlives it.
let openPresentation (limits: PackageLimits) (stream: Stream) : Result<PresentationDocument, PackageViolation> =
    bounded limits stream (fun s settings -> PresentationDocument.Open(s, false, settings))