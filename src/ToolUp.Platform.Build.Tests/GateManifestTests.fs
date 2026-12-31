// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.GateManifestTests

open System
open System.IO
open System.Text.RegularExpressions
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Build
open ToolUp.Forge
open ToolUp.Forge.TestLane

// ─── The gate manifest's renders, and their parity with the workflows ──
//
// `GateManifest.rows` is the one list of what the forge gate runs; CI's
// `EXPECTED_PACKS`, the CI table in `CLAUDE.md`, the pure lane and the
// `verify-all` floor are renders of it. Each render is held here against
// the tree, and each parity rule is shown red by one perturbation of the
// manifest or the workflow text, so a green here is not vacuous.

let private root = GateReconcileTests.repoRoot

let private rows = GateManifest.rows GateManifest.unbound

let private read (relative: string) =
    File.ReadAllText(Path.Combine(root, relative))

/// Every workflow under `.github/workflows`, by file name.
let private workflows () =
    Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml")
    |> Array.map (fun f -> Path.GetFileName f, File.ReadAllText f)
    |> List.ofArray

/// The parity between the rows' `Where` and the workflows: every
/// `checks.yml` job is a row's `Ci` site or a named CI-only reason; every
/// row's `Ci` job exists in some workflow and runs one of the row's tokens;
/// every `Release` row is invoked by `publish-nuget.yml`.
let parityFindings (rows: GateLeg<Lane> list) (workflows: (string * string) list) : string list =
    let text name =
        workflows
        |> List.tryFind (fst >> (=) name)
        |> Option.map snd
        |> Option.defaultValue ""

    let checksJobs = GateManifest.jobIds (text "checks.yml")
    let rowJobs = rows |> List.collect GateManifest.jobsOf |> List.distinct
    let ciOnly = GateManifest.ciOnlyJobs |> List.map fst

    [
        for job in checksJobs do
            if not (List.contains job rowJobs) && not (List.contains job ciOnly) then
                sprintf
                    "job `%s` in checks.yml is neither a row's `Ci` site nor a named CI-only reason: a job in no row is a gate the manifest cannot see"
                    job

        for job in ciOnly do
            if not (List.contains job checksJobs) then
                sprintf "the CI-only reason names job `%s`, which checks.yml does not declare" job

        for row in rows do
            for job in GateManifest.jobsOf row do
                match workflows |> List.tryPick (fun (_, t) -> PublishedSmoke.jobBlock job t) with
                | None -> sprintf "row `%s` says `Ci \"%s\"`, and no workflow declares that job" row.Name job
                | Some block ->
                    let body = String.concat "\n" block

                    if not (GateManifest.runTokens job row |> List.exists body.Contains) then
                        sprintf
                            "job `%s` runs none of row `%s`'s tokens (%s): the row says the job runs it and the job does not"
                            job
                            row.Name
                            (String.concat " / " (GateManifest.runTokens job row))

            if Set.contains Site.Release row.Where then
                let release = text "publish-nuget.yml"

                if not (GateManifest.runTokens "" row |> List.exists release.Contains) then
                    sprintf "row `%s` says `Release`, and publish-nuget.yml invokes none of its tokens" row.Name
    ]

/// The pure lane's summary block as characterised on 2026-11-02 over tree
/// 71864484, before the manifest existed: the byte oracle the fold's
/// tokens are held to. Every pack row with `Reads = []`, in row order,
/// then the `GateReconcile` row, which runs in every lane.
let characterisedPureBlock = [
    "VerifyAll summary:"
    "  PASS — Voice"
    "  PASS — AlgorithmProviders"
    "  PASS — AssetStore"
    "  PASS — Reporting"
    "  PASS — Webhooks"
    "  PASS — Experiments"
    "  PASS — Workflow"
    "  PASS — Metrics"
    "  PASS — GateReconcile"
]

/// The name a test pack's row carries, derived from its project path: the
/// project file's name with the leading `ToolUp.` removed and the `Tests`
/// segment removed wherever it sits, the dots kept.
let packRowName (project: string) =
    let stem = Path.GetFileNameWithoutExtension project

    let stem =
        if stem.StartsWith("ToolUp.", StringComparison.Ordinal) then
            stem.Substring "ToolUp.".Length
        else
            stem

    stem.Split '.' |> Array.filter ((<>) "Tests") |> String.concat "."

/// Pack rows whose name departs from `packRowName`, each with why. A row
/// that needs a different name is an entry here, never a looser rule.
let packRowNameExceptions: (string * string) list = []

/// Every test-pack row (in `VerifyAll` and elsewhere) whose name is not the
/// one its project path derives, naming the row and the expected name.
let packRowNameFindings (rows: GateLeg<Lane> list) : string list = [
    for row in rows do
        match row.Kind with
        | LegKind.ExpectoPack project ->
            let expected = packRowName project

            if
                row.Name <> expected
                && not (packRowNameExceptions |> List.exists (fst >> (=) row.Name))
            then
                sprintf "pack row `%s` runs %s; by the naming rule it is `%s`" row.Name project expected
        | LegKind.Body _
        | LegKind.Script _ -> ()
]

// ─── The lists a live PostgreSQL arms ────────────────────────────────
//
// A live list is one Pending case until its connection variable is set, and
// that case's name says which variable. So the lists are read from the built
// packs themselves: asked for their cases with the job's variables unset, each
// answers with one case for every list they arm, and asked again with a
// connection that nothing opens, with the cases themselves.

/// One line of the job's `LIVE_LISTS`.
type private LiveList = {
    Floor: int
    Row: string
    Name: string
}

let private liveJob (checks: string) : string list =
    PublishedSmoke.jobBlock GateManifest.PostgresLiveJob checks
    |> Option.map List.ofSeq
    |> Option.defaultValue []

let private liveListsOf (job: string list) : LiveList list = [
    for line in job do
        let m = Regex.Match(line, @"^\s*(\d+) \| (\S+) \| (.+?)\s*$")

        if m.Success then
            {
                Floor = int m.Groups[1].Value
                Row = m.Groups[2].Value
                Name = m.Groups[3].Value
            }
]

/// The job's own connection variables.
let private liveVariables (job: string list) : string list = [
    for line in job do
        let m = Regex.Match(line, @"^\s+(TOOLUP_\w+): Host=")

        if m.Success then
            m.Groups[1].Value
]

/// The cases `project`'s built pack lists with every one of `variables` set to
/// `value`. A console's code page rewrites a dash, so names compare without.
let private casesWith (project: string) (variables: string list) (value: string) : string list =
    let output = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, '/')
    let framework = Path.GetFileName output
    let configuration = Path.GetFileName(Path.GetDirectoryName output)

    let dll =
        Path.Combine(
            root,
            Path.GetDirectoryName project,
            "bin",
            configuration,
            framework,
            Path.GetFileNameWithoutExtension project + ".dll"
        )

    if not (File.Exists dll) then
        failtestf "%s is not built: run `dotnet build ToolUp.Forge.sln` first" dll

    match CaseWatch.casesOf (variables |> List.map (fun v -> v, value)) dll [] with
    | Some(_ :: _ as cases) -> cases
    | _ -> failtestf "%s did not list its cases" dll

let private comparable (name: string) =
    name |> String.filter (fun c -> Char.IsAscii c && c <> '-')

/// (project, variables) -> its cases unarmed, and armed.
let private listings =
    System.Collections.Concurrent.ConcurrentDictionary<string * string list, string list * string list>()

/// What leaves a list the job's variables arm out of the job: a pack that reads
/// one and that the job does not run, or runs in part; a list with no floor;
/// and a floor over the list's count, or under it by more than the margin, a
/// tenth of the count rounded up.
let private liveListFindings (rows: GateLeg<Lane> list) (checks: string) : string list =
    let job = liveJob checks
    let variables = liveVariables job
    let declared = liveListsOf job

    [
        if List.isEmpty variables then
            "the job sets no connection variable"

        for row in rows do
            match row.Kind with
            | LegKind.ExpectoPack project ->
                let reads =
                    variables |> List.exists (fun v -> List.contains (Input.Env v) row.Reads)

                if not reads then
                    let sources =
                        Directory.GetFiles(
                            Path.Combine(root, Path.GetDirectoryName project),
                            "*.fs",
                            SearchOption.TopDirectoryOnly
                        )
                        |> Array.map File.ReadAllText

                    for v in variables do
                        if sources |> Array.exists _.Contains("\"" + v + "\"") then
                            sprintf "row `%s` does not declare %s, which its tests read" row.Name v
                elif not (Set.contains (Site.Ci GateManifest.PostgresLiveJob) row.Where) then
                    sprintf "row `%s` reads a variable the job sets, and the job does not run it" row.Name
                else
                    let whole = "Gate --run " + row.Name

                    if
                        job
                        |> List.filter (fun line -> Regex.IsMatch(line, Regex.Escape whole + @"(?![\w.])"))
                        |> List.exists _.TrimEnd().EndsWith(whole)
                        |> not
                    then
                        sprintf "the job does not run `%s` whole" row.Name

                    let unarmed, armed =
                        listings.GetOrAdd(
                            (project, variables),
                            fun _ ->
                                casesWith project variables "",
                                casesWith project variables "Host=127.0.0.1;Port=1;Username=none;Database=none"
                                |> List.map comparable
                        )

                    let mine =
                        declared
                        |> List.filter (fun l -> l.Row = row.Name)
                        |> List.map (fun l -> l, comparable l.Name + ".")

                    for case in unarmed do
                        let at = case.LastIndexOf '.' + 1
                        let named = Regex.Matches(case.Substring at, @"TOOLUP_\w+") |> Seq.map _.Value

                        // A case that names another variable too is a list the
                        // job's variables do not arm: a measurement, by hand.
                        if
                            not (Seq.isEmpty named)
                            && named |> Seq.forall (fun v -> List.contains v variables)
                            && not (
                                mine
                                |> List.exists (fun (_, name) ->
                                    name.StartsWith(comparable (case.Substring(0, at)), StringComparison.Ordinal))
                            )
                        then
                            sprintf
                                "the list of `%s` is armed by the job and has no line in its LIVE_LISTS: add one, with the list's count as its floor"
                                case

                    for list, name in mine do
                        let count =
                            armed |> List.filter _.StartsWith(name, StringComparison.Ordinal) |> List.length

                        if list.Floor > count || list.Floor < max 1 (count - (count + 9) / 10) then
                            sprintf
                                "`%s` holds %d case(s), and its floor in LIVE_LISTS is %d: set it to the count"
                                list.Name
                                count
                                list.Floor
            | LegKind.Body _
            | LegKind.Script _ -> ()

        for list in declared do
            if not (rows |> List.exists (fun r -> r.Name = list.Row)) then
                sprintf "LIVE_LISTS names row `%s`, which the manifest does not hold" list.Row
    ]

let tests =
    testList "the gate manifest" [
        test "every test-pack row is named for its project: ToolUp. and the Tests segment removed, dots kept" {
            match packRowNameFindings rows with
            | [] -> ()
            | found -> failtestf "pack rows off the naming rule:\n  %s" (String.concat "\n  " found)

            for name, _ in packRowNameExceptions do
                Expect.exists rows (fun r -> r.Name = name) (sprintf "the exception `%s` names a row" name)
        }

        test "the naming rule is red for a misnamed pack row, in VerifyAll and elsewhere" {
            let misnamed =
                rows
                |> List.map (fun r ->
                    match r.Name with
                    | "Platform.Build" -> { r with Name = "Build" }
                    | "AI.Wire" -> { r with Name = "WireTests" }
                    | _ -> r)

            let found = packRowNameFindings misnamed

            Expect.exists
                found
                (fun f -> f.Contains "`Build`" && f.Contains "`Platform.Build`")
                "a VerifyAll pack row under the old name is red, naming the expected one"

            Expect.exists
                found
                (fun f -> f.Contains "`WireTests`" && f.Contains "`AI.Wire`")
                "a CI-only pack row under the old name is red too"

            Expect.equal
                (packRowName "src/SvgRasterizers/Skia.Tests/ToolUp.OpenXml.SvgRasterizer.Skia.Tests.fsproj")
                "OpenXml.SvgRasterizer.Skia"
                "the project file's name decides, not its folder"

            Expect.equal
                (packRowName "src/ToolUp.Platform.Tests.Remoting/ToolUp.Platform.Tests.Remoting.fsproj")
                "Platform.Remoting"
                "the Tests segment goes wherever it sits"
        }

        test "every renamed row's old name is no row, and its current name is one" {
            for old, current in GateManifest.renamedRows do
                Expect.isFalse
                    (rows |> List.exists (fun r -> r.Name = old))
                    (sprintf "`%s` was renamed, and no row carries it" old)

                Expect.isTrue
                    (rows |> List.exists (fun r -> r.Name = current))
                    (sprintf "`%s` names a row of the manifest" current)

                Expect.equal (GateManifest.currentRowName old) current (sprintf "`%s` reads as `%s`" old current)
        }

        test "every row names something that exists, has a lane, and no name repeats" {
            Expect.isGreaterThanOrEqual rows.Length 30 "the manifest carries the packs and the legs"
            Expect.equal (rows |> List.map _.Name |> List.distinct |> List.length) rows.Length "row names are unique"

            for row in rows do
                Expect.isNonEmpty (Set.toList row.Lanes) (sprintf "row `%s` names at least one lane" row.Name)

                match row.Kind with
                | LegKind.ExpectoPack project ->
                    Expect.isTrue
                        (File.Exists(Path.Combine(root, project)))
                        (sprintf "row `%s` names project %s, which is not on disk" row.Name project)
                | LegKind.Script path ->
                    Expect.isTrue
                        (File.Exists(Path.Combine(root, path)))
                        (sprintf "row `%s` names script %s, which is not on disk" row.Name path)
                | LegKind.Body _ -> ()
        }

        test "the pack view is the Local pack rows, and a row that reads nothing is in the pure lane" {
            let packs = Gate.packs rows
            Expect.equal packs.Length 67 "sixty-seven packs run locally"

            for row in rows do
                match row.Kind with
                | LegKind.ExpectoPack _ when Set.contains Site.Local row.Where ->
                    Expect.equal
                        (Set.contains Lane.Pure row.Lanes)
                        (List.isEmpty row.Reads)
                        (sprintf "pack `%s` is in the pure lane exactly when its reads are empty" row.Name)
                | _ -> ()
        }

        test "Platform.Build is in the preflight lane" {
            let platformBuild = rows |> List.find (fun r -> r.Name = "Platform.Build")

            Expect.isTrue (Set.contains Lane.Preflight platformBuild.Lanes) "Platform.Build is in Lane.Preflight"
        }

        test "the parallel VerifyAll subsets partition the full lane, and checks.yml declares every floor" {
            let localNames = GateManifest.localRows rows |> List.map _.Name
            let subsets = GateManifest.verifyAllSubsets rows
            let floors = GateManifest.verifyAllJobFloors rows
            let checks = read ".github/workflows/checks.yml"

            match Gate.partitionFindings localNames subsets with
            | [] -> ()
            | found -> failtestf "VerifyAll subset partition findings:\n  %s" (String.concat "\n  " found)

            Expect.equal
                (floors |> List.sumBy snd)
                localNames.Length
                "the parallel VerifyAll subset job floors sum to every Local full-lane row"

            for job, floor in floors do
                Expect.isGreaterThan floor 0 (sprintf "job `%s` runs at least one row" job)

                Expect.equal
                    (GateManifest.readJobExpectedPacks job checks)
                    (Some floor)
                    (sprintf
                        "EXPECTED_PACKS in checks.yml job `%s` is the manifest's render — `dotnet run -- Gate --render` writes it"
                        job)
        }

        test "VerifyAll subset selection and partition checks go red on missing, overlapping, unknown and empty subsets" {
            let localNames = GateManifest.localRows rows |> List.map _.Name
            let subsets = GateManifest.verifyAllSubsets rows

            let registered: Gate.Registered list =
                rows
                |> List.map (fun r -> {
                    Name = r.Name
                    Kind = r.Kind
                    Where = r.Where
                    Reads = r.Reads
                    Budget = r.Budget
                    Floor = r.Floor
                    Selected = true
                })

            match Gate.selectSubset subsets "samples" registered with
            | Ok selected ->
                Expect.equal (selected |> List.map _.Name) [ "Samples" ] "subset `samples` selects only Samples"
            | Error why -> failtestf "expected Ok for `samples`, got Error: %s" why

            match Gate.selectSubset subsets "no-such-subset" registered with
            | Error why ->
                Expect.stringContains why "no-such-subset" "unknown subset names what was requested"
                Expect.stringContains why "platform" "unknown subset lists the registered subsets"
            | Ok _ -> failtest "unknown subset must return Error"

            // Missing row -> red
            let dropped =
                subsets
                |> List.map (fun (s, rs) -> s, rs |> List.filter ((<>) "Samples"))
                |> List.filter (fun (_, rs) -> not (List.isEmpty rs))

            Expect.exists
                (Gate.partitionFindings localNames dropped)
                (fun f -> f.Contains "`Samples`" && f.Contains "not in any subset")
                "a missing row is red"

            // Overlapping row -> red naming both subsets
            let overlapped =
                subsets
                |> List.map (fun (s, rs) -> if s = "platform" then s, rs @ [ "Samples" ] else s, rs)

            Expect.exists
                (Gate.partitionFindings localNames overlapped)
                (fun f -> f.Contains "`Samples`" && f.Contains "platform" && f.Contains "samples")
                "a row in two subsets is red naming both"

            // Unknown row -> red
            let withUnknown =
                subsets
                |> List.map (fun (s, rs) -> if s = "samples" then s, rs @ [ "GhostRow" ] else s, rs)

            Expect.exists
                (Gate.partitionFindings localNames withUnknown)
                (fun f -> f.Contains "`GhostRow`" && f.Contains "not in the lane")
                "a row outside the lane is red"

            // Empty subset -> red
            Expect.exists
                (Gate.partitionFindings localNames (subsets @ [ "empty", [] ]))
                (fun f -> f.Contains "`empty`" && f.Contains "empty")
                "an empty subset is red"
        }

        test "checks.yml wires gate-check tree matching and aggregates every parallel VerifyAll job" {
            let checks = read ".github/workflows/checks.yml"

            match PublishedSmoke.jobBlock GateManifest.GateCheckJob checks with
            | None -> failtest "checks.yml declares no gate-check job"
            | Some block ->
                let body = String.concat "\n" block
                Expect.stringContains body "HEAD^{tree}" "gate-check matches on the git tree OID"
                Expect.stringContains body "refs/heads/main" "tree skip is scoped to pushes on main"

            match PublishedSmoke.jobBlock GateManifest.VerifyAllJob checks with
            | None -> failtest "checks.yml declares no verify-all aggregator job"
            | Some block ->
                let body = String.concat "\n" block

                for job, _ in GateManifest.verifyAllSubsetJobs do
                    Expect.stringContains body job (sprintf "verify-all aggregates `%s`" job)
        }

        test "the CLAUDE.md CI table is the render of Where" {
            let claude = read "CLAUDE.md"
            let jobs = GateManifest.jobIds (read ".github/workflows/checks.yml")
            let expected = GateManifest.ciTable jobs rows

            match GateManifest.regionLines GateManifest.CiTableBegin GateManifest.CiTableEnd claude with
            | None -> failtest "CLAUDE.md carries no gate-manifest:ci-table markers"
            | Some actual ->
                Expect.equal actual expected "the generated region is the manifest's render — `Gate --render` writes it"
        }

        test "every checks.yml job is a row or a named reason, and every row's job runs it" {
            match parityFindings rows (workflows ()) with
            | [] -> ()
            | found -> failtestf "parity findings:\n  %s" (String.concat "\n  " found)
        }

        test
            "the parity is red for a job with no row, a row with no job, a job that does not run its row, and a drifted floor" {
            let real = workflows ()

            let checks = real |> List.find (fst >> (=) "checks.yml") |> snd

            let withJob =
                real
                |> List.map (fun (n, t) ->
                    if n = "checks.yml" then
                        n, t + "\n  stranger:\n    runs-on: ubuntu-latest\n"
                    else
                        n, t)

            Expect.exists
                (parityFindings rows withJob)
                (fun f -> f.Contains "`stranger`")
                "a job added without a row is red"

            let orphan =
                rows
                @ [
                    {
                        rows.Head with
                            Name = "Orphan"
                            Where = set [ Site.Ci "no-such-job" ]
                    }
                ]

            Expect.exists
                (parityFindings orphan real)
                (fun f -> f.Contains "`Orphan`")
                "a row naming a job no workflow has is red"

            let unrun =
                rows
                @ [
                    {
                        rows.Head with
                            Name = "Unrun"
                            Where = set [ Site.Ci "fantomas" ]
                    }
                ]

            Expect.exists
                (parityFindings unrun real)
                (fun f -> f.Contains "`Unrun`")
                "a row whose job runs none of its tokens is red"

            Expect.isTrue (checks.Contains "EXPECTED_PACKS") "the floor is in the workflow"

            let drifted =
                GateManifest.renderJobExpectedPacks [ GateManifest.VerifyPacksJob, 1 ] checks

            Expect.notEqual
                (GateManifest.readJobExpectedPacks GateManifest.VerifyPacksJob drifted)
                (Some(Gate.ciFloor GateManifest.VerifyPacksJob rows))
                "a drifted floor reads back different from the manifest's, which is what `Gate --check` refuses"
        }

        test "the live-Postgres job runs every list its variables arm, each against a floor near its count" {
            let checks = read ".github/workflows/checks.yml"

            match liveListFindings rows checks with
            | [] -> ()
            | findings -> failtestf "%s" (String.concat "\n" findings)

            let declared = liveListsOf (liveJob checks)
            Expect.isNonEmpty declared "the job names its lists"

            // The pgvector image is a PostgreSQL server with the extension
            // installed; its tag names the PostgreSQL major.
            Expect.stringContains
                (String.concat "\n" (liveJob checks))
                "image: pgvector/pgvector:pg"
                "the connection names a PostgreSQL service that carries pgvector"

            let red (name: string) (rows: GateLeg<Lane> list) (workflow: string) (says: string) =
                Expect.exists (liveListFindings rows workflow) (fun f -> f.Contains says) name

            let first = List.head declared
            let line = sprintf "%d | %s | %s" first.Floor first.Row first.Name

            red "a list with no floor" rows (checks.Replace(line, "")) "is armed by the job and has no line"

            red
                "a floor over the count"
                rows
                (checks.Replace(line, sprintf "%d | %s | %s" (first.Floor + 1000) first.Row first.Name))
                "holds"

            red
                "a floor far under the count"
                rows
                (checks.Replace(line, sprintf "1 | %s | %s" first.Row first.Name))
                "holds"

            red
                "a pack narrowed to one list"
                rows
                (checks.Replace("Gate --run EntityStores", "Gate --run EntityStores \"one list\""))
                "does not run `EntityStores` whole"

            red
                "a pack that reads the variable and is not the job's"
                (rows
                 |> List.map (fun r ->
                     if r.Name = "EntityStores" then
                         {
                             r with
                                 Where = Set.remove (Site.Ci GateManifest.PostgresLiveJob) r.Where
                         }
                     else
                         r))
                checks
                "row `EntityStores` reads a variable the job sets"

            red
                "a pack whose row does not declare the variable its tests read"
                (rows
                 |> List.map (fun r -> if r.Name = "EntityStores" then { r with Reads = [] } else r))
                checks
                "row `EntityStores` does not declare"
        }

        test "a Pending verdict is never counted as a pass" {
            let token = Gate.statusToken (Verdict.Pending "ANTHROPIC_API_KEY unset")
            Expect.isFalse (token.Contains "PASS") "not a PASS token"
            Expect.isFalse (token.Contains "FAIL") "not a FAIL token"
            Expect.stringStarts token "PENDING" "it says so by name"

            Expect.equal
                (Gate.judge "x" (Some(Floor.AtLeast 1)) (fun _ -> 0) (Verdict.Pending "unset"))
                (Verdict.Pending "unset")
                "a floor does not turn a pending arm into anything else"
        }

        test "a HighWater floor file reads past its # comment header to the number" {
            let text = "# The HIGH-WATER MARK, asserted by\n#\n# prose line\n\n577\n"
            Expect.equal (Gate.highWaterOfText text) 577 "comments and blanks are skipped"
            Expect.equal (Gate.highWaterOfText "577\n") 577 "a bare number still reads"
            Expect.throws (fun () -> Gate.highWaterOfText "# only comments\n" |> ignore) "no mark is a fault"
        }

        test "the fold's floors go red: below AtLeast, off Exactly, below a HighWater mark, and a floor over no count" {
            let pass n = Verdict.Pass(Some n)

            let isFail v =
                match v with
                | Verdict.Fail _ -> true
                | _ -> false

            Expect.equal
                (Gate.judge "f" (Some(Floor.AtLeast 100)) (fun _ -> 0) (pass 258))
                (pass 258)
                "above the floor passes"

            Expect.isTrue
                (isFail (Gate.judge "f" (Some(Floor.AtLeast 100)) (fun _ -> 0) (pass 3)))
                "below AtLeast is red"

            Expect.equal (Gate.judge "b" (Some(Floor.Exactly 8)) (fun _ -> 0) (pass 8)) (pass 8) "exactly passes"

            Expect.isTrue
                (isFail (Gate.judge "b" (Some(Floor.Exactly 8)) (fun _ -> 0) (pass 7)))
                "one short of Exactly is red"

            Expect.isTrue
                (isFail (Gate.judge "d" (Some(Floor.HighWater "m")) (fun _ -> 600) (pass 599)))
                "below the mark is red"

            Expect.equal
                (Gate.judge "d" (Some(Floor.HighWater "m")) (fun _ -> 600) (pass 600))
                (pass 600)
                "at the mark passes"

            Expect.isTrue
                (isFail (Gate.judge "n" (Some(Floor.AtLeast 1)) (fun _ -> 0) (Verdict.Pass None)))
                "a floor over an unknown count is red"

            Expect.equal
                (Gate.judge "n" None (fun _ -> 0) (Verdict.Pass None))
                (Verdict.Pass None)
                "no floor, no judgement"
        }

        test "a pack is launched with every other row's Env input cleared and its own kept" {
            let registered: Gate.Registered list =
                rows
                |> List.map (fun r -> {
                    Name = r.Name
                    Kind = r.Kind
                    Where = r.Where
                    Reads = r.Reads
                    Budget = r.Budget
                    Floor = r.Floor
                    Selected = true
                })

            let find name =
                registered |> List.find (fun r -> r.Name = name)

            let forms = Gate.scrubbedFor registered (find "Forms")
            let providers = Gate.scrubbedFor registered (find "AIProviders")
            Expect.contains forms "ANTHROPIC_API_KEY" "a pack that declares no key has every key cleared"
            Expect.isFalse (List.contains "ANTHROPIC_API_KEY" providers) "the pack that declares the key keeps it"
            Expect.contains providers "TOOLUP_PARITY_AZURITE" "and loses the ones it does not declare"
        }

        test "the pure lane's summary block reproduces the characterisation, token for token" {
            let pureRows =
                rows
                |> List.filter (fun r -> Set.contains Site.Local r.Where && Set.contains Lane.Pure r.Lanes)

            let block =
                "VerifyAll summary:"
                :: (pureRows
                    |> List.map (fun r -> sprintf "  %s — %s" (Gate.statusToken (Verdict.Pass None)) r.Name))

            Expect.equal block characterisedPureBlock "the rows the pure lane selects print the characterised block"
        }

        test "the exit-code and raise adapters keep the historical tokens" {
            Expect.equal (Gate.statusToken (Gate.verdictOfExit 0)) "PASS" "exit 0"

            Expect.equal
                (Gate.statusToken (Gate.verdictOfExit 3))
                "FAIL (exit 3)"
                "a non-zero exit, as the block always printed it"

            Expect.equal
                (Gate.verdictOf (fun () -> failwith "red"))
                (Verdict.Fail "red")
                "a failwith is the body's own red"

            Expect.throws
                (fun () -> Gate.verdictOf (fun () -> raise (InvalidOperationException "harness")) |> ignore)
                "any other exception is a harness fault"
        }

        testList "the record's CI-only legs" [
            // Derived without `ciOnlyLegs`: a row that names a CI job and is not
            // among the rows `VerifyAll` runs in the full lane.
            let expected =
                let local = GateManifest.localRows rows |> List.map _.Name

                rows
                |> List.filter (fun r -> not (List.isEmpty (GateManifest.jobsOf r)) && not (List.contains r.Name local))
                |> List.map _.Name

            test "the legs are the rows a CI job runs and VerifyAll does not, in row order" {
                let legs = GateManifest.ciOnly rows |> List.map (fun (leg, _, _) -> leg)
                Expect.equal legs expected "the legs follow the rule, not a hand list"
                Expect.isGreaterThanOrEqual legs.Length 11 "the wire, snippet, template, browser, perf and proof legs"

                for name in [ "DocSnippets"; "Templates"; "BrowserSmoke"; "Proofs" ] do
                    Expect.contains legs name (sprintf "%s is a leg" name)

                for name in
                    [
                        "SemVerBump"
                        "PublishedPackages"
                        "CoreWebVitals"
                        "Platform"
                        "Cloud.Parity"
                    ] do
                    Expect.isFalse
                        (List.contains name legs)
                        (sprintf "%s is not a leg: release-only, site-less, or a local row a CI job arms" name)
            }

            test "the rendered record names every leg with its command and its reads" {
                let record = GateManifest.renderGateReads ()

                for leg, command, reads in GateManifest.ciOnly rows do
                    Expect.stringContains record (sprintf "\"leg\": \"%s\"" leg) (sprintf "the record names %s" leg)

                    Expect.equal
                        command
                        (sprintf "dotnet run --project Build.fsproj -- Gate --run %s" leg)
                        "a leg runs locally through Gate --run"

                    Expect.stringContains record (sprintf "\"command\": \"%s\"" command) "the command is rendered"
                    Expect.isNonEmpty reads (sprintf "%s reads something" leg)
            }

            test "a new CI-only row appears in the rendered record with no other edit, reading everything" {
                let added: GateLeg<Lane> = {
                    Name = "NewCiCheck"
                    Kind = LegKind.Script "dev-scripts/new-ci-check.ps1"
                    Lanes = set [ Lane.Full ]
                    Where = set [ Site.Ci "new-ci-check" ]
                    Reads = [ Input.Tree ]
                    Budget = None
                    Floor = None
                }

                let record = GateManifest.renderGateReadsOf (rows @ [ added ])

                Expect.stringContains
                    record
                    "\"leg\": \"NewCiCheck\",\n      \"command\": \"dotnet run --project Build.fsproj -- Gate --run NewCiCheck\",\n      \"reads\": [\n        \"**\"\n      ]"
                    "the undeclared leg is rendered with its command and the honest default"

                Expect.isFalse
                    ((GateManifest.renderGateReads ()).Contains "NewCiCheck")
                    "the manifest's own render does not carry the fabricated row"
            }

            test "a ciOnlyReads key that is no CI-only leg is a finding (go-red: DocSnippets moves to the release)" {
                let moved =
                    rows
                    |> List.map (fun r ->
                        if r.Name = "DocSnippets" then
                            { r with Where = set [ Site.Release ] }
                        else
                            r)

                Expect.exists
                    (GateManifest.gateReadsFindings moved None)
                    (fun f -> f.Contains "ciOnlyReads names `DocSnippets`")
                    "the declaration outlived its leg"
            }
        ]

        testList "the held-list records" [
            test "both records stand, and the manifest's held lists are their sections" {
                Expect.isEmpty GateManifest.recordFindings "the records stand"

                match GateExceptions.load root with
                | Ok record ->
                    let pairs name =
                        GateExceptions.section name record |> List.map (fun r -> r.Path, r.Reason)

                    Expect.equal
                        (GateManifest.exclusions |> List.map (fun e -> e.Project, e.Reason))
                        (pairs GateExceptions.TestProjectsSection)
                        "exclusions"

                    Expect.equal GateManifest.notRead (pairs GateExceptions.NotReadSection) "notRead"

                    Expect.equal
                        (GateManifest.notBuilt |> List.map fst)
                        (pairs GateExceptions.NotBuiltSection |> List.map fst)
                        "notBuilt"

                    Expect.all GateManifest.notBuilt (fun (_, why) -> why <> "") "every notBuilt row has its reason"
                | Error e -> failtest e
            }

            test "each record names the legs that read it, and the rendered record says so" {
                let legs = GateManifest.recordLegs () |> Map.ofList

                Expect.equal
                    legs.[GateExceptions.FileName]
                    [ "GateReconcile"; "Platform.Build"; "ScopeLiterals" ]
                    "gate-exceptions.json"

                Expect.equal
                    legs.[GateExceptions.SampleExclusionsFile]
                    [ "Platform.Build"; "Samples" ]
                    "sample-exclusions.json"

                let record = GateManifest.renderGateReads ()

                for path, names in GateManifest.recordLegs () do
                    Expect.stringContains
                        record
                        (sprintf
                            "{ \"path\": \"%s\", \"legs\": [ %s ] }"
                            path
                            (names |> List.map (sprintf "\"%s\"") |> String.concat ", "))
                        path

                    Expect.contains (GateManifest.gateReads ()) path (sprintf "%s is a gate read" path)
            }

            test "a record no row reads is a finding (go-red: the Samples leg stops declaring its record)" {
                let rowReadsWithout =
                    GateManifest.rowReads
                    |> List.map (fun (row, reads) ->
                        row, reads |> List.filter ((<>) GateExceptions.SampleExclusionsFile))

                let orphaned =
                    GateManifest.recordLegsOf rowReadsWithout
                    |> List.filter (snd >> List.isEmpty)
                    |> List.map fst

                Expect.equal orphaned [ GateExceptions.SampleExclusionsFile ] "the record would name no leg"
            }
        ]
    ]

[<Tests>]
let proseSelectionTests =
    let packProjects =
        rows
        |> List.choose (fun r ->
            match r.Kind with
            | LegKind.ExpectoPack project -> Some(r.Name, project)
            | LegKind.Body _
            | LegKind.Script _ -> None)

    let packNames = packProjects |> List.map fst
    let packSet = set packNames
    let family = Selection.familyOf packProjects

    let tryRead (relative: string) =
        let full = Path.Combine(root, relative)

        if File.Exists full then
            Some(File.ReadAllText full)
        else
            None

    let sampleCoveredPath (spec: string) =
        if spec.EndsWith("/**", StringComparison.Ordinal) then
            spec.Substring(0, spec.Length - 3) + "/probe.md"
        else
            spec

    let expectedUnit (packs: Set<string>) (unitName: string) =
        if unitName.Contains "/" then unitName
        elif packs.Contains unitName then unitName + "/*"
        else "leg/" + unitName

    let expectedListEntry (unitName: string) =
        let i = unitName.IndexOf '/'
        let row = unitName.Substring(0, i)
        let binding = unitName.Substring(i + 1)

        if row = Selection.PlatformPack then binding else unitName

    let expectedSkippedEntry (unitName: string) =
        let i = unitName.IndexOf '/'
        let row = unitName.Substring(0, i)
        let binding = unitName.Substring(i + 1)

        let shortName =
            match binding.LastIndexOf '.' with
            | dot when dot > 0 ->
                match binding.LastIndexOf('.', dot - 1) with
                | prev when prev >= 0 -> binding.Substring(prev + 1)
                | _ -> binding
            | _ -> binding

        if row = Selection.PlatformPack then
            shortName
        else
            row + "/" + shortName

    let selectOver (reader: string -> string option) (packs: string list) (paths: string list) =
        Selection.select {
            Base = None
            Head = None
            Paths = paths
            Declared = []
            Packs = packs
            Family = family
            Graph = None
            Map = None
            Read = reader
            Files = Selection.filesUnder GateReconcileTests.repoRoot
            ListsFile = "selection.lists"
            Command = "Select --paths prose-test"
        }

    testList "prose selection from the rendered gate-reads manifest" [
        test "a diff touching only a path proseCovers covers selects every unit of the prose lane" {
            let proseUnits = GateManifest.proseUnits rows
            let expectedUnits = proseUnits |> List.map (expectedUnit packSet)

            for cover in GateManifest.proseCovers do
                let path = sampleCoveredPath cover
                let manifest = selectOver tryRead packNames [ path ]

                let laneUnits =
                    manifest.Units
                    |> List.filter (fun u -> u.Source = Selection.Source.Lane)
                    |> List.map _.Unit

                Expect.isFalse manifest.Forced (sprintf "%s should not force the full lane" path)

                for unitName in expectedUnits do
                    Expect.contains
                        laneUnits
                        unitName
                        (sprintf
                            "diff touching %s (from cover %s) must select prose unit %s with source lane"
                            path
                            cover
                            unitName)

                for rawUnit in proseUnits do
                    if rawUnit.Contains "/" then
                        let listEntry = expectedListEntry rawUnit

                        Expect.contains
                            manifest.Lists
                            listEntry
                            (sprintf "diff touching %s must include %s in the lists file" path listEntry)

                        let skippedEntry = expectedSkippedEntry rawUnit

                        Expect.isFalse
                            (List.contains skippedEntry manifest.Skipped)
                            (sprintf
                                "diff touching %s must not mark selected prose list %s as skipped"
                                path
                                skippedEntry)
        }

        test "drift: a list or row added to the prose lane is selected without editing the selector" {
            let syntheticList =
                "Platform/ToolUp.Platform.Tests.InProcess.SyntheticProseDriftTests.tests"

            let addedPack: GateLeg<Lane> = {
                Name = "SyntheticProsePack"
                Kind = LegKind.ExpectoPack "src/SyntheticProse/ToolUp.SyntheticProse.Tests.fsproj"
                Lanes = set [ Lane.Affected; Lane.Full; Lane.Prose ]
                Where = set [ Site.Local ]
                Reads = [ Input.Tree ]
                Budget = None
                Floor = None
            }

            let addedLeg: GateLeg<Lane> = {
                Name = "SyntheticProseLeg"
                Kind = LegKind.Body(fun () -> Verdict.Pass None)
                Lanes = set [ Lane.Affected; Lane.Full; Lane.Prose ]
                Where = set [ Site.Local ]
                Reads = [ Input.Tree ]
                Budget = None
                Floor = None
            }

            let rendered = GateManifest.renderGateReadsOf (rows @ [ addedPack; addedLeg ])

            let withAddedList =
                rendered.Replace("\"Platform.Build\"", sprintf "\"%s\",\n        \"Platform.Build\"" syntheticList)

            Expect.isTrue
                (withAddedList.Contains syntheticList)
                "fixture gate-reads record carries the added prose list"

            let reader (relative: string) =
                if relative = Selection.GateReadsFile then
                    Some withAddedList
                else
                    tryRead relative

            let extendedPacks = packNames @ [ addedPack.Name ]

            for cover in GateManifest.proseCovers do
                let path = sampleCoveredPath cover
                let manifest = selectOver reader extendedPacks [ path ]

                let laneUnits =
                    manifest.Units
                    |> List.filter (fun u -> u.Source = Selection.Source.Lane)
                    |> List.map _.Unit

                Expect.contains
                    laneUnits
                    syntheticList
                    (sprintf "added prose list must be selected for %s without editing the selector" path)

                Expect.contains
                    manifest.Lists
                    "ToolUp.Platform.Tests.InProcess.SyntheticProseDriftTests.tests"
                    (sprintf "added prose list must be written to Lists for %s" path)

                Expect.contains
                    laneUnits
                    (addedPack.Name + "/*")
                    (sprintf "added prose pack row must be selected for %s without editing the selector" path)

                Expect.contains
                    laneUnits
                    ("leg/" + addedLeg.Name)
                    (sprintf "added prose leg row must be selected for %s without editing the selector" path)
        }

        test "a diff touching both a document and a source file keeps every source unit and adds the prose lane" {
            let sourcePaths = [
                "src/ToolUp.KnowledgeBase.Server/Server/IngestionStatusStream.fs"
                "src/ToolUp.Platform.Tests/AI/IngestionStatusStreamTests.fs"
            ]

            let codeOnly = selectOver tryRead packNames sourcePaths

            let mixed =
                selectOver tryRead packNames (sourcePaths @ [ "docs/migrations/probe.md" ])

            let mixedUnits = mixed.Units |> List.map _.Unit |> set

            for u in codeOnly.Units do
                Expect.isTrue (mixedUnits.Contains u.Unit) (sprintf "mixed diff lost code-only unit %s" u.Unit)

            for listEntry in codeOnly.Lists do
                Expect.contains mixed.Lists listEntry (sprintf "mixed diff lost code-only list %s" listEntry)

            for rawUnit in GateManifest.proseUnits rows do
                let unitName = expectedUnit packSet rawUnit

                Expect.isTrue
                    (mixedUnits.Contains unitName)
                    (sprintf "mixed diff must also select prose unit %s" unitName)
        }

        test "a diff touching no document selects zero lane units and matches selection without gate-reads" {
            let sourcePaths = [
                "src/ToolUp.KnowledgeBase.Server/Server/IngestionStatusStream.fs"
                "src/ToolUp.Platform.Tests/AI/IngestionStatusStreamTests.fs"
            ]

            let withoutGateReads (relative: string) =
                if relative = Selection.GateReadsFile then
                    None
                else
                    tryRead relative

            let actual = selectOver tryRead packNames sourcePaths
            let baseline = selectOver withoutGateReads packNames sourcePaths

            Expect.isEmpty
                (actual.Units |> List.filter (fun u -> u.Source = Selection.Source.Lane))
                "non-document diff must not admit any lane-sourced unit"

            Expect.equal actual.Units baseline.Units "non-document diff units must be unchanged"
            Expect.equal actual.Lists baseline.Lists "non-document diff lists must be unchanged"
            Expect.equal actual.Skipped baseline.Skipped "non-document diff skipped lists must be unchanged"
        }

        test "a manifest with lane-sourced units round-trips through JSON" {
            let manifest =
                selectOver tryRead packNames [ "docs/platform/testing-conventions.md" ]

            let json = Selection.toJson manifest
            Expect.stringContains json "\"source\": \"lane\"" "manifest JSON records the lane source"
            Expect.equal (Selection.ofJson json) (Ok manifest) "manifest with lane units must round-trip"
        }
    ]