// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Media.Tests.FFmpegRunTests

// How the FFmpeg sub-companion runs a process, asserted against STAND-IN
// executables: small scripts written per case (`.cmd` on Windows, `sh`
// elsewhere) that ignore what they are handed and misbehave in exactly
// one way — flood stderr, never exit, sleep, or record their arguments.
// They stand in for `ffmpeg` / `ffprobe` through the companion's own
// path parameters, so every case drives the public derivation surface,
// and none needs a media binary. The one case that does needs a real
// `ffmpeg` and `ffprobe` on PATH, and is SKIPPED (counted as ignored)
// where there are none.

open System
open System.Diagnostics
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open Expecto
open ToolUp.MediaLibrary
open ToolUp.Media.FFmpeg
open ToolUp.Media.FFmpeg.FFmpegMediaProvider

let private isWindows = OperatingSystem.IsWindows()

/// A fresh directory for one case's stand-ins and what they record,
/// removed when the case ends.
type private CaseDir() =
    let path =
        Path.Combine(Path.GetTempPath(), "ffmpeg-run-" + Guid.NewGuid().ToString("N"))

    do Directory.CreateDirectory path |> ignore
    member _.Path = path

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete(path, true)
            with _ ->
                ()

/// Write a stand-in executable into `dir`. Windows runs the batch lines;
/// elsewhere the shell lines, as an executable `sh` script. Both see
/// their own directory as `HERE`.
let private standIn (dir: string) (name: string) (windows: string list) (unix: string list) =
    if isWindows then
        let path = Path.Combine(dir, name + ".cmd")
        File.WriteAllText(path, String.Join("\r\n", "@echo off" :: "set \"HERE=%~dp0\"" :: windows) + "\r\n")
        path
    else
        let path = Path.Combine(dir, name)

        File.WriteAllText(path, String.Join("\n", "#!/bin/sh" :: "HERE=$(dirname \"$0\")" :: unix) + "\n")

        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

        path

/// Wait for `work`, failing the case (rather than hanging the pack) when
/// it does not finish inside `seconds` — the shape a deadlock takes.
let private within (seconds: float) (work: Async<'a>) : 'a =
    let t = Async.StartAsTask work

    if not (t.Wait(TimeSpan.FromSeconds seconds)) then
        failtestf "did not finish within %g s: the run is hung" seconds

    t.Result

let private clip = Array.zeroCreate<byte> 64

/// One 200-character line; 800 of them overflow any pipe buffer.
let private floodLine = "flooding-the-error-stream-" + String('x', 174)

/// A stand-in that writes far more to stderr than any pipe buffers, then
/// prints a duration on stdout and exits 0.
let private floodStderr dir =
    standIn dir "flood" [
        $"for /L %%%%i in (1,1,800) do echo {floodLine} 1>&2"
        "echo 12.5"
        "exit /b 0"
    ] [
        "i=0"
        $"while [ $i -lt 800 ]; do echo {floodLine} >&2; i=$((i+1)); done"
        "echo 12.5"
        "exit 0"
    ]

/// A stand-in that starts a child which appends to `beat.txt` about once
/// a second, then never exits itself.
let private neverExits dir =
    if isWindows then
        File.WriteAllText(
            Path.Combine(dir, "beat.cmd"),
            "@echo off\r\n:loop\r\necho x>>\"%~dp0beat.txt\"\r\nping -n 2 127.0.0.1 >nul\r\ngoto loop\r\n"
        )

    standIn dir "hang" [
        "start \"\" /b cmd /c \"%HERE%beat.cmd\""
        ":wait"
        "ping -n 2 127.0.0.1 >nul"
        "goto wait"
    ] [
        "( while true; do echo x >> \"$HERE/beat.txt\"; sleep 0.5; done ) &"
        "while true; do sleep 1; done"
    ]

/// A stand-in that sleeps about two seconds and exits 0.
let private sleepsTwoSeconds dir =
    standIn dir "sleep" [ "ping -n 3 127.0.0.1 >nul"; "exit /b 0" ] [ "sleep 2"; "exit 0" ]

/// A stand-in that records its argument list to `args.txt` and the path
/// after `-hls_key_info_file` to `keyinfo-path.txt`, then runs `tail`.
let private recordsArgs dir name (windowsTail: string list) (unixTail: string list) =
    standIn
        dir
        name
        ([
            "echo %*>\"%HERE%args.txt\""
            ":next"
            "if \"%~1\"==\"\" goto done"
            "if \"%~1\"==\"-hls_key_info_file\" echo %~2>\"%HERE%keyinfo-path.txt\""
            "shift"
            "goto next"
            ":done"
         ]
         @ windowsTail)
        ([
            "echo \"$@\" > \"$HERE/args.txt\""
            "while [ $# -gt 0 ]; do"
            "  if [ \"$1\" = \"-hls_key_info_file\" ]; then echo \"$2\" > \"$HERE/keyinfo-path.txt\"; fi"
            "  shift"
            "done"
         ]
         @ unixTail)

let private waitForFile (path: string) (seconds: float) =
    let clock = Stopwatch.StartNew()

    while not (File.Exists path && FileInfo(path).Length > 0L)
          && clock.Elapsed.TotalSeconds < seconds do
        Threading.Thread.Sleep 50

    Expect.isTrue (File.Exists path) (sprintf "the stand-in recorded %s within %g s" (Path.GetFileName path) seconds)
    // The writer may still hold it for a moment.
    Threading.Thread.Sleep 100
    File.ReadAllText(path).Trim()

let private key = {
    KeyBytes = Array.init 16 byte
    KeyUri = "https://origin/media/k"
    Iv = None
}

let private encrypting (limits: FFmpegLimits) (ffmpeg: string) =
    createTranscoderWithLimits limits (Some ffmpeg) :?> IMediaHlsEncryptingTranscoder

/// Every access rule on `path`, inherited ones included, grants the
/// current user and nobody else.
let private expectOwnerOnly (path: string) (what: string) =
    if isWindows then
        let me = WindowsIdentity.GetCurrent().User

        let rules =
            FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof<SecurityIdentifier>)
            |> Seq.cast<FileSystemAccessRule>
            |> Seq.toList

        Expect.isNonEmpty rules (sprintf "%s carries an access rule" what)

        for r in rules do
            Expect.equal (r.IdentityReference :?> SecurityIdentifier) me (sprintf "%s grants only its owner" what)
    else
        Expect.equal
            (File.GetUnixFileMode path)
            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            (sprintf "%s is mode 0600" what)

let private findOnPath (name: string) =
    let names = if isWindows then [ name + ".exe"; name ] else [ name ]

    (Environment.GetEnvironmentVariable "PATH"
     |> Option.ofObj
     |> Option.defaultValue "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
    |> Seq.collect (fun d -> names |> Seq.map (fun n -> Path.Combine(d, n)))
    |> Seq.tryFind File.Exists

let private runReal (exe: string) (args: string list) =
    let psi = ProcessStartInfo(exe)
    args |> List.iter psi.ArgumentList.Add
    psi.UseShellExecute <- false
    use p = Process.Start psi

    if not (p.WaitForExit 60000) then
        p.Kill true
        failtestf "%s did not finish making the fixture" exe

    Expect.equal p.ExitCode 0 (sprintf "%s made the fixture" exe)

let tests =
    testList "FFmpeg runs (forge#1318)" [
        test "forge#1318 a run that floods stderr past the pipe buffer finishes and answers from stdout" {
            use case = new CaseDir()
            let dir = case.Path
            let ffprobe = floodStderr dir

            let derivation =
                createWithLimits (FFmpegLimits(TimeSpan.FromSeconds 60.0, 2)) None (Some ffprobe)

            let probe = within 90.0 (derivation.Probe(clip, "video/mp4"))

            Expect.equal probe.DurationSeconds (Some 12.5) "stdout was read in full while stderr flooded"
        }

        test "forge#1318 a run that never exits is stopped at its deadline, its descendants with it" {
            use case = new CaseDir()
            let dir = case.Path
            let ffmpeg = neverExits dir
            let limit = TimeSpan.FromSeconds 4.0
            let derivation = createWithLimits (FFmpegLimits(limit, 2)) (Some ffmpeg) None

            let clock = Stopwatch.StartNew()
            let result = within 40.0 (derivation.ExtractPoster(clip, "video/mp4"))

            Expect.equal
                result
                (Error(FFmpegRunFailure.describe (FFmpegRunFailure.TimedOut(ffmpeg, limit))))
                "a typed timeout, rendered once"

            Expect.isLessThan clock.Elapsed.TotalSeconds 30.0 "ended near the deadline"

            let beat = Path.Combine(dir, "beat.txt")
            Expect.isTrue (File.Exists beat) "the descendant had started before the deadline"
            Threading.Thread.Sleep 500
            let before = FileInfo(beat).Length
            Threading.Thread.Sleep 3000
            Expect.equal (FileInfo(beat).Length) before "no descendant outlived the kill (no orphan process)"
        }

        test "forge#1318 derivations beyond the deployment's bound wait for a slot" {
            use case = new CaseDir()
            let dir = case.Path
            let ffmpeg = sleepsTwoSeconds dir

            let elapsedFor slots =
                let derivation =
                    createWithLimits (FFmpegLimits(TimeSpan.FromSeconds 60.0, slots)) (Some ffmpeg) None

                let clock = Stopwatch.StartNew()

                within
                    60.0
                    (Async.Parallel [
                        derivation.ExtractPoster(clip, "video/mp4")
                        derivation.ExtractPoster(clip, "video/mp4")
                    ])
                |> ignore

                clock.Elapsed.TotalSeconds

            Expect.isGreaterThanOrEqual (elapsedFor 1) 3.9 "one slot: the second run waited for the first"
            Expect.isLessThan (elapsedFor 2) 3.9 "two slots: the runs overlapped (the control)"
        }

        test "forge#1318 the derivation and the transcoder share one default bound" {
            Expect.isGreaterThanOrEqual FFmpegLimits.Default.MaxConcurrentDerivations 1 "at least one slot"
            Expect.isGreaterThan FFmpegLimits.Default.RunTimeout TimeSpan.Zero "a positive deadline"
            Expect.throws (fun () -> FFmpegLimits(TimeSpan.Zero, 1) |> ignore) "a zero deadline is refused"
            Expect.throws (fun () -> FFmpegLimits(TimeSpan.FromSeconds 1.0, 0) |> ignore) "zero slots are refused"
        }

        test
            "forge#1318 every run reads no console, logs errors only, and opens only the named demuxer over a local file" {
            use case = new CaseDir()
            let dir = case.Path
            let ffmpeg = recordsArgs dir "args" [ "exit /b 1" ] [ "exit 1" ]

            let derivation =
                createWithLimits (FFmpegLimits(TimeSpan.FromSeconds 60.0, 2)) (Some ffmpeg) None

            let result = within 45.0 (derivation.ExtractPoster(clip, "video/webm"))
            Expect.isError result "the stand-in exited 1"

            let args = File.ReadAllText(Path.Combine(dir, "args.txt"))
            let at (token: string) = args.IndexOf token

            for token in [ "-nostdin"; "-v error"; "-protocol_whitelist file,crypto"; "-f matroska" ] do
                Expect.isGreaterThanOrEqual (at token) 0 (sprintf "the run passes %s" token)
                Expect.isLessThan (at token) (at "-i ") (sprintf "%s precedes the input" token)
        }

        test "forge#1318 a media type outside the allow-list is refused before any process starts" {
            let derivation =
                createWithLimits FFmpegLimits.Default (Some "no-such-ffmpeg-binary") (Some "no-such-ffprobe-binary")

            match within 30.0 (derivation.ExtractPoster(clip, "application/x-mpegURL")) with
            | Error e ->
                Expect.stringContains e "not an allow-listed media type" "refused by type, not by a failed launch"
            | Ok _ -> failtest "a playlist type was derived"

            let probe = within 30.0 (derivation.Probe(clip, "application/x-mpegURL"))
            Expect.equal probe.DurationSeconds None "the probe of a refused type is empty"
        }

        test "forge#1318 the HLS key file is owner-only while ffmpeg runs and is deleted when the run times out" {
            use case = new CaseDir()
            let dir = case.Path

            let ffmpeg =
                recordsArgs dir "key-hang" [ ":wait"; "ping -n 2 127.0.0.1 >nul"; "goto wait" ] [
                    "while true; do sleep 1; done"
                ]

            let pass =
                (encrypting (FFmpegLimits(TimeSpan.FromSeconds 8.0, 2)) ffmpeg)
                    .TranscodeToHlsEncrypted(clip, "video/mp4", key)
                |> Async.StartAsTask

            let infoFile = waitForFile (Path.Combine(dir, "keyinfo-path.txt")) 7.0
            let keyFile = Path.Combine(Path.GetDirectoryName infoFile, "hls.key")
            let workDir = Path.GetDirectoryName(Path.GetDirectoryName infoFile)

            expectOwnerOnly keyFile "the key file"
            expectOwnerOnly infoFile "the key-info file"

            if not isWindows then
                Expect.equal
                    (File.GetUnixFileMode workDir)
                    (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                    "the working directory is mode 0700"

            Expect.isTrue (pass.Wait(TimeSpan.FromSeconds 40.0)) "the pass ended"
            Expect.stringContains (Expect.wantError pass.Result "timed out") "did not finish within" "a timeout"
            Expect.isFalse (File.Exists keyFile) "no key file outlives a timed-out pass"
            Expect.isFalse (Directory.Exists workDir) "no working directory outlives a timed-out pass"
        }

        test "forge#1318 the HLS key file is deleted when ffmpeg fails" {
            use case = new CaseDir()
            let dir = case.Path
            let ffmpeg = recordsArgs dir "key-fail" [ "exit /b 1" ] [ "exit 1" ]

            let result =
                within
                    45.0
                    ((encrypting (FFmpegLimits(TimeSpan.FromSeconds 60.0, 2)) ffmpeg)
                        .TranscodeToHlsEncrypted(clip, "video/mp4", key))

            Expect.isError result "the stand-in exited 1"
            let infoFile = File.ReadAllText(Path.Combine(dir, "keyinfo-path.txt")).Trim()

            Expect.isFalse
                (File.Exists(Path.Combine(Path.GetDirectoryName infoFile, "hls.key")))
                "no key file outlives a failed pass"

            Expect.isFalse
                (Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName infoFile)))
                "no working directory either"
        }

        test "forge#1318 a real ffmpeg derives the same outputs, and does not follow a playlist uploaded as video" {
            match findOnPath "ffmpeg", findOnPath "ffprobe" with
            | Some ffmpeg, Some ffprobe ->
                use case = new CaseDir()
                let dir = case.Path
                let source = Path.Combine(dir, "clip.mp4")

                runReal ffmpeg [
                    "-nostdin"
                    "-v"
                    "error"
                    "-f"
                    "lavfi"
                    "-i"
                    "testsrc=duration=1:size=64x48:rate=10"
                    "-pix_fmt"
                    "yuv420p"
                    source
                ]

                let bytes = File.ReadAllBytes source
                let limits = FFmpegLimits(TimeSpan.FromSeconds 60.0, 2)
                let derivation = createWithLimits limits (Some ffmpeg) (Some ffprobe)

                let probe = within 60.0 (derivation.Probe(bytes, "video/mp4"))
                Expect.equal (probe.Width, probe.Height) (Some 64, Some 48) "dimensions"
                Expect.isSome probe.DurationSeconds "duration"

                let poster =
                    Expect.wantOk (within 60.0 (derivation.ExtractPoster(bytes, "video/mp4"))) "poster"

                Expect.equal poster.Bytes.[0..1] [| 0xFFuy; 0xD8uy |] "a JPEG"

                let plain =
                    Expect.wantOk
                        (within
                            60.0
                            ((createTranscoderWithLimits limits (Some ffmpeg)).TranscodeToHls(bytes, "video/mp4")))
                        "plain HLS"

                Expect.exists plain (fun f -> f.IsMasterManifest) "a manifest"

                let encrypted =
                    Expect.wantOk
                        (within 60.0 ((encrypting limits ffmpeg).TranscodeToHlsEncrypted(bytes, "video/mp4", key)))
                        "encrypted HLS"

                let manifest = encrypted |> List.find (fun f -> f.IsMasterManifest)

                Expect.stringContains
                    (Text.Encoding.UTF8.GetString manifest.Bytes)
                    "METHOD=AES-128"
                    "segments are encrypted"

                let playlist =
                    Text.Encoding.UTF8.GetBytes(
                        sprintf "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n%s\n#EXT-X-ENDLIST\n" source
                    )

                Expect.isError
                    (within 60.0 (derivation.ExtractPoster(playlist, "video/mp4")))
                    "a playlist declared as MP4 is read as MP4, and fails, rather than followed"
            | _ -> skiptest "no ffmpeg and ffprobe on PATH - the real-binary case needs both"
        }
    ]