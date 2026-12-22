// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ContentScanners.Tests.ClamAvContentScannerTests

open System
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.ContentScanners.ClamAv
open ToolUp.Platform.ContentScanners.ClamAv.ClamAvContentScanner

// The ClamAV scanner: its reply grammar and frame encoding, which are pure, and
// a live arm over a real daemon, Pending without `TOOLUP_CLAMAV_HOST`.
//
// The EICAR string is the industry-standard, deliberately harmless antivirus
// test file. It is assembled from fragments at run time, so this repository
// does not itself trip a naive scanner running over the source tree.

[<Literal>]
let private ClamAvHostEnvVar = "TOOLUP_CLAMAV_HOST"

[<Literal>]
let private ClamAvPortEnvVar = "TOOLUP_CLAMAV_PORT"

let private clamAvHost =
    match Environment.GetEnvironmentVariable ClamAvHostEnvVar with
    | null
    | "" -> None
    | host -> Some host

let private clamAvPort =
    match Environment.GetEnvironmentVariable ClamAvPortEnvVar with
    | null
    | "" -> 3310
    | raw ->
        match Int32.TryParse raw with
        | true, p -> p
        | _ -> 3310

/// The EICAR test string, assembled from fragments (see the header note).
let private eicarBytes () : byte[] =
    let parts = [
        "X5O!P%@AP[4"
        @"\PZX54(P^)7CC)7}$EICAR-STANDARD-"
        "ANTIVIRUS-TEST-FILE!$H+H*"
    ]

    Encoding.ASCII.GetBytes(String.Concat parts)

let private benignCsv = Encoding.UTF8.GetBytes "name,score\na,1\nb,2"

let tests =
    testList "Phase 515 — upload content scanning" [
        test "clamd reply grammar maps to verdicts conservatively" {
            Expect.equal (parseReply "stream: OK\000") ScanClean "an explicit OK is the only clean verdict"

            match parseReply "stream: Eicar-Test-Signature FOUND\000" with
            | ScanRejected reason ->
                Expect.stringContains reason "Eicar-Test-Signature" "the signature name is carried through"
            | other -> failtestf "FOUND must map to ScanRejected, got %A" other

            match parseReply "INSTREAM size limit exceeded. ERROR\000" with
            | ScanUnavailable _ -> ()
            | other -> failtestf "ERROR must map to ScanUnavailable — never to clean, got %A" other

            match parseReply "" with
            | ScanUnavailable _ -> ()
            | other -> failtestf "an empty reply must map to ScanUnavailable, got %A" other

            match parseReply "something entirely unexpected" with
            | ScanUnavailable _ -> ()
            | other -> failtestf "an unrecognised reply must map to ScanUnavailable, got %A" other
        }

        test "INSTREAM length prefixes are big-endian" {
            // BitConverter is little-endian on every RID this ships on, so
            // the reversal is load-bearing, not decorative.
            Expect.equal (lengthPrefix 1) [| 0uy; 0uy; 0uy; 1uy |] "1 encodes as 00 00 00 01"
            Expect.equal (lengthPrefix 0) [| 0uy; 0uy; 0uy; 0uy |] "the terminator is four zero bytes"
            Expect.equal (lengthPrefix 65536) [| 0uy; 1uy; 0uy; 0uy |] "65536 encodes as 00 01 00 00"
        }

        test "the ClamAV scanner refuses to be constructed without an explicit host" {
            Expect.throws
                (fun () -> ClamAvContentScanner(ClamAvOptions.create "") |> ignore)
                "an implicit localhost is how a deployment ends up scanning nothing while looking composed"
        }

        testCaseAsync "LIVE: a real clamd rejects the EICAR test string and passes a benign one"
        <| async {
            match clamAvHost with
            | None ->
                skiptestf "set %s (and optionally %s) to run the live ClamAV arm" ClamAvHostEnvVar ClamAvPortEnvVar
            | Some host ->
                let scanner =
                    ClamAvOptions.create host
                    |> ClamAvOptions.withPort clamAvPort
                    |> ClamAvContentScanner.createWith

                let! infected = scanner.Scan(eicarBytes (), "eicar.txt")

                match infected with
                | ScanRejected reason -> Expect.stringContains (reason.ToLowerInvariant()) "eicar" "clamd named EICAR"
                | other -> failtestf "a real clamd must reject the EICAR test string, got %A" other

                let! clean = scanner.Scan(benignCsv, "ok.csv")
                Expect.equal clean ScanClean "a benign CSV passes a real clamd"
        }
    ]