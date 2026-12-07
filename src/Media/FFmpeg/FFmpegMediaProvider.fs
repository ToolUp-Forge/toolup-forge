// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Media.FFmpeg.FFmpegMediaProvider

open System
open System.IO
open System.Diagnostics
open System.Security.AccessControl
open System.Security.Principal
open System.Text
open System.Threading
open System.Threading.Tasks
open ToolUp.MediaLibrary

// ─── FFmpeg media derivation + transcode sub-companion ────────────────
//
// Opt-in `IMediaDerivation` + `IMediaTranscoder` backed by the system
// `ffmpeg` / `ffprobe` binaries (GP 1 — the heavy media dependency lives
// here, never in the core media library). The default media library
// declares no derivation capability and works with zero transcode deps;
// installing this companion lights up poster-frame extraction, duration
// / dimension probing, and HLS rendition production.
//
// **Runtime requirement.** `ffmpeg` and `ffprobe` must be on `PATH` (or
// supplied as absolute paths via `create`/`createTranscoder`). This is a
// process-shelling companion — it ships no vendor NuGet dependency and
// no bundled binary, so a deployment that installs it is opting into
// providing FFmpeg itself. Stateless between calls (GP 12 rule 4): every
// invocation writes the input to a fresh owner-only temp directory and
// removes it on every exit path.
//
// **An upload is hostile input.** Every run therefore ends on time (a
// deadline, after which the process TREE is killed), drains both pipes
// concurrently (a chatty stderr cannot deadlock it), reads no console
// input, reads only the local file it was handed (`-protocol_whitelist`)
// with the demuxer the declared media type names (never one sniffed from
// the bytes), and waits for one of a bounded number of derivation slots.

[<Literal>]
let private defaultFfmpeg = "ffmpeg"

[<Literal>]
let private defaultFfprobe = "ffprobe"

/// The media types this companion reads, each with its temp-file
/// extension and the ffmpeg demuxer it is read with. The demuxer is
/// FORCED from this table: a playlist uploaded as `video/mp4` is read as
/// MP4 and fails, rather than being sniffed as a playlist and followed.
/// A type outside the table is refused before any process starts.
let private formatFor (mimeType: string) : (string * string) option =
    match mimeType.ToLowerInvariant() with
    | "video/mp4"
    | "video/quicktime" -> Some(".mp4", "mov")
    | "audio/mp4" -> Some(".m4a", "mov")
    | "video/webm"
    | "audio/webm" -> Some(".webm", "matroska")
    | "video/ogg" -> Some(".ogv", "ogg")
    | "audio/ogg" -> Some(".ogg", "ogg")
    | "audio/mpeg" -> Some(".mp3", "mp3")
    | "audio/wav" -> Some(".wav", "wav")
    | _ -> None

/// The input options every run reads its file under: the local file (and
/// the HLS crypto layer) as the only protocols, and the named demuxer.
let private inputOptions (demuxer: string) = [ "-protocol_whitelist"; "file,crypto"; "-f"; demuxer ]

/// The leading options of every `ffmpeg` run: no console input, errors
/// only on stderr.
let private ffmpegQuiet = [ "-nostdin"; "-v"; "error" ]

/// Why one `ffmpeg` / `ffprobe` run produced no answer.
[<RequireQualifiedAccess>]
type FFmpegRunFailure =
    /// The binary could not be started.
    | LaunchFailed of exe: string * reason: string
    /// The run exited non-zero; the tail of what it wrote to stderr.
    | Exited of exe: string * exitCode: int * stderrTail: string
    /// The run did not finish inside the deadline; its process tree was
    /// killed.
    | TimedOut of exe: string * limit: TimeSpan

module FFmpegRunFailure =
    /// The one rendering of a failure, as the media library's
    /// string-typed derivation results carry it.
    let describe (failure: FFmpegRunFailure) : string =
        match failure with
        | FFmpegRunFailure.LaunchFailed(exe, reason) -> sprintf "could not launch %s (is it on PATH?): %s" exe reason
        | FFmpegRunFailure.Exited(exe, code, tail) -> sprintf "%s exited %d: %s" exe code tail
        | FFmpegRunFailure.TimedOut(exe, limit) ->
            sprintf "%s did not finish within %s and its process tree was stopped" exe (limit.ToString())

/// How long one `ffmpeg` / `ffprobe` run may take, and how many
/// derivations (a probe, a poster, an HLS pass) may run at once. One
/// instance is one bound: give the derivation and the transcoder the SAME
/// instance and they share it. `FFmpegLimits.Default` is the instance
/// `create` and `createTranscoder` share, so a deployment that composes
/// both is bounded once, per process.
[<Sealed>]
type FFmpegLimits(runTimeout: TimeSpan, maxConcurrentDerivations: int) =
    do
        if runTimeout <= TimeSpan.Zero then
            invalidArg (nameof runTimeout) "a run timeout must be positive"

        if maxConcurrentDerivations < 1 then
            invalidArg (nameof maxConcurrentDerivations) "at least one derivation must be allowed to run"

    let slots = new SemaphoreSlim(maxConcurrentDerivations, maxConcurrentDerivations)

    static let defaults =
        FFmpegLimits(TimeSpan.FromMinutes 10.0, max 1 (Environment.ProcessorCount / 2))

    /// Ten minutes per run; half the processors (at least one) at once.
    static member Default = defaults

    member _.RunTimeout = runTimeout
    member _.MaxConcurrentDerivations = maxConcurrentDerivations

    /// Run `work` in one derivation slot, waiting (asynchronously) for a
    /// slot to free.
    member internal _.Admit(work: unit -> 'a) : Async<'a> = async {
        let! ct = Async.CancellationToken
        do! slots.WaitAsync ct |> Async.AwaitTask

        try
            return work ()
        finally
            slots.Release() |> ignore
    }

/// Read a redirected stream to its end, keeping at most `keep`
/// characters — the head (what a probe parses) or the tail (what a
/// failure reports). Reading continues past the cap, so the child never
/// blocks on a full pipe and a flood costs no memory.
let private drain (reader: StreamReader) (keep: int) (keepTail: bool) : Task<string> = task {
    let kept = StringBuilder()
    let buffer = Array.zeroCreate<char> 4096
    let mutable reading = true

    while reading do
        let! n = reader.ReadAsync(buffer, 0, buffer.Length)

        if n = 0 then
            reading <- false
        elif keepTail then
            kept.Append(buffer, 0, n) |> ignore

            if kept.Length > keep then
                kept.Remove(0, kept.Length - keep) |> ignore
        elif kept.Length < keep then
            kept.Append(buffer, 0, min n (keep - kept.Length)) |> ignore

    return kept.ToString()
}

[<Literal>]
let private stderrTailChars = 600

[<Literal>]
let private stdoutHeadChars = 65536

let private killTree (p: Process) =
    try
        p.Kill true
    with _ ->
        ()

    p.WaitForExit(TimeSpan.FromSeconds 10.0) |> ignore

/// Run an external process with an explicit argument list (no shell
/// quoting hazards), stdin closed, both pipes drained concurrently, and a
/// deadline: on expiry the whole process tree is killed.
let private run (timeout: TimeSpan) (exe: string) (args: string list) : Result<string, FFmpegRunFailure> =
    let psi = ProcessStartInfo(exe)
    psi.RedirectStandardInput <- true
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    psi.CreateNoWindow <- true
    args |> List.iter psi.ArgumentList.Add
    use p = new Process()
    p.StartInfo <- psi

    let launched =
        try
            p.Start() |> ignore
            Ok()
        with ex ->
            Error(FFmpegRunFailure.LaunchFailed(exe, ex.Message))

    match launched with
    | Error e -> Error e
    | Ok() ->
        // Whatever goes wrong from here, the process does not outlive the
        // run.
        try
            let clock = Stopwatch.StartNew()

            try
                p.StandardInput.Close()
            with _ ->
                ()

            let stdout = drain p.StandardOutput stdoutHeadChars false
            let stderr = drain p.StandardError stderrTailChars true

            // The pipes close when the last holder exits, which is not always
            // the process waited on: a descendant that inherited them keeps
            // them open, so their draining is inside the deadline too.
            let finished =
                p.WaitForExit timeout
                && Task.WhenAll(stdout, stderr).Wait(max TimeSpan.Zero (timeout - clock.Elapsed))

            if not finished then
                killTree p
                Error(FFmpegRunFailure.TimedOut(exe, timeout))
            elif p.ExitCode = 0 then
                Ok stdout.Result
            else
                Error(FFmpegRunFailure.Exited(exe, p.ExitCode, stderr.Result))
        with _ ->
            killTree p
            reraise ()

/// A fresh directory under the temp root that only the current user can
/// open: an explicit, non-inherited owner-only ACL on Windows; `mkdtemp`
/// (mode 0700) elsewhere.
let private createPrivateDirectory () : string =
    if OperatingSystem.IsWindows() then
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let security = DirectorySecurity()
        security.SetAccessRuleProtection(true, false)

        security.AddAccessRule(
            FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit ||| InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        )

        DirectoryInfo(path).Create security
        path
    else
        Directory.CreateTempSubdirectory().FullName

/// Write bytes to a file only its owner can read (mode 0600 where the
/// platform has modes; the owner-only directory ACL elsewhere).
let private writePrivateFile (path: string) (bytes: byte[]) =
    let options =
        FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write)

    if not (OperatingSystem.IsWindows()) then
        options.UnixCreateMode <- Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

    use stream = new FileStream(path, options)
    stream.Write(bytes, 0, bytes.Length)

/// One derivation's working set: an owner-only directory holding the
/// input (and anything the run writes), removed on every exit path.
/// Refuses a media type outside `formatFor` before anything is written.
let private withWorkDirectory
    (mimeType: string)
    (bytes: byte[])
    (f: string -> string -> string -> Result<'a, string>)
    : Result<'a, string> =
    match formatFor mimeType with
    | None -> Error(sprintf "the ffmpeg companion does not read %s: not an allow-listed media type" mimeType)
    | Some(ext, demuxer) ->
        let dir = createPrivateDirectory ()

        try
            let input = Path.Combine(dir, "input" + ext)
            writePrivateFile input bytes
            f dir input demuxer
        finally
            try
                Directory.Delete(dir, true)
            with _ ->
                ()

let private tryParseInt (s: string) =
    match Int32.TryParse(s.Trim()) with
    | true, v -> Some v
    | _ -> None

let private tryParseFloat (s: string) =
    match Double.TryParse(s.Trim(), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
    | true, v -> Some v
    | _ -> None

let private emptyProbe = {
    DurationSeconds = None
    Width = None
    Height = None
}

/// FFmpeg-backed poster + probe provider, bounded by `limits`.
let createWithLimits
    (limits: FFmpegLimits)
    (ffmpegPath: string option)
    (ffprobePath: string option)
    : IMediaDerivation =
    let ffmpeg = ffmpegPath |> Option.defaultValue defaultFfmpeg
    let ffprobe = ffprobePath |> Option.defaultValue defaultFfprobe
    let run = run limits.RunTimeout

    { new IMediaDerivation with
        member _.Capabilities = {
            CanExtractPoster = true
            CanTranscodeHls = false
        }

        member _.Probe(bytes, mimeType) =
            limits.Admit(fun () ->
                withWorkDirectory mimeType bytes (fun _ input demuxer ->
                    let probe entries =
                        run ffprobe ([ "-v"; "quiet" ] @ entries @ inputOptions demuxer @ [ input ])

                    // Duration from the container; width/height from the
                    // first video stream. Best-effort — parse failures
                    // collapse to None.
                    let duration =
                        match
                            probe [
                                "-show_entries"
                                "format=duration"
                                "-of"
                                "default=noprint_wrappers=1:nokey=1"
                            ]
                        with
                        | Ok out -> tryParseFloat out
                        | Error _ -> None

                    let width, height =
                        match
                            probe [
                                "-select_streams"
                                "v:0"
                                "-show_entries"
                                "stream=width,height"
                                "-of"
                                "csv=p=0"
                            ]
                        with
                        | Ok out ->
                            match out.Trim().Split(',') with
                            | [| w; h |] -> tryParseInt w, tryParseInt h
                            | _ -> None, None
                        | Error _ -> None, None

                    Ok {
                        DurationSeconds = duration
                        Width = width
                        Height = height
                    })
                |> Result.defaultValue emptyProbe)

        member _.ExtractPoster(bytes, mimeType) =
            limits.Admit(fun () ->
                withWorkDirectory mimeType bytes (fun dir input demuxer ->
                    let output = Path.Combine(dir, "poster.jpg")

                    match
                        run
                            ffmpeg
                            (ffmpegQuiet
                             @ inputOptions demuxer
                             @ [ "-y"; "-i"; input; "-frames:v"; "1"; "-q:v"; "3"; output ])
                    with
                    | Error e -> Error(FFmpegRunFailure.describe e)
                    | Ok _ ->
                        if File.Exists output then
                            Ok {
                                Bytes = File.ReadAllBytes output
                                MimeType = "image/jpeg"
                                Width = None
                                Height = None
                            }
                        else
                            Error "ffmpeg produced no poster frame"))
    }

/// FFmpeg-backed poster + probe provider, bounded by
/// `FFmpegLimits.Default`.
let create (ffmpegPath: string option) (ffprobePath: string option) : IMediaDerivation =
    createWithLimits FFmpegLimits.Default ffmpegPath ffprobePath

// ─── AES-128 encrypted HLS ────────────────────────────────────────────
//
// FFmpeg encrypts HLS segments through `-hls_key_info_file`, which
// points at a small text file of two or three lines:
//
//     <key URI>          written verbatim into the manifest's #EXT-X-KEY
//     <key file path>    ffmpeg reads the raw 16 key bytes from here
//     <IV as hex>        optional; omitted → per-segment IV from the
//                        media sequence number
//
// Two consequences shape everything below.
//
// **The key is on disk while ffmpeg runs**, in the key file and (as a
// path) in the info file. Both live in a directory of their own inside
// the pass's owner-only working directory — NOT the HLS output
// directory — for one blunt reason: the output directory is enumerated
// wholesale and every file in it is uploaded to blob storage. A key file
// placed there would be persisted beside the ciphertext it opens, which
// is precisely the arrangement encrypted HLS exists to prevent (GP 4).
// The key file is written owner-only and deleted in a `finally` on every
// exit path (a failed or timed-out run included), and the produced-file
// list is ALSO filtered by extension, so the invariant does not rest on
// one mechanism.
//
// **The manifest carries the URI, not the key.** Line 1 is what ffmpeg
// writes into `#EXT-X-KEY`; the library supplies the origin's gated key
// endpoint, and the serve path rewrites it to origin-absolute form.

/// Extensions an HLS pass is allowed to emit into blob storage. A
/// belt-and-braces guard beside the separate key directory: even if a
/// future ffmpeg flag dropped key material into the output directory,
/// it would not be uploaded.
let private hlsOutputExtensions = set [ ".m3u8"; ".ts"; ".m4s"; ".mp4"; ".vtt" ]

/// The `-hls_key_info_file` payload. Pure, so its exact shape — which
/// is a positional file format with no keys and no error reporting — is
/// unit-testable without an ffmpeg binary present.
let keyInfoContent (keyUri: string) (keyFilePath: string) (iv: byte[] option) : string =
    let lines = [
        yield keyUri
        yield keyFilePath

        match iv with
        | Some bytes -> yield Convert.ToHexString(bytes).ToLowerInvariant()
        | None -> ()
    ]

    String.Join("\n", lines) + "\n"

/// The ffmpeg argument list for one HLS pass. Pure, and shared by the
/// encrypted and unencrypted paths so the two cannot drift in anything
/// but the encryption flag — which is the whole claim behind "the
/// unencrypted path is unchanged" (GP 11).
let hlsArgs (input: string) (manifest: string) (keyInfoFile: string option) : string list = [
    "-y"
    "-i"
    input
    "-codec:"
    "copy"
    "-start_number"
    "0"
    "-hls_time"
    "6"
    "-hls_list_size"
    "0"

    match keyInfoFile with
    | Some path ->
        "-hls_key_info_file"
        path
    | None -> ()

    "-f"
    "hls"
    manifest
]

/// Collect the produced HLS files, filtered to the extensions an HLS
/// package legitimately contains (see `hlsOutputExtensions`).
let private collectHlsOutput (outDir: string) : Result<TranscodedFile list, string> =
    let files =
        Directory.GetFiles outDir
        |> Array.toList
        |> List.filter (fun f -> hlsOutputExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
        |> List.map (fun f ->
            let name = Path.GetFileName f
            let isMaster = name.EndsWith ".m3u8"

            {
                BlobSuffix = "hls/" + name
                Bytes = File.ReadAllBytes f
                MimeType =
                    if isMaster then
                        "application/vnd.apple.mpegurl"
                    else
                        "video/mp2t"
                RenditionName = "hls"
                IsMasterManifest = isMaster
            })

    if List.isEmpty files then
        Error "ffmpeg produced no HLS output"
    else
        Ok files

/// Run one HLS pass. `key` present ⇒ segments are AES-128 encrypted and
/// the manifest carries `#EXT-X-KEY:METHOD=AES-128,URI="…"`.
let private runHlsPass
    (limits: FFmpegLimits)
    (ffmpeg: string)
    (mimeType: string)
    (bytes: byte[])
    (key: HlsEncryptionKey option)
    : Async<Result<TranscodedFile list, string>> =
    limits.Admit(fun () ->
        withWorkDirectory mimeType bytes (fun dir input demuxer ->
            let outDir = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName
            let manifest = Path.Combine(outDir, "master.m3u8")
            // Key material lives in its own directory, never in `outDir` —
            // see the section header. A plain pass writes no key file.
            let keyFile = Path.Combine(dir, "key", "hls.key")

            try
                let keyInfoFile =
                    key
                    |> Option.map (fun k ->
                        let keyDir = Directory.CreateDirectory(Path.GetDirectoryName keyFile).FullName
                        let infoFile = Path.Combine(keyDir, "hls.keyinfo")
                        writePrivateFile keyFile k.KeyBytes
                        writePrivateFile infoFile (Encoding.UTF8.GetBytes(keyInfoContent k.KeyUri keyFile k.Iv))
                        infoFile)

                match
                    run
                        limits.RunTimeout
                        ffmpeg
                        (ffmpegQuiet @ inputOptions demuxer @ hlsArgs input manifest keyInfoFile)
                with
                | Error e -> Error(FFmpegRunFailure.describe e)
                | Ok _ -> collectHlsOutput outDir
            finally
                // The key file goes first and unconditionally, before the
                // working directory: an ffmpeg failure or a timeout must
                // not be the reason key material outlives the pass.
                try
                    File.Delete keyFile
                with _ ->
                    ()))

/// FFmpeg-backed HLS transcoder, bounded by `limits`. Produces a
/// single-rendition HLS package (master `.m3u8` + `.ts` segments) by
/// stream-copying the source. A production deployment would extend the
/// ladder; this keeps the reference implementation dependency-light.
///
/// It also declares `IMediaHlsEncryptingTranscoder`, so a deployment
/// that opts into encrypted HLS gets it from the same sub-companion. The
/// plain `TranscodeToHls` path differs from it only by the encryption
/// flag (`hlsArgs`) and creates no key file (GP 11).
let createTranscoderWithLimits (limits: FFmpegLimits) (ffmpegPath: string option) : IMediaTranscoder =
    let ffmpeg = ffmpegPath |> Option.defaultValue defaultFfmpeg

    { new IMediaTranscoder with
        member _.Capabilities = {
            CanExtractPoster = false
            CanTranscodeHls = true
        }

        member _.TranscodeToHls(bytes, mimeType) =
            runHlsPass limits ffmpeg mimeType bytes None

      interface IMediaHlsEncryptingTranscoder with
          member _.TranscodeToHlsEncrypted(bytes, mimeType, key) =
              if isNull (box key.KeyBytes) || key.KeyBytes.Length <> 16 then
                  async { return Error "an AES-128 HLS key must be exactly 16 bytes" }
              else
                  runHlsPass limits ffmpeg mimeType bytes (Some key)
    }

/// FFmpeg-backed HLS transcoder, bounded by `FFmpegLimits.Default`.
let createTranscoder (ffmpegPath: string option) : IMediaTranscoder =
    createTranscoderWithLimits FFmpegLimits.Default ffmpegPath