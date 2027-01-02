module ToolUpApp.Build

open System.IO
open Fake.Core
open Fake.IO
open Fake.IO.Globbing.Operators
open ToolUp.Platform
open ToolUp.Platform.Build
// The ToolUp.Sdk meta-manifest reconciler (repo-root
// SdkManifest.fs, compiled ahead of this file).
open ToolUp.Forge

/// Wait for `task`. A build driver may block; this is the one place it does.
let private block (task: System.Threading.Tasks.Task<'T>) : 'T = task.GetAwaiter().GetResult()

/// The gate manifest's rows with their bodies unbound: the DATA the
/// driver's configuration, its lane announcement and the standalone
/// targets' floors are read from. `main` binds the bodies and registers
/// the rows (`GateManifest.rows bodies`) once every body is defined.
let private manifestData = GateManifest.rows GateManifest.unbound

let config = {
    BuildConfig.defaults with
        Port = 5000
        // Derived: the `Local` pack rows of the gate manifest, in row order.
        // A new pack is a row in GateManifest.fs, never an entry here.
        // `GateManifest.exclusions` names the test projects that are
        // deliberately not rows, and the `GateReconcile` row holds the two
        // together.
        TestPacks = Gate.packs manifestData
}

// ─── Gate lanes (`TOOLUP_TEST_LANE`) ────────────────────
//
// A full `VerifyAll` is tens of minutes, nearly all of it inside the
// Platform pack, and the `Samples` leg — every sample built
// and the Fable ones transpiled — is part of every full lane. No figure
// is restated here: one stated six ways went stale six ways, and none
// counted the samples leg. `VerifyAll` prints the measured figure itself
// at the end of every run, and `gate-timings.json` is the committed fold of
// the recorded runs (`dotnet run -- GateTimings --record`). A contributor has to spend all of it before
// learning whether a change is green, and then spend it AGAIN on the
// merged tree, which is the only run a landing may cite.
//
// The lane rides an environment variable rather than a `verify.ps1`
// switch because a landing records that script's hash as gate evidence:
// the recorded gate-script hash must not move, so the lane travels inside
// the recorded gate COMMAND
// instead — `$env:TOOLUP_TEST_LANE='fast'; pwsh ./verify.ps1`.
//
// Two levels, because the measurement said so. The slow set is entirely
// INSIDE one pack, so `fast` is a LIST-level decision made in that
// pack's own entry point (`src/ToolUp.Platform.Tests/Program.fs`) and
// changes nothing here — every pack still runs. `pure` is a PACK-level
// decision, and it is DERIVED: the pack rows of the gate manifest whose
// `Reads` is empty (their test sources touch no filesystem, process,
// socket or environment variable — the grep `PureLaneTests` re-runs over
// every such row). Each row's `Lanes` carries the result, and the lane
// this process runs selects the rows at registration (end of `main`).
//
// `preflight` is a third shape: `verify.ps1`'s own format,
// header and build steps, then only the rows the manifest opts in with
// `preflight` — the cheap, deterministic checks, and no behavioural pack.
// It is the lane run before a push and before a landing claims the full
// lane, and it is never citable.
//
// `prose` runs `verify.ps1`'s steps and the rows that open
// forge's prose (`GateManifest.proseCovers`), and refuses to run for a change
// outside what it covers. Not citable until the landing tooling admits a
// selected lane under a declared policy.
//
// Unset ⇒ `full` ⇒ every `Local` row: the pre-phase gate, unchanged.

[<EntryPoint>]
let main args =
    let callerDir = Directory.GetCurrentDirectory()

    // The command line, parsed once against every option a target here reads;
    // an option no target declares is refused by name rather than ignored.
    let flags =
        match Flags.parse VerifyGate.driverFlags args with
        | Ok flags -> flags
        | Error why ->
            eprintfn "Build.fs: %s" why
            exit 2

    let isSelectedRun = flags.Target = "VerifySelected"
    let isVerifyGateRun = flags.Target = "VerifyAll" || isSelectedRun

    let selectedManifest: (string * TestLane.Selection.Manifest) option =
        if not isSelectedRun then
            None
        else
            match Flags.value "--manifest" flags with
            | None ->
                eprintfn "VerifySelected: --manifest <path> is required."
                exit 2
            | Some rawPath ->
                let fullPath =
                    if Path.IsPathRooted rawPath then
                        Path.GetFullPath rawPath
                    else
                        Path.GetFullPath(Path.Combine(callerDir, rawPath))

                if not (File.Exists fullPath) then
                    eprintfn "VerifySelected: selection manifest %s does not exist." fullPath
                    exit 2
                else
                    match TestLane.Selection.ofJson (File.ReadAllText fullPath) with
                    | Ok manifest -> Some(fullPath, manifest)
                    | Error why ->
                        eprintfn "VerifySelected: %s: %s" fullPath why
                        exit 2

    // Every relative path a target reads or writes (`src/**/*.fsproj`, the
    // feed at `../../local-nuget-feed`) is this repository's, so the working
    // directory is anchored here: a run started from another directory never
    // packs, reads or writes that directory's projects.
    let root = Path.GetFullPath __SOURCE_DIRECTORY__

    if
        not (
            System.String.Equals(
                Path.GetFullPath(Directory.GetCurrentDirectory()).TrimEnd('\\', '/'),
                root.TrimEnd('\\', '/'),
                System.StringComparison.OrdinalIgnoreCase
            )
        )
    then
        eprintfn "Build.fs: started in %s; running in the repository root %s." (Directory.GetCurrentDirectory()) root
        Directory.SetCurrentDirectory root

    init args

    // A VerifyAll / VerifySelected runs every pack and leg under a temp root of
    // its own: the children inherit TEMP / TMP / TMPDIR, so a fixture directory
    // a run leaves behind lands there, where the temp hygiene check below finds
    // it by family, rather than accumulating in the machine's temp directory
    // (and a sibling session's directories in that shared root are never
    // mistaken for this run's). The root is deleted when the driver exits.
    let runTempRoot =
        if isVerifyGateRun then
            let root =
                Path.Combine(
                    Path.GetTempPath(),
                    $"{ToolUp.Platform.Testing.TempDir.Prefix}gate-{System.Guid.NewGuid():N}"
                )

            Directory.CreateDirectory root |> ignore

            for name in [ "TEMP"; "TMP"; "TMPDIR" ] do
                System.Environment.SetEnvironmentVariable(name, root)

            System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
                try
                    Directory.Delete(root, true)
                with _ ->
                    ())

            Some root
        else
            None

    match selectedManifest, runTempRoot with
    | Some(manifestPath, m), _ when m.Forced ->
        System.Environment.SetEnvironmentVariable(TestLane.VariableName, TestLane.name TestLane.Lane.Full)
        System.Environment.SetEnvironmentVariable(TestLane.ListsVariableName, null)
    | Some(manifestPath, m), Some tempRoot ->
        let lists =
            if List.isEmpty m.Lists then
                [
                    "Platform.PublicApi/ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests"
                ]
            else
                m.Lists

        let listsPath = Path.Combine(tempRoot, "selected.lists")

        File.WriteAllText(
            listsPath,
            TestLane.Lists.render
                (Some manifestPath)
                (m.Map |> Option.map (fun _ -> TestLane.Selection.mapLine m))
                false
                lists
        )

        System.Environment.SetEnvironmentVariable(TestLane.VariableName, TestLane.name TestLane.Lane.Affected)
        System.Environment.SetEnvironmentVariable(TestLane.ListsVariableName, listsPath)
    | _ -> ()

    /// The `affected` lane's lists file and the selection manifest it names,
    /// read once — `None` in every other lane. An `Error` (no lists file, a
    /// file naming nothing) fails `VerifyAll` before it builds anything.
    let affectedPlan: Result<TestLane.AffectedPlan, string> option =
        match selectedManifest with
        | Some(_, m) when m.Forced -> None
        | Some _ -> Some(TestLane.readAffectedPlan ())
        | None ->
            match TestLane.current with
            | TestLane.Lane.Affected -> Some(TestLane.readAffectedPlan ())
            | TestLane.Lane.Pure
            | TestLane.Lane.Fast
            | TestLane.Lane.Full
            | TestLane.Lane.Preflight
            | TestLane.Lane.Prose -> None

    /// The selection manifest the lists file names, when it names a readable one.
    let affectedManifest =
        match selectedManifest, affectedPlan with
        | Some(_, m), _ -> Some m
        | None, Some(Ok { Manifest = Some(Ok m) }) -> Some m
        | _ -> None

    /// The lane every pack and leg decision below runs on. It is the variable's
    /// lane, except that an `affected` selection a forcing path turned into the
    /// full lane (its lists file keeps `*`) runs every leg as `full` does — the
    /// Platform pack keeps every list from the same file, so the run is whole.
    let verifyLane =
        match selectedManifest with
        | Some(_, m) ->
            if m.Forced then
                TestLane.Lane.Full
            else
                TestLane.Lane.Affected
        | None ->
            match TestLane.current, affectedPlan with
            | TestLane.Lane.Affected, Some(Ok plan) when plan.Lists.Everything -> TestLane.Lane.Full
            | lane, _ -> lane

    /// Did client-tier code move, as far as the `affected` lane knows? With no
    /// manifest to say (a lists file written by hand) the answer is yes: a leg
    /// skipped on a guess is the direction that ships a broken client tier.
    let affectedClientTierMoved =
        match affectedManifest with
        | Some m -> m.ClientTierMoved
        | None -> true

    /// Did any sample, sample-gate config, client-tier, or public-API baseline
    /// path move, as far as the `affected` lane knows? With no manifest to say
    /// (a lists file written by hand) the answer is yes: never skip Samples on
    /// a guess.
    let affectedSamplesMoved =
        match affectedManifest with
        | Some m -> m.SamplesMoved
        | None -> true

    let selectedUnitPacks: Set<string> option =
        match selectedManifest with
        | Some(_, m) when not m.Forced ->
            [
                for u in m.Units do
                    if not (u.Unit.StartsWith("leg/", System.StringComparison.Ordinal)) then
                        match u.Unit.IndexOf '/' with
                        | i when i > 0 -> yield u.Unit.Substring(0, i)
                        | _ -> yield TestLane.Selection.PlatformPack
            ]
            |> set
            |> Some
        | _ -> None

    /// The lanes a row runs in once the `affected` lane's selection is read.
    /// The graph source names the packs no changed path reaches, a selected
    /// manifest names only the unit packs to run, the client tier is transpiled
    /// only when the diff reached it, and Samples runs only when a sample,
    /// sample-gate, client-tier, or public-API baseline path moved (with no
    /// manifest to say, both run: a leg skipped on a guess is the direction
    /// that ships a broken client tier or sample). A skipped row runs nothing
    /// under the lane that selected it.
    let effectiveLanes (r: GateLeg<TestLane.Lane>) =
        let graphSkipped =
            match affectedManifest with
            | Some m when not m.Forced ->
                m.Graph
                |> Option.exists (fun g -> g.Skipped |> List.exists (fun (pack, _) -> pack = r.Name))
            | _ -> false

        let unitExcluded =
            match selectedUnitPacks, r.Kind with
            | Some keepPacks, LegKind.ExpectoPack _ -> not (keepPacks.Contains r.Name)
            | _ -> false

        let fableSkipped = r.Name = "ClientTier" && not affectedClientTierMoved
        let samplesSkipped = r.Name = "Samples" && not affectedSamplesMoved

        if fableSkipped || samplesSkipped || graphSkipped || unitExcluded then
            Set.remove TestLane.Lane.Affected r.Lanes
        else
            r.Lanes

    let rowRunsInVerify (r: GateLeg<TestLane.Lane>) =
        Set.contains verifyLane (effectiveLanes r)

    /// How many pack rows this lane runs, for the announcement.
    let selectedPackCount =
        manifestData
        |> List.filter (fun r ->
            Set.contains Site.Local r.Where
            && rowRunsInVerify r
            && (match r.Kind with
                | LegKind.ExpectoPack _ -> true
                | LegKind.Body _
                | LegKind.Script _ -> false))
        |> List.length

    // Name the lane once, so a log cannot be mistaken for a
    // full run. Silent under `full`, so the shipping gate's output is
    // byte-for-byte what it was.
    if isSelectedRun then
        printfn
            "VerifySelected (%s): will run %d of %d pack(s)"
            (TestLane.name verifyLane)
            selectedPackCount
            (List.length config.TestPacks)
    else
        TestLane.announce (
            sprintf "VerifyAll will run %d of %d pack(s)" selectedPackCount (List.length config.TestPacks)
        )

    // The `affected` lane says what it did not run, in the gate output,
    // before anything runs — so a log cannot be mistaken for a full run.
    match selectedManifest, affectedPlan with
    | _ when not isVerifyGateRun -> ()
    | Some(_, m), _ -> TestLane.Selection.summaryLines m |> List.iter (printfn "%s")
    | None, None -> ()
    | None, Some(Error why) ->
        eprintfn "VerifyAll: %s" why
        exit 2
    | None, Some(Ok plan) ->
        printfn "%s=%s" TestLane.ListsVariableName plan.ListsPath

        match plan.Manifest with
        | Some(Ok m) -> TestLane.Selection.summaryLines m |> List.iter (printfn "%s")
        | Some(Error why) -> printfn "  no readable selection manifest (%s); every leg runs" why
        | None -> printfn "  no selection manifest (the lists file was written by hand); every leg runs"

    // The `prose` lane stands only for a change it covers: everything since the
    // merge base with TOOLUP_PROSE_BASE (origin/main unset), committed, staged,
    // unstaged or untracked. A path it does not cover refuses the run before a
    // row runs, so its green is never read as the gate for code.
    if flags.Target = "VerifyAll" && verifyLane = TestLane.Lane.Prose then
        let root = __SOURCE_DIRECTORY__

        let against =
            match System.Environment.GetEnvironmentVariable TestLane.ProseBaseVariableName with
            | null
            | "" -> "origin/main"
            | b -> b.Trim()

        let changed =
            try
                let mergeBase = (Git.read root [ "merge-base"; against; "HEAD" ]).Trim()

                Ok(
                    (Git.read root [ "diff"; "--name-only"; "--no-renames"; mergeBase ]
                     |> Lines.ofOutput)
                    @ (Git.read root [ "ls-files"; "--others"; "--exclude-standard" ] |> Lines.ofOutput)
                    |> List.distinct,
                    mergeBase
                )
            with ex ->
                Error ex.Message

        match changed with
        | Error why ->
            eprintfn "VerifyAll: %s=prose cannot read the change from %s: %s" TestLane.VariableName against why
            exit 2
        | Ok(paths, mergeBase) ->
            printfn
                "%s=prose: %d changed path(s) since %s (the merge base with %s)"
                TestLane.VariableName
                paths.Length
                (mergeBase.Substring(0, min 12 mergeBase.Length))
                against

            match GateManifest.proseRefusals paths with
            | [] -> ()
            | refused ->
                for r in refused do
                    eprintfn "  refused: %s" r

                eprintfn
                    "VerifyAll: the prose lane does not cover %d changed path(s); run the full lane (unset %s)."
                    refused.Length
                    TestLane.VariableName

                exit 2

    registerTargets config

    /// The mark a `HighWater` floor file holds, read from the repository.
    let readHighWater (file: string) =
        Gate.highWaterOfText (File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, file)))

    /// A row's verdict with the row's floor applied — the same judgement
    /// `VerifyAll` makes, for the row's standalone target.
    let judged (name: string) (verdict: Verdict) =
        let floor =
            manifestData |> List.tryFind (fun r -> r.Name = name) |> Option.bind _.Floor

        Gate.judge name floor readHighWater verdict

    /// A standalone target's exit: its row's verdict, judged; anything but a
    /// pass is the target's failure, named.
    let ensure (name: string) (verdict: Verdict) =
        match judged name verdict with
        | Verdict.Pass _ -> ()
        | Verdict.Fail reason -> failwithf "Verify%s: %s" name reason
        | Verdict.Pending reason -> failwithf "Verify%s: pending — %s" name reason

    /// The verdict of a `node --test --test-reporter=tap` run, from its TAP
    /// counts rather than its exit status: `node --test` exits 0 when it
    /// matched no test file at all, so a harness that silently stopped
    /// emitting cases — a moved output path, a Fable compile that wrote
    /// elsewhere, an entry point that registered nothing — is
    /// indistinguishable from a green run by exit status alone. The row's
    /// floor (a lower bound, so adding a case never needs an edit) is
    /// applied by the fold.
    let nodeTestVerdict (label: string) (result: ProcResult) : Verdict =
        let output = result.StdOut + result.StdErr
        printfn "%s" output

        let tapCount (name: string) =
            let prefix = sprintf "# %s " name

            output.Split('\n')
            |> Array.map _.Trim()
            |> Array.tryPick (fun line ->
                if line.StartsWith prefix then
                    match System.Int32.TryParse(line.Substring prefix.Length) with
                    | true, n -> Some n
                    | _ -> None
                else
                    None)

        match tapCount "pass", tapCount "fail" with
        | Some passed, Some failed ->
            Trace.tracefn ""
            Trace.tracefn "%s summary: %d passed, %d failed." label passed failed

            if failed > 0 then
                Verdict.Fail(sprintf "%d node:test case(s) failed." failed)
            elif result.ExitCode <> 0 then
                Verdict.Fail(sprintf "node exited %d." result.ExitCode)
            else
                Verdict.Pass(Some passed)
        | _ ->
            Verdict.Fail
                "node:test printed no TAP `# pass` / `# fail` summary — the harness did not run. `node --test` exits 0 in that case, which is why the counts are checked and not just the exit status."

    /// `node --test` over a Fable-compiled harness in `dir`, TAP-reported.
    let nodeTest (dir: string) (args: string list) =
        let node =
            Proc.onPath (sprintf "`%s` was not found on PATH. The Fable-tier harnesses need Node.js (>= 20).") "node"

        Proc.redirected node ([ "--test"; "--test-reporter=tap" ] @ args) dir

    /// The case counts an Expecto `--junit-summary` file reports — its
    /// `<testcase`, `<failure` / `<error` and `<skipped` elements (the
    /// summary carries no count attributes). A structured read, never a
    /// scrape of the coloured console line.
    let junitCounts (path: string) : (int * int * int) option =
        if File.Exists path then
            let text = File.ReadAllText path

            let count (element: string) =
                System.Text.RegularExpressions.Regex.Matches(text, sprintf @"<%s\b" element).Count

            Some(count "testcase", count "failure" + count "error", count "skipped")
        else
            None

    /// The fixture families a run is allowed to leave behind, each with the
    /// reason: the `TempHygiene` section of `gate-exceptions.json`. Empty, and
    /// it only shrinks (a listed family a full run did NOT leave behind is
    /// itself a finding). A fixture whose directory must outlive its case (a
    /// contract factory, a scheduler fixture) takes `TempDir.forRun`, which
    /// the test process deletes when it exits.
    let tempLeakAllowance: Result<GateExceptions.Row list, string> =
        GateExceptions.load __SOURCE_DIRECTORY__
        |> Result.map (GateExceptions.section GateExceptions.TempHygieneSection)

    /// A fixture that creates a directory owns its deletion. After the packs
    /// have run, every `TempDir`-shaped directory left in this run's temp root
    /// is a fixture that did not dispose its directory: it is named by family
    /// and removed, and a family outside `tempLeakAllowance` fails the check.
    /// Under the full lane a listed family that left nothing fails it too, and
    /// an unreadable record fails it whatever was left.
    /// Outside a VerifyAll run (no run temp root) there is nothing to read.
    let runTempHygiene () : Verdict =
        match runTempRoot, tempLeakAllowance with
        | None, _ -> Verdict.Pass None
        | Some _, Error reason -> Verdict.Fail("TempHygiene: " + reason)
        | Some root, Ok allowance ->
            Trace.tracefn "▶ VerifyAll: TempHygiene (fixture directories the packs left in %s)" root

            let left =
                Directory.EnumerateDirectories root
                |> Seq.choose (fun dir ->
                    ToolUp.Platform.Testing.TempDir.familyOf (Path.GetFileName dir)
                    |> Option.map (fun family -> family, dir))
                |> List.ofSeq

            let byFamily = left |> List.countBy fst |> List.sortBy fst

            // What a surviving directory holds says what wrote it: its paths
            // name the store, and a write time after the case ended says the
            // write came late. By now the pack's process has exited, so no
            // handle is still open; a removal that fails anyway names the file
            // the system refused and why.
            let contents (dir: string) =
                try
                    let files =
                        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                        |> Seq.truncate 5
                        |> Seq.map (fun file ->
                            let info = FileInfo file

                            sprintf
                                "%s (%d bytes, written %s UTC)"
                                (Path.GetRelativePath(dir, file).Replace('\\', '/'))
                                info.Length
                                (info.LastWriteTimeUtc.ToString "HH:mm:ss.fff"))
                        |> List.ofSeq

                    match files with
                    | [] -> "no files"
                    | _ -> String.concat "; " files
                with ex ->
                    sprintf "its files could not be listed: %s" ex.Message

            for family, dir in left do
                Trace.tracefn "  TempHygiene: %s left %s, holding %s" family dir (contents dir)

                try
                    Directory.Delete(dir, true)
                with ex ->
                    Trace.traceImportant (sprintf "TempHygiene: could not remove %s: %s" dir ex.Message)

            let leaked, stale =
                GateExceptions.tempHygiene allowance byFamily (verifyLane = TestLane.Lane.Full)

            let pathsOf family =
                left |> List.filter (fst >> (=) family) |> List.map snd

            for family, count in leaked do
                Trace.traceError (
                    sprintf
                        "TempHygiene: family '%s' left %d fixture director%s behind. Dispose it (`use dir = TempDir.create \"%s\"`); see docs/testing/temp-directories.md."
                        family
                        count
                        (if count = 1 then "y" else "ies")
                        family
                )

            for family in stale do
                Trace.traceError (
                    sprintf
                        "TempHygiene: family '%s' is allowed to leak but a full run left nothing behind: delete its row from the TempHygiene section of gate-exceptions.json."
                        family
                )

            // One line, led by this check's name: the summary prints a
            // verdict's first line beside the row that ran it.
            match leaked, stale with
            | [], [] -> Verdict.Pass None
            | _ ->
                let leaks =
                    leaked
                    |> List.map (fun (family, _) ->
                        sprintf "family '%s' left %s" family (String.concat ", " (pathsOf family)))

                let stales =
                    stale |> List.map (sprintf "family '%s' is allowed to leak and left nothing")

                Verdict.Fail("TempHygiene: " + String.concat "; " (leaks @ stales))

    /// Every test project runs or is excluded by name, and `gate-reads.json`
    /// is the render of the manifest's read declarations. Pure file reading
    /// (the solution, three directory scans and the record), so its row runs in every
    /// lane, `pure` included. Reconciles the FULL pack list, not the lane's
    /// projection of it: a lane narrows what runs, it does not make an
    /// undeclared project declared.
    let runGateReconcile () : Verdict =
        Trace.tracefn
            "▶ VerifyAll: GateReconcile (every test project is a pack or a named exclusion; gate-reads.json is the manifest's render; gate-timings.json measures its rows)"

        let readsRecord =
            let path = Path.getFullName GateManifest.GateReadsFile

            if File.exists path then
                Some(File.readAsString path)
            else
                None

        let timingsFindings, timingsWarnings =
            let path = Path.getFullName GateManifest.GateTimingsFile

            GateManifest.timingsFindings
                (GateManifest.rows GateManifest.unbound)
                (GateManifest.machineLabel System.Environment.MachineName)
                System.DateTimeOffset.UtcNow
                (if File.exists path then
                     Some(File.readAsString path)
                 else
                     None)

        for w in timingsWarnings do
            Trace.traceImportant (sprintf "GateReconcile: %s" w)

        let readsFindings =
            GateManifest.gateReadsFindings (GateManifest.rows GateManifest.unbound) readsRecord
            @ GateManifest.bodyRowFindings (GateManifest.rows GateManifest.unbound)
            @ timingsFindings

        match Gate.reconcile (Path.getFullName ".") config.TestPacks GateManifest.exclusions, readsFindings with
        | Ok(), [] -> Verdict.Pass None
        | reconciled, readsFindings ->
            let findings =
                (match reconciled with
                 | Ok() -> []
                 | Error found -> found)
                @ readsFindings

            for f in findings do
                Trace.traceError (sprintf "GateReconcile: %s" f)

            Verdict.Fail(sprintf "GateReconcile: %d finding(s), named above." findings.Length)

    // The `affected` lane's selection, written as a manifest and the lists
    // file the Platform family's packs read.
    //
    // Usage: `dotnet run --project Build.fsproj -- Select
    //   (--base <sha> --head <sha> | --paths <file>) [--declared <file>]
    //   [--source declared|graph] --out <manifest>`
    //
    // `--base`/`--head` select over `git diff --name-only --no-renames`
    // between the two (a rename is its old path deleted and its new one
    // added, so both sides are seen). `--paths` takes one path per line and
    // is the prediction over a change's declared files before it exists; a
    // path given relative to a directory above this repository is re-rooted
    // at its first segment that names an entry of the repository root.
    // `--declared` names lists the change is known to reach, one per line
    // (`<pack>/<list>`, or a bare Platform list by label or binding). The
    // lists file is written beside `--out`, with the extension `.lists`.
    // `--source graph` selects whole packs instead: those whose project
    // closure (the pack's project and every project it references) owns a
    // changed path, with their last recorded case counts, and names the rest
    // as skipped; `declared` (the default) is the list-level selection.
    // `--map <file>` names the coverage map the derived source reads
    // (default `test-coverage-map.json`, when it exists; `--map none` reads
    // none). A map whose digest does not match its content is refused.
    Target.create "Select" (fun _ ->
        let root = Path.getFullName "."

        let lines (path: string) =
            File.ReadAllLines path
            |> Array.map _.Trim()
            |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#"))
            |> List.ofArray

        let rootEntries =
            Directory.EnumerateFileSystemEntries root |> Seq.map Path.GetFileName |> set

        let reroot (raw: string) =
            let segments = (TestLane.Selection.normalise raw).Split('/') |> List.ofArray

            let rec drop (s: string list) =
                match s with
                | first :: rest when not (rootEntries.Contains first) && not rest.IsEmpty -> drop rest
                | _ -> s

            match drop segments with
            | s when rootEntries.Contains(List.head s) -> String.concat "/" s
            | _ -> TestLane.Selection.normalise raw

        let baseSha, headSha, paths =
            match Flags.value "--base" flags, Flags.value "--head" flags, Flags.value "--paths" flags with
            | Some b, Some h, None ->
                let changed =
                    Git.read root [ "diff"; "--name-only"; "--no-renames"; b; h ] |> Lines.ofOutput

                Some b, Some h, changed
            | None, None, Some file -> None, None, lines file |> List.map reroot
            | _ -> failwith "Select: give exactly one of `--base <sha> --head <sha>` or `--paths <file>`."

        let out =
            match Flags.value "--out" flags with
            | Some o -> Path.GetFullPath o
            | None -> failwith "Select: `--out <manifest>` is required."

        let listsFile = Path.ChangeExtension(out, ".lists")

        let packProjects =
            config.TestPacks
            |> List.map (fun p -> p.Name, TestLane.Selection.normalise p.Project)

        // The case count each pack's newest recorded run reported.
        let recordedCases () =
            match VerifyGate.commonGitDir root with
            | Ok dir ->
                let file = VerifyGate.Runs.path dir

                let runs, _ =
                    VerifyGate.Runs.parse (if File.Exists file then File.ReadAllText file else "")

                runs
                |> List.sortBy _.At
                |> List.collect _.Legs
                |> List.choose (fun l -> l.Cases |> Option.map (fun c -> l.Name, c))
                |> Map.ofList
            | Error _ -> Map.empty

        let graph =
            match Flags.value "--source" flags |> Option.defaultValue "declared" with
            | "declared" -> None
            | "graph" ->
                Some {
                    TestLane.Selection.GraphInputs.PackProjects = packProjects
                    TestLane.Selection.GraphInputs.Cases = recordedCases ()
                }
            | other ->
                failwithf "Select: `--source %s` is not a source; give `declared` (the default) or `graph`." other

        let family = TestLane.Selection.familyOf packProjects

        let map =
            match Flags.value "--map" flags |> Option.defaultValue CoverageMap.FileName with
            | "none" -> None
            | path when not (File.Exists(Path.Combine(root, path))) ->
                Trace.tracefn "Select: no coverage map at %s, so the derived source is empty." path
                None
            | path ->
                match CoverageMap.parse (File.ReadAllText(Path.Combine(root, path))) with
                | Error why -> failwithf "Select: %s: %s" path why
                | Ok(m, digest) ->
                    let head = headSha |> Option.defaultValue "HEAD"

                    let inHistory =
                        (Git.run root [ "merge-base"; "--is-ancestor"; m.Tree; head ]).ExitCode = 0

                    let age =
                        if inHistory then
                            let headTime =
                                System.DateTimeOffset.Parse(
                                    (Git.read root [ "show"; "-s"; "--format=%cI"; head ]).Trim()
                                )

                            Some(headTime - m.TreeTime)
                        else
                            None

                    let familyRows = family |> List.map fst |> set

                    Some {
                        TestLane.Selection.MapInputs.Map = m
                        TestLane.Selection.MapInputs.Digest = digest
                        TestLane.Selection.MapInputs.Path = TestLane.Selection.normalise path
                        TestLane.Selection.MapInputs.Age = age
                        TestLane.Selection.MapInputs.FamilyProjects =
                            packProjects |> List.filter (fst >> familyRows.Contains) |> List.map snd
                    }

        let manifest =
            TestLane.Selection.select {
                Base = baseSha
                Head = headSha
                Paths = paths
                Declared = Flags.value "--declared" flags |> Option.map lines |> Option.defaultValue []
                Packs = config.TestPacks |> List.map _.Name
                Family = family
                Graph = graph
                Map = map
                Read =
                    fun relative ->
                        let full = Path.Combine(root, relative)

                        if File.Exists full then
                            Some(File.ReadAllText full)
                        else
                            None
                Files = TestLane.Selection.filesUnder root
                ListsFile = listsFile
                Command =
                    "dotnet run --project Build.fsproj -- "
                    + String.concat " " (args |> Array.skipWhile ((<>) "Select"))
            }

        Directory.CreateDirectory(Path.GetDirectoryName out) |> ignore
        File.WriteAllText(out, TestLane.Selection.toJson manifest)

        File.WriteAllText(
            listsFile,
            TestLane.Lists.render
                (Some out)
                (manifest.Map |> Option.map (fun _ -> TestLane.Selection.mapLine manifest))
                manifest.Forced
                manifest.Lists
        )

        TestLane.Selection.summaryLines manifest |> List.iter (Trace.tracefn "%s")

        Trace.tracefn
            "▶ Select: wrote %s and %s. Run the lane with TOOLUP_TEST_LANE=affected and %s=%s."
            out
            listsFile
            TestLane.ListsVariableName
            listsFile)

    // The coverage map the `affected` lane derives lists from (`CoverageMap`):
    // each registered list of each Platform-family pack run alone, in its own
    // process, with the runtime's method-compilation events recorded from
    // before `main` through the startup hook.
    //
    // Usage: `dotnet run --project Build.fsproj -- Coverage [--run <row>,...]
    //   [--jobs <n>] [--out <map>]`
    //
    // Builds the family's packs, runs every list (`--jobs` processes at a
    // time, one by default), re-runs alone each list that failed or wrote no
    // record, and writes the map (default `test-coverage-map.json`) over
    // HEAD. A list still without a record fails the target: the map would
    // otherwise be silent about it. A tree with tracked changes is refused,
    // because the map names the commit it was recorded over. `--run` records
    // only the named rows, for a trial; the full map needs every member.
    Target.create "Coverage" (fun _ ->
        let root = Path.getFullName "."

        let out =
            Flags.value "--out" flags
            |> Option.defaultValue CoverageMap.FileName
            |> Path.GetFullPath

        let jobs =
            match Flags.value "--jobs" flags |> Option.map System.Int32.TryParse with
            | Some(true, n) when n > 0 -> n
            | Some _ -> failwith "Coverage: `--jobs` takes a positive whole number."
            | None -> 1

        let dirty =
            Git.read root [ "status"; "--porcelain"; "--untracked-files=no" ]
            |> Lines.ofOutput
            |> List.filter (fun l -> not (l.EndsWith CoverageMap.FileName))

        if not dirty.IsEmpty then
            failwithf
                "Coverage: the tree has tracked changes, so the map could not name the commit it was recorded over:\n%s"
                (String.concat "\n" dirty)

        let tree = (Git.read root [ "rev-parse"; "HEAD" ]).Trim()

        let treeTime =
            System.DateTimeOffset.Parse((Git.read root [ "show"; "-s"; "--format=%cI"; "HEAD" ]).Trim())

        let packProjects =
            config.TestPacks
            |> List.map (fun p -> p.Name, TestLane.Selection.normalise p.Project)

        let wanted =
            Flags.value "--run" flags
            |> Option.map (fun s -> s.Split(',') |> Array.map _.Trim() |> set)

        let rows =
            TestLane.Selection.familyOf packProjects
            |> List.map fst
            |> List.filter (fun row -> wanted |> Option.forall (fun w -> w.Contains row))
            |> List.map (fun row -> row, packProjects |> List.find (fst >> (=) row) |> snd)

        if rows.IsEmpty then
            failwith "Coverage: no Platform-family pack to record."

        // One scratch directory per checkout, so two worktrees never share one.
        let scratch =
            Scratch.root (
                "toolup-coverage-"
                + System.Convert
                    .ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes root))
                    .Substring(0, 8)
            )

        if Directory.Exists scratch then
            Directory.Delete(scratch, true)

        let clock = System.Diagnostics.Stopwatch.StartNew()

        let packs =
            rows
            |> List.map (fun (row, project) ->
                Proc.exec "dotnet" [ "build"; project; "--nologo"; "-v"; "q" ] root
                |> Proc.ensure
                |> ignore

                let dll =
                    match TestPackHost.resolveTargetPath project with
                    | Ok dll -> dll
                    | Error why -> failwithf "Coverage: %s" why

                let hook =
                    Path.Combine(Path.GetDirectoryName dll, "ToolUp.Platform.Tests.Support.dll")

                let dir = Path.Combine(scratch, row)

                let recordOne (index: int) : Result<CoverageMap.Recorded, string> =
                    let file = Path.Combine(dir, sprintf "%s-%d.json" row index)
                    let log = Path.Combine(scratch, sprintf "%s-%d.log" row index)

                    if File.Exists file then
                        File.Delete file

                    let result =
                        try
                            let r =
                                Proc.execWith
                                    {
                                        Proc.options with
                                            Redirect = true
                                            TraceCommand = false
                                            Timeout = Some(System.TimeSpan.FromMinutes 30.)
                                            Environment = [
                                                CoverageMap.OutVariableName, dir
                                                CoverageMap.ListVariableName, string index
                                                CoverageMap.RootVariableName, root
                                                CoverageMap.StartupHooksVariableName, hook
                                                TestLane.VariableName, ""
                                            ]
                                    }
                                    "dotnet"
                                    [ dll ]
                                    root

                            Directory.CreateDirectory scratch |> ignore
                            File.WriteAllText(log, r.StdOut + "\n" + r.StdErr)
                            Ok r.ExitCode
                        with ex ->
                            Error ex.Message

                    match result with
                    | Error why -> Error(sprintf "%s list %d: %s" row index why)
                    | Ok _ when File.Exists file -> CoverageMap.parseRecorded (File.ReadAllText file)
                    | Ok code ->
                        Error(sprintf "%s list %d wrote no record (exit %d); its output is in %s" row index code log)

                let first =
                    match recordOne 0 with
                    | Ok r -> r
                    | Error why -> failwithf "Coverage: %s" why

                Trace.tracefn "▶ Coverage: %s, %d list(s), %d at a time" row first.Count jobs

                let results = Array.create first.Count (Ok first)

                System.Threading.Tasks.Parallel.For(
                    1,
                    first.Count,
                    System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = jobs),
                    fun i -> results[i] <- recordOne i
                )
                |> ignore

                // A list that failed beside others may have failed for want of
                // something they held; it is run again alone before its record
                // stands, so a parallel collision never shrinks a list's files.
                for i in 0 .. first.Count - 1 do
                    match results[i] with
                    | Ok r when r.List |> Option.forall (fun l -> not l.Failed) -> ()
                    | _ -> results[i] <- recordOne i

                let records =
                    results
                    |> Array.toList
                    |> List.map (function
                        | Ok r -> r
                        | Error why -> failwithf "Coverage: %s" why)

                for r in records do
                    match r.List with
                    | Some l when l.Failed ->
                        Trace.traceImportant (
                            sprintf
                                "Coverage: %s list %d (%s) failed when run alone; its record stands"
                                row
                                r.Index
                                l.Label
                        )
                    | _ -> ()

                CoverageMap.packOf row records)

        let map: CoverageMap.Map = {
            Tree = tree
            TreeTime = treeTime
            MaxAgeDays = CoverageMap.MaxAgeDays
            Packs = packs
        }

        File.WriteAllText(out, CoverageMap.render map)

        for p in packs do
            Trace.tracefn
                "  %s: %d list(s), %d start-up file(s), %d file(s) executed by a list, %d failed"
                p.Row
                p.Lists.Length
                p.Startup.Length
                (p.Lists |> List.collect _.Files |> List.distinct |> List.length)
                (p.Lists |> List.filter _.Failed |> List.length)

        Trace.tracefn
            "▶ Coverage: wrote %s over %s (%s), %d file(s) seen, in %s"
            out
            tree
            (CoverageMap.digestOf map)
            (CoverageMap.seen map).Count
            (clock.Elapsed.ToString @"hh\:mm\:ss"))

    /// The variable that sends what a restore and a compile write beside the
    /// projects they reach (`obj/`, `bin/`) to `obj/<name>` in this
    /// repository instead, so a leg that compiles `src/` writes nothing another
    /// build reads. It covers a Fable compile, which restores and reads the
    /// projects through MSBuild.
    let ownArtifacts (name: string) =
        "ArtifactsPath", Path.Combine(__SOURCE_DIRECTORY__, "obj", name)

    // The Fable-tier test gate as ONE invocation.
    //
    // `VerifyAll` (in ToolUp.Platform.Build) covers the twelve .NET
    // Expecto packs. The client tier's harness is a different shape —
    // Fable-transpiled F# run under Node's built-in `node:test` — and
    // was until now a four-step recipe every caller reproduced by hand
    // from `CLAUDE.md`. Two transcriptions of one recipe drift; a single
    // target cannot, so CI and a developer necessarily run the same
    // thing.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyClientTier`
    //
    // The last step deliberately reads the TAP COUNTS, not just the exit
    // code (`nodeTestVerdict` above), and the `ClientTier` row's floor is a
    // LOWER BOUND the fold applies: adding a case never needs a companion
    // edit, and it fires only when the harness has collapsed rather than
    // shrunk — the exact shape of the local `--filter` incident that
    // silently matched 0 Expecto tests.
    //
    // The body is a function rather than the target's lambda so it can be
    // BOTH the standalone `VerifyClientTier` target and the `ClientTier` row
    // `VerifyAll` folds: one recipe, two entry points, no drift.
    let runVerifyClientTier () : Verdict =
        let testDir = Path.getFullName "src/ToolUp.AI.Client.Tests"

        let npm =
            Proc.onPath
                (sprintf
                    "VerifyClientTier: `%s` was not found on PATH. The Fable-tier harness needs the .NET SDK and Node.js (>= 20).")
                "npm"

        Trace.tracefn "▶ VerifyClientTier (1/4): dotnet tool restore"
        Proc.exec "dotnet" [ "tool"; "restore" ] testDir |> Proc.ensure |> ignore

        // `ci`, not `install` — the lockfile is committed, so this is the
        // reproducible form and it is the same one CI runs. Skipped when the
        // installed tree is the one this lockfile installed last time.
        Trace.tracefn "▶ VerifyClientTier (2/4): npm ci"
        ClientCache.npmCi npm testDir [ "--no-fund"; "--no-audit" ]

        // The harness's own restore graph, which its stylesheet case reads and
        // the compile below keys its cache on, is the solution build's. A run
        // with no build before it, or one older than the pins, restores it.
        let harness = Path.Combine(testDir, "ToolUp.AI.Client.Tests.fsproj")
        let assets = Path.Combine(testDir, "obj", "project.assets.json")

        if
            not (File.Exists assets)
            || [ harness; Path.getFullName "Directory.Packages.props" ]
               |> List.exists (fun f -> File.GetLastWriteTimeUtc f > File.GetLastWriteTimeUtc assets)
        then
            Proc.exec "dotnet" [ "restore"; harness; "--nologo" ] testDir
            |> Proc.ensure
            |> ignore

        // `--noCache` unless nothing under src/ (nor the build files, nor the
        // harness's restore graph) has changed since the last compile.
        Trace.tracefn "▶ VerifyClientTier (3/4): dotnet fable -o output"

        match
            ClientCache.fable (Path.getFullName ".") [ "src" ] testDir "output" [ ownArtifacts "gate-client-tier" ]
        with
        | 0 -> ()
        | code -> failwithf "VerifyClientTier: dotnet fable exited %d in %s." code testDir

        Trace.tracefn "▶ VerifyClientTier (4/4): node --test output/Program.js"

        // `--test-reporter=tap` is pinned rather than inherited: node
        // picks `spec` on a TTY and `tap` otherwise, and the summary
        // counts `nodeTestVerdict` reads only exist in the TAP form.
        nodeTest testDir [ "--import"; "./register-loader.mjs"; "output/Program.js" ]
        |> nodeTestVerdict "VerifyClientTier"

    Target.create "VerifyClientTier" (fun _ -> ensure "ClientTier" (runVerifyClientTier ()))

    /// The wire layer's Fable twin under node:test, after a Fable compile
    /// in the harness directory (the `fable-wire-smoke` job's second row).
    let runWireFable (dir: string) (entry: string) (label: string) : Verdict =
        let harness = Path.getFullName dir
        Trace.tracefn "▶ %s (1/3): dotnet tool restore" label
        Proc.exec "dotnet" [ "tool"; "restore" ] harness |> Proc.ensure |> ignore
        Trace.tracefn "▶ %s (2/3): dotnet fable -o output --noCache" label

        Proc.exec "dotnet" [ "fable"; "-o"; "output"; "--noCache" ] harness
        |> Proc.ensure
        |> ignore

        Trace.tracefn "▶ %s (3/3): node --test %s" label entry
        nodeTest harness [ entry ] |> nodeTestVerdict label

    // The same recipe is the `ClientTier` row of the gate manifest, folded by
    // `VerifyAll` beside the packs (outside the `pure` lane, and skipped
    // under `affected` when nothing in the client tier moved), so
    // `verify.ps1` cannot go green on a tree whose Fable tier does not
    // compile.

    // Every sample builds under a gate.
    //
    // `samples/` is not in the solution, so nothing compiled it:
    // `FormsAndAI.Server` was broken (FS0764) for a long stretch and no
    // gate noticed, and `samples/MinimalClient`'s Fable
    // compile "has never been a gate" (CLAUDE.md). This is that gate.
    //
    // Every `*.fsproj` under `samples/` is BUILT (`dotnet build`, one
    // project at a time, aggregated so a red run names every broken
    // sample rather than the first); every sample Fable compiles for the
    // browser is also TRANSPILED (`dotnet fable`), because a .NET build
    // cannot see what Fable refuses. Afterwards `SampleGate.reconcile`
    // compares what was built with an independent enumeration of the
    // directory, so a discovery that quietly found fewer projects goes
    // red rather than green — and a sample that is deliberately skipped
    // is named, with its reason, in `SampleGate.excluded`.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifySamples`
    let runVerifySamples () =
        let root = Path.getFullName "."
        let samplesDir = Path.Combine(root, "samples")
        let onDisk = SampleGate.discover root samplesDir
        let plan = SampleGate.plan onDisk SampleGate.excluded

        for stale in plan.StaleExclusions do
            Trace.traceError (sprintf "VerifySamples: exclusion `%s` names a project that is not on disk." stale)

        for ex in SampleGate.excluded do
            Trace.tracefn "▶ VerifySamples: excluding %s — %s" ex.Project ex.Reason

        // A Fable transpile of one sample costs ~1.5-2 minutes (it cracks
        // and compiles the whole client tier, ~400 source files), so the
        // six Fable samples are ~10 minutes: the FULL lane only. The fast
        // lane still BUILDS every sample on .NET and asserts the count.
        let transpile =
            match verifyLane with
            | TestLane.Lane.Full -> true
            | TestLane.Lane.Affected -> affectedClientTierMoved
            | TestLane.Lane.Pure
            | TestLane.Lane.Fast
            | TestLane.Lane.Preflight
            | TestLane.Lane.Prose -> false

        // Fable resolves its own tool from the nearest `.config/
        // dotnet-tools.json` above the directory it runs in, and it must
        // run IN the sample's directory: pointed at a project from
        // elsewhere (or with `--cwd`) it mis-resolves the Feliz
        // references and fails with hundreds of errors. So each Fable
        // sample carries its own manifest, and a Fable sample without one
        // is a named failure rather than a mystery one.
        let hasToolManifest (projDir: string) =
            let rec up (dir: DirectoryInfo) =
                if isNull dir || dir.FullName.Length <= root.Length then
                    false
                elif File.Exists(Path.Combine(dir.FullName, ".config", "dotnet-tools.json")) then
                    true
                else
                    up dir.Parent

            up (DirectoryInfo projDir)

        let built = ResizeArray<string>()
        let transpileDeferred = ResizeArray<string>()

        let legs =
            plan.ToBuild
            |> List.map (fun proj ->
                Aggregate.leg proj (fun () ->
                    Trace.tracefn "▶ VerifySamples: building %s" proj
                    built.Add proj

                    // One node: only the sample itself is out of date on the
                    // solution build's output, so more nodes start and find
                    // nothing to do, and hold memory beside the packs.
                    let build =
                        (Proc.exec "dotnet" [ "build"; proj; "-m:1"; "--nologo"; "-v:q" ] root).ExitCode

                    if build <> 0 then
                        build
                    elif SampleGate.isFableProject (File.ReadAllText(Path.Combine(root, proj))) then
                        let projDir = Path.GetDirectoryName(Path.Combine(root, proj))

                        if not transpile then
                            transpileDeferred.Add proj

                            Trace.tracefn
                                "▶ VerifySamples: %s is a Fable sample; transpile runs in the full lane only."
                                proj

                            0
                        elif not (hasToolManifest projDir) then
                            Trace.traceError (
                                sprintf
                                    "VerifySamples: %s is a Fable sample with no `.config/dotnet-tools.json` at or above its directory, so `dotnet fable` cannot run there. Add a manifest pinning `fable`."
                                    proj
                            )

                            1
                        else
                            Proc.exec "dotnet" [ "tool"; "restore" ] projDir |> ignore
                            Trace.tracefn "▶ VerifySamples: transpiling %s (Fable)" proj

                            // `-o output`, relative, and nothing else: an
                            // absolute output directory outside the sample
                            // makes Fable mis-resolve the Feliz references
                            // (hundreds of FS0039s, measured on 2026-09-29),
                            // which no sample deserves to be blamed for.
                            // `output/` is gitignored; it is removed either
                            // way so a gate run leaves the tree as it found it.
                            let outDir = Path.Combine(projDir, "output")
                            Shell.deleteDir outDir

                            try
                                (Proc.execWith
                                    {
                                        Proc.options with
                                            Environment = [ ownArtifacts "gate-samples" ]
                                    }
                                    "dotnet"
                                    [ "fable"; "-o"; "output"; "--noCache" ]
                                    projDir)
                                    .ExitCode
                            finally
                                Shell.deleteDir outDir
                    else
                        0))

        // The count leg is a leg of its own so a mismatch shows up in the
        // summary block by name, alongside any red sample.
        let legs =
            legs
            @ [
                Aggregate.leg "sample count matches the directory" (fun () ->
                    let findings = SampleGate.reconcile onDisk SampleGate.excluded (List.ofSeq built)

                    Trace.tracefn
                        "▶ VerifySamples: %d sample project(s) on disk, %d built, %d excluded; %d Fable transpile(s) deferred to the full lane."
                        onDisk.Length
                        built.Count
                        SampleGate.excluded.Length
                        transpileDeferred.Count

                    for f in findings do
                        Trace.traceError ("VerifySamples: " + f)

                    if List.isEmpty findings then 0 else 1)
            ]

        // The samples meant to RUN are run, after every build
        // leg, against the build just made (`--no-build`). A sample whose
        // exit code is its verdict (HelloWorld-AOT) could otherwise exit 1
        // under a green build gate, which is what happened. The run list is
        // checked against the build plan first, so a runnable that is not
        // built is a named finding rather than a run of a stale binary.
        let legs =
            legs
            @ [
                Aggregate.leg "runnable samples are all built" (fun () ->
                    let findings = SampleGate.runFindings plan SampleGate.runnable

                    for f in findings do
                        Trace.traceError ("VerifySamples: " + f)

                    if List.isEmpty findings then 0 else 1)
            ]
            @ (SampleGate.runnable
               |> List.filter (fun r -> List.contains r.Project plan.ToBuild)
               |> List.map (fun r ->
                   Aggregate.leg ("run " + r.Project) (fun () ->
                       Trace.tracefn "▶ VerifySamples: running %s — %s" r.Project r.Reason
                       (Proc.exec "dotnet" (SampleGate.runArguments r) root).ExitCode)))

        Aggregate.runAll "VerifySamples" "sample leg" legs

    Target.create "VerifySamples" (fun _ -> runVerifySamples ())

    // The analyser rule set runs over the SDK's own tree.
    //
    // `ToolUp.Remoting.Analyzers` carries the TUA containment rules
    // (container resolution outside registration, an `HttpClient` built
    // without the egress handler, `Async.RunSynchronously` outside an entry
    // point). This leg parses every tracked `src/**/*.fs` with them and
    // reconciles the sites against the committed inventory
    // (`src/ToolUp.Remoting.Analyzers/analyzer-inventory.json`), then checks
    // that `docs/platform/analyzer-rules.md` is the render of the rule
    // metadata. Any finding is red: a new site, an inventory entry the tree
    // no longer needs, a stale exclusion, a file that does not parse, a
    // hand-edited rule document.
    //
    // It runs the Remoting.Analyzers pack's built dll in its `--scan-tree`
    // mode: that exe already loads the analyser and the compiler service,
    // so this file takes no compiler dependency, and the build the packs
    // ran has produced it. One more `PASS` line in the summary, which the
    // `Analyzers` row of the gate manifest counts into CI's floor.
    //
    // `fast` and `full`, not `pure`: it reads the tree and asks git for the
    // tracked set, which is the opposite of the pure lane's claim. About
    // six seconds over ~1,700 in-scope files, so the fast lane keeps it —
    // a new site is cheapest to hear about before the merge.
    let runVerifyAnalyzers () =
        let project =
            "src/ToolUp.Remoting.Analyzers.Tests/ToolUp.Remoting.Analyzers.Tests.fsproj"

        match TestPackHost.resolveTargetPath project with
        | Error message ->
            Trace.traceError (sprintf "VerifyAll: Analyzers — %s" message)
            1
        | Ok dll ->
            let rendered =
                if Flags.has "--render" flags then
                    (Proc.exec
                        "dotnet"
                        [ dll; "--emit-rules-doc"; Path.getFullName "docs/platform/analyzer-rules.md" ]
                        ".")
                        .ExitCode
                else
                    0

            if rendered <> 0 then
                rendered
            else
                (Proc.exec "dotnet" [ dll; "--scan-tree"; Path.getFullName "." ] ".").ExitCode

    // Usage: `dotnet run --project Build.fsproj -- VerifyAnalyzers [--render]`,
    // after a build of the Remoting.Analyzers pack. `--render` first rewrites
    // `docs/platform/analyzer-rules.md` from the rule metadata; the inventory
    // is reconciled by hand from the findings the scan prints, never written.
    Target.create "VerifyAnalyzers" (fun _ ->
        match runVerifyAnalyzers () with
        | 0 -> ()
        | code -> failwithf "VerifyAnalyzers: the analyser run exited %d; its findings are printed above." code)

    // The browser-level smoke gate.
    //
    // The repo's REAL-BROWSER tier: co-editing across two contexts, an
    // offline edit that queues and replays, the team manager's invite
    // dialog and the command palette on a fixture page, and the shell run
    // as the HelloWorld sample serves it, its tree surfaces opened from its
    // own navigation.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyBrowserSmoke`
    //
    // ── Why it is a target of its own, and not a `TestPacks` entry ──
    //
    // Because `VerifyAll`'s wall-clock is a shared budget and this
    // launches browsers. The harness project is deliberately outside
    // `ToolUp.Forge.sln` AND outside `BuildConfig.TestPacks`, so the
    // default gate is untouched by construction rather than by
    // convention — there is no list a later edit could add it to by
    // accident.
    //
    // ── It cannot pass vacuously ────────────────────────────────────
    //
    // The scenarios are gated on a locally-installed Chromium and
    // report Pending, not Failed, without one (the `BrowserGate`
    // convention). That is right for a developer's
    // checkout and catastrophic for CI: a runner with no browser would
    // report every scenario skipped and the job green. So this body
    // reads the PASSED count out of the harness's JUnit summary and the
    // `BrowserSmoke` row's floor holds it — the same guard the `ClientTier`
    // row puts on its TAP counts, and for the same reason. Unlike that
    // one the floor is the EXACT current count rather than a slack lower
    // bound: there are twelve scenarios and each is expensive, so losing
    // one silently is exactly what this must catch. The floor is fourteen:
    // the harness's registration guard adds two passed cases to the twelve.
    // Adding or removing a scenario edits the row's floor in the same commit.
    let runVerifyBrowserSmoke () : Verdict =
        let fixtureDir = Path.getFullName "tests/BrowserSmoke/fixture"

        let harnessProject =
            Path.getFullName "tests/BrowserSmoke/ToolUp.BrowserSmoke.Tests/ToolUp.BrowserSmoke.Tests.fsproj"

        let onPath =
            Proc.onPath (
                sprintf
                    "VerifyBrowserSmoke: `%s` was not found on PATH. The harness needs the .NET SDK, Node.js (>= 20) and PowerShell 7 (for Playwright's browser installer)."
            )

        let npm = onPath "npm"

        // ── 0: the compile set this gate is CLAIMED to cover ────────
        //
        // `ToolUp.Offline.Client` reaches the Fable compiler
        // in CI HERE AND NOWHERE ELSE. Exactly two projects in the tree
        // reference it — this fixture and `samples/MinimalClient` — and
        // no CI job compiles the sample. (`ToolUp.Platform.Client` is
        // the better-covered case: `VerifyClientTier` already drives it
        // transitively through `ToolUp.AI.Client`. It is asserted below
        // anyway, because the fixture link-compiles the sample sources
        // that need it and because a gate should not depend on another
        // job's reference graph for a claim it makes about itself.)
        //
        // A dropped `<ProjectReference>` would therefore not fail — it
        // would NARROW this gate and stay green, which is the one
        // outcome a gate must never have. Assert the compile set
        // instead: a deliberate change to what this covers edits this
        // list, the CI table in the repo's CLAUDE.md and the tier table
        // in `docs/platform/testing-conventions.md`, in one commit.
        let fixtureProject = Path.combine fixtureDir "BrowserSmokeFixture.fsproj"

        if not (File.Exists fixtureProject) then
            failwithf
                "VerifyBrowserSmoke: the fixture project `%s` is missing. Nothing below can compile the client tiers this gate claims to cover."
                fixtureProject

        let fixtureProjectText = File.ReadAllText fixtureProject

        let gatedClientTiers = [ "ToolUp.Platform.Client"; "ToolUp.Offline.Client" ]

        let missingTiers =
            gatedClientTiers
            |> List.filter (fun tier ->
                not (fixtureProjectText.Contains(sprintf "%s\\%s.fsproj" tier tier))
                && not (fixtureProjectText.Contains(sprintf "%s/%s.fsproj" tier tier)))

        if not missingTiers.IsEmpty then
            failwithf
                "VerifyBrowserSmoke: the fixture no longer project-references %s. That does not fail this gate on its own — it SHRINKS it, silently, to whatever is left, while `docs/platform/testing-conventions.md` and CLAUDE.md still say those tiers are transpiled here. For ToolUp.Offline.Client there is no other CI transpile at all. Restore the reference in `%s`, or change what those two documents claim in the same commit."
                (String.concat " and " missingTiers)
                fixtureProject

        // ── 1-4: the page the browser will be pointed at ────────────
        //
        // `ci`, not `install` — the lockfile is committed, so the bundle
        // a CI run serves is reproducible from the tree. The Fable
        // compile and the Vite bundle are separate steps because they
        // fail differently: the first is an F# compile against the real
        // client tiers, the second is module resolution against the npm
        // tree.
        Trace.tracefn "▶ VerifyBrowserSmoke (1/7): dotnet tool restore (fixture)"
        Proc.exec "dotnet" [ "tool"; "restore" ] fixtureDir |> Proc.ensure |> ignore

        Trace.tracefn "▶ VerifyBrowserSmoke (2/7): npm ci (fixture)"

        Proc.exec npm [ "ci"; "--no-fund"; "--no-audit" ] fixtureDir
        |> Proc.ensure
        |> ignore

        Trace.tracefn "▶ VerifyBrowserSmoke (3/7): dotnet fable -o output --noCache (fixture)"

        Proc.exec "dotnet" [ "fable"; "-o"; "output"; "--noCache" ] fixtureDir
        |> Proc.ensure
        |> ignore

        Trace.tracefn "▶ VerifyBrowserSmoke (4/7): npm run build (fixture bundle)"
        Proc.exec npm [ "run"; "build" ] fixtureDir |> Proc.ensure |> ignore

        // ── 5: the shell the shell scenarios open ───────────────────
        //
        // The HelloWorld sample, run as its README runs it: the client
        // bundled under the development identity (the same variable selects
        // the server's profile, which exists in a Debug build only, so the
        // server is built Debug), and served by the server the scenarios
        // start on the sample's claimed port.
        let helloWorldDir = Path.getFullName "samples/HelloWorld"
        let helloWorldClient = Path.combine helloWorldDir "HelloWorld.Client"

        Trace.tracefn
            "▶ VerifyBrowserSmoke (5/7): the HelloWorld sample (npm ci, dotnet fable, vite build, server build)"

        Proc.exec "dotnet" [ "tool"; "restore" ] helloWorldDir |> Proc.ensure |> ignore

        Proc.exec npm [ "ci"; "--no-fund"; "--no-audit" ] helloWorldClient
        |> Proc.ensure
        |> ignore

        Proc.exec "dotnet" [ "fable"; "-o"; "output"; "--noCache" ] helloWorldClient
        |> Proc.ensure
        |> ignore

        Proc.execWith
            {
                Proc.options with
                    Environment = [ "TOOLUP_PROFILE", "helloworld-dev-identity" ]
            }
            npm
            [ "run"; "build" ]
            helloWorldClient
        |> Proc.ensure
        |> ignore

        Proc.exec
            "dotnet"
            [
                "build"
                Path.combine helloWorldDir "HelloWorld.Server/HelloWorld.Server.fsproj"
                "-c"
                "Debug"
                "--nologo"
            ]
            "."
        |> Proc.ensure
        |> ignore

        // ── 6: the harness, and the browser it drives ───────────────
        //
        // Built and then invoked as a DLL rather than through `dotnet
        // run --project`: that launch path intermittently
        // hangs before the suite starts, and a hang costs far more than
        // a failure because nothing about it says which it is.
        Trace.tracefn "▶ VerifyBrowserSmoke (6/7): build the harness + ensure Chromium"

        // Build FIRST, then ask. `-getProperty:TargetPath` makes MSBuild
        // EVALUATE the project and print the property without running
        // the build, so on a clean runner the query below answers with a
        // path to a dll that does not exist — which is exactly how the
        // `browser-smoke` job failed on every push from the day it
        // landed, while passing locally in worktrees whose harness had
        // already been built by an earlier step. The checked build here
        // is what `VerifyAll` does before its own per-pack queries.
        Proc.exec "dotnet" [ "build"; harnessProject; "--nologo" ] "."
        |> Proc.ensure
        |> ignore

        let targetPath =
            (Proc.redirected "dotnet" [ "build"; harnessProject; "--nologo"; "-getProperty:TargetPath" ] "."
             |> Proc.ensure)
                .StdOut.Trim()

        if String.isNullOrWhiteSpace targetPath || not (File.exists targetPath) then
            failwithf
                "VerifyBrowserSmoke: could not resolve the harness assembly (MSBuild reported %A). Nothing can run without it."
                targetPath

        // Playwright ships its installer beside the built assembly. Best
        // effort: a failure here is reported and not fatal, because the
        // floor check below turns "no browser" into a named failure with
        // a much better message than a download error. A machine whose
        // browser is already installed sets the skip variable to `1`: the
        // installer can remove other browser builds there, and the floor
        // still fails a run that finds no browser.
        let installer = Path.combine (Path.getDirectory targetPath) "playwright.ps1"

        let skipInstallVariable = "TOOLUP_BROWSER_SMOKE_SKIP_INSTALL"

        if Environment.environVarOrNone skipInstallVariable = Some "1" then
            Trace.tracefn
                "VerifyBrowserSmoke: %s=1, so the browser install is skipped and the browser already installed is used."
                skipInstallVariable
        elif File.exists installer then
            try
                Proc.exec (onPath "pwsh") [ installer; "install"; "chromium" ] "."
                |> Proc.ensure
                |> ignore
            with ex ->
                Trace.traceImportantfn
                    "VerifyBrowserSmoke: Playwright's Chromium install step failed (%s). Continuing — the scenario floor below will report it if no browser is available."
                    ex.Message

        Trace.tracefn "▶ VerifyBrowserSmoke (7/7): run the scenarios"

        // The counts come from the JUnit summary the harness writes, a
        // structured record: Expecto colours every count on its console
        // line, and a regex over that text once reported "the harness did
        // not run" on a run that passed every scenario.
        let summary =
            Path.Combine(Scratch.root "toolup-verifyall", "BrowserSmoke.junit.xml")

        match TestPackHost.runHarness "BrowserSmoke" targetPath summary, junitCounts summary with
        | Error why, _ -> Verdict.Fail why
        | Ok exitCode, Some(tests, failed, skipped) ->
            let passed = tests - failed - skipped
            Trace.tracefn ""
            Trace.tracefn "VerifyBrowserSmoke summary: %d passed, %d ignored." passed skipped

            if skipped > 0 then
                Trace.traceImportantfn
                    "VerifyBrowserSmoke: %d scenario(s) were skipped. A skipped scenario almost always means Chromium is not installed on this machine — run `pwsh %s install chromium`. Do not lower the row's floor to make this green."
                    skipped
                    installer

            if exitCode <> 0 then
                Verdict.Fail(sprintf "the harness exited %d." exitCode)
            else
                Verdict.Pass(Some passed)
        | Ok _, None ->
            Verdict.Fail
                "the harness wrote no JUnit summary — it did not run. The counts are checked rather than the exit status alone precisely because a harness that never started can still exit 0."

    Target.create "VerifyBrowserSmoke" (fun _ -> ensure "BrowserSmoke" (runVerifyBrowserSmoke ()))

    // ── The template clients: what the SDK bundle needs, and a bundle ──
    //
    // A template's client is a consumer of the SDK client bundle, so it has to
    // carry what that bundle needs: the npm packages its sources import, the
    // Vite plugins they need, and the element the shell mounts into. The SDK
    // publishes none of that as data, so the contract is read from where the
    // repository keeps it: the npm list and the plugin order from
    // `samples/MinimalClient` (the maintained consumer the browser-smoke
    // fixture and the Fable test harness already mirror), and the mount id
    // from the `Client.run` source. The check below holds every template
    // client to them; the bundle below proves the result builds.

    /// The maintained consumer whose `package.json` and `vite.config.mts` are
    /// the SDK client bundle's npm and plugin contract.
    let sdkClientContractDir = "samples/MinimalClient"

    /// The source that names the element `Client.run` mounts the shell into.
    let shellMountSource = "src/ToolUp.Platform.Client/Client/SDK.Client.fs"

    /// The function calls in a Vite config's `plugins: [ … ]` array, in order.
    let vitePluginCalls (configText: string) : string list =
        let text =
            configText.Split('\n')
            |> Array.map (fun line ->
                match line.IndexOf "//" with
                | -1 -> line
                | i -> line.Substring(0, i))
            |> String.concat "\n"

        match text.IndexOf "plugins:" with
        | -1 -> []
        | start ->
            let openAt = text.IndexOf('[', start)

            let rec close i depth =
                if i >= text.Length then
                    text.Length
                else
                    match text[i] with
                    | '[' -> close (i + 1) (depth + 1)
                    | ']' when depth = 1 -> i
                    | ']' -> close (i + 1) (depth - 1)
                    | _ -> close (i + 1) depth

            let body = text.Substring(openAt, close openAt 0 - openAt)

            [
                for m in System.Text.RegularExpressions.Regex.Matches(body, @"(?<![\w.$])([A-Za-z_$][\w$]*)\s*\(") ->
                    m.Groups[1].Value
            ]

    /// `{ name: spec }` of one section of a `package.json`, empty when absent.
    let packageSection (packageJson: string) (section: string) : Map<string, string> =
        use doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText packageJson)

        match doc.RootElement.TryGetProperty section with
        | true, deps ->
            deps.EnumerateObject()
            |> Seq.map (fun p -> p.Name, p.Value.GetString())
            |> Map.ofSeq
        | _ -> Map.empty

    /// The element id `Client.run` mounts into, read from its source; a
    /// source naming more than one id is refused, since a template can then
    /// be held to none of them.
    let shellMountId () : string =
        let ids =
            System.Text.RegularExpressions.Regex.Matches(File.ReadAllText shellMountSource, @"mountAt\s+""([^""]+)""")
            |> Seq.map _.Groups[1].Value
            |> Seq.distinct
            |> List.ofSeq

        match ids with
        | [ id ] -> id
        | _ ->
            failwithf
                "VerifyTemplates: %s names %d shell mount ids (%s), not one; the template clients cannot be held to it."
                shellMountSource
                ids.Length
                (String.concat ", " ids)

    /// Every template client under `templates/`, the same set the styling
    /// drift check covers: `templates/<template>/src/<App>-Client` with a
    /// `vite.config.mts`.
    let templateClientDirs () : string list =
        Directory.GetDirectories "templates"
        |> Array.collect (fun t ->
            let src = Path.Combine(t, "src")

            if Directory.Exists src then
                Directory.GetDirectories(src, "*-Client")
            else
                [||])
        |> Array.filter (fun d -> File.Exists(Path.Combine(d, "vite.config.mts")))
        |> Array.map (fun d -> d.Replace('\\', '/'))
        |> Array.sort
        |> List.ofArray

    /// What a template client lacks against the SDK client contract: an npm
    /// package or plugin the maintained consumer declares, at another spec or
    /// not at all; a plugin out of the canonical order; a mount element other
    /// than the shell's. One line per finding.
    let templateClientFindings (mountId: string) (clientDir: string) : string list =
        let canonPackage = Path.Combine(sdkClientContractDir, "package.json")
        let canonDeps = packageSection canonPackage "dependencies"
        let canonDev = packageSection canonPackage "devDependencies"

        let canonPlugins =
            vitePluginCalls (File.ReadAllText(Path.Combine(sdkClientContractDir, "vite.config.mts")))

        let package = Path.Combine(clientDir, "package.json")
        let deps = packageSection package "dependencies"
        let dev = packageSection package "devDependencies"

        let plugins =
            vitePluginCalls (File.ReadAllText(Path.Combine(clientDir, "vite.config.mts")))

        let missing section (canon: Map<string, string>) (have: Map<string, string>) = [
            for KeyValue(name, spec) in canon do
                match have.TryFind name with
                | Some s when s = spec -> ()
                | Some s -> sprintf "%s: %s '%s' is '%s' in %s/package.json" clientDir name s spec sdkClientContractDir
                | None ->
                    sprintf
                        "%s: %s lacks '%s' (%s in %s/package.json), which the SDK client bundle needs"
                        clientDir
                        section
                        name
                        spec
                        sdkClientContractDir
        ]

        // The canonical plugins must appear in the template's array in the
        // canonical order; the template may interleave its own.
        let rec subsequence canon have =
            match canon, have with
            | [], _ -> true
            | _, [] -> false
            | c :: cs, h :: hs when c = h -> subsequence cs hs
            | _, _ :: hs -> subsequence canon hs

        let pluginFindings =
            if subsequence canonPlugins plugins then
                []
            else
                [
                    sprintf
                        "%s: vite.config.mts plugins [%s] do not carry [%s] in that order (%s/vite.config.mts)"
                        clientDir
                        (String.concat ", " plugins)
                        (String.concat ", " canonPlugins)
                        sdkClientContractDir
                ]

        let html = File.ReadAllText(Path.Combine(clientDir, "index.html"))

        let mountFindings =
            if html.Contains(sprintf "id=\"%s\"" mountId) then
                []
            else
                [
                    sprintf
                        "%s: index.html has no element with id \"%s\", the id Client.run mounts the shell into (%s)"
                        clientDir
                        mountId
                        shellMountSource
                ]

        missing "dependencies" canonDeps deps
        @ missing "devDependencies" canonDev dev
        @ pluginFindings
        @ mountFindings

    /// One template client the gate instantiates and bundles. `Host` is the
    /// template an item template is added to, scaffolded first in the same
    /// directory; `Client` is the client directory in the scaffold.
    let bundledTemplateClients = [
        {|
            Template = "templates/platformsdk-application"
            ShortName = "platformsdk-application"
            Name = "GateApp"
            Args = [ "--port-server"; "9000"; "--port-client-vite"; "9080" ]
            Host =
                Some(
                    "templates/platformsdk-solution",
                    "platformsdk-solution",
                    [ "-n"; "GateHost"; "--skipRestore"; "true" ]
                )
            Client = "src/GateApp-Client"
        |}
        {|
            Template = "templates/platformsdk-dataplatform"
            ShortName = "platformsdk-dataplatform"
            Name = "GateData"
            Args = [ "--sdk-version"; TemplateGate.version; "--feed"; "../local-nuget-feed" ]
            Host = None
            Client = "src/GateData-Client"
        |}
        {|
            Template = "templates/platformsdk-solution"
            ShortName = "platformsdk-solution"
            Name = "GateSln"
            Args = [ "--skipRestore"; "true" ]
            Host = None
            Client = "src/GateSln-Client"
        |}
        {|
            Template = "templates/safer"
            ShortName = "toolup-safer"
            Name = "GateSafer"
            Args = [ "--toolUpSdkVersion"; TemplateGate.version; "--skipRestore"; "true" ]
            Host = None
            Client = "src/GateSafer-Client"
        |}
    ]

    /// Instantiate each template with a client outside the repository, install
    /// its npm packages, transpile it with Fable against the gate-version
    /// packages and bundle it with Vite. Every template is tried; the failures
    /// are reported together. It does not serve the bundle: the mount id is
    /// held statically by `templateClientFindings`.
    let bundleTemplateClients () =
        let feedDir = Path.getFullName TemplateGatePackages.verifyTemplates.Feed
        let packages = TemplateGate.privatePackagesFolder (Path.getFullName ".")
        System.Environment.SetEnvironmentVariable("NUGET_PACKAGES", packages)

        let npm =
            Proc.onPath
                (sprintf
                    "VerifyTemplates: `%s` was not found on PATH. Bundling a template client needs Node.js (>= 20).")
                "npm"

        let scratchRoot = Scratch.root "tu-tcb"

        // Each scaffold's nuget.config names `../local-nuget-feed`, the folder
        // feed beside an app; the gate's packages arrive through the restore
        // below, so the folder exists and stays empty, as it does in CI.
        Directory.ensure (Path.Combine(scratchRoot, "local-nuget-feed"))

        let bundle
            (tc:
                {|
                    Template: string
                    ShortName: string
                    Name: string
                    Args: string list
                    Host: (string * string * string list) option
                    Client: string
                |})
            =

            let scaffold = Path.Combine(scratchRoot, tc.Name)
            Shell.deleteDir scaffold
            Directory.ensure scaffold
            let started = System.Diagnostics.Stopwatch.StartNew()

            let step (what: string) (exe: string) (args: string list) (dir: string) =
                Trace.tracefn "▶ VerifyTemplates [%s]: %s" tc.Name what
                let r = Proc.exec exe args dir

                if r.ExitCode <> 0 then
                    failwithf "%s: %s exited %d" tc.Template what r.ExitCode

            let instantiate (templateDir: string) (shortName: string) (args: string list) =
                let path = Path.getFullName templateDir
                Proc.exec "dotnet" [ "new"; "uninstall"; path ] "." |> ignore
                step (sprintf "dotnet new install %s" templateDir) "dotnet" [ "new"; "install"; path ] "."

                try
                    step (sprintf "dotnet new %s" shortName) "dotnet" ([ "new"; shortName; "-o"; scaffold ] @ args) "."
                finally
                    Proc.exec "dotnet" [ "new"; "uninstall"; path ] "." |> ignore

            match tc.Host with
            | Some(hostDir, hostShort, hostArgs) -> instantiate hostDir hostShort hostArgs
            | None -> ()

            instantiate tc.Template tc.ShortName ([ "-n"; tc.Name ] @ tc.Args)
            let clientDir = Path.Combine(scaffold, tc.Client)
            let project = Path.Combine(clientDir, Path.GetFileName tc.Client + ".fsproj")

            if not (File.Exists project) then
                failwithf "%s: the scaffold has no client project at %s" tc.Template project

            step "dotnet tool restore" "dotnet" [ "tool"; "restore" ] clientDir

            // Restore pins the gate version as a global property, which wins
            // over the scaffold's own pin, and Fable reads that restore
            // (`--noRestore`) rather than re-resolving the scaffold's pin.
            step
                "dotnet restore (gate-version packages)"
                "dotnet"
                [
                    "restore"
                    project
                    sprintf "-p:ToolUpSdkVersion=%s" TemplateGate.version
                    sprintf "-p:RestoreAdditionalProjectSources=%s" feedDir
                    "-warnaserror:NU1603"
                ]
                clientDir

            // `ci` where the template commits a lock file, as its own launcher
            // installs; `install` where it commits none.
            let install =
                if File.Exists(Path.Combine(clientDir, "package-lock.json")) then
                    "ci"
                else
                    "install"

            step (sprintf "npm %s" install) npm [ install; "--no-fund"; "--no-audit" ] clientDir
            step "dotnet fable -o output" "dotnet" [ "fable"; "-o"; "output"; "--noRestore" ] clientDir
            step "npm run build (vite build)" npm [ "run"; "build" ] clientDir

            let dist = Path.Combine(clientDir, "dist", "index.html")

            if not (File.Exists dist) then
                failwithf "%s: vite build exited 0 and wrote no %s" tc.Template dist

            Trace.tracefn "▶ VerifyTemplates [%s]: bundled in %.0f s" tc.Name started.Elapsed.TotalSeconds
            Shell.deleteDir scaffold

        let failures = [
            for tc in bundledTemplateClients do
                try
                    bundle tc
                with e ->
                    Trace.traceErrorfn "VerifyTemplates [%s]: %s" tc.Name e.Message
                    yield sprintf "%s: %s" tc.Template e.Message
        ]

        // A failed scaffold is left in place for diagnosis; a clean run leaves nothing.
        if failures.IsEmpty then
            Shell.deleteDir scratchRoot
        else
            failwithf
                "VerifyTemplates: %d of %d template client(s) did not bundle (scaffolds kept under %s):\n  %s"
                failures.Length
                bundledTemplateClients.Length
                scratchRoot
                (String.concat "\n  " failures)

    // The template-content compile gate. Its rationale and its spec are
    // `TemplateGatePackages.verifyTemplates`; the mechanism is `TemplateGate.run`.
    // It first holds every template client to the canonical styling block and
    // pins (`client-styling/check-drift.ps1`), scoped to this repository so the
    // check reads the templates and nothing beside the clone, and to the SDK
    // client contract (`templateClientFindings`). After the compile it bundles
    // every template client from a fresh instantiation (`bundleTemplateClients`).
    let runVerifyTemplates () =
        let drift =
            Proc.exec
                "pwsh"
                [ "-NoProfile"; "-File"; "client-styling/check-drift.ps1"; "-Root"; "." ]
                __SOURCE_DIRECTORY__

        if drift.ExitCode <> 0 then
            failwithf
                "VerifyTemplates: client-styling/check-drift.ps1 exited %d; a template client has drifted from the canonical styling block or its pins (the lines above name which)."
                drift.ExitCode

        let templateDirectories =
            Directory.GetDirectories "templates"
            |> Array.map Path.GetFileName
            |> List.ofArray

        match TemplateGatePackages.unaccounted templateDirectories with
        | [] -> ()
        | missing ->
            failwithf
                "VerifyTemplates: templates/%s is built by no template gate and not named in TemplateGatePackages.ungated; gate it, or name it there with the reason."
                (String.concat ", templates/" missing)

        let mountId = shellMountId ()
        let clients = templateClientDirs ()

        let unbundled =
            clients
            |> List.filter (fun d ->
                not (
                    bundledTemplateClients
                    |> List.exists (fun tc -> d.StartsWith(tc.Template + "/"))
                ))
            |> List.map (
                sprintf "%s: a template client the bundle step does not instantiate; add it to bundledTemplateClients"
            )

        match unbundled @ List.collect (templateClientFindings mountId) clients with
        | [] -> Trace.tracefn "▶ VerifyTemplates: %d template client(s) carry the SDK client contract" clients.Length
        | findings ->
            findings |> List.iter (Trace.traceErrorfn "  %s")

            failwithf
                "VerifyTemplates: %d finding(s) against the SDK client contract (%s/package.json and vite.config.mts, and the shell mount id in %s); the lines above name each."
                findings.Length
                sdkClientContractDir
                shellMountSource

        TemplateGate.run TemplateGatePackages.verifyTemplates
        bundleTemplateClients ()

    Target.create "VerifyTemplates" (fun _ -> runVerifyTemplates ())

    // The three documentation gates live in `DocGates.fs`, which holds what
    // each checks and why. Each target here is its gate's verdict: the gate
    // prints its census and findings through the sink, and a refusal is the
    // target's failure.
    //
    //   dotnet run --project Build.fsproj -- VerifyDocSnippets [--update-baseline]
    //   dotnet run --project Build.fsproj -- VerifySourceCitations
    //   dotnet run --project Build.fsproj -- VerifyBlobResultsChecked [--root <dir>]
    //   dotnet run --project Build.fsproj -- VerifyRawControlBytes [--root <dir>]
    let docGateSink: DocGates.Sink = {
        Trace = Trace.trace
        Error = Trace.traceError
    }

    let docGateVerdict (cases: 'census -> int option) (result: Result<'census, DocGates.Refusal>) =
        match result with
        | Ok census -> Verdict.Pass(cases census)
        | Error refusal -> Verdict.Fail refusal.Message

    // The snippet gate's count is the blocks it compiled: its row's floor is
    // the high-water mark in `docs-snippets/corpus-floor.txt`.
    let runVerifyDocSnippets () =
        DocGates.docSnippets docGateSink __SOURCE_DIRECTORY__ flags Proc.redirected
        |> docGateVerdict (fun c -> Some c.Compiled)

    let runVerifySourceCitations () =
        DocGates.sourceCitations docGateSink __SOURCE_DIRECTORY__
        |> docGateVerdict (fun _ -> None)

    let runVerifyBlobResultsChecked () =
        DocGates.blobResultsChecked docGateSink __SOURCE_DIRECTORY__ flags
        |> docGateVerdict (fun _ -> None)

    let runVerifyRawControlBytes () =
        DocGates.rawControlBytes docGateSink __SOURCE_DIRECTORY__ flags
        |> docGateVerdict (fun _ -> None)

    /// A documentation gate's standalone target: a refusal fails it with the
    /// gate's own verdict line.
    let refuseUnlessPass (verdict: Verdict) =
        match verdict with
        | Verdict.Pass _ -> ()
        | Verdict.Fail reason
        | Verdict.Pending reason -> failwith reason

    Target.create "VerifyDocSnippets" (fun _ -> refuseUnlessPass (runVerifyDocSnippets ()))
    Target.create "VerifySourceCitations" (fun _ -> refuseUnlessPass (runVerifySourceCitations ()))
    Target.create "VerifyBlobResultsChecked" (fun _ -> refuseUnlessPass (runVerifyBlobResultsChecked ()))
    Target.create "VerifyRawControlBytes" (fun _ -> refuseUnlessPass (runVerifyRawControlBytes ()))

    // The registry of generated artefacts, `projections.json` (read by
    // `Projections` in Approval.fs, which ProjectionsTests holds to the tree),
    // and the render it drives here. `dev-scripts/regen.ps1 <stem>` reads the
    // same registry to regenerate a stem's rows.
    //
    //   dotnet run --project Build.fsproj -- Projections [--check]  refuse a .fantomasignore that is not the render
    //   dotnet run --project Build.fsproj -- Projections --render   write it
    Target.create "Projections" (fun _ ->
        let root = __SOURCE_DIRECTORY__
        let path = Path.Combine(root, ".fantomasignore")

        let rendered =
            ToolUp.Platform.Tests.Contracts.Projections.read root
            |> ToolUp.Platform.Tests.Contracts.Projections.renderFantomasIgnore

        if Flags.has "--render" flags then
            File.WriteAllText(path, rendered)
            Trace.tracefn "Projections: wrote .fantomasignore from projections.json."
        elif
            not (File.Exists path)
            || File.ReadAllText(path).Replace("\r\n", "\n") <> rendered
        then
            failwith
                "Projections: .fantomasignore is not the render of projections.json. Change the row, then run `dotnet run --project Build.fsproj -- Projections --render` and commit both."
        else
            Trace.tracefn "Projections: .fantomasignore is the render of projections.json.")

    // The scope grammar has ONE home: `ScopeKey` renders and parses every
    // storage container, and a hand-spelt container literal anywhere else
    // under `src/` is red. The scan, its rule and its diagnostics live in
    // `GateExceptions.fs`; the sites it excuses are the rows of the
    // `VerifyScopeLiterals` section of `gate-exceptions.json`, each with its
    // file, how many sites it excuses there, and why.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyScopeLiterals`
    //        `… -- VerifyScopeLiterals --root <dir>` scans `<dir>/src`
    //        against `<dir>/gate-exceptions.json` (a tree without the record
    //        excuses nothing), which is how the check is shown red on a
    //        planted literal without touching the tree. Also a leg of
    //        `VerifyAll` in the fast and full lanes.
    let runVerifyScopeLiterals (root: string) : int =
        GateExceptions.verifyScopeLiterals docGateSink root

    // ── VerifyAccessFallbacks — no site states `Unrestricted` from an absence ──
    //
    // An access context's module permissions are a closed type, and "every
    // module" is a stated case (`ModulePermissions.Unrestricted`) decided in
    // exactly three files: the type's own module (the named system and
    // scope-carrying contexts), the permission store (a team that never
    // configured permissions) and the scope-resolution middleware (a subject
    // in no team). A fourth production site constructing it — or the retired
    // `AccessContext.unrestricted` fallback a handler used for a request it
    // could not resolve — is red. A match arm reading the case (`|
    // ModulePermissions.Unrestricted ->`) is not a construction. Tests build
    // their contexts through the fixture and are not scanned (`*.Tests`
    // directories).
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyAccessFallbacks`
    //        `… -- VerifyAccessFallbacks --root <dir>` scans `<dir>`'s
    //        `src`, `samples` and `templates`. Also run by the `ScopeLiterals`
    //        leg of `VerifyAll`, in the fast and full lanes.
    let unrestrictedHomes = [
        "src/ToolUp.Platform.Core/Shared/Types/AccessContext.fs"
        "src/ToolUp.Platform.Server/Server/Scope/PermissionStore.fs"
        "src/ToolUp.Platform.Server/Server/Middleware.fs"
    ]

    /// Files that spell the old and new forms as TEXT, never as code: the
    /// codemod's rules match and rewrite them.
    let accessFallbackSpellers = [ "src/ToolUp.Platform.Build/Build/SDK.Codemod.fs" ]

    let runVerifyAccessFallbacks (root: string) : int =
        let rec walk (dir: string) = seq {
            for d in Directory.EnumerateDirectories dir do
                let name = Path.GetFileName d

                if
                    name <> "bin"
                    && name <> "obj"
                    && name <> "output"
                    && name <> "node_modules"
                    && not (name.EndsWith ".Tests")
                then
                    yield! walk d

            yield! Directory.EnumerateFiles(dir, "*.fs")
        }

        let roots =
            [ "src"; "samples"; "templates" ]
            |> List.map (fun d -> Path.Combine(root, d))
            |> List.filter Directory.Exists

        if roots.IsEmpty then
            Trace.traceError (
                sprintf
                    "VerifyAccessFallbacks: no src, samples or templates under %s — nothing scanned is not a pass."
                    root
            )

            1
        else
            let retired =
                System.Text.RegularExpressions.Regex @"\bAccessContext\.unrestricted\b"

            let stated =
                System.Text.RegularExpressions.Regex @"\bModulePermissions\.Unrestricted\b(?!\s*->)"

            // The request's principal is ONE item; these keys carried its
            // pieces separately and are retired. The principal's own key is
            // spelled only by its constant.
            let retiredKey =
                System.Text.RegularExpressions.Regex
                    "\"ToolUp\\.(User|UserId|Subject|StorageScope|ScopeResult|ModulePermissions|ModuleExposure|PlatformRole|PublicationGrants|ServiceAccountPermissions|AccessContext)\""

            let isComment (line: string) =
                let t = line.TrimStart()
                t.StartsWith "//" || t.StartsWith "(*"

            let files = roots |> Seq.collect walk |> Seq.toList

            let sites = [
                for file in files do
                    let rel = Paths.toSlash (Path.GetRelativePath(root, file))
                    let home = unrestrictedHomes |> List.contains rel

                    if not (accessFallbackSpellers |> List.contains rel) then
                        for i, line in File.ReadAllLines file |> Array.indexed do
                            if not (isComment line) then
                                if retired.IsMatch line then
                                    yield rel, i + 1, "the retired fallback", line.Trim()
                                elif not home && stated.IsMatch line then
                                    yield rel, i + 1, "Unrestricted stated outside its homes", line.Trim()
                                elif retiredKey.IsMatch line && not (rel.EndsWith "Shared/Types/AccessContext.fs") then
                                    yield rel, i + 1, "a retired request item key", line.Trim()
            ]

            Trace.tracefn ""
            Trace.tracefn "VerifyAccessFallbacks summary:"
            Trace.tracefn "  files scanned : %d" files.Length
            Trace.tracefn "  sites         : %d" sites.Length

            if sites.IsEmpty then
                Trace.tracefn
                    "VerifyAccessFallbacks: OK — no access fallback, and Unrestricted is stated only in its homes."

                0
            else
                for rel, line, what, text in sites do
                    Trace.traceError (sprintf "  %s:%d: %s: %s" rel line what text)

                Trace.traceError
                    "VerifyAccessFallbacks: a request with no resolved principal is served under `AccessContext.unresolved` (which grants nothing); work outside a request names `AccessContext.system` or `AccessContext.carrying`; `ModulePermissions.Unrestricted` is decided only where `unrestrictedHomes` says; and a request's identity, scope, user and grants are read from its ONE stamped principal (`AccessContext.ofItems` and its accessors), never from a key of their own. See docs/migrations/882-access-context-refuses.md."

                1

    Target.create "VerifyAccessFallbacks" (fun _ ->
        let root =
            match Flags.value "--root" flags with
            | Some r -> Path.GetFullPath r
            | None -> __SOURCE_DIRECTORY__

        match runVerifyAccessFallbacks root with
        | 0 -> ()
        | code -> failwithf "VerifyAccessFallbacks: exited %d; the sites are printed above." code)

    Target.create "VerifyScopeLiterals" (fun _ ->
        let root =
            match Flags.value "--root" flags with
            | Some r -> Path.GetFullPath r
            | None -> __SOURCE_DIRECTORY__

        match runVerifyScopeLiterals root with
        | 0 -> ()
        | code -> failwithf "VerifyScopeLiterals: exited %d; the sites are printed above." code)

    // The closure-fold is written once.
    //
    // `ComposeExtensions.ServiceConfig` is an option of a function, so every
    // contributor that wanted to add a registration used to fold by hand —
    // `match x.ServiceConfig with None -> Some f | Some g -> Some(fun s -> f (g s))`
    // — and the census before this phase found 66 copies across 33 files under
    // `src/`, plus four private `withServiceConfig` helpers and `run`'s
    // `appendRegistration`. The fold now lives once, as `ServiceConfig.append`
    // in `Server/Compose/ComposeExtensions.fs`; a companion contributes
    // through `Contribution.service`, a hook through `ServerApp.addServiceConfig`.
    //
    // The check is textual over every `.fs` under `src/` (tests included — a
    // test that folds by hand is the same copy): an option arm that rebuilds
    // `Some` from a composition with the arm's own function, in any of the
    // three spellings the tree used — `| Some g -> Some(fun s -> f (g s))`,
    // `| Some g -> Some(g >> f)`, `| Some g -> Some(f << g)`. The one allowed
    // site is `ComposeExtensions.fs`. A ZERO, not a ratchet: the sweep left
    // none, so any site is red.
    //
    // NOT SCANNED, deliberately: `templates/`. A template is consumer code
    // pinned to a released SDK by its own `sdk-version` default (the
    // dataplatform template defaults to 0.28.0), which predates
    // `ServiceConfig.append`; its two folds can move only when that pin does.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyServiceConfigFold`
    //        `… -- VerifyServiceConfigFold --root <dir>` scans `<dir>/src`
    //        (how the check is shown red on a planted fold without touching
    //        the tree). Also a leg of `VerifyAll` in the fast and full lanes.
    let runVerifyServiceConfigFold (root: string) : int =
        let srcDir = Path.Combine(root, "src")

        if not (Directory.Exists srcDir) then
            Trace.traceError (
                sprintf "VerifyServiceConfigFold: no `src` directory under %s — nothing to scan is not a pass." root
            )

            1
        else
            let rec walk (dir: string) = seq {
                for d in Directory.EnumerateDirectories dir do
                    let name = Path.GetFileName d

                    if name <> "bin" && name <> "obj" && name <> "output" && name <> "node_modules" then
                        yield! walk d

                yield! Directory.EnumerateFiles(dir, "*.fs")
            }

            let fold =
                System.Text.RegularExpressions.Regex(
                    @"\|\s*Some\s+(?<g>\w+)\s*->\s*Some\s*\(\s*(?:fun\s+(?<s>\w+)\s*->\s*\w+\s*\(\s*\k<g>\s+\k<s>\s*\)|\k<g>\s*>>\s*\w+|\w+\s*<<\s*\k<g>)\s*\)"
                )

            let sites = [
                for file in walk srcDir do
                    let rel = Path.GetRelativePath(root, file).Replace('\\', '/')

                    if not (rel.EndsWith "ToolUp.Platform.Server/Server/Compose/ComposeExtensions.fs") then
                        let text = File.ReadAllText file

                        for m in fold.Matches text do
                            let line = text.Substring(0, m.Index).Split('\n').Length
                            yield rel, line, m.Value.Trim()
            ]

            Trace.tracefn ""
            Trace.tracefn "VerifyServiceConfigFold summary:"
            Trace.tracefn "  hand-written folds : %d" sites.Length

            if sites.IsEmpty then
                Trace.tracefn ""

                Trace.tracefn
                    "VerifyServiceConfigFold: OK — the ServiceConfig fold occurs once, as ServiceConfig.append."

                0
            else
                Trace.tracefn ""

                for rel, line, text in sites do
                    Trace.traceError (sprintf "  %s:%d: %s" rel line text)

                Trace.traceError (
                    sprintf
                        "VerifyServiceConfigFold: %d hand-written fold(s) of an option of a function. Append a registration with `ServiceConfig.append` (ComposeExtensions.fs); a companion contributes with `ServerApp.addContribution (Contribution.service owner register)`, a hook with `ServerApp.addServiceConfig register`."
                        sites.Length
                )

                1

    Target.create "VerifyServiceConfigFold" (fun _ ->
        let root =
            match Flags.value "--root" flags with
            | Some r -> Path.GetFullPath r
            | None -> __SOURCE_DIRECTORY__

        match runVerifyServiceConfigFold root with
        | 0 -> ()
        | code -> failwithf "VerifyServiceConfigFold: exited %d; the sites are printed above." code)

    // The download allow-list: `BlobDocumentStore` is the one read-modify-write
    // policy in the server tier.
    //
    // A file under `src/ToolUp.Platform.Server/Server/` that calls
    // `IBlobStorage.Download` decides for itself what an absent blob, an
    // unreadable one and an undecodable one mean, which is the defect class the
    // document store exists to end (a fault read as "empty", then written back).
    // Every such file is a row of the `VerifyBlobDownloads` section of
    // `gate-exceptions.json`, with its reason: a named `home`, or `allowed`
    // until it moves onto the store. The rows only shrink: a file that calls
    // `Download` and has no row is red, and so is a row whose file no longer
    // calls it, so moving a store means deleting its row in the same commit.
    //
    // The scan is textual (`.Download(` or `.Download (`), over the server
    // tier's own sources; companions are outside it. A member DEFINITION
    // named `Download` (`member _.Download(`, a store's own verb) is not a
    // call and does not count.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyBlobDownloads`
    //        `… -- VerifyBlobDownloads --root <dir>` scans that tree, against
    //        the record at its root. Also run by the `ScopeLiterals` leg of
    //        `VerifyAll`, in every lane that runs it.
    let runVerifyBlobDownloads (root: string) : int =
        let serverDir = Path.Combine(root, "src", "ToolUp.Platform.Server", "Server")

        match Directory.Exists serverDir, GateExceptions.load root with
        | false, _ ->
            Trace.traceError (
                sprintf
                    "VerifyBlobDownloads: no `src/ToolUp.Platform.Server/Server` under %s — nothing to scan is not a pass."
                    root
            )

            1
        | true, Error reason ->
            Trace.traceError (sprintf "VerifyBlobDownloads: %s — an unreadable record is not a pass." reason)
            1
        | true, Ok record ->
            let download =
                System.Text.RegularExpressions.Regex(@"(?<!\bmember\s+\w+)\.Download\s*\(")

            let callers =
                Directory.EnumerateFiles(serverDir, "*.fs", SearchOption.AllDirectories)
                |> Seq.filter (fun file -> download.IsMatch(File.ReadAllText file))
                |> Seq.map (fun file -> Path.GetRelativePath(root, file).Replace('\\', '/'))
                |> Set.ofSeq

            let rows = GateExceptions.section GateExceptions.BlobDownloadsSection record
            let unlisted, stale = GateExceptions.blobDownloadFindings rows callers

            let allowed =
                rows
                |> List.filter (fun r -> r.Role = GateExceptions.BlobAllowed)
                |> List.map _.Path

            Trace.tracefn ""
            Trace.tracefn "VerifyBlobDownloads summary:"
            Trace.tracefn "  files calling IBlobStorage.Download : %d" callers.Count

            Trace.tracefn
                "  named homes                         : %d"
                (rows |> List.filter (fun r -> r.Role = GateExceptions.BlobHome)).Length

            Trace.tracefn "  still to move onto the store        : %d" (allowed |> List.filter callers.Contains).Length

            if unlisted.IsEmpty && stale.IsEmpty then
                Trace.tracefn ""

                Trace.tracefn
                    "VerifyBlobDownloads: OK — every Download caller is a named home or on the shrinking allow-list."

                0
            else
                Trace.tracefn ""

                for file in unlisted do
                    Trace.traceError (
                        sprintf
                            "  %s calls IBlobStorage.Download. Read and write its documents through BlobDocumentStore<'T> (BlobMapStore.fs) instead; the allow-list only shrinks."
                            file
                    )

                for file in stale do
                    Trace.traceError (
                        sprintf
                            "  %s is listed but no longer calls Download: delete its row from the %s section of %s."
                            file
                            GateExceptions.BlobDownloadsSection
                            GateExceptions.FileName
                    )

                1

    Target.create "VerifyBlobDownloads" (fun _ ->
        let root =
            match Flags.value "--root" flags with
            | Some r -> Path.GetFullPath r
            | None -> __SOURCE_DIRECTORY__

        match runVerifyBlobDownloads root with
        | 0 -> ()
        | code -> failwithf "VerifyBlobDownloads: exited %d; the files are printed above." code)

    // GenerateConfigReference — regenerate every projection of the config-key
    // registry (`ConfigKeys.keys`): `docs/reference/config-reference.md`,
    // `docs/reference/toolup.config.schema.json`, the Description column of
    // `docs/operations/env-vars.md`, and the generated region of
    // `DEPLOYMENT.md` (which keys refuse a typo, and what the boot seal
    // covers).
    //
    // It builds the Platform pack and runs its `ConfigReference` list in
    // regeneration mode, where each golden-file case writes its artefact
    // instead of comparing it. The gate is the same list run normally, in
    // every lane of the Platform pack under `VerifyAll`: a committed
    // projection that differs from the registry is red, naming this target.
    //
    // Usage: `dotnet run --project Build.fsproj -- GenerateConfigReference`
    Target.create "GenerateConfigReference" (fun _ ->
        let project = "src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj"

        Proc.exec "dotnet" [ "build"; project; "--nologo"; "-v:q" ] "."
        |> Proc.ensure
        |> ignore

        match TestPackHost.resolveTargetPath project with
        | Error message -> failwithf "GenerateConfigReference: %s" message
        | Ok dll ->
            Proc.execWith
                {
                    Proc.options with
                        Environment = [ "TOOLUP_APPROVE", "config-reference" ]
                }
                "dotnet"
                [ dll; "--filter-test-list"; "ConfigReference" ]
                "."
            |> Proc.ensure
            |> ignore

            Trace.tracefn
                "GenerateConfigReference: regenerated the reference, the schema, the operations descriptions and the DEPLOYMENT.md region. Commit them with the registry change.")

    // The Fuaran co-resolution rule and the co-build probe.
    //
    // This repository's Fuaran substrate floors (`FuaranCoreVersion`,
    // `FuaranCoreComputeVersion`), one per producing repository, against the
    // newest PUBLISHED Fuaran.UI release's:
    // a floor ahead of the UI tier's across a breaking boundary lifts every
    // consumer composing both onto a substrate its UI tier was not compiled for,
    // and nothing in this repository's own build can see it. The rule lives in
    // FuaranOneVersionPerFamily.fs (pure, proved offline in ToolUp.Platform.Build.Tests);
    // this half's three inputs are committed files, so the gate never fetches:
    //
    // - `Directory.Packages.props` — the pins;
    // - `fuaran-ui-floors.json` — the snapshot of the newest published Fuaran.UI
    //   release's floors, written only by `RefreshFuaranUiFloors`;
    // - `docs/platform/open-core-boundary.md` — the declared leads.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyFuaranOneVersionPerFamily`
    //        `… [--props <file>] [--snapshot <file>] [--boundary <file>]` reads
    //        the named file instead (how the rule is shown red on a planted
    //        drift without touching the tree).
    let fuaranFloorsFile = Path.Combine(__SOURCE_DIRECTORY__, "fuaran-ui-floors.json")

    let readFuaranSnapshot (path: string) =
        match FuaranOneVersionPerFamily.snapshotOfJson (File.ReadAllText path) with
        | Ok s -> s
        | Error e -> failwithf "%s: %s" path e

    let runVerifyFuaranFloors (propsPath: string) (snapshotPath: string) (boundaryPath: string) : int =
        let inputs =
            match
                FuaranOneVersionPerFamily.pinsOfPackagesProps (File.ReadAllText propsPath),
                FuaranOneVersionPerFamily.snapshotOfJson (File.ReadAllText snapshotPath),
                FuaranOneVersionPerFamily.leadsOfMarkdown (File.ReadAllText boundaryPath)
            with
            | Ok pins, Ok snapshot, Ok leads -> Ok(pins, snapshot, leads)
            | pins, snapshot, leads ->
                Error [
                    match pins with
                    | Error es -> yield! es |> List.map (sprintf "%s: %s" propsPath)
                    | Ok _ -> ()
                    match snapshot with
                    | Error e -> yield sprintf "%s: %s" snapshotPath e
                    | Ok _ -> ()
                    match leads with
                    | Error e -> yield sprintf "%s: %s" boundaryPath e
                    | Ok _ -> ()
                ]

        match inputs with
        | Error errors ->
            for e in errors do
                Trace.traceError ("VerifyFuaranOneVersionPerFamily: " + e)

            1
        | Ok(pins, snapshot, leads) ->
            let verdicts = FuaranOneVersionPerFamily.evaluate pins snapshot leads
            Trace.tracefn ""
            Trace.tracefn "VerifyFuaranOneVersionPerFamily: against the published Fuaran.UI %s" snapshot.Release

            for v in verdicts do
                match FuaranOneVersionPerFamily.severity v with
                | FuaranOneVersionPerFamily.Pass -> Trace.tracefn "  ok      %s" (FuaranOneVersionPerFamily.describe v)
                | FuaranOneVersionPerFamily.Warning ->
                    Trace.traceImportant ("  warning " + FuaranOneVersionPerFamily.describe v)
                | FuaranOneVersionPerFamily.Refusal ->
                    Trace.traceError ("  REFUSED " + FuaranOneVersionPerFamily.describe v)

            match FuaranOneVersionPerFamily.refusals verdicts with
            | [] ->
                Trace.tracefn
                    "VerifyFuaranOneVersionPerFamily: OK — every Fuaran floor resolves beside the published UI tier."

                0
            | refused ->
                Trace.traceError (sprintf "VerifyFuaranOneVersionPerFamily: %d refusal(s), named above." refused.Length)
                1

    // The second rule: every restore graph of every solution project holds each
    // substrate family (a producing repository) at one version, read from the
    // `obj/project.assets.json` the solution build's restore wrote (verify.ps1
    // builds before any leg). A project with no assets file, and a Fuaran package
    // whose producing repository the rule does not record, is a refusal, never a
    // skip: the rule cannot decide a graph it cannot read or place.
    let fuaranGraphRefusals (name: string) (assets: string) : string list =
        if not (File.Exists assets) then
            [ sprintf "%s: %s does not exist; restore it first" name assets ]
        else
            match FuaranOneVersionPerFamily.graphsOfAssets (File.ReadAllText assets) with
            | Error e -> [ sprintf "%s: %s" assets e ]
            | Ok graphs -> [
                for framework, graph in graphs do
                    let label =
                        if graphs.Length > 1 then
                            sprintf "%s (%s)" name framework
                        else
                            name

                    yield!
                        FuaranOneVersionPerFamily.mixedFamilies label graph
                        |> List.map FuaranOneVersionPerFamily.describeMixed

                    yield! FuaranOneVersionPerFamily.unplacedInGraph label graph
              ]

    let runVerifyOneSubstrateVersion (root: string) : int =
        let projects =
            Gate.solutionProjects (File.ReadAllText(Path.Combine(root, "ToolUp.Forge.sln")))

        let findings = [
            for project in projects do
                yield!
                    fuaranGraphRefusals
                        (Path.GetFileNameWithoutExtension project)
                        (Path.Combine(root, Path.GetDirectoryName project, "obj", "project.assets.json"))
        ]

        match findings with
        | [] ->
            Trace.tracefn
                "VerifyFuaranOneVersionPerFamily: OK — every restore graph of the %d solution projects holds one version of each of %s."
                projects.Length
                (String.concat " and " FuaranOneVersionPerFamily.substrateFamilies)

            0
        | found ->
            for f in found do
                Trace.traceError ("  REFUSED " + f)

            Trace.traceError (
                sprintf "VerifyFuaranOneVersionPerFamily: %d restore graph refusal(s), named above." found.Length
            )

            1

    // The one body of the rule, which the `VerifyFuaranOneVersionPerFamily`
    // target and the gate leg of the same name both run: the floors beside the
    // published Fuaran.UI, then every restore graph, both halves always, so a
    // red floor never hides a red graph.
    let runVerifyFuaranOneVersionPerFamily (propsPath: string) (snapshotPath: string) (boundaryPath: string) : int =
        let floors = runVerifyFuaranFloors propsPath snapshotPath boundaryPath
        let graphs = runVerifyOneSubstrateVersion __SOURCE_DIRECTORY__
        max floors graphs

    let fuaranBoundaryFile =
        Path.Combine(__SOURCE_DIRECTORY__, "docs", "platform", "open-core-boundary.md")

    let fuaranPropsFile = Path.Combine(__SOURCE_DIRECTORY__, "Directory.Packages.props")

    Target.create "VerifyFuaranOneVersionPerFamily" (fun _ ->
        let file name fallback =
            Flags.value name flags
            |> Option.map Path.GetFullPath
            |> Option.defaultValue fallback

        match
            runVerifyFuaranOneVersionPerFamily
                (file "--props" fuaranPropsFile)
                (file "--snapshot" fuaranFloorsFile)
                (file "--boundary" fuaranBoundaryFile)
        with
        | 0 -> ()
        | code -> failwithf "VerifyFuaranOneVersionPerFamily: exited %d; the verdicts are printed above." code)

    // nuget.org's flat container: the text at `url`, None where it serves
    // nothing there, and a raise for any other answer or none.
    let nugetOrgClient =
        lazy (new System.Net.Http.HttpClient(Timeout = System.TimeSpan.FromSeconds 60.0))

    let nugetOrgText (url: string) : string option =
        use response = block (nugetOrgClient.Value.GetAsync url)

        if response.IsSuccessStatusCode then
            Some(block (response.Content.ReadAsStringAsync()))
        elif response.StatusCode = System.Net.HttpStatusCode.NotFound then
            None
        else
            failwithf "%s answered %d." url (int response.StatusCode)

    // Every version nuget.org lists for Fuaran.UI, or why it could not be asked.
    let publishedFuaranUiVersions () : Result<string list, string> =
        try
            match nugetOrgText (PublishedSmoke.flatContainerIndexUrl "Fuaran.UI") with
            | Some json ->
                use doc = System.Text.Json.JsonDocument.Parse json

                doc.RootElement.GetProperty("versions").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq
                |> Ok
            | None -> Error "nuget.org does not list Fuaran.UI"
        with e ->
            Error(e.GetBaseException().Message)

    // The snapshot's ONE writer. Reads nuget.org's flat container: the newest
    // released Fuaran.UI, or `--release <v>`, refused when nuget.org does not
    // serve it, and every tier package's nuspec at that version. Run it when a
    // Fuaran.UI release ships (and when the rule says the snapshot is behind a
    // pin), then commit the file.
    //
    // Usage: `dotnet run --project Build.fsproj -- RefreshFuaranUiFloors [--release <v>]`
    Target.create "RefreshFuaranUiFloors" (fun _ ->
        let registry = "https://api.nuget.org/v3-flatcontainer/"

        let release =
            match
                publishedFuaranUiVersions ()
                |> Result.bind (FuaranOneVersionPerFamily.chooseRelease (Flags.value "--release" flags))
            with
            | Ok r -> r
            | Error e -> failwith ("RefreshFuaranUiFloors: " + e)

        let packages =
            FuaranOneVersionPerFamily.uiTierPackages
            |> List.map (fun id ->
                let lower = id.ToLowerInvariant()

                match nugetOrgText (sprintf "%s%s/%s/%s.nuspec" registry lower release lower) with
                | Some nuspec -> id, FuaranOneVersionPerFamily.floorsOfNuspec nuspec
                | None ->
                    failwithf
                        "RefreshFuaranUiFloors: %s %s is not published; the tier releases together, so the snapshot is not written."
                        id
                        release)
            |> Map.ofList

        let snapshot: FuaranOneVersionPerFamily.UiSnapshot = {
            Release = release
            Packages = packages
        }

        let json = FuaranOneVersionPerFamily.snapshotToJson snapshot registry

        let previous =
            if File.Exists fuaranFloorsFile then
                File.ReadAllText fuaranFloorsFile
            else
                ""

        if previous = json then
            Trace.tracefn "RefreshFuaranUiFloors: unchanged — Fuaran.UI %s." release
        else
            File.WriteAllText(fuaranFloorsFile, json)
            Trace.tracefn "RefreshFuaranUiFloors: wrote fuaran-ui-floors.json for Fuaran.UI %s. Commit it." release)

    // Each type and member reference that every resolved package `isSubject`
    // names makes into a Fuaran assembly, resolved against the Fuaran assemblies
    // the same graph resolved. `isSubject` holds of every Fuaran package. One
    // verdict line per package.
    let scanFuaranBindings
        (label: string)
        (isSubject: string -> bool)
        (folder: string, resolved: FuaranRuntimeBinding.ResolvedPackage list)
        : int =
        let subjects = resolved |> List.filter (fun p -> isSubject p.Id) |> List.sortBy _.Id

        let dir (p: FuaranRuntimeBinding.ResolvedPackage) = Path.Combine(folder, p.Path)

        let images = [
            for p in subjects do
                for dll in p.Runtime do
                    p, File.ReadAllBytes(Path.Combine(dir p, dll))
        ]

        let owners =
            images
            |> List.map (fun (p, bytes) -> FuaranRuntimeBinding.assemblyNameOf bytes, p)
            |> Map.ofList

        let ix =
            images
            |> List.filter (fun (p, _) -> FuaranOneVersionPerFamily.isFuaranId p.Id)
            |> List.map snd
            |> FuaranRuntimeBinding.index

        let verdicts = [
            for p in subjects do
                let nuspec = Path.Combine(dir p, p.Id.ToLowerInvariant() + ".nuspec")

                let verdict: FuaranRuntimeBinding.PackageVerdict = {
                    Package = p
                    BuiltOn =
                        if File.Exists nuspec then
                            FuaranOneVersionPerFamily.floorsOfNuspec (File.ReadAllText nuspec)
                        else
                            Map.empty
                    Reports = [
                        for owner, bytes in images do
                            if owner = p then
                                FuaranRuntimeBinding.scan ix FuaranRuntimeBinding.isFuaranAssembly bytes
                    ]
                }

                verdict
        ]

        Trace.tracefn ""

        Trace.tracefn "%s: %d package(s) scanned, %d assembly(ies)" label subjects.Length images.Length

        for v in verdicts do
            if FuaranRuntimeBinding.isRefused v then
                Trace.traceError ("  REFUSED " + FuaranRuntimeBinding.describeVerdict v)

                for r in v.Reports do
                    for f in r.Findings do
                        Trace.traceError ("          " + FuaranRuntimeBinding.describeFinding owners.TryFind v f)
            else
                Trace.tracefn "  ok      %s" (FuaranRuntimeBinding.describeVerdict v)

            for r in v.Reports do
                for u in r.Unverified do
                    Trace.tracefn "          unverified: %s: %s" r.Assembly u

        match verdicts |> List.filter FuaranRuntimeBinding.isRefused with
        | [] ->
            Trace.tracefn "%s: OK — every Fuaran reference of every scanned package binds." label

            0
        | refused ->
            Trace.traceError (
                sprintf
                    "%s: %d package(s) refused, named above: each would fail at run time on the reference shown."
                    label
                    refused.Length
            )

            1

    // The co-build probe: the shapes that failed, built and run for real. A
    // scratch consumer composing the fact tier and the packages that build charts
    // (ToolUp.Facts.Presentation.Server + ToolUp.InterPlatform, and
    // ToolUp.Facts.Client) beside the published Fuaran.UI +
    // Fuaran.UI.Renderer.Server (server) and Fuaran.UI.Renderer (client) restores,
    // builds on .NET, builds and encodes each chart kind the packed assemblies
    // emit, and Fable-compiles its client, from this tree's own packs plus
    // nuget.org and nothing else. Both restore graphs are held to one version per
    // substrate family, and every ToolUp and Fuaran assembly in them to the scan
    // `VerifyFuaranRuntimeBinding` makes over the pins, which reaches the calls
    // the run does not.
    //
    // In the template gates' shape: the tree's closure is packed at a throwaway
    // version into a scratch feed, the consumer restores into a package folder
    // private to this checkout (under obj/), and the consumer lives OUTSIDE the
    // repository with a nuget.config that clears every inherited source, so no
    // machine-local feed can paper over a missing package. Only the throwaway
    // `toolup.*` entries are evicted between runs: every other package in the
    // folder is a published, immutable version. A downgrade (NU1605) and a
    // fallback past the throwaway version (NU1603) are errors.
    //
    // A leg of `VerifyAll` in the FULL lane: the defect is introduced by a commit
    // that moves a floor, not by a release tag, so it is gated where every
    // landing is. Not in `fast`: it packs the closure and runs a Fable compile,
    // minutes the fast lane exists to save.
    //
    // A landing and a release are asked different questions. The leg probes the
    // release the committed snapshot names, so what refuses a landing is always in
    // the tree it lands; a newer published release, or a registry that did not
    // answer, is printed as UNVERIFIED and refuses nothing. A release
    // (`VerifyReleaseChannel`, which passes `newest`) refuses both.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyFuaranPublishedConsumerBuild`
    //        `… --ui-version <v>` probes another published Fuaran.UI (default:
    //        the snapshot's release), and `--ui-version newest` asks the
    //        release's question; `… --toolup-version <v>` restores a PUBLISHED
    //        ToolUp release from nuget.org instead of packing the tree (how a
    //        past release is shown red or green).
    let publishedConsumerBuildVersion = "0.0.0-publishedconsumerbuild"

    /// Twelve hex digits of this checkout's path: a gate's scratch directory
    /// outside the repository carries it, so two worktrees never share one.
    let checkoutKey =
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(__SOURCE_DIRECTORY__.ToLowerInvariant())
        )
        |> System.Convert.ToHexString
        |> _.Substring(0, 12).ToLowerInvariant()

    let publishedConsumerBuildRoots = [
        "src/ToolUp.Facts.Presentation.Server/ToolUp.Facts.Presentation.Server.fsproj"
        "src/InterPlatform/InterPlatform.fsproj"
        "src/ToolUp.Facts.Client/ToolUp.Facts.Client.fsproj"
    ]

    /// The `--ui-version` that asks for the newest published release, and refuses
    /// when the snapshot does not name it.
    let newestPublishedUi = "newest"

    let runVerifyFuaranPublishedConsumerBuild (uiVersion: string option) (toolUpVersion: string option) =
        let root = __SOURCE_DIRECTORY__
        let named = uiVersion |> Option.filter (fun v -> v <> newestPublishedUi)

        let ui, untested =
            match named with
            | Some v -> v, None
            | None ->
                let snapshot = readFuaranSnapshot fuaranFloorsFile

                snapshot.Release,
                publishedFuaranUiVersions ()
                |> FuaranOneVersionPerFamily.standingOf snapshot
                |> FuaranOneVersionPerFamily.describeStanding snapshot

        match untested with
        | Some why when uiVersion = Some newestPublishedUi ->
            failwithf "VerifyFuaranPublishedConsumerBuild: refused. %s" why
        | _ -> ()

        let feedDir = Path.Combine(root, "obj", "fuaran-publishedconsumerbuild-feed")
        let packages = Path.Combine(root, "obj", "fuaran-publishedconsumerbuild-packages")

        let scratch = Scratch.root ("toolup-fuaran-publishedconsumerbuild-" + checkoutKey)

        // The tool resolver cache is machine-wide (`~/.dotnet/toolResolverCache`)
        // and records the path a local tool was restored to. Restored under this
        // leg's private NUGET_PACKAGES, the Fable entry pointed into a worktree's
        // `obj/`; once that worktree was removed, every `dotnet fable` on the
        // machine answered "Run dotnet tool restore" while restore kept reporting
        // success. The cache lives in the scratch directory instead, and goes
        // with it. A fresh CLI home also makes the SDK's first run append
        // `<home>/.dotnet/tools` to the USER-scope PATH, where it outlives the
        // scratch directory: one entry per run, until the PATH passed cmd.exe's
        // 8,191-character limit and npm postinstall scripts could not find
        // `node`. DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false stops the write.
        let cliHome = Path.Combine(scratch, "cli-home")

        let run (workDir: string) (exe: string) (argv: string list) =
            let result =
                Proc.execWith
                    {
                        Proc.options with
                            Environment = [
                                "NUGET_PACKAGES", packages
                                "DOTNET_CLI_HOME", cliHome
                                "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "false"
                            ]
                            Redirect = true
                    }
                    exe
                    argv
                    workDir

            let output = result.StdOut + result.StdErr
            printfn "%s" output

            if
                result.ExitCode <> 0
                && FuaranOneVersionPerFamily.PublishedConsumerBuild.isSubstrateMismatch output
            then
                Trace.traceError (
                    sprintf
                        "VerifyFuaranPublishedConsumerBuild: the FS0193 class — the ToolUp packages at %s beside the published Fuaran.UI %s resolve a Fuaran assembly one side was not compiled against."
                        (toolUpVersion |> Option.defaultValue "this tree")
                        ui
                )

                for missing in FuaranOneVersionPerFamily.PublishedConsumerBuild.missingMembers output do
                    Trace.traceError ("  REFUSED " + missing)

            result.ExitCode

        let toolUp =
            match toolUpVersion with
            | Some v -> v
            | None ->
                // The closure, walked from the two roots' ProjectReferences, so a
                // reference added to the fact tier is packed by the commit that
                // adds it.
                let closure =
                    let seen =
                        System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)

                    let rec walk (proj: string) =
                        if seen.Add proj then
                            let doc = System.Xml.Linq.XDocument.Load proj

                            for r in doc.Descendants() do
                                if r.Name.LocalName = "ProjectReference" then
                                    let inc = r.Attribute(System.Xml.Linq.XName.Get "Include")

                                    if not (isNull inc) then
                                        // An `Include` is spelt with backslashes in most of
                                        // the tree; MSBuild reads it on every OS, and so
                                        // must this walk (the gate ran only on Windows
                                        // before this line).
                                        let rel = inc.Value.Replace('\\', Path.DirectorySeparatorChar)
                                        walk (Path.GetFullPath(Path.Combine(Path.GetDirectoryName proj, rel)))

                    for r in publishedConsumerBuildRoots do
                        walk (Path.GetFullPath(Path.Combine(root, r)))

                    List.ofSeq seen

                Shell.deleteDir feedDir
                Directory.ensure feedDir

                // The closure is built ONCE, from its two roots, as `dotnet pack`
                // would build it (Release, the throwaway version, the source
                // revision a pack stamps); each pack then packages that build
                // (`--no-build`) instead of re-walking the closure per project.
                // Its output is a directory of this leg's own, so the version
                // it stamps never reaches the build the other legs read.
                let stamped = [
                    "-c"
                    "Release"
                    sprintf "-p:Version=%s" publishedConsumerBuildVersion
                    "--artifacts-path"
                    Path.Combine(root, "obj", "fuaran-publishedconsumerbuild-build")
                    "--nologo"
                ]

                for proj in publishedConsumerBuildRoots do
                    Trace.tracefn
                        "▶ VerifyFuaranPublishedConsumerBuild: building %s @ %s (Release)"
                        proj
                        publishedConsumerBuildVersion

                    Proc.exec "dotnet" ([ "build"; proj; "-p:StampSourceRevision=true" ] @ stamped) root
                    |> Proc.ensure
                    |> ignore

                for proj in closure do
                    Trace.tracefn
                        "▶ VerifyFuaranPublishedConsumerBuild: packing %s @ %s"
                        (Path.GetRelativePath(root, proj))
                        publishedConsumerBuildVersion

                    Proc.exec "dotnet" ([ "pack"; proj; "--no-build"; "-o"; feedDir ] @ stamped) root
                    |> Proc.ensure
                    |> ignore

                publishedConsumerBuildVersion

        // Evict the throwaway version only; the folder is this checkout's own.
        Directory.ensure packages

        for dir in Directory.EnumerateDirectories(packages, "toolup.*") do
            Shell.deleteDir dir

        Shell.deleteDir scratch
        let serverDir = Path.Combine(scratch, "Server")
        let clientDir = Path.Combine(scratch, "Client")
        Directory.ensure serverDir
        Directory.ensure (Path.Combine(clientDir, ".config"))
        Directory.ensure cliHome

        let ownFeed =
            match toolUpVersion with
            | None -> Some(feedDir.Replace('\\', '/'))
            | Some _ -> None

        let fableVersion =
            let manifest =
                Path.Combine(root, "samples", "MinimalClient", ".config", "dotnet-tools.json")

            use doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText manifest)
            doc.RootElement.GetProperty("tools").GetProperty("fable").GetProperty("version").GetString()

        File.WriteAllText(
            Path.Combine(scratch, "nuget.config"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.nugetConfig ownFeed
        )

        File.WriteAllText(
            Path.Combine(serverDir, "PublishedConsumerBuild.Server.fsproj"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.serverProject toolUp ui
        )

        File.WriteAllText(
            Path.Combine(serverDir, "Program.fs"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.serverSource
        )

        File.WriteAllText(
            Path.Combine(clientDir, "PublishedConsumerBuild.Client.fsproj"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.clientProject toolUp ui
        )

        File.WriteAllText(
            Path.Combine(clientDir, "App.fs"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.clientSource
        )

        File.WriteAllText(
            Path.Combine(clientDir, ".config", "dotnet-tools.json"),
            FuaranOneVersionPerFamily.PublishedConsumerBuild.toolManifest fableVersion
        )

        Trace.tracefn
            "▶ VerifyFuaranPublishedConsumerBuild: the ToolUp packages at %s beside the published Fuaran.UI %s, in %s"
            toolUp
            ui
            scratch

        let assetsOf (project: string) =
            Path.Combine(project, "obj", "project.assets.json")

        let halves = [ "server", serverDir; "client", clientDir ]

        try
            Aggregate.runAll "VerifyFuaranPublishedConsumerBuild" "co-build leg" [
                Aggregate.leg "server: restore and build on .NET" (fun () ->
                    match run serverDir "dotnet" [ "restore"; "--nologo" ] with
                    | 0 -> run serverDir "dotnet" [ "build"; "--no-restore"; "--nologo"; "-v:q" ]
                    | code -> code)
                Aggregate.leg "server: build and encode a page and each chart kind" (fun () ->
                    run serverDir "dotnet" [ FuaranOneVersionPerFamily.PublishedConsumerBuild.serverAssembly ])
                Aggregate.leg "client: restore and build on .NET" (fun () ->
                    match run clientDir "dotnet" [ "restore"; "--nologo" ] with
                    | 0 -> run clientDir "dotnet" [ "build"; "--no-restore"; "--nologo"; "-v:q" ]
                    | code -> code)
                Aggregate.leg "client: Fable compile" (fun () ->
                    match run clientDir "dotnet" [ "tool"; "restore" ] with
                    | 0 -> run clientDir "dotnet" [ "fable"; "-o"; "output"; "--noCache" ]
                    | code -> code)
                // The question Vite asks of this output, without a Vite: every
                // relative dynamic import a compiled package source spells names a file. A
                // consumer compiles the packed sources under fable_modules as `.fs.js` while
                // Fable spells `importValueDynamic` from the `--outDir` extension (`.js`),
                // so a package whose runtime file ships no `.js` shim (PublishedSmoke, the
                // packaging rule) fails here, as 0.38.0 failed its first feed consumer.
                Aggregate.leg "client: every on-demand import the packed sources spell resolves on disk" (fun () ->
                    let outputDir = Path.Combine(clientDir, "output")

                    match PublishedSmoke.unresolvedDynamicImportsIn outputDir with
                    | [] -> 0
                    | unresolved ->
                        Trace.traceError (PublishedSmoke.unresolvedDynamicImportsReport outputDir unresolved)
                        1)
                for half, project in halves do
                    Aggregate.leg (half + ": one version per substrate family in the restore graph") (fun () ->
                        match fuaranGraphRefusals ("the consumer's " + half) (assetsOf project) with
                        | [] -> 0
                        | refused ->
                            for line in refused do
                                Trace.traceError ("  REFUSED " + line)

                            1)

                    Aggregate.leg (half + ": every Fuaran reference binds") (fun () ->
                        match FuaranRuntimeBinding.packagesOfAssets "net10.0" (File.ReadAllText(assetsOf project)) with
                        | Error why ->
                            Trace.traceError ("  REFUSED " + why)
                            1
                        | Ok resolved ->
                            resolved
                            |> scanFuaranBindings ("VerifyFuaranPublishedConsumerBuild, " + half) (fun id ->
                                FuaranOneVersionPerFamily.isFuaranId id || id.StartsWith "ToolUp."))
            ]
        finally
            Shell.deleteDir scratch

        match untested with
        | Some why ->
            Trace.traceImportantfn
                "VerifyFuaranPublishedConsumerBuild: UNVERIFIED beside the newest published Fuaran.UI; a release is refused until it is. %s"
                why
        | None -> ()

    Target.create "VerifyFuaranPublishedConsumerBuild" (fun _ ->
        runVerifyFuaranPublishedConsumerBuild (Flags.value "--ui-version" flags) (Flags.value "--toolup-version" flags))

    // The Fuaran reference scan: every Fuaran package the pins resolve, each
    // type and member reference its assemblies make into a Fuaran assembly
    // resolved against the Fuaran assemblies the graph resolves. A pinned
    // package built on an older substrate compiles beside a newer one and
    // fails only when it runs; this refuses it at the gate, naming the
    // reference. The rule is FuaranRuntimeBinding.fs (pure, proved offline in
    // ToolUp.Platform.Build.Tests); this target restores and reads.
    //
    // A scratch project outside the repository references every Fuaran pin of
    // `Directory.Packages.props` and restores from nuget.org alone, into a
    // package folder private to this checkout (under obj/), so NuGet resolves
    // the graph a consumer composing the pins resolves. Every Fuaran package in
    // that graph is scanned, pinned or transitive, and gets one verdict line.
    //
    // Usage: `dotnet run --project Build.fsproj -- VerifyFuaranRuntimeBinding`
    //        `… Fuaran.DB=0.2.0 Fuaran.Core.*=0.45.0` scans the named packages
    //        instead of the pins, with every package of a `Family.*` the first
    //        restore resolves re-pinned at that version (how a break is shown
    //        red without moving a pin). A leg of `VerifyAll` in the full lane.
    let runVerifyFuaranRuntimeBinding (args: string list) : int =
        let root = __SOURCE_DIRECTORY__
        let packages = Path.Combine(root, "obj", "fuaran-references-packages")
        let scratch = Scratch.root ("toolup-fuaran-references-" + checkoutKey)

        let request =
            match args with
            | [] ->
                FuaranOneVersionPerFamily.pinsOfPackagesProps (
                    File.ReadAllText(Path.Combine(root, "Directory.Packages.props"))
                )
                |> Result.map (fun pins -> {
                    FuaranRuntimeBinding.Packages = pins
                    FuaranRuntimeBinding.Lifts = []
                })
            | args -> FuaranRuntimeBinding.requestOf args

        let restore (refs: FuaranOneVersionPerFamily.Pin list) =
            Shell.deleteDir scratch
            Directory.ensure scratch

            File.WriteAllText(
                Path.Combine(scratch, "nuget.config"),
                FuaranOneVersionPerFamily.PublishedConsumerBuild.nugetConfig None
            )

            File.WriteAllText(Path.Combine(scratch, "Scan.fsproj"), FuaranRuntimeBinding.restoreProject refs)

            let result =
                Proc.execWith
                    {
                        Proc.options with
                            Environment = [ "NUGET_PACKAGES", packages ]
                            Redirect = true
                    }
                    "dotnet"
                    [ "restore"; "--nologo" ]
                    scratch

            if result.ExitCode <> 0 then
                printfn "%s%s" result.StdOut result.StdErr

                Error(
                    sprintf "the restore of %d package(s) failed (exit %d), printed above" refs.Length result.ExitCode
                )
            else
                FuaranRuntimeBinding.packagesOfAssets
                    "net10.0"
                    (File.ReadAllText(Path.Combine(scratch, "obj", "project.assets.json")))

        let resolved =
            request
            |> Result.mapError (String.concat "; ")
            |> Result.bind (fun request ->
                restore request.Packages
                |> Result.bind (fun (folder, first) ->
                    if List.isEmpty request.Lifts then
                        Ok(folder, first)
                    else
                        restore (FuaranRuntimeBinding.lifted request first)))

        try
            match resolved with
            | Error why ->
                Trace.traceError ("VerifyFuaranRuntimeBinding: " + why)
                1
            | Ok(folder, resolved) ->
                scanFuaranBindings "VerifyFuaranRuntimeBinding" FuaranOneVersionPerFamily.isFuaranId (folder, resolved)
        finally
            Shell.deleteDir scratch

    Target.create "VerifyFuaranRuntimeBinding" (fun _ ->
        match runVerifyFuaranRuntimeBinding flags.Positionals with
        | 0 -> ()
        | code -> failwithf "VerifyFuaranRuntimeBinding: exited %d; the verdicts are printed above." code)

    // The ToolUp.Sdk meta-manifest, emitted from the tree.
    //
    // `src/ToolUp.Sdk/build/ToolUp.Sdk.props` is the one-line
    // coordinated-bump path a consumer imports into their
    // `Directory.Packages.props`. A published package with no
    // `<PackageVersion>` entry there is NU1008 for that consumer, and the
    // file was hand-listed: when this phase measured it, it declared 57
    // of the 166 ids the `Publish` target pushes. Hand-maintaining a list
    // that must equal a glob is the defect, not the 109 omissions.
    //
    //   dotnet run -- GenerateSdkManifest           rewrite the generated
    //                                               region in place
    //   dotnet run -- GenerateSdkManifest --check   report drift, exit 1,
    //                                               mutate nothing
    //
    // The `--check` arm is what `publish-nuget.yml` runs before it packs,
    // so a release cannot ship a package the manifest does not advertise.
    // `SdkManifestTests` in the Build Expecto pack asserts the same
    // property from `VerifyAll`, over the same module — the two are one
    // implementation with two entry points, which is the only shape that
    // cannot itself drift.
    //
    // Hand-authored prose above the BEGIN GENERATED marker is preserved
    // verbatim by a rewrite; everything below it is derived.
    Target.create "GenerateSdkManifest" (fun _ ->
        let root = Path.getFullName "."
        // `System.` qualified deliberately: this file opens Fake.Core but
        // not System, so a bare `Environment` binds to Fake's module.
        let checkOnly = Flags.has "--check" flags
        let reconciliation = SdkManifest.reconcile root

        // A discovery that finds nothing would report a clean manifest
        // for the wrong reason — every expected id absent, so no id
        // missing. Refuse instead: the glob is broken, not the manifest.
        if List.isEmpty reconciliation.Expected then
            failwithf
                "GenerateSdkManifest: discovered NO packable project under %s/src. The Publish glob cannot be empty in this repo, so this is a broken discovery, not an empty manifest — fix SdkManifest.discover rather than trusting a clean result."
                root

        for exclusion in reconciliation.Excluded do
            Trace.tracefn "GenerateSdkManifest: excluding %s — %s" exclusion.PackageId exclusion.Rationale

        // The version groups first: both generated regions are projections
        // of `version-groups.json`, so a file the tree disagrees with is
        // refused before either is written. The props region is rewritten
        // here (outside `--check`) before its own agreement is judged.
        let groups =
            match SdkManifest.loadVersionGroups root with
            | Ok groups -> groups
            | Error e -> failwithf "GenerateSdkManifest: %s" e

        let propsPath = SdkManifest.buildPropsPath root

        if not checkOnly then
            let props = File.readAsString propsPath

            let rendered =
                SdkManifest.spliceRegion
                    SdkManifest.propsRegionBeginMarker
                    SdkManifest.propsRegionEndMarker
                    (SdkManifest.renderPropsRegion groups)
                    (props.Replace("\r\n", "\n"))

            if rendered <> props then
                File.writeString false propsPath rendered
                Trace.tracefn "GenerateSdkManifest: rewrote the version-group region of %s." propsPath

        match SdkManifest.groupFindings root with
        | [] ->
            Trace.tracefn
                "GenerateSdkManifest: %d version group(s) place every packable project exactly once."
                (List.length groups)
        | findings ->
            failwithf
                "GenerateSdkManifest: the version groups do not describe this tree:\n  - %s"
                (String.concat "\n  - " findings)

        if
            checkOnly
            && not (SdkManifest.manifestIsCurrent root)
            && SdkManifest.describe reconciliation = None
        then
            failwithf
                "GenerateSdkManifest --check: %s lists the right ids but is not the render of version-groups.json (a package moved group, or a family's version moved). Regenerate with: %s"
                (SdkManifest.manifestPath root)
                SdkManifest.regenerateCommand

        match SdkManifest.describe reconciliation, checkOnly with
        | None, _ ->
            Trace.tracefn
                "GenerateSdkManifest: the manifest lists exactly the %d published package id(s) (%d excluded by shape)."
                (List.length reconciliation.Expected)
                (List.length reconciliation.Excluded)

            if not checkOnly then
                File.writeString false (SdkManifest.manifestPath root) (SdkManifest.render root)
                Trace.tracefn "GenerateSdkManifest: rewrote the generated region anyway (formatting is derived too)."
        | Some report, true -> failwithf "GenerateSdkManifest --check: %s" report
        | Some report, false ->
            Trace.tracefn "%s" report
            File.writeString false (SdkManifest.manifestPath root) (SdkManifest.render root)

            Trace.tracefn
                "GenerateSdkManifest: wrote %s with %d entry/entries."
                (SdkManifest.manifestPath root)
                (List.length reconciliation.Expected))

    // Template-pack packaging.
    //
    // The standard Pack target (in ToolUp.Platform.Build) walks
    // `src/**/*.fsproj` and packs each SDK fsproj as a NuGet assembly
    // package. Templates live under `templates/` and need their own
    // packaging shape (`<PackageType>Template</PackageType>` + content-
    // only packing), so they don't fit the standard Pack glob.
    //
    // `PackTemplates` packs each template-pack csproj into
    // ../local-nuget-feed for consumers to `dotnet new install
    // <PackageId>` from the same feed they consume the SDK from.
    //
    // Single-template-per-package convention: each template ships as
    // its own NuGet (e.g. ToolUp.Templates.SAFER ships only
    // `toolup-safer`). Add new template-packs by extending the
    // `templatePackProjects` glob.
    Target.create "PackTemplates" (fun _ ->
        let outputDir = Path.getFullName "../../local-nuget-feed"
        Directory.ensure outputDir

        let templatePackProjects = !!"templates/**/ToolUp.Templates.*.fsproj"

        for proj in templatePackProjects do
            Trace.tracefn "Packing template-pack %s..." proj

            Proc.exec "dotnet" [ "pack"; proj; "-c"; "Release"; "-o"; outputDir; "--nologo" ] "."
            |> Proc.ensure
            |> ignore)

    // Pack the `toolup` CLI as a tool-manifest-installable
    // `dotnet tool` into the shared local feed. The standard `Pack`
    // target (in ToolUp.Platform.Build) already walks `src/**/*.fsproj`
    // and picks up ToolUp.Cli too — `PackCli` is the fast single-package
    // path for iterating on the CLI and then `dotnet tool install
    // --add-source ../../local-nuget-feed ToolUp.Cli`.
    //
    // Usage: `dotnet run -- PackCli`
    Target.create "PackCli" (fun _ ->
        let outputDir = Path.getFullName "../../local-nuget-feed"
        Directory.ensure outputDir

        Proc.exec
            "dotnet"
            [
                "pack"
                "src/ToolUp.Cli/ToolUp.Cli.fsproj"
                "-c"
                "Release"
                "-o"
                outputDir
                "--nologo"
            ]
            "."
        |> Proc.ensure
        |> ignore)

    // Unreferenced-definition report.
    //
    // Nothing in this repo detected a definition with no call sites, and
    // the compiler does not fill the gap: `--warnon:1182` fires only for
    // unused LOCAL bindings, so a module-level `let private` with zero
    // callers is silent. That is how `DatadogLogsAuditSink`'s
    // `extractEventScopeId` drifted 51 of 132 match arms behind without
    // anyone noticing — nothing called it, so nothing failed.
    //
    // A REPORT, not a gate, and that is a deliberate choice rather than
    // a staging post: the tool cannot distinguish "dead" from "not yet
    // used", and in this SDK both are legitimate — a seam shipped ahead
    // of its first implementor is exactly the shape it would flag. A
    // gate makes keeping such a thing cost a suppression mechanism, and
    // the pressure then runs toward deleting seams to get green. Pass
    // `--fail-on-dead` to gate anyway; see tools/ToolUp.DeadCode/README.md
    // for the promotion criteria and the analysis's documented limits.
    //
    // Usage: `dotnet run --project Build.fsproj -- DeadCodeReport`
    Target.create "DeadCodeReport" (fun _ ->
        let passthrough =
            [ "--fail-on-dead"; "--verbose"; "--json" ]
            |> List.filter (fun flag -> Flags.has flag flags)

        let toolArgs =
            [ "run"; "--project"; "tools/ToolUp.DeadCode"; "--" ]
            @ [ "--repo-root"; __SOURCE_DIRECTORY__ ]
            @ passthrough

        Proc.exec "dotnet" toolArgs __SOURCE_DIRECTORY__ |> Proc.ensure |> ignore)

    // Lighthouse / Core-Web-Vitals budget gate. The deciding
    // half only: it reads a committed budget file plus the Lighthouse
    // JSON reports a run already produced, and fails on any breach. The
    // measuring half (build the sample site, serve it on a throwaway
    // port, drive Lighthouse over the budgeted page set) is
    // dev-scripts/cwv-budget-gate.ps1, which sets TOOLUP_CWV_BUDGET /
    // TOOLUP_CWV_REPORTS and invokes this target last.
    //
    // Registration is unconditional and reads no environment at startup,
    // so every other target stays runnable with none of the variables
    // set; the target body resolves and reports its own missing inputs.
    CoreWebVitalsBudgetGate.registerTarget ()

    // Cold-start / hot-path perf-budget gate. Same split as
    // the Core-Web-Vitals gate directly above, for the same reason: this
    // is the deciding half only. It reads the committed perf-budgets.json
    // plus the measurement file a run already wrote, and fails on any
    // breach — including a budgeted metric the run did not measure and a
    // measurement the runner could not confirm measured anything. The
    // measuring half (build samples/MinimalApp, boot it repeatedly to its
    // ready line, drive the anonymous hot-path request) is
    // dev-scripts/perf-budget-gate.ps1, which sets TOOLUP_PERF_BUDGET /
    // TOOLUP_PERF_MEASUREMENTS and invokes this target last.
    //
    // Registration is unconditional and reads no environment at startup,
    // so every other target stays runnable with neither variable set; the
    // target body resolves and reports its own missing inputs.
    PerfBudgetGate.registerTarget ()

    // The two instantiating template gates. Their rationale and their specs
    // are `TemplateGatePackages.verifyPackagedModuleTemplate` and
    // `.verifyDataPlatformTemplate`; the mechanism is `TemplateGate.run`.
    Target.create "VerifyPackagedModuleTemplate" (fun _ ->
        TemplateGate.run TemplateGatePackages.verifyPackagedModuleTemplate)

    Target.create "VerifyDataPlatformTemplate" (fun _ ->
        TemplateGate.run TemplateGatePackages.verifyDataPlatformTemplate)

    // ─── The fresh-machine published-package smoke gate ──
    //
    // "A fresh machine can `dotnet add package` the SDK and build it"
    // was a Wave-5.5 exit criterion, run ONCE by hand and never again.
    // Every other gate in this repo proves something about the TREE; a
    // nupkg is a different artefact, and the classes that only appear in
    // it — a transitive `PackageReference` that a same-repo project
    // reference silently supplies, a `fable/`-packed source path that
    // stops extracting — surface first in a consumer's install.
    //
    // Usage:
    //   dotnet run --project Build.fsproj -- VerifyPublishedPackages
    //   TOOLUP_PUBLISHED_REF=v0.22.0 dotnet run ... (probe a past release)
    //
    // ── Deliberately NOT in `TestPacks` and NOT in `verify.ps1` ──────
    //
    // It needs the network and it needs the version under test to be
    // PUBLISHED, so on a developer's checkout — where `<Version>` is by
    // construction the next, unreleased number — the honest answer is
    // "nothing to probe yet". A gate that is red on a fresh clone for a
    // reason nobody can fix is one people learn to skip. It runs on the
    // release tag, where the version exists, and its offline-decidable
    // rules live in `PublishedSmoke.fs` where the Build pack gates them
    // on every push. The `VerifyBrowserSmoke` precedent: outside the
    // default gate by CONSTRUCTION, not by convention.
    //
    // ── Why the target owns the mechanism ────────────────────────────
    //
    // The `VerifyClientTier` precedent, stated twice in `checks.yml`: the
    // workflow job is a thin `dotnet run`, so CI and a developer
    // necessarily run the same thing. Here it also protects the gate's
    // one load-bearing property — that the probe is scaffolded OUTSIDE
    // this repository — which workflow shell steps in the checkout would
    // silently lose. `PublishedSmoke.smokeJobFindings` lints the workflow
    // for exactly that bypass.
    let runVerifyPublishedPackages () =
        let repoRoot = Path.getFullName "."

        // `diagnose` reads a failed step's captured output and returns an
        // account to print beside it ("" for none) — the restore steps use
        // it to say which ToolUp id missed and why.
        let runCheckedInWith (diagnose: string -> string) label exe args dir =
            Trace.tracefn "▶ VerifyPublishedPackages: %s — %s %s" label exe (String.concat " " args)
            let r = Proc.redirected exe args dir

            if r.ExitCode <> 0 then
                let output = r.StdOut + r.StdErr
                printfn "%s" output

                match diagnose output with
                | "" -> ()
                | account -> printfn "%s" account

                failwithf
                    "VerifyPublishedPackages: %s failed — `%s %s` exited %d in %s. This is the fresh-machine probe: the packages restored from nuget.org do not %s. Read the captured output above; it is a consumer's first experience of this release."
                    label
                    exe
                    (String.concat " " args)
                    r.ExitCode
                    dir
                    label

        let runCheckedIn = runCheckedInWith (fun _ -> "")

        // ── 1. Which version ─────────────────────────────────────────
        //
        // Read off the tag that triggered the run, so no copy of the
        // number can drift from the one the publish job just pushed.
        // `TOOLUP_PUBLISHED_REF` lets a developer aim the probe at a past
        // release; `GITHUB_REF` is only consulted when it IS a tag, so a
        // `workflow_dispatch` falls through to `<Version>` — which is
        // what a dispatch packs.
        let tagRef =
            [ "TOOLUP_PUBLISHED_REF"; "GITHUB_REF" ]
            |> List.tryPick (fun name ->
                match Environment.environVarOrNone name with
                | Some v when not (System.String.IsNullOrWhiteSpace v) -> Some(v.Trim())
                | _ -> None)
            |> Option.filter (fun r -> r.StartsWith "refs/tags/" || r.StartsWith "v")

        let propsText = File.ReadAllText(Path.Combine(repoRoot, "Directory.Build.props"))

        let version =
            match PublishedSmoke.versionUnderTest tagRef propsText with
            | Ok v -> v
            | Error message -> failwith message

        Trace.tracefn
            "▶ VerifyPublishedPackages: probing %s (from %s)"
            version
            (match tagRef with
             | Some r -> "ref " + r
             | None -> "Directory.Build.props <Version>")

        // ── 2. Every probe id is one this repo actually publishes ────
        //
        // Reconciled against `SdkManifest.expected`, which COMPUTES the
        // packable set from the same glob `Publish` pushes — never a
        // second hand-written list. The shard that filed this phase named
        // `ToolUp.AI`, which no project here produces and nuget.org does
        // not serve; that is the stranger's-package class one level up
        // and this is the guard for it.
        match PublishedSmoke.unpublishedProbeIds (SdkManifest.expected repoRoot) PublishedSmoke.probeIds with
        | [] -> ()
        | unpublished -> failwith (PublishedSmoke.unpublishedProbeReport unpublished)

        // ── 3. Wait for nuget.org to INDEX the push ──────────────────
        //
        // A push is accepted before it is served. Probing immediately
        // records a false red about a release that is fine, so this waits, and says how long it waited when it
        // gives up rather than claiming the package does not exist.
        let timeout =
            match Environment.environVarOrNone "TOOLUP_PUBLISHED_INDEX_TIMEOUT_MINUTES" with
            | Some v ->
                match System.Double.TryParse v with
                | true, m when m > 0.0 -> System.TimeSpan.FromMinutes m
                | _ ->
                    failwithf
                        "VerifyPublishedPackages: TOOLUP_PUBLISHED_INDEX_TIMEOUT_MINUTES=%s is not a positive number."
                        v
            | None -> System.TimeSpan.FromMinutes 20.0

        use http =
            new System.Net.Http.HttpClient(Timeout = System.TimeSpan.FromSeconds 30.0)

        let fetchIndex (packageId: string) =
            try
                block (http.GetStringAsync(PublishedSmoke.flatContainerIndexUrl packageId))
            with e ->
                // A transient 404 IS the expected pre-index answer
                // and the storage layer returns it as a throwing
                // status, so this is a poll result, not a failure.
                sprintf "(request failed: %s)" e.Message

        // The CLOSURE the restore resolves, not only the ids the probe
        // names: a restore pulls the probes' transitive
        // `ToolUp.*` dependencies at this version too, and nuget.org
        // indexes each push independently. `v0.25.1` failed NU1102 on
        // `ToolUp.Feliz.AgGrid`, `v0.26.0` on `ToolUp.Platform.Transport`
        // — neither a probe id, both fine minutes later. One deadline over
        // the whole set, so the budget is the same as before however many
        // packages it covers.
        let awaited = PublishedSmoke.awaitedIdsIn repoRoot

        Trace.tracefn
            "▶ VerifyPublishedPackages: awaiting %d package(s) at %s — every lockstep package the release publishes (the %d probe ids and their closure)"
            (List.length awaited)
            version
            (List.length PublishedSmoke.probeIds)

        let started = System.DateTime.UtcNow
        let mutable pending = awaited
        let mutable lastBodies = Map.empty

        while not pending.IsEmpty && System.DateTime.UtcNow - started < timeout do
            let bodies = pending |> List.map (fun id -> id, fetchIndex id)
            lastBodies <- bodies |> List.fold (fun m (id, body) -> Map.add id body m) lastBodies
            let stillPending = PublishedSmoke.stillPending version bodies

            for id in pending |> List.except stillPending do
                Trace.tracefn "▶ VerifyPublishedPackages: nuget.org serves %s %s" id version

            pending <- stillPending

            if not pending.IsEmpty then
                Trace.tracefn
                    "  … %d package(s) not indexed yet at %s (%s); waiting"
                    (List.length pending)
                    version
                    (String.concat ", " pending)

                System.Threading.Thread.Sleep(System.TimeSpan.FromSeconds 30.0)

        if not pending.IsEmpty then
            failwith (
                PublishedSmoke.indexTimeoutReports
                    version
                    (List.length awaited)
                    (System.DateTime.UtcNow - started)
                    (pending
                     |> List.map (fun id -> id, Map.tryFind id lastBodies |> Option.defaultValue ""))
            )

        // A restore that still misses a `ToolUp.*` id after the wait says
        // which, and whether the index serves it NOW — which separates
        // indexing lag from a package the release never pushed.
        let diagnoseRestore (output: string) =
            match PublishedSmoke.restoreMisses output with
            | [] -> ""
            | misses ->
                PublishedSmoke.restoreMissReport
                    version
                    awaited
                    (misses
                     |> List.map (fun id -> id, PublishedSmoke.indexServes version (fetchIndex id)))

        let runRestoreIn label dir =
            runCheckedInWith diagnoseRestore label "dotnet" [ "restore"; "--nologo" ] dir

        // ── 4. Scaffold OUTSIDE the repository ───────────────────────
        //
        // nuget.config files merge UP the directory tree and MSBuild
        // walks `Directory.Build.props` upward, so a probe under the
        // checkout would resolve through forge's own sources — including
        // the workspace-shared local feed — and go green over a package
        // set no consumer can restore. A short temp path also keeps
        // Windows MAX_PATH away from fsc, which fails by emitting no dll
        // and no error.
        let probeRoot = Scratch.root "tu-pubsmoke"

        if not (PublishedSmoke.isOutsideRepo repoRoot probeRoot) then
            failwith (PublishedSmoke.insideRepoReport repoRoot probeRoot)

        Shell.deleteDir probeRoot
        Directory.ensure probeRoot
        File.WriteAllText(Path.Combine(probeRoot, "nuget.config"), PublishedSmoke.nugetConfig)

        // The repo's own SDK band, so the probe compiles under the same
        // toolchain the release was built with. Copied rather than
        // restated: one declared version.
        File.Copy(Path.Combine(repoRoot, "global.json"), Path.Combine(probeRoot, "global.json"))

        let writeProbe (name: string) (projectText: string) (namespaces: string list) =
            let dir = Path.Combine(probeRoot, name)
            Directory.ensure dir
            File.WriteAllText(Path.Combine(dir, "Probe.fsproj"), projectText)
            File.WriteAllText(Path.Combine(dir, "Probe.fs"), PublishedSmoke.probeSource namespaces)
            dir

        // ── 5. DLL tier: restore + build ─────────────────────────────
        //
        // The transitive-dependency probe. A package whose nuspec omits a
        // dependency that a project reference used to supply restores
        // fine in this repo and fails here, which is the whole point.
        let dllDir =
            writeProbe "dll" (PublishedSmoke.dllProbeProject version) PublishedSmoke.dllProbeNamespaces

        runRestoreIn "restore the published packages" dllDir
        runCheckedIn "build against the published packages" "dotnet" [ "build"; "--no-restore"; "--nologo" ] dllDir

        // ── 6. Fable tier: the packed SOURCE, not the DLL ────────────
        //
        // `ToolUp.Platform.Client` ships its source under `fable/` and
        // Fable compiles that, so this is the only check that the packed
        // layout extracts and transpiles. It catches a server-only file
        // leaking into the Fable set and a `PackagePath` regression that
        // a DLL-only build cannot see.
        let fableDir =
            writeProbe "fable" (PublishedSmoke.fableProbeProject version) PublishedSmoke.fableProbeNamespaces

        // The Fable tool version is the repo's own, copied from the
        // client-tier harness's manifest rather than restated here: a
        // second pinned version would drift from the compiler the tree is
        // actually verified against.
        let toolManifestSource =
            Path.Combine(repoRoot, "src/ToolUp.AI.Client.Tests/.config/dotnet-tools.json")

        if not (File.Exists toolManifestSource) then
            failwithf
                "VerifyPublishedPackages: no Fable tool manifest at %s to copy. The probe pins the same Fable version the tree is verified against rather than restating one; re-point this path if the client-tier harness moved."
                toolManifestSource

        Directory.ensure (Path.Combine(fableDir, ".config"))
        File.Copy(toolManifestSource, Path.Combine(fableDir, ".config", "dotnet-tools.json"))

        runCheckedIn "restore the Fable tool" "dotnet" [ "tool"; "restore" ] fableDir
        runRestoreIn "restore the published client tier" fableDir

        runCheckedIn "transpile the packed fable/ sources" "dotnet" [ "fable"; "-o"; "output"; "--noCache" ] fableDir

        // Fable exits 0 having written nothing if it matched no sources,
        // the same vacuous-green shape `VerifyClientTier` guards with its TAP
        // counts and `VerifyDocSnippets` with its extraction floor.
        let emitted =
            let outputDir = Path.Combine(fableDir, "output")

            if Directory.Exists outputDir then
                Directory.GetFiles(outputDir, "*.js", SearchOption.AllDirectories).Length
            else
                0

        if emitted = 0 then
            failwithf
                "VerifyPublishedPackages: `dotnet fable` exited 0 but wrote no .js under %s/output. Fable exits 0 when it matched no source, so an empty output is indistinguishable from a pass by exit status alone — it means the published package's `fable/` payload did not extract."
                fableDir

        Trace.tracefn
            "▶ VerifyPublishedPackages: %s installs and compiles from nuget.org on a clean resolve path (%d .js emitted from the packed client tier)"
            version
            emitted

    Target.create "VerifyPublishedPackages" (fun _ -> runVerifyPublishedPackages ())

    // ── The release bump, derived from the api-baselines diff ──
    //
    // At 1.0 the version becomes a promise rather than a label, and the
    // way that promise gets broken is not malice — it is a hand-typed
    // number decided at the end of a long release day. This target
    // computes what the surface actually did since the last release and
    // refuses a version that claims less than that.
    //
    //   dotnet run --project Build.fsproj -- VerifySemVerBump
    //   dotnet run --project Build.fsproj -- VerifySemVerBump --propose
    //
    // The default fails on an under-bump; `--propose` only reports, which
    // is the mode for deciding a number rather than defending one.
    //
    // WHAT IT DIFFS, and why it is not the working surface against the
    // approved baselines. The approval gate fails
    // in BOTH directions, so those two are identical on every tree that
    // passes `verify.ps1` — a bump derived from that difference would say
    // "unchanged" forever and this check, which only fails on an
    // under-bump, could never fire. The measurement that survives that is
    // between RELEASES: the committed baselines at the last release tag
    // against the working tree. See `SemVerBump.fs` for why the two-way
    // approval gate is what makes that faithful rather than approximate.
    //
    // It is registered here and NOT added to `verify.ps1`. That script's
    // hash is recorded gate evidence, so it does not move, and the question this asks — "is the number you are
    // about to tag big enough?" — is a release question, not a
    // per-commit one. The pure decision logic is exercised on every
    // commit by the Build test pack; the live reading of git runs at
    // release, from `publish-nuget.yml`, beside the SDK manifest
    // check and for the same reason: it is the moment the two facts meet.
    // The per-package surface classification between a tag and the
    // WORKING tree — VerifySemVerBump's measurement, shared with the
    // release-candidate soak gate, which takes the same
    // reading from a candidate tag. One reader, so the bump check and the
    // soak gate cannot disagree about whether the surface moved.
    //
    // Only the baselines that MOVED need reading: a blob identical on
    // both sides contributes an unchanged classification by definition,
    // and this keeps the cost proportional to the churn rather than to
    // the ~165-package baseline set. `Git.read` does not echo, because the
    // read is one `git show` per moved baseline, and echoing each would
    // bury the classification the caller exists to print. The doc-coverage
    // sidecar is dropped here, once, so neither caller can count it.
    let surfaceChangesSince (root: string) (tag: string) : SemVerBump.PackageChange list =
        let changedPaths =
            Git.read root [ "diff"; "--name-only"; tag; "--"; "api-baselines" ]
            |> Lines.ofOutput

        let pathsAtTag =
            Git.read root [ "ls-tree"; "-r"; "--name-only"; tag; "--"; "api-baselines" ]
            |> Lines.ofOutput
            |> Set.ofList

        changedPaths
        |> List.map (fun path ->
            let taggedText =
                if pathsAtTag.Contains path then
                    Some(Git.read root [ "show"; sprintf "%s:%s" tag path ])
                else
                    None

            SemVerBump.classifyPackage
                (SemVerBump.packageOfBaselinePath path)
                taggedText
                (SemVerBump.currentBaseline root path))
        |> SemVerBump.surfaceChanges

    // What a release tag's project files said, read in two git calls rather
    // than one per project: the paths, then every `<AssemblyName>` and
    // `<Version>` line among them. Feeds the per-group bump check, which must
    // place a package withdrawn since the tag and must know which projects
    // declared their own version before version groups existed.
    let projectFactsAt (root: string) (tag: string) : SdkManifest.ProjectFacts list =
        let paths =
            Git.read root [ "ls-tree"; "-r"; "--name-only"; tag; "--"; "src" ]
            |> Lines.ofOutput
            |> List.filter (fun p -> p.EndsWith ".fsproj")

        let grep =
            Git.run root [ "grep"; "-E"; "<(AssemblyName|Version)>"; tag; "--"; "src/*.fsproj" ]

        if grep.ExitCode > 1 then
            failwithf "git grep over %s's project files failed (exit %d)." tag grep.ExitCode

        let tagged =
            Lines.ofOutput grep.StdOut
            |> List.choose (fun line ->
                // `<tag>:<path>:<line>`
                let rest = line.Substring(tag.Length + 1)

                match rest.IndexOf ':' with
                | -1 -> None
                | i ->
                    let m =
                        System.Text.RegularExpressions.Regex.Match(
                            rest.Substring(i + 1),
                            @"<(AssemblyName|Version)>\s*([^<\s][^<]*?)\s*</"
                        )

                    if m.Success then
                        Some(rest.Substring(0, i), m.Groups[1].Value, m.Groups[2].Value)
                    else
                        None)

        paths
        |> List.map (fun path ->
            let valueOf tagName =
                tagged
                |> List.tryPick (fun (p, t, v) -> if p = path && t = tagName then Some v else None)

            {
                SdkManifest.ProjectFacts.Path = path
                SdkManifest.ProjectFacts.AssemblyName =
                    defaultArg (valueOf "AssemblyName") (Path.GetFileNameWithoutExtension path)
                SdkManifest.ProjectFacts.OwnVersion = valueOf "Version"
            })

    // `version-groups.json` as a tag recorded it; `None` before groups existed.
    let versionGroupsAt (root: string) (tag: string) : string option =
        let spec = sprintf "%s:%s" tag SdkManifest.versionGroupsFileName

        if (Git.run root [ "cat-file"; "-e"; spec ]).ExitCode = 0 then
            Some(Git.read root [ "show"; spec ])
        else
            None

    let runVerifySemVerBump () =
        let root = Path.getFullName "."
        let proposeOnly = Flags.has "--propose" flags


        let propsPath = Path.Combine(root, "Directory.Build.props")

        let declared =
            match SemVerBump.declaredVersionIn (System.IO.File.ReadAllText propsPath) with
            | Ok v -> v
            | Error e -> failwithf "VerifySemVerBump: cannot read the declared SDK version — %s (%s)." e propsPath

        // The release point. `TOOLUP_SEMVER_BASE` names a tag to measure
        // from explicitly; its NAME must parse as a version, because the
        // released version is what selects the 0.x-versus-1.x policy
        // table and what the declared version's advance is measured
        // against. Without it, the newest tag STRICTLY BELOW the declared
        // version is used — see `SemVerBump.releasePoint` for why "below"
        // rather than "newest": on the publish workflow the tag being
        // released already exists.
        let tags =
            match System.Environment.GetEnvironmentVariable "TOOLUP_SEMVER_BASE" with
            | null
            | "" -> ReleaseChannel.Tags.released root
            | explicitBase -> [ explicitBase ]

        match SemVerBump.releasesAhead declared tags with
        | [] -> ()
        | ahead -> failwithf "%s" (SemVerBump.behindReleaseReport declared ahead)

        let releaseTag, released =
            match SemVerBump.releasePoint declared tags with
            | Some pair -> pair
            | None -> failwithf "%s" (SemVerBump.noReleasePointReport declared (List.length tags))

        // A tag name that parses as a version but names no commit is the
        // TOOLUP_SEMVER_BASE typo path, and it is the only way to reach
        // it. Answering it here costs one process and turns a raw
        // non-zero from the first `git diff` into a sentence.
        if
            (Git.run root [ "rev-parse"; "--verify"; "--quiet"; releaseTag + "^{commit}" ]).ExitCode
            <> 0
        then
            failwithf
                "VerifySemVerBump: '%s' parses as a version but names no commit in this checkout. If it came from TOOLUP_SEMVER_BASE, check the spelling; otherwise the tag is unfetched — `git fetch --tags --force`."
                releaseTag

        let changes = surfaceChangesSince root releaseTag

        // Per version group (`version-groups.json`): each line's packages
        // decide that line's floor. A group the file cannot place, or a tree
        // the groups do not describe, is refused before anything is measured.
        let groups =
            match SdkManifest.loadVersionGroups root with
            | Ok groups -> groups
            | Error e -> failwithf "VerifySemVerBump: %s" e

        match SdkManifest.groupFindings root with
        | [] -> ()
        | findings ->
            failwithf
                "VerifySemVerBump: the version groups do not describe this tree:\n  - %s\n\nRegenerate with: %s"
                (String.concat "\n  - " findings)
                SdkManifest.regenerateCommand

        let core = (SdkManifest.coreGroup groups).Value
        let projects = SdkManifest.discover root
        let atTag = projectFactsAt root releaseTag

        // A baseline traces to its project through the assembly name. The
        // tag's projects are read too, so a package withdrawn since the tag
        // still lands on its line; one nothing places is counted to the core,
        // the line whose promise is widest.
        let groupOfPackage =
            let byAssembly =
                SdkManifest.groupsByAssembly
                    groups
                    (Seq.append
                        (atTag |> Seq.map (fun f -> f.Path, f.AssemblyName))
                        (projects |> Seq.map (fun p -> p.ProjectPath, p.AssemblyName)))

            fun (package: string) -> byAssembly.TryFind package |> Option.defaultValue core

        let groupsAtTag =
            match versionGroupsAt root releaseTag with
            | None -> None
            | Some text ->
                match SdkManifest.parseVersionGroups text with
                | Ok g -> Some g
                | Error e -> failwithf "VerifySemVerBump: %s at %s: %s" SdkManifest.versionGroupsFileName releaseTag e

        let ownAtTag = atTag |> List.map (fun f -> f.Path, f.OwnVersion) |> Map.ofList

        let dependencies = SdkManifest.groupDependencies groups projects

        let inputs =
            groups
            |> List.map (fun g ->
                let declaredHere =
                    if g.Lockstep then
                        declared
                    else
                        match SemVerBump.parseVersion g.Version with
                        | Ok v -> v
                        | Error e -> failwithf "VerifySemVerBump: group `%s`: %s" g.Id e

                let members =
                    projects
                    |> List.filter (fun p -> SdkManifest.groupOf groups p.ProjectPath = Some g)
                    |> List.map (fun p -> ownAtTag.TryFind p.ProjectPath |> Option.flatten)

                {
                    SemVerBump.GroupInput.Group = g.Id
                    SemVerBump.GroupInput.Lockstep = g.Lockstep
                    SemVerBump.GroupInput.Released = SemVerBump.releasedGroupVersion released groupsAtTag g.Id members
                    SemVerBump.GroupInput.Declared = declaredHere
                    SemVerBump.GroupInput.Changes =
                        changes |> List.filter (fun c -> (groupOfPackage c.Package).Id = g.Id)
                    SemVerBump.GroupInput.DependsOn = defaultArg (dependencies.TryFind g.Id) []
                })

        let assessments = SemVerBump.assessGroups releaseTag inputs

        for a in assessments do
            Trace.tracefn "%s" (SemVerBump.describeGroup a)

        match assessments |> List.choose SemVerBump.groupDefect, proposeOnly with
        | [], _ ->
            Trace.tracefn
                "▶ VerifySemVerBump: every one of %d version group(s) meets the bump its own surface diff since %s demands."
                assessments.Length
                releaseTag
        | reports, true ->
            Trace.traceImportantfn
                "VerifySemVerBump --propose: %d group(s) under-bumped:\n\n%s\n\n(--propose reports only; the same run without it FAILS.)"
                reports.Length
                (String.concat "\n\n" reports)
        | reports, false ->
            failwithf "VerifySemVerBump: %d group(s) under-bumped:\n\n%s" reports.Length (String.concat "\n\n" reports)

    Target.create "VerifySemVerBump" (fun _ -> runVerifySemVerBump ())


    // Register the generated files' three-way merge drivers in
    // THIS CLONE's `.git/config`.
    //
    // `.gitattributes` can name a driver per path but cannot define what it
    // runs: git reads `merge.<name>.driver` from the config only, because a
    // repository must not be able to hand an arbitrary command to everyone
    // who clones it. So the registration is a per-clone act, and this is it.
    // A clone that never runs Setup resolves the name to nothing and gets
    // git's built-in text merge — today's plain conflict, unchanged (GP 11).
    //
    // The config is SHARED by every worktree of the clone, so the script it
    // names must outlive any one of them. It is resolved through the clone's
    // common directory (`git rev-parse --git-common-dir`, whose parent is
    // the primary checkout), never through the checkout that ran Setup: a
    // registration written from a worktree that was later removed sent every
    // baseline merge in every worktree to a script that no longer existed,
    // and git reported each one as a conflict.
    //
    // Usage: `dotnet run --project Build.fsproj -- Setup`
    //        `dotnet run --project Build.fsproj -- Setup --check` writes
    //        nothing, and fails naming every driver that is unregistered or
    //        registered to a shell or script that does not exist.

    /// Driver name, `merge-baselines.ps1` mode, and the `merge.<name>.name`
    /// git shows for it.
    let mergeDrivers = [
        "toolup-members", "members", "ToolUp members-baseline three-way merge"
        "toolup-coverage", "coverage", "ToolUp coverage-baseline three-way merge"
    ]

    /// The two absolute paths a registered command names: the quoted shell
    /// it opens with, and the script after `-File`. The shape is the one
    /// `Setup` writes; anything else names no path this target can check.
    let driverPathsOf (command: string) =
        let shell = System.Text.RegularExpressions.Regex.Match(command, "^\"([^\"]+)\"")

        let script =
            System.Text.RegularExpressions.Regex.Match(command, "-File\\s+\"([^\"]+)\"")

        (if shell.Success then Some shell.Groups[1].Value else None),
        (if script.Success then Some script.Groups[1].Value else None)

    let unregistered = "it is not registered"

    /// Every expected driver with what is wrong with its registration in the
    /// clone `root` belongs to, or `None` when it names a shell and a script
    /// that both exist.
    let mergeDriverProblems (root: string) =
        mergeDrivers
        |> List.map (fun (name, _, _) ->
            let registered = Git.run root [ "config"; "--get"; sprintf "merge.%s.driver" name ]

            match registered.ExitCode, registered.StdOut.Trim() with
            | 0, command when command <> "" ->
                let problem =
                    match driverPathsOf command with
                    | Some shell, Some script ->
                        match
                            [
                                if not (File.Exists shell) then
                                    sprintf "its shell %s does not exist" shell
                                if not (File.Exists script) then
                                    sprintf "its script %s does not exist" script
                            ]
                        with
                        | [] -> None
                        | missing -> Some(String.concat " and " missing)
                    | _ -> Some(sprintf "its command names no shell and `-File` script Setup would write: %s" command)

                name, problem
            | _ -> name, Some unregistered)

    Target.create "Setup" (fun _ ->
        let root = Path.getFullName "."

        if Flags.has "--check" flags then
            let problems = mergeDriverProblems root

            for name, problem in problems do
                match problem with
                | None -> Trace.tracefn "  ok      merge.%s.driver" name
                | Some p -> Trace.traceError (sprintf "  NOT OK  merge.%s.driver — %s" name p)

            match problems |> List.filter (snd >> Option.isSome) with
            | [] ->
                Trace.tracefn "▶ Setup --check: every merge driver is registered to a shell and a script that exist."
            | dead ->
                failwithf
                    "Setup --check: %d merge driver(s) unregistered or registered to a missing path, named above. Run `dotnet run --project Build.fsproj -- Setup` (from any checkout of this clone: every one resolves the same script)."
                    dead.Length
        else
            let commonDir =
                let r = Git.run root [ "rev-parse"; "--path-format=absolute"; "--git-common-dir" ]

                match r.ExitCode, r.StdOut.Trim() with
                | 0, dir when dir <> "" -> dir
                | code, _ -> failwithf "Setup: `git rev-parse --git-common-dir` exited %d in %s." code root

            let primary = Path.GetDirectoryName(commonDir.TrimEnd('/', '\\'))
            let driver = Path.Combine(primary, "dev-scripts", "merge-baselines.ps1")

            if not (File.Exists driver) then
                failwithf
                    "Setup: %s is missing. The drivers are registered to the PRIMARY checkout's script (the parent of the clone's common directory, %s), because the config is shared by every worktree and a worktree can be removed. Check the script out there, then re-run."
                    driver
                    commonDir

            // A primary checkout behind this one runs an older driver for
            // every worktree; say so rather than register silently.
            let here = Path.Combine(root, "dev-scripts", "merge-baselines.ps1")

            if
                Path.GetFullPath here <> Path.GetFullPath driver
                && File.Exists here
                && File.ReadAllText here <> File.ReadAllText driver
            then
                Trace.traceImportant (
                    sprintf
                        "Setup: %s differs from this checkout's copy. Every worktree of the clone runs the primary checkout's script; pull the primary checkout so it runs the driver you expect."
                        driver
                )

            // Resolved to an absolute path rather than left as a bare `pwsh`:
            // git runs a merge driver through a shell whose PATH is not
            // necessarily the one this target was launched with.
            let shell =
                Proc.onPath
                    (fun _ ->
                        "Setup: `pwsh` is not on PATH. The merge drivers are PowerShell 7 scripts — they run inside `git merge`, in a tree that may not build, so they deliberately depend on nothing else. Install PowerShell 7 and re-run.")
                    "pwsh"

            let gitConfig (key: string) (value: string) =
                Proc.exec "git" [ "config"; key; value ] root |> Proc.ensure |> ignore

            for name, mode, title in mergeDrivers do
                // Forward slashes on both paths: the command string is
                // interpreted by git's own shell, where a backslash is an
                // escape character.
                let command =
                    sprintf
                        "\"%s\" -NoProfile -File \"%s\" -Mode %s %%O %%A %%B %%P"
                        (Paths.toSlash shell)
                        (Paths.toSlash driver)
                        mode

                gitConfig (sprintf "merge.%s.driver" name) command
                gitConfig (sprintf "merge.%s.name" name) title
                Trace.tracefn "  merge.%s.driver = %s" name command

            Trace.tracefn
                "▶ Setup: the merge drivers are registered in this clone, to the primary checkout's script. Two branches that each ADD disjoint public members now merge without a hand resolution; a disagreement no three-way rule can decide is still left as a conflict for a human.")

    // Warn-only: an unregistered driver is a clone's choice (git falls back
    // to its text merge), but one registered to a missing path turns every
    // merge of its files into a conflict, in every worktree of the clone.
    let runMergeDrivers () : Verdict =
        let dead =
            mergeDriverProblems (Path.getFullName ".")
            |> List.choose (fun (name, problem) ->
                match problem with
                | Some p when p <> unregistered -> Some(sprintf "merge.%s.driver: %s" name p)
                | _ -> None)

        if not (List.isEmpty dead) then
            Trace.traceImportant (
                sprintf
                    "▶ VerifyAll: WARNING — a merge driver is registered to a missing path, so git reports every merge of its files as a conflict (%s). Re-run `dotnet run --project Build.fsproj -- Setup`; `Setup --check` names each one."
                    (String.concat "; " dead)
            )

        Verdict.Pass None

    // The regenerate-from-the-merged-tree fallback.
    //
    // The driver refuses the cases it cannot compute, and the honest answer to
    // each of them is the same: regenerate the projection from the tree that
    // came out of the merge, so the merge commit carries the bytes a clean
    // regen would. This is that, scoped — it regenerates EXACTLY the
    // assemblies it was handed and never touches one it was not, which is the
    // whole point of the `api` stem taking names.
    //
    // Usage:
    //   dotnet run --project Build.fsproj -- MergeBaselines --assemblies ToolUp.AI.Core,ToolUp.AI.Server
    Target.create "MergeBaselines" (fun _ ->
        let root = Path.getFullName "."

        let assemblies =
            Flags.value "--assemblies" flags
            |> Option.map (fun csv ->
                csv.Split([| ','; ';' |], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.map _.Trim()
                |> Array.filter (System.String.IsNullOrWhiteSpace >> not))
            |> Option.defaultValue [||]

        if Array.isEmpty assemblies then
            failwith
                "MergeBaselines: name the assemblies to regenerate — `dotnet run --project Build.fsproj -- MergeBaselines --assemblies ToolUp.AI.Core,ToolUp.AI.Server`. It deliberately has no all-of-them mode: an unscoped regen folds in every unrelated drift the merged tree happens to be carrying, which is the failure the scoping exists to prevent."

        // The renderer reads BUILT DLLs, so the merged tree has to compile
        // before it can be measured. The approval gate's own pack references
        // every packable project, so building it builds exactly the surface it
        // renders, and running it runs the approval lists alone: no
        // whole-solution build, and no other pack's cases.
        let scope = String.concat "," assemblies
        Trace.tracefn "MergeBaselines: building the packable projects and regenerating %s" scope

        Proc.execWith
            {
                Proc.options with
                    Environment = [
                        "TOOLUP_APPROVE", assemblies |> Seq.map (sprintf "api:%s") |> String.concat ","
                    ]
            }
            "dotnet"
            [
                "run"
                "--project"
                "src/ToolUp.Platform.Tests.PublicApi/ToolUp.Platform.Tests.PublicApi.fsproj"
            ]
            root
        |> Proc.ensure
        |> ignore

        // Then hand the regenerated bytes back to the driver, base = ours =
        // theirs. The merge of a file against itself is that file, so any
        // difference means the driver's re-emission and the generator's have
        // drifted — and a merge commit produced by a drifted driver is exactly
        // what this target exists to keep out of the history.
        let shell =
            Proc.onPath
                (fun _ ->
                    "MergeBaselines: `pwsh` is not on PATH, so the regenerated baselines cannot be re-checked against the driver.")
                "pwsh"

        let driver = Path.Combine(root, "dev-scripts", "merge-baselines.ps1")

        let roundTrips (mode: string) (path: string) =
            let scratch =
                Path.Combine(Path.GetTempPath(), "toolup-mergebaselines-" + System.Guid.NewGuid().ToString "N")

            Directory.CreateDirectory scratch |> ignore

            try
                let copy = Path.Combine(scratch, Path.GetFileName path)
                File.Copy(path, copy, true)

                let result =
                    Proc.exec shell [ "-NoProfile"; "-File"; driver; "-Mode"; mode; path; copy; path; path ] root

                if result.ExitCode <> 0 then
                    failwithf
                        "MergeBaselines: the driver refused %s merged against itself (exit %d)."
                        path
                        result.ExitCode

                let before = File.ReadAllText(path).Replace("\r\n", "\n")
                let after = File.ReadAllText(copy).Replace("\r\n", "\n")

                if before <> after then
                    failwithf
                        "MergeBaselines: %s does not survive a merge against itself — the driver's re-emission disagrees with what the generator has just written. Do NOT commit this merge; fix dev-scripts/merge-baselines.ps1 or `sortSurfaceBody` first."
                        path
            finally
                try
                    Directory.Delete(scratch, true)
                with _ ->
                    ()

        for assembly in assemblies do
            let path = Path.Combine(root, "api-baselines", assembly + ".approved.txt")

            if File.Exists path then
                roundTrips "members" path
            else
                Trace.traceImportantfn
                    "MergeBaselines: %s has no baseline file — the regeneration did not discover that assembly. Check the name."
                    path

        let coverage = Path.Combine(root, "api-baselines", "doc-coverage.approved.txt")

        if File.Exists coverage then
            roundTrips "coverage" coverage

        Trace.tracefn
            "▶ MergeBaselines: %s regenerated from the merged tree and re-checked against the driver. Commit api-baselines/ with the merge."
            scope)

    // ── The v1.0 readiness scorecard ──
    //
    // "Are we 1.0 yet?" as a regenerated table rather than a judgement
    // call. Six discrete checks, each pass/fail with its measured value
    // and the threshold it was graded against, written to
    // `docs/reference/v1-readiness.md` — the document the operator reads
    // before tagging. The render is gitignored and never committed: a
    // committed copy went nine releases stale, because no workflow
    // runs this target. What each row reads and why is in `V1Readiness.fs`;
    // this target only does the READING (git, files, the environment)
    // and hands data to the pure checks, so a fixture can score every row
    // without a checkout.
    //
    //   dotnet run --project Build.fsproj -- V1Readiness
    //   dotnet run --project Build.fsproj -- V1Readiness --require-ready
    //
    // The default writes the document and exits 0 whatever it says — the
    // scorecard is a report, and a report that fails the build on the day
    // it is first generated is one people learn to step over.
    // `--require-ready` is the graduation gate itself: exit 1 unless every
    // row passes, for the release workflow at the 1.0 cut.
    //
    // An input this tree cannot supply — no release tag, a sidecar not yet
    // generated, the adoption matrix not pointed at — is an explicit
    // `not yet` row, never a crash: the generator's job is to say what is
    // missing, and it cannot say so from inside an exception.
    //
    // Registered here and NOT added to `verify.ps1`, for the reason
    // VerifySemVerBump gives: the question is a release question, the
    // pure checks run on every commit in the Build test pack, and the
    // stability row's reading of git is not a per-commit fact.
    // The readiness scorecard's READING, shared with the RC gate: the
    // V1Readiness target renders it, and VerifyRcPromotion requires it
    // all-green before a candidate may be promoted. One reader, so the
    // document the operator reads and the gate that acts on it cannot
    // score different rows.
    let scoreV1Readiness (root: string) =
        // ── thresholds ──
        let thresholdsPath = Path.Combine(root, V1Readiness.thresholdsFileName)

        let thresholds, thresholdsSource =
            if File.Exists thresholdsPath then
                match V1Readiness.parseThresholds (File.ReadAllText thresholdsPath) with
                | Ok t -> t, sprintf "`%s`" V1Readiness.thresholdsFileName
                | Error e -> failwithf "V1Readiness: %s" e
            else
                V1Readiness.defaults, sprintf "the built-in defaults (`%s` is absent)" V1Readiness.thresholdsFileName

        let treeSha =
            try
                Git.read root [ "rev-parse"; "--short"; "HEAD" ]
                |> Lines.ofOutput
                |> List.tryHead
                |> Option.defaultValue "unknown"
            with _ ->
                "unknown"

        // 1. baseline-stable: every release tag reachable from HEAD, newest
        //    first, diffed against the WORKING tree's api-baselines. The
        //    doc-coverage sidecar is excluded — it moves with documentation,
        //    not with the surface. The walk stops at the first release that
        //    differs, so the cost is one `git diff` per stable release plus
        //    one.
        let releases =
            try
                let tags =
                    ReleaseChannel.Tags.released root
                    |> SemVerBump.releaseTags
                    |> List.sortWith (fun (_, a) (_, b) -> SemVerBump.Version.compare b a)

                let identical (tag: string) =
                    let result =
                        Git.run root [
                            "diff"
                            "--quiet"
                            tag
                            "--"
                            "api-baselines"
                            ":(exclude)api-baselines/doc-coverage.approved.txt"
                        ]

                    result.ExitCode = 0

                let rec walk acc =
                    function
                    | [] -> List.rev acc
                    | (tag, _) :: rest ->
                        if identical tag then
                            walk ((tag, true) :: acc) rest
                        else
                            List.rev ((tag, false) :: acc)

                V1Readiness.Available(walk [] tags)
            with e ->
                V1Readiness.Unavailable(sprintf "git could not be read (%s)" e.Message)

        // 2. conformance-coverage: the coverage gate's own derivation.
        let conformance =
            try
                let r = ConformanceCoverage.reconcile root
                V1Readiness.Available(r.PackedSeamCount, r.SeamCount)
            with e ->
                V1Readiness.Unavailable(sprintf "the conformance derivation failed (%s)" e.Message)

        let readIfExists (path: string) (what: string) =
            if File.Exists path then
                V1Readiness.Available(File.ReadAllText path)
            else
                V1Readiness.Unavailable(sprintf "%s is absent (%s)" what (Path.GetFileName path))

        // 3. doc-coverage: the doc-coverage sidecar.
        let docSidecar =
            readIfExists
                (Path.Combine(root, "api-baselines", "doc-coverage.approved.txt"))
                "the Phase 261 doc-coverage sidecar"

        // 4. undecided-renames: the migration doc's decision table.
        let renameDoc =
            readIfExists
                (Path.Combine(root, "docs", "migrations", "256-public-surface-minimization.md"))
                "the Phase 256 migration doc"

        // 5. adoption-pending: the generated matrix and the consumer set,
        //    both supplied from outside — they are facts about private
        //    consumers, so neither is located or named here.
        let matrix =
            match System.Environment.GetEnvironmentVariable V1Readiness.matrixEnvVar with
            | null
            | "" ->
                V1Readiness.Unavailable(
                    sprintf "%s is not set — point it at the generated adoption matrix" V1Readiness.matrixEnvVar
                )
            | path when File.Exists path -> V1Readiness.Available(File.ReadAllText path)
            | path -> V1Readiness.Unavailable(sprintf "%s names no file (%s)" V1Readiness.matrixEnvVar path)

        let consumers =
            System.Environment.GetEnvironmentVariable V1Readiness.consumersEnvVar
            |> V1Readiness.parseConsumers

        // 6. open-deprecations: the `(obsolete)` markers in the baselines.
        let baselines =
            let dir = Path.Combine(root, "api-baselines")

            if Directory.Exists dir then
                Directory.GetFiles(dir, "*.approved.txt")
                |> Array.filter (SemVerBump.packageOfBaselinePath >> SemVerBump.isPackageSurface)
                |> Array.sort
                |> Array.map (fun p -> Path.GetFileName p, File.ReadAllText p)
                |> List.ofArray
                |> V1Readiness.Available
            else
                V1Readiness.Unavailable "api-baselines/ is absent"

        let rows = [
            V1Readiness.baselineStability thresholds.StableReleases releases
            V1Readiness.conformanceCoverage thresholds.ConformanceCoveragePct conformance
            V1Readiness.docCoverage thresholds.DocCoveragePct docSidecar
            V1Readiness.undecidedRenames renameDoc
            V1Readiness.adoptionPending consumers matrix
            V1Readiness.openDeprecations thresholds.OpenDeprecations baselines
        ]

        rows, thresholdsSource, treeSha, matrix, consumers

    Target.create "V1Readiness" (fun _ ->
        let root = Path.getFullName "."

        let requireReady = Flags.has "--require-ready" flags

        let rows, thresholdsSource, treeSha, matrix, consumers = scoreV1Readiness root

        let generatedAt = System.DateTime.UtcNow.ToString "yyyy-MM-dd"
        let document = V1Readiness.render generatedAt treeSha thresholdsSource rows
        let outPath = Path.Combine(root, "docs", "reference", "v1-readiness.md")
        Directory.CreateDirectory(Path.GetDirectoryName outPath) |> ignore
        File.WriteAllText(outPath, document)

        // The per-consumer split goes to the console only — the rendered
        // document is consumer-blind on purpose.
        match matrix with
        | V1Readiness.Available text ->
            for name, result in V1Readiness.pendingPerConsumer consumers text do
                match result with
                | Ok n -> Trace.tracefn "  adoption-pending: %s → %d pending" name n
                | Error e -> Trace.traceImportantfn "  adoption-pending: %s → %s" name e
        | V1Readiness.Unavailable _ -> ()

        for r in rows do
            let verdict =
                match r.Verdict with
                | V1Readiness.Pass -> "pass"
                | V1Readiness.Fail -> "FAIL"
                | V1Readiness.NotYet -> "NOT YET"

            Trace.tracefn "  %-22s %-8s %s (threshold %s)" r.Id verdict r.Measured r.Threshold

        let failing = rows |> List.filter (fun r -> r.Verdict <> V1Readiness.Pass)
        let failingIds = failing |> List.map _.Id |> String.concat ", "

        if V1Readiness.ready rows then
            Trace.tracefn "▶ V1Readiness: READY — every precondition passes. Written to %s." outPath
        elif requireReady then
            failwithf
                "V1Readiness --require-ready: NOT READY — %d of %d precondition(s) fail (%s). The scorecard at %s says what each one needs."
                failing.Length
                rows.Length
                failingIds
                outPath
        else
            Trace.traceImportantfn
                "▶ V1Readiness: NOT READY — %d of %d precondition(s) fail (%s). Written to %s."
                failing.Length
                rows.Length
                failingIds
                outPath)

    // ── The generated CHANGELOG ──
    //
    // One `## [version]` section per release tag, newest first, each
    // carrying the public-surface movement since the release before it
    // (Added / Changed / Removed) and the migration notes that belong to
    // it, written to `CHANGELOG.md` at the repo root. What a section
    // says and why is in `Changelog.fs`; this target only does the
    // READING — the tags, each tag's committed baselines, the migration
    // docs each interval introduced — and hands the data to the pure
    // renderer, so a fixture can render a section without a checkout.
    //
    //   dotnet run --project Build.fsproj -- Changelog
    //   dotnet run --project Build.fsproj -- Changelog --check
    //   dotnet run --project Build.fsproj -- Changelog --draft
    //
    // The tracked file holds the RELEASED sections only, so it changes
    // once per release tag and never under a change that merely moves a
    // baseline. Rendering the unreleased section into it made the file a
    // merge conflict between any two changes that each moved a surface,
    // because both rewrote the same draft section. The publish workflow
    // renders it on the tag, before the pack, and uploads it as the run's
    // `changelog` artefact; the release's follow-up commit carries it to
    // `main`. Run locally after `git fetch --tags` it renders the same
    // bytes, because both read the same tags, baselines and migration
    // docs. The default writes the file and exits 0; `--check` writes
    // nothing and exits 1 when the committed file is not the released
    // render of this tree.
    //
    // `--draft` prints the unreleased section to stdout and writes
    // nothing: the declared `<Version>`'s movement since the newest tag,
    // over the WORKING tree's baselines, the same interval the
    // scorecard's stability row and the bump check read. It is for
    // reading ahead of a release; nothing commits it.
    //
    // Each change writes its release note as a file of its own under
    // `release-notes/`. A section lists the notes its interval added, read at
    // the tag, so the render does not depend on the files still being in the
    // working tree. The default therefore also removes the notes the newest
    // tag carried, now folded into its section, and `--check` is red while
    // one of them is still there; `--draft` lists the rest.
    //
    // The diff per interval is the one VerifySemVerBump takes at a
    // release, read the same way: `git diff --name-only` between the two
    // tags names the baselines that MOVED, and only those are read on
    // both sides, so the cost tracks the churn rather than the ~165-file
    // baseline set times the tag count. A tag that predates
    // `api-baselines/` renders as a section saying so.
    //
    // Not a leg of `VerifyAll`: the released render moves only at a tag,
    // so there is no per-change fact to gate. The renderer's rules run on
    // every commit in the Build test pack.
    Target.create "Changelog" (fun _ ->
        let root = Path.getFullName "."

        let checkOnly = Flags.has "--check" flags
        let draftOnly = Flags.has "--draft" flags

        let isBaseline (path: string) =
            path.StartsWith "api-baselines/"
            && path.EndsWith ".approved.txt"
            && SemVerBump.isPackageSurface (SemVerBump.packageOfBaselinePath path)

        // ── the release line, oldest first ──
        //
        // Release candidates are not releases here: each
        // parses to the version it is a candidate for, so it would render
        // a second `## [1.0.0]` claiming a release that has not happened.
        // The stable section covers the whole interval they soaked in. A
        // withdrawn tag (`Changelog.withdrawnTags`) is not a release either:
        // its interval is the next tag's.
        let tags =
            ReleaseChannel.Tags.released root
            |> List.filter (SemVerBump.isPrerelease >> not)
            |> SemVerBump.releaseTags
            |> Changelog.publishedTags Changelog.withdrawnTags
            |> List.sortWith (fun (_, a) (_, b) -> SemVerBump.Version.compare a b)

        let dateOf (tag: string) =
            Git.read root [ "log"; "-1"; "--format=%cs"; tag ]
            |> Lines.ofOutput
            |> List.head

        let baselinesAt (rev: string) =
            Git.read root [ "ls-tree"; "-r"; "--name-only"; rev; "--"; "api-baselines" ]
            |> Lines.ofOutput
            |> List.filter isBaseline
            |> Set.ofList

        let docsAt (rev: string) =
            Git.read root [ "ls-tree"; "-r"; "--name-only"; rev; "--"; "docs/migrations" ]
            |> Lines.ofOutput
            |> List.filter (fun p -> p.EndsWith ".md")
            |> Set.ofList

        // The release notes among `paths`, each read by `readNote`. A file that
        // is not a note stops the target: a section must not lose one silently.
        let notesAmong (paths: string list) (readNote: string -> string) =
            let notes =
                paths
                |> List.filter Changelog.isReleaseNote
                |> List.map (fun p -> Changelog.parseReleaseNote p (readNote p))

            match
                notes
                |> List.choose (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | [] -> notes |> List.choose Result.toOption
            | malformed -> failwithf "Changelog: %s" (String.concat "; " malformed)

        let notesAt (rev: string) =
            notesAmong
                (Git.read root [ "ls-tree"; "-r"; "--name-only"; rev; "--"; Changelog.ReleaseNotesFolder ]
                 |> Lines.ofOutput)
                (fun p -> Git.read root [ "show"; sprintf "%s:%s" rev p ])

        let workingNotes () =
            let folder = Path.Combine(root, Changelog.ReleaseNotesFolder)

            notesAmong
                (Directory.GetFiles folder
                 |> Array.map (fun p -> Changelog.ReleaseNotesFolder + "/" + Path.GetFileName p)
                 |> List.ofArray)
                (fun p -> File.ReadAllText(Path.Combine(root, p)))

        // The migration docs a section may LINK are the ones in the
        // working tree — a doc a tag carried and a later commit deleted
        // would render as a dead link. A release's docs are therefore the
        // working-tree docs whose name claims its version, plus the
        // version-less ones its interval introduced that still exist.
        let workingDocs =
            Directory.GetFiles(Path.Combine(root, "docs", "migrations"), "*.md")
            |> Array.map (fun p -> "docs/migrations/" + Path.GetFileName p)
            |> Set.ofArray

        let releasedVersions = tags |> List.map (snd >> SemVerBump.Version.render)

        let showAt (rev: string) (pathsAtRev: Set<string>) (path: string) =
            if pathsAtRev.Contains path then
                Some(Git.read root [ "show"; sprintf "%s:%s" rev path ])
            else
                None

        // The entries for one interval: the baselines that moved, each
        // read on both sides only because it moved. `readSince` reads the
        // near side (a tag); `readCurrent` the far side — a tag for a
        // release, the working tree for the draft.
        let entriesBetween
            (changed: string list)
            (readSince: string -> string option)
            (readCurrent: string -> string option)
            =
            changed
            |> List.filter isBaseline
            |> List.map (fun path ->
                SemVerBump.classifyPackage (SemVerBump.packageOfBaselinePath path) (readSince path) (readCurrent path)
                |> Changelog.entryOf)

        // The version lines a tag shipped, from the `version-groups.json` it
        // carried; none for a tag from before groups, whose section renders
        // as the one line it was.
        let groupLinesAt (tag: string) =
            match versionGroupsAt root tag with
            | None -> []
            | Some text ->
                match SdkManifest.parseVersionGroups text with
                | Ok groups ->
                    Changelog.groupLinesOf
                        groups
                        (projectFactsAt root tag |> List.map (fun f -> f.Path, f.AssemblyName))
                | Error e -> failwithf "Changelog: %s at %s: %s" SdkManifest.versionGroupsFileName tag e

        let releases () =
            tags
            |> List.mapi (fun i (tag, version) ->
                let since = if i = 0 then None else Some(fst tags[i - 1])
                let pathsHere = baselinesAt tag

                let surface =
                    if Set.isEmpty pathsHere then
                        Changelog.NoBaselines
                    else
                        match since with
                        | Some s ->
                            let changed =
                                Git.read root [ "diff"; "--name-only"; s; tag; "--"; "api-baselines" ]
                                |> Lines.ofOutput

                            Changelog.Baselines(
                                entriesBetween changed (showAt s (baselinesAt s)) (showAt tag pathsHere)
                            )
                        | None ->
                            Changelog.Baselines(
                                entriesBetween (Set.toList pathsHere) (fun _ -> None) (showAt tag pathsHere)
                            )

                let docsIntroduced =
                    let here = docsAt tag

                    match since with
                    | Some s -> Set.difference here (docsAt s)
                    | None -> here
                    |> Set.intersect workingDocs

                let docs =
                    Changelog.docsForRelease
                        (SemVerBump.Version.render version)
                        releasedVersions
                        workingDocs
                        docsIntroduced

                {
                    Changelog.Version = SemVerBump.Version.render version
                    Changelog.Tag = Some tag
                    Changelog.Date = Some(dateOf tag)
                    Changelog.Since = since
                    Changelog.Surface = surface
                    Changelog.MigrationDocs = docs
                    Changelog.Notes =
                        Changelog.releaseNotesAdded
                            (since |> Option.map notesAt |> Option.defaultValue [])
                            (notesAt tag)
                    Changelog.Groups = groupLinesAt tag
                })

        // ── the draft: the declared version since the newest tag ──
        //
        // `None` when there is no tag yet, or nothing moved and no note was
        // written since the newest one. Read only by `--draft`: the tracked file never
        // carries it.
        let draft () =
            match List.tryLast tags with
            | None -> None
            | Some(newest, newestVersion) ->
                let propsPath = Path.Combine(root, "Directory.Build.props")

                let declared =
                    match SemVerBump.declaredVersionIn (File.ReadAllText propsPath) with
                    | Ok v -> v
                    | Error e -> failwithf "Changelog: cannot read the declared SDK version — %s (%s)." e propsPath

                let changed =
                    Git.read root [ "diff"; "--name-only"; newest; "--"; "api-baselines" ]
                    |> Lines.ofOutput
                    |> List.filter isBaseline

                let docsIntroduced = Set.difference workingDocs (docsAt newest)

                let docs =
                    Changelog.docsForRelease
                        (SemVerBump.Version.render declared)
                        (SemVerBump.Version.render declared :: releasedVersions)
                        workingDocs
                        docsIntroduced

                let notes = Changelog.releaseNotesAdded (notesAt newest) (workingNotes ())

                if List.isEmpty changed && Set.isEmpty docsIntroduced && List.isEmpty notes then
                    None
                else
                    let surface =
                        Changelog.Baselines(
                            entriesBetween
                                changed
                                (showAt newest (baselinesAt newest))
                                (SemVerBump.currentBaseline root)
                        )

                    let heading =
                        if SemVerBump.Version.compare declared newestVersion > 0 then
                            SemVerBump.Version.render declared
                        else
                            "Unreleased"

                    Some {
                        Changelog.Version = heading
                        Changelog.Tag = None
                        Changelog.Date = None
                        Changelog.Since = Some newest
                        Changelog.Surface = surface
                        Changelog.MigrationDocs = docs
                        Changelog.Notes = notes
                        Changelog.Groups =
                            match SdkManifest.loadVersionGroups root with
                            | Ok groups ->
                                Changelog.groupLinesOf
                                    groups
                                    (SdkManifest.discover root |> List.map (fun p -> p.ProjectPath, p.AssemblyName))
                            | Error e -> failwithf "Changelog: %s" e
                    }

        if draftOnly then
            // stdout, not the trace: the section is the output, and a
            // reader pipes it into a file or a pager.
            match draft () with
            | Some section -> stdout.Write(Changelog.renderRelease Changelog.defaultLimits section)
            | None ->
                match List.tryLast tags with
                | Some(newest, _) ->
                    stdout.WriteLine(sprintf "_No unreleased public-surface change since `%s`._" newest)
                | None -> stdout.WriteLine "_No release tag is reachable from HEAD, so there is no draft to render._"
        else
            let releases = releases ()

            let document = Changelog.render Changelog.defaultLimits (List.rev releases)

            let outPath = Path.Combine(root, "CHANGELOG.md")

            let existing =
                if File.Exists outPath then
                    Some(File.ReadAllText(outPath).Replace("\r\n", "\n"))
                else
                    None

            let render =
                "it is rendered on the release tag (the publish run's `changelog` artefact), or locally with `git fetch --tags` then `dotnet run --project Build.fsproj -- Changelog`; commit CHANGELOG.md"

            // The working tree's notes a released section already holds.
            let folded =
                match List.tryLast tags with
                | None -> []
                | Some(newest, _) ->
                    let released = notesAt newest
                    workingNotes () |> List.filter (fun n -> List.contains n released)

            match checkOnly, existing with
            | true, Some current when current = document && not (List.isEmpty folded) ->
                failwithf
                    "Changelog --check: CHANGELOG.md is current, and %d release note(s) it already holds are still in `%s/` (%s) — `dotnet run --project Build.fsproj -- Changelog` removes them; commit the removal with it."
                    folded.Length
                    Changelog.ReleaseNotesFolder
                    (folded |> List.map _.Path |> String.concat ", ")
            | true, Some current when current = document ->
                Trace.tracefn "▶ Changelog --check: CHANGELOG.md is current (%d release(s))." releases.Length
            | true, Some _ ->
                failwithf
                    "Changelog --check: CHANGELOG.md is not the released render of this tree — %s. A section headed `unreleased` in it is the pre-release-render form; the render drops it."
                    render
            | true, None -> failwithf "Changelog --check: CHANGELOG.md is absent — %s." render
            | false, _ ->
                if existing <> Some document then
                    File.WriteAllText(outPath, document)

                for n in folded do
                    File.Delete(Path.Combine(root, n.Path))

                Trace.tracefn
                    "▶ Changelog: CHANGELOG.md %s (%d release(s)), and %d folded release note(s) removed from `%s/`. Commit both with the release; `-- Changelog --draft` prints the unreleased section."
                    (if existing = Some document then "unchanged" else "rendered")
                    releases.Length
                    folded.Length
                    Changelog.ReleaseNotesFolder)

    // ── The release-candidate channel and its soak gate ──
    //
    // `1.0.0` is a one-way commitment; a release candidate lets consumers
    // validate the frozen surface before it is made. The rules are in
    // `ReleaseChannel.fs` (pure, proven offline by the Build test pack);
    // the two targets below only READ — git, nuget.org, the scorecard —
    // and hand the data in. The operator's flow is in
    // docs/platform/release-process.md.
    //
    //   dotnet run --project Build.fsproj -- VerifyReleaseChannel
    //   dotnet run --project Build.fsproj -- VerifyRcPromotion
    //
    // VerifyReleaseChannel runs in publish-nuget.yml BEFORE the credential
    // is minted, on every release run. It resolves what the run releases
    // from the tag (`TOOLUP_RELEASE_REF` overrides `GITHUB_REF` for a
    // local dry run; a non-tag ref releases `<Version>` on the stable
    // channel, as a branch dispatch always has), refuses a tag the channel
    // does not accept, applies the mechanical half of the soak gate to a
    // stable release that must be promoted from a candidate, and — for a
    // candidate — hands the version to the pack through `GITHUB_ENV`,
    // where Directory.Build.targets reads it.
    //
    // VerifyRcPromotion is the operator's pre-tag check: the whole soak
    // gate for the declared `<Version>`, INCLUDING the readiness
    // scorecard. The scorecard is not in the workflow because its
    // adoption row reads private consumer facts the public workflow must
    // not reach (see `V1Readiness.matrixEnvVar`); the workflow therefore
    // enforces the window, the no-break surface rule and the lineage, and the
    // scorecard is enforced here, before the tag exists.
    //
    // Neither is in `verify.ps1`, for the reason VerifySemVerBump gives:
    // they answer release questions, and their rules run on every commit
    // in the Build test pack.
    // What nuget.org says about a candidate, read from the registration
    // leaf of every package the published-package smoke probes — the ids
    // that job already restores, so no second list of "representative"
    // packages exists to drift.
    let candidatePublication (version: string) : ReleaseChannel.Publication =
        use handler =
            new System.Net.Http.HttpClientHandler(AutomaticDecompression = System.Net.DecompressionMethods.All)

        use client = new System.Net.Http.HttpClient(handler)
        client.Timeout <- System.TimeSpan.FromSeconds 60.0

        PublishedSmoke.probeIds
        |> List.map (fun id ->
            try
                use response =
                    block (client.GetAsync(ReleaseChannel.registrationLeafUrl id version))

                if response.StatusCode = System.Net.HttpStatusCode.NotFound then
                    ReleaseChannel.NotPublished
                elif not response.IsSuccessStatusCode then
                    ReleaseChannel.Unreadable(sprintf "%s: HTTP %d" id (int response.StatusCode))
                else
                    match ReleaseChannel.publicationOf (block (response.Content.ReadAsStringAsync())) with
                    | ReleaseChannel.Unreadable why -> ReleaseChannel.Unreadable(sprintf "%s: %s" id why)
                    | p -> p
            with e ->
                ReleaseChannel.Unreadable(sprintf "%s: %s" id e.Message))
        |> ReleaseChannel.combinePublications

    let promotionEvidence (root: string) (version: ReleaseChannel.ReleaseVersion) (tags: string list) =
        let now = System.DateTimeOffset.UtcNow

        match ReleaseChannel.candidatesOf version.Core tags |> List.tryLast with
        | None -> {
            ReleaseChannel.PromotionEvidence.Version = version
            ReleaseChannel.PromotionEvidence.Candidate = None
            ReleaseChannel.PromotionEvidence.CandidateIsAncestor = false
            ReleaseChannel.PromotionEvidence.Publication = ReleaseChannel.NotPublished
            ReleaseChannel.PromotionEvidence.SurfaceSinceCandidate = []
            ReleaseChannel.PromotionEvidence.Now = now
          }
        | Some(tag, _) ->
            Trace.tracefn "▶ promotion: measuring candidate %s" tag

            {
                ReleaseChannel.PromotionEvidence.Version = version
                ReleaseChannel.PromotionEvidence.Candidate = Some tag
                ReleaseChannel.PromotionEvidence.CandidateIsAncestor =
                    (Git.run root [ "merge-base"; "--is-ancestor"; tag; "HEAD" ]).ExitCode = 0
                // `v1.0.0-rc.2` → `1.0.0-rc.2`: the tag shape is already
                // validated, so the version is the tag minus its `v`.
                ReleaseChannel.PromotionEvidence.Publication = candidatePublication (tag.Substring 1)
                // The soak is the core's (docs/platform/release-process.md):
                // a companion line rides the core's release act and is not
                // held to a candidate's surface, so only core packages count.
                ReleaseChannel.PromotionEvidence.SurfaceSinceCandidate =
                    let companionAssemblies =
                        match SdkManifest.loadVersionGroups root with
                        | Ok groups ->
                            SdkManifest.discover root
                            |> List.filter (fun p ->
                                SdkManifest.groupOf groups p.ProjectPath
                                |> Option.exists (fun g -> not g.Lockstep))
                            |> List.map _.AssemblyName
                            |> Set.ofList
                        | Error e -> failwithf "promotion: %s" e

                    surfaceChangesSince root tag
                    |> ReleaseChannel.coreSurfaceOnly companionAssemblies
                ReleaseChannel.PromotionEvidence.Now = now
            }

    // The mechanical half of the soak gate for one major, shared by both
    // targets: the window in force (from release-channel.json, printed with
    // where it came from, so an override's reason is in every run's log),
    // the evidence, and the findings. Additive surface growth since the
    // candidate is printed but does not block (operator decision
    // 2026-09-22); a break does.
    let soakFindings (root: string) (version: ReleaseChannel.ReleaseVersion) (tags: string list) =
        let fileText =
            let path = Path.Combine(root, ReleaseChannel.releaseChannelFileName)

            if File.Exists path then
                Some(File.ReadAllText path)
            else
                None

        let window =
            match ReleaseChannel.soakWindowFor fileText version.Core with
            | Ok w -> w
            | Error e -> failwithf "soak window: %s" e

        Trace.tracefn
            "▶ soak window for %s: %s days, from %s"
            (ReleaseChannel.ReleaseVersion.render version)
            (window.Window.TotalDays.ToString(System.Globalization.CultureInfo.InvariantCulture))
            window.Source

        let evidence = promotionEvidence root version tags

        match
            evidence.SurfaceSinceCandidate
            |> List.filter (fun c -> c.Class = SemVerBump.Additive)
        with
        | [] -> ()
        | additive ->
            Trace.tracefn
                "▶ additive surface since the candidate (does not block promotion): %s"
                (additive |> List.map _.Package |> String.concat ", ")

        ReleaseChannel.promotionFindings window.Window tags evidence

    let runVerifyReleaseChannel () =
        let root = Path.getFullName "."

        let tagRef =
            [ "TOOLUP_RELEASE_REF"; "GITHUB_REF" ]
            |> List.tryPick (fun name ->
                match Environment.environVarOrNone name with
                | Some v when not (System.String.IsNullOrWhiteSpace v) -> Some(v.Trim())
                | _ -> None)
            |> Option.filter (fun r -> r.StartsWith "refs/tags/" || r.StartsWith "v")

        let propsText = File.ReadAllText(Path.Combine(root, "Directory.Build.props"))

        let version =
            match ReleaseChannel.resolve propsText tagRef with
            | Ok v -> v
            | Error e -> failwithf "VerifyReleaseChannel: %s" e

        let tags = ReleaseChannel.Tags.released root

        Trace.tracefn
            "▶ VerifyReleaseChannel: this run releases %s on the %s channel (from %s)"
            (ReleaseChannel.ReleaseVersion.render version)
            (match version.Channel with
             | ReleaseChannel.Stable -> "stable"
             | ReleaseChannel.Candidate _ -> "release-candidate")
            (match tagRef with
             | Some r -> "ref " + r
             | None -> "Directory.Build.props <Version>")

        match ReleaseChannel.candidateFindings version tags with
        | [] -> ()
        | findings ->
            failwith (ReleaseChannel.findingsReport "VerifyReleaseChannel: this candidate may not publish" findings)

        if ReleaseChannel.promotionRequired version then
            match soakFindings root version tags with
            | [] ->
                Trace.tracefn
                    "▶ VerifyReleaseChannel: promotion of %s — the candidate soaked its window, no breaking surface change landed since it, and this commit descends from it. (The Phase 257 scorecard is enforced before the tag, by VerifyRcPromotion.)"
                    (ReleaseChannel.ReleaseVersion.render version)
            | findings ->
                failwith (
                    ReleaseChannel.findingsReport
                        (sprintf
                            "VerifyReleaseChannel: %s may not be promoted yet"
                            (ReleaseChannel.ReleaseVersion.render version))
                        findings
                )

        let exported = [ ReleaseChannel.coreEnvVar; ReleaseChannel.prereleaseEnvVar ]

        match ReleaseChannel.ReleaseVersion.prereleaseLabel version with
        | None ->
            // A stable run must pack the stable version. Either variable
            // left set in the environment would make Directory.Build.targets
            // stamp a candidate label onto it.
            match exported |> List.filter (Environment.environVarOrNone >> Option.isSome) with
            | [] -> ()
            | set ->
                failwithf
                    "VerifyReleaseChannel: %s is set, but this run releases the STABLE %s — the pack would stamp a candidate label onto it. Unset it."
                    (String.concat " and " set)
                    (ReleaseChannel.ReleaseVersion.render version)
        | Some label ->
            let core = SemVerBump.Version.render version.Core

            match Environment.environVarOrNone "GITHUB_ENV" with
            | Some envFile when not (System.String.IsNullOrWhiteSpace envFile) ->
                File.AppendAllText(
                    envFile,
                    sprintf "%s=%s\n%s=%s\n" ReleaseChannel.coreEnvVar core ReleaseChannel.prereleaseEnvVar label
                )

                Trace.tracefn
                    "▶ VerifyReleaseChannel: exported %s=%s %s=%s — the lockstep packages pack as %s; independently versioned ones are skipped for this run."
                    ReleaseChannel.coreEnvVar
                    core
                    ReleaseChannel.prereleaseEnvVar
                    label
                    (ReleaseChannel.ReleaseVersion.render version)
            | _ ->
                Trace.tracefn
                    "▶ VerifyReleaseChannel: not on GitHub Actions — to pack this candidate locally, set %s=%s and %s=%s before `dotnet pack`."
                    ReleaseChannel.coreEnvVar
                    core
                    ReleaseChannel.prereleaseEnvVar
                    label

        // The packages this run would publish, run beside the Fuaran.UI release a
        // consumer resolves today. Last, because it takes minutes and the checks
        // above take seconds. A run cut short is finished by running it again on
        // the same tag, whose snapshot nothing can refresh: once nuget.org serves
        // any package at this version the release is out, and refusing the rest
        // would strand it.
        let rendered = ReleaseChannel.ReleaseVersion.render version

        let alreadyServed =
            PublishedSmoke.awaitedIdsIn root
            |> List.tryFind (fun id ->
                nugetOrgText (PublishedSmoke.flatContainerIndexUrl id)
                |> Option.exists (PublishedSmoke.indexServes rendered))

        match alreadyServed with
        | Some id ->
            Trace.traceImportantfn
                "▶ VerifyReleaseChannel: nuget.org already serves %s %s, so this run finishes a release that is out; the newest published Fuaran.UI is not checked again."
                id
                rendered
        | None -> runVerifyFuaranPublishedConsumerBuild (Some newestPublishedUi) None

    Target.create "VerifyReleaseChannel" (fun _ -> runVerifyReleaseChannel ())

    Target.create "VerifyRcPromotion" (fun _ ->
        let root = Path.getFullName "."
        let propsText = File.ReadAllText(Path.Combine(root, "Directory.Build.props"))

        let version =
            match ReleaseChannel.resolve propsText None with
            | Ok v -> v
            | Error e -> failwithf "VerifyRcPromotion: %s" e

        let rendered = ReleaseChannel.ReleaseVersion.render version
        let tags = ReleaseChannel.Tags.released root

        match ReleaseChannel.stableTagOf version.Core tags with
        | Some stable ->
            failwithf "VerifyRcPromotion: %s is already released (`%s`) — there is nothing to promote." rendered stable
        | None -> ()

        if not (ReleaseChannel.promotionRequired version) then
            Trace.tracefn
                "▶ VerifyRcPromotion: %s is not a major release, so it has no release candidate and publishes stable directly — there is no soak to check. (Candidates exist only for majors from 1.0 on.)"
                rendered
        else
            let mechanical = soakFindings root version tags

            let rows, _, _, _, _ = scoreV1Readiness root

            let failing =
                rows |> List.filter (fun r -> r.Verdict <> V1Readiness.Pass) |> List.map _.Id

            match mechanical @ ReleaseChannel.scorecardFindings (V1Readiness.ready rows) failing with
            | [] ->
                Trace.tracefn
                    "▶ VerifyRcPromotion: %s is ELIGIBLE — the candidate soaked, no breaking surface change landed since it, this commit descends from it, and the Phase 257 scorecard is all-green. Promote with `git tag -a v%s -m v%s` on this commit and push the tag."
                    rendered
                    rendered
                    rendered
            | findings ->
                failwith (
                    ReleaseChannel.findingsReport (sprintf "VerifyRcPromotion: %s is NOT eligible" rendered) findings
                ))

    // The per-project build census: rebuild the solution once as a graph
    // build, read each project's own build time off the performance summary,
    // join it with line counts and the reference graph, and write
    // `build-census.json`, most expensive first. `--check` builds nothing: it
    // is red when the file's project set differs from the solution's, so a
    // project added or removed without a regeneration cannot leave the file
    // silently stale. Timings are one machine's and dated; see
    // docs/platform/testing-conventions.md.
    //
    // Usage: `dotnet run --project Build.fsproj -- Census [--check]`
    // The server tier's per-part namespaces. Three forge-side
    // acts over the scan `SubsystemNamespaces.scan` performs on the part
    // project files and their sources: `--write-table` regenerates the
    // name table the Codemod target's 1198 migration ships as an embedded
    // resource (`--write-reach` rewrites the unchecked reach snapshot beside
    // it, deliberately); `--apply-declarations` rewrites each tier file's header to
    // the namespace the map says (idempotent); `--map <file>` writes the
    // migration doc's file table. With no option it checks the committed
    // table against a fresh scan and fails on a drift.
    Target.create "SubsystemNamespaces" (fun _ ->
        let root = Path.getFullName "."

        let tablePath =
            Path.Combine(root, "src", "ToolUp.Platform.Build", "Build", SubsystemNamespaces.resourceName)

        let moves, entries = SubsystemNamespaces.scan root
        let rendered = SubsystemNamespaces.render entries
        let mutable acted = false

        if Flags.has "--write-table" flags then
            File.WriteAllText(tablePath, rendered, System.Text.UTF8Encoding false)
            Trace.tracefn "▶ SubsystemNamespaces: wrote %d entries to %s" entries.Length tablePath
            acted <- true

        // The reach table is a snapshot no check holds (see
        // `SubsystemNamespaces.reachResourceName`): rewritten only on request.
        if Flags.has "--write-reach" flags then
            File.WriteAllText(
                Path.Combine(Path.GetDirectoryName tablePath, SubsystemNamespaces.reachResourceName),
                SubsystemNamespaces.renderReach (SubsystemNamespaces.scanReach root),
                System.Text.UTF8Encoding false
            )

            acted <- true

        if Flags.has "--apply-declarations" flags then
            let written = SubsystemNamespaces.applyDeclarations root moves
            Trace.tracefn "▶ SubsystemNamespaces: rewrote the header of %d file(s)." written.Length
            acted <- true

        match Flags.value "--map" flags with
        | Some out ->
            File.WriteAllText(out, SubsystemNamespaces.renderMap moves, System.Text.UTF8Encoding false)
            Trace.tracefn "▶ SubsystemNamespaces: wrote the %d-file map to %s" moves.Length out
            acted <- true
        | None -> ()

        if not acted then
            let committed =
                if File.Exists tablePath then
                    File.ReadAllText tablePath
                else
                    ""

            if committed.Replace("\r\n", "\n") <> rendered then
                failwithf
                    "SubsystemNamespaces: %s does not match a fresh scan of the tier. Regenerate with `dotnet run --project Build.fsproj -- SubsystemNamespaces --write-table`."
                    SubsystemNamespaces.resourceName

            Trace.tracefn "▶ SubsystemNamespaces: the committed table matches the tier (%d entries)." entries.Length)

    Target.create "Census" (fun _ ->
        let root = Path.getFullName "."
        let solution = "ToolUp.Forge.sln"
        let solutionText = File.ReadAllText(Path.Combine(root, solution))
        let censusPath = Path.Combine(root, Census.fileName)

        if Flags.has "--check" flags then
            let findings =
                if File.Exists censusPath then
                    Census.check (File.ReadAllText censusPath) solutionText
                else
                    [ sprintf "%s does not exist." Census.fileName ]

            match findings with
            | [] -> Trace.tracefn "▶ Census --check: %s names every project in %s." Census.fileName solution
            | found ->
                for f in found do
                    Trace.traceError (sprintf "Census --check: %s" f)

                failwithf
                    "Census --check: %d finding(s), named above. Regenerate with `dotnet run --project Build.fsproj -- Census`."
                    found.Length
        else
            let scratch = Scratch.root "toolup-census"
            Directory.create scratch
            let log = Path.Combine(scratch, "performance-summary.log")
            let result = Proc.exec "dotnet" (Census.buildArgs solution log) root |> Proc.ensure

            let costs = Census.readSummary (File.ReadAllText log)

            // `projectGraph` counts the sources a project names; a project that
            // finds its sources by glob is counted over the ones it reaches.
            let withGlobs (project: string, references: string list, lines: int) =
                let read (relative: string) =
                    Some(File.ReadAllText(Path.Combine(root, relative)))

                match TestLane.Selection.projectFile read project with
                | Some p when not p.CompileGlobs.IsEmpty ->
                    project,
                    references,
                    TestLane.Selection.sourcesOf (TestLane.Selection.filesUnder root) p
                    |> List.sumBy (fun f -> Seq.length (File.ReadLines(Path.Combine(root, f))))
                | _ -> project, references, lines

            let census = {
                TreeSha = (Git.read root [ "rev-parse"; "HEAD" ]).Trim()
                Machine = Census.machine ()
                MeasuredAt = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                WallSeconds = result.Elapsed.TotalSeconds
                Command = "dotnet " + String.concat " " (Census.buildArgs solution "<log>")
                Projects =
                    Census.projectGraph root (Gate.solutionProjects solutionText)
                    |> List.map withGlobs
                    |> Census.assemble root costs
            }

            File.WriteAllText(censusPath, Census.render census)

            Trace.tracefn
                "▶ Census: %d projects, %.0f s wall, written to %s."
                census.Projects.Length
                census.WallSeconds
                Census.fileName)

    // ─── The gate manifest: bodies bound, rows registered ──────────────
    //
    // Every leg body above is bound to its row here, once all of them are
    // defined, and every row is registered with the lane this process runs:
    // `VerifyAll` folds the selected `Local` rows and names the rest in its
    // trailer. A new gate is a row in GateManifest.fs and one binding here.
    let bodies: GateManifest.Bodies = {
        // The temp hygiene check rides the GateReconcile leg, which runs after
        // every leg that ran beside another, in every lane, and is the gate's
        // other "the run reconciles with the tree" check. Each check's verdict
        // leads with its own name, so the row's failure says which failed.
        GateReconcile =
            fun () ->
                match runGateReconcile (), runTempHygiene () with
                | Verdict.Fail a, Verdict.Fail b -> Verdict.Fail(a + "; " + b)
                | Verdict.Fail a, _
                | _, Verdict.Fail a -> Verdict.Fail a
                | reconciled, _ -> reconciled
        ClientTier =
            fun () ->
                Trace.tracefn "▶ VerifyAll: ClientTier (src/ToolUp.AI.Client.Tests, via the VerifyClientTier recipe)"
                runVerifyClientTier ()
        Samples =
            fun () ->
                Trace.tracefn "▶ VerifyAll: Samples (samples/, via the VerifySamples recipe)"
                Gate.verdictOf runVerifySamples
        Analyzers =
            fun () ->
                Trace.tracefn "▶ VerifyAll: Analyzers (TUA rules over src/, via the Remoting.Analyzers pack)"
                Gate.verdictOfExit (runVerifyAnalyzers ())
        ScopeLiterals =
            fun () ->
                Trace.tracefn
                    "▶ VerifyAll: ScopeLiterals (the scope grammar's one home, via VerifyScopeLiterals; the document store's, via VerifyBlobDownloads; the access context's, via VerifyAccessFallbacks)"

                let scopeLiterals = runVerifyScopeLiterals __SOURCE_DIRECTORY__
                let blobDownloads = runVerifyBlobDownloads __SOURCE_DIRECTORY__
                let accessFallbacks = runVerifyAccessFallbacks __SOURCE_DIRECTORY__
                Gate.verdictOfExit (List.max [ scopeLiterals; blobDownloads; accessFallbacks ])
        ServiceConfigFold =
            fun () ->
                Trace.tracefn
                    "▶ VerifyAll: ServiceConfigFold (the closure-fold's one home, via VerifyServiceConfigFold)"

                Gate.verdictOfExit (runVerifyServiceConfigFold __SOURCE_DIRECTORY__)
        DeprecatedNavGroupFallback =
            fun () ->
                Trace.tracefn "▶ VerifyAll: DeprecatedNavGroupFallback (modules gated by the group-name fallback)"
                DeprecatedNavGroupFallback.leg (Trace.tracefn "%s") __SOURCE_DIRECTORY__
        FuaranOneVersionPerFamily =
            fun () ->
                Trace.tracefn
                    "▶ VerifyAll: FuaranOneVersionPerFamily (Fuaran floors beside the published Fuaran.UI, and one substrate version per restore graph, via VerifyFuaranOneVersionPerFamily)"

                Gate.verdictOfExit (
                    runVerifyFuaranOneVersionPerFamily fuaranPropsFile fuaranFloorsFile fuaranBoundaryFile
                )
        FuaranPublishedConsumerBuild =
            fun () ->
                Trace.tracefn
                    "▶ VerifyAll: FuaranPublishedConsumerBuild (the fact tier and the chart builders beside the published Fuaran.UI, via VerifyFuaranPublishedConsumerBuild)"

                Gate.verdictOf (fun () -> runVerifyFuaranPublishedConsumerBuild None None)
        FuaranRuntimeBinding =
            fun () ->
                Trace.tracefn
                    "▶ VerifyAll: FuaranRuntimeBinding (every resolved Fuaran package's references, via VerifyFuaranRuntimeBinding)"

                Gate.verdictOfExit (runVerifyFuaranRuntimeBinding [])
        MergeDrivers = runMergeDrivers
        AIWireFable = fun () -> runWireFable "src/ToolUp.AI.Wire.Fable.Tests" "output/Program.js" "AI.Wire.Fable"
        AIWireConformanceFable =
            fun () ->
                runWireFable "src/ToolUp.AI.Wire.Conformance/Fable" "output/ProgramFable.js" "AI.Wire.Conformance.Fable"
        DocSnippets = runVerifyDocSnippets
        SourceCitations = runVerifySourceCitations
        BlobResultsChecked = runVerifyBlobResultsChecked
        RawControlBytes = runVerifyRawControlBytes
        Templates = fun () -> Gate.verdictOf runVerifyTemplates
        PackagedModuleTemplate =
            fun () -> Gate.verdictOf (fun () -> TemplateGate.run TemplateGatePackages.verifyPackagedModuleTemplate)
        DataPlatformTemplate =
            fun () -> Gate.verdictOf (fun () -> TemplateGate.run TemplateGatePackages.verifyDataPlatformTemplate)
        BrowserSmoke = runVerifyBrowserSmoke
        SemVerBump = fun () -> Gate.verdictOf runVerifySemVerBump
        ReleaseChannel = fun () -> Gate.verdictOf runVerifyReleaseChannel
        PublishedPackages = fun () -> Gate.verdictOf runVerifyPublishedPackages
    }

    let manifest = GateManifest.rows bodies

    for row in manifest do
        Gate.register verifyLane { row with Lanes = effectiveLanes row }

    for subset, rowNames in GateManifest.verifyAllSubsets manifest do
        Gate.registerSubset subset rowNames

    for declared in GateManifest.shardedRows do
        Gate.registerShards declared.Row (GateManifest.shardingIn verifyLane declared)

    // A body row that runs beside others is this driver again, running the one
    // row: `Gate --run` below, which writes the verdict where it is asked to.
    let driver = System.Reflection.Assembly.GetExecutingAssembly().Location

    for declared in GateManifest.bodyRows do
        Gate.registerBody declared ("dotnet", [ driver; "Gate"; "--run"; declared.Row ])

    for row, trees in GateManifest.treeWalkers do
        Gate.registerWalks row trees

    // The manifest's renders, checked or written, and one row run alone.
    //
    //   dotnet run -- Gate                refuse a render that drifted
    //   dotnet run -- Gate --render       write EXPECTED_PACKS and the shard
    //                                     matrices into checks.yml, the CI table into CLAUDE.md and the
    //                                     record of what the gate reads into
    //                                     gate-reads.json
    //   dotnet run -- Gate --run <row>    run one row (build what it names,
    //                                     apply its floor), which is how the
    //                                     CI-only jobs invoke theirs and the
    //                                     command gate-reads.json gives each
    //                                     `ciOnly` leg
    //   dotnet run -- Gate --run <pack> "<list>"
    //                                     run the lists of one pack whose name
    //                                     holds the text, for a job that arms
    //                                     only those
    Target.create "Gate" (fun _ ->
        let root = __SOURCE_DIRECTORY__
        let checksPath = Path.Combine(root, ".github", "workflows", "checks.yml")
        let claudePath = Path.Combine(root, "CLAUDE.md")
        let readsPath = Path.Combine(root, GateManifest.GateReadsFile)

        match Flags.value "--run" flags with
        | Some name ->
            let row =
                match manifest |> List.tryFind (fun r -> r.Name = name) with
                | Some r -> r
                | None ->
                    failwithf
                        "Gate --run: no row named `%s`. The rows: %s."
                        name
                        (manifest |> List.map _.Name |> String.concat ", ")

            Trace.tracefn
                "▶ Gate --run %s (%s; reads %s)"
                row.Name
                (match row.Where |> Set.toList |> List.map Gate.siteName with
                 | [] -> "operator-run"
                 | sites -> String.concat ", " sites)
                (match row.Reads with
                 | [] -> "nothing"
                 | reads -> reads |> List.map Gate.inputName |> String.concat ", ")

            let verdict =
                match row.Kind with
                | LegKind.ExpectoPack project ->
                    // Alone, the row builds what it names and reads the
                    // environment it was given; the scrub is `VerifyAll`'s.
                    Proc.exec "dotnet" [ "build"; project; "--nologo" ] root
                    |> Proc.ensure
                    |> ignore

                    let only =
                        match flags.Positionals with
                        | [] -> []
                        | [ list ] -> [ "--filter-test-list"; list ]
                        | lists -> failwithf "Gate --run %s takes one test list, not %d." row.Name lists.Length

                    TestPackHost.runPack only [] (TestPack.create row.Name project)
                | LegKind.Body run ->
                    try
                        run ()
                    with ex ->
                        Verdict.Fail("raised: " + ex.Message)
                | LegKind.Script path ->
                    Gate.verdictOfExit (Proc.exec "pwsh" [ "-NoProfile"; "-File"; path ] root).ExitCode

            match System.Environment.GetEnvironmentVariable Gate.VerdictVariableName with
            | null
            | "" -> ()
            | answer -> File.WriteAllText(answer, Gate.renderVerdict verdict)

            Trace.tracefn "Gate --run %s: %s" row.Name (Gate.statusToken (judged row.Name verdict))
            ensure row.Name verdict
        | None ->
            let floors = GateManifest.verifyAllJobFloors manifest
            let totalFloor = floors |> List.sumBy snd

            let floorSummary =
                floors |> List.map (fun (job, n) -> sprintf "%s=%d" job n) |> String.concat ", "

            let checksText = File.ReadAllText checksPath
            let claudeText = File.ReadAllText claudePath
            let table = GateManifest.ciTable (GateManifest.jobIds checksText) manifest

            if Flags.has "--render" flags then
                File.WriteAllText(
                    checksPath,
                    checksText
                    |> GateManifest.renderJobExpectedPacks floors
                    |> GateManifest.renderJobShards (GateManifest.shardedJobs manifest)
                )

                match GateManifest.spliceRegion GateManifest.CiTableBegin GateManifest.CiTableEnd table claudeText with
                | Some text -> File.WriteAllText(claudePath, text)
                | None ->
                    failwith "Gate --render: CLAUDE.md carries no gate-manifest:ci-table markers to render between."

                File.WriteAllText(readsPath, GateManifest.renderGateReads ())

                Trace.tracefn
                    "▶ Gate --render: EXPECTED_PACKS (%s; total %d) written to checks.yml; the CI table (%d job(s)) written to CLAUDE.md; %s written (%d read(s))."
                    floorSummary
                    totalFloor
                    (table.Length - 2)
                    GateManifest.GateReadsFile
                    (GateManifest.gateReads ()).Length
            else
                let findings = [
                    yield!
                        Gate.partitionFindings
                            (GateManifest.localRows manifest |> List.map _.Name)
                            (GateManifest.verifyAllSubsets manifest)

                    for job, floor in floors do
                        match GateManifest.readJobExpectedPacks job checksText with
                        | Some n when n = floor -> ()
                        | Some n ->
                            sprintf
                                "checks.yml job `%s` declares EXPECTED_PACKS: %d; the manifest's `%s` rows count %d"
                                job
                                n
                                job
                                floor
                        | None -> sprintf "checks.yml job `%s` declares no EXPECTED_PACKS" job

                    yield! GateManifest.shardJobFindings (GateManifest.shardedJobs manifest) checksText
                    yield! GateManifest.bodyRowFindings manifest

                    match GateManifest.regionLines GateManifest.CiTableBegin GateManifest.CiTableEnd claudeText with
                    | Some lines when lines = table -> ()
                    | Some _ -> "CLAUDE.md's generated CI table is not the render of the manifest's `Where`"
                    | None -> "CLAUDE.md carries no gate-manifest:ci-table markers"

                    yield!
                        GateManifest.gateReadsFindings
                            manifest
                            (if File.Exists readsPath then
                                 Some(File.ReadAllText readsPath)
                             else
                                 None)

                    let timingsPath = Path.Combine(root, GateManifest.GateTimingsFile)

                    let timingsErrors, timingsWarnings =
                        GateManifest.timingsFindings
                            manifest
                            (GateManifest.machineLabel System.Environment.MachineName)
                            System.DateTimeOffset.UtcNow
                            (if File.Exists timingsPath then
                                 Some(File.ReadAllText timingsPath)
                             else
                                 None)

                    for w in timingsWarnings do
                        Trace.traceImportant (sprintf "Gate: %s" w)

                    yield! timingsErrors
                ]

                match findings with
                | [] ->
                    Trace.tracefn
                        "▶ Gate: OK — EXPECTED_PACKS (%s; total %d), the CI table and gate-reads.json are the manifest's renders, and gate-timings.json measures its rows (%d row(s))."
                        floorSummary
                        totalFloor
                        manifest.Length
                | drifted ->
                    failwithf
                        "Gate: %d render(s) drifted — %s. Run `dotnet run --project Build.fsproj -- Gate --render` and commit the result; the rows in GateManifest.fs are the source."
                        drifted.Length
                        (String.concat "; " drifted))

    // The recorded gate runs, folded: each run's admission line, then the
    // per-lane and per-row medians. `--record` writes this machine's fold as
    // its section of `gate-timings.json`, the committed record the rows'
    // budgets are read from, and keeps every other machine's section as it
    // is: the window is `--since` days (default seven) ending at this
    // machine's newest recorded run, so the same journal folds to the same
    // section, a record that already holds that section is left as it is,
    // and a section whose window ended more than `SectionAgeOut` before the
    // newest section's is dropped with a line naming it.
    //
    //   dotnet run -- GateTimings [--since <days>] [--record]
    Target.create "GateTimings" (fun _ ->
        let root = __SOURCE_DIRECTORY__

        let since =
            Flags.value "--since" flags
            |> Option.map (fun d -> System.TimeSpan.FromDays(float d))

        match VerifyGate.commonGitDir (Path.getFullName ".") with
        | Error why -> failwithf "GateTimings: %s" why
        | Ok dir ->
            let file = VerifyGate.Runs.path dir
            let text = if File.Exists file then File.ReadAllText file else ""
            let runs, skipped = VerifyGate.Runs.parse text

            if skipped > 0 then
                Trace.traceImportantfn "GateTimings: %d line(s) of %s were not records and were skipped." skipped file

            if not (Flags.has "--record" flags) then
                for line in VerifyGate.Runs.report System.DateTimeOffset.UtcNow since runs do
                    Trace.tracefn "%s" line
            else
                let path = Path.Combine(root, GateManifest.GateTimingsFile)
                let rows = GateManifest.rows GateManifest.unbound
                let width = since |> Option.defaultValue (System.TimeSpan.FromDays 7.)

                match
                    VerifyGate.Runs.fold
                        System.Environment.MachineName
                        (GateManifest.localRows rows |> List.map _.Name)
                        width
                        runs
                with
                | Error why -> Trace.traceImportantfn "GateTimings --record: %s in %s; nothing written." why file
                | Ok folded ->
                    let existing =
                        if File.Exists path then
                            Some(File.ReadAllText path)
                        else
                            None

                    let recorded =
                        GateManifest.recordFold existing folded.Label folded.Section (VerifyGate.headCommit root)

                    recorded.Discarded
                    |> Option.iter (fun why ->
                        Trace.traceImportantfn
                            "GateTimings --record: the existing %s is not a record this fold can keep (%s); nothing in it is kept."
                            GateManifest.GateTimingsFile
                            why)

                    for label, until in recorded.Dropped do
                        Trace.traceImportantfn
                            "GateTimings --record: section %s dropped: its window ended %s, more than %d days before the newest section's."
                            label
                            (until.ToString "yyyy-MM-dd HH:mm")
                            (int GateManifest.SectionAgeOut.TotalDays)

                    let primary =
                        GateManifest.primarySection recorded.Record
                        |> Option.map fst
                        |> Option.defaultValue "none"

                    if recorded.Unchanged then
                        Trace.tracefn
                            "▶ GateTimings --record: %s already holds this fold (section %s, %d run(s); %d run(s) of other machines left out); not rewritten."
                            GateManifest.GateTimingsFile
                            folded.Label
                            folded.Section.Runs
                            folded.Ignored
                    else
                        match
                            GateManifest.timingsFindings
                                rows
                                folded.Label
                                System.DateTimeOffset.UtcNow
                                (Some recorded.Text)
                        with
                        | [], _ ->
                            File.WriteAllText(path, recorded.Text)

                            Trace.tracefn
                                "▶ GateTimings --record: %s written — section %s, %d run(s) from %s to %s, %d lane(s), %d row(s); %d run(s) of other machines left out; %d section(s), primary %s."
                                GateManifest.GateTimingsFile
                                folded.Label
                                folded.Section.Runs
                                (folded.Section.Since.ToString "yyyy-MM-dd HH:mm")
                                (folded.Section.Until.ToString "yyyy-MM-dd HH:mm")
                                folded.Section.Lanes.Length
                                folded.Section.Rows.Length
                                folded.Ignored
                                recorded.Record.Sections.Length
                                primary
                        | errors, _ ->
                            failwithf
                                "GateTimings --record: the fold would fail GateReconcile, so nothing was written — %s. Widen --since to a window the rows ran in, or declare a seed."
                                (String.concat "; " errors))


    ClientCache.cleanRequested <-
        match System.Environment.GetEnvironmentVariable "TOOLUP_GATE_CLEAN_CACHE" with
        | null
        | ""
        | "0" -> false
        | value -> not (System.String.Equals(value, "false", System.StringComparison.OrdinalIgnoreCase))

    TestPackHost.configuredCaseLimit <-
        Some {
            PerCase = GateManifest.caseLimit
            RecordThreads = CaseWatch.recordStacks GateManifest.HangRecordsDir
        }

    TestPackHost.configuredPackDegree <-
        match System.Environment.GetEnvironmentVariable "TOOLUP_GATE_JOBS" with
        | null
        | "" -> None
        | value ->
            match System.Int32.TryParse value with
            | true, n when n > 0 -> Some n
            | _ -> failwithf "VerifyAll: TOOLUP_GATE_JOBS takes a positive whole number; got '%s'." value

    // `VerifyAll` serialises itself machine-wide, per repository:
    // a named OS mutex keyed on `git rev-parse --git-common-dir`, so every
    // worktree of this clone contends for ONE gate and a second run waits
    // visibly instead of thrashing the first. An outside queue of the
    // CITABLE runs cannot see the advisory ones (a lane run before a merge,
    // a hand `verify.ps1`); this covers those. Taken here,
    // around the whole run, so the build-once step is inside it too. Every
    // other target passes straight through; `TOOLUP_VERIFY_NO_GATE_MUTEX=1`
    // opts out. See `VerifyGate.fs` for the design and its bounds.
    VerifyGate.around (Directory.GetCurrentDirectory()) args (fun () ->
        execute (if isSelectedRun then [| "VerifyAll" |] else args))