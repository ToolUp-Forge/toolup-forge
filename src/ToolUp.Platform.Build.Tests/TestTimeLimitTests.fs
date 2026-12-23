// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// A case that never returns ends its pack, by name, within the limit.
///
/// The packs here are this pack's own executable started again with
/// `ChildArgument`, so a hang is a real one, in a process of its own, reached
/// the way the gate reaches every pack (`TestPackHost`).
module ToolUp.Platform.Build.Tests.TestTimeLimitTests

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.RegularExpressions
open System.Threading
open Expecto
open ToolUp.Forge
open ToolUp.Platform
open ToolUp.Platform.Build
open ToolUp.Platform.Testing

/// The argument that makes this pack's executable run a small pack instead of
/// itself; the next argument names which.
[<Literal>]
let ChildArgument = "--time-limit-fixture"

/// The lock every write to the process's own console takes. `runFixture` sets
/// it before Expecto's runner puts a writer of its own in front.
let mutable private console: obj = null

/// A console so slow that a case is always in its body before the runner's
/// report that it started is out.
type private SlowConsole(inner: TextWriter) =
    inherit TextWriter()
    override _.Encoding = inner.Encoding
    override this.Write(c: char) = this.Write(string c)

    override _.Write(text: string) =
        Thread.Sleep 100
        lock console (fun () -> inner.Write text)

    override _.Flush() = lock console inner.Flush

let private forEver () = Thread.Sleep Timeout.Infinite

let private background (body: unit -> unit) =
    let thread = Thread(ThreadStart body, IsBackground = true)
    thread.Start()

/// A case that takes the lock every raw console write needs and keeps it, with
/// a second thread stopped inside a write: nothing in the process can print.
let private holdTheConsole () =
    lock console (fun () ->
        background (fun () -> Console.Error.WriteLine "never printed")
        forEver ())

let private fixtureTree (kind: string) : Test =
    let quick = testCase "returns" (fun () -> printfn "said by a case")

    let hang =
        match kind with
        | "none" -> []
        | "plain" -> [ testCase "never returns" forEver ]
        | "console"
        | "unannounced" -> [ testCase "never returns and holds the console" holdTheConsole ]
        | "beside" -> [
            // Two that wait for each other, so both are running when one hangs.
            let met = new Barrier 2

            testCase "one of two" (fun () ->
                met.SignalAndWait()
                forEver ())

            testCase "two of two" (fun () ->
                met.SignalAndWait()
                forEver ())
          ]
        | "chatty" -> [
            testCase "never returns beside a logger" (fun () ->
                background (fun () ->
                    while true do
                        Console.Out.WriteLine "still here"
                        Thread.Sleep 100)

                forEver ())
          ]
        | "declared" -> [ testCase "is slow and says so [limit 1 min]" (fun () -> Thread.Sleep 6000) ]
        | "after" -> [
            testCase "leaves a thread that keeps the process" (fun () -> Thread(forEver).Start())
          ]
        | other -> failwithf "no fixture named %s" other

    testList "fixture" [
        quick
        ptestCase "is pending" ignore
        testCase "still \u2192 returns" ignore
        yield! hang
        // What a pack that hung before its last case never reached.
        if kind <> "after" then
            testCase "is last" ignore
    ]

/// Run the fixture `argv` names. `silent` is a pack whose entry point drops
/// the arguments it does not know.
let runFixture (argv: string list) : int =
    console <- Console.Out

    match argv with
    | "unannounced" :: _ ->
        console <- obj ()
        Console.SetOut(new SlowConsole(Console.Out))
    | _ -> ()

    match argv with
    | "beside" :: rest ->
        runTestsWithCLIArgs [ CLIArguments.Parallel_Workers 4 ] (Array.ofList rest) (fixtureTree "beside")
    | "silent" :: rest ->
        runTestsWithCLIArgs
            [ CLIArguments.Sequenced ]
            (rest |> List.filter ((<>) "--debug") |> Array.ofList)
            (fixtureTree "none")
    | kind :: rest -> runTestsWithCLIArgs [ CLIArguments.Sequenced ] (Array.ofList rest) (fixtureTree kind)
    | [] -> failwith "no fixture named"

/// What a fixture pack may take between two reports. The declared case sleeps
/// for twice it.
let private limit = TimeSpan.FromSeconds 3.

/// How long a hung fixture may take to be ended: the limit, a process start on
/// a loaded machine, and the kill.
let private bound = TimeSpan.FromSeconds 60.

let private withLimit (configured: CaseWatch.Limit option) (body: unit -> 'a) : 'a =
    let before = TestPackHost.configuredCaseLimit
    TestPackHost.configuredCaseLimit <- configured

    try
        body ()
    finally
        TestPackHost.configuredCaseLimit <- before

let private recorded = Ok "threads.txt"

let private limited: CaseWatch.Limit = {
    PerCase = limit
    RecordThreads = fun _ _ _ -> recorded
}

/// Run the fixture `kind` as the gate runs a pack beside others: its verdict,
/// what it printed, and how long it took.
let private run (configured: CaseWatch.Limit option) (kind: string) : Verdict * string list * TimeSpan =
    let lines = ResizeArray<string>()
    let clock = Stopwatch.StartNew()

    let verdict =
        withLimit configured (fun () ->
            TestPackHost.runPackCaptured
                (Ok(Assembly.GetExecutingAssembly().Location))
                [ ChildArgument; kind ]
                []
                (fun line -> lock lines (fun () -> lines.Add line))
                (TestPack.create ("time-limit-" + kind) "fixture"))

    verdict, lock lines (fun () -> List.ofSeq lines), clock.Elapsed

let private hungWith (kind: string) (case: string) =
    let verdict, lines, elapsed = run (Some limited) kind
    let output = String.concat "\n" lines

    match verdict with
    | Verdict.Fail why ->
        Expect.stringStarts why "HUNG: " "it says the pack hung"
        Expect.stringContains why case "the reason, which the summary prints, names the case"
        Expect.stringContains why "(limit 3 s)" "and the limit"
    | other -> failtestf "a hung pack answered %A" other

    Expect.stringContains output case "the log names the case"
    Expect.stringContains output "what its threads were doing: threads.txt" "and where the threads are recorded"
    Expect.stringContains output "said by a case" "what the pack printed before the hang is kept"
    Expect.isLessThan elapsed bound "ended within the limit, not by whoever gave up waiting"

let private root = GateReadsCensusTests.repoRoot

let private text (path: string) =
    File.ReadAllText(Path.Combine(root, path))

let private bareLaunch =
    Regex(
        @"\bdotnet\s+(""?\S*(\.Tests\S*\.dll|\$\{?dll\}?)|""?\$\{?\w+\}?""?\s+--(filter|run|debug|sequenced|junit)|run\s+--project\s+\S*Tests\S*\.fsproj)"
    )

/// Each line of a workflow or a script that starts a built test dll itself, or
/// runs a test project, with no limit on its cases. `--list-tests` runs none.
let private bareLaunches (source: string) : string list = [
    for line in source.Replace("\r\n", "\n").Split '\n' do
        if
            not (line.TrimStart().StartsWith '#')
            && not (line.Contains "--list-tests")
            && bareLaunch.IsMatch line
        then
            sprintf "a bare launch of a test pack: %s" (line.Trim())
]

/// What puts a pack the gate runs outside the limit, in a workflow text: a job
/// that does not run a pack row it is a site of through the driver, and a line
/// that launches a test dll itself.
let private workflowFindings (rows: GateLeg<_> list) (workflow: string) : string list = [
    for row in rows do
        match row.Kind with
        | LegKind.ExpectoPack project ->
            for job in GateManifest.jobsOf row do
                match PublishedSmoke.jobBlock job workflow with
                | None -> sprintf "%s runs in job %s, which the workflow does not declare" row.Name job
                | Some block ->
                    // The driver's own invocations, never the project path a build step names.
                    let through = GateManifest.runTokens job row |> List.filter ((<>) project)

                    let body = String.concat "\n" block + "\n"

                    if
                        through
                        |> List.exists (fun token -> Regex.IsMatch(body, Regex.Escape token + @"(?![\w.])"))
                        |> not
                    then
                        sprintf "%s runs in job %s outside the driver, so outside the limit" row.Name job
        | LegKind.Body _
        | LegKind.Script _ -> ()

    yield! bareLaunches workflow
]

let private rows = GateManifest.rows GateManifest.unbound

/// The workflows whose jobs are sites of the manifest's rows.
let private workflows = [ ".github/workflows/checks.yml"; ".github/workflows/proofs.yml" ]

/// The bounds a job's block declares: more than one where it chooses by event.
let private timeoutsIn (block: string list) : TimeSpan list =
    block
    |> List.filter (fun line -> line.StartsWith "    timeout-minutes:")
    |> List.collect (fun line -> [ for m in Regex.Matches(line, @"\d+") -> TimeSpan.FromMinutes(float m.Value) ])

/// The jobs of a workflow text that declare no bound, so run for the default
/// six hours when they hang.
let private unbounded (workflow: string) : string list =
    GateManifest.jobIds workflow
    |> List.filter (fun job ->
        PublishedSmoke.jobBlock job workflow
        |> Option.forall (timeoutsIn >> List.isEmpty))

/// The scripts CI runs as rows of the manifest, each with the jobs that run it.
let private ciScripts = [
    for row in rows do
        match row.Kind, GateManifest.jobsOf row with
        | LegKind.Script path, (_ :: _ as jobs) -> path, jobs
        | _ -> ()
]

let private progressTests =
    testList "the clock" [
        test "a report restarts it, and a wait longer than a tick may be counts as one" {
            let progress = CaseWatch.Progress(TimeSpan.FromSeconds 12.)
            progress.Report(CaseWatch.Report.Started "a")

            // A machine that slept for an hour watched the case for one tick.
            Expect.isNone (progress.Wait(TimeSpan.FromHours 1.)) "asleep"
            Expect.isNone (progress.Wait(TimeSpan.FromSeconds 5.)) "10 s"
            progress.Report(CaseWatch.Report.Ended "a")
            progress.Report(CaseWatch.Report.Started "b")
            Expect.isNone (progress.Wait(TimeSpan.FromSeconds 5.)) "5 s into b"
            Expect.isNone (progress.Wait(TimeSpan.FromSeconds 5.)) "10 s into b"

            match progress.Wait(TimeSpan.FromSeconds 5.) with
            | None -> failtest "15 s into b is past 12 s"
            | Some hang ->
                Expect.equal hang.Running [ "b", TimeSpan.FromSeconds 15. ] "b, for as long as it was watched"
                Expect.equal hang.LastEnded (Some "a") "after a"
        }

        test "the newest of the cases still running is the one named, and the rest are listed" {
            let progress = CaseWatch.Progress TimeSpan.Zero
            progress.Report(CaseWatch.Report.Started "outer")
            progress.Wait(TimeSpan.FromSeconds 1.) |> ignore
            progress.Report(CaseWatch.Report.Started "inner")

            match progress.Wait(TimeSpan.FromSeconds 2.) with
            | None -> failtest "past the limit"
            | Some hang ->
                Expect.equal
                    (CaseWatch.describe hang)
                    "HUNG: the case \"inner\" had been running for 2 s and had not ended (limit 0 s); begun before it and not reported ended: \"outer\" (3 s)"
                    "both, newest first"
        }

        test "the case the runner never announced is the one listed after the last it did" {
            let output = [
                "a line the pack printed first"
                "\u001b[37m[16:58:21 INF] "
                "N p.first \u2014 a"
                "P p.second"
                "N p.third"
                " <Expecto>"
                ""
            ]

            let listed = CaseWatch.listed output
            Expect.equal listed [ "p.first \u2014 a"; "p.second"; "p.third" ] "the names, in order"
            Expect.equal (CaseWatch.listed [ "[16:58:21 INF] "; "p.only" ]) [ "p.only" ] "and with no case pending"

            let after (reports: CaseWatch.Report list) =
                let progress = CaseWatch.Progress TimeSpan.Zero
                reports |> List.iter progress.Report
                progress.Unannounced listed

            let ran case = [ CaseWatch.Report.Started case; CaseWatch.Report.Ended case ]

            Expect.equal (after []) (Some [ "p.first \u2014 a" ]) "none was announced"
            // The dash as a console's code page wrote it.
            Expect.equal (after (ran "p.first - a")) (Some [ "p.second" ]) "one was"
            Expect.equal (after (List.collect ran listed)) (Some []) "all were: the hang is in none"
            Expect.equal (after [ CaseWatch.Report.Started "p.first - a" ]) (Some []) "the one running is known"
            Expect.equal (after (ran "p.other")) None "the list is of another run, so nothing is claimed"

            Expect.equal
                (after [ CaseWatch.Report.Started "p.first - a"; CaseWatch.Report.Started "p.second" ])
                (Some [ "p.third" ])
                "beside each other: any not started"
        }

        test "a declared limit raises the one a case runs under and never lowers it" {
            Expect.equal
                (CaseWatch.declaredIn "pack.list [limit 5 min].case [limit 25 min]")
                (Some(TimeSpan.FromMinutes 25.))
                "the innermost"

            Expect.isNone (CaseWatch.declaredIn "pack.a case about a [limit]") "not a declaration"

            let progress = CaseWatch.Progress(TimeSpan.FromSeconds 90.)
            progress.Report(CaseWatch.Report.Started "a [limit 1 min]")

            let waits =
                Seq.initInfinite (fun _ -> progress.Wait CaseWatch.longestTick)
                |> Seq.takeWhile Option.isNone
                |> Seq.length

            Expect.equal waits 18 "90 s, not 60"
        }

        test "the runner's lines are read with their colours, and what a case left on the line is kept" {
            let esc = "\u001b["

            let started =
                esc
                + "0m"
                + esc
                + "37m["
                + esc
                + "37m16:10:04 DBG"
                + esc
                + "37m] "
                + esc
                + "36ma.b c"
                + esc
                + "37m starting..."
                + esc
                + "37m <Expecto>"

            Expect.equal (CaseWatch.read started) (Some(CaseWatch.Report.Started "a.b c"), None) "a start, not printed"

            Expect.equal
                (CaseWatch.read "half a line[16:10:04 DBG] a.b c passed in 00:00:00.01. <Expecto>")
                (Some(CaseWatch.Report.Ended "a.b c"), Some "half a line")
                "an end, and the text before it"

            let failed = "[16:10:04 ERR] a.b c failed in 00:00:00.01. "

            Expect.equal
                (CaseWatch.read failed)
                (Some(CaseWatch.Report.Ended "a.b c"), Some failed)
                "a failure is an end, and is printed"

            Expect.equal (CaseWatch.read "starting... soon") (None, Some "starting... soon") "a case's own words"
        }
    ]

let tests =
    testList "the time limit on a test case" [
        progressTests

        test "a case that never returns ends its pack, by name" { hungWith "plain" "fixture.never returns" }

        test "so does one that holds the console" { hungWith "console" "fixture.never returns and holds the console" }

        test "so does one that took the console before its own start was reported" {
            hungWith "unannounced" "fixture.never returns and holds the console\" was next"
        }

        test "of cases run beside each other, every one still running is named" {
            hungWith "beside" "fixture.one of two"
            hungWith "beside" "fixture.two of two"
        }

        test "so does one whose process goes on printing" { hungWith "chatty" "fixture.never returns beside a logger" }

        test "a pack that hangs after its last case is ended too, and the case is named" {
            let verdict, _, elapsed = run (Some limited) "after"

            match verdict with
            | Verdict.Fail why ->
                Expect.stringContains why "it was in no case" "nothing was running"

                Expect.stringContains
                    why
                    "the last case to end was \"fixture.leaves a thread that keeps the process\""
                    "the case to look at"
            | other -> failtestf "a hung pack answered %A" other

            Expect.isLessThan elapsed bound "within the limit"
        }

        test "the pack a leg runs alone, on the console, is under it too" {
            let clock = Stopwatch.StartNew()
            use written = new StringWriter()
            let writer = TextWriter.Synchronized written
            let out, err = Console.Out, Console.Error
            Console.SetOut writer
            Console.SetError writer

            let verdict =
                try
                    withLimit (Some limited) (fun () ->
                        TestPackHost.runResolvedPack
                            (Ok(Assembly.GetExecutingAssembly().Location))
                            [ ChildArgument; "console" ]
                            []
                            (TestPack.create "time-limit-alone" "fixture"))
                finally
                    Console.SetOut out
                    Console.SetError err

            match verdict with
            | Verdict.Fail why -> Expect.stringContains why "fixture.never returns and holds the console" "named"
            | other -> failtestf "a hung pack answered %A" other

            Expect.stringContains (string written) "said by a case" "the console carries what the pack printed"
            Expect.stringContains (string written) "HUNG: " "and why it was ended"
            Expect.isLessThan clock.Elapsed bound "within the limit"
        }

        test "a case that declares longer runs for longer" {
            let verdict, _, _ = run (Some limited) "declared"
            Expect.equal verdict (Verdict.Pass(Some 5)) "it slept for twice the limit, and passed"
        }

        test "a pack with no hang answers and prints as it did" {
            // Times differ from run to run, and so does the place Expecto resets
            // the cursor from.
            let said (lines: string list) =
                lines
                |> List.map (fun line -> Regex.Replace(line, @"\x1b\[[0-9;?]*[A-Za-z]", ""))
                |> List.map (fun line -> Regex.Replace(line, @"\d\d:\d\d:\d\d(\.\d+)?", "T"))
                |> List.filter (fun line -> not (String.IsNullOrWhiteSpace line || line.Contains "> "))

            let before, plain, _ = run None "none"
            let after, watched, _ = run (Some limited) "none"
            Expect.equal after before "the verdict and the count"
            Expect.equal after (Verdict.Pass(Some 4)) "which are these"
            Expect.equal (said watched) (said plain) "the same lines"
            Expect.isNonEmpty (said watched) "of which there are some"
        }

        test "a pack that names no case as it starts is outside the limit, and fails" {
            match run (Some limited) "silent" with
            | Verdict.Fail why, _, _ -> Expect.stringContains why "named none as they started" "it says why"
            | other, _, _ -> failtestf "a pack the limit cannot see answered %A" other
        }

        test "a hang whose threads cannot be recorded is still reported, with the reason" {
            let unrecorded = {
                limited with
                    RecordThreads = fun _ _ _ -> Error "no network"
            }

            match run (Some unrecorded) "plain" with
            | Verdict.Fail why, lines, _ ->
                Expect.stringContains why "fixture.never returns" "named"

                Expect.exists
                    lines
                    (fun line -> line.Contains "its threads were not recorded: no network")
                    "and the reason is printed"
            | other, _, _ -> failtestf "a hung pack answered %A" other
        }

        testList "every pack the gate runs is under it" [
            test "the driver sets the manifest's limit, and only the pack host starts a pack" {
                let driver = text "Build.fs"
                let host = text "src/ToolUp.Platform.Build/Build/SDK.Build.fs"
                Expect.stringContains driver "PerCase = GateManifest.caseLimit" "the one definition"

                // A count of cases comes from the summary this argument asks for,
                // so a second launcher of packs would name it too.
                let launchers (source: string) =
                    Regex.Matches(source, "\"--junit-summary\"").Count

                Expect.equal (launchers driver) 0 "Build.fs starts no pack itself"
                Expect.equal (launchers host) 1 "the pack host does, in one place"
            }

            test "every pack row runs through the driver in every job it is a site of" {
                let packs =
                    rows
                    |> List.filter (fun r ->
                        match r.Kind with
                        | LegKind.ExpectoPack _ -> true
                        | LegKind.Body _
                        | LegKind.Script _ -> false)

                Expect.isGreaterThan packs.Length 60 "the manifest's packs were read"

                for pack in packs do
                    Expect.isNonEmpty
                        (GateManifest.jobsOf pack)
                        (sprintf "%s runs in CI, so its limit there can be checked" pack.Name)

                Expect.isEmpty (workflowFindings rows (text ".github/workflows/checks.yml")) "none is outside"
            }

            test "no workflow, and no script a job runs, starts a pack itself" {
                Expect.contains ciScripts ("proofs/check.ps1", [ "proofs" ]) "the proof leg's script was read"

                for path in workflows @ List.map fst ciScripts do
                    Expect.isEmpty (bareLaunches (text path)) (sprintf "%s starts none" path)
            }

            test "the proof leg names a pack's row by its project" {
                // `proofs/check.ps1` finds the project that compiles a host, and
                // starts the row of the same name.
                let family = "ToolUp.Platform.Tests"

                let named =
                    rows
                    |> List.choose (fun row ->
                        match row.Kind with
                        | LegKind.ExpectoPack project ->
                            let name = Path.GetFileNameWithoutExtension project

                            if name.StartsWith family then
                                Some(row.Name, name)
                            else
                                None
                        | LegKind.Body _
                        | LegKind.Script _ -> None)

                Expect.isGreaterThan named.Length 5 "the family's packs were read"

                for row, project in named do
                    Expect.equal row ("Platform" + project.Substring family.Length) project

                Expect.isTrue
                    ((text "proofs/check.ps1").Contains
                        "$row = $project.BaseName -replace '^ToolUp\.Platform\.Tests', 'Platform'")
                    "the script's rule"
            }

            test "a job that starts a pack itself is found" {
                let checks = text ".github/workflows/checks.yml"

                let bare =
                    checks.Replace(
                        "Gate --run Cloud.Parity",
                        "src/ToolUp.Cloud.Parity.Tests/bin/Debug/net10.0/ToolUp.Cloud.Parity.Tests.dll"
                    )

                Expect.notEqual bare checks "the job runs the row through the driver now"

                Expect.exists
                    (workflowFindings rows bare)
                    (fun f -> f.StartsWith "Cloud.Parity runs in job cloud-parity outside the driver")
                    "the row"

                Expect.exists
                    (workflowFindings rows "      dotnet \"${dll}\" --filter-test-list x")
                    (fun f -> f.StartsWith "a bare launch")
                    "the line"

                Expect.isNonEmpty (bareLaunches "    $output = & dotnet $pack --filter $list 2>&1") "a script's line"
                Expect.isEmpty (bareLaunches "    & dotnet $dll --list-tests 2>&1") "a listing runs no case"
            }

            test "every job declares a timeout" {
                for path in workflows do
                    let workflow = text path
                    Expect.isNonEmpty (GateManifest.jobIds workflow) (sprintf "the jobs of %s were read" path)
                    Expect.equal (unbounded workflow) [] (sprintf "every job of %s has a bound" path)

                Expect.equal
                    (unbounded "jobs:\n  a:\n    timeout-minutes: 5\n  b:\n    steps:\n      - timeout-minutes: 5\n")
                    [ "b" ]
                    "a job without one is found, and a step's bound is not the job's"
            }

            test "every job that runs a pack outlives the limit, and keeps a hung one's threads" {
                let sources = workflows |> List.map text

                let jobs =
                    [
                        for row in rows do
                            if row.Name = "BrowserSmoke" || row.Kind.IsExpectoPack then
                                yield! GateManifest.jobsOf row

                        for path, jobs in ciScripts do
                            let script = text path

                            if script.Contains "Gate --run" || not (List.isEmpty (bareLaunches script)) then
                                yield! jobs
                    ]
                    |> List.distinct

                Expect.contains jobs "proofs" "the proof leg runs packs"

                for job in jobs do
                    match sources |> List.tryPick (PublishedSmoke.jobBlock job) with
                    | None -> failtestf "no workflow declares a %s job" job
                    | Some block ->
                        Expect.stringContains
                            (String.concat "\n" block)
                            (sprintf "path: %s" GateManifest.HangRecordsDir)
                            (sprintf "%s uploads what a hang recorded" job)

                        // A job its own timeout ends first says nothing of the case.
                        for timeout in timeoutsIn block do
                            Expect.isGreaterThan
                                timeout
                                GateManifest.caseLimit
                                (sprintf "%s outlives the limit on a case" job)
            }
        ]
    ]