// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.GateReadsCensusTests

open System
open System.IO
open System.Text.RegularExpressions
open Expecto
open ToolUp.Forge

// ─── The census of what the gate reads ────────────────────────────────
//
// `gate-reads.json` names the non-code files the gate reads beyond the
// .NET default; everything outside the union is gate-inert, so a commit
// touching only such files lands without a re-gate. A file wrongly left
// out is a file a reuse stands across unmeasured, so the record is checked
// here rather than trusted.
//
// .NET has no hook on `File.ReadAllText` short of instrumenting every call
// site, so the census is STATIC, and it is sound in the direction that
// matters by over-reporting. A file is NAMED, and must be in `reads` or
// `notRead`, when:
//
//   * a source that reaches the real repository (it mentions a root
//     locator: `repoRoot`, `ToolUp.Forge.sln`, `__SOURCE_DIRECTORY__`,
//     `CorpusAnchor`), or a driver file at the repository root, or a
//     source of `ToolUp.Platform.Build` (the Build pack links them, and
//     they name their files by constant), carries a string literal equal
//     to the file's NAME or its repo-relative PATH, or a
//     `Path.Combine(<locator>, "a", "b", ...)` whose literal parts are a
//     prefix of the path (which covers a directory walk);
//   * a project, props or targets file outside `templates/` carries an
//     `Include` / `Update` item that resolves to the file (the build copies
//     or embeds it: this is how the Build pack reaches `perf-budgets.json`).
//
// Every over-report — a fixture that writes a `README.md` into a temp
// directory shares the literal — is settled by a reviewed `notRead` entry
// with its reason. What it cannot see, stated rather than discovered: a
// path assembled with no literal naming it and no locator in its file, and
// a read made by product code that follows a reference held in DATA. The
// falsifier is a test that opens a repository file named by no literal of
// any source above. The `reads` declarations in `GateManifest.fs` were
// written from this census and from the sources it points at; the census
// was shown red by hiding the `perf-budgets.json` entry (the failure named
// the file and the Build pack project that copies it).

let repoRoot =
    let rec walkUp (dir: DirectoryInfo) =
        if isNull (box dir) then
            None
        elif File.Exists(Path.Combine(dir.FullName, "ToolUp.Forge.sln")) then
            Some dir.FullName
        else
            walkUp dir.Parent

    match walkUp (DirectoryInfo AppContext.BaseDirectory) with
    | Some root -> root
    | None -> failwith "could not locate the repo root (ToolUp.Forge.sln) — the census would be vacuously green"

/// This file's own name: its go-red fixtures quote paths on purpose.
let private selfName = "GateReadsCensusTests.fs"

/// Every project directory the solution names, as `<dir>/**`: the
/// landing tooling counts each as a gate input too.
let solutionProjectDirs (slnText: string) : string list =
    [
        for m in Regex.Matches(slnText, "\"([^\"]+\\.(?:fs|cs)proj)\"") do
            let p = m.Groups[1].Value.Replace('\\', '/')
            let i = p.LastIndexOf '/'

            if i > 0 then
                yield p.Substring(0, i) + "/**"
    ]
    |> List.distinct

// ─── The census (PURE: the go-red cases run THIS) ─────────────────────

let private locator =
    Regex(@"repoRoot|RepoRoot|ToolUp\.Forge\.sln|__SOURCE_DIRECTORY__|CorpusAnchor", RegexOptions.Compiled)

let private literal = Regex("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled)

let private combine =
    Regex(@"Path\.Combine\(([^()]*(?:\([^()]*\)[^()]*)*)\)", RegexOptions.Compiled)

let private item = Regex("(?:Include|Update)=\"([^\"]+)\"", RegexOptions.Compiled)

let private norm (s: string) =
    s.Replace(@"\\", "/").Replace('\\', '/').Trim('/')

/// Is `rel` (a source's repo-relative path) one the census reads whatever
/// it mentions: a root driver file or a `ToolUp.Platform.Build` source?
let private alwaysRead (rel: string) =
    not (rel.Contains "/")
    || rel.StartsWith("src/ToolUp.Platform.Build/", StringComparison.Ordinal)

/// The names a source gives the census: its literals and its locator
/// `Path.Combine` prefixes. `None` when the source does not reach the
/// repository.
let private sourceNames (rel: string, text: string) =
    if not (alwaysRead rel || locator.IsMatch text) then
        None
    else
        let lits =
            [ for m in literal.Matches text -> norm m.Groups[1].Value ]
            |> List.filter (fun s -> s <> "")
            |> Set.ofList

        let prefixes = [
            for m in combine.Matches text do
                let args = m.Groups[1].Value

                if locator.IsMatch(args.Split(',')[0]) then
                    match
                        [ for p in literal.Matches args -> norm p.Groups[1].Value ]
                        |> List.filter ((<>) "")
                    with
                    | [] -> ()
                    | parts -> yield String.Join("/", parts)
        ]

        Some(rel, lits, prefixes)

/// `reference`, as the file at the repo-relative `holder` writes it,
/// resolved to a repo-relative path: `None` when it names an MSBuild
/// property this cannot resolve or climbs out of the repository.
let private resolveFrom (holder: string) (reference: string) : string option =
    let v =
        reference.Trim().Replace("$(MSBuildThisFileDirectory)", "").Replace('\\', '/')

    if v = "" || v.Contains "$(" then
        None
    else
        let dir =
            match holder.LastIndexOf '/' with
            | -1 -> ""
            | i -> holder.Substring(0, i)

        let full = Path.GetFullPath(Path.Combine("/r", dir, v)).Replace('\\', '/')
        let anchor = Path.GetFullPath("/r").Replace('\\', '/').TrimEnd('/') + "/"

        if full.StartsWith(anchor, StringComparison.Ordinal) then
            Some(full.Substring anchor.Length)
        else
            None

/// The repo-relative paths a project file's items resolve to.
let private projectItems (rel: string, text: string) : string list = [
    for m in item.Matches text do
        for part in m.Groups[1].Value.Split(';') do
            if not (part.Contains "*") then
                yield! Option.toList (resolveFrom rel part)
]

/// Which of `candidates` the `sources` (F# text) and `projects` (MSBuild
/// text) name, each with the files that name it. Both inputs are
/// `(repo-relative path, text)`.
let census
    (sources: (string * string) list)
    (projects: (string * string) list)
    (candidates: string list)
    : (string * string list) list =
    let perSource = sources |> List.choose sourceNames

    let perProject =
        projects
        |> List.map (fun (rel, text) -> rel, Set.ofList (projectItems (rel, text)))

    candidates
    |> List.choose (fun c ->
        let name = c.Substring(c.LastIndexOf('/') + 1)

        let bySource =
            perSource
            |> List.filter (fun (_, lits, prefixes) ->
                Set.contains name lits
                || Set.contains c lits
                || prefixes
                   |> List.exists (fun p -> c = p || c.StartsWith(p + "/", StringComparison.Ordinal)))
            |> List.map (fun (rel, _, _) -> rel)

        let byProject =
            perProject
            |> List.filter (fun (_, items) -> Set.contains c items)
            |> List.map fst

        match bySource @ byProject with
        | [] -> None
        | by -> Some(c, by))

/// The named files no spec in `covered` covers, each with who named it.
let uncovered (named: (string * string list) list) (covered: string list) =
    named
    |> List.filter (fun (path, _) -> not (covered |> List.exists (fun s -> GateManifest.specCovers s path)))

// ─── What the gate builds (PURE) ──────────────────────────────────────
//
// The record's `builds` and `notBuilt` are read by the landing tooling's
// coverage check: it takes the closure of `builds` over solution
// membership and `ProjectReference`, and refuses a landing while a tracked
// project is outside it and named by no `notBuilt` entry, or while a
// `notBuilt` entry names no tracked project. The same reading is mirrored
// here so the gate is red before a landing is refused.

let private isSolution (p: string) =
    p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
    || p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)

let private isProject (p: string) =
    [ ".fsproj"; ".csproj"; ".vbproj" ]
    |> List.exists (fun e -> p.EndsWith(e, StringComparison.OrdinalIgnoreCase))

/// MSBuild resolves paths case-insensitively on the machines that gate
/// here, so membership is compared on this key.
let private key (p: string) = p.ToLowerInvariant()

/// The projects (by `key`) the closure of `roots` reaches: a solution root
/// its projects, a project root itself, and every reached project the
/// projects it references, transitively. `read` gives a repo-relative
/// file's text, `None` when it is absent.
let buildClosure (read: string -> string option) (roots: string list) : Set<string> =
    let start =
        roots
        |> List.collect (fun r ->
            if isSolution r then
                read r
                |> Option.map (ToolUp.Platform.Build.Gate.solutionProjects >> List.choose (resolveFrom r))
                |> Option.defaultValue []
            else
                Option.toList (resolveFrom "" r))

    let rec walk (seen: Set<string>) (frontier: string list) =
        match frontier with
        | [] -> seen
        | p :: rest when seen.Contains(key p) -> walk seen rest
        | p :: rest ->
            let refs =
                read p
                |> Option.map (ToolUp.Platform.Build.Census.references >> List.choose (resolveFrom p))
                |> Option.defaultValue []

            walk (seen.Add(key p)) (refs @ rest)

    walk Set.empty start

/// The `projects` the closure of `builds` does not reach and no `notBuilt`
/// spec names, and the `notBuilt` specs that name no project in `projects`.
let buildCoverage
    (read: string -> string option)
    (projects: string list)
    (builds: string list)
    (notBuilt: (string * string) list)
    : string list * string list =
    let reached = buildClosure read builds

    let waived p =
        notBuilt |> List.exists (fun (spec, _) -> GateManifest.specCovers spec p)

    let unreached =
        projects |> List.filter (fun p -> not (reached.Contains(key p) || waived p))

    let stale =
        notBuilt
        |> List.filter (fun (spec, _) -> not (projects |> List.exists (GateManifest.specCovers spec)))
        |> List.map fst

    unreached, stale

// ─── The real repository ──────────────────────────────────────────────

let private tracked =
    lazy
        (let psi =
            Diagnostics.ProcessStartInfo("git", "ls-files -z", WorkingDirectory = repoRoot)

         psi.RedirectStandardOutput <- true
         psi.UseShellExecute <- false
         use p = Diagnostics.Process.Start psi
         let out = p.StandardOutput.ReadToEnd()
         p.WaitForExit()

         if p.ExitCode <> 0 then
             failwithf "git ls-files exited %d in %s" p.ExitCode repoRoot

         out.Split('\000', StringSplitOptions.RemoveEmptyEntries)
         |> Array.map (fun s -> s.Trim().Replace('\\', '/'))
         |> Array.filter (fun s -> s <> "")
         |> Array.toList)

let private read (rel: string) =
    File.ReadAllText(Path.Combine(repoRoot, rel))

/// Tracked files the census asks about: outside the .NET default and the
/// solution's project directories.
let candidates () =
    let defaults =
        GateManifest.dotnetDefault @ solutionProjectDirs (read "ToolUp.Forge.sln")

    tracked.Value
    |> List.filter (fun f -> not (defaults |> List.exists (fun s -> GateManifest.specCovers s f)))

/// The F# sources the census reads: tracked, and outside the trees whose
/// sources are content rather than the gate's own code.
let sources () =
    let content = [ "templates/"; "samples/"; "docs-snippets/"; "docs/"; "proofs/" ]

    tracked.Value
    |> List.filter (fun f -> f.EndsWith ".fs" || f.EndsWith ".fsx")
    |> List.filter (fun f -> not (content |> List.exists (fun c -> f.StartsWith(c, StringComparison.Ordinal))))
    |> List.filter (fun f -> Path.GetFileName f <> selfName)
    |> List.filter (fun f -> File.Exists(Path.Combine(repoRoot, f)))
    |> List.map (fun f -> f, read f)

/// The MSBuild files the census reads: every tracked project, props and
/// targets file outside `templates/`, whose projects the gate never builds.
let projects () =
    tracked.Value
    |> List.filter (fun f -> f.EndsWith "proj" || f.EndsWith ".props" || f.EndsWith ".targets")
    |> List.filter (fun f -> not (f.StartsWith("templates/", StringComparison.Ordinal)))
    |> List.filter (fun f -> File.Exists(Path.Combine(repoRoot, f)))
    |> List.map (fun f -> f, read f)

let private named = lazy (census (sources ()) (projects ()) (candidates ()))

let private tryRead (rel: string) =
    let path = Path.Combine(repoRoot, rel)

    if File.Exists path then
        Some(File.ReadAllText path)
    else
        None

/// Every tracked project file, the set the coverage check classifies.
let private trackedProjects () = tracked.Value |> List.filter isProject

/// Platform-family sources the census finds naming covered prose that open
/// none of it, each with why: reviewed, like `notRead`. A source here that
/// later opens a document turns the `prose` lane unsound silently, so each
/// reason says what the literal is.
let private proseNonReaders: Map<string, string> =
    Map.ofList [
        "src/ToolUp.Platform.Tests/InProcess/CompositionUpgradePlanTests.fs",
        "migration-doc pointers compared as strings in fixture plans; no document is opened"
        "src/ToolUp.Platform.Tests/InProcess/NeutralityTokens.fs",
        "names the boundary policy in a failure message; opens no document"
        "src/ToolUp.Platform.Tests/InProcess/PublicApiApprovalTests.fs",
        "names the deprecation policy in a failure message; opens no document"
        "src/ToolUp.Platform.Tests/Conformance/ModelExecutionSpecConformance.fs",
        "writes a README.md into a scratch corpus; opens no repository document"
        "src/ToolUp.Platform.Tests/InProcess/CrossRuntimeConformanceHarness.fs",
        "a helper: the cross-runtime driver directory it opens is run by CrossRuntimeFederationConformanceTests, a list the lane keeps"
    ]

// ─── The CI-only legs, as the landing tooling reads them ──────────────
//
// The record's `ciOnly` is read from the COMMITTED file, as a reader of the
// record reads it: a list of `{ leg, command, reads }`, the leg one word and
// unique, the command non-blank, the reads a non-empty list of non-blank
// paths (anything else makes the whole record unreadable). And a `notRead`
// entry whose reason says a CI job reads the path (`\bCI\b`, case-sensitive)
// must be covered by some leg's reads, or a landing cannot say which check
// it did not run.

/// The committed record's `notRead` (path, reason) and `ciOnly`
/// (leg, command, reads); `ciOnly` is `[]` when the record has none.
let recordCiOnly (text: string) =
    use doc = Text.Json.JsonDocument.Parse text
    let root = doc.RootElement

    let str (e: Text.Json.JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString()
        | _ -> ""

    let notRead = [
        for e in root.GetProperty("notRead").EnumerateArray() -> str e "path", str e "reason"
    ]

    let legs = [
        match root.TryGetProperty "ciOnly" with
        | true, a ->
            for e in a.EnumerateArray() do
                let reads =
                    match e.TryGetProperty "reads" with
                    | true, r when r.ValueKind = Text.Json.JsonValueKind.Array -> [
                        for x in r.EnumerateArray() ->
                            if x.ValueKind = Text.Json.JsonValueKind.String then
                                x.GetString()
                            else
                                ""
                      ]
                    | _ -> []

                yield str e "leg", str e "command", reads
        | false, _ -> ()
    ]

    notRead, legs

/// The `notRead` entries whose reason says a CI job reads the path and that
/// no leg's reads cover.
let ciReadsUndeclared (notRead: (string * string) list) (legs: (string * string * string list) list) =
    notRead
    |> List.filter (fun (p, why) ->
        Regex.IsMatch(why, @"\bCI\b")
        && not (
            legs
            |> List.exists (fun (_, _, reads) -> reads |> List.exists (fun s -> GateManifest.specCovers s p))
        ))
    |> List.map fst

/// The non-reference items a project file includes (its `Compile`, `None`,
/// `Content` …), resolved to repo-relative paths: what the pack compiles
/// beyond its own directory.
let private projectInputs (rel: string, text: string) : string list = [
    for m in Regex.Matches(text, "<(\\w+)\\s+(?:Include|Update)=\"([^\"]+)\"") do
        if
            m.Groups[1].Value <> "ProjectReference"
            && m.Groups[1].Value <> "PackageReference"
        then
            for part in m.Groups[2].Value.Split(';') do
                if not (part.Contains "*") then
                    yield! Option.toList (resolveFrom rel part)
]

/// What the census can see of a leg: its project file and every file that
/// project includes, or its script. `None` for a `Body` leg, whose code sits
/// in the driver among every other target's.
let ciLegFootprint (read: string -> string option) (row: ToolUp.Platform.GateLeg<TestLane.Lane>) =
    match row.Kind with
    | ToolUp.Platform.LegKind.ExpectoPack project ->
        Some(
            project
            :: (read project
                |> Option.map (fun text -> projectInputs (project, text))
                |> Option.defaultValue [])
        )
    | ToolUp.Platform.LegKind.Script path -> Some [ path ]
    | ToolUp.Platform.LegKind.Body _ -> None

let private render (rows: (string * string list) list) =
    rows
    |> List.map (fun (p, by) -> sprintf "  %s  (named by %s)" p (String.concat ", " (List.truncate 4 by)))
    |> String.concat "\n"

let tests =
    testList "gate-reads.json census" [
        test "the census sees the repository (a census that read nothing would make the next case vacuous)" {
            Expect.isGreaterThan (candidates ()).Length 100 "the census asks about at least a hundred tracked files"

            Expect.exists
                named.Value
                (fun (p, _) -> p = "perf-budgets.json")
                "the census names perf-budgets.json, which the Build pack copies into its output"
        }

        test "every file the suite or the build names is in reads or notRead" {
            let covered = GateManifest.gateReads () @ (GateManifest.notRead |> List.map fst)

            match uncovered named.Value covered with
            | [] -> ()
            | missing ->
                failtestf
                    "%d file(s) the gate may read are in neither `reads` nor `notRead` of %s. Declare each on the row that reads it (`rowReads` in GateManifest.fs), or as `notRead` with its reason, then run `dotnet run --project Build.fsproj -- Gate --render`:\n%s"
                    missing.Length
                    GateManifest.GateReadsFile
                    (render missing)
        }

        test "every notRead entry settles a file the census names (a stale waiver is a finding)" {
            let stale =
                GateManifest.notRead
                |> List.filter (fun (spec, _) ->
                    not (named.Value |> List.exists (fun (p, _) -> GateManifest.specCovers spec p)))

            Expect.isEmpty stale (sprintf "notRead entries that settle nothing: %A" (List.map fst stale))
        }

        test "every reads entry names a tracked file" {
            let dead =
                GateManifest.gateReads ()
                |> List.filter (fun spec -> not (tracked.Value |> List.exists (GateManifest.specCovers spec)))

            Expect.isEmpty dead (sprintf "reads entries that cover no tracked file: %A" dead)
        }

        testList "the prose lane" [
            let rows = GateManifest.rows GateManifest.unbound

            test "every cover is read only by rows and lists the lane runs" {
                Expect.isEmpty
                    (GateManifest.proseFindings rows)
                    "the prose lane's verdict over a covered path is the full lane's"
            }

            test "a cover a row outside the lane reads is a finding (go-red: the Platform.Build pack leaves the lane)" {
                let without =
                    rows
                    |> List.map (fun r ->
                        if r.Name = "Platform.Build" then
                            {
                                r with
                                    Lanes = Set.remove TestLane.Lane.Prose r.Lanes
                            }
                        else
                            r)

                let findings = GateManifest.proseFindings without

                Expect.exists
                    findings
                    (fun f -> f.Contains "`CLAUDE.md`" && f.Contains "`Platform.Build`")
                    "CLAUDE.md is read by the Platform.Build pack alone, so the lane no longer covers it"
            }

            test "a change to prose is the lane's, and a gate-inert path does not refuse it" {
                Expect.isEmpty
                    (GateManifest.proseRefusals [
                        "docs/platform/testing-conventions.md"
                        "README.md"
                        "CLAUDE.md"
                        "DRAFT-NOTES.md"
                        "release-notes/1234.md"
                        "LICENSE"
                    ])
                    "documents and an inert file"
            }

            test "a change to code is never the lane's: each path the lane cannot stand for is named" {
                let refused =
                    GateManifest.proseRefusals [
                        "Build.fs"
                        "src/ToolUp.Platform.Core/Shared/AuditTypes.fs"
                        "docs/platform/message-catalog-skeleton.fs"
                        "samples/HelloWorld/README.md"
                        "docs/a/.gitignore"
                        "perf-budgets.json"
                        "docs/platform/events.md"
                    ]

                Expect.equal refused.Length 6 "every path but the document is refused"

                for p in
                    [
                        "Build.fs"
                        "AuditTypes.fs"
                        "message-catalog-skeleton.fs"
                        "samples/HelloWorld/README.md"
                        "docs/a/.gitignore"
                        "perf-budgets.json"
                    ] do
                    Expect.exists refused (fun r -> r.Contains p) (sprintf "%s is refused by name" p)
            }

            test "the record names the lane, its covers and its units" {
                let record = File.ReadAllText(Path.Combine(repoRoot, GateManifest.GateReadsFile))

                for u in GateManifest.proseUnits rows do
                    Expect.stringContains record (sprintf "\"%s\"" u) (sprintf "the record names unit %s" u)

                Expect.stringContains record "\"lane\": \"prose\"" "the record names the lane"
            }

            // The census at LIST granularity: a source of the Platform family that
            // names a file the lane covers must be a source of a list the lane keeps
            // (the affected lane's diffed source maps it), or a reviewed non-reader.
            test "every Platform-family source naming covered prose belongs to a list the lane keeps" {
                let covered =
                    candidates ()
                    |> List.filter (fun p ->
                        GateManifest.proseCovers |> List.exists (fun s -> GateManifest.specCovers s p)
                        && List.isEmpty (GateManifest.proseRefusals [ p ]))

                let familySources =
                    census (sources ()) (projects ()) covered
                    |> List.collect snd
                    |> List.distinct
                    |> List.filter (fun s ->
                        s.StartsWith(TestLane.Selection.PlatformTestRoot, StringComparison.Ordinal))

                let stale =
                    proseNonReaders
                    |> Map.toList
                    |> List.map fst
                    |> List.filter (fun s -> not (List.contains s familySources))

                Expect.isEmpty
                    stale
                    (sprintf
                        "proseNonReaders entries the census no longer finds naming prose (a stale waiver): %A"
                        stale)

                let naming =
                    familySources |> List.filter (fun s -> not (Map.containsKey s proseNonReaders))

                Expect.isNonEmpty naming "the census finds the family's prose readers"

                let packs =
                    rows
                    |> List.choose (fun r ->
                        match r.Kind with
                        | ToolUp.Platform.LegKind.ExpectoPack project -> Some(r.Name, project)
                        | _ -> None)

                let manifest =
                    TestLane.Selection.select {
                        Base = None
                        Head = None
                        Paths = naming
                        Declared = []
                        Packs = packs |> List.map fst
                        Family = TestLane.Selection.familyOf packs
                        Graph = None
                        Map = None
                        Read = fun p -> tryRead p
                        Files = TestLane.Selection.filesUnder repoRoot
                        ListsFile = ""
                        Command = "census"
                    }

                let unpinned =
                    manifest.Fired
                    |> List.filter (fun f -> f.Rule = TestLane.Selection.UnpinnedRule)
                    |> List.map _.Path

                Expect.isEmpty
                    unpinned
                    (sprintf
                        "a source naming prose that registers no list is a helper: declare it in proseNonReaders with whose list it serves: %A"
                        unpinned)

                let outside =
                    manifest.Units
                    |> List.filter (fun u -> u.Source = TestLane.Selection.Source.Diffed)
                    |> List.map _.Unit
                    |> List.filter (fun u -> not (List.contains u TestLane.Lists.proseNames))
                    |> List.distinct

                Expect.isEmpty
                    outside
                    (sprintf
                        "lists that may open prose the lane does not keep: add each to TestLane.Lists.proseNames and proseListReads, or settle its source in proseNonReaders: %A"
                        outside)
            }
        ]

        testList "the CI-only legs" [
            let rows = GateManifest.rows GateManifest.unbound

            let committed () =
                recordCiOnly (File.ReadAllText(Path.Combine(repoRoot, GateManifest.GateReadsFile)))

            test "the committed record's ciOnly is well formed: one-word unique legs, a command, non-blank reads" {
                let _, legs = committed ()
                Expect.isNonEmpty legs "the record declares the checks only CI runs"

                for leg, command, reads in legs do
                    Expect.isTrue (Regex.IsMatch(leg, @"^[A-Za-z0-9._-]+$")) (sprintf "leg `%s` is one word" leg)
                    Expect.isFalse (String.IsNullOrWhiteSpace command) (sprintf "leg `%s` has a command" leg)
                    Expect.isNonEmpty reads (sprintf "leg `%s` has reads" leg)

                    Expect.isFalse
                        (reads |> List.exists String.IsNullOrWhiteSpace)
                        (sprintf "leg `%s` has no blank read" leg)

                let names = legs |> List.map (fun (l, _, _) -> l)
                Expect.equal (List.distinct names) names "no leg is declared twice"
            }

            test "every notRead entry whose reason says a CI job reads it is covered by a leg's reads" {
                let notRead, legs = committed ()

                Expect.isNonEmpty
                    (notRead |> List.filter (fun (_, why) -> Regex.IsMatch(why, @"\bCI\b")))
                    "the record has CI-read entries, so this case is not vacuous"

                let undeclared = ciReadsUndeclared notRead legs

                Expect.isEmpty
                    undeclared
                    (sprintf
                        "paths a CI job reads that no leg declares, so a landing could not say which check it did not run: %A"
                        undeclared)
            }

            test "the rule goes red: a CI-read path no leg covers is named" {
                let notRead = [
                    "a/x.txt", "read by the X row, which a CI job runs"
                    "b/y.txt", "read by nothing"
                ]

                Expect.equal (ciReadsUndeclared notRead []) [ "a/x.txt" ] "uncovered, and the non-CI entry is ignored"
                Expect.isEmpty (ciReadsUndeclared notRead [ "X", "run X", [ "a/**" ] ]) "covered by a leg's glob"

                Expect.equal
                    (ciReadsUndeclared [ "c/z.txt", "the ci job reads it" ] [])
                    []
                    "the rule is case-sensitive, as the reader's is"
            }

            test "every declared read covers a tracked file" {
                let dead = [
                    for name, reads in GateManifest.ciOnlyReads do
                        for spec in reads do
                            if not (tracked.Value |> List.exists (GateManifest.specCovers spec)) then
                                yield sprintf "%s: %s" name spec
                ]

                Expect.isEmpty dead (sprintf "ciOnlyReads entries that cover no tracked file: %A" dead)
            }

            test "each pack and script leg's reads cover its project, what the project includes, or its script" {
                let seen =
                    GateManifest.ciOnlyLegs rows
                    |> List.choose (fun r ->
                        ciLegFootprint tryRead r
                        |> Option.map (fun footprint ->
                            let reads =
                                GateManifest.ciOnly rows
                                |> List.pick (fun (leg, _, reads) -> if leg = r.Name then Some reads else None)

                            r.Name,
                            footprint
                            |> List.filter (fun p ->
                                not (reads |> List.exists (fun s -> GateManifest.specCovers s p)))))

                Expect.isGreaterThanOrEqual seen.Length 3 "the census sees the pack and script legs"

                Expect.isEmpty
                    (seen |> List.filter (snd >> List.isEmpty >> not))
                    "files a leg opens that its reads omit"
            }

            test "the footprint goes red: a project including a file outside the declared reads names it" {
                let files =
                    Map.ofList [
                        "src/W/W.fsproj",
                        "<Project><ItemGroup><Compile Include=\"..\\P\\X.Wire.fs\" /><Compile Include=\"A.fs\" /><ProjectReference Include=\"..\\Q\\Q.fsproj\" /><PackageReference Include=\"Expecto\" /></ItemGroup></Project>"
                    ]

                let row: ToolUp.Platform.GateLeg<TestLane.Lane> = {
                    Name = "W"
                    Kind = ToolUp.Platform.LegKind.ExpectoPack "src/W/W.fsproj"
                    Lanes = set [ TestLane.Lane.Full ]
                    Where = set [ ToolUp.Platform.Site.Ci "w" ]
                    Reads = []
                    Budget = None
                    Floor = None
                }

                Expect.equal
                    (ciLegFootprint (fun p -> Map.tryFind p files) row)
                    (Some [ "src/W/W.fsproj"; "src/P/X.Wire.fs"; "src/W/A.fs" ])
                    "the project and its compiled files; references are not inputs"
            }
        ]

        testList "what the gate builds" [
            test "every tracked project is built by the gate or in notBuilt" {
                let projects = trackedProjects ()
                Expect.isGreaterThan projects.Length 100 "the coverage check sees at least a hundred tracked projects"

                match buildCoverage tryRead projects GateManifest.builds GateManifest.notBuilt with
                | [], _ -> ()
                | unreached, _ ->
                    failtestf
                        "%d tracked project(s) the gate does not build are not in `notBuilt` of %s, so a landing into this repository is refused. Add each to what the gate builds (`builds` in GateManifest.fs) or to `notBuilt` with its reason, then run `dotnet run --project Build.fsproj -- Gate --render`:\n%s"
                        unreached.Length
                        GateManifest.GateReadsFile
                        (unreached |> List.map (sprintf "  %s") |> String.concat "\n")
            }

            test "every notBuilt entry names a tracked project (a stale exclusion is a finding)" {
                let _, stale =
                    buildCoverage tryRead (trackedProjects ()) GateManifest.builds GateManifest.notBuilt

                Expect.isEmpty stale (sprintf "notBuilt entries that name no tracked project: %A" stale)
            }

            test "no notBuilt entry names a project the gate builds" {
                let reached = buildClosure tryRead GateManifest.builds

                let built =
                    trackedProjects ()
                    |> List.filter (fun p -> reached.Contains(key p))
                    |> List.filter (fun p ->
                        GateManifest.notBuilt
                        |> List.exists (fun (spec, _) -> GateManifest.specCovers spec p))

                Expect.isEmpty built (sprintf "built projects a notBuilt entry says the gate does not build: %A" built)
            }

            test "every builds entry is a tracked solution or project, and every notBuilt entry gives a reason" {
                let known = trackedProjects () @ (tracked.Value |> List.filter isSolution)

                let bad =
                    GateManifest.builds
                    |> List.filter (fun b -> not (known |> List.exists (fun t -> key t = key b)))

                Expect.isEmpty bad (sprintf "builds entries that are not a tracked solution or project: %A" bad)

                Expect.isEmpty
                    (GateManifest.notBuilt
                     |> List.filter (fun (_, why) -> String.IsNullOrWhiteSpace why))
                    "a notBuilt entry without a reason makes the whole record unreadable"
            }

            test "the samples in builds are exactly the samples the Samples leg builds" {
                let leg =
                    (SampleGate.plan
                        (SampleGate.discover repoRoot (Path.Combine(repoRoot, "samples")))
                        SampleGate.excluded)
                        .ToBuild

                let declared =
                    GateManifest.builds
                    |> List.filter (fun b -> b.StartsWith("samples/", StringComparison.Ordinal))

                Expect.isNonEmpty leg "the Samples leg finds samples to build"
                Expect.equal (List.sort declared) (List.sort leg) "builds names the samples the Samples leg builds"
            }

            testList "the coverage check goes red (fabricated trees)" [
                let files =
                    Map.ofList [
                        "A.sln", "Project(\"{F2A71F9B}\") = \"A\", \"src\\A\\A.fsproj\", \"{1}\""
                        "src/A/A.fsproj",
                        "<Project><ItemGroup><ProjectReference Include=\"..\\B\\B.fsproj\" /></ItemGroup></Project>"
                        "src/B/B.fsproj", "<Project />"
                        "tools/C/C.fsproj", "<Project />"
                    ]

                let read p = Map.tryFind p files
                let projects = [ "src/A/A.fsproj"; "src/B/B.fsproj"; "tools/C/C.fsproj" ]

                test "a project in neither set is reported" {
                    Expect.equal
                        (buildCoverage read projects [ "A.sln" ] [] |> fst)
                        [ "tools/C/C.fsproj" ]
                        "C is neither built nor excluded"
                }

                test "a project reached through a ProjectReference is built, and a notBuilt entry settles the rest" {
                    Expect.equal
                        (buildCoverage read projects [ "A.sln" ] [ "tools/**", "a tool" ])
                        ([], [])
                        "B is reached from A; C is excluded"
                }

                test "a notBuilt entry naming no project is stale" {
                    Expect.equal
                        (buildCoverage read projects [ "A.sln" ] [ "tools/**", "a tool"; "probes/**", "gone" ]
                         |> snd)
                        [ "probes/**" ]
                        "the probes entry excludes nothing"
                }
            ]
        ]

        testList "the census goes red (fabricated sources)" [
            let cands = [ "perf-budgets.json"; "docs/a/b.md"; "LICENSE"; "spec/x.json" ]

            test "a literal naming the file, in a source that reaches the repository" {
                let found =
                    census [ "src/T/A.fs", "let p = Path.Combine(repoRoot, \"perf-budgets.json\")" ] [] cands

                Expect.equal (List.map fst found) [ "perf-budgets.json" ] "named by its literal"
            }

            test "a directory walk from the locator names everything under it" {
                let found =
                    census [ "src/T/A.fs", "let d = Path.Combine(repoRoot, \"docs\", \"a\")" ] [] cands

                Expect.equal (List.map fst found) [ "docs/a/b.md" ] "named by the Path.Combine prefix"
            }

            test "a source that does not reach the repository names nothing" {
                let found = census [ "src/T/A.fs", "let p = \"perf-budgets.json\"" ] [] cands
                Expect.isEmpty found "no locator, no read"
            }

            test "a project item names the file it copies" {
                let found =
                    census
                        []
                        [
                            "src/T/T.fsproj", "<None Include=\"..\\..\\spec\\x.json\" Link=\"x.json\" />"
                        ]
                        cands

                Expect.equal (List.map fst found) [ "spec/x.json" ] "named by the project's item"
            }

            test "a named file covered by no spec is reported, and a covering glob settles it" {
                let found = census [ "src/T/A.fs", "repoRoot, \"LICENSE\"" ] [] cands
                Expect.equal (uncovered found [ "docs/**" ] |> List.map fst) [ "LICENSE" ] "uncovered"
                Expect.isEmpty (uncovered found [ "LICEN*" ]) "settled by a glob"
            }
        ]
    ]