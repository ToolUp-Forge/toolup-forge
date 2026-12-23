module ToolUp.Platform.Tests.InProcess.OpenCoreVocabularyNeutralityTests

// ─── Phase 477 — tree-wide open-core vocabulary neutrality ────────────
//
// OSS-BOUNDARY-EXEMPT-FILE: this pack IS the boundary guard; the
// vocabulary it names is assertion data, not a leak.
//
// Before this pack the only neutrality guards scanned the Phase 202
// `samples/ToyTreeBinding/` toy, so a private-vocabulary reference
// anywhere ELSE in shipped source or docs was invisible until someone
// grepped for it. The 2026-07-06 sweep found exactly that: internal
// command names and private product names sitting in shipped
// `ToolUp.*.Server` comments, cleaned by hand in `9433dd8`. A hand
// sweep does not recur; a test does.
//
// What this pack adds is the SURFACE, not a second denylist: the
// vocabulary, the matching rule and the exemption markers all live in
// `NeutralityTokens`, which the Phase 202 toy guard reads too. There is
// one token source in the repo and it is not in the repo — see that
// module's header for why, and for the matching rule a failure cites.
//
// ─── The surface, derived rather than listed ──────────────────────────
//
// A hardcoded path list goes stale the first time someone adds a
// project, and goes stale silently. The surface is therefore computed
// from the same metadata the pack and publish paths already key on
// (`Directory.Build.props` conditions every packed item on
// `IsPackable != false`, and `publish-nuget.yml` packs every such
// project without naming any of them):
//
//   * every `.fs` whose NEAREST enclosing `.fsproj` under `src/` does
//     not opt out with `<IsPackable>false</IsPackable>` — this is both
//     the server-compiled sources and the `fable/`-delivered client
//     sources, because a Fable-delivered project is packable by the
//     same test;
//   * each such project's own `README.md`, which `Directory.Build.props`
//     packs into its nupkg (this is what covers the companion READMEs);
//   * `docs/**/*.md`;
//   * `README.md`, `CONTRIBUTING.md`, `SECURITY.md` at the repo root;
//   * `samples/**` — `.fs` and `.md` alike;
//   * `dev-scripts/**` — every file, since each is tracked and public.
//
// A new packable project is therefore covered on the commit that adds
// it, with no edit here — the same property the publish workflow has.
//
// Each class is read through git's view of the checkout: a file an ignore
// rule covers (a Fable `output` folder, a local probe) is never published
// and is not surface, while an untracked file no rule covers still is.

open System
open System.IO
open Expecto

// ─── Surface enumeration ──────────────────────────────────────────────

let private repoRoot = NeutralityTokens.repoRootPath

let private isBuildOutput (path: string) =
    let n = path.Replace('\\', '/')

    n.Contains "/obj/"
    || n.Contains "/bin/"
    || n.Contains "/node_modules/"
    || n.Contains "/.git/"

/// Repo-relative, forward-slashed — the shape a contributor pastes back
/// into an editor.
let private label (path: string) =
    let full = Path.GetFullPath path

    if full.StartsWith(repoRoot, StringComparison.OrdinalIgnoreCase) then
        full.Substring(repoRoot.Length).TrimStart([| '\\'; '/' |]).Replace('\\', '/')
    else
        full.Replace('\\', '/')

/// The files git counts as the checkout at `root`: tracked, plus untracked
/// files no ignore rule covers, as lower-cased absolute paths. An ignored
/// file (a Fable `output` folder, a local probe) is never published, so it
/// is not surface. Untracked-but-not-ignored files stay in, so a leak in a
/// file not yet committed is still caught. `None` when git cannot answer
/// (no CLI, not a work tree); the walk then keeps only its prune list.
let checkoutFiles (root: string) : Set<string> option =
    try
        let r =
            ToolUp.Platform.Build.Git.run root [
                "-c"
                "core.quotepath=off"
                "--no-optional-locks"
                "ls-files"
                "--cached"
                "--others"
                "--exclude-standard"
            ]

        if r.ExitCode = 0 then
            ToolUp.Platform.Build.Lines.ofOutput r.StdOut
            |> List.map (fun rel -> Path.GetFullPath(Path.Combine(root, rel)).ToLowerInvariant())
            |> Set.ofList
            |> Some
        else
            None
    with _ ->
        None

let private enumerateIn (checkout: Set<string> option) (dir: string) (pattern: string) =
    if Directory.Exists dir then
        Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)
        |> Seq.filter (isBuildOutput >> not)
        |> Seq.filter (fun f ->
            match checkout with
            | Some files -> files.Contains(Path.GetFullPath(f).ToLowerInvariant())
            | None -> true)
        |> List.ofSeq
    else
        []

/// Every `.fsproj` under `src/`, paired with whether it packs.
let private projects enumerate (root: string) =
    enumerate (Path.Combine(root, "src")) "*.fsproj"
    |> List.map (fun proj ->
        let packable =
            not ((File.ReadAllText proj).Replace(" ", "").Contains "<IsPackable>false</IsPackable>")

        Path.GetDirectoryName proj |> Path.GetFullPath, packable)

/// The nearest enclosing project decides a file's fate — a project
/// directory that contains another project's directory must not drag
/// that project's opt-out (or opt-in) along with it.
let private nearestProject (projects: (string * bool) list) (file: string) =
    let full = Path.GetFullPath file

    projects
    |> List.filter (fun (dir, _) ->
        full.StartsWith(dir + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    |> function
        | [] -> None
        | candidates -> candidates |> List.maxBy (fst >> String.length) |> Some

/// The publishable surface of the checkout at `root`: absolute paths,
/// deduplicated, ordered.
let publishableFilesUnder (root: string) : string list =
    let enumerate = enumerateIn (checkoutFiles root)
    let projs = projects enumerate root
    let srcDir = Path.Combine(root, "src")

    let packableSource =
        enumerate srcDir "*.fs"
        |> List.filter (fun f ->
            match nearestProject projs f with
            | Some(_, packable) -> packable
            | None -> false)

    let packableReadmes =
        projs
        |> List.filter snd
        |> List.map (fun (dir, _) -> Path.Combine(dir, "README.md"))
        |> List.filter File.Exists

    let docs = enumerate (Path.Combine(root, "docs")) "*.md"

    let rootDocs =
        [ "README.md"; "CONTRIBUTING.md"; "SECURITY.md" ]
        |> List.map (fun n -> Path.Combine(root, n))
        |> List.filter File.Exists

    let samplesDir = Path.Combine(root, "samples")
    let samples = enumerate samplesDir "*.fs" @ enumerate samplesDir "*.md"

    // Tracked and public like everything above, whatever the file type.
    let devScripts = enumerate (Path.Combine(root, "dev-scripts")) "*"

    packableSource @ packableReadmes @ docs @ rootDocs @ samples @ devScripts
    |> List.map Path.GetFullPath
    |> List.distinctBy _.ToLowerInvariant()
    |> List.sort

/// The publishable surface of this checkout.
let publishableFiles () : string list = publishableFilesUnder repoRoot

// ─── The guard ────────────────────────────────────────────────────────

let private surfaceTests =
    testList "the publishable surface is neutral" [

        testCase "the derived surface is non-empty and covers each declared class"
        <| fun _ ->
            let files = publishableFiles () |> List.map label
            Expect.isNonEmpty files "the publishable surface must be locatable from the test assembly"

            let has (predicate: string -> bool) (what: string) =
                Expect.isTrue (files |> List.exists predicate) $"the surface must include {what}"

            has (fun f -> f.StartsWith "src/" && f.EndsWith ".fs") "packable src sources"
            has (fun f -> f.StartsWith "docs/") "docs/**"
            has (fun f -> f = "README.md") "the root README"
            has (fun f -> f.StartsWith "samples/") "samples/**"
            has (fun f -> f.StartsWith "dev-scripts/") "dev-scripts/**"
            has (fun f -> f.StartsWith "src/" && f.EndsWith "/README.md") "packable-project READMEs"

            // The guard's own pack opts out of packing, so it is out of
            // scope by construction as well as by marker.
            Expect.isFalse
                (files |> List.exists (fun f -> f.StartsWith "src/ToolUp.Platform.Tests/"))
                "an IsPackable=false project contributes nothing to the surface"

        testCase "no publicly-shipped file references private vocabulary"
        <| fun _ ->
            let hits =
                publishableFiles ()
                |> List.collect (fun path -> NeutralityTokens.scanFile (label path) path)

            match hits with
            | [] -> ()
            | _ -> failtest (NeutralityTokens.renderHits hits)

            NeutralityTokens.skipUnlessExternalSource ()
    ]

// ─── Go-red proofs: the mechanism, not just its verdict ───────────────
//
// A scan that reports clean is worth nothing until it has been shown to
// report a leak. These cases run the real matcher over synthetic
// content, so they prove the guard on every machine — including public
// CI, where only the canary token is active.

/// The token these proofs inject: a real private one where the external
/// source supplies it, the public-safe canary otherwise.
let private probeToken =
    NeutralityTokens.activeTokens
    |> List.tryFind (fun t -> t <> NeutralityTokens.Canary)
    |> Option.defaultValue NeutralityTokens.Canary

let private goRedTests =
    testList "the guard catches what it claims to catch" [

        testCase "an injected reference in a shipped source file is reported with file, line and token"
        <| fun _ ->
            let injected = [|
                "module Sample.Shipped"
                ""
                "/// A perfectly ordinary doc comment."
                $"// see the {probeToken} note for background"
                "let value = 1"
            |]

            let hits = NeutralityTokens.scanLines "src/Sample/Shipped.fs" injected
            Expect.isNonEmpty hits "the injected reference must be reported"
            Expect.all hits (fun h -> h.Line = 4) "every hit is on the injected line"
            Expect.all hits (fun h -> h.File = "src/Sample/Shipped.fs") "every hit names the scanned file"

            Expect.isTrue
                (hits |> List.exists (fun h -> h.Token = probeToken))
                "the offending token is named in the report"

            let rendered = NeutralityTokens.renderHits hits
            Expect.stringContains rendered "src/Sample/Shipped.fs:4" "the message carries file:line"
            Expect.stringContains rendered NeutralityTokens.PolicyDoc "the message points at the policy"

        testCase "a block-level exemption marker covers its block and stops at the blank line"
        <| fun _ ->
            // A table is the shape the block rule exists for: the marker
            // goes on a row that can hold it, and covers the rows that
            // cannot.
            let content = [|
                $"| {probeToken} | a contract id |"
                $"| {probeToken} | another, covered by the same marker |"
                $"| a third row | {NeutralityTokens.ExemptLineMarker}: sanctioned public-spec citation |"
                ""
                $"// {probeToken} past the blank line is NOT exempt"
            |]

            let hits = NeutralityTokens.scanLines "docs/probe.md" content
            Expect.isNonEmpty hits "the line past the block boundary must still be reported"
            Expect.all hits (fun h -> h.Line = 5) "the marker covers its own block and no more"

        testCase "a file-level exemption marker takes the whole file out of scope"
        <| fun _ ->
            let content = [|
                $"// {NeutralityTokens.ExemptFileMarker}: this file is the guard's own data"
                $"// {probeToken}"
                $"// {probeToken}"
            |]

            Expect.isEmpty
                (NeutralityTokens.scanLines "docs/probe.md" content)
                "a file marker suppresses every line in the file"

        testCase "the word-boundary rule keeps a common English substring from firing"
        <| fun _ ->
            // `Concord` is representative of the class: the boundary
            // rule is what stops `concordance` making the gate noisy
            // enough to ignore. Proven on the compiled rule itself, so
            // the assertion holds whatever the private list contains.
            let rx = NeutralityTokens.toRegex "Concord"
            Expect.isFalse (rx.IsMatch "a concordance of terms") "a longer word must not fire"
            Expect.isFalse (rx.IsMatch "unconcord") "a prefixed word must not fire"
            Expect.isTrue (rx.IsMatch "the CONCORD product") "the word itself fires, case-insensitively"

        testCase "a boundary that is not a word character still fires"
        <| fun _ ->
            let rx = NeutralityTokens.toRegex "Widget"
            Expect.isTrue (rx.IsMatch "vnd.widget.model-spec") "dots are not word characters"
            Expect.isTrue (rx.IsMatch "widget-federation-spec") "hyphens are not word characters"

        testCase "a multi-word token matches across a wrapped comment line"
        <| fun _ ->
            let rx = NeutralityTokens.toRegex "Some Command"

            Expect.isTrue
                (rx.IsMatch "// ... invoked by Some    Command at the end")
                "internal whitespace matches any whitespace run"

            Expect.isFalse (rx.IsMatch "// SomeCommand") "the words must still be separate"

        testCase "the re: escape hatch compiles as a raw regex"
        <| fun _ ->
            let rx = NeutralityTokens.toRegex @"re:proj-\d{3}"
            Expect.isTrue (rx.IsMatch "see PROJ-402") "raw patterns stay case-insensitive"
            Expect.isFalse (rx.IsMatch "see proj-4") "raw patterns are honoured verbatim"

        testCase "the canary is always active, with or without a private source"
        <| fun _ ->
            Expect.contains
                NeutralityTokens.activeTokens
                NeutralityTokens.Canary
                "the public-safe canary must be enforced even when no external source exists"
    ]

// ─── Where the list is found, and what its absence does ───────────────
//
// A worktree checkout holds no copy of the untracked list, so the guard
// also looks at the primary checkout's root; and under the gate an absent
// list is red, not a skip. Both are proved here on a scratch repository
// and a made-up token, never the private list.

/// A variable no machine sets, so the environment leg stays out of the
/// resolution under test.
let private unsetVariable = "TOOLUP_NEUTRALITY_TOKENS_UNSET_PROBE"

let private gitIn (cwd: string) (args: string list) =
    let r = ToolUp.Platform.Build.Git.run cwd args
    Expect.equal r.ExitCode 0 (sprintf "git %s failed: %s%s" (String.concat " " args) r.StdOut r.StdErr)

let private walkTests =
    testList "the surface walk" [

        testCase "an ignored file is not surface; a tracked or untracked-unignored one is, and is reported"
        <| fun _ ->
            use scratch = ToolUp.Platform.Testing.TempDir.create "neutrality-walk"
            let root = scratch.Path
            gitIn root [ "init"; "-b"; "main" ]
            gitIn root [ "config"; "user.email"; "neutrality@example.invalid" ]
            gitIn root [ "config"; "user.name"; "Neutrality probe" ]

            let write (rel: string) (text: string) =
                let path = Path.Combine(root, rel)
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllText(path, text)

            let leak = $"# probe\n\nsee {NeutralityTokens.Canary} here\n"
            write ".gitignore" "output/\n"
            write "samples/App/tracked.md" leak
            write "samples/App/output/ignored.md" leak
            gitIn root [ "add"; ".gitignore"; "samples/App/tracked.md" ]
            gitIn root [ "commit"; "-m"; "base" ]
            write "samples/App/pending.md" leak

            let surface =
                publishableFilesUnder root
                |> List.map (fun f -> Path.GetRelativePath(root, f).Replace('\\', '/'))

            Expect.equal
                surface
                [ "samples/App/pending.md"; "samples/App/tracked.md" ]
                "the ignored file is out; the tracked and the untracked-unignored files are in"

            let hits =
                publishableFilesUnder root
                |> List.collect (fun path -> NeutralityTokens.scanFile (Path.GetFileName path) path)

            Expect.equal
                (hits |> List.map _.File |> List.distinct)
                [ "pending.md"; "tracked.md" ]
                "a refused token in a tracked file is still reported"

        testCase "outside a work tree the walk keeps every file it finds"
        <| fun _ ->
            use scratch = ToolUp.Platform.Testing.TempDir.create "neutrality-nogit"
            let path = Path.Combine(scratch.Path, "samples", "output", "probe.md")
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            File.WriteAllText(path, "probe\n")

            Expect.isNone (checkoutFiles scratch.Path) "git cannot answer outside a work tree"
            Expect.equal (publishableFilesUnder scratch.Path) [ path ] "the walk falls back to the prune list"
    ]

let private sourceTests =
    testList "the token source" [

        testCase "a linked worktree finds the list at the primary checkout's root"
        <| fun _ ->
            use scratch = ToolUp.Platform.Testing.TempDir.create "neutrality-wt"
            let primary = Path.Combine(scratch.Path, "primary")
            let worktree = Path.Combine(scratch.Path, "linked")
            Directory.CreateDirectory primary |> ignore
            gitIn primary [ "init"; "-b"; "main" ]
            gitIn primary [ "config"; "user.email"; "neutrality@example.invalid" ]
            gitIn primary [ "config"; "user.name"; "Neutrality probe" ]
            File.WriteAllText(Path.Combine(primary, "README.md"), "probe\n")
            gitIn primary [ "add"; "README.md" ]
            gitIn primary [ "commit"; "-m"; "base" ]
            gitIn primary [ "worktree"; "add"; worktree; "-b"; "linked" ]

            Expect.isNone
                (ToolUp.Platform.Build.Neutrality.externalTokens worktree unsetVariable)
                "falsifier: with no file anywhere the worktree resolves no list"

            File.WriteAllLines(
                Path.Combine(primary, ToolUp.Platform.Build.Neutrality.tokenFileName),
                [| "# a made-up list"; "Imaginary Vendor" |]
            )

            Expect.isFalse
                (File.Exists(Path.Combine(worktree, ToolUp.Platform.Build.Neutrality.tokenFileName)))
                "the worktree itself holds no copy"

            Expect.equal
                (ToolUp.Platform.Build.Neutrality.externalTokens worktree unsetVariable)
                (Some [ "Imaginary Vendor" ])
                "the worktree reads the primary checkout's list"

            Expect.equal
                (ToolUp.Platform.Build.Neutrality.tokenFiles primary |> List.length)
                1
                "the primary checkout looks at its own root once"

            let message = NeutralityTokens.absentSourceMessageFor worktree

            for place in ToolUp.Platform.Build.Neutrality.searched worktree NeutralityTokens.TokensVariable do
                Expect.stringContains message place "the absent-source message names each place"

            Expect.equal
                (ToolUp.Platform.Build.Neutrality.searched worktree unsetVariable |> List.length)
                3
                "a worktree is searched in three places: its root, the primary root, the variable"

        testCase "outside the gate an absent list is a loud skip"
        <| fun _ ->
            Expect.throwsT<IgnoreException>
                (fun () -> NeutralityTokens.onAbsentSource false NeutralityTokens.absentSourceMessage)
                "unrequired, the absent source skips"

        testCase "under the required flag an absent list fails with the same message"
        <| fun _ ->
            let failure =
                try
                    NeutralityTokens.onAbsentSource true NeutralityTokens.absentSourceMessage
                    None
                with :? AssertException as e ->
                    Some e.Message

            Expect.equal failure (Some NeutralityTokens.absentSourceMessage) "required, the absent source fails"

        testCase "the required flag reads 1 or true and nothing else, from the variable the caller names"
        <| fun _ ->
            let probe = "TOOLUP_NEUTRALITY_REQUIRED_PROBE"

            let requiredWith (value: string) =
                Environment.SetEnvironmentVariable(probe, value)

                try
                    ToolUp.Platform.Build.Neutrality.isRequired probe
                finally
                    Environment.SetEnvironmentVariable(probe, null)

            for value in [ "1"; "true"; "TRUE"; " 1 " ] do
                Expect.isTrue (requiredWith value) $"'{value}' requires the list"

            for value in [ null; ""; "0"; "false"; "yes" ] do
                Expect.isFalse (requiredWith value) $"'{value}' does not"
    ]

let tests =
    testList "OpenCoreVocabularyNeutrality (Phase 477)" [ surfaceTests; goRedTests; walkTests; sourceTests ]