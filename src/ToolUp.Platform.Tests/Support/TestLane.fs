// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The gate lane, read from `TOOLUP_TEST_LANE` once per
/// process.
///
/// The full gate is tens of minutes of wall-clock — every pack plus the
/// legs, the `Samples` leg among them — which a dispatched
/// worker has to spend before it can know whether its own change compiles
/// green. A lane lets it spend minutes on its own work first and the full
/// gate ONCE, on the folded tree — the citable run. No figure is restated
/// here: `VerifyAll` prints the measured one at the end of every run, and
/// `dotnet run -- GateTimings` folds the recorded runs.
///
/// **The lane is an environment variable, not a `verify.ps1` switch, and
/// that is deliberate.** The gate script's hash is recorded with every gate
/// run, so a `-Lane` parameter would move that recorded hash. The variable
/// rides INSIDE the recorded `--gate-cmd` string instead
/// (`$env:TOOLUP_TEST_LANE='fast'; pwsh ./verify.ps1`), so the evidence
/// stays self-describing and the gate file's hash never moves.
///
/// **Why this file lives under `ToolUp.Platform.Tests/Support/` and is
/// source-linked into `Build.fsproj`.** There are two readers of the
/// variable — the `VerifyAll` driver (which selects PACKS) and the
/// Platform pack's own entry point (which selects LISTS) — and they sit
/// in assemblies that cannot reference each other. Two independent
/// parsers of one variable drift, and a lane that means different things
/// to the driver and the pack is worse than no lane, so there is exactly
/// one parser and `Build.fsproj` links it. The namespace is
/// `ToolUp.Forge` (forge's own build hygiene, as `SdkManifest.fs` is)
/// rather than the tests namespace it is filed under. It takes no
/// dependency beyond `System` for the same reason: `Build.fsproj` has no
/// Expecto, and the Expecto-shaped half lives in `TestLaneFilter.fs`
/// beside it, which only the pack compiles.
///
/// The `affected` lane adds, and with it two more things that
/// must be read the same way on both sides of that assembly boundary: the
/// lists file `Select` writes and the pack reads (`Lists`), and the
/// selection itself, which `Select` computes and `VerifyAll` summarises
/// (`Selection`). They live here for the same one-parser reason, and the
/// Build pack source-links this file to pin them.
module ToolUp.Forge.TestLane

open System

/// Which lane this process is running.
[<RequireQualifiedAccess>]
type Lane =
    /// Only the suites DECLARED to touch no filesystem, process, socket
    /// or environment variable. Seconds. Membership is opt-IN at both
    /// levels — an unaudited pack or list is never in this lane — so the
    /// lane can under-claim but never over-claim.
    | Pure
    /// Everything except the measured slow set. The pre-merge lane.
    | Fast
    /// Each pack of the Platform family keeps only the lists named for it
    /// in the file `TOOLUP_TEST_LISTS` points at (written by `Select`); every
    /// other pack runs whole unless the graph source skipped it, and the
    /// ClientTier and Samples legs follow the diff. A fail-fast lane, never a
    /// citable one: a ship cites `full`.
    | Affected
    /// The whole suite. The default, and the only lane a ship may cite.
    | Full
    /// The gate's cheap, deterministic checks and no behavioural test
    /// pack: `verify.ps1`'s format, header and build steps, then the rows
    /// the manifest opts in (the analyzers, the public-API baseline check,
    /// the Fable compile and the tree-only source checks). Minutes. Run
    /// before a push and before a landing claims the full lane; never
    /// citable as the gate.
    | Preflight
    /// The rows that open forge's prose and nothing else: `verify.ps1`'s
    /// steps, the Platform family's lists that read a document
    /// (`Lists.prose`), the Platform.Build pack and the `FuaranOneVersionPerFamily` leg.
    /// Minutes. It refuses to run for a change outside the paths it covers
    /// (`GateManifest.proseRefusals`), and it is not citable as the gate
    /// until the plane admits a selected lane under a declared policy.
    | Prose

/// The variable this module reads. Named once so a caller reporting it
/// (a warning, a `--help` line, a recorded gate command) cannot misspell
/// it independently of the reader.
[<Literal>]
let VariableName = "TOOLUP_TEST_LANE"

/// The spelling of a lane in the variable and in operator prose.
let name (lane: Lane) =
    match lane with
    | Lane.Pure -> "pure"
    | Lane.Fast -> "fast"
    | Lane.Affected -> "affected"
    | Lane.Full -> "full"
    | Lane.Preflight -> "preflight"
    | Lane.Prose -> "prose"

/// Every accepted spelling, for an error message that tells the reader
/// what to type instead of only that they were wrong.
let accepted =
    [ Lane.Pure; Lane.Fast; Lane.Affected; Lane.Full; Lane.Preflight; Lane.Prose ]
    |> List.map name

/// Parse one variable value. Unset / empty is `Full` — the default lane
/// is the pre-phase behaviour, so a machine that has never heard of this
/// variable runs exactly the gate it ran before.
///
/// An UNRECOGNISED value is an `Error`, and the caller resolves it to
/// `Full` with a warning rather than to a reduced lane. That direction is
/// load-bearing: a typo resolving to `full` costs minutes, whereas a typo
/// resolving to `fast` would report a green over a suite the operator did
/// not choose — and the operator would read it as the full run they
/// asked for.
let parse (raw: string) : Result<Lane, string> =
    match (if isNull raw then "" else raw.Trim().ToLowerInvariant()) with
    | "" -> Ok Lane.Full
    | "pure" -> Ok Lane.Pure
    | "fast" -> Ok Lane.Fast
    | "affected" -> Ok Lane.Affected
    | "full" -> Ok Lane.Full
    | "preflight" -> Ok Lane.Preflight
    | "prose" -> Ok Lane.Prose
    | other -> Error other

/// The lane this process runs, read once. Module-level, so the variable
/// is read exactly once however many times a caller asks — a lane that
/// could change mid-run would make the pack's own count of what it
/// excluded a lie.
let current: Lane =
    match parse (Environment.GetEnvironmentVariable VariableName) with
    | Ok lane -> lane
    | Error other ->
        eprintfn
            "WARNING: %s=%s is not a lane; running the FULL suite. Accepted: %s."
            VariableName
            other
            (String.Join(", ", accepted))

        Lane.Full

/// One line naming the lane and what it left out, printed ONLY when the
/// lane is not `full`. The default lane must leave the gate's output
/// exactly as it was, so an unset variable prints nothing at all — the
/// full gate is byte-for-byte the run it was before this phase.
let announce (whatWasExcluded: string) =
    if current <> Lane.Full then
        printfn "%s=%s — %s" VariableName (name current) whatWasExcluded

/// The variable naming the `affected` lane's lists file.
[<Literal>]
let ListsVariableName = "TOOLUP_TEST_LISTS"

/// The variable naming the commit the `prose` lane measures the change
/// from. Unset, it is `origin/main`: the change is everything since the
/// merge base with it, committed or not.
[<Literal>]
let ProseBaseVariableName = "TOOLUP_PROSE_BASE"

/// The lists file: one top-level list of the Platform family per line, by
/// its label or by the binding a pack's `Program.fs` registers, qualified
/// `<row>/` for every member but the residue. `Select` writes it and each
/// member reads its share, so the format has one parser.
///
/// Two lines are not names. `# manifest: <path>` points at the selection
/// manifest the file was written beside, so `VerifyAll` can say what the
/// selection was; other `#` lines are comments. A line holding only `*`
/// keeps every list — `Select` writes it when a forcing path fired, so the
/// pack runs whole under the same lane rather than through a second
/// mechanism. A file naming nothing at all is refused by its reader: a
/// selection of nothing is the silent empty run this lane must never be.
module Lists =

    [<Literal>]
    let ManifestHeader = "# manifest: "

    /// The coverage map the selection read, as the manifest summarises it.
    [<Literal>]
    let MapHeader = "# map: "

    [<Literal>]
    let Everything = "*"

    /// A parsed lists file.
    type File = {
        /// The manifest the file was written beside, when it says so.
        Manifest: string option
        /// The coverage map the selection read, when it says so.
        Map: string option
        /// `*` was given: keep every list.
        Everything: bool
        /// The names, in file order, without duplicates.
        Names: string list
    }

    let parse (text: string) : File =
        let all = text.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.Trim())

        let header (prefix: string) =
            all
            |> Array.tryPick (fun l ->
                if l.StartsWith(prefix.Trim(), StringComparison.Ordinal) then
                    Some(l.Substring(prefix.Trim().Length).Trim())
                else
                    None)

        let entries =
            all
            |> Array.filter (fun l -> l <> "" && not (l.StartsWith("#", StringComparison.Ordinal)))
            |> List.ofArray

        {
            Manifest = header ManifestHeader
            Map = header MapHeader
            Everything = List.contains Everything entries
            Names = entries |> List.filter ((<>) Everything) |> List.distinct
        }

    let render (manifest: string option) (map: string option) (everything: bool) (names: string list) : string =
        let header = [
            yield "# The Platform lists the affected lane keeps, one per line."
            match manifest with
            | Some m -> yield ManifestHeader + m
            | None -> ()
            match map with
            | Some m -> yield MapHeader + m
            | None -> ()
        ]

        let body = if everything then [ Everything ] else names
        String.Join("\n", header @ body) + "\n"

    /// The residue pack's row: the umbrella's pack, which held every list
    /// before the Platform pack was partitioned by server part.
    [<Literal>]
    let ResidueRow = "Platform"

    /// A name qualified by the Platform-family row that holds it:
    /// `Platform/<list>` or `Platform.<Part>/<list>`.
    let private qualified =
        Text.RegularExpressions.Regex(@"^(Platform(?:\.[A-Za-z]+)?)/(.+)$")

    /// The share of `file` the Platform-family pack `row` reads. A name
    /// qualified `<row>/<list>` belongs to that row, and `<row>/*` keeps the
    /// whole pack; an unqualified name belongs to the residue, where every
    /// name lived before the partition, so a lists file written then still
    /// means what it meant. A pack the file names nothing of keeps nothing
    /// and runs its registration guard alone.
    let forPack (row: string) (file: File) : File =
        if file.Everything then
            file
        else
            let mine = [
                for n in file.Names do
                    let m = qualified.Match n

                    if m.Success then
                        if m.Groups[1].Value = row then
                            yield m.Groups[2].Value
                    elif row = ResidueRow then
                        yield n
            ]

            {
                file with
                    Everything = List.contains Everything mine
                    Names = mine |> List.filter ((<>) Everything) |> List.distinct
            }

    /// The file `TOOLUP_TEST_LISTS` names, read and parsed. An unset
    /// variable, a missing file and a file naming nothing are each an
    /// `Error` saying which: the lane has no meaning without its lists.
    let read () : Result<string * File, string> =
        match Environment.GetEnvironmentVariable ListsVariableName with
        | null
        | "" ->
            Error(
                sprintf
                    "%s=affected needs %s=<file> (write one with `dotnet run --project Build.fsproj -- Select`)."
                    VariableName
                    ListsVariableName
            )
        | path when not (IO.File.Exists path) -> Error(sprintf "%s=%s: no such file." ListsVariableName path)
        | path ->
            let file = parse (IO.File.ReadAllText path)

            if file.Everything || not file.Names.IsEmpty then
                Ok(path, file)
            else
                Error(
                    sprintf
                        "%s=%s names no list — a selection of nothing is refused, never run as an empty green."
                        ListsVariableName
                        path
                )

    /// The Platform family's lists that open forge's prose, each qualified by
    /// the pack that holds it: the lists the `prose` lane keeps. Every other
    /// list of those packs reads no prose (`GateReadsCensusTests` holds the
    /// family's sources to that), and `GateManifest.proseUnits` records what
    /// each of these opens.
    let proseNames = [
        "Platform/ToolUp.Platform.Tests.InProcess.ArchitectureFitnessTests.tests"
        "Platform/ToolUp.Platform.Tests.InProcess.AuditEventRegistryTests.tests"
        "Platform/ToolUp.Platform.Tests.InProcess.ConfigReferenceTests.tests"
        "Platform/ToolUp.Platform.Tests.InProcess.CrossRuntimeFederationConformanceTests.tests"
        "Platform/ToolUp.Platform.Tests.InProcess.SparseIndexCompositionTests.tests"
        "Platform/ToolUp.Platform.Tests.InProcess.TrustBoundaryTests.tests"
        "Platform.Remoting/ToolUp.Platform.Tests.InProcess.OpenCoreVocabularyNeutralityTests.tests"
    ]

    /// The lists a lane names for the Platform family, read the way the pack
    /// reads them: the `affected` lane's file, the `prose` lane's declared
    /// lists, and `None` in a lane that runs each pack's lists whole or by its
    /// own declaration.
    let forLane (lane: Lane) : Result<string * File, string> option =
        match lane with
        | Lane.Affected -> Some(read ())
        | Lane.Prose ->
            Some(
                Ok(
                    "the prose lane's declared lists",
                    {
                        Manifest = None
                        Map = None
                        Everything = false
                        Names = proseNames
                    }
                )
            )
        | Lane.Pure
        | Lane.Fast
        | Lane.Full
        | Lane.Preflight -> None

/// One pack run as several processes side by side. The driver starts the
/// pack once per shard and names the shard in `TOOLUP_TEST_SHARD`; the pack
/// assigns every registered list to one shard (`assign`), runs its own, and
/// writes an account of it for the driver, which holds the shards together to
/// everything the pack registers (`accountFindings`). Cases still run one at a
/// time in each process: only the number of processes changes.
module Shards =

    /// The variable naming the shard a process runs, `<index>/<count>`, the
    /// first shard being 1. Unset, the pack runs whole.
    [<Literal>]
    let VariableName = "TOOLUP_TEST_SHARD"

    /// The variable naming the file a shard writes its account to.
    [<Literal>]
    let AccountVariableName = "TOOLUP_TEST_SHARD_ACCOUNT"

    /// Shard `Index` of `Count`, counted from 1.
    type Shard = { Index: int; Count: int }

    let render (shard: Shard) = sprintf "%d/%d" shard.Index shard.Count

    /// `None` for an unset variable. A value that is not `<index>/<count>`
    /// with the index inside the count is an `Error`, never the whole pack or
    /// an empty one: either would be a green that says something else.
    let parse (raw: string) : Result<Shard option, string> =
        let refused () =
            Error(sprintf "%s=%s is not `<index>/<count>` with the index from 1 to the count." VariableName raw)

        if String.IsNullOrWhiteSpace raw then
            Ok None
        else
            match raw.Trim().Split('/') with
            | [| index; count |] ->
                match Int32.TryParse index, Int32.TryParse count with
                | (true, i), (true, n) when 1 <= i && i <= n -> Ok(Some { Index = i; Count = n })
                | _ -> refused ()
            | _ -> refused ()

    /// What a pack's lists were measured to cost.
    type Recorded = {
        /// A list's key and its seconds.
        Seconds: (string * float) list
        /// What a list with no measurement is taken to cost, in seconds.
        Unmeasured: float
    }

    /// One key per registered list, in order: its label, and for the second
    /// and later lists carrying one label, the label and its position among them.
    let keys (labels: string list) : string list =
        let seen = Collections.Generic.Dictionary<string, int>()

        labels
        |> List.map (fun label ->
            let nth =
                match seen.TryGetValue label with
                | true, n -> n + 1
                | false, _ -> 1

            seen[label] <- nth
            if nth = 1 then label else sprintf "%s (%d)" label nth)

    /// The keys each of `count` shards runs, first shard first. The dearest
    /// list goes first, each to the shard with the least so far; equal costs
    /// go by key and equal shards by index. The answer depends on the keys and
    /// the record alone, never on the order the lists are registered in, so
    /// every process of one run reaches the same one.
    let assign (recorded: Recorded) (count: int) (keys: string list) : string list list =
        let seconds = Map.ofList recorded.Seconds
        let loads = Array.zeroCreate<float> count
        let shards = Array.create count []

        keys
        |> List.map (fun key -> key, Map.tryFind key seconds |> Option.defaultValue recorded.Unmeasured)
        |> List.sortWith (fun (a, costA) (b, costB) ->
            match compare costB costA with
            | 0 -> String.CompareOrdinal(a, b)
            | c -> c)
        |> List.iter (fun (key, cost) ->
            let lightest = Seq.init count id |> Seq.minBy (fun i -> loads[i])
            loads[lightest] <- loads[lightest] + cost
            shards[lightest] <- key :: shards[lightest])

        shards |> Array.map List.rev |> List.ofArray

    /// What is wrong with `shards` as a division of `registered`: a list in no
    /// shard, a list in two, a shard holding a list nothing registers. Empty
    /// when every registered list is in exactly one.
    let coverage (registered: string list) (shards: string list list) : string list =
        let holders =
            shards
            |> List.mapi (fun i keys -> keys |> List.map (fun k -> k, i + 1))
            |> List.concat
            |> List.groupBy fst
            |> List.map (fun (k, held) -> k, held |> List.map snd)
            |> Map.ofList

        let known = set registered

        [
            for key in registered do
                match Map.tryFind key holders with
                | None -> sprintf "`%s` is in no shard" key
                | Some [ _ ] -> ()
                | Some several -> sprintf "`%s` is in shards %s" key (several |> List.map string |> String.concat ", ")

            for KeyValue(key, held) in holders do
                if not (known.Contains key) then
                    sprintf "shard %d ran `%s`, which the pack does not register" held.Head key
        ]

    /// What one shard says of its run.
    type Account = {
        Shard: Shard
        /// Every list the pack registers, whichever shard runs it.
        Registered: string list
        /// The lists this shard was given.
        Held: string list
        /// The cases this shard ran.
        Cases: int
        /// The cases one unsharded process would have run in this lane.
        Whole: int
    }

    let renderAccount (account: Account) : string =
        Text.Json.JsonSerializer.Serialize(
            dict [
                "shard", [| render account.Shard |]
                "registered", Array.ofList account.Registered
                "held", Array.ofList account.Held
                "cases", [| string account.Cases |]
                "whole", [| string account.Whole |]
            ]
        )

    let parseAccount (text: string) : Result<Account, string> =
        try
            let fields =
                Text.Json.JsonSerializer.Deserialize<Collections.Generic.Dictionary<string, string[]>> text

            let one (name: string) = Array.head fields[name]

            match parse (one "shard") with
            | Ok(Some shard) ->
                Ok {
                    Shard = shard
                    Registered = List.ofArray fields["registered"]
                    Held = List.ofArray fields["held"]
                    Cases = int (one "cases")
                    Whole = int (one "whole")
                }
            | Ok None -> Error "a shard's account names no shard"
            | Error why -> Error why
        with ex ->
            Error(sprintf "a shard's account could not be read: %s" ex.Message)

    /// What is wrong with the accounts of a pack run as `count` shards: a shard
    /// missing or reported twice, shards that registered different lists, a
    /// list in no shard or in two, and shards that together ran another number
    /// of cases than the whole pack holds.
    let accountFindings (count: int) (accounts: Account list) : string list =
        let ordered = accounts |> List.sortBy _.Shard.Index
        let wanted = [ for i in 1..count -> { Index = i; Count = count } ]

        if (ordered |> List.map _.Shard) <> wanted then
            [
                sprintf
                    "the shards that reported are %s; expected %s"
                    (ordered |> List.map (_.Shard >> render) |> String.concat ", ")
                    (wanted |> List.map render |> String.concat ", ")
            ]
        else
            let first = ordered.Head

            [
                for a in ordered.Tail do
                    if a.Registered <> first.Registered || a.Whole <> first.Whole then
                        sprintf "shard %s registers other lists than shard %s" (render a.Shard) (render first.Shard)

                yield! coverage first.Registered (ordered |> List.map _.Held)

                let ran = ordered |> List.sumBy _.Cases

                if ran <> first.Whole then
                    sprintf "the shards ran %d case(s) and the whole pack holds %d" ran first.Whole
            ]

/// What `Select` computes: the affected lane's unit set over a
/// diff, by source, with the forcing paths that turn it into the full lane
/// and the leg decisions; and the manifest it writes in the shape of the
/// selected-lane gate record a gate runner can cite. Pure over the paths
/// and a file reader, so the Build pack decides every rule without git.
///
/// With a coverage map (`CoverageMap`, written by the `Coverage` target) the
/// derived source adds the lists whose recorded run executed a changed file;
/// without one every manifest says `map: none`. The Platform pack is
/// partitioned by server part, so the declared and diffed sources read every
/// family member's registration, and the graph source (`--source graph`)
/// selects whole packs by the project graph instead.
module Selection =

    open System.Text.RegularExpressions

    /// The residue pack of the Platform family: the umbrella's pack, which
    /// held every list before the partition.
    [<Literal>]
    let PlatformPack = "Platform"

    [<Literal>]
    let PlatformTestRoot = "src/ToolUp.Platform.Tests/"

    /// The residue's registration. Deliberately NOT a forcing path, nor is
    /// any family member's: every phase that adds a list touches one, and the
    /// registration guard runs in every lane.
    [<Literal>]
    let PlatformProgram = "src/ToolUp.Platform.Tests/Program.fs"

    /// The members of the Platform family among `packs` (row, project): the
    /// projects named `ToolUp.Platform.Tests` or `ToolUp.Platform.Tests.<Part>`,
    /// each with the `Program.fs` beside its project file that registers its
    /// lists.
    let familyOf (packs: (string * string) list) : (string * string) list =
        packs
        |> List.choose (fun (row, project) ->
            let p = project.Replace('\\', '/')
            let file = IO.Path.GetFileNameWithoutExtension p

            if
                file = "ToolUp.Platform.Tests"
                || file.StartsWith("ToolUp.Platform.Tests.", StringComparison.Ordinal)
            then
                Some(row, p.Substring(0, p.LastIndexOf '/' + 1) + "Program.fs")
            else
                None)

    /// The registration guard's own list. It is appended beside the
    /// registered lists rather than registered, so it runs in every lane
    /// without being named in a lists file.
    [<Literal>]
    let RegistrationGuard = "test-registration guard (Phase 722)"

    /// The Platform lists every selection keeps, by registered binding.
    let alwaysOnLists = [ "ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests" ]

    /// The rendered gate-reads record that declares narrower lanes, their
    /// covered path globs, and the units each lane runs.
    [<Literal>]
    let GateReadsFile = "gate-reads.json"

    /// One narrower lane entry from the rendered `gate-reads.json` record.
    type NarrowerLane = {
        Lane: string
        Covers: string list
        Units: string list
    }

    let private specCovers (spec: string) (path: string) : bool =
        let s = spec.Trim().Replace('\\', '/').Trim('/')
        let p = path.Trim().Replace('\\', '/').TrimStart('/')

        if s = "" || p = "" then
            false
        elif not (s.Contains "*") then
            p = s || p.StartsWith(s + "/", StringComparison.Ordinal)
        else
            let pattern =
                Regex.Escape(s).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*")

            Regex.IsMatch(p, "^" + pattern + "$")

    /// Parse the `lanes` array of a rendered `gate-reads.json` record.
    let narrowerLanesOfGateReads (text: string) : NarrowerLane list =
        use doc = Text.Json.JsonDocument.Parse text

        match doc.RootElement.TryGetProperty "lanes" with
        | true, arr when arr.ValueKind = Text.Json.JsonValueKind.Array -> [
            for item in arr.EnumerateArray() ->
                let strings (propName: string) =
                    match item.TryGetProperty propName with
                    | true, a when a.ValueKind = Text.Json.JsonValueKind.Array -> [
                        for x in a.EnumerateArray() -> x.GetString()
                      ]
                    | _ -> []

                {
                    Lane =
                        match item.TryGetProperty "lane" with
                        | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString()
                        | _ -> ""
                    Covers = strings "covers"
                    Units = strings "units"
                }
          ]
        | _ -> []

    /// Which source admitted a unit, in the selected-lane record's vocabulary.
    [<RequireQualifiedAccess>]
    type Source =
        | Declared
        | Diffed
        /// A list whose recorded run executed a changed file (the map).
        | Derived
        | Always
        /// A whole pack whose project closure meets the diff.
        | Graph
        /// A unit of a narrower lane whose declared covers match a changed path.
        | Lane

    let sourceName (source: Source) =
        match source with
        | Source.Declared -> "declared"
        | Source.Diffed -> "diffed"
        | Source.Derived -> "derived"
        | Source.Always -> "always"
        | Source.Graph -> "graph"
        | Source.Lane -> "lane"

    let private sourceOfName (raw: string) =
        match raw with
        | "declared" -> Some Source.Declared
        | "diffed" -> Some Source.Diffed
        | "derived" -> Some Source.Derived
        | "always" -> Some Source.Always
        | "graph" -> Some Source.Graph
        | "lane" -> Some Source.Lane
        | _ -> None

    type SelectedUnit = { Unit: string; Source: Source }

    /// A path rule that turns the selection into the full lane.
    type Rule = {
        Name: string
        Covers: string
        Matches: string -> bool
    }

    type Firing = { Rule: string; Path: string }

    /// One list a Platform-family pack runs: an entry of its `Program.fs`, as
    /// spelled there, or a list the pack discovers.
    type Registration = {
        /// The entry's head, e.g. `LocalFileStorageTests.tests`.
        Text: string
        /// The module as `Program.fs` spells it, or fully qualified when the
        /// list was discovered.
        ModuleRef: string
        Binding: string
        /// Called with arguments (a contract pack instantiated per
        /// implementation): a fresh value per call, so no binding names it.
        Applied: bool
    }

    /// What the graph source is given: each pack row with its project file,
    /// and the case count each pack's last recorded run reported.
    type GraphInputs = {
        PackProjects: (string * string) list
        Cases: Map<string, int>
    }

    /// What the graph source selected.
    type GraphSelection = {
        /// The packs whose project closure meets a changed path, with their
        /// last recorded case count.
        Selected: (string * int option) list
        /// The packs that run nothing: no changed path is in their closure and
        /// no declared or always-on unit names them.
        Skipped: (string * int option) list
        /// Changed paths no project owns: they select no pack.
        Unowned: string list
    }

    /// The coverage map a selection reads, with what `Select` measured of it.
    type MapInputs = {
        Map: CoverageMap.Map
        Digest: string
        /// Where it was read from, repository-relative.
        Path: string
        /// The selection head's commit time less the map tree's; `None` when
        /// the map's tree is not in the head's history.
        Age: TimeSpan option
        /// The Platform family's pack projects: their closure is everything
        /// the map's lists can reach.
        FamilyProjects: string list
    }

    /// The map as a manifest records it.
    type MapSummary = {
        Path: string
        Digest: string
        Tree: string
        AgeHours: int
        AgeDays: float option
        MaxAgeDays: int
    }

    /// What `Select` was asked.
    type Inputs = {
        Base: string option
        Head: string option
        /// Repository-relative, forward slashes.
        Paths: string list
        /// The declared units, one per line: `<pack>/<list>`, or a bare
        /// Platform list name.
        Declared: string list
        /// The VerifyAll pack names.
        Packs: string list
        /// The Platform family's members (row, its `Program.fs`); empty means
        /// the residue alone.
        Family: (string * string) list
        /// `Some` selects whole packs by the project graph (`--source graph`).
        Graph: GraphInputs option
        /// The coverage map, when one is read; the graph source ignores it.
        Map: MapInputs option
        /// A repository-relative path to its text, `None` when absent.
        Read: string -> string option
        /// The files under a repository-relative directory, for a pack whose
        /// project finds its sources by glob.
        Files: string -> string list
        ListsFile: string
        Command: string
    }

    /// The selection manifest.
    type Manifest = {
        Base: string option
        Head: string option
        Paths: string list
        /// A forcing path fired: the run is the full lane.
        Forced: bool
        Units: SelectedUnit list
        /// Declared Platform names `Select` could not match to a
        /// registration by binding (a label, or a typo). The pack resolves
        /// them by label at run time and is red on one matching nothing.
        UnresolvedDeclared: string list
        /// Derived lists the map names only by label (an entry applied to
        /// arguments): the pack resolves them, as it does a declared label.
        UnresolvedDerived: string list
        Skipped: string list
        Checked: (string * string) list
        Fired: Firing list
        ClientTierMoved: bool
        SamplesMoved: bool
        /// The graph source's selection, when it was the source asked for.
        Graph: GraphSelection option
        /// The coverage map the selection read; `None` is `map: none`.
        Map: MapSummary option
        /// What the lists file names (`*` aside).
        Lists: string list
        ListsFile: string
        Command: string
    }

    /// Repository-relative, forward slashes, no leading `./`.
    let normalise (path: string) =
        let p = path.Trim().Replace('\\', '/')

        if p.StartsWith("./", StringComparison.Ordinal) then
            p.Substring 2
        else
            p

    /// The files on disk under the repository-relative `dir` of the checkout at
    /// `root`, build output aside: what `Inputs.Files` is for a real tree.
    let filesUnder (root: string) (dir: string) : string list =
        let full = IO.Path.Combine(root, dir)

        if not (IO.Directory.Exists full) then
            []
        else
            IO.Directory.EnumerateFiles(full, "*", IO.SearchOption.AllDirectories)
            |> Seq.map (fun f -> IO.Path.GetRelativePath(root, f) |> normalise)
            |> Seq.filter (fun f -> not (f.Contains "/bin/" || f.Contains "/obj/"))
            |> Seq.toList

    let private under (prefix: string) (path: string) =
        path.StartsWith(prefix, StringComparison.Ordinal)

    let private ext (path: string) =
        IO.Path.GetExtension(path).ToLowerInvariant()

    let private fileName (path: string) = IO.Path.GetFileName(path)

    /// The forcing paths, each a named rule so the manifest can say which
    /// fired. Each is pinned in both directions in `AffectedLaneTests`.
    let forcingRules: Rule list = [
        {
            Name = "msbuild-import"
            Covers = "any *.props or *.targets — an MSBuild import reaches every project"
            Matches = fun p -> ext p = ".props" || ext p = ".targets"
        }
        {
            Name = "solution"
            Covers = "a solution file (*.sln, *.slnx)"
            Matches = fun p -> ext p = ".sln" || ext p = ".slnx"
        }
        {
            Name = "build-script"
            Covers = "Build.fs, Build.fsproj and the repo-root sources the build script compiles, verify.ps1"
            Matches =
                fun p ->
                    not (p.Contains "/")
                    && (List.contains (ext p) [ ".fs"; ".fsx"; ".fsproj" ] || p = "verify.ps1")
        }
        {
            Name = "toolchain"
            Covers = "global.json, nuget.config"
            Matches =
                fun p ->
                    let f = (fileName p).ToLowerInvariant()
                    f = "global.json" || f = "nuget.config"
        }
        {
            Name = "composition-root"
            Covers = "the server composition root: ToolUp.Platform.Server's Compose/, ServerApp.fs, SDK.Server.fs"
            Matches =
                fun p ->
                    under "src/ToolUp.Platform.Server/Server/Compose/" p
                    || p = "src/ToolUp.Platform.Server/Server/ServerApp.fs"
                    || p = "src/ToolUp.Platform.Server/Server/SDK.Server.fs"
        }
        {
            Name = "server-client-config"
            Covers = "ServerConfig (SDK.Shared.fs, Shared/Config/) and ClientConfig (SDK.ClientTypes.fs)"
            Matches =
                fun p ->
                    p = "src/ToolUp.Platform.Core/Shared/SDK.Shared.fs"
                    || under "src/ToolUp.Platform.Core/Shared/Config/" p
                    || p = "src/ToolUp.Platform.Client/Client/SDK.ClientTypes.fs"
        }
        {
            Name = "module-registry"
            Covers = "the DI and module registries: a module's *Compose.fs, the client's RegisteredModules.fs"
            Matches =
                fun p ->
                    (under "src/" p && (fileName p).EndsWith("Compose.fs", StringComparison.Ordinal))
                    || p = "src/ToolUp.Platform.Client/Client/RegisteredModules.fs"
        }
        {
            Name = "test-support"
            Covers =
                "the test support tree: the Platform pack's Support/, ToolUp.Platform.Testing, a non-source file in the Platform pack"
            Matches =
                fun p ->
                    under (PlatformTestRoot + "Support/") p
                    || under "src/ToolUp.Platform.Testing/" p
                    || (under PlatformTestRoot p && ext p <> ".fs" && ext p <> ".fsproj")
        }
        {
            Name = "test-project"
            Covers = "a test project file (*.Tests.fsproj)"
            Matches = fun p -> ext p = ".fsproj" && (fileName p).Contains ".Tests"
        }
    ]

    /// Not a path rule: a Platform test file whose lists cannot be named.
    [<Literal>]
    let UnpinnedRule = "unpinned-test-source"

    let private unpinnedCovers =
        "a Platform test file whose lists cannot be named — registered only through an applied (argument-taking) entry, or defining no registered list (a helper other lists share)"

    /// The rules a selection that reads a coverage map adds, none of them a
    /// path pattern: each asks the map or the file.
    [<Literal>]
    let StaleMapRule = "stale-map"

    [<Literal>]
    let UnmappedRule = "unmapped-path"

    [<Literal>]
    let InlineRule = "inline-definition"

    let private mapRules = [
        StaleMapRule,
        "a coverage map older than its bound, recorded over a tree not in the head's history, or missing a Platform-family pack"
        UnmappedRule,
        "a changed path the Platform family's projects compile or hold that no recorded run executed (a new file, a project file, a resource, a file of only literals)"
        InlineRule,
        "a changed source in the Platform family's projects that defines an F# inline member, whose body the compiler copies into callers no run attributes to it"
    ]

    let private inlineDefinition =
        Regex(
            @"^\s*(?:static\s+)?(?:let|member|override|default)\s+(?:rec\s+)?(?:private\s+|internal\s+|public\s+)?inline\b",
            RegexOptions.Multiline
        )

    /// Does `text` define an F# `inline` member?
    let definesInline (text: string) = inlineDefinition.IsMatch text

    /// A path in a test project: its own pack runs it, or the family's
    /// diffed source and the test rules answer for it.
    let private inTestProject (path: string) =
        path.Split('/')
        |> Array.exists (fun seg -> seg.EndsWith(".Tests", StringComparison.Ordinal) || seg.Contains ".Tests.")

    let private projectSuffixesWithNoClientTier = [
        ".Server"
        ".Benchmarks"
        ".Build"
        ".Analyzers"
        ".Generator"
        ".Cli"
    ]

    /// Could this path change what Fable compiles? Conservative in the
    /// direction that costs minutes: anything under `samples/`, and any
    /// `src/` project not named as server-, build- or .NET-test-only.
    let clientTier (path: string) =
        if ext path = ".md" then
            false
        elif under "samples/" path then
            true
        elif under "src/" path then
            let project = path.Split('/')[1]
            let tests = project.EndsWith(".Tests", StringComparison.Ordinal)
            let fableTests = tests && (project.Contains "Fable" || project.Contains "Client")

            let serverOnly =
                projectSuffixesWithNoClientTier
                |> List.exists (fun s -> project.EndsWith(s, StringComparison.Ordinal))

            not ((tests && not fableTests) || serverOnly)
        else
            false

    /// Could this path change whether any sample builds or runs? Conservative:
    /// anything under `samples/`, `sample-exclusions.json`, `SampleGate.fs`,
    /// any public-API baseline (`api-baselines/*.approved.txt`), or any
    /// client-tier path (which Fable samples also transpile).
    let samples (path: string) =
        under "samples/" path
        || path = "sample-exclusions.json"
        || path = "SampleGate.fs"
        || (under "api-baselines/" path
            && path.EndsWith(".approved.txt", StringComparison.Ordinal))
        || clientTier path

    let private stripComment (line: string) =
        match line.IndexOf("//", StringComparison.Ordinal) with
        | -1 -> line
        | i -> line.Substring(0, i)

    let private indentOf (line: string) = line.Length - line.TrimStart().Length

    let private startsWith (prefix: string) (s: string) =
        s.StartsWith(prefix, StringComparison.Ordinal)

    let private entryHead =
        Regex(@"^\s*([A-Z][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_']*)+)\s*(.*)$")

    let private inlineList =
        Regex(@"\btestList\s+""[^""]*""\s*\[\s*([^\[\]]+?)\s*\]\s*\)?$")

    /// The entries of `let private registeredTests = testList … [ … ]` in
    /// the pack's `Program.fs`, at the item level of each list (an entry
    /// inside a nested `testList` counts; an argument line does not).
    let registrations (programText: string) : Registration list =
        match programText.IndexOf("let private registeredTests", StringComparison.Ordinal) with
        | -1 -> []
        | start ->
            let rest = programText.Substring start

            let stop =
                match rest.IndexOf("\nlet ", 1, StringComparison.Ordinal) with
                | -1 -> rest.Length
                | i -> i

            let lines =
                rest.Substring(0, stop).Split('\n')
                |> Array.map (fun l -> (stripComment l).TrimEnd('\r', ' ', '\t'))

            let continues i ind =
                match lines |> Array.skip (i + 1) |> Array.tryFind (fun l -> l.Trim() <> "") with
                | Some n -> indentOf n > ind && not (startsWith "]" (n.Trim()))
                | None -> false

            let found = ResizeArray<Registration>()
            // The item indent of each open list, innermost first.
            let mutable openLists: int list = []
            let mutable pending = false

            for i in 0 .. lines.Length - 1 do
                let line = lines[i]
                let t = line.Trim()

                if t <> "" then
                    let ind = indentOf line
                    let closesEmpty = pending && startsWith "]" t

                    if pending && not closesEmpty then
                        openLists <- ind :: openLists

                    pending <- false

                    if startsWith "]" t then
                        if not closesEmpty && not openLists.IsEmpty then
                            openLists <- List.tail openLists
                    else
                        match openLists with
                        | itemIndent :: _ when ind = itemIndent ->
                            let m = entryHead.Match line

                            if m.Success then
                                let text = m.Groups[1].Value
                                let dot = text.LastIndexOf '.'

                                found.Add {
                                    Text = text
                                    ModuleRef = text.Substring(0, dot)
                                    Binding = text.Substring(dot + 1)
                                    Applied = m.Groups[2].Value <> "" || continues i ind
                                }
                        | _ -> ()

                    if t.EndsWith("[", StringComparison.Ordinal) then
                        pending <- true
                    else
                        // A list the formatter kept on one line: `testList "…" [ A.b; C.d ]`.
                        let inline' = inlineList.Match t

                        if inline'.Success then
                            for item in inline'.Groups[1].Value.Split(';') do
                                let m = entryHead.Match item

                                if m.Success && m.Groups[2].Value = "" then
                                    let text = m.Groups[1].Value
                                    let dot = text.LastIndexOf '.'

                                    found.Add {
                                        Text = text
                                        ModuleRef = text.Substring(0, dot)
                                        Binding = text.Substring(dot + 1)
                                        Applied = false
                                    }

            List.ofSeq found

    let private topModule = Regex(@"^module\s+(?:rec\s+)?([A-Za-z_][\w.]*)\s*$")

    let private namespaceDecl = Regex(@"^namespace\s+(?:rec\s+)?([A-Za-z_][\w.]*)\s*$")

    let private nestedModule =
        Regex(@"^(\s*)module\s+(?:rec\s+)?(?:(?:private|internal|public)\s+)?([A-Za-z_]\w*)\s*=")

    /// The fully-qualified modules a source file defines.
    let modulesDefinedIn (text: string) : string list =
        let found = ResizeArray<string>()
        let mutable outer: string option = None
        let mutable nested: (int * string) list = []

        for raw in text.Split('\n') do
            let line = raw.TrimEnd('\r')
            let top = topModule.Match line
            let ns = namespaceDecl.Match line
            let inner = nestedModule.Match line

            if top.Success then
                outer <- Some top.Groups[1].Value
                nested <- []
                found.Add top.Groups[1].Value
            elif ns.Success then
                outer <- Some ns.Groups[1].Value
                nested <- []
            elif inner.Success then
                let ind = inner.Groups[1].Value.Length
                nested <- nested |> List.filter (fun (i, _) -> i < ind)

                let parent =
                    match nested with
                    | (_, q) :: _ -> Some q
                    | [] -> outer

                let q =
                    match parent with
                    | Some p -> p + "." + inner.Groups[2].Value
                    | None -> inner.Groups[2].Value

                nested <- (ind, q) :: nested
                found.Add q

        List.ofSeq found

    // ─── The graph source ───────────────────────────────────────────────

    /// A project file as the graph source reads it: the files its items
    /// name, the sources its `Compile` globs reach, the directories its other
    /// wildcard items cover, and the project files it references.
    /// Repository-relative, forward slashes.
    type ProjectFile = {
        Path: string
        /// The project file's directory, with a trailing `/`.
        Dir: string
        Items: Set<string>
        /// The `Compile` items that are globs.
        CompileGlobs: string list
        /// What the globs leave out: the `Exclude` and `Remove` patterns, and
        /// the files named by a project whose text this one reads (the
        /// Platform pack leaves out what a part pack names).
        CompileLeftOut: string list
        ItemDirs: string list
        References: string list
    }

    let private itemPattern =
        Regex(@"<(Compile|None|Content|EmbeddedResource|ProjectReference)\b[^>]*?\bInclude=""([^""]+)""")

    let private leftOutPattern =
        Regex(@"<Compile\b[^>]*?\b(?:Exclude|Remove)=""([^""]+)""")

    let private readProjectPattern =
        Regex(@"ReadAllText\('\$\(MSBuildThisFileDirectory\)([^']+proj)'\)")

    /// Does the MSBuild glob `pattern` match `path`?
    let private globMatches (pattern: string) (path: string) =
        if not (pattern.Contains '*') then
            pattern = path
        else
            let body =
                Regex.Escape(pattern).Replace(@"\*\*/", "\u0001").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*")

            Regex.IsMatch(path, "^" + body.Replace("\u0001", "(?:.*/)?") + "$")

    /// `relative` resolved against the repository-relative directory `dir`
    /// (`..` and `.` segments folded).
    let resolvePath (dir: string) (relative: string) : string =
        let stack = Collections.Generic.List<string>()

        for part in (dir + relative.Replace('\\', '/')).Split('/') do
            match part with
            | ""
            | "." -> ()
            | ".." ->
                if stack.Count > 0 then
                    stack.RemoveAt(stack.Count - 1)
            | s -> stack.Add s

        String.Join("/", stack)

    /// The project file at `path`, `None` when it cannot be read. An item
    /// spelled with an MSBuild property is not followed: the forcing rules
    /// cover the imports that define one.
    let rec projectFile (read: string -> string option) (path: string) : ProjectFile option =
        read path
        |> Option.map (fun text ->
            let dir =
                match path.LastIndexOf '/' with
                | -1 -> ""
                | i -> path.Substring(0, i + 1)

            let items = [
                for m in itemPattern.Matches text do
                    for value in m.Groups[2].Value.Split(';') do
                        if value <> "" && not (value.Contains "$(") then
                            yield m.Groups[1].Value, value
            ]

            let isWild (s: string) = s.Contains "*" || s.Contains "%("
            let files = items |> List.filter (fun (kind, _) -> kind <> "ProjectReference")

            let wildCompile, wildOther =
                files |> List.filter (snd >> isWild) |> List.partition (fst >> (=) "Compile")

            {
                Path = path
                Dir = dir
                Items =
                    files
                    |> List.filter (snd >> isWild >> not)
                    |> List.map (snd >> resolvePath dir)
                    |> set
                CompileGlobs = wildCompile |> List.map (snd >> resolvePath dir)
                CompileLeftOut = [
                    for m in leftOutPattern.Matches text do
                        for value in m.Groups[1].Value.Split(';') do
                            if value <> "" && not (value.Contains "@(" || value.Contains "$(") then
                                yield resolvePath dir value
                    for m in readProjectPattern.Matches text do
                        match projectFile read (resolvePath dir m.Groups[1].Value) with
                        | Some other -> yield! other.Items
                        | None -> ()
                ]
                ItemDirs =
                    wildOther
                    |> List.map (fun (_, glob) ->
                        let g = glob.Replace('\\', '/')
                        let first = g.IndexOfAny [| '*'; '%' |]
                        let cut = g.LastIndexOf('/', first)
                        let baseDir = if cut < 0 then "" else g.Substring(0, cut + 1)
                        (resolvePath dir baseDir).TrimEnd('/') + "/")
                References =
                    items
                    |> List.filter (fun (kind, _) -> kind = "ProjectReference")
                    |> List.map (snd >> resolvePath dir)
            })

    /// Does `project` compile or hold `path`, by naming it or by a `Compile`
    /// glob that reaches it?
    let private holds (project: ProjectFile) (path: string) =
        project.Items.Contains path
        || (project.CompileGlobs |> List.exists (fun g -> globMatches g path)
            && not (project.CompileLeftOut |> List.exists (fun g -> globMatches g path)))

    /// The F# sources `project` compiles: those it names and those its globs
    /// reach among `files` (the files under a repository-relative directory).
    let sourcesOf (files: string -> string list) (project: ProjectFile) : string list =
        let named = project.Items |> Set.toList

        let globbed =
            if project.CompileGlobs.IsEmpty then
                []
            else
                files project.Dir |> List.filter (holds project)

        named @ globbed |> List.filter (fun f -> ext f = ".fs") |> List.distinct

    // ─── The lists a pack discovers ─────────────────────────────────────

    /// The call that makes a pack find its own lists, in its `Program.fs`.
    [<Literal>]
    let DiscoveryCall = "PackEntry.withDiscovered"

    let private elsewherePattern =
        Regex(@"Module\s*=\s*""([^""]+)""\s*;?\s*Pack\s*=\s*""([^""]+)""")

    /// The modules a discovering pack compiles whose lists another pack runs,
    /// each with that pack's row, as its `Program.fs` declares them.
    let listsRunElsewhere (programText: string) : (string * string) list = [
        for m in elsewherePattern.Matches programText -> m.Groups[1].Value, m.Groups[2].Value
    ]

    let private topBinding =
        Regex(@"^(?:\[<Tests>\]\s*)?let\s+([a-z]\w*)\s*(?::\s*([\w.]+)\s*)?=\s*(.*)$")

    let private testExpression =
        Regex(
            @"^(?:Expecto\.(?:Tests\.)?)?(?:[pf]?testList|[pf]?testCase|testSequenced)\w*\b|^[A-Z][\w.]*\.\w*[tT]ests\b"
        )

    let private stringLiteral = Regex(@"""(?:[^""\\]|\\.)*""")

    /// The source's lines with string contents and `//` comments removed.
    let private codeLines (text: string) =
        text.Split('\n')
        |> Array.map (fun l -> (stringLiteral.Replace(l, "\"\"") |> stripComment).TrimEnd())

    let private qualifiedName = Regex(@"\b([A-Z]\w*\.[a-z]\w*)\b")

    /// The test lists a source binds at the top level of its module, as the
    /// pack's discovery sees them: public, without parameters, and part of no
    /// other list in the file. F# infers a binding's type and text does not
    /// show it, so a binding is taken for a list by its annotation (`: Test`),
    /// its `[<Tests>]` attribute, the expression it starts with, or a name
    /// ending in `tests`. The pack itself is red when this reading and its
    /// discovery differ, so a list this misses gets an annotation.
    let testBindings (text: string) : string list =
        let lines = codeLines text

        let nextCode i =
            lines
            |> Array.skip (i + 1)
            |> Array.tryFind (fun l -> l.Trim() <> "")
            |> Option.map _.Trim()
            |> Option.defaultValue ""

        let attributed i =
            startsWith "[<Tests>]" lines[i]
            || (i > 0 && (lines[i - 1].Trim() = "[<Tests>]"))

        let found = [
            for i in 0 .. lines.Length - 1 do
                let m = topBinding.Match lines[i]

                if m.Success then
                    let name, annotation = m.Groups[1].Value, m.Groups[2].Value

                    let expression =
                        if m.Groups[3].Value = "" then
                            nextCode i
                        else
                            m.Groups[3].Value

                    if
                        annotation = "Test"
                        || annotation = "Expecto.Test"
                        || (annotation = ""
                            && (attributed i
                                || testExpression.IsMatch expression
                                || name.EndsWith("tests", StringComparison.OrdinalIgnoreCase)))
                    then
                        yield i, name
        ]

        found
        |> List.filter (fun (i, name) ->
            let used = Regex(@"(?<![\w.])" + Regex.Escape name + @"\b(?!\s*[:=])")

            not (lines |> Array.indexed |> Array.exists (fun (j, l) -> j <> i && used.IsMatch l)))
        |> List.map snd

    /// The lists the pack whose `Program.fs` is `program` finds for itself: those
    /// of the sources its project compiles, less what `Program.fs` names or
    /// leaves to another pack and what another source builds its own list from. Empty when the pack does not discover. `files`
    /// lists the files under a repository-relative directory.
    let discoveredRegistrations
        (read: string -> string option)
        (files: string -> string list)
        (program: string)
        : Registration list =
        let text = read program |> Option.defaultValue ""

        if not (text.Contains DiscoveryCall) then
            []
        else
            let dir = program.Substring(0, program.LastIndexOf '/' + 1)
            let project = dir + fileName (dir.TrimEnd '/') + ".fsproj"

            let sources =
                projectFile read project
                |> Option.map (sourcesOf files)
                |> Option.defaultValue []
                |> List.filter ((<>) program)

            let elsewhere = listsRunElsewhere text |> List.map fst |> set
            let named = registrations text |> List.filter (_.Applied >> not)

            let isNamed (qualified: string) =
                named
                |> List.exists (fun r ->
                    qualified = r.Text || qualified.EndsWith("." + r.Text, StringComparison.Ordinal))

            let texts = sources |> List.map (fun f -> f, read f |> Option.defaultValue "")

            // `Module.binding` as code spells it, with the files that do.
            let usedIn =
                [
                    for file, text in texts do
                        for line in codeLines text do
                            for m in qualifiedName.Matches line -> m.Groups[1].Value, file
                ]
                |> List.groupBy fst
                |> List.map (fun (name, files) -> name, files |> List.map snd |> set)
                |> Map.ofList

            let usedElsewhere (file: string) (name: string) =
                usedIn.TryFind name
                |> Option.exists (fun files -> not (Set.isEmpty (Set.remove file files)))

            [
                for file, text in texts do
                    match modulesDefinedIn text with
                    | m :: _ when not (elsewhere.Contains m) ->
                        for binding in testBindings text do
                            let name = m.Substring(m.LastIndexOf '.' + 1) + "." + binding

                            if not (isNamed (m + "." + binding) || usedElsewhere file name) then
                                yield {
                                    Text = name
                                    ModuleRef = m
                                    Binding = binding
                                    Applied = false
                                }
                    | _ -> ()
            ]
            |> List.sortBy (fun r -> r.ModuleRef, r.Binding)

    /// Every list the pack whose `Program.fs` is `program` runs: its entries,
    /// then what it discovers.
    let packRegistrations
        (read: string -> string option)
        (files: string -> string list)
        (program: string)
        : Registration list =
        registrations (read program |> Option.defaultValue "")
        @ discoveredRegistrations read files program

    /// Every project reachable from `roots` through project references.
    let projectGraph (read: string -> string option) (roots: string list) : Map<string, ProjectFile> =
        let rec walk (seen: Map<string, ProjectFile>) (pending: string list) =
            match pending with
            | [] -> seen
            | p :: rest when seen.ContainsKey p -> walk seen rest
            | p :: rest ->
                match projectFile read p with
                | Some f -> walk (Map.add p f seen) (f.References @ rest)
                | None -> walk seen rest

        walk Map.empty roots

    /// `project` and every project it reaches through references.
    let closureOf (graph: Map<string, ProjectFile>) (project: string) : Set<string> =
        let rec walk (seen: Set<string>) (pending: string list) =
            match pending with
            | [] -> seen
            | p :: rest when seen.Contains p -> walk seen rest
            | p :: rest ->
                let refs =
                    match graph.TryFind p with
                    | Some f -> f.References
                    | None -> []

                walk (Set.add p seen) (refs @ rest)

        walk Set.empty [ project ]

    /// The projects a changed path belongs to: those that compile or name it;
    /// failing that, those whose other wildcard items cover it; failing that, the
    /// project whose directory holds it most closely. A source compiled from
    /// another project's directory (a server part's file under the umbrella's
    /// folder, a test file a part's pack compiles from the residue's) is the
    /// compiling project's, not the folder's.
    let ownersOf (graph: Map<string, ProjectFile>) (path: string) : Set<string> =
        let files = graph |> Map.toList |> List.map snd

        match files |> List.filter (fun f -> holds f path) with
        | _ :: _ as named -> named |> List.map _.Path |> set
        | [] ->
            match
                files
                |> List.filter (fun f -> f.ItemDirs |> List.exists (fun d -> under d path))
            with
            | _ :: _ as covered -> covered |> List.map _.Path |> set
            | [] ->
                files
                |> List.filter (fun f -> f.Dir <> "" && under f.Dir path)
                |> List.sortByDescending _.Dir.Length
                |> List.tryHead
                |> Option.map (fun f -> Set.singleton f.Path)
                |> Option.defaultValue Set.empty

    /// The forcing rules the project graph cannot see past: an import, a
    /// solution, the build script, the toolchain. The graph source applies
    /// only these; every other rule is a path the graph already places.
    let graphBlindRules =
        set [ "msbuild-import"; "solution"; "build-script"; "toolchain" ]

    /// The selection over `inputs`.
    let select (inputs: Inputs) : Manifest =
        let paths =
            inputs.Paths |> List.map normalise |> List.filter ((<>) "") |> List.distinct

        let family =
            if inputs.Family.IsEmpty then
                [ PlatformPack, PlatformProgram ]
            else
                inputs.Family

        let familyRows = family |> List.map fst |> set
        let familyPrograms = family |> List.map snd |> set

        // Every family member's registration, each entry with its row.
        let regs =
            family
            |> List.collect (fun (row, program) ->
                packRegistrations inputs.Read inputs.Files program |> List.map (fun r -> row, r))

        let unitOf (row: string) (name: string) = row + "/" + name

        // The lists-file spelling: the residue's names unqualified, as before
        // the partition; every other member's `<row>/<name>`.
        let listOf (row: string) (name: string) =
            if row = PlatformPack then name else row + "/" + name

        let definedBy (q: string) (r: Registration) =
            q = r.ModuleRef || q.EndsWith("." + r.ModuleRef, StringComparison.Ordinal)

        // A name given as a registered binding: the full name, or the
        // spelling `Program.fs` uses; a discovered list by any qualification
        // of its module.
        let matchesBinding (name: string) (r: Registration) =
            let full = r.ModuleRef + "." + r.Binding

            not r.Applied
            && (name = full
                || name.EndsWith("." + full, StringComparison.Ordinal)
                || (name.Contains '.' && full.EndsWith("." + name, StringComparison.Ordinal)))

        let byBinding (name: string) =
            regs |> List.filter (snd >> matchesBinding name)

        let byBindingIn (row: string) (name: string) =
            regs |> List.filter (fun (r, reg) -> r = row && matchesBinding name reg)

        let testSources =
            paths
            |> List.filter (fun p ->
                under PlatformTestRoot p
                && ext p = ".fs"
                && not (familyPrograms.Contains p)
                && not (under (PlatformTestRoot + "Support/") p))

        let diffed, unpinned =
            testSources
            |> List.fold
                (fun (hits, unpinned) p ->
                    match inputs.Read p with
                    // Deleted: its lists left the registration with it.
                    | None -> hits, unpinned
                    | Some text ->
                        let modules = modulesDefinedIn text

                        let matched =
                            regs
                            |> List.choose (fun (row, r) ->
                                modules
                                |> List.tryFind (fun q -> definedBy q r)
                                |> Option.map (fun q -> (row, r), q))

                        if matched.IsEmpty || matched |> List.exists (fun ((_, r), _) -> r.Applied) then
                            hits, unpinned @ [ p ]
                        else
                            hits @ matched, unpinned)
                ([], [])

        let graphMode = inputs.Graph.IsSome

        // The coverage map, which the graph source does not read.
        let map = if graphMode then None else inputs.Map

        // Per family pack in the map: its start-up set and each list's files.
        let mapped =
            map
            |> Option.map (fun mi ->
                mi.Map.Packs
                |> List.filter (fun p -> familyRows.Contains p.Row)
                |> List.map (fun p -> p.Row, set p.Startup, p.Lists |> List.map (fun l -> l, set l.Files)))
            |> Option.defaultValue []

        let seen =
            map
            |> Option.map (fun mi -> CoverageMap.seen mi.Map)
            |> Option.defaultValue Set.empty

        // What the family's projects compile or hold: a path outside it is one
        // no family list can execute.
        let reachable =
            match map with
            | None -> fun (_: string) -> false
            | Some mi ->
                let graph = projectGraph inputs.Read mi.FamilyProjects
                fun (p: string) -> not (Set.isEmpty (ownersOf graph p))

        let fired = [
            for p in paths do
                for rule in forcingRules do
                    if rule.Matches p && (not graphMode || graphBlindRules.Contains rule.Name) then
                        yield { Rule = rule.Name; Path = p }
            if not graphMode then
                for p in unpinned do
                    // A shared helper the map saw is derived, not forced.
                    if not (seen.Contains p) then
                        yield { Rule = UnpinnedRule; Path = p }
            match map with
            | None -> ()
            | Some mi ->
                let tooOld =
                    match mi.Age with
                    | Some age -> age.TotalDays > float mi.Map.MaxAgeDays
                    | None -> true

                let missing =
                    familyRows
                    |> Set.exists (fun row -> not (mi.Map.Packs |> List.exists (fun p -> p.Row = row)))

                if tooOld || missing then
                    yield { Rule = StaleMapRule; Path = mi.Path }

                for p in paths do
                    if reachable p && ext p <> ".md" then
                        // A residue test source is the diffed source's, and a
                        // path a rule above names has fired already.
                        if
                            not (seen.Contains p)
                            && not (forcingRules |> List.exists (fun r -> r.Matches p))
                            && not (familyPrograms.Contains p)
                            && not (List.contains p testSources)
                        then
                            yield { Rule = UnmappedRule; Path = p }

                        if ext p = ".fs" && not (inTestProject p) then
                            match inputs.Read p with
                            | Some text when definesInline text -> yield { Rule = InlineRule; Path = p }
                            | _ -> ()
        ]

        // The derived source: each family list whose recorded run executed a
        // changed path, and the whole pack when its start-up did. A test
        // source the start-up executed is the exception: every test file of
        // a pack is initialised at start-up, so it keeps the lists whose run
        // executed it (its own cases run in its own closures), and the whole
        // pack only when no list's run did.
        let derived =
            [
                for p in paths do
                    for row, startup, lists in mapped do
                        let ran = [
                            for l, files in lists do
                                if files.Contains p then
                                    yield row, (l.Binding |> Option.defaultValue l.Label)
                        ]

                        if startup.Contains p && (ran.IsEmpty || not (inTestProject p)) then
                            yield row, Lists.Everything
                        else
                            yield! ran
            ]
            |> List.distinct

        // A derived binding the registration no longer spells (a module
        // compiled with a `Module` suffix, a renamed binding) is kept by its
        // label, which the pack resolves and is red on when it names nothing.
        let derivedNamed =
            let labelOf (row: string) (name: string) =
                mapped
                |> List.tryPick (fun (r, _, lists) ->
                    if r = row then
                        lists
                        |> List.tryPick (fun (l, _) -> if l.Binding = Some name then Some l.Label else None)
                    else
                        None)

            let unsuffixed (b: string) =
                Regex.Replace(b, @"Module\.([^.]+)$", ".$1")

            derived
            |> List.map (fun (row, name) ->
                if name = Lists.Everything then
                    row, name, true
                elif not (byBindingIn row name).IsEmpty then
                    row, name, true
                elif not (byBindingIn row (unsuffixed name)).IsEmpty then
                    row, unsuffixed name, true
                else
                    row, (labelOf row name |> Option.defaultValue name), false)

        let packs = set inputs.Packs

        let declared =
            inputs.Declared
            |> List.map (fun d -> d.Trim())
            |> List.filter (fun d -> d <> "" && not (startsWith "#" d))
            |> List.distinct

        // `<pack>/<name>` names its pack; an unqualified name is the family
        // member that registers it, or the residue, which resolves a label.
        let split (d: string) =
            match d.IndexOf '/' with
            | i when
                i > 0
                && (packs.Contains(d.Substring(0, i)) || familyRows.Contains(d.Substring(0, i)))
                ->
                d.Substring(0, i), d.Substring(i + 1)
            | _ ->
                match byBinding d |> List.map fst |> List.distinct with
                | [ row ] -> row, d
                | _ -> PlatformPack, d

        let familyDeclared =
            declared
            |> List.choose (fun d ->
                match split d with
                | row, name when familyRows.Contains row -> Some(row, name)
                | _ -> None)

        // Narrower lanes declared in the rendered gate-reads record: when any
        // changed path matches a lane's covers, every unit that lane runs is
        // added under `Source.Lane`, read from that one rendered list.
        let narrowerLanes =
            match inputs.Read GateReadsFile with
            | Some text -> narrowerLanesOfGateReads text
            | None -> []

        let triggeredLaneUnits =
            [
                for lane in narrowerLanes do
                    if
                        paths
                        |> List.exists (fun p -> lane.Covers |> List.exists (fun c -> specCovers c p))
                    then
                        yield! lane.Units
            ]
            |> List.distinct

        let laneFamilyLists, laneWholeFamilyPacks, laneUnits, lanePacks =
            let familyLists = ResizeArray<string * string>()
            let wholeFamilyPacks = ResizeArray<string>()
            let units = ResizeArray<string>()
            let namedPacks = ResizeArray<string>()

            for u in triggeredLaneUnits do
                match u.IndexOf '/' with
                | i when i > 0 ->
                    let row = u.Substring(0, i)
                    let name = u.Substring(i + 1)
                    units.Add(unitOf row name)
                    namedPacks.Add row

                    if familyRows.Contains row then
                        familyLists.Add(row, name)
                | _ when familyRows.Contains u ->
                    units.Add(u + "/*")
                    wholeFamilyPacks.Add u
                    namedPacks.Add u
                | _ when packs.Contains u ->
                    units.Add(u + "/*")
                    namedPacks.Add u
                | _ -> units.Add("leg/" + u)

            List.ofSeq familyLists, List.ofSeq wholeFamilyPacks, List.ofSeq units, List.ofSeq namedPacks

        // The always-on lists, each in the member that registers it.
        let alwaysOn =
            alwaysOnLists
            |> List.map (fun b ->
                match byBinding b |> List.map fst |> List.distinct with
                | [ row ] -> row, b
                | _ -> PlatformPack, b)

        let covered =
            set [
                yield! familyDeclared |> List.collect (fun (row, name) -> byBindingIn row name)
                yield! diffed |> List.map fst
                yield! alwaysOn |> List.collect (fun (row, b) -> byBindingIn row b)
                yield! laneFamilyLists |> List.collect (fun (row, name) -> byBindingIn row name)
                for row in laneWholeFamilyPacks do
                    yield! regs |> List.filter (fst >> (=) row)
                for row, name, resolved in derivedNamed do
                    if name = Lists.Everything then
                        yield! regs |> List.filter (fst >> (=) row)
                    elif resolved then
                        yield! byBindingIn row name
            ]

        let diffedUnits = diffed |> List.map (fun ((row, r), q) -> row, q + "." + r.Binding)

        // The graph source: the packs whose project closure meets a changed
        // path run whole; a pack no source names runs nothing.
        let graph =
            inputs.Graph
            |> Option.map (fun g ->
                let projects = projectGraph inputs.Read (g.PackProjects |> List.map snd)

                let owned =
                    paths
                    |> List.filter (fun p ->
                        not (
                            forcingRules
                            |> List.exists (fun r -> graphBlindRules.Contains r.Name && r.Matches p)
                        ))
                    |> List.map (fun p -> p, ownersOf projects p)

                let touched = owned |> List.collect (snd >> Set.toList) |> set

                let named =
                    set [
                        yield! declared |> List.map (split >> fst)
                        yield! alwaysOn |> List.map fst
                        yield! lanePacks
                    ]

                let cases (pack: string) = g.Cases.TryFind pack

                let reaches (_, project) =
                    not (Set.isEmpty (Set.intersect (closureOf projects project) touched))

                let selected, rest = g.PackProjects |> List.partition reaches

                {
                    Selected = selected |> List.map (fun (pack, _) -> pack, cases pack)
                    Skipped =
                        rest
                        |> List.filter (fun (pack, _) -> not (named.Contains pack))
                        |> List.map (fun (pack, _) -> pack, cases pack)
                    Unowned = owned |> List.filter (snd >> Set.isEmpty) |> List.map fst
                })

        let skippedPacks =
            match graph with
            | Some g -> g.Skipped |> List.map fst |> set
            | None -> Set.empty

        let units =
            [
                for d in declared do
                    let pack, name = split d

                    yield {
                        Unit = unitOf pack name
                        Source = Source.Declared
                    }
                for row, name in diffedUnits do
                    yield {
                        Unit = unitOf row name
                        Source = Source.Diffed
                    }
                for row, name, _ in derivedNamed do
                    yield {
                        Unit = unitOf row name
                        Source = Source.Derived
                    }
                match graph with
                | Some g ->
                    for pack, _ in g.Selected do
                        yield {
                            Unit = pack + "/*"
                            Source = Source.Graph
                        }
                | None -> ()
                for u in laneUnits do
                    yield { Unit = u; Source = Source.Lane }
                for row, b in alwaysOn do
                    yield {
                        Unit = unitOf row b
                        Source = Source.Always
                    }
                for row, _ in family do
                    if not (skippedPacks.Contains row) then
                        yield {
                            Unit = unitOf row RegistrationGuard
                            Source = Source.Always
                        }
                if not graphMode then
                    for p in inputs.Packs do
                        if not (familyRows.Contains p) then
                            yield {
                                Unit = p + "/*"
                                Source = Source.Always
                            }
                yield {
                    Unit = "leg/Analyzers"
                    Source = Source.Always
                }
            ]
            |> List.distinctBy _.Unit

        let forced = not fired.IsEmpty

        let graphLists =
            match graph with
            | Some g ->
                g.Selected
                |> List.filter (fun (pack, _) -> familyRows.Contains pack)
                |> List.map (fun (pack, _) -> pack + "/*")
            | None -> []

        {
            Base = inputs.Base
            Head = inputs.Head
            Paths = paths
            Forced = forced
            Units = units
            UnresolvedDeclared =
                familyDeclared
                |> List.filter (fun (row, name) -> (byBindingIn row name).IsEmpty)
                |> List.map (fun (row, name) -> listOf row name)
            UnresolvedDerived =
                derivedNamed
                |> List.filter (fun (_, _, resolved) -> not resolved)
                |> List.map (fun (row, name, _) -> listOf row name)
            Skipped =
                if forced then
                    []
                else
                    match graph with
                    | Some g -> g.Skipped |> List.map (fun (pack, _) -> pack + "/*")
                    | None ->
                        regs
                        |> List.filter (fun r -> not (covered.Contains r))
                        |> List.map (fun (row, r) -> listOf row (if r.Applied then r.Text + " …" else r.Text))
            Checked =
                [ for r in forcingRules -> r.Name, r.Covers ]
                @ [ (UnpinnedRule, unpinnedCovers) ]
                @ (if map.IsSome then mapRules else [])
            Fired = fired
            ClientTierMoved = forced || List.exists clientTier paths
            SamplesMoved = forced || List.exists samples paths
            Graph = graph
            Map =
                map
                |> Option.map (fun mi -> {
                    Path = mi.Path
                    Digest = mi.Digest
                    Tree = mi.Map.Tree
                    AgeHours =
                        match mi.Age with
                        | Some a -> max 0 (int (Math.Round a.TotalHours))
                        | None -> mi.Map.MaxAgeDays * 24 + 1
                    AgeDays = mi.Age |> Option.map (fun a -> Math.Round(a.TotalDays, 1))
                    MaxAgeDays = mi.Map.MaxAgeDays
                })
            Lists =
                (familyDeclared |> List.map (fun (row, name) -> listOf row name))
                @ (diffedUnits |> List.map (fun (row, name) -> listOf row name))
                @ (derivedNamed
                   |> List.map (fun (row, name, _) ->
                       if name = Lists.Everything then
                           row + "/" + name
                       else
                           listOf row name))
                @ graphLists
                @ (laneFamilyLists |> List.map (fun (row, name) -> listOf row name))
                @ (laneWholeFamilyPacks |> List.map (fun row -> row + "/" + Lists.Everything))
                @ (alwaysOn |> List.map (fun (row, b) -> listOf row b))
                |> List.distinct
            ListsFile = inputs.ListsFile
            Command = inputs.Command
        }

    let private ruleCovers =
        [
            for r in forcingRules -> r.Name, r.Covers
            yield UnpinnedRule, unpinnedCovers
            yield! mapRules
        ]
        |> Map.ofList

    let toJson (m: Manifest) : string =
        use stream = new IO.MemoryStream()

        let options =
            Text.Json.JsonWriterOptions(
                Indented = true,
                Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            )

        do
            use w = new Text.Json.Utf8JsonWriter(stream, options)

            let strings (name: string) (values: string list) =
                w.WriteStartArray name
                values |> List.iter (fun (v: string) -> w.WriteStringValue v)
                w.WriteEndArray()

            let pairs (name: string) (a: string) (b: string) (values: (string * string) list) =
                w.WriteStartArray name

                for x, y in values do
                    w.WriteStartObject()
                    w.WriteString(a, x)
                    w.WriteString(b, y)
                    w.WriteEndObject()

                w.WriteEndArray()

            w.WriteStartObject()
            w.WriteString("kind", "selectionManifest")
            w.WriteString("base", defaultArg m.Base "")
            w.WriteString("head", defaultArg m.Head "paths")
            strings "paths" m.Paths
            w.WriteString("lane", (if m.Forced then "full" else "affected"))
            pairs "units" "unit" "source" [ for u in m.Units -> u.Unit, sourceName u.Source ]

            strings "derived" [
                for u in m.Units do
                    if u.Source = Source.Derived then
                        yield u.Unit
            ]

            strings "unresolvedDeclared" m.UnresolvedDeclared
            strings "unresolvedDerived" m.UnresolvedDerived
            strings "skipped" m.Skipped
            w.WriteBoolean("skippedExact", m.UnresolvedDeclared.IsEmpty && m.UnresolvedDerived.IsEmpty)
            strings "forcingChecked" [ for rule, _ in m.Checked -> rule ]

            match m.Fired with
            | [] -> ()
            | first :: rest ->
                w.WriteStartObject "forced"
                w.WriteString("rule", first.Rule)
                w.WriteString("path", first.Path)
                w.WriteEndObject()

                if not rest.IsEmpty then
                    pairs "forcingFired" "rule" "path" [ for f in m.Fired -> f.Rule, f.Path ]

            w.WriteStartObject "legs"
            w.WriteBoolean("fable", m.ClientTierMoved)
            w.WriteBoolean("samplesBuild", m.SamplesMoved)
            w.WriteBoolean("samplesTranspile", m.ClientTierMoved)
            w.WriteBoolean("analyzers", true)
            w.WriteEndObject()

            match m.Map with
            | None -> ()
            | Some s ->
                w.WriteStartObject "map"
                w.WriteString("path", s.Path)
                w.WriteString("digest", s.Digest)
                w.WriteString("tree", s.Tree)
                w.WriteNumber("ageHours", s.AgeHours)

                match s.AgeDays with
                | Some d -> w.WriteNumber("ageDays", d)
                | None -> ()

                w.WriteNumber("maxAgeDays", s.MaxAgeDays)
                w.WriteEndObject()

            w.WriteString("source", (if m.Graph.IsSome then "graph" else "declared"))

            match m.Graph with
            | None -> ()
            | Some g ->
                let packs (name: string) (values: (string * int option) list) =
                    w.WriteStartArray name

                    for pack, cases in values do
                        w.WriteStartObject()
                        w.WriteString("pack", pack)

                        match cases with
                        | Some c -> w.WriteNumber("cases", c)
                        | None -> ()

                        w.WriteEndObject()

                    w.WriteEndArray()

                w.WriteStartObject "graph"
                packs "selected" g.Selected
                packs "skipped" g.Skipped
                strings "unowned" g.Unowned
                w.WriteEndObject()

            strings "lists" m.Lists
            w.WriteString("listsFile", m.ListsFile)
            w.WriteString("command", m.Command)
            w.WriteEndObject()

        Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n"

    let ofJson (text: string) : Result<Manifest, string> =
        try
            use doc = Text.Json.JsonDocument.Parse text
            let root = doc.RootElement
            let prop (name: string) = root.GetProperty name

            let tryProp (name: string) =
                match root.TryGetProperty name with
                | true, e -> Some e
                | _ -> None

            let field (e: Text.Json.JsonElement) (name: string) = e.GetProperty(name).GetString()

            let optional (name: string) =
                match tryProp name with
                | None -> None
                | Some e when e.ValueKind = Text.Json.JsonValueKind.Null -> None
                | Some e -> Some(e.GetString())

            let strings (e: Text.Json.JsonElement) = [ for x in e.EnumerateArray() -> x.GetString() ]

            let optStrings (name: string) =
                match tryProp name with
                | Some e when e.ValueKind = Text.Json.JsonValueKind.Array -> strings e
                | _ -> []

            let pairs (e: Text.Json.JsonElement) (a: string) (b: string) = [
                for x in e.EnumerateArray() -> field x a, field x b
            ]

            let wrongKind =
                match tryProp "kind" with
                | Some k -> k.GetString() <> "selectionManifest"
                | None -> false

            if wrongKind then
                Error "not a selection manifest (its kind is not `selectionManifest`)"
            else
                let units = [
                    for unitName, source in pairs (prop "units") "unit" "source" ->
                        match sourceOfName source with
                        | Some s -> { Unit = unitName; Source = s }
                        | None -> failwithf "unit %s has an unknown source `%s`" unitName source
                ]

                let baseOpt, headOpt =
                    match optional "base", optional "head" with
                    | Some "", Some "paths" -> None, None
                    | b, h -> b, h

                let checkedRules =
                    match tryProp "forcingChecked" with
                    | Some arr when arr.ValueKind = Text.Json.JsonValueKind.Array -> [
                        for rule in strings arr -> rule, Map.tryFind rule ruleCovers |> Option.defaultValue ""
                      ]
                    | _ ->
                        match tryProp "forcing" with
                        | Some f -> pairs (f.GetProperty "checked") "rule" "covers"
                        | None -> []

                let fired =
                    match tryProp "forcingFired" with
                    | Some arr when arr.ValueKind = Text.Json.JsonValueKind.Array -> [
                        for rule, path in pairs arr "rule" "path" -> { Rule = rule; Path = path }
                      ]
                    | _ ->
                        match tryProp "forced" with
                        | Some e when e.ValueKind = Text.Json.JsonValueKind.Object -> [
                            {
                                Rule = field e "rule"
                                Path = field e "path"
                            }
                          ]
                        | _ ->
                            match tryProp "forcing" with
                            | Some f -> [
                                for rule, path in pairs (f.GetProperty "fired") "rule" "path" ->
                                    { Rule = rule; Path = path }
                              ]
                            | None -> []

                let forced =
                    match tryProp "lane" with
                    | Some l -> l.GetString() = "full"
                    | None -> not fired.IsEmpty

                let lists =
                    match tryProp "lists" with
                    | Some arr when arr.ValueKind = Text.Json.JsonValueKind.Array -> strings arr
                    | _ -> [
                        for u in units do
                            if
                                not (u.Unit.StartsWith("leg/", StringComparison.Ordinal))
                                && not (u.Unit.EndsWith("/" + RegistrationGuard, StringComparison.Ordinal))
                                && not (u.Unit.EndsWith("/*", StringComparison.Ordinal))
                            then
                                yield u.Unit
                      ]

                Ok {
                    Base = baseOpt
                    Head = headOpt
                    Paths = optStrings "paths"
                    Forced = forced
                    Units = units
                    UnresolvedDeclared = optStrings "unresolvedDeclared"
                    UnresolvedDerived = optStrings "unresolvedDerived"
                    Skipped = optStrings "skipped"
                    Checked = checkedRules
                    Fired = fired
                    ClientTierMoved =
                        match tryProp "legs" with
                        | Some l when l.ValueKind = Text.Json.JsonValueKind.Object ->
                            l.GetProperty("fable").GetBoolean()
                        | _ -> forced
                    SamplesMoved =
                        match tryProp "legs" with
                        | Some l when l.ValueKind = Text.Json.JsonValueKind.Object ->
                            match l.TryGetProperty "samplesBuild" with
                            | true, v when
                                v.ValueKind = Text.Json.JsonValueKind.True
                                || v.ValueKind = Text.Json.JsonValueKind.False
                                ->
                                v.GetBoolean()
                            | _ -> true
                        | _ -> true
                    Graph =
                        match root.TryGetProperty "graph" with
                        | true, g when g.ValueKind = Text.Json.JsonValueKind.Object ->
                            let packs (name: string) = [
                                for x in g.GetProperty(name).EnumerateArray() ->
                                    let caseCount =
                                        match x.TryGetProperty "cases" with
                                        | true, cases when cases.ValueKind = Text.Json.JsonValueKind.Number ->
                                            Some(cases.GetInt32())
                                        | _ -> None

                                    field x "pack", caseCount
                            ]

                            Some {
                                Selected = packs "selected"
                                Skipped = packs "skipped"
                                Unowned = strings (g.GetProperty "unowned")
                            }
                        | _ -> None
                    Map =
                        match tryProp "map" with
                        | Some e when e.ValueKind = Text.Json.JsonValueKind.Object ->
                            let maxAgeDays =
                                match e.TryGetProperty "maxAgeDays" with
                                | true, v when v.ValueKind = Text.Json.JsonValueKind.Number -> v.GetInt32()
                                | _ -> CoverageMap.MaxAgeDays

                            let ageHours =
                                match e.TryGetProperty "ageHours" with
                                | true, v when v.ValueKind = Text.Json.JsonValueKind.Number -> v.GetInt32()
                                | _ -> maxAgeDays * 24 + 1

                            let path =
                                match e.TryGetProperty "path" with
                                | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString()
                                | _ -> CoverageMap.FileName

                            let tree =
                                match e.TryGetProperty "tree" with
                                | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString()
                                | _ -> ""

                            let ageDays =
                                match e.TryGetProperty "ageDays" with
                                | true, a when a.ValueKind = Text.Json.JsonValueKind.Number -> Some(a.GetDouble())
                                | _ -> None

                            Some {
                                Path = path
                                Digest = field e "digest"
                                Tree = tree
                                AgeHours = ageHours
                                AgeDays = ageDays
                                MaxAgeDays = maxAgeDays
                            }
                        | _ -> None
                    Lists = lists
                    ListsFile = optional "listsFile" |> Option.defaultValue ""
                    Command = field root "command"
                }
        with ex ->
            Error(sprintf "unreadable selection manifest: %s" ex.Message)

    /// The map line of a summary and of the lists file's header.
    let mapLine (m: Manifest) =
        match m.Map with
        | None -> "none (no coverage map, so the derived source is empty)"
        | Some s ->
            sprintf
                "%s, %s over %s, %s (bound %d days)"
                s.Path
                s.Digest
                (s.Tree.Substring(0, min 12 s.Tree.Length))
                (match s.AgeDays with
                 | Some d -> sprintf "%.1f days old" d
                 | None -> "its tree is not in the head's history")
                s.MaxAgeDays

    /// The manifest as lines for a log: what ran by source, what was
    /// skipped, which forcing rule fired, the legs, and the map read (or
    /// `map: none`) — so a selected run's output cannot be mistaken for a
    /// full one.
    let summaryLines (m: Manifest) : string list =
        let bySource source =
            m.Units |> List.filter (fun u -> u.Source = source)

        let legNote =
            if m.ClientTierMoved then
                "ClientTier leg runs; Samples builds every sample and transpiles the Fable ones"
            elif m.SamplesMoved then
                "ClientTier leg skipped; Samples builds every sample without transpiling (sample or public-API path moved)"
            else
                "ClientTier and Samples legs skipped (no client-tier, sample, or public-API path moved)"

        [
            yield "Selection manifest — map: " + mapLine m
            match m.Base, m.Head with
            | Some b, Some h -> yield sprintf "  diff: %s..%s, %d path(s)" b h m.Paths.Length
            | _ -> yield sprintf "  paths: %d given (a prediction, not a diff)" m.Paths.Length
            if m.Forced then
                yield "  lane: FULL — a forcing path fired, so nothing is skipped:"

                for f in m.Fired do
                    yield sprintf "    %s: %s" f.Rule f.Path
            else
                yield sprintf "  lane: affected — %d forcing rule(s) checked, none fired" m.Checked.Length
            yield
                sprintf
                    "  units: %d declared, %d diffed, %d derived, %d graph, %d lane, %d always"
                    (bySource Source.Declared).Length
                    (bySource Source.Diffed).Length
                    (bySource Source.Derived).Length
                    (bySource Source.Graph).Length
                    (bySource Source.Lane).Length
                    (bySource Source.Always).Length
            for source in
                [
                    Source.Declared
                    Source.Diffed
                    Source.Derived
                    Source.Graph
                    Source.Lane
                    Source.Always
                ] do
                for u in bySource source do
                    yield sprintf "    %-8s %s" (sourceName source) u.Unit
            for d in m.UnresolvedDeclared do
                yield
                    sprintf
                        "    declared %s is not a registered binding: the pack resolves it by label, and is red if it names no list"
                        d
            for d in m.UnresolvedDerived do
                yield
                    sprintf
                        "    derived %s is named by its label: the pack resolves it, and is red if it names no list"
                        d
            match m.Graph with
            | Some g ->
                let count (cases: int option) =
                    match cases with
                    | Some c -> sprintf "%d case(s)" c
                    | None -> "cases unknown"

                yield
                    sprintf
                        "  source: graph — %d pack(s) whose project closure meets the diff run whole, %d run nothing"
                        g.Selected.Length
                        g.Skipped.Length

                for pack, cases in g.Selected do
                    yield sprintf "    selected %s (%s)" pack (count cases)

                for pack, cases in g.Skipped do
                    yield sprintf "    skipped  %s (%s)" pack (count cases)

                for p in g.Unowned do
                    yield sprintf "    unowned  %s (no project owns it, so it selects no pack)" p
            | None -> ()
            if not m.Forced && m.Graph.IsNone then
                yield
                    sprintf
                        "  skipped: %d registered Platform list(s)%s"
                        m.Skipped.Length
                        (if m.UnresolvedDeclared.IsEmpty && m.UnresolvedDerived.IsEmpty then
                             ""
                         else
                             " (an upper bound: a label may keep one, and the pack prints the exact account)")

                for s in m.Skipped do
                    yield "    skipped  " + s
            yield "  legs: " + legNote + "; Analyzers always"
        ]

/// What `VerifyAll` reads under the `affected` lane.
type AffectedPlan = {
    ListsPath: string
    Lists: Lists.File
    /// The manifest the lists file names, when it names one.
    Manifest: Result<Selection.Manifest, string> option
}

/// Read the lists file and, when it names one, the manifest beside it.
let readAffectedPlan () : Result<AffectedPlan, string> =
    Lists.read ()
    |> Result.map (fun (path, lists) -> {
        ListsPath = path
        Lists = lists
        Manifest =
            lists.Manifest
            |> Option.map (fun m ->
                if IO.File.Exists m then
                    Selection.ofJson (IO.File.ReadAllText m)
                else
                    Error(sprintf "the manifest %s is not on disk" m))
    })