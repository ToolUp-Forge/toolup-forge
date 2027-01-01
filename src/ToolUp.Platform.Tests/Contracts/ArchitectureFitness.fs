module ToolUp.Platform.Tests.Contracts.ArchitectureFitness

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.RegularExpressions

// ─── Phase 174 — architecture-fitness helpers ────────────────────────
//
// Pure(ish) helpers that codify the layer boundaries the Phase 15d
// structural reorg established, so a future `ProjectReference` or `open`
// that re-introduces a forbidden edge fails the build instead of going
// unnoticed until a downstream Fable consumer breaks.
//
// Two detection surfaces:
//
//   1. **Reflection over the compiled assembly graph** — the tri-tier
//      direction rule (`Core` references neither `Server` nor `Client`;
//      `Server` does not reference `Client`; `Client` does not reference
//      `Server`) and the AG Grid Enterprise split (`Client` carries no
//      reference to the opt-in `Feliz.AgGrid.Enterprise` companion).
//      `Assembly.GetReferencedAssemblies()` reflects the real IL
//      reference set, so a `ProjectReference` that compiles a forbidden
//      edge shows up here even if no `open` does.
//
//   2. **Source-tree string scans** for the rules reflection can't see —
//      infra/framework `open`s under a cross-tier `Shared/` folder
//      (`Microsoft.AspNetCore` / `Giraffe` / `Saturn`), module-to-module
//      `open`s across the `samples/` module set (GP 9), and the AG Grid
//      Enterprise shim leaking into the default-composed `Client` tree.
//
// Every detector is pure over its inputs (assembly-name lists / file
// text), so the companion test file can feed it synthetic "planted
// violation" fixtures and prove the gate fails closed rather than going
// vacuously green. Same text-scan philosophy as the
// `DomAttrCustomAuditTests` / `SubjectWildcardAnalyzer` packs — no
// Roslyn / FCS hook, just `System.Reflection` + `System.IO` + `Regex`.

// ─── Shared shapes ────────────────────────────────────────────────────

/// A forbidden reference edge in the compiled assembly graph.
type ReferenceEdge = {
    /// The tier whose IL carried the forbidden reference.
    From: string
    /// The forbidden referenced assembly (simple name).
    To: string
}

/// A forbidden source-tree construct (an `open` that crosses a boundary).
type SourceFinding = {
    /// Repo-relative path of the offending file.
    File: string
    /// 1-indexed line of the offending `open`.
    Line: int
    /// Human-readable explanation of why it's forbidden.
    Detail: string
}

// ─── Reflection: assembly-graph direction ─────────────────────────────

/// Simple (comma-stripped) name of a fully-qualified assembly name.
let simpleName (fullName: string) : string =
    match fullName.IndexOf(',') with
    | -1 -> fullName
    | i -> fullName.Substring(0, i)

/// Load a tier assembly by simple name. Prefers an already-loaded
/// instance (the test project references Core/Server/Client directly and
/// exercises all three, so they're in the default load context), falling
/// back to `Assembly.Load` resolving from the test bin directory.
let loadAssembly (asmSimpleName: string) : Assembly =
    AppDomain.CurrentDomain.GetAssemblies()
    |> Array.tryFind (fun a -> a.GetName().Name = asmSimpleName)
    |> Option.defaultWith (fun () -> Assembly.Load asmSimpleName)

/// Simple names of every assembly the given assembly directly references.
let referencedSimpleNames (asm: Assembly) : string list =
    asm.GetReferencedAssemblies()
    |> Array.choose (fun an -> Option.ofObj an.Name)
    |> List.ofArray

/// Pure direction check: given a tier's name + the simple names it
/// references, surface an edge for every reference in `forbidden`.
let forbiddenEdges (tier: string) (referenced: string seq) (forbidden: Set<string>) : ReferenceEdge list =
    referenced
    |> Seq.filter forbidden.Contains
    |> Seq.distinct
    |> Seq.map (fun target -> { From = tier; To = target })
    |> List.ofSeq

// ─── Source-tree scan primitives ──────────────────────────────────────

/// Repo root (`toolup-forge`) resolved from the executing test assembly:
/// `bin/Debug/net10.0` → `ToolUp.Platform.Tests` → `src` → `toolup-forge`.
let repoRoot () =
    let asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)

    Path.GetFullPath(Path.Combine(asmDir, "..", "..", "..", "..", ".."))

/// 1-indexed line number of a character offset within source text.
let lineOf (source: string) (offset: int) : int =
    let mutable line = 1

    for i in 0 .. min (offset - 1) (source.Length - 1) do
        if source[i] = '\n' then
            line <- line + 1

    line

/// Matches a top-level `open <DottedNamespace>` capturing the opened
/// path. Multiline so it scans the whole file text in one pass.
let openPattern =
    Regex(@"^[ \t]*open[ \t]+([A-Za-z0-9_.]+)", RegexOptions.Multiline ||| RegexOptions.Compiled)

/// `path` expressed relative to `root`, forward-slashed and framed with a
/// leading slash, so a `"/segment/"` test matches a real path segment and
/// nothing above the checkout.
///
/// Every path test below goes through this. Testing the ABSOLUTE path
/// instead reads the machine's directory layout rather than the repo's,
/// and that is not hypothetical: this file's own sweeps run inside
/// `.claude/worktrees/<name>/` whenever a session verifies in an isolated
/// worktree, where every absolute path contains `/.claude/` — so an
/// absolute prune classifies the entire checkout under test as foreign,
/// empties the sweep, and trips the source-count floor. That is the
/// second of the two failures this gate has actually produced.
let pathUnder (root: string) (path: string) : string =
    let r = root.Replace('\\', '/').TrimEnd('/')
    let p = path.Replace('\\', '/')

    let rel =
        if p.StartsWith(r, StringComparison.OrdinalIgnoreCase) then
            p.Substring r.Length
        else
            p

    "/" + rel.TrimStart('/')

/// True for build-output / Fable-output paths under `root` that must
/// never be scanned (they hold generated copies of source that would
/// double-count or, in the Fable test `output/` case, mirror cross-tier
/// files legitimately).
let isGeneratedPathUnder (root: string) (path: string) : bool =
    let n = pathUnder root path
    n.Contains "/bin/" || n.Contains "/obj/" || n.Contains "/output/"

/// `isGeneratedPathUnder` anchored at the live repo root.
let isGeneratedPath (path: string) : bool = isGeneratedPathUnder (repoRoot ()) path

/// Path segments that are not this repo's source. Used only by the
/// fallback walk in `enumerateCheckoutFiles` — the primary enumeration
/// asks git, which needs no such list (see the Phase 635 block below).
///
/// `.claude/` is the load-bearing one. It holds `worktrees/<name>/` — a
/// concurrent agent session's isolated git worktree, i.e. a COMPLETE
/// second checkout of this tree sitting inside it. A sweep that walks it
/// does not merely double-count: the repo-relative exemption prefixes
/// (`fs0025ExemptPrefixes`) are anchored at the root, and a worktree copy
/// is not, so `.claude/worktrees/x/docs-snippets/…` fails to match the
/// `docs-snippets/` exemption and an out-of-scope subtree re-enters the
/// gate under a different name. The gate then fails on files that are
/// neither ours nor in scope, and only while some other session happens
/// to have a worktree open — a false red that appears and disappears
/// with no change to this repo at all.
///
/// `node_modules/` is vendored npm packages (they do ship MSBuild
/// `.props` files, and a vendored one is not ours to gate); `artifacts/`
/// is `Publish` output; `.git/` is repository metadata.
let prunedPathSegments = [ "/.claude/"; "/.git/"; "/node_modules/"; "/artifacts/" ]

/// True for a path under any pruned segment, measured relative to `root`.
/// Complements `isGeneratedPathUnder` — that one covers build output *of*
/// our source, this one covers trees that are not our source at all.
///
/// Relative, not absolute, and that distinction is load-bearing: see
/// `pathUnder`. A checkout that itself lives under `.claude/worktrees/`
/// must be measured as the checkout it is, not pruned out of existence.
let isPrunedPathUnder (root: string) (path: string) : bool =
    let n = pathUnder root path

    prunedPathSegments |> List.exists n.Contains

/// `isPrunedPathUnder` anchored at the live repo root.
let isPrunedPath (path: string) : bool = isPrunedPathUnder (repoRoot ()) path

// ─── Checkout scope — what the sweeps may look at (Phase 635) ─────────
//
// Every source-tree sweep below is rooted at the repo root, so it is only
// as correct as its notion of "this checkout". A directory walk gets that
// wrong in a way that stays invisible until it isn't: `.claude/worktrees/
// <name>/` is a COMPLETE second checkout of this tree, created and
// destroyed by concurrent agent sessions, and a walk that descends into
// one measures the machine rather than the repo. Both observed failures
// were that shape and both were spurious — a stale worktree's
// `docs-snippets/ToolUp.DocSnippets.fsproj` (which legitimately carries
// `NoWarn FS0025`, and is exempt at `docs-snippets/` but NOT at
// `.claude/worktrees/x/docs-snippets/`) failed the no-self-exemption gate
// for every session on the machine, and a verification worktree tripped
// the source-count floor.
//
// The fix is not a longer prune list. A prune list is a second copy of
// `.gitignore` that drifts the moment anyone adds an ignore rule, and it
// only ever excludes the paths someone already got burned by. Ask git
// instead: `ls-files --cached --others --exclude-standard` is precisely
// "the files belonging to THIS checkout" — gitignore-aware by
// construction, and git refuses to descend into a nested checkout at all,
// so a worktree parked anywhere, not only under `.claude/`, is excluded
// for free.
//
// `--others` (untracked but not ignored) is deliberate rather than
// tracked-only: a violation introduced in a file that is not committed
// yet must still fail locally, otherwise the gate only ever speaks after
// the fact.
//
// The prune-list walk survives as the fallback for a checkout with no git
// CLI (a source tarball). It is strictly weaker — it cannot see
// `.gitignore` — and it is not the path this repo takes; the Phase 635
// tests hold the git path to the stronger bar and pin the fallback to the
// `.claude/` case it was written for.

/// Run `git` in `workingDir`, returning stdout on a zero exit. `None`
/// whenever git cannot answer — no CLI on PATH, not a work tree, non-zero
/// exit, timeout — so every caller must carry a fallback.
let private runGit (workingDir: string) (args: string list) : string option =
    try
        let psi = ProcessStartInfo("git")
        psi.WorkingDirectory <- workingDir
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true

        for a in args do
            psi.ArgumentList.Add a

        use proc = Process.Start psi

        // Drain stderr concurrently — a full stderr pipe deadlocks a
        // process whose stdout we are reading to the end.
        let stderr = proc.StandardError.ReadToEndAsync()
        let stdout = proc.StandardOutput.ReadToEnd()

        if proc.WaitForExit 60_000 then
            stderr.Wait 5_000 |> ignore
            if proc.ExitCode = 0 then Some stdout else None
        else
            None
    with _ ->
        None

/// Absolute paths of every file git considers part of the checkout at
/// `root` — tracked, plus untracked-but-not-ignored. `None` when git
/// cannot answer (see `runGit`); callers fall back to the prune walk.
let gitCheckoutFiles (root: string) : string list option =
    runGit root [
        "--no-optional-locks"
        "ls-files"
        "-z"
        "--cached"
        "--others"
        "--exclude-standard"
    ]
    |> Option.map (fun stdout ->
        stdout.Split('\000')
        |> Array.filter (fun rel -> rel <> "")
        |> Array.map (fun rel -> Path.GetFullPath(Path.Combine(root, rel)))
        |> Array.distinct // an unmerged path is listed once per stage
        |> Array.filter File.Exists // index entries deleted from the tree
        |> List.ofArray)

/// Every file of the checkout at `root` the fitness sweeps may look at.
/// Git-derived where git can answer; the prune-list walk otherwise.
/// Un-memoised — the tests call it against synthetic trees.
let enumerateCheckoutFiles (root: string) : string list =
    match gitCheckoutFiles root with
    | Some files -> files |> List.filter (isGeneratedPathUnder root >> not)
    | None ->
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        |> Seq.filter (isGeneratedPathUnder root >> not)
        |> Seq.filter (isPrunedPathUnder root >> not)
        |> List.ofSeq

/// The live checkout's file set, resolved once per test run — the sweeps
/// below share it rather than each paying for its own walk.
let private repoFilesCache = lazy (enumerateCheckoutFiles (repoRoot ()))

/// Memoised `enumerateCheckoutFiles` over the live repo root.
let repoFiles () : string list = repoFilesCache.Value

/// Every `.fs` file of this checkout under `root` (recursive). Scoped by
/// `repoFiles`, so build output, vendored packages, and a concurrent
/// session's worktree are already gone. Missing root yields an empty list.
let fsFilesUnder (root: string) : string list =
    if not (Directory.Exists root) then
        []
    else
        let prefix =
            Path.GetFullPath(root).TrimEnd([| '/'; '\\' |])
            + string Path.DirectorySeparatorChar

        repoFiles ()
        |> List.filter (fun p ->
            p.EndsWith(".fs", StringComparison.OrdinalIgnoreCase)
            && p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

/// Repo-relative, forward-slashed rendering of an absolute path.
let relative (absolute: string) : string =
    let root = repoRoot ()

    let trimmed =
        if absolute.StartsWith root then
            absolute.Substring(root.Length)
        else
            absolute

    trimmed.TrimStart([| '/'; '\\' |]).Replace('\\', '/')

/// Pure open-scan: for every `open` in `source`, consult `classify`; a
/// `Some detail` result becomes a finding. `filename` is echoed verbatim
/// into the finding so callers control the displayed path.
let scanOpens (classify: string -> string option) (filename: string) (source: string) : SourceFinding list = [
    for m in openPattern.Matches source do
        let opened = m.Groups[1].Value

        match classify opened with
        | Some detail ->
            yield {
                File = filename
                Line = lineOf source m.Index
                Detail = detail
            }
        | None -> ()
]

// ─── Rule: no infra/framework opens under a Shared/ folder (GP 10) ────

/// Namespace prefixes that are server/framework infrastructure and must
/// never be `open`ed from a cross-tier `Shared/` file — a `Shared` file
/// compiles on the Fable client too, so an ASP.NET Core / Giraffe open
/// breaks the client build (or worse, leaks an infra type into a
/// cross-tier contract).
let infraOpenPrefixes = [ "Microsoft.AspNetCore"; "Giraffe"; "Saturn" ]

/// Classifier for the Shared-folder infra rule.
let classifyInfraOpen (opened: string) : string option =
    infraOpenPrefixes
    |> List.tryFind (fun p -> opened = p || opened.StartsWith(p + "."))
    |> Option.map (fun p ->
        sprintf
            "`open %s` is forbidden under a Shared/ folder — infra/framework types must not enter the cross-tier shared layer (GP 10). Matched prefix `%s`."
            opened
            p)

/// Every `.fs` file that sits under a folder named exactly `Shared`
/// anywhere in `src/` (generated paths excluded).
let sharedTierFiles () : string list =
    let srcRoot = Path.Combine(repoRoot (), "src")

    if not (Directory.Exists srcRoot) then
        []
    else
        Directory.EnumerateDirectories(srcRoot, "Shared", SearchOption.AllDirectories)
        |> Seq.filter (fun d -> not (isGeneratedPath d || isPrunedPath d))
        |> Seq.collect fsFilesUnder
        |> Seq.distinct
        |> List.ofSeq

// ─── Rule: AG Grid Enterprise stays off the default Client path (GP 2) ─

/// The Enterprise companion's module roots — opening either from the
/// default-composed `ToolUp.Platform.Client` tree would pull the paid
/// tier onto the path every consumer composes by default.
let enterpriseModuleRoots = [ "AgGridEnterprise"; "AgGridEnterpriseTypes" ]

/// Classifier for the AG Grid Enterprise split rule.
let classifyEnterpriseOpen (opened: string) : string option =
    enterpriseModuleRoots
    |> List.tryFind (fun r -> opened = r || opened.StartsWith(r + "."))
    |> Option.map (fun r ->
        sprintf
            "`open %s` is forbidden in ToolUp.Platform.Client — the AG Grid Enterprise init shim lives only in the opt-in AgGridEnterprise companion (GP 2). Matched root `%s`."
            opened
            r)

/// Every `.fs` file under the default-composed `ToolUp.Platform.Client`
/// project tree (generated paths excluded).
let clientTierFiles () : string list =
    fsFilesUnder (Path.Combine(repoRoot (), "src", "ToolUp.Platform.Client"))

// ─── Rule: sample modules are self-contained (GP 9) ───────────────────

/// One sample-module compilation unit: the declared module/namespace
/// roots it owns plus the (filename, source) pairs to scan.
type ModuleUnit = {
    UnitId: string
    /// Fully-qualified `module` / `namespace` declarations this unit owns.
    Decls: Set<string>
    Files: (string * string) list
}

let private declPattern =
    Regex(@"^[ \t]*(?:module|namespace)[ \t]+(?:rec[ \t]+)?([A-Za-z0-9_.]+)", RegexOptions.Multiline)

/// Declared module/namespace paths in a source text.
let declaredNamespaces (source: string) : string list = [
    for m in declPattern.Matches source do
        yield m.Groups[1].Value
]

let private touches (a: string) (b: string) : bool =
    a = b || a.StartsWith(b + ".") || b.StartsWith(a + ".")

/// Pure cross-module check: flag any `open` in one unit that resolves to
/// a namespace owned by a *different* sample-module unit. Intra-unit
/// opens (a module opening its own `SharedTypes` / `ClientModel`) are
/// allowed — only cross-unit imports violate GP 9.
let crossModuleOpenFindings (units: ModuleUnit list) : SourceFinding list = [
    for unit in units do
        let otherDecls =
            units
            |> List.filter (fun u -> u.UnitId <> unit.UnitId)
            |> List.collect (fun u -> u.Decls |> Set.toList |> List.map (fun d -> u.UnitId, d))

        for (filename, source) in unit.Files do
            for m in openPattern.Matches source do
                let opened = m.Groups[1].Value

                match otherDecls |> List.tryFind (fun (_, d) -> touches opened d) with
                | Some(ownerUnit, d) ->
                    yield {
                        File = filename
                        Line = lineOf source m.Index
                        Detail =
                            sprintf
                                "sample module `%s` opens `%s`, owned by sibling sample module `%s` (decl `%s`) — modules must be self-contained (GP 9)."
                                unit.UnitId
                                opened
                                ownerUnit
                                d
                    }
                | None -> ()
]

/// Build the live sample-module unit set from `samples/`: one unit per
/// directory whose name ends with `.Module`. Each unit's `Decls` are the
/// declared module/namespace paths across its files.
let sampleModuleUnits () : ModuleUnit list =
    let samplesRoot = Path.Combine(repoRoot (), "samples")

    if not (Directory.Exists samplesRoot) then
        []
    else
        Directory.EnumerateDirectories(samplesRoot, "*.Module", SearchOption.AllDirectories)
        |> Seq.filter (fun d -> not (isGeneratedPath d || isPrunedPath d))
        |> Seq.map (fun dir ->
            let files =
                fsFilesUnder dir |> List.map (fun path -> relative path, File.ReadAllText path)

            let decls = files |> List.collect (snd >> declaredNamespaces) |> Set.ofList

            {
                UnitId = relative dir
                Decls = decls
                Files = files
            })
        |> List.ofSeq

// ─── Rule: FS0025 stays a build error (Phase 624) ─────────────────────
//
// `Directory.Build.props` promotes FS0025 (incomplete pattern match)
// from a warning to an error tree-wide. That gate has three ways to be
// defeated, and only one of them is the wildcard everyone worries about:
//
//   1. `#nowarn "25"` at the top of a source file — silences the check
//      for the WHOLE file, permanently and invisibly.
//   2. `FS0025` in a project's `NoWarn` / `WarningsNotAsErrors` —
//      silences it for the whole PROJECT.
//   3. a `| _ ->` wildcard arm — silences it for one match expression.
//
// (1) and (2) are strictly worse than (3): they are broad, they are far
// from the code they affect, and nothing in a later diff hints that a
// table stopped being checked. They are also exactly detectable by text,
// so this rule pins them at zero. What remains is (3), which is at least
// local and lands on the diff line the compiler just pointed at.
//
// The wildcard itself is deliberately NOT counted here. It emits no
// diagnostic at all, so no census over compiler output can see it, and a
// blanket count is meaningless in a tree with ~2,400 legitimate
// wildcards over options, strings and ints. Deciding whether a given
// wildcard hides missing DU cases needs the scrutinee's TYPE, which
// needs a typed whole-repo check this repo does not have. Where a table
// over a closed DU must provably stay in step, the wildcard-immune
// mechanism is a reflection census over `FSharpType.GetUnionCases` —
// see `AuditEventRegistryTests` (Phase 114), which never reads the match
// expression and therefore cannot be fooled by a wildcard at all.

/// Spellings of warning 25 that MSBuild / the F# compiler both accept.
let fs0025Spellings = Set.ofList [ "25"; "FS25"; "FS0025" ]

/// Split an MSBuild warning-list property value (`FS0025;NU5128`) into
/// comparable tokens, dropping property references like `$(NoWarn)`.
let warningListTokens (value: string) : string list =
    value.Split([| ';'; ','; ' '; '\t'; '\n'; '\r' |])
    |> Array.map (fun t -> t.Trim().ToUpperInvariant())
    |> Array.filter (fun t -> t <> "" && not (t.StartsWith "$("))
    |> List.ofArray

/// True when a warning-list property value names FS0025.
let listSuppressesFs0025 (value: string) : bool =
    warningListTokens value |> List.exists fs0025Spellings.Contains

/// A `#nowarn` directive and the warning ids it names (quoted or bare).
let nowarnPattern =
    Regex(@"^[ \t]*#nowarn[ \t]+(.+)$", RegexOptions.Multiline ||| RegexOptions.Compiled)

/// MSBuild properties that would exempt a whole project from the gate.
let projectSuppressionPattern =
    Regex(@"<(NoWarn|WarningsNotAsErrors)[^>]*>([^<]*)</\1>", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)

/// Findings for file-scoped `#nowarn` suppressions of FS0025.
let scanNowarnSuppressions (filename: string) (source: string) : SourceFinding list = [
    for m in nowarnPattern.Matches source do
        let ids = m.Groups[1].Value.Replace("\"", " ")

        if listSuppressesFs0025 ids then
            yield {
                File = filename
                Line = lineOf source m.Index
                Detail =
                    "`#nowarn \"25\"` silences the incomplete-match gate for this ENTIRE file (Phase 624). Enumerate the missing cases instead; if a table over a closed DU must stay in step, gate it by reflection over its union cases (see AuditEventRegistryTests) rather than switching the compiler off."
            }
]

/// Findings for project-scoped `NoWarn` / `WarningsNotAsErrors` exemptions.
let scanProjectSuppressions (filename: string) (source: string) : SourceFinding list = [
    for m in projectSuppressionPattern.Matches source do
        if listSuppressesFs0025 m.Groups[2].Value then
            yield {
                File = filename
                Line = lineOf source m.Index
                Detail =
                    sprintf
                        "`<%s>` names FS0025, exempting this ENTIRE project from the incomplete-match gate (Phase 624). Fix the matches instead; a deliberate exemption belongs in the documented list in Directory.Build.props, not added quietly here."
                        m.Groups[1].Value
            }
]

/// A subtree the gate deliberately does not cover.
type Fs0025Exemption = {
    /// Repo-relative path prefix, forward-slashed.
    Prefix: string
    /// Why this subtree is out of scope. Full reasoning lives beside the
    /// policy in Directory.Build.props.
    Reason: string
}

/// Repo-relative path prefixes deliberately exempt from the gate, each
/// with its reason. Kept here (rather than left implicit) so the
/// exemption set is reviewable — a policy that silently exempts part of
/// the tree reads as stronger than it is. Mirrors the documented list in
/// `Directory.Build.props`; a test asserts the two agree, so an
/// exemption cannot be widened here without saying so where authors read
/// the policy.
let fs0025ExemptPrefixes: Fs0025Exemption list = [
    {
        Prefix = "docs-snippets/"
        Reason = "generated doc snippets — prose that must resolve, not lint-clean code; outside the sln (Phase 620)"
    }
    {
        Prefix = "templates/safer/"
        Reason = "template content — its own Directory.Build.props has no parent import, so the policy never reaches it"
    }
    {
        Prefix = "templates/platformsdk-solution/"
        Reason = "template content — same structural reason as templates/safer/"
    }
]

/// Extensions the gate applies to: F# sources (`#nowarn`) and the
/// MSBuild files that could carry a project-wide exemption.
let private fs0025ScannedExtensions =
    Set.ofList [ ".fs"; ".fsx"; ".fsproj"; ".props" ]

/// Every source / project file the gate applies to: this checkout's file
/// set (`repoFiles` — git-derived, so build output, vendored npm
/// packages and a concurrent session's `.claude/worktrees/` checkout are
/// all already absent), filtered to the scanned extensions and to the
/// subtrees the policy does not cover.
let fs0025ScannableFiles () : string list =
    let exemptPrefixes = fs0025ExemptPrefixes |> List.map _.Prefix

    repoFiles ()
    |> List.filter (fun p -> fs0025ScannedExtensions.Contains(Path.GetExtension(p).ToLowerInvariant()))
    |> List.filter (fun p ->
        let rel = relative p
        not (exemptPrefixes |> List.exists rel.StartsWith))

/// MSBuild text with every `<!-- … -->` comment removed, so a commented-out
/// element never reads as a declaration (the props files here carry long
/// prose comments that quote MSBuild).
let private stripXmlComments (text: string) : string =
    Regex.Replace(text, "<!--.*?-->", "", RegexOptions.Singleline)

/// True when props text promotes FS0025 to an error through
/// `WarningsAsErrors`.
let propsTextDeclaresFs0025AsError (text: string) : bool =
    Regex.Matches(stripXmlComments text, @"<WarningsAsErrors[^>]*>([^<]*)</WarningsAsErrors>", RegexOptions.IgnoreCase)
    |> Seq.exists (fun m -> listSuppressesFs0025 m.Groups[1].Value)

/// True when the props file at a repo-relative path promotes FS0025 to an
/// error through `WarningsAsErrors`.
let propsDeclaresFs0025AsError (relativePath: string) : bool =
    let path = Path.Combine(repoRoot (), relativePath)

    File.Exists path && propsTextDeclaresFs0025AsError (File.ReadAllText path)

/// True when `Directory.Build.props` text imports a parent
/// `Directory.Build.props` — an `<Import>` whose `Project` names that file,
/// typically through `$([MSBuild]::GetPathOfFileAbove('Directory.Build.props',
/// '$(MSBuildThisFileDirectory)../'))`. A props that does not is where
/// MSBuild's upward walk STOPS: nothing above it applies below it.
let propsTextImportsParent (text: string) : bool =
    Regex.Matches(stripXmlComments text, @"<Import\b[^>]*\bProject\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase)
    |> Seq.exists (fun m -> m.Groups[1].Value.Contains("Directory.Build.props", StringComparison.OrdinalIgnoreCase))

/// How the Phase 624 rule reaches the projects below a walk-stopping
/// `Directory.Build.props` (Phase 1044).
type WalkStoppingProps =
    /// The repository root's props — the policy itself.
    | PolicyRoot
    /// Restates FS0025 in `WarningsAsErrors`, so the rule holds below it.
    | DeclaresRule
    /// Sits under a named `fs0025ExemptPrefixes` entry.
    | NamedExemption of Fs0025Exemption
    /// None of the three: every project below it builds with FS0025 a
    /// silent warning while the tree reads as covered.
    | Uncovered

/// The directory a repo-relative props path stops the walk at, as a
/// forward-slashed prefix (`""` for the root, else ending in `/`).
let propsDirectoryPrefix (relativePath: string) : string =
    let i = relativePath.LastIndexOf '/'
    if i < 0 then "" else relativePath.Substring(0, i + 1)

/// Pure classifier for one `Directory.Build.props` (repo-relative path +
/// text). `None` when it imports a parent, so the walk continues past it.
/// `DeclaresRule` is decided BEFORE the exemption list, so a subtree that
/// both restates the rule and is listed as exempt surfaces as a
/// contradiction in the tests rather than hiding behind the exemption.
let classifyWalkStoppingProps
    (exemptions: Fs0025Exemption list)
    (relativePath: string)
    (text: string)
    : WalkStoppingProps option =
    if propsTextImportsParent text then
        None
    else
        let dir = propsDirectoryPrefix relativePath

        if dir = "" then
            Some PolicyRoot
        elif propsTextDeclaresFs0025AsError text then
            Some DeclaresRule
        else
            match exemptions |> List.tryFind (fun e -> dir.StartsWith e.Prefix) with
            | Some e -> Some(NamedExemption e)
            | None -> Some Uncovered

/// Every `Directory.Build.props` of this checkout (`repoFiles`, so
/// tracked plus untracked-not-ignored) that stops the MSBuild walk, with
/// its classification. DISCOVERED rather than listed (Phase 1044): a new
/// template or generated subtree carrying its own walk-stopping props is
/// caught the moment it exists, not when someone remembers to list it —
/// two templates had silently fallen outside the rule that way.
let walkStoppingProps () : (string * WalkStoppingProps) list =
    repoFiles ()
    |> List.filter (fun p ->
        String.Equals(Path.GetFileName p, "Directory.Build.props", StringComparison.OrdinalIgnoreCase))
    |> List.choose (fun p ->
        let rel = relative p

        classifyWalkStoppingProps fs0025ExemptPrefixes rel (File.ReadAllText p)
        |> Option.map (fun verdict -> rel, verdict))
    |> List.sortBy fst

/// Subtrees whose own `Directory.Build.props` stops the walk to the root
/// policy but restates the FS0025 promotion, so they stay under the rule
/// and in the sweep — derived from `walkStoppingProps` (Phase 1044), no
/// longer a hand-kept list. Today: the F* extractor's `proofs/oracle/`
/// (Phase 1037) and the two standalone templates that ship it to
/// consumers, `platformsdk-module-packaged` and `platformsdk-dataplatform`.
let fs0025SelfDeclaringSubtrees () : string list =
    walkStoppingProps ()
    |> List.choose (fun (rel, verdict) ->
        match verdict with
        | DeclaresRule -> Some(propsDirectoryPrefix rel)
        | PolicyRoot
        | NamedExemption _
        | Uncovered -> None)

/// The tree-wide policy declaration, read from `Directory.Build.props`.
/// A gate that can be deleted to make a build go green is not a gate, so
/// its presence is asserted like any other rule.
let policyDeclaresFs0025AsError () : bool =
    propsDeclaresFs0025AsError "Directory.Build.props"

// ─── Phase 880 — the packed fable/ project carries no server-only region ──
//
// ToolUp.Platform.Core packs its own .fsproj under `fable/`, so every
// `<Compile>` item it lists is a file every Fable consumer transpiles. For
// years the way to keep server-only code in Core was to guard it: a whole
// file, or a whole module, behind `#if !FABLE_COMPILER`, shipped to every
// client as dead text. Phase 880 moved that code to the server tier; this
// detector keeps it from coming back.
//
// A FABLE_COMPILER conditional has an arm Fable never compiles — the IF arm
// of `#if !FABLE_COMPILER` (alone or `&&`-conjoined with other symbols), the
// ELSE arm of `#if FABLE_COMPILER`. That arm is measured in lines. A small
// arm is a dual implementation of one function (the MsgPack reader's .NET
// fast path beside its Fable path); a large one is a module that belongs in
// the tier that runs it. The limit is the line between the two, and a file
// over it is either moved or pinned below with its reason.

/// A FABLE_COMPILER conditional's .NET-only arm: the lines Fable skips.
type NetOnlyArm = {
    /// The file, exactly as the caller named it.
    File: string
    /// 1-indexed line of the opening `#if`.
    Line: int
    /// Lines strictly inside the arm (its bounding directives excluded).
    Lines: int
}

/// The `<Compile Include>` paths an .fsproj lists, in order, forward-
/// slashed. XML comments are stripped first, so an item named in a comment
/// (these project files narrate their own history) is not an item.
let compileIncludes (fsprojText: string) : string list =
    let uncommented =
        Regex.Replace(fsprojText, "<!--.*?-->", "", RegexOptions.Singleline)

    [
        for m in Regex.Matches(uncommented, "<Compile\\s+Include=\"([^\"]+)\"") do
            yield m.Groups[1].Value.Replace('\\', '/')
    ]

/// Which arm of `#if <condition>` Fable never compiles: `Some true` for the
/// IF arm (`!FABLE_COMPILER`, alone or `&&`-conjoined), `Some false` for the
/// ELSE arm (bare `FABLE_COMPILER`), `None` when the condition does not
/// decide on FABLE_COMPILER alone. Conservative: a disjunction, or
/// `FABLE_COMPILER && X`, has no arm Fable skips outright.
let netOnlyArmOf (condition: string) : bool option =
    let expr =
        match condition.IndexOf "//" with
        | -1 -> condition.Trim()
        | i -> condition.Substring(0, i).Trim()

    let terms = expr.Split([| "&&" |], StringSplitOptions.None) |> Array.map _.Trim()

    if expr = "FABLE_COMPILER" then
        Some false
    elif expr.Contains "||" then
        None
    elif terms |> Array.contains "!FABLE_COMPILER" then
        Some true
    else
        None

/// One open conditional while `netOnlyArms` walks a file.
type private OpenConditional = {
    OpenLine: int
    Decision: bool option
    mutable ElseLine: int
    /// An enclosing arm is already counting this conditional's lines.
    Enclosed: bool
}

/// Every .NET-only arm in `source` that is not already inside one (a nested
/// conditional in a counted arm is part of that arm's lines, not a second
/// arm). Unbalanced directives are the compiler's to report; an arm left
/// open at end of file is measured to the end.
let netOnlyArms (file: string) (source: string) : NetOnlyArm list =
    let lines = source.Replace("\r\n", "\n").Split('\n')
    let stack = Collections.Generic.Stack<OpenConditional>()
    let arms = ResizeArray<NetOnlyArm>()

    let counting (c: OpenConditional) =
        not c.Enclosed
        && match c.Decision with
           | Some true -> c.ElseLine = 0
           | Some false -> c.ElseLine <> 0
           | None -> false

    let record (c: OpenConditional) (endLine: int) =
        let first, last =
            match c.Decision, c.ElseLine with
            | Some true, 0 -> c.OpenLine + 1, endLine - 1
            | Some true, e -> c.OpenLine + 1, e - 1
            | Some false, e when e <> 0 -> e + 1, endLine - 1
            | _ -> 1, 0

        if not c.Enclosed && last >= first then
            arms.Add {
                File = file
                Line = c.OpenLine
                Lines = last - first + 1
            }

    lines
    |> Array.iteri (fun i raw ->
        let line = raw.Trim()

        if line.StartsWith "#if" then
            stack.Push {
                OpenLine = i + 1
                Decision = netOnlyArmOf (line.Substring 3)
                ElseLine = 0
                Enclosed = stack |> Seq.exists counting
            }
        elif line.StartsWith "#else" && stack.Count > 0 then
            stack.Peek().ElseLine <- i + 1
        elif line.StartsWith "#endif" && stack.Count > 0 then
            record (stack.Pop()) (i + 1))

    while stack.Count > 0 do
        record (stack.Pop()) (lines.Length + 1)

    arms |> List.ofSeq |> List.sortBy (fun a -> a.File, a.Line)

/// The largest .NET-only arm a file of a `fable/`-packed project may carry
/// unpinned. Thirty lines holds every dual implementation Core ships (the
/// largest unpinned one, `JsonDecode`'s .NET number reader, is 24) and
/// nothing a module's worth of server code fits in.
[<Literal>]
let FableGuardArmLimit = 30

/// A file allowed a .NET-only arm above the limit, and how large. The pin
/// is a ceiling: an arm that grows past it fails, one that shrinks does
/// not (improving never fails), and a pin whose file is no longer listed or
/// no longer exceeds the limit fails as stale, so the list only shrinks.
type FableGuardPin = {
    /// Path relative to the project directory, forward-slashed.
    File: string
    /// The largest .NET-only arm the file may carry.
    LargestArm: int
    /// Why it is still here. `dual` = a .NET arm beside a Fable arm of the
    /// same function, which both tiers need; `deferred` = server-only code
    /// whose move is carried by a successor phase.
    Reason: string
}

/// Core's pinned exceptions. Phase 880 pinned eight; Phase 902 moved the
/// seven `deferred` ones to the server tier — the TypeShape reflection
/// engine, the .NET MessagePack writer it backs, and the registries' verify
/// arms, which became gates passed as arguments (`DecoderGate`,
/// `JsonDecoderGate`) so the generated modules carry no guarded arm at all.
/// What remains is a dual implementation both tiers run.
let coreFableGuardPins: FableGuardPin list = [
    {
        File = "Shared/Remoting/MsgPack/Read.fs"
        LargestArm = 76
        Reason = "dual: the .NET arms of the MsgPack reader both tiers run"
    }
]

/// The gate, pure over its inputs: `listed` is the project's compile list
/// (project-relative), `armsOf` the arms of one listed file. One finding per
/// violation, each naming the file and the remedy.
let fableGuardFindings
    (limit: int)
    (pins: FableGuardPin list)
    (listed: string list)
    (armsOf: string -> NetOnlyArm list)
    : string list =
    let largest (arms: NetOnlyArm list) =
        arms |> List.fold (fun acc a -> max acc a.Lines) 0

    [
        for file in listed do
            let arms = armsOf file
            let biggest = largest arms

            match pins |> List.tryFind (fun p -> p.File = file) with
            | None when biggest > limit ->
                let arm = arms |> List.maxBy _.Lines

                yield
                    sprintf
                        "%s:%d — a %d-line .NET-only arm (limit %d). Code only a server runs belongs in the server tier (Phase 880); a dual implementation this large should be split. Pin it only with a reason."
                        file
                        arm.Line
                        arm.Lines
                        limit
            | Some pin when biggest > pin.LargestArm ->
                yield
                    sprintf
                        "%s — its largest .NET-only arm grew to %d lines, past its pin of %d (%s). Move the growth to the server tier, or raise the pin with a reason."
                        file
                        biggest
                        pin.LargestArm
                        pin.Reason
            | Some pin when biggest <= limit ->
                yield
                    sprintf
                        "%s — pinned at %d, but its largest .NET-only arm is now %d, within the limit of %d. Delete the stale pin."
                        file
                        pin.LargestArm
                        biggest
                        limit
            | _ -> ()

        for pin in pins do
            if not (List.contains pin.File listed) then
                yield sprintf "%s — pinned, but the project no longer lists it. Delete the stale pin." pin.File
    ]

// ─── Rule: a view starts no timer, listener or subscription of its own ─

/// A React effect hook: where a view would start something of its own.
let viewHookPattern =
    Regex(@"\bReact\.use(Layout)?Effect(Once)?\b", RegexOptions.Compiled)

/// What starts a long-lived source of messages: a recurring timer, a
/// browser listener, a notification or bus subscription (by hand, or
/// through `NotificationClient.listen` / `listenCustom`), a stream. A
/// one-shot `setTimeout` is not one.
let viewSourcePattern =
    Regex(
        @"\bsetInterval\b|\baddEventListener\b|\b[A-Z]\w*(\.\w+)*\.subscribe\b|\bNotificationClient\.listen(Custom)?\b|\bEventSource\b",
        RegexOptions.Compiled
    )

let private indentOf (line: string) =
    line.Length - line.TrimStart(' ').Length

let private isCommentLine (line: string) = line.TrimStart().StartsWith "//"

/// The 1-indexed lines of `source` at which an effect hook starts a source
/// of messages in its own body: the hook's line and every deeper-indented
/// line after it, up to the first line back at the hook's indentation. A
/// source a module lists as a `Subscription` is not in a hook's body, so it
/// is not found; a source a hook starts through a helper defined elsewhere
/// is not found either, which is this text scan's limit.
let viewSourceSites (source: string) : int list =
    let lines = source.Replace("\r\n", "\n").Split('\n')

    [
        for i in 0 .. lines.Length - 1 do
            let line = lines[i]
            let hook = viewHookPattern.Match line

            if hook.Success && not (isCommentLine line) then
                let indent = indentOf line

                let body = seq {
                    yield line.Substring(hook.Index + hook.Length)

                    yield!
                        lines
                        |> Seq.skip (i + 1)
                        |> Seq.takeWhile (fun l -> l.Trim() = "" || indentOf l > indent)
                        |> Seq.filter (isCommentLine >> not)
                }

                if body |> Seq.exists viewSourcePattern.IsMatch then
                    yield i + 1
    ]

/// A file whose views may start their own sources, and why.
type ViewSourceException = {
    /// Repo-relative path, forward-slashed.
    File: string
    Reason: string
}

/// The named exceptions: the shell's chrome and the shared components that
/// have no module model to list from, and the assistant page until its
/// stream moves to the model.
let viewSourceExceptions: ViewSourceException list = [
    {
        File = "src/ToolUp.AI.Client/Client/AIAssistantUI.fs"
        Reason =
            "the assistant page: its stream, watchdog and refresh listener move to its model with the stream cutover phase"
    }
    {
        File = "src/ToolUp.AI.Client/Client/ConversationPanel.fs"
        Reason =
            "shared conversation components (the inventory badge, the zero-state questions) drawn by the assistant page and the chat composer; they keep React state, not a module model"
    }
    {
        File = "src/ToolUp.Platform.Client/Client/PresenceMount.fs"
        Reason = "the shared presence and lock provider a host mounts around any view; it has no module model"
    }
    {
        File = "src/ToolUp.Platform.Client/Client/SDK.Client.fs"
        Reason =
            "the shell's chrome: the team switcher closes on an outside click; its own sources are listed as shell resources"
    }
    {
        File = "src/ToolUp.Platform.Client/Client/UserDirectoryTypeahead.fs"
        Reason = "a shared input that closes its suggestion list on an outside click; it has no module model"
    }
    {
        File = "src/ToolUp.Platform.Client/Components/CommandPalette.fs"
        Reason = "the shell's chrome: the palette's keyboard shortcut"
    }
    {
        File = "src/ToolUp.Platform.Client/Components/ToastCentre.fs"
        Reason = "the shell's chrome: the toast stack listens for notices and expires them on a timer"
    }
    {
        File = "src/ToolUp.Platform.UI/Toolkit/Forms.fs"
        Reason = "the toolkit's dropdown closes on an outside click; a shared component with no module model"
    }
]

/// Every client-side `.fs` file the rule reads, repo-relative: the
/// projects under `src/` and the samples, without the test projects.
let viewSourceFiles () : string list =
    let root = repoRoot ()

    [ "src"; "samples" ]
    |> List.collect (fun dir -> fsFilesUnder (Path.Combine(root, dir)))
    |> List.map relative
    |> List.filter (fun rel -> not (rel.Contains ".Tests/" || rel.Contains "/Tests/"))

/// The rule, pure over its inputs: a view that starts a source of its own
/// outside the named exceptions, and an exception that no longer holds
/// one or names no file the rule read. Empty is a pass.
let viewSourceFindings (exceptions: ViewSourceException list) (sources: (string * string) list) : string list = [
    let sites =
        sources
        |> List.map (fun (file, source) -> file, viewSourceSites source)
        |> Map.ofList

    for file, lines in Map.toList sites do
        if
            not (List.isEmpty lines)
            && not (exceptions |> List.exists (fun e -> e.File = file))
        then
            for line in lines do
                yield
                    sprintf
                        "%s:%d — a view's effect hook starts a timer, a listener or a subscription of its own. List it from the module's model with ClientModule.withResources, or name the file as an exception with its reason."
                        file
                        line

    for e in exceptions do
        match Map.tryFind e.File sites with
        | None -> yield sprintf "%s — an exception for a file the rule did not read. Delete it." e.File
        | Some [] -> yield sprintf "%s — an exception, but no view there starts a source any more. Delete it." e.File
        | Some _ -> ()
]

// ─── Retired approval switches ────────────────────────────────────────

/// A place a retired switch spelling may still stand: a whole file, or only
/// its lines that begin with `LinePrefix`.
type RetiredSwitchAllowance = {
    File: string
    LinePrefix: string option
    Reason: string
}

/// Every retired switch spelling in `sources` (repo-relative file, lines)
/// that no allowance covers, naming the spelling that replaces it. The
/// switches are `Approve.retired`.
let retiredSwitchFindings
    (allowed: RetiredSwitchAllowance list)
    (sources: (string * string seq) seq)
    : SourceFinding list =
    [
        for file, lines in sources do
            let allowances = allowed |> List.filter (fun a -> a.File = file)

            if not (allowances |> List.exists (fun a -> a.LinePrefix.IsNone)) then
                for index, line in Seq.indexed lines do
                    let lineAllowed =
                        allowances
                        |> List.exists (fun a -> a.LinePrefix |> Option.exists line.StartsWith)

                    if not lineAllowed then
                        for name, stem in Approve.retired do
                            if line.Contains(name, StringComparison.Ordinal) then
                                yield {
                                    File = file
                                    Line = index + 1
                                    Detail = sprintf "%s is retired: write %s=%s" name Approve.Variable stem
                                }
    ]

// ─── Formatting ───────────────────────────────────────────────────────

let formatEdge (e: ReferenceEdge) : string = sprintf "  %s → %s" e.From e.To

let formatSourceFinding (f: SourceFinding) : string =
    sprintf "  %s:%d — %s" f.File f.Line f.Detail

// ─── Typed RequestItems gate ──────────────────────────────────────────

let private requestItemsRawAccessPattern =
    Regex(@"\.Items(?:\.?\[|\.(?:TryGetValue|Add|TryAdd|Remove|ContainsKey)\b)", RegexOptions.Compiled)

/// Line numbers (1-based) where non-comment F# source performs raw
/// `HttpContext.Items` indexing or dictionary calls outside `RequestItems.fs`.
let requestItemsRawAccessSites (source: string) : int list = [
    let lines = source.Split([| "\r\n"; "\n" |], StringSplitOptions.None)

    for i = 0 to lines.Length - 1 do
        let line = lines[i]

        if not (isCommentLine line) && requestItemsRawAccessPattern.IsMatch line then
            yield i + 1
]

/// Every non-test SDK server `.fs` file the `RequestItems` rule scans,
/// repo-relative. Excludes `RequestItems.fs` itself, Fable-shared
/// `ToolUp.Platform.Core` (which does not reference `HttpContext`),
/// `ToolUp.Platform.Build` (codemod/build tooling), and test projects.
let requestItemsFiles () : string list =
    let root = repoRoot ()

    fsFilesUnder (Path.Combine(root, "src"))
    |> List.map relative
    |> List.filter (fun rel ->
        not (rel.Contains ".Tests/" || rel.Contains "/Tests/")
        && rel <> "src/ToolUp.Platform.Server/Server/RequestItems.fs"
        && not (rel.StartsWith("src/ToolUp.Platform.Core/", StringComparison.Ordinal))
        && not (rel.StartsWith("src/ToolUp.Platform.Build/", StringComparison.Ordinal)))

/// Pure detector over `(repoRelativePath, source)` pairs: flags any raw
/// `.Items[...]` / `.Items.Add` / `.Items.TryGetValue` / `.Items.Remove` /
/// `.Items.ContainsKey` call outside `RequestItems.fs`. Empty is a pass.
let requestItemsFindings (sources: (string * string) list) : string list = [
    for file, source in sources do
        if file <> "src/ToolUp.Platform.Server/Server/RequestItems.fs" then
            for line in requestItemsRawAccessSites source do
                yield
                    sprintf
                        "%s:%d — raw HttpContext.Items access; use a typed RequestItemKey<'T> with RequestItems.set / tryGet / remove instead."
                        file
                        line
]

// ─── Module-level mutable state gates (client allow-list + server (a)/(b)) ──

/// Whether a module-level state site is a `let mutable` binding or a
/// mutable global collection (Dictionary, HashSet, ResizeArray, List<T>, ref, etc.).
type ModuleMutableKind =
    | MutableBinding
    | GlobalCollection

/// One module-level mutable binding or global collection found in F# source.
type ModuleMutableSite = {
    File: string
    Line: int
    Name: string
    Kind: ModuleMutableKind
}

/// One reviewed entry in the committed client-tier mutable-state allow-list.
type ClientMutableAllowEntry = { File: string; Name: string }

let private topModuleHeaderPattern =
    Regex(@"^module\s+(?:rec\s+|internal\s+|private\s+)?([A-Za-z0-9_.]+)\s*$", RegexOptions.Compiled)

let private nestedModuleHeaderPattern =
    Regex(@"^module\s+(?:rec\s+|internal\s+|private\s+)?([A-Za-z0-9_.]+)\s*=\s*$", RegexOptions.Compiled)

let private namespaceHeaderPattern =
    Regex(@"^namespace\s+([A-Za-z0-9_.]+)\s*$", RegexOptions.Compiled)

let private letMutablePattern =
    Regex(@"^let\s+mutable\s+(?:private\s+|internal\s+)?([A-Za-z0-9_]+)\b", RegexOptions.Compiled)

let private letGlobalCollectionPattern =
    Regex(
        @"^let\s+(?:private\s+|internal\s+)?([A-Za-z0-9_]+)\b[^=]*=\s*(?:new\s+)?(?:System\.Collections\.(?:Generic|Concurrent)\.)?(?:Dictionary|ConcurrentDictionary|HashSet|ResizeArray|List<|Queue<|Stack<|ConcurrentQueue|ConcurrentBag|ref\s)",
        RegexOptions.Compiled
    )

let private scopeOpenerPattern =
    Regex(@"^(?:let|type|and|do|exception)\b", RegexOptions.Compiled)

let private classACommentPattern =
    Regex(@"//.*\B\(a\)\B|//.*\(a\)", RegexOptions.Compiled)

let private internalResetDeclPattern =
    Regex(@"^let\s+(?:internal\s+)?__internal_resetForTests\b", RegexOptions.Compiled)

let private cacheResetCallPattern =
    Regex(@"([A-Za-z0-9_.]+)\.__internal_resetForTests\b", RegexOptions.Compiled)

/// Scan F# source text for module-level `let mutable` bindings (and, when
/// `includeGlobalCollections` is true, module-level mutable collections).
/// Tracks module vs. function/type indentation scopes so local `let mutable`
/// variables inside functions or class definitions are never flagged.
let moduleMutableSites (includeGlobalCollections: bool) (file: string) (source: string) : ModuleMutableSite list = [
    let lines = source.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
    let stack = System.Collections.Generic.List<bool * int>()
    let mutable inBlockComment = false

    for i = 0 to lines.Length - 1 do
        let raw = lines[i]
        let trimmed = raw.Trim()

        if inBlockComment then
            if trimmed.Contains "*)" then
                inBlockComment <- false
        elif
            trimmed.StartsWith("(*", StringComparison.Ordinal)
            && not (trimmed.Contains "*)")
        then
            inBlockComment <- true
        elif
            not (String.IsNullOrEmpty trimmed)
            && not (trimmed.StartsWith("//", StringComparison.Ordinal))
            && not (trimmed.StartsWith("#", StringComparison.Ordinal))
        then
            let indent = raw.Length - raw.TrimStart(' ').Length

            if indent = 0 && namespaceHeaderPattern.IsMatch trimmed then
                stack.Clear()
            elif indent = 0 && topModuleHeaderPattern.IsMatch trimmed then
                stack.Clear()
                stack.Add(true, -1)
            elif not (trimmed.StartsWith("[<", StringComparison.Ordinal)) then
                while stack.Count > 0 && snd stack[stack.Count - 1] >= indent do
                    stack.RemoveAt(stack.Count - 1)

                let atModule = stack.Count > 0 && fst stack[stack.Count - 1]

                if (atModule || stack.Count = 0) && nestedModuleHeaderPattern.IsMatch trimmed then
                    stack.Add(true, indent)
                elif atModule && not (trimmed.StartsWith("open ", StringComparison.Ordinal)) then
                    let mutableMatch = letMutablePattern.Match trimmed

                    if mutableMatch.Success then
                        yield {
                            File = file
                            Line = i + 1
                            Name = mutableMatch.Groups[1].Value
                            Kind = MutableBinding
                        }
                    elif includeGlobalCollections then
                        let collMatch = letGlobalCollectionPattern.Match trimmed

                        if collMatch.Success then
                            yield {
                                File = file
                                Line = i + 1
                                Name = collMatch.Groups[1].Value
                                Kind = GlobalCollection
                            }

                    if scopeOpenerPattern.IsMatch trimmed then
                        stack.Add(false, indent)
]

let private isTestOrToolPath (rel: string) : bool =
    rel.Contains ".Tests/"
    || rel.Contains "/Tests/"
    || rel.StartsWith("src/ToolUp.Platform.Build/", StringComparison.Ordinal)
    || rel.StartsWith("src/ToolUp.Cli/", StringComparison.Ordinal)
    || rel.StartsWith("src/ToolUp.Remoting.Generator/", StringComparison.Ordinal)
    || rel.StartsWith("src/ToolUp.RAG.Benchmarks/", StringComparison.Ordinal)
    || rel.StartsWith("src/ToolUp.Remoting.Benchmarks/", StringComparison.Ordinal)
    || rel.StartsWith("src/ToolUp.Platform.Testing/", StringComparison.Ordinal)

/// True for SDK client-tier `.fs` paths (Fable-compiled client projects,
/// UI toolkit, Feliz wrappers, and browser auth clients).
let isClientTierFile (rel: string) : bool =
    rel.Contains ".Client/"
    || rel.StartsWith("src/ToolUp.Platform.UI/", StringComparison.Ordinal)
    || rel.StartsWith("src/Feliz.", StringComparison.Ordinal)
    || rel.StartsWith("src/AuthProviders/OidcClient/", StringComparison.Ordinal)
    || rel.StartsWith("src/AuthProviders/PasskeyClient/", StringComparison.Ordinal)
    || rel.StartsWith("src/AuthProviders/GoogleIdentityClient/", StringComparison.Ordinal)
    || rel.StartsWith("src/AuthProviders/ClerkUI/", StringComparison.Ordinal)
    || (rel.StartsWith("src/DataSources/", StringComparison.Ordinal)
        && rel.Contains "/Client/")

/// Every client-tier SDK `.fs` file under `src/`, repo-relative.
let clientMutableFiles () : string list =
    let root = repoRoot ()

    fsFilesUnder (Path.Combine(root, "src"))
    |> List.map relative
    |> List.filter (fun rel -> not (isTestOrToolPath rel) && isClientTierFile rel)

/// Every server-tier (non-client, non-build, non-CLI, non-test) SDK `.fs`
/// file under `src/`, repo-relative.
let serverMutableFiles () : string list =
    let root = repoRoot ()

    fsFilesUnder (Path.Combine(root, "src"))
    |> List.map relative
    |> List.filter (fun rel -> not (isTestOrToolPath rel) && not (isClientTierFile rel))

/// Committed allow-list of reviewed client-tier module-level mutables and
/// global collections. Every addition or removal is a reviewed diff.
let clientMutableAllowList: ClientMutableAllowEntry list =
    let entry file name = { File = file; Name = name }

    [
        // AuthProviders/OidcClient
        entry "src/AuthProviders/OidcClient/AuthTracer.fs" "current"
        entry "src/AuthProviders/OidcClient/OidcClient.fs" "refreshTimer"
        entry "src/AuthProviders/OidcClient/OidcClient.fs" "refreshInFlight"
        entry "src/AuthProviders/OidcClient/OidcClient.fs" "detachWakeListeners"
        entry "src/AuthProviders/OidcClient/OidcDiscovery.fs" "cache"
        // Feliz.AgCharts
        entry "src/Feliz.AgCharts/AgChart.fs" "chartsModulesRegistered"
        entry "src/Feliz.AgCharts/AgChart.fs" "loadedChart"
        entry "src/Feliz.AgCharts/AgChart.fs" "fills"
        entry "src/Feliz.AgCharts/AgChart.fs" "strokes"
        entry "src/Feliz.AgCharts/AgChart.fs" "accentColor"
        entry "src/Feliz.AgCharts/AgChart.fs" "markerFill"
        entry "src/Feliz.AgCharts/AgChart.fs" "markerStroke"
        entry "src/Feliz.AgCharts/AgChart.fs" "fontFamily"
        entry "src/Feliz.AgCharts/AgChart.fs" "themed"
        entry "src/Feliz.AgCharts/AgChartRuntime.fs" "registered"
        // Feliz.AgGrid + Enterprise
        entry "src/Feliz.AgGrid.Enterprise/AgGridEnterprise.fs" "registered"
        entry "src/Feliz.AgGrid/AgGrid.fs" "gridModulesRegistered"
        entry "src/Feliz.AgGrid/AgGrid.fs" "configuredModules"
        entry "src/Feliz.AgGrid/AgGrid.fs" "loadedGrid"
        entry "src/Feliz.AgGrid/AgGrid.fs" "registry"
        entry "src/Feliz.AgGrid/AgGridRuntime.fs" "registered"
        // ToolUp.AI.Client
        entry "src/ToolUp.AI.Client/Client/BlockRender.fs" "resolver"
        entry "src/ToolUp.AI.Client/Client/BlockRender.fs" "pipelineResolver"
        entry "src/ToolUp.AI.Client/Client/ChatStream.fs" "subscribers"
        entry "src/ToolUp.AI.Client/Client/ChatStream.fs" "nextSubscriber"
        entry "src/ToolUp.AI.Client/Client/ChatStream.fs" "connection"
        entry "src/ToolUp.AI.Client/Client/ClientToolRuntime.fs" "registry"
        entry "src/ToolUp.AI.Client/Client/ConsentDialog.fs" "pending"
        entry "src/ToolUp.AI.Client/Client/ConsentDialog.fs" "listeners"
        entry "src/ToolUp.AI.Client/Client/FastPathBridge.fs" "resolver"
        entry "src/ToolUp.AI.Client/Client/PromptAccessoryBridge.fs" "accessory"
        entry "src/ToolUp.AI.Client/Client/SSEClient.fs" "queryParamFallbackWarned"
        entry "src/ToolUp.AI.Client/Client/SidePanelExtensions.fs" "streamingActions"
        entry "src/ToolUp.AI.Client/Client/ToolApprovalDialog.fs" "pending"
        entry "src/ToolUp.AI.Client/Client/ToolApprovalDialog.fs" "listeners"
        // ToolUp.Platform.Client
        entry "src/ToolUp.Platform.Client/Client/AdminTile.fs" "cached"
        entry "src/ToolUp.Platform.Client/Client/AuthDiagnostics.fs" "current"
        entry "src/ToolUp.Platform.Client/Client/AuthUIProvider.fs" "handlers"
        entry "src/ToolUp.Platform.Client/Client/Bootstrap/MetadataHook.fs" "installed"
        entry "src/ToolUp.Platform.Client/Client/Consent/ConsentBanner.fs" "commitSink"
        entry "src/ToolUp.Platform.Client/Client/Consent/ConsentProvider.fs" "instance"
        entry "src/ToolUp.Platform.Client/Client/CsrfClient.fs" "guardInstalled"
        entry "src/ToolUp.Platform.Client/Client/DataSourceCredentialUI.fs" "handlers"
        entry "src/ToolUp.Platform.Client/Client/FeatureFlags.fs" "warnedKeys"
        entry "src/ToolUp.Platform.Client/Client/HomeWidget.fs" "cached"
        entry "src/ToolUp.Platform.Client/Client/I18n.fs" "warnedKeys"
        entry "src/ToolUp.Platform.Client/Client/ModuleEvents.fs" "listeners"
        entry "src/ToolUp.Platform.Client/Client/ModuleStateObserver.fs" "observers"
        entry "src/ToolUp.Platform.Client/Client/ModuleStateObserver.fs" "reports"
        entry "src/ToolUp.Platform.Client/Client/NarrativeCommit.fs" "installed"
        entry "src/ToolUp.Platform.Client/Client/NavigationRequest.fs" "listeners"
        entry "src/ToolUp.Platform.Client/Client/NotificationClient.fs" "state"
        entry "src/ToolUp.Platform.Client/Client/NotificationClient.fs" "openedHandlers"
        entry "src/ToolUp.Platform.Client/Client/OriginalDocumentBridge.fs" "installed"
        entry "src/ToolUp.Platform.Client/Client/PresenceMount.fs" "state"
        entry "src/ToolUp.Platform.Client/Client/RegisteredModules.fs" "entries"
        entry "src/ToolUp.Platform.Client/Client/RemoteEffect.fs" "interceptors"
        entry "src/ToolUp.Platform.Client/Client/RemoteEffect.fs" "errorReporter"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Http.fs" "transport"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "registry"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "inFlight"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "cache"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "lastInvocation"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "batchRoute"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "maxElements"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "groups"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "groupOrder"
        entry "src/ToolUp.Platform.Client/Client/Remoting/Proxy.fs" "flushScheduled"
        entry "src/ToolUp.Platform.Client/Client/SDK.Client.fs" "shellDispatcher"
        entry "src/ToolUp.Platform.Client/Client/SessionEpoch.fs" "sessionInfoSource"
        entry "src/ToolUp.Platform.Client/Client/SessionEpoch.fs" "cachedEpoch"
        entry "src/ToolUp.Platform.Client/Client/SessionEpoch.fs" "listeners"
        entry "src/ToolUp.Platform.Client/Client/UI/CellProvenance.fs" "overlayEnabled"
        entry "src/ToolUp.Platform.Client/Client/UI/CellProvenance.fs" "clickHandlers"
        entry "src/ToolUp.Platform.Client/Client/UI/CellProvenance.fs" "nextClickHandlerId"
        entry "src/ToolUp.Platform.Client/Client/UI/Toolkit/Layout.fs" "identityAction"
        entry "src/ToolUp.Platform.Client/Client/UI/TreeLowering.fs" "loadRuntime"
        entry "src/ToolUp.Platform.Client/Client/UI/TreeLoweringRuntime.fs" "islands"
        entry "src/ToolUp.Platform.Client/Client/UI/TreeSurface.fs" "components"
        entry "src/ToolUp.Platform.Client/Client/UserSession.fs" "session"
        entry "src/ToolUp.Platform.Client/Client/UserSession.fs" "tokenState"
        entry "src/ToolUp.Platform.Client/Components/AdSlot.fs" "sink"
    ]

/// Pure detector for client-tier module-level mutables and global collections.
/// Flags every unlisted site and every stale allow-list entry. Empty is a pass.
let clientMutableFindings (allowed: ClientMutableAllowEntry list) (sources: (string * string) list) : string list = [
    let allowedSet = allowed |> List.map (fun e -> e.File, e.Name) |> Set.ofList
    let found = ResizeArray<string * string>()

    for file, source in sources do
        for site in moduleMutableSites true file source do
            found.Add(site.File, site.Name)

            if not (allowedSet.Contains(site.File, site.Name)) then
                let kindLabel =
                    match site.Kind with
                    | MutableBinding -> "module-level `let mutable`"
                    | GlobalCollection -> "module-level global collection"

                yield
                    sprintf
                        "%s:%d — unlisted client %s `%s`. Put state in the MVU model, or document why it is per-tab and add it to ArchitectureFitness.clientMutableAllowList."
                        site.File
                        site.Line
                        kindLabel
                        site.Name

    let foundSet = Set.ofSeq found

    for e in allowed do
        if not (foundSet.Contains(e.File, e.Name)) then
            yield sprintf "%s — stale clientMutableAllowList entry `%s` (no longer present). Remove it." e.File e.Name
]

/// True when `lines[lineIndex]` (0-based) carries an inline `// (a)` comment
/// or sits directly under a contiguous comment/attribute/sibling-`let` block
/// containing an explicit `// (a)` classification comment.
let private hasClassAComment (lines: string[]) (lineIndex: int) : bool =
    if lineIndex < 0 || lineIndex >= lines.Length then
        false
    elif classACommentPattern.IsMatch lines[lineIndex] then
        true
    else
        let mutable i = lineIndex - 1
        let mutable found = false
        let mutable keepGoing = true

        while i >= 0 && keepGoing do
            let trimmed = lines[i].Trim()

            if trimmed.StartsWith("//", StringComparison.Ordinal) then
                if classACommentPattern.IsMatch trimmed then
                    found <- true
                    keepGoing <- false
                else
                    i <- i - 1
            elif
                trimmed.StartsWith("[<", StringComparison.Ordinal)
                || trimmed.StartsWith("let ", StringComparison.Ordinal)
            then
                i <- i - 1
            else
                keepGoing <- false

        found

/// Module paths called as `<Module>.__internal_resetForTests` inside
/// `CacheReset.fs` (ignoring commented lines).
let cacheResetRegisteredModules (cacheResetSource: string) : Set<string> =
    cacheResetSource.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
    |> Seq.filter (fun line -> not (isCommentLine line))
    |> Seq.collect (fun line ->
        cacheResetCallPattern.Matches line
        |> Seq.cast<Match>
        |> Seq.map (fun m -> m.Groups[1].Value))
    |> Set.ofSeq

/// Top-level or nested module full names declared in `source`.
let private declaredModuleNames (source: string) : Set<string> =
    let lines = source.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
    let mutable ns = ""
    let names = ResizeArray<string>()

    for line in lines do
        let trimmed = line.Trim()
        let nsMatch = namespaceHeaderPattern.Match trimmed

        if nsMatch.Success then
            ns <- nsMatch.Groups[1].Value
        else
            let topMatch = topModuleHeaderPattern.Match trimmed

            if topMatch.Success then
                names.Add topMatch.Groups[1].Value
            else
                let nestedMatch = nestedModuleHeaderPattern.Match trimmed

                if nestedMatch.Success then
                    let m = nestedMatch.Groups[1].Value

                    if String.IsNullOrEmpty ns then
                        names.Add m
                    else
                        names.Add(ns + "." + m)

    Set.ofSeq names

/// True when `source` declares a module-level `__internal_resetForTests` helper.
let private hasInternalResetHelper (source: string) : bool =
    source.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
    |> Array.exists (fun line -> internalResetDeclPattern.IsMatch(line.Trim()))

/// Pure detector for the server-tier module-level mutable contract
/// (`docs/platform/testing-conventions.md`): every server-tier module-level
/// `let mutable` must either carry an explicit `// (a)` justification comment
/// or belong to a module that exposes `__internal_resetForTests` registered in
/// `CacheReset.invalidateAll`. Empty is a pass.
let serverMutableFindings (cacheResetSource: string) (sources: (string * string) list) : string list = [
    let registered = cacheResetRegisteredModules cacheResetSource

    for file, source in sources do
        let sites = moduleMutableSites false file source

        if not (List.isEmpty sites) then
            let lines = source.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
            let hasReset = hasInternalResetHelper source

            let isRegistered =
                hasReset
                && (declaredModuleNames source
                    |> Set.exists (fun modName ->
                        registered.Contains modName
                        || registered
                           |> Set.exists (fun r -> r.EndsWith("." + modName, StringComparison.Ordinal))))

            for site in sites do
                if not (hasClassAComment lines (site.Line - 1)) && not isRegistered then
                    let reason =
                        if hasReset then
                            "exposes __internal_resetForTests but is not registered in CacheReset.invalidateAll"
                        else
                            "carries neither a `// (a)` justification comment nor a `__internal_resetForTests` helper registered in CacheReset.invalidateAll"

                    yield
                        sprintf
                            "%s:%d — unclassified server-tier module-level `let mutable %s`: %s (see docs/platform/testing-conventions.md)."
                            site.File
                            site.Line
                            site.Name
                            reason
]