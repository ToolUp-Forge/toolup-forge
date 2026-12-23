// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.VerifyGateTests

open System
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Testing
open ToolUp.Forge
open ToolUp.Forge.VerifyGate

// ─── The VerifyAll gate's admission rules ─────────────────────────────
//
// The gate runs once per `VerifyAll`, in the FAKE driver, against a
// kernel object whose other holders are other processes. This pack runs
// on every commit, in one process, against the same `acquire` — the
// module is source-linked from the repo root, so the driver and these
// proofs are one implementation, and a mutex is thread-affine, so a
// second THREAD holding the name is the same wait a second process
// would be handed.
//
// ── Every name is unique per case, deliberately ──
// A named mutex outlives the test that created it only while a handle is
// open, but two cases sharing a name would still race each other's
// holders under `--parallel`. Each case mints its own, so no case can
// observe another's state — and none of them can ever observe the REAL
// gate a concurrent `verify.ps1` on this machine holds.
//
// ── The bound is exercised for real, in milliseconds ──
// `Options.Bound` is a `TimeSpan`, not a minute count, precisely so the
// stale-holder path can be walked here in a fraction of a second rather
// than argued about. The falsifier is the same case with the holder
// released before the bound: it must then report `Acquired`, not
// `PastStaleHolder`, or the bound is not what decided the first one.

/// A holder on its own thread: takes `name`, signals `held`, and keeps it
/// until `release` is set — the shape of another process mid-run.
let private holdOnAnotherThread (name: string) =
    let held = new ManualResetEventSlim(false)
    let release = new ManualResetEventSlim(false)

    let thread =
        Thread(fun () ->
            use m = new Mutex(false, name)
            m.WaitOne() |> ignore
            held.Set()
            release.Wait()
            m.ReleaseMutex())

    thread.IsBackground <- true
    thread.Start()
    held.Wait()

    {|
        Release =
            fun () ->
                release.Set()
                thread.Join()
    |}

let private uniqueName () =
    mutexName ("test-" + Guid.NewGuid().ToString("N").Substring(0, 12))

let private options (bound: TimeSpan) (slice: TimeSpan) (lines: ResizeArray<string>) = {
    Bound = bound
    Slice = slice
    Report = lines.Add
    DescribeHolder = fun () -> "the test's own holder"
}

let private quick lines =
    options (TimeSpan.FromMilliseconds 400.) (TimeSpan.FromMilliseconds 50.) lines

/// Run `body` with the opt-out variable set, restoring it afterwards even
/// on failure — the pack is sequenced, so no sibling reads it meanwhile.
let private withOptOut (value: string) (body: unit -> unit) =
    let previous = Environment.GetEnvironmentVariable OptOutVariable
    Environment.SetEnvironmentVariable(OptOutVariable, value)

    try
        body ()
    finally
        Environment.SetEnvironmentVariable(OptOutVariable, previous)

let private withWaitBound (value: string) (body: unit -> unit) =
    let previous = Environment.GetEnvironmentVariable WaitBoundVariable
    Environment.SetEnvironmentVariable(WaitBoundVariable, value)

    try
        body ()
    finally
        Environment.SetEnvironmentVariable(WaitBoundVariable, previous)

/// A known journal: three green runs on two machines (one line naming no
/// machine, which the folder claims), one run with a failed leg, a leg
/// naming no row of the manifest, and one run outside a three-hour window.
let private journal =
    String.concat "\n" [
        """{"at":"2026-10-20T12:00:00Z","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":1600,"exit":0,"legs":[{"name":"Platform","verdict":"pass","seconds":900},{"name":"Platform.Build","verdict":"pass","seconds":40},{"name":"Retired","verdict":"pass","seconds":5}]}"""
        """{"at":"2026-10-27T09:00:00Z","target":"VerifyAll","lane":"fast","admission":"acquired","waitedSeconds":0,"elapsedSeconds":700,"exit":0,"legs":[{"name":"Platform.Build","verdict":"fail","seconds":30}]}"""
        """{"at":"2026-10-27T10:00:00Z","target":"VerifyAll","lane":"fast","admission":"acquired","waitedSeconds":12,"elapsedSeconds":600.4,"exit":0,"machine":"BUILDER-2","legs":[{"name":"Platform.Build","verdict":"pass","seconds":35}]}"""
        """{"at":"2026-10-27T11:00:00Z","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":1700.2,"exit":0,"machine":"BUILDER-1","legs":[{"name":"Platform","verdict":"pass","seconds":910},{"name":"Platform.Build","verdict":"pass","seconds":45}]}"""
        ""
    ]

/// The commit the fixtures stamp a fold at.
let private commit = "0123456789abcdef0123456789abcdef01234567"

/// The record's `_` note, as `GateTimings --record` writes it.
let private note =
    "GENERATED by `dotnet run --project Build.fsproj -- GateTimings --record` from the gate's admission journal (<common git dir>/fuaran-gate/verify-runs.jsonl); do not edit by hand. Seconds. sections: one per machine, keyed by its hashed label (the first 8 hex digits of the SHA-256 of the upper-cased host name, never a host name); a --record folds only the folding machine's runs and rewrites only its section, keeping every other as it was, and drops a section whose until is more than 60 days before the newest section's. machines lists the sections' labels. primary names the section the top-level since, until, runs, foldedAt, lanes and rows copy: the one with the most green full-lane runs, then the newest until, then the ordinally first label. A reader on a machine reads its own section, else the primary. In a section: lanes per lane over its green VerifyAll runs; median and p90 are the wall clock, wallSeconds from startedAt to endedAt: the admission wait and every leg, from the launcher's stamp when it set TOOLUP_VERIFY_STARTED_AT (then restore, format check and solution build too), else from the VerifyAll process's start; a planner reads these, since a landing waits that long. They fold only the runs whose journal line records a wall clock, and runs counts those; body holds the median and p90 of elapsedSeconds, the run under the gate, over every green run, which is what the rows sum to, and its runs counts those. A lane without body has no run recording a wall clock: its median and p90 are the body, and runs counts its green runs. rows: median of each row over the green full-lane runs, which is the Budget the gate's stale-holder bound sums. The window is the given width ending at the machine's newest recorded run; foldedAt is the commit that section was folded at. A re-fold that changes nothing but foldedAt leaves the file as it is. Gate-inert: listed in gate-reads.json's notRead."

/// A section's members at `indent`, as the record writes them.
let private sectionLines
    (indent: string)
    (window: string list)
    (lanes: string list)
    (rows: string list)
    (last: bool)
    : string list =
    let inner = indent + "  "

    let block (name: string) (entries: string list) (closing: string) : string list = [
        sprintf "%s\"%s\": {" indent name
        yield!
            entries
            |> List.mapi (fun i e -> inner + e + (if i = entries.Length - 1 then "" else ","))
        indent + closing
    ]

    [
        yield! window |> List.map (fun l -> indent + l)
        yield! block "lanes" lanes "},"
        yield! block "rows" rows (if last then "}" else "},")
    ]

/// A record of one or more sections, the first named the primary.
let private recordOf (primary: string) (sections: (string * string list * string list * string list) list) =
    let _, window, lanes, rows =
        sections |> List.find (fun (label, _, _, _) -> label = primary)

    String.concat "\n" [
        "{"
        "  \"kind\": \"gateTimings\","
        sprintf "  \"_\": \"%s\"," note
        sprintf "  \"primary\": \"%s\"," primary
        sprintf
            "  \"machines\": [%s],"
            (sections |> List.map (fun (l, _, _, _) -> "\"" + l + "\"") |> String.concat ", ")
        yield! sectionLines "  " window lanes rows false
        "  \"sections\": {"
        yield!
            sections
            |> List.mapi (fun i (label, window, lanes, rows) -> [
                sprintf "    \"%s\": {" label
                yield! sectionLines "      " window lanes rows true
                (if i = sections.Length - 1 then "    }" else "    },")
            ])
            |> List.concat
        "  }"
        "}"
        ""
    ]

/// The window `journal` folds to for BUILDER-1 over seven days, stamped.
let private journalWindow = [
    "\"since\": \"2026-10-20T11:00:00Z\","
    "\"until\": \"2026-10-27T11:00:00Z\","
    "\"runs\": 3,"
    sprintf "\"foldedAt\": \"%s\"," commit
]

let private journalRows = [
    "\"Platform\": { \"median\": 905.0, \"runs\": 2 }"
    "\"Platform.Build\": { \"median\": 42.5, \"runs\": 2 }"
]

/// The record `journal` folds to on BUILDER-1 (label ce057696) over seven
/// days, stamped at `commit`: one section, BUILDER-1's; the BUILDER-2 run
/// is left out, and BUILDER-1's fast run failed a leg, so it has no lane.
let private expectedRecord =
    recordOf "ce057696" [
        "ce057696", journalWindow, [ "\"full\": { \"median\": 1650.1, \"p90\": 1700.2, \"runs\": 2 }" ], journalRows
    ]

/// The same journal with the wall clock the gate now records: the two
/// older lines of the full lane and the first fast line keep the old shape,
/// the newest full line and the second fast line carry `startedAt`,
/// `endedAt` and `wallSeconds`. On BUILDER-1 the full lane folds its wall
/// over the one line that records it and its body over both, and says so
/// in its two counts; the pure lane's run records none; the fast line that
/// records a wall clock is BUILDER-2's, left out.
let private mixedJournal =
    String.concat "\n" [
        """{"at":"2026-10-20T12:00:00Z","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":1600,"exit":0,"legs":[{"name":"Platform","verdict":"pass","seconds":900},{"name":"Platform.Build","verdict":"pass","seconds":40}]}"""
        """{"at":"2026-10-27T09:00:00Z","target":"VerifyAll","lane":"fast","admission":"acquired","waitedSeconds":0,"elapsedSeconds":700,"exit":0,"legs":[{"name":"Platform.Build","verdict":"fail","seconds":30}]}"""
        """{"at":"2026-10-27T10:00:00Z","startedAt":"2026-10-27T09:49:00Z","endedAt":"2026-10-27T10:00:00Z","target":"VerifyAll","lane":"fast","admission":"acquired","waitedSeconds":12,"elapsedSeconds":600.4,"wallSeconds":660,"exit":0,"machine":"BUILDER-2","legs":[{"name":"Platform.Build","verdict":"pass","seconds":35}]}"""
        """{"at":"2026-10-27T10:30:00Z","target":"VerifyAll","lane":"pure","admission":"acquired","waitedSeconds":0,"elapsedSeconds":40,"exit":0,"machine":"BUILDER-1","legs":[]}"""
        """{"at":"2026-10-27T11:00:00Z","startedAt":"2026-10-27T10:28:00Z","endedAt":"2026-10-27T11:00:00Z","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":1700.2,"wallSeconds":1920.5,"exit":0,"machine":"BUILDER-1","legs":[{"name":"Platform","verdict":"pass","seconds":910},{"name":"Platform.Build","verdict":"pass","seconds":45}]}"""
        ""
    ]

/// The record `mixedJournal` folds to on BUILDER-1 over seven days.
let private expectedMixedRecord =
    recordOf "ce057696" [
        "ce057696",
        journalWindow |> List.map (fun l -> l.Replace("\"runs\": 3,", "\"runs\": 4,")),
        [
            "\"full\": { \"median\": 1920.5, \"p90\": 1920.5, \"runs\": 1, \"body\": { \"median\": 1650.1, \"p90\": 1700.2, \"runs\": 2 } }"
            "\"pure\": { \"median\": 40.0, \"p90\": 40.0, \"runs\": 1 }"
        ],
        journalRows
    ]

/// A one-run journal of `machine`: a green full-lane run ending at `at`,
/// its body `seconds` long and its Platform.Build leg `build` seconds.
let private oneRun (machine: string) (at: string) (seconds: float) (build: float) =
    sprintf
        """{"at":"%s","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":%g,"exit":0,"machine":"%s","legs":[{"name":"Platform.Build","verdict":"pass","seconds":%g}]}"""
        at
        seconds
        machine
        build

/// The fold of `journal` on `machine`, or a failed test.
let private foldOn (machine: string) (rowNames: string list) (journal: string) =
    match Runs.fold machine rowNames (TimeSpan.FromDays 7.) (fst (Runs.parse journal)) with
    | Ok f -> f
    | Error why -> failtestf "the journal holds runs of %s: %s" machine why

/// `GateTimings --record` on `machine` over `journal`, onto `existing`,
/// with the commit stubbed per machine so a test can compare bytes.
let private recordOn (machine: string) (journal: string) (existing: string option) =
    let f = foldOn machine [ "Platform.Build"; "Platform" ] journal
    GateManifest.recordFold existing f.Label f.Section (Some("commit-of-" + f.Label))

/// The text of the section `label` inside a record's `sections`.
let private sectionText (label: string) (record: string) =
    let start = record.IndexOf(sprintf "\n    \"%s\": {" label)
    let finish = record.IndexOf("\n    }", start + 1)

    if start < 0 || finish < 0 then
        failtestf "the record has no section %s" label

    record.Substring(start, finish - start)

/// Run `body` through `journalled` against a scratch journal, on the
/// command line `argv` and started at `started`; the result, the one run it
/// journalled and that run's line as written.
let private journalledRunOf
    (argv: string[])
    (started: DateTimeOffset)
    (legs: (string * Verdict * TimeSpan) list)
    (body: unit -> int)
    =
    use scratch = TempDir.create "verify-gate-journal"

    let result =
        try
            Ok(
                journalled
                    (Some scratch.Path)
                    started
                    argv
                    (fun () -> legs)
                    (uniqueName ())
                    None
                    (quick (ResizeArray()))
                    Environment.CurrentDirectory
                    body
            )
        with e ->
            Error e

    let text = IO.File.ReadAllText(Runs.path scratch.Path)
    let runs, skipped = Runs.parse text
    Expect.equal skipped 0 "every journal line is a record"
    result, List.exactlyOne runs, text.TrimEnd('\n')

let private journalledRunFrom = journalledRunOf [| "VerifyAll" |]

let private journalledRun legs body =
    let result, run, _ = journalledRunFrom DateTimeOffset.UtcNow legs body
    result, run

let tests =
    testList "VerifyGate" [
        testList "acquire and release" [
            testCase "a free gate is acquired without waiting, and released"
            <| fun () ->
                let name = uniqueName ()
                let lines = ResizeArray()
                let held = acquire name (quick lines)

                match held.Admission with
                | Admission.Acquired waited -> Expect.equal waited TimeSpan.Zero "a free gate costs no wait"
                | other -> failtestf "expected Acquired, got %A" other

                Expect.isEmpty
                    lines
                    "a free gate prints nothing — the full lane's output must be byte-for-byte what it was"

                held.Release()

                // Released means the NEXT taker gets it without waiting — the
                // property the whole serialisation rests on.
                let again = acquire name (quick lines)

                match again.Admission with
                | Admission.Acquired waited -> Expect.equal waited TimeSpan.Zero "the released gate is free again"
                | other -> failtestf "expected Acquired after release, got %A" other

                again.Release()

            testCase "Release is idempotent"
            <| fun () ->
                let held = acquire (uniqueName ()) (quick (ResizeArray()))
                held.Release()
                held.Release()
        ]

        testList "a held gate" [
            testCase "waits, reports progress, and is acquired when the holder releases within the bound"
            <| fun () ->
                let name = uniqueName ()
                let holder = holdOnAnotherThread name
                let lines = ResizeArray()

                // Release the holder part-way through a generous bound: the
                // waiter must come back `Acquired`, having waited, with the
                // progress it printed meanwhile.
                let releaser =
                    Thread(fun () ->
                        Thread.Sleep 150
                        holder.Release())

                releaser.Start()

                let held =
                    acquire name (options (TimeSpan.FromSeconds 10.) (TimeSpan.FromMilliseconds 50.) lines)

                releaser.Join()

                match held.Admission with
                | Admission.Acquired waited ->
                    Expect.isGreaterThan waited TimeSpan.Zero "the wait was real"

                    Expect.isLessThan
                        waited
                        (TimeSpan.FromSeconds 10.)
                        "and it ended when the holder released, not at the bound"
                | other -> failtestf "expected Acquired after the holder released, got %A" other

                held.Release()

                Expect.isTrue
                    (lines |> Seq.exists (fun l -> l.Contains "another VerifyAll holds it"))
                    "the first line names the wait"

                Expect.isTrue
                    (lines |> Seq.exists (fun l -> l.Contains "the test's own holder"))
                    "the progress line says who holds it — that is what a thirty-minute wait needs to name"

                Expect.isTrue
                    (lines |> Seq.exists (fun l -> l.Contains "acquired after waiting"))
                    "and the acquisition is announced with how long it took"

            testCase "past the bound the holder is treated as stale and the run proceeds unserialised"
            <| fun () ->
                let name = uniqueName ()
                let holder = holdOnAnotherThread name
                let lines = ResizeArray()

                try
                    let held = acquire name (quick lines)

                    match held.Admission with
                    | Admission.PastStaleHolder waited ->
                        Expect.isGreaterThanOrEqual
                            waited
                            (TimeSpan.FromMilliseconds 350.)
                            "the whole bound was waited before giving up on the holder"
                    | other -> failtestf "expected PastStaleHolder, got %A" other

                    held.Release()

                    Expect.isTrue
                        (lines |> Seq.exists (fun l -> l.Contains "STALE" && l.Contains "UNSERIALISED"))
                        "proceeding past the bound is said LOUDLY"

                    // The holder still holds it: proceeding past the bound
                    // took nothing from the holder, which is what makes the
                    // stale verdict safe to be wrong about.
                    let stillHeld = acquire name (quick (ResizeArray()))

                    match stillHeld.Admission with
                    | Admission.PastStaleHolder _ -> ()
                    | other -> failtestf "the original holder should still own the gate, got %A" other

                    stillHeld.Release()
                finally
                    holder.Release()

            testCase "the bound is what decides it — the same holder released in time yields Acquired (falsifier)"
            <| fun () ->
                let name = uniqueName ()
                let holder = holdOnAnotherThread name
                holder.Release()
                let held = acquire name (quick (ResizeArray()))

                match held.Admission with
                | Admission.Acquired _ -> ()
                | other -> failtestf "expected Acquired once the holder had released, got %A" other

                held.Release()

            testCase "a holder that dies without releasing hands the gate over as Recovered"
            <| fun () ->
                let name = uniqueName ()
                let died = new ManualResetEventSlim(false)

                // Take the mutex and let the THREAD end while owning it: the
                // kernel then reports it abandoned to the next waiter, which is
                // exactly what a killed `verify.ps1` looks like from outside.
                let thread =
                    Thread(fun () ->
                        let m = new Mutex(false, name)
                        m.WaitOne() |> ignore
                        died.Set())

                thread.Start()
                died.Wait()
                thread.Join()

                let lines = ResizeArray()

                let held =
                    acquire name (options (TimeSpan.FromSeconds 5.) (TimeSpan.FromMilliseconds 50.) lines)

                match held.Admission with
                | Admission.Recovered _ -> ()
                | Admission.Acquired _ ->
                    // Some hosts release an abandoned named mutex silently
                    // rather than reporting abandonment; the property that
                    // matters — a dead holder cannot wedge the gate — holds
                    // either way.
                    ()
                | other -> failtestf "a dead holder must not wedge the gate; got %A" other

                held.Release()
        ]

        testList "opt-out" [
            testCase "TOOLUP_VERIFY_NO_GATE_MUTEX=1 takes nothing, even while another run holds the gate"
            <| fun () ->
                let name = uniqueName ()
                let holder = holdOnAnotherThread name

                try
                    withOptOut "1" (fun () ->
                        let lines = ResizeArray()
                        let held = acquire name (quick lines)

                        match held.Admission with
                        | Admission.Disabled -> ()
                        | other -> failtestf "expected Disabled, got %A" other

                        Expect.isTrue
                            (lines |> Seq.exists (fun l -> l.Contains OptOutVariable))
                            "the opt-out is announced by the variable's name"

                        held.Release())
                finally
                    holder.Release()

            testCase "absent, empty and 0 all mean gate as normal"
            <| fun () ->
                for value in [ null; ""; "0" ] do
                    withOptOut value (fun () ->
                        Expect.isFalse (optedOut ()) (sprintf "%A must not read as an opt-out" value))

                withOptOut "true" (fun () -> Expect.isTrue (optedOut ()) "any other value opts out")
        ]

        testList "the admission record and GateTimings" [
            testCase "a run round-trips through one JSON line, and the fold reproduces its admission line"
            <| fun () ->
                let run: Runs.Run = {
                    At = DateTimeOffset.Parse("2026-11-02T01:02:03Z", Globalization.CultureInfo.InvariantCulture)
                    Target = "VerifyAll"
                    Lane = "full"
                    Part = None
                    Admission = "acquired"
                    WaitedSeconds = 192.
                    ElapsedSeconds = 1571.5
                    Wall = None
                    Exit = 0
                    Machine = Some "BUILDER-1"
                    Legs = [
                        {
                            Name = "Platform"
                            Verdict = "pass"
                            Cases = Some 10325
                            Seconds = 884.8
                        }
                        {
                            Name = "FuaranPublishedConsumerBuild"
                            Verdict = "pending"
                            Cases = None
                            Seconds = 0.2
                        }
                    ]
                }

                let line = Runs.render run
                Expect.isFalse (line.Contains "\n") "one line per record"
                let parsed, skipped = Runs.parse (line + "\nnot a record\n" + line)
                Expect.equal skipped 1 "a line that is not a record is counted, never fatal"
                Expect.equal parsed [ run; run ] "the record reads back as written"

                let report =
                    Runs.report
                        (DateTimeOffset.Parse("2026-11-03T00:00:00Z", Globalization.CultureInfo.InvariantCulture))
                        None
                        parsed

                Expect.contains
                    report
                    "  2026-11-02 01:02 VerifyAll gate: acquired after waiting 3:12 — full lane, 26:11, exit 0"
                    "the admission line is reproduced from the record"

                Expect.exists
                    report
                    (fun l ->
                        l.Contains "full"
                        && l.Contains "median body 26:11"
                        && not (l.Contains "median wall"))
                    "the lane's median body, and no wall clock from a line that records none"

                Expect.exists report (fun l -> l.Contains "Platform" && l.Contains "median 14:44") "the row's median"

            testCase "the fold's window excludes an older run and says so when nothing is left"
            <| fun () ->
                let at (iso: string) =
                    DateTimeOffset.Parse(iso, Globalization.CultureInfo.InvariantCulture)

                let run t : Runs.Run = {
                    At = at t
                    Target = "VerifyAll"
                    Lane = "pure"
                    Part = None
                    Admission = "acquired"
                    WaitedSeconds = 0.
                    ElapsedSeconds = 40.
                    Wall = None
                    Exit = 0
                    Machine = None
                    Legs = []
                }

                let runs = [ run "2026-10-01T00:00:00Z"; run "2026-11-01T00:00:00Z" ]
                let now = at "2026-11-02T00:00:00Z"
                let week = Some(TimeSpan.FromDays 7.)

                Expect.equal
                    (Runs.report now week runs).Head
                    "GateTimings: 1 recorded run(s)."
                    "the older run is outside the window"

                Expect.equal
                    (Runs.report now (Some(TimeSpan.FromHours 1.)) runs)
                    [ "GateTimings: no recorded runs in the window." ]
                    "an empty window says so"

            testCase "one machine: the fold of a known journal reproduces the record byte for byte"
            <| fun () ->
                let folded = foldOn "BUILDER-1" [ "Platform.Build"; "Platform" ] journal
                Expect.equal folded.Label "ce057696" "the section is keyed by the folding machine's label"
                Expect.equal folded.Ignored 1 "BUILDER-2's run is left out and counted"

                let recorded =
                    GateManifest.recordFold None folded.Label folded.Section (Some commit)

                Expect.equal recorded.Text expectedRecord "the record, byte for byte"
                Expect.isFalse recorded.Unchanged "a first record is written"

                match GateManifest.parseTimings expectedRecord with
                | Ok parsed ->
                    Expect.equal parsed recorded.Record "the record reads back as written"

                    Expect.equal
                        parsed.Sections
                        [
                            "ce057696",
                            {
                                folded.Section with
                                    FoldedAt = Some commit
                            }
                        ]
                        "a re-fold differs only in the folding commit"

                    Expect.equal (GateManifest.renderTimings parsed) expectedRecord "render(parse(record)) = record"
                | Error why -> failtestf "the record parses: %s" why

            testCase
                "the window is the given width ending at the machine's newest run, so the oldest run falls out of a narrow fold"
            <| fun () ->
                match
                    Runs.fold
                        "BUILDER-1"
                        [ "Platform.Build"; "Platform" ]
                        (TimeSpan.FromHours 3.)
                        (fst (Runs.parse journal))
                with
                | Ok f ->
                    Expect.equal
                        f.Section.Runs
                        2
                        "the run of 2026-10-20 is outside three hours, BUILDER-2's is not BUILDER-1's"

                    Expect.equal f.Ignored 1 "and BUILDER-2's run is counted as left out"

                    Expect.equal
                        (GateManifest.machineLabel "builder-1")
                        "ce057696"
                        "the label folds case and is SHA-256's first eight hex digits"

                    Expect.equal f.Label (GateManifest.machineLabel "BUILDER-1") "the section's key is the label"
                | Error why -> failtestf "the window holds runs: %s" why

            testCase "a journal with no runs of this machine writes nothing and says so"
            <| fun () ->
                Expect.stringContains
                    (match Runs.fold "BUILDER-1" [ "Platform.Build" ] (TimeSpan.FromDays 7.) [] with
                     | Error why -> why
                     | Ok f -> failtestf "an empty journal folds to nothing, got %A" f)
                    "no runs"
                    "it says so"

                let others =
                    String.concat "\n" [
                        oneRun "BUILDER-A" "2026-10-27T11:00:00Z" 1700. 45.
                        oneRun "BUILDER-B" "2026-10-27T12:00:00Z" 1700. 45.
                    ]

                match Runs.fold "BUILDER-3" [ "Platform.Build" ] (TimeSpan.FromDays 7.) (fst (Runs.parse others)) with
                | Error why ->
                    Expect.stringContains why "no runs of this machine" "a journal of other machines' runs says so"
                    Expect.stringContains why "2 run(s) of other machines" "and counts what it left out"
                | Ok f -> failtestf "another machine's journal folds to nothing here, got %A" f

            testCase "a green run is exit 0 with no failed leg, whatever the exit line says"
            <| fun () ->
                let runs, _ = Runs.parse journal
                Expect.equal (runs |> List.filter Runs.green |> List.length) 3 "the run with a failed leg is not green"

            testCase "the manifest reads a derived Budget from the chosen section and falls back to the seed"
            <| fun () ->
                let rows = GateManifest.rows GateManifest.unbound

                let row name =
                    rows |> List.find (fun r -> r.Name = name)

                let section =
                    match GateManifest.parseTimings expectedRecord with
                    | Ok t -> GateManifest.chooseSection "ce057696" t |> Option.map _.Section
                    | Error why -> failtestf "the record parses: %s" why

                Expect.equal
                    (GateManifest.budgetSource section (row "Platform"))
                    (GateManifest.BudgetSource.Measured(TimeSpan.FromSeconds 905., 2))
                    "a measured row reads the section's median"

                let derived = GateManifest.withRecordedBudgets section rows

                let derivedRow name =
                    derived |> List.find (fun r -> r.Name = name)

                Expect.equal (derivedRow "Platform").Budget (Some(TimeSpan.FromSeconds 905.)) "the derived budget"

                Expect.equal
                    (GateManifest.budgetSource section (row "Samples"))
                    (GateManifest.BudgetSource.Seed(TimeSpan.FromMinutes 10.))
                    "a row the section does not measure keeps its seed, marked so"

                Expect.equal (derivedRow "Samples").Budget (row "Samples").Budget "and its budget is the seed"

                Expect.equal
                    (GateManifest.budgetSource section (row "Forms"))
                    GateManifest.BudgetSource.Unbudgeted
                    "neither measured nor seeded"

                Expect.equal (derivedRow "Forms").Budget None "carries no budget rather than a guess"
        ]

        testList "the record's sections" [
            testCase "two machines: each fold writes its own section and keeps the other's byte for byte"
            <| fun () ->
                let a = oneRun "BUILDER-A" "2026-10-27T11:00:00Z" 1700. 45.
                let b = oneRun "BUILDER-B" "2026-10-28T09:00:00Z" 1500. 40.

                let labelA, labelB =
                    GateManifest.machineLabel "BUILDER-A", GateManifest.machineLabel "BUILDER-B"

                let first = recordOn "BUILDER-A" a None
                let second = recordOn "BUILDER-B" b (Some first.Text)

                Expect.equal
                    (second.Record.Sections |> List.map fst)
                    (List.sort [ labelA; labelB ])
                    "both machines' sections coexist"

                Expect.equal
                    (sectionText labelA second.Text)
                    (sectionText labelA first.Text)
                    "B's fold leaves A's section byte for byte"

                Expect.stringContains
                    second.Text
                    (sprintf
                        "\"machines\": [%s],"
                        (List.sort [ labelA; labelB ]
                         |> List.map (sprintf "\"%s\"")
                         |> String.concat ", "))
                    "machines lists the sections' labels"

                let again =
                    recordOn
                        "BUILDER-A"
                        (a + "\n" + oneRun "BUILDER-A" "2026-10-29T09:00:00Z" 1800. 50.)
                        (Some second.Text)

                Expect.equal
                    (sectionText labelB again.Text)
                    (sectionText labelB second.Text)
                    "A's re-fold changes only A's section"

                Expect.notEqual (sectionText labelA again.Text) (sectionText labelA second.Text) "and does change A's"

                match GateManifest.parseTimings second.Text with
                | Ok parsed ->
                    Expect.equal
                        (GateManifest.renderTimings parsed)
                        second.Text
                        "render(parse(record)) = record, two sections"
                | Error why -> failtestf "the two-section record parses: %s" why

            testCase "the primary has the most green full-lane runs, then the newest until, then the first label"
            <| fun () ->
                let a = oneRun "BUILDER-A" "2026-10-27T11:00:00Z" 1700. 45.

                let b =
                    String.concat "\n" [
                        oneRun "BUILDER-B" "2026-10-20T09:00:00Z" 1500. 40.
                        oneRun "BUILDER-B" "2026-10-21T09:00:00Z" 1500. 40.
                    ]

                let labelA, labelB =
                    GateManifest.machineLabel "BUILDER-A", GateManifest.machineLabel "BUILDER-B"

                let both = recordOn "BUILDER-B" b (Some (recordOn "BUILDER-A" a None).Text)

                Expect.equal
                    (GateManifest.primarySection both.Record |> Option.map fst)
                    (Some labelB)
                    "B's two green full runs beat A's one, though A's window is newer"

                Expect.stringContains both.Text (sprintf "\"primary\": \"%s\"," labelB) "and the record names it"

                let b1 = oneRun "BUILDER-B" "2026-10-21T09:00:00Z" 1500. 40.
                let tied = recordOn "BUILDER-B" b1 (Some (recordOn "BUILDER-A" a None).Text)

                Expect.equal
                    (GateManifest.primarySection tied.Record |> Option.map fst)
                    (Some labelA)
                    "on a tie of runs the newer until wins"

                let sameA = oneRun "BUILDER-A" "2026-10-21T09:00:00Z" 1700. 45.
                let level = recordOn "BUILDER-B" b1 (Some (recordOn "BUILDER-A" sameA None).Text)

                Expect.equal
                    (GateManifest.primarySection level.Record |> Option.map fst)
                    (Some(min labelA labelB))
                    "on a tie of both the ordinally first label wins"

                match GateManifest.parseTimings both.Text with
                | Ok t ->
                    let primary = t.Sections |> List.find (fun (l, _) -> l = labelB) |> snd

                    Expect.stringContains
                        both.Text
                        (sprintf "  \"until\": \"2026-10-21T09:00:00Z\",\n  \"runs\": %d," primary.Runs)
                        "the top level copies the primary"
                | Error why -> failtestf "the record parses: %s" why

            testCase "A then B and B then A write the same bytes"
            <| fun () ->
                let a =
                    String.concat "\n" [
                        oneRun "BUILDER-A" "2026-10-27T11:00:00Z" 1700. 45.
                        oneRun "BUILDER-B" "2026-10-27T12:00:00Z" 9999. 99.
                    ]

                let b = oneRun "BUILDER-B" "2026-10-28T09:00:00Z" 1500. 40.
                let ab = recordOn "BUILDER-B" b (Some (recordOn "BUILDER-A" a None).Text)
                let ba = recordOn "BUILDER-A" a (Some (recordOn "BUILDER-B" b None).Text)
                Expect.equal ab.Text ba.Text "the order of the folds does not move the record"

                Expect.isFalse (ab.Text.Contains "9999") "a line of another machine in A's journal reaches no section"

            testCase "a section that ended more than 60 days before the newest is dropped, and said so"
            <| fun () ->
                let labelA, labelB =
                    GateManifest.machineLabel "BUILDER-A", GateManifest.machineLabel "BUILDER-B"

                let old = oneRun "BUILDER-A" "2026-08-01T00:00:00Z" 1700. 45.
                let fresh = oneRun "BUILDER-B" "2026-10-01T00:00:01Z" 1500. 40.
                let first = recordOn "BUILDER-A" old None
                let second = recordOn "BUILDER-B" fresh (Some first.Text)

                Expect.equal
                    second.Dropped
                    [
                        labelA, DateTimeOffset.Parse("2026-08-01T00:00:00Z", Globalization.CultureInfo.InvariantCulture)
                    ]
                    "A's section is dropped, named with when it ended"

                Expect.equal (second.Record.Sections |> List.map fst) [ labelB ] "and only B's is left"
                Expect.isFalse (second.Text.Contains labelA) "A's label is gone from the text"

                let within = oneRun "BUILDER-B" "2026-09-30T00:00:00Z" 1500. 40.
                let kept = recordOn "BUILDER-B" within (Some first.Text)
                Expect.isEmpty kept.Dropped "sixty days apart is kept"
                Expect.equal kept.Record.Sections.Length 2 "both sections stay"

                let reversed =
                    recordOn "BUILDER-A" old (Some (recordOn "BUILDER-B" fresh None).Text)

                Expect.equal reversed.Text second.Text "the age-out reads the newest until, not the fold order"

                Expect.equal
                    reversed.Dropped
                    [
                        labelA, DateTimeOffset.Parse("2026-08-01T00:00:00Z", Globalization.CultureInfo.InvariantCulture)
                    ]
                    "and says so either way"

            testCase "a second --record over the same journal is a no-op; a record whose text moved is rewritten"
            <| fun () ->
                let folded = foldOn "BUILDER-1" [ "Platform.Build"; "Platform" ] journal

                let again =
                    GateManifest.recordFold (Some expectedRecord) folded.Label folded.Section (Some "another-commit")

                Expect.isTrue again.Unchanged "the committed record holds this fold"
                Expect.equal again.Text expectedRecord "and keeps the commit it was folded at"

                let withB =
                    recordOn "BUILDER-B" (oneRun "BUILDER-B" "2026-10-28T09:00:00Z" 1500. 40.) (Some expectedRecord)

                Expect.isTrue
                    (GateManifest.recordFold (Some withB.Text) folded.Label folded.Section (Some "another-commit"))
                        .Unchanged
                    "a re-fold beside another machine's section is a no-op too"

                for moved, why in
                    [
                        expectedRecord.Replace("rows: median of each row", "rows: each row"),
                        "a record whose note is not the current one is rewritten, though its figures did not move"
                        expectedRecord.Replace("\"median\": 905.0", "\"median\": 906.0"),
                        "a record whose figures moved is rewritten"
                    ] do
                    Expect.isFalse
                        (GateManifest.recordFold (Some moved) folded.Label folded.Section (Some commit)).Unchanged
                        why

                let garbage =
                    GateManifest.recordFold (Some "not a record") folded.Label folded.Section (Some commit)

                Expect.isFalse garbage.Unchanged "text that is not a record is rewritten"
                Expect.isSome garbage.Discarded "and the fold says it kept nothing of it"
                Expect.equal garbage.Text expectedRecord "a record of this machine's fold alone"

            testCase
                "a record written before sections reads as its one machine's section; one that folded several does not"
            <| fun () ->
                let legacy =
                    String.concat "\n" [
                        "{"
                        "  \"kind\": \"gateTimings\","
                        "  \"_\": \"an older note\","
                        "  \"since\": \"2026-10-20T11:00:00Z\","
                        "  \"until\": \"2026-10-27T11:00:00Z\","
                        "  \"runs\": 3,"
                        "  \"machines\": [\"ce057696\"],"
                        sprintf "  \"foldedAt\": \"%s\"," commit
                        "  \"lanes\": {"
                        "    \"full\": { \"median\": 1650.1, \"p90\": 1700.2, \"runs\": 2 }"
                        "  },"
                        "  \"rows\": {"
                        "    \"Platform\": { \"median\": 905.0, \"runs\": 2 },"
                        "    \"Platform.Build\": { \"median\": 42.5, \"runs\": 2 }"
                        "  }"
                        "}"
                        ""
                    ]

                match GateManifest.parseTimings legacy with
                | Ok t ->
                    Expect.equal (t.Sections |> List.map fst) [ "ce057696" ] "one section, keyed by its sole label"
                    Expect.equal (GateManifest.renderTimings t) expectedRecord "it re-renders in the new shape"
                | Error why -> failtestf "a one-machine record of the older shape parses: %s" why

                let folded = foldOn "BUILDER-1" [ "Platform.Build"; "Platform" ] journal

                let rerecorded =
                    GateManifest.recordFold (Some legacy) folded.Label folded.Section (Some "later")

                Expect.isFalse rerecorded.Unchanged "the older shape is rewritten"

                Expect.equal
                    rerecorded.Text
                    (expectedRecord.Replace(commit, "later"))
                    "into its own section, stamped at the commit that rewrote it"

                let bodyOf1213 =
                    legacy.Replace(
                        "\"full\": { \"median\": 1650.1, \"p90\": 1700.2, \"runs\": 2 }",
                        "\"full\": { \"median\": 1920.5, \"p90\": 1920.5, \"runs\": 2, \"body\": { \"median\": 1650.1, \"p90\": 1700.2 } }"
                    )

                match GateManifest.parseTimings bodyOf1213 with
                | Ok t ->
                    let _, lane = (snd t.Sections.Head).Lanes.Head

                    Expect.equal
                        (lane.Body |> Option.map _.Runs)
                        (Some 2)
                        "a body without its own count folded the lane's runs"
                | Error why -> failtestf "a record with a count-less body parses: %s" why

                for machines, count in [ "[\"ce057696\", \"6e376cf2\"]", 2; "[]", 0 ] do
                    match GateManifest.parseTimings (legacy.Replace("[\"ce057696\"]", machines)) with
                    | Error why ->
                        Expect.stringContains
                            why
                            (sprintf "%d machines' runs" count)
                            "it says it cannot attribute the window"
                    | Ok t -> failtestf "a record folding %d machines is no one section, got %A" count t

                    let replaced =
                        GateManifest.recordFold
                            (Some(legacy.Replace("[\"ce057696\"]", machines)))
                            folded.Label
                            folded.Section
                            (Some commit)

                    Expect.isSome replaced.Discarded "a re-record keeps nothing it cannot attribute"
                    Expect.equal replaced.Text expectedRecord "only the folding machine's section"

            testCase "a reader chooses its own machine's section, else the primary"
            <| fun () ->
                let labelA, labelB =
                    GateManifest.machineLabel "BUILDER-A", GateManifest.machineLabel "BUILDER-B"

                let b =
                    String.concat "\n" [
                        oneRun "BUILDER-B" "2026-10-20T09:00:00Z" 1500. 40.
                        oneRun "BUILDER-B" "2026-10-21T09:00:00Z" 1500. 40.
                    ]

                let record =
                    (recordOn
                        "BUILDER-B"
                        b
                        (Some (recordOn "BUILDER-A" (oneRun "BUILDER-A" "2026-10-27T11:00:00Z" 1700. 45.) None).Text))
                        .Record

                let chosen label =
                    GateManifest.chooseSection label record |> Option.map (fun c -> c.Label, c.Own)

                Expect.equal (chosen labelA) (Some(labelA, true)) "A reads its own section"
                Expect.equal (chosen labelB) (Some(labelB, true)) "B reads its own"
                Expect.equal (chosen "00000000") (Some(labelB, false)) "a machine with none reads the primary"

                let build label =
                    GateManifest.withRecordedBudgets
                        (GateManifest.chooseSection label record |> Option.map _.Section)
                        (GateManifest.rows GateManifest.unbound)
                    |> List.find (fun r -> r.Name = "Platform.Build")
                    |> _.Budget

                Expect.equal (build labelA) (Some(TimeSpan.FromSeconds 45.)) "A's budget is A's median"
                Expect.equal (build "00000000") (Some(TimeSpan.FromSeconds 40.)) "a CI runner's is the primary's"

            testCase "each figure says how many runs it covers"
            <| fun () ->
                let folded = foldOn "BUILDER-1" [ "Platform.Build"; "Platform" ] mixedJournal
                Expect.equal folded.Ignored 1 "BUILDER-2's fast run is left out"
                let full = folded.Section.Lanes |> List.find (fun (n, _) -> n = "full") |> snd
                Expect.equal full.Runs 1 "the lane's wall median folds the one run that recorded a wall clock"
                Expect.equal (full.Body |> Option.map _.Runs) (Some 2) "its body folds both green runs"
                let pureLane = folded.Section.Lanes |> List.find (fun (n, _) -> n = "pure") |> snd
                Expect.equal (pureLane.Runs, pureLane.Body) (1, None) "a lane without body counts its green runs once"

            testCase "a subset's run counts for neither the full lane nor a row, sharded or not"
            <| fun () ->
                let whole = oneRun "BUILDER-1" "2026-10-26T09:00:00Z" 1500. 40.

                let part (fields: string) =
                    (oneRun "BUILDER-1" "2026-10-27T09:00:00Z" 60. 5.).Replace("\"lane\":", fields + "\"lane\":")

                let subset = part "\"subset\":\"platform\","
                let shard = part "\"subset\":\"platform\",\"shard\":\"1/3\","

                let folded =
                    foldOn "BUILDER-1" [ "Platform.Build" ] (String.concat "\n" [ whole; subset; shard ])

                Expect.equal
                    (folded.Section.Lanes |> List.map (fun (lane, t) -> lane, t.Median, t.Runs))
                    [ "full", 1500., 1 ]
                    "the lane folds the whole run alone"

                Expect.equal
                    (folded.Section.Rows |> List.map (fun (row, t) -> row, t.Median, t.Runs))
                    [ "Platform.Build", 40., 1 ]
                    "and so does the row"

            testCase "the gate journals the subset and shard its command line asks for, and the report keeps them apart"
            <| fun () ->
                let journalled argv =
                    let _, run, _ =
                        journalledRunOf (Array.append [| "VerifyAll" |] argv) DateTimeOffset.UtcNow [] (fun () -> 0)

                    run

                let whole = journalled [||]
                let subset = journalled [| "--subset"; "platform" |]
                let shard = journalled [| "--subset"; "platform"; "--shard"; "1/3" |]

                Expect.equal
                    ([ whole; subset; shard; journalled [| "--subset"; " " |] ] |> List.map _.Part)
                    [
                        None
                        Some { Subset = "platform"; Shard = None }
                        Some {
                            Subset = "platform"
                            Shard = Some "1/3"
                        }
                        None
                    ]
                    "each line says what part of its lane ran, and a blank subset is the whole lane"

                let report = Runs.report DateTimeOffset.UtcNow None [ whole; subset; shard ]

                for label in
                    [
                        whole.Lane
                        whole.Lane + " (subset platform)"
                        whole.Lane + " (subset platform, shard 1/3)"
                    ] do
                    Expect.exists
                        report
                        (fun l -> l.StartsWith("  " + label) && l.Contains " 1 run(s), 1 green")
                        (sprintf "%s is a lane of its own" label)

            testCase "a leg journalled under a renamed row's old name folds under its current name"
            <| fun () ->
                let run (at: string) (name: string) (seconds: float) =
                    sprintf
                        """{"at":"%s","target":"VerifyAll","lane":"full","admission":"acquired","waitedSeconds":0,"elapsedSeconds":1500,"exit":0,"machine":"BUILDER-1","legs":[{"name":"%s","verdict":"pass","seconds":%g}]}"""
                        at
                        name
                        seconds

                let journal =
                    String.concat "\n" [
                        run "2026-10-26T09:00:00Z" "Build" 40.
                        run "2026-10-27T09:00:00Z" "Platform.Build" 50.
                    ]

                let folded = foldOn "BUILDER-1" [ "Platform.Build" ] journal

                Expect.equal
                    folded.Section.Rows
                    [
                        "Platform.Build",
                        {
                            GateManifest.RowTiming.Median = 45.
                            Runs = 2
                        }
                    ]
                    "both runs count under the current name, and the old name is no row"

            testCase "a record section holding a renamed row's old name reads it under the current name"
            <| fun () ->
                let section rows : GateManifest.TimingsSection = {
                    Since = DateTimeOffset.Parse "2026-10-20T11:00:00Z"
                    Until = DateTimeOffset.Parse "2026-10-27T11:00:00Z"
                    Runs = 2
                    Lanes = []
                    Rows = rows
                    FoldedAt = None
                }

                let reread rows =
                    match
                        GateManifest.parseTimings (
                            GateManifest.renderTimings {
                                Sections = [ "ce057696", section rows ]
                            }
                        )
                    with
                    | Ok t -> (snd t.Sections.Head).Rows |> List.sortBy fst
                    | Error why -> failtestf "the record does not read back: %s" why

                let timing median : GateManifest.RowTiming = { Median = median; Runs = 2 }

                Expect.equal
                    (reread [ "Build", timing 40.; "Platform", timing 900. ])
                    [ "Platform", timing 900.; "Platform.Build", timing 40. ]
                    "the old name reads as the current one"

                Expect.equal
                    (reread [ "Build", timing 40.; "Platform.Build", timing 50. ])
                    [ "Platform.Build", timing 50. ]
                    "where both are held, the current name's figure is kept"
        ]

        testList "the wall clock beside the body" [
            testCase
                "every line the gate writes carries startedAt, endedAt and wallSeconds, and wall is never below body"
            <| fun () ->
                let bodies: (string * (unit -> int)) list = [
                    "green",
                    (fun () ->
                        Thread.Sleep 120
                        0)
                    "red", (fun () -> 1)
                    "thrown", (fun () -> failwith "red")
                ]

                for label, body in bodies do
                    let _, run, line = journalledRunFrom DateTimeOffset.UtcNow [] body
                    use doc = Text.Json.JsonDocument.Parse line
                    let r = doc.RootElement

                    for field in [ "at"; "startedAt"; "endedAt"; "wallSeconds"; "elapsedSeconds" ] do
                        Expect.isTrue (fst (r.TryGetProperty field)) (sprintf "a %s run's line carries %s" label field)

                    Expect.equal
                        (r.GetProperty("at").GetString())
                        (r.GetProperty("endedAt").GetString())
                        (sprintf "a %s run's at is its endedAt" label)

                    match run.Wall with
                    | Some wall ->
                        Expect.isGreaterThanOrEqual
                            wall.Seconds
                            run.ElapsedSeconds
                            (sprintf "a %s run's wallSeconds is at least its elapsedSeconds" label)

                        Expect.isLessThanOrEqual wall.StartedAt run.At (sprintf "a %s run starts before it ends" label)
                    | None -> failtestf "a %s run's line reads back with no wall clock" label

            testCase "the wall clock runs from the given start, so it holds what came before admission"
            <| fun () ->
                let started = DateTimeOffset.UtcNow - TimeSpan.FromSeconds 30.
                let _, run, _ = journalledRunFrom started [] (fun () -> 0)

                match run.Wall with
                | Some wall ->
                    Expect.isGreaterThanOrEqual wall.Seconds 30. "the thirty seconds before the call are the run's"
                    Expect.isLessThan run.ElapsedSeconds 30. "and are not the body's"
                | None -> failtest "the line records a wall clock"

            testCase "a start later than the call is read as the call, never as a negative wall clock"
            <| fun () ->
                let _, run, _ =
                    journalledRunFrom (DateTimeOffset.UtcNow + TimeSpan.FromHours 1.) [] (fun () -> 0)

                match run.Wall with
                | Some wall ->
                    Expect.isGreaterThanOrEqual wall.Seconds run.ElapsedSeconds "the wall still holds the body"
                    Expect.isLessThan wall.Seconds 60. "and not the hour that had not happened"
                | None -> failtest "the line records a wall clock"

            testCase "a launcher's stamp is the start only when it is an instant at most an hour before the process"
            <| fun () ->
                let processStart =
                    DateTimeOffset.Parse("2026-11-02T10:00:00Z", Globalization.CultureInfo.InvariantCulture)

                Expect.equal
                    (startedAt "2026-11-02T09:56:40Z" processStart)
                    (processStart - TimeSpan.FromSeconds 200.)
                    "a launcher that started 200 s earlier is the start"

                Expect.equal
                    (startedAt "2026-11-02T09:56:40.0000000+00:00" processStart)
                    (processStart - TimeSpan.FromSeconds 200.)
                    "PowerShell's round-trip form reads the same"

                for stamp in [ null; ""; "soon"; "2026-11-02T10:00:01Z"; "2026-11-02T08:59:59Z" ] do
                    Expect.equal
                        (startedAt stamp processStart)
                        processStart
                        (sprintf "%A is not this run's start; the process's start stands" stamp)

            testCase "a line of either shape renders back to itself"
            <| fun () ->
                let lines =
                    mixedJournal.Split('\n') |> Array.filter (fun l -> l <> "") |> List.ofArray

                let runs, skipped = Runs.parse mixedJournal
                Expect.equal skipped 0 "every line is a record"
                Expect.equal (runs |> List.map Runs.render) lines "render(parse(line)) = line, old shape and new"

                Expect.equal
                    (runs |> List.map (fun r -> r.Wall |> Option.map _.Seconds))
                    [ None; None; Some 660.; None; Some 1920.5 ]
                    "an older line reads no wall clock, never zero"

                Expect.equal
                    (runs |> List.map (fun r -> r.Wall |> Option.map _.StartedAt))
                    [
                        None
                        None
                        Some(DateTimeOffset.Parse("2026-10-27T09:49:00Z", Globalization.CultureInfo.InvariantCulture))
                        None
                        Some(DateTimeOffset.Parse("2026-10-27T10:28:00Z", Globalization.CultureInfo.InvariantCulture))
                    ]
                    "and a newer line reads its own start"

            testCase "a journal mixing old and new lines folds to one section, whatever the order of its lines"
            <| fun () ->
                let foldOf (text: string) =
                    let f = foldOn "BUILDER-1" [ "Platform.Build"; "Platform" ] text
                    GateManifest.recordFold None f.Label f.Section (Some commit)

                let folded = foldOf mixedJournal
                Expect.equal folded.Text expectedMixedRecord "the record, byte for byte"

                let reversed =
                    mixedJournal.Split('\n')
                    |> Array.filter (fun l -> l <> "")
                    |> Array.rev
                    |> String.concat "\n"

                Expect.equal (foldOf reversed).Text folded.Text "the order of the lines does not move the fold"

                match GateManifest.parseTimings expectedMixedRecord with
                | Ok parsed ->
                    Expect.equal parsed folded.Record "the record reads back as written"

                    Expect.equal
                        (GateManifest.renderTimings parsed)
                        expectedMixedRecord
                        "render(parse(record)) = record, with body"
                | Error why -> failtestf "the record parses: %s" why

                Expect.equal
                    (snd folded.Record.Sections.Head).Until
                    (DateTimeOffset.Parse("2026-10-27T11:00:00Z", Globalization.CultureInfo.InvariantCulture))
                    "until is the machine's newest run's endedAt"

            testCase "a lane's wall clock is never summed into a row budget"
            <| fun () ->
                let rows = GateManifest.rows GateManifest.unbound

                let section =
                    match GateManifest.parseTimings expectedMixedRecord with
                    | Ok t -> snd t.Sections.Head
                    | Error why -> failtestf "the record parses: %s" why

                let inflated = {
                    section with
                        Lanes =
                            section.Lanes
                            |> List.map (fun (name, lane) -> name, { lane with Median = 1e6; P90 = 1e6 })
                }

                let budgets s =
                    GateManifest.withRecordedBudgets (Some s) rows
                    |> List.map (fun r -> r.Name, r.Budget)

                Expect.equal (budgets inflated) (budgets section) "the lanes' wall figures move no row's budget"

                let derived = GateManifest.withRecordedBudgets (Some section) rows

                Expect.equal
                    (derived |> List.find (fun r -> r.Name = "Platform")).Budget
                    (Some(TimeSpan.FromSeconds 905.))
                    "a measured row's budget is its body median"

                Expect.equal
                    (GateManifest.fullBudget (GateManifest.withRecordedBudgets (Some inflated) rows))
                    (GateManifest.fullBudget derived)
                    "and the stale-holder bound sums the same rows"
        ]

        testList "configuration" [
            testCase "the wait bound is read in whole minutes and a bad value falls back to the default, never to zero"
            <| fun () ->
                let fallback = TimeSpan.FromMinutes 42.

                withWaitBound "5" (fun () ->
                    Expect.equal (waitBoundFromEnvironment fallback) (TimeSpan.FromMinutes 5.) "five minutes")

                for bad in [ ""; "0"; "-3"; "soon"; "1.5" ] do
                    withWaitBound bad (fun () ->
                        Expect.equal
                            (waitBoundFromEnvironment fallback)
                            fallback
                            (sprintf "%A is not a bound; the default stands" bad))

            testCase "the gated set is derived: VerifyAll, and the manifest's tree-reading rows over a minute"
            <| fun () ->
                let rows = GateManifest.rows GateManifest.unbound
                let gatedTargets = GateManifest.gatedTargets rows
                Expect.isTrue (Set.contains "VerifyAll" gatedTargets) "VerifyAll takes the gate"

                for row in rows do
                    let budgeted =
                        match row.Kind, row.Budget with
                        | LegKind.Body _, Some b -> b > TimeSpan.FromMinutes 1.
                        | _ -> false

                    let expected = budgeted && List.contains Input.Tree row.Reads

                    Expect.equal
                        (Set.contains (GateManifest.target row) gatedTargets)
                        expected
                        (sprintf "%s is gated exactly when it is a Body reading the tree for over a minute" row.Name)

                Expect.isTrue (Set.contains "VerifyClientTier" gatedTargets) "the ClientTier row's seed admits it"

                Expect.equal
                    (requestedTarget [| "VerifyAll" |])
                    "VerifyAll"
                    "the first non-option argument is the target"

                Expect.equal (requestedTarget [| "--module"; "x" |]) "Run" "no target ⇒ Run, as the SDK runner reads it"

                for target in [ "Run"; "Pack"; "Format"; "VerifyTemplates"; "GateTimings" ] do
                    Expect.isFalse (Set.contains target gatedTargets) (sprintf "%s stays ungated" target)

            testCase "the default bound is twice the full lane's summed budget, never a literal"
            <| fun () ->
                let rows = GateManifest.rows GateManifest.unbound
                let full = GateManifest.fullBudget rows
                Expect.isGreaterThan full TimeSpan.Zero "the full lane carries budgets"
                Expect.equal (defaultWaitBound rows) (full + full) "two lanes: the holder's and one queued ahead"

            testCase "the key folds path spelling the way the host does, and differs across repositories"
            <| fun () ->
                let root = Environment.CurrentDirectory

                Expect.equal
                    (keyFor root)
                    (keyFor (root + string IO.Path.DirectorySeparatorChar))
                    "a trailing separator is not a second gate"

                if OperatingSystem.IsWindows() then
                    Expect.equal
                        (keyFor root)
                        (keyFor (root.ToUpperInvariant()))
                        "on Windows, case is not a second gate"

                Expect.notEqual
                    (keyFor root)
                    (keyFor (IO.Path.Combine(root, "elsewhere")))
                    "a different directory is a different gate"

                Expect.equal (keyFor root).Length 16 "sixteen hex digits"

            testCase "the mutex name is per platform"
            <| fun () ->
                let name = mutexName "abc"

                if OperatingSystem.IsWindows() then
                    Expect.stringStarts name "Global\\" "Windows: the Global namespace, so logon sessions share it"
                else
                    Expect.isFalse (name.Contains "\\") "elsewhere a backslash is not a namespace"
        ]

        testList "around" [
            testCase "an ungated target runs the body and touches no mutex"
            <| fun () ->
                let ran = ref false

                let result =
                    around Environment.CurrentDirectory [| "Format" |] (fun () ->
                        ran.Value <- true
                        7)

                Expect.equal result 7 "the body's result is returned"
                Expect.isTrue ran.Value "and the body ran"

            testCase
                "a gated target runs the body under the gate, writes the holder note meanwhile, and releases both afterwards"
            <| fun () ->
                // A minted name, never the real key: this pack RUNS INSIDE a
                // `VerifyAll` that holds this checkout's gate, so contending
                // for it here would wait on our own parent.
                let name = uniqueName ()

                use scratch = TempDir.create "verify-gate-test"
                let note = scratch.File "holder-note"

                let lines = ResizeArray()
                let seenDuring = ref ""

                let result =
                    aroundWith name (Some note) (quick lines) Environment.CurrentDirectory ignore (fun () ->
                        seenDuring.Value <- readHolderNote note
                        42)

                Expect.equal result 42 "the body's result is returned"

                Expect.stringContains
                    seenDuring.Value
                    (sprintf "pid %d" Environment.ProcessId)
                    "while the body ran, the note named this process"

                Expect.stringContains seenDuring.Value Environment.CurrentDirectory "and the directory it ran in"
                Expect.isFalse (IO.File.Exists note) "the note is cleared on release"

                // After `aroundWith` returns, the gate must be free: a leak
                // here would serialise every later VerifyAll on this machine
                // behind a holder that no longer exists.
                let probe = acquire name (quick (ResizeArray()))

                match probe.Admission with
                | Admission.Acquired _ -> ()
                | other -> failtestf "the gate should be free after `aroundWith` returns; got %A" other

                probe.Release()

            testCase "a body that throws still releases the gate and clears the note"
            <| fun () ->
                let name = uniqueName ()

                use scratch = TempDir.create "verify-gate-test"
                let note = scratch.File "holder-note"

                Expect.throws
                    (fun () ->
                        aroundWith
                            name
                            (Some note)
                            (quick (ResizeArray()))
                            Environment.CurrentDirectory
                            ignore
                            (fun () -> failwith "red")
                        |> ignore)
                    "the body's failure propagates"

                Expect.isFalse (IO.File.Exists note) "the note is cleared even when the body failed"
                let probe = acquire name (quick (ResizeArray()))

                match probe.Admission with
                | Admission.Acquired _ -> ()
                | other -> failtestf "the gate should be free after a failing body; got %A" other

                probe.Release()

            testCase "a body that returns 1 is journalled with exit 1"
            <| fun () ->
                let result, run = journalledRun [] (fun () -> 1)
                Expect.equal (Result.toOption result) (Some 1) "the body's code is returned"
                Expect.equal run.Exit 1 "and journalled"
                Expect.equal run.Target "VerifyAll" "under the target"
                Expect.isFalse (Runs.green run) "a red run is not green at fold"

            testCase "a body that throws is journalled with the thrown code"
            <| fun () ->
                let result, run = journalledRun [] (fun () -> failwith "red")
                Expect.isError result "the failure propagates"
                Expect.equal run.Exit 1 "a throw is journalled as exit 1"

            testCase "a body that returns 0 with a failed leg is not green at fold"
            <| fun () ->
                let legs = [
                    "Platform", Verdict.Pass(Some 3), TimeSpan.FromSeconds 2.
                    "Forms", Verdict.Fail "exit 1", TimeSpan.FromSeconds 1.
                ]

                let _, run = journalledRun legs (fun () -> 0)
                Expect.equal run.Exit 0 "the exit line says 0"
                Expect.equal (run.Legs |> List.map _.Verdict) [ "pass"; "fail" ] "the legs are journalled"
                Expect.isFalse (Runs.green run) "and the failed leg keeps it from green"

            testCase "a green body is green at fold, admitted under a name the fold reads"
            <| fun () ->
                let _, run = journalledRun [] (fun () -> 0)
                Expect.isTrue (Runs.green run) "exit 0, no failed leg"
                Expect.equal run.Admission "acquired" "an uncontended gate is acquired"

            testCase "the admission names are the ones the fold reads"
            <| fun () ->
                let w = TimeSpan.FromSeconds 1.

                let names =
                    [ Admission.Acquired w; Admission.PastStaleHolder w; Admission.Recovered w ]
                    |> List.map Runs.admissionName

                Expect.equal names [ "acquired"; "past-stale-holder"; "recovered" ] "the journalled names"

                let journal =
                    names
                    |> List.map (fun a ->
                        sprintf
                            """{"at":"2026-01-01T00:00:00Z","target":"VerifyAll","lane":"full","admission":"%s","waitedSeconds":1,"elapsedSeconds":2,"exit":0,"legs":[]}"""
                            a)
                    |> String.concat
                        "
"

                let runs, skipped = Runs.parse journal
                Expect.equal skipped 0 "the fold reads each line"
                Expect.equal (runs |> List.map _.Admission) names "and each admission round-trips"

            testCase "the real driver key resolves from this checkout's common git directory"
            <| fun () ->
                // Read-only: resolves the key the driver would use here and
                // checks its shape, without taking the gate.
                match commonGitDir Environment.CurrentDirectory with
                | Ok dir ->
                    Expect.isTrue (IO.Path.IsPathRooted dir) "the common dir is a full path"
                    Expect.equal (keyFor dir).Length 16 "and keys to sixteen hex digits"
                | Error reason ->
                    failtestf "this pack runs inside a git checkout, so the common dir must resolve: %s" reason
        ]
    ]