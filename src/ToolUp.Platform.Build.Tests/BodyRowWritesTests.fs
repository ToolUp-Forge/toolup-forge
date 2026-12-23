// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.BodyRowWritesTests

open System
open System.IO
open System.Threading
open System.Xml.Linq
open Expecto
open ToolUp.Forge
open ToolUp.Platform
open ToolUp.Platform.Build

// ─── What a body row writes, and what may run beside it ───────────────
//
// Every body row of the manifest declares the trees it writes
// (`GateManifest.bodyRows`), and `VerifyAll` runs a row beside others only
// while none of them touches one (`Aggregate.Placed`). The defect the cases
// here are shaped against is two processes writing one tree at once: green on
// most runs, and a different failure on each of the rest.

let private root = GateReconcileTests.repoRoot

let private rows = GateManifest.rows GateManifest.unbound

/// A step placed among others: what it writes, what it walks, whether it
/// starts ahead, and its body.
let private placed name writes walks (ahead: float option) (body: unit -> unit) =
    let run () =
        body ()
        Verdict.Pass(Some 1)

    Aggregate.Placed(
        {
            Leg = Aggregate.legOf name run
            Holds = Set.empty
            Captured = fun _ -> run ()
            Part = None
        },
        {
            Writes = writes
            Walks = walks
            Ahead = ahead |> Option.map TimeSpan.FromSeconds
        }
    )

/// The pairs of `steps` that ran at the same time at `degree`. Each body waits
/// up to `patience` for another to start.
let private overlapping (patience: TimeSpan) (steps: ((string -> unit) -> Aggregate.Step list)) : Set<string * string> =
    let running = ResizeArray<string>()
    let mutable met: Set<string * string> = Set.empty

    let body (name: string) =
        lock running (fun () ->
            for other in running do
                met <- Set.add (min name other, max name other) met

            running.Add name)

        SpinWait.SpinUntil((fun () -> lock running (fun () -> running.Count > 1)), patience)
        |> ignore

        // Long enough beside the other for a third to join them.
        Thread.Sleep 20
        lock running (fun () -> running.Remove name |> ignore)

    Aggregate.runSteps "rows" "leg" 4 (steps body)
    met

/// The names of `steps` in the order their bodies started, at `degree`.
let private started (degree: int) (steps: ((string -> unit) -> Aggregate.Step list)) : string list =
    let order = ResizeArray<string>()

    Aggregate.runSteps "rows" "leg" degree (steps (fun name -> lock order (fun () -> order.Add name)))
    List.ofSeq order

let private brief = TimeSpan.FromMilliseconds 60.
let private long = TimeSpan.FromSeconds 30.

/// A command that prints `line`, writes `verdict` where the driver asked and
/// exits with `code`, on either shell.
let private answering (line: string) (verdict: string option) (code: int) : string * string list =
    if OperatingSystem.IsWindows() then
        let answer =
            verdict
            |> Option.map (fun v -> sprintf "&(echo %s)>%%%s%%" v Gate.VerdictVariableName)
            |> Option.defaultValue ""

        "cmd", [ "/d"; "/c"; sprintf "echo %s%s&exit %d" line answer code ]
    else
        let answer =
            verdict
            |> Option.map (fun v -> sprintf "; echo '%s' > \"$%s\"" v Gate.VerdictVariableName)
            |> Option.defaultValue ""

        "sh", [ "-c"; sprintf "echo %s%s; exit %d" line answer code ]

let private registered name kind budget : Gate.Registered = {
    Name = name
    Kind = kind
    Where = set [ Site.Local ]
    Reads = [ Input.Tree ]
    Budget = budget
    Floor = None
    Selected = true
}

/// The body rows `VerifyAll` runs in the full lane, as the steps it makes of
/// them, each step's bodies replaced by `body`.
let private stepsOf (body: string -> unit) : Aggregate.Step list =
    GateManifest.localRows rows
    |> List.map (fun row ->
        let run () =
            body row.Name
            Verdict.Pass(Some 1)

        let step =
            match row.Kind with
            | LegKind.Body _ ->
                let declared = GateManifest.bodyRows |> List.tryFind (fun d -> d.Row = row.Name)

                TestPackHost.bodyStep
                    (declared |> Option.map (fun d -> d, ("", [])))
                    (registered row.Name row.Kind row.Budget)
                    id
                    run
            | LegKind.ExpectoPack _
            | LegKind.Script _ ->
                Aggregate.Beside {
                    Leg = Aggregate.legOf row.Name run
                    Holds = Set.empty
                    Captured = fun _ -> run ()
                    Part = None
                }
                |> TestPackHost.walking (
                    GateManifest.treeWalkers
                    |> List.tryFind (fst >> (=) row.Name)
                    |> Option.map snd
                    |> Option.defaultValue []
                )

        match step with
        | Aggregate.Placed(item, placement) -> Aggregate.Placed({ item with Captured = fun _ -> run () }, placement)
        | step -> step)

let private longRows = [ "ClientTier"; "Samples"; "FuaranPublishedConsumerBuild" ]

let tests =
    testList "what a body row writes" [
        testList "the declaration" [
            test "every body row of the manifest declares what it writes" {
                Expect.isEmpty (GateManifest.bodyRowFindings rows) "each body row once, and nothing else"
            }

            test "a body row that declares nothing is red by name, and so is one declared twice or one that is none" {
                let bodies = [ "a"; "b" ]

                let declare row writes : Gate.BodyRow = {
                    Row = row
                    Turn = Gate.BodyTurn.Beside
                    Writes = writes
                }

                Expect.isEmpty (Gate.bodyRowFindings bodies [ declare "a" []; declare "b" [ "x" ] ]) "both declared"

                Expect.exists
                    (Gate.bodyRowFindings bodies [ declare "a" [] ])
                    (fun f -> f.Contains "`b`" && f.Contains "does not declare")
                    "silence is not the claim that it writes nothing"

                Expect.exists
                    (Gate.bodyRowFindings bodies [ declare "a" []; declare "b" []; declare "b" [] ])
                    (fun f -> f.Contains "`b`" && f.Contains "2 times")
                    "two answers are none"

                Expect.exists
                    (Gate.bodyRowFindings bodies [ declare "a" []; declare "b" []; declare "c" [] ])
                    (fun f -> f.Contains "`c`")
                    "a row renamed or removed"

                for tree in [ ""; "C:/x"; "src\\x"; "/src"; "src/../obj"; "src/" ] do
                    Expect.isNonEmpty
                        (Gate.bodyRowFindings [ "a" ] [ declare "a" [ tree ] ])
                        (sprintf "`%s` would overlap nothing" tree)
            }

            test "a row with no declaration takes its place in the order, alone" {
                match
                    TestPackHost.bodyStep None (registered "a" (LegKind.Script "x") None) id (fun () ->
                        Verdict.Pass None)
                with
                | Aggregate.Alone _ -> ()
                | step -> failtestf "a consumer's row was placed: %A" step
            }

            test "the manifest's trees are disjoint, so its three long rows may run together" {
                for name in longRows do
                    let declared = GateManifest.bodyRows |> List.find (fun d -> d.Row = name)
                    Expect.equal declared.Turn Gate.BodyTurn.Beside name

                    for other in GateManifest.bodyRows do
                        if List.contains other.Row longRows && other.Row <> name then
                            for a, b in List.allPairs declared.Writes other.Writes do
                                Expect.isFalse (Gate.overlap a b) (sprintf "%s of %s and %s of %s" a name b other.Row)
            }

            test "a pack that walks directories says whether it walks the checkout's" {
                // Packs whose recursive walks are all under a directory of
                // their own making.
                let ownDirectories = set [ "Cli"; "ModelProviders"; "Platform.Audit"; "Secrets" ]

                let sources (project: string) =
                    let path = Path.Combine(root, project)

                    XDocument.Load(path).Descendants(XName.Get "Compile")
                    |> Seq.choose (fun c -> c.Attribute(XName.Get "Include") |> Option.ofObj)
                    |> Seq.map (fun a ->
                        Path.Combine(Path.GetDirectoryName path, a.Value.Replace('\\', Path.DirectorySeparatorChar)))
                    |> Seq.filter File.Exists
                    |> List.ofSeq

                // Linked into packs that never call their walks: the lane's
                // selection code, and the fixture directories' own deletion.
                let walks (file: string) =
                    not (List.contains (Path.GetFileName file) [ "TestLane.fs"; "TempDir.fs" ])
                    && (File.ReadAllText file).Contains "SearchOption.AllDirectories"

                let undeclared = [
                    for row in GateManifest.localRows rows do
                        match row.Kind with
                        | LegKind.ExpectoPack project when
                            not (Set.contains row.Name ownDirectories)
                            && not (GateManifest.treeWalkers |> List.exists (fst >> (=) row.Name))
                            ->
                            match sources project |> List.filter walks with
                            | [] -> ()
                            | files ->
                                sprintf "%s (%s)" row.Name (files |> List.map Path.GetFileName |> String.concat ", ")
                        | _ -> ()
                ]

                Expect.equal
                    undeclared
                    []
                    "each walks directories: add it to `treeWalkers` with the trees it walks, or here when they are its own"
            }
        ]

        testList "two trees" [
            test "overlap when one holds the other, whatever the case, and through a wildcard" {
                for a, b, expected in
                    [
                        "samples", "samples", true
                        "samples", "Samples/HelloWorld/output", true
                        "src/A/output", "src/A", true
                        "src/A/output", "src/B/output", false
                        "src/A", "src/AB", false
                        "obj/one", "obj/two", false
                        "src/*/obj", "src/A/obj/Release", true
                        "src/*/obj", "src/A/bin", false
                        "src/**/obj", "src/A/B/obj", true
                        "src/**/obj", "src/obj", true
                        "src/**/obj", "samples/A/obj", false
                        "src/**/obj", "src/**/bin", true
                    ] do
                    Expect.equal (Gate.overlap a b) expected (sprintf "%s and %s" a b)
                    Expect.equal (Gate.overlap b a) expected (sprintf "%s and %s" b a)
            }
        ]

        testList "the driver's order" [
            test "two rows that write one tree are never beside each other, nor is a row that walks it" {
                Expect.isEmpty
                    (overlapping brief (fun body -> [
                        placed "a" [ "src/**/obj" ] [] None (fun () -> body "a")
                        placed "b" [ "src/X/obj/Release" ] [] None (fun () -> body "b")
                        placed "c" [] [ "src" ] None (fun () -> body "c")
                    ]))
                    "each waits for the others"
            }

            test "rows that share no tree run side by side, and so do two that only walk one" {
                Expect.equal
                    (overlapping long (fun body -> [
                        placed "a" [ "samples" ] [] None (fun () -> body "a")
                        placed "b" [ "obj/b" ] [] None (fun () -> body "b")
                    ]))
                    (set [ "a", "b" ])
                    "two writers of different trees"

                Expect.equal
                    (overlapping long (fun body -> [
                        placed "a" [] [ "src" ] None (fun () -> body "a")
                        placed "b" [] [ "src" ] None (fun () -> body "b")
                    ]))
                    (set [ "a", "b" ])
                    "two readers of one"
            }

            test "a row held off its neighbour does not hold up the ones after it" {
                let mutable first = false

                Aggregate.runSteps "rows" "leg" 2 [
                    // Ends only once the third has started, or fails.
                    placed "a" [ "src" ] [] None (fun () ->
                        Expect.isTrue (SpinWait.SpinUntil((fun () -> Volatile.Read &first), long)) "the third started")
                    placed "b" [ "src" ] [] None ignore
                    placed "c" [ "samples" ] [] None (fun () -> Volatile.Write(&first, true))
                ]

                Expect.equal
                    (Gate.lastRun () |> List.map (fun (name, _, _) -> name))
                    [ "a"; "b"; "c" ]
                    "reported in the order given"
            }

            test "the rows that start ahead start first, the longest of them before the rest" {
                // One tree between all of them, so they run one at a time.
                let steps body = [
                    for name, ahead in [ "pack", None; "short", Some 5.; "long", Some 50.; "pack 2", None ] do
                        placed name [ "src" ] [] ahead (fun () -> body name)
                ]

                Expect.equal (started 4 steps) [ "long"; "short"; "pack"; "pack 2" ] "ahead, by length, then in order"
            }

            test "a row that reads what the others leave starts after every one of them, wherever it is listed" {
                let last = ref 0
                let ended = ref 0

                let leg name =
                    placed name [] [] None (fun () ->
                        Thread.Sleep 30
                        Interlocked.Increment ended |> ignore)

                Aggregate.runSteps "rows" "leg" 4 [
                    Aggregate.Last(
                        Aggregate.legOf "reads" (fun () ->
                            last.Value <- ended.Value
                            Verdict.Pass None)
                    )
                    leg "a"
                    Aggregate.After(
                        Aggregate.legOf "alone" (fun () ->
                            Expect.equal ended.Value 2 "it waits for the rows beside each other"
                            Interlocked.Increment ended |> ignore
                            Verdict.Pass None)
                    )
                    leg "b"
                ]

                Expect.equal last.Value 3 "every other row had ended"

                Expect.equal
                    (Gate.lastRun () |> List.map (fun (name, _, _) -> name))
                    [ "reads"; "a"; "alone"; "b" ]
                    "and it is reported where it is listed"
            }

            test "the manifest's three long rows start ahead of the packs, and the temp census runs last" {
                let order = started 4 stepsOf
                // Four start at once, so the three are among the first four.
                Expect.isEmpty (List.except (List.truncate 4 order) longRows) "started at once"
                Expect.equal (List.last order) "GateReconcile" "after everything that leaves something behind"
                Expect.hasLength order (GateManifest.localRows rows).Length "every row, once"
            }

            test "with one job every row runs in the order the manifest gives" {
                Expect.equal
                    (started 1 stepsOf)
                    (GateManifest.localRows rows |> List.map _.Name)
                    "one after another, the legs after the packs"
            }
        ]

        testList "a body row in a process of its own" [
            test "answers with the verdict it wrote, its case count included, and its output is its own" {
                let lines = ResizeArray<string>()

                let run judged verdict code =
                    lines.Clear()

                    TestPackHost.runBodyCaptured
                        "BodyRowWritesTests"
                        (answering "spoken" verdict code)
                        judged
                        (fun line -> lock lines (fun () -> lines.Add line))

                Expect.equal (run id (Some "pass 412") 0) (Verdict.Pass(Some 412)) "the count a floor is held to"
                Expect.exists lines (fun l -> l.Trim() = "spoken") "what it printed"

                Expect.equal (run id (Some "fail it broke") 1) (Verdict.Fail "it broke") "the reason, not the exit code"

                Expect.equal
                    (run id None 3)
                    (Verdict.Fail "exit 3, with no verdict written")
                    "a process that died says so"

                Expect.equal (run id None 0) (Verdict.Fail "exit 0, with no verdict written") "even with a clean exit"

                Expect.equal
                    (run id (Some "pass") 1)
                    (Verdict.Fail "exit 1 after a pass")
                    "a pass whose process failed is no pass"

                Expect.equal
                    (run (Gate.judge "row" (Some(Floor.AtLeast 500)) (fun _ -> 0)) (Some "pass 412") 1
                     |> function
                         | Verdict.Fail why -> why.Contains "412"
                         | _ -> false)
                    true
                    "the row's floor is applied here"
            }

            test "a verdict reads back as it was written" {
                for verdict in
                    [
                        Verdict.Pass None
                        Verdict.Pass(Some 7)
                        Verdict.Fail "two\nlines"
                        Verdict.Pending "no key"
                    ] do
                    Expect.equal (Gate.parseVerdict (Gate.renderVerdict verdict)) (Some verdict) "round trip"

                Expect.isNone (Gate.parseVerdict "") "an empty file is no verdict"
            }

            test "a red one is named with its own output, every other row still runs, and the run fails at the end" {
                let console = Console.Out
                use written = new StringWriter()
                let ran = ref 0

                let red =
                    TestPackHost.bodyStep
                        (Some(
                            {
                                Row = "red"
                                Turn = Gate.BodyTurn.Beside
                                Writes = [ "samples" ]
                            },
                            answering "what-the-red-row-said" (Some "fail it broke") 1
                        ))
                        (registered "red" (LegKind.Script "x") None)
                        id
                        (fun () -> failtest "it runs in its own process")

                let raised =
                    try
                        Console.SetOut written

                        try
                            Aggregate.runSteps "rows" "leg" 4 [
                                placed "before" [] [] None (fun () -> Interlocked.Increment ran |> ignore)
                                red
                                placed "after" [] [] None (fun () -> Interlocked.Increment ran |> ignore)
                                Aggregate.Last(
                                    Aggregate.legOf "last" (fun () ->
                                        Interlocked.Increment ran |> ignore
                                        Verdict.Pass None)
                                )
                            ]

                            None
                        with ex ->
                            Some ex.Message
                    finally
                        Console.SetOut console

                Expect.equal ran.Value 3 "every other row ran"

                Expect.equal
                    raised
                    (Some "rows: 1 of 4 leg(s) failed — red (it broke)")
                    "the run fails, naming the row and its reason"

                Expect.stringContains (written.ToString()) "what-the-red-row-said" "its own output is in the log"
            }
        ]
    ]