// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.AffectedLaneTests

open System.IO
open Expecto
open ToolUp.Forge
open ToolUp.Forge.TestLane.Selection
open ToolUp.Platform.Tests.Support

// ─── The `affected` lane — the selection and the keep ────────────────
//
// `Select` (Build.fs) and the Platform pack's keep both run code that is
// source-linked here, so every rule below is the rule the lane applies.
// The forcing paths are pinned in both directions; the keep's go-red
// proofs run a synthetic pack's cases through the same filter the
// Platform pack uses, so "a failing list that was not selected cannot
// fail the lane, and the same list selected does" is a measurement, not
// a reading of the code.

/// Each forcing rule with paths that must fire it and near misses that
/// must not. A rule added to `forcingRules` without a row here fails the
/// coverage case below, so a new forcing path is pinned or it is red.
let private forcingTable = [
    "msbuild-import",
    [
        "Directory.Build.props"
        "Directory.Packages.props"
        "src/ToolUp.Sdk/build/ToolUp.Sdk.props"
        "x/a.targets"
    ],
    [
        "docs/props.md"
        "src/ToolUp.Platform.Server/Server/Props.fs"
        "DRAFT-NOTES.md"
        "release-notes/1234.md"
    ]
    "solution", [ "ToolUp.Forge.sln"; "tools/x.slnx" ], [ "docs/solution.md" ]
    "build-script",
    [ "Build.fs"; "Build.fsproj"; "SampleGate.fs"; "verify.ps1" ],
    [
        "src/ToolUp.Platform.Build/Build/SDK.Build.fs"
        "dev-scripts/verify.ps1"
        "README.md"
        "gate-exceptions.json"
    ]
    "toolchain", [ "global.json"; "nuget.config"; "samples/X/NuGet.Config" ], [ "src/x/global-config.json" ]
    "composition-root",
    [
        "src/ToolUp.Platform.Server/Server/Compose/ComposeStores.fs"
        "src/ToolUp.Platform.Server/Server/ServerApp.fs"
        "src/ToolUp.Platform.Server/Server/SDK.Server.fs"
    ],
    [ "src/ToolUp.Platform.Server/Server/JobScheduler.fs" ]
    "server-client-config",
    [
        "src/ToolUp.Platform.Core/Shared/SDK.Shared.fs"
        "src/ToolUp.Platform.Core/Shared/Config/StoreModes.fs"
        "src/ToolUp.Platform.Client/Client/SDK.ClientTypes.fs"
    ],
    [ "src/ToolUp.Platform.Core/Shared/ModuleIdentity.fs" ]
    "module-registry",
    [
        "src/ToolUp.AI.Server/Server/AICompose.fs"
        "src/ToolUp.Platform.Client/Client/RegisteredModules.fs"
    ],
    [ "src/ToolUp.AI.Server/Server/AIChat.fs"; "docs/AICompose.fs.md" ]
    "test-support",
    [
        "src/ToolUp.Platform.Tests/Support/TestScope.fs"
        "src/ToolUp.Platform.Testing/Fixtures.fs"
        "src/ToolUp.Platform.Tests/fixtures/sample.json"
    ],
    [
        "src/ToolUp.Platform.Tests/InProcess/LocalFileStorageTests.fs"
        "src/ToolUp.Forms.Tests/Support/X.fs"
    ]
    "test-project",
    [
        "src/ToolUp.Forms.Tests/ToolUp.Forms.Tests.fsproj"
        "src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj"
    ],
    [ "src/ToolUp.Forms.Server/ToolUp.Forms.Server.fsproj" ]
]

let private rulesFiring (path: string) =
    forcingRules |> List.filter (fun r -> r.Matches path) |> List.map _.Name

/// A synthetic Platform pack: a registration and the files it names.
let private programText =
    """module ToolUp.Platform.Tests.Program

let private registeredTests =
    testList "ToolUp.Platform.Tests" [
        AlphaTests.tests
        BetaTests.tests
        // a comment line is not an entry
        IWidgetContract.tests "Default" IWidgetContract.defaultFactory
        IWidgetContract.tests
            "Decorated"
            IWidgetContract.decoratedFactory
        testSequencedGroup
            "env"
            (testList "env group" [
                GammaTests.tests
                ToolUp.Platform.Tests.Composition.CompositionBaselineTests.tests
            ])
        PublicApiApprovalTests.tests
    ]

let private deliberatelyUnregistered = []
"""

let private files =
    Map [
        PlatformProgram, programText
        "src/ToolUp.Platform.Tests/InProcess/AlphaTests.fs",
        "module ToolUp.Platform.Tests.InProcess.AlphaTests\n\n[<Tests>]\nlet tests = testList \"Alpha\" []\n"
        "src/ToolUp.Platform.Tests/InProcess/BetaTests.fs",
        "namespace ToolUp.Platform.Tests.InProcess\n\nmodule BetaTests =\n    let tests = testList \"Beta\" []\n"
        "src/ToolUp.Platform.Tests/InProcess/GammaTests.fs",
        "module ToolUp.Platform.Tests.InProcess.GammaTests\n\nlet tests = testList \"Gamma\" []\n"
        "src/ToolUp.Platform.Tests/Contracts/IWidgetContract.fs",
        "module ToolUp.Platform.Tests.Contracts.IWidgetContract\n\nlet tests name factory = testList name []\n"
        "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs",
        "module ToolUp.Platform.Tests.InProcess.SharedFixtures\n\nlet store () = ()\n"
        "src/ToolUp.KnowledgeBase.Server/Server/Notes.fs", "module ToolUp.KnowledgeBase.Notes\n"
    ]

let private selectOver (paths: string list) (declared: string list) =
    select {
        Base = Some "base0"
        Head = Some "head0"
        Paths = paths
        Declared = declared
        Packs = [ PlatformPack; "Forms"; "Voice" ]
        Family = []
        Graph = None
        Map = None
        Read = fun p -> Map.tryFind p files
        Files = fun _ -> []
        ListsFile = "out/selection.lists"
        Command = "dotnet run --project Build.fsproj -- Select --base base0 --head head0 --out out/selection.json"
    }

// ─── The coverage map ────────────────────────────────────────────────

/// A KnowledgeBase server file Alpha's recorded run executed.
let private kbFile = "src/ToolUp.KnowledgeBase.Server/Server/Notes.fs"

/// A server file the pack's start-up executed.
let private bootFile = "src/ToolUp.KnowledgeBase.Server/Server/Boot.fs"

/// A server file the family compiles and no recorded run executed.
let private unrunFile = "src/ToolUp.KnowledgeBase.Server/Server/Unrun.fs"

/// A server file defining an `inline` member, executed by Alpha.
let private inlineFile = "src/ToolUp.KnowledgeBase.Server/Server/Inlined.fs"

let private residueProject =
    "src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj"

/// The synthetic pack's files, its project over the KnowledgeBase server
/// project, and a Forms project the family does not reference.
let private mapFiles =
    files
    |> Map.add
        residueProject
        "<Project>\n<ItemGroup>\n<Compile Include=\"InProcess\\AlphaTests.fs\" />\n<Compile Include=\"InProcess\\SharedFixtures.fs\" />\n<ProjectReference Include=\"..\\ToolUp.KnowledgeBase.Server\\ToolUp.KnowledgeBase.Server.fsproj\" />\n</ItemGroup>\n</Project>\n"
    |> Map.add
        "src/ToolUp.KnowledgeBase.Server/ToolUp.KnowledgeBase.Server.fsproj"
        "<Project>\n<ItemGroup>\n<Compile Include=\"Server\\Boot.fs\" />\n<Compile Include=\"Server\\Notes.fs\" />\n<Compile Include=\"Server\\Unrun.fs\" />\n<Compile Include=\"Server\\Inlined.fs\" />\n</ItemGroup>\n</Project>\n"
    |> Map.add bootFile "module ToolUp.KnowledgeBase.Boot\n\nlet started = 1\n"
    |> Map.add unrunFile "module ToolUp.KnowledgeBase.Unrun\n\n[<Literal>]\nlet Limit = 3\n"
    |> Map.add inlineFile "module ToolUp.KnowledgeBase.Inlined\n\nlet inline twice x = x + x\n"
    |> Map.add "src/ToolUp.Forms.Server/Server/Forms.fs" "module ToolUp.Forms.Server.Forms\n"

let private list (label: string) (binding: string option) (files: string list) : CoverageMap.ListRecord = {
    Label = label
    Binding = binding
    Seconds = 1.0
    Failed = false
    Files = files
}

let private syntheticMap: CoverageMap.Map = {
    Tree = "map0"
    TreeTime = System.DateTimeOffset(2026, 11, 1, 0, 0, 0, System.TimeSpan.Zero)
    MaxAgeDays = 14
    Packs = [
        {
            Row = PlatformPack
            Startup = [ bootFile ]
            Lists = [
                // Sorted, as a recorded map's lists are.
                list "Alpha" (Some "ToolUp.Platform.Tests.InProcess.AlphaTests.tests") [
                    inlineFile
                    kbFile
                    "src/ToolUp.Platform.Tests/InProcess/AlphaTests.fs"
                    "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs"
                ]
                list "Beta" (Some "ToolUp.Platform.Tests.InProcess.BetaTests.tests") [
                    "src/ToolUp.Platform.Tests/InProcess/BetaTests.fs"
                ]
                // A contract pack's instance: no binding names it.
                list "Default" None [ kbFile ]
            ]
        }
    ]
}

/// The selection over `paths` reading `map`, `age` days old (`None`: its tree
/// is not in the head's history).
let private mapOver (map: CoverageMap.Map) (age: float option) (paths: string list) =
    select {
        Base = Some "base0"
        Head = Some "head0"
        Paths = paths
        Declared = []
        Packs = [ PlatformPack; "Forms"; "Voice" ]
        Family = []
        Graph = None
        Map =
            Some {
                Map = map
                Digest = CoverageMap.digestOf map
                Path = CoverageMap.FileName
                Age = age |> Option.map System.TimeSpan.FromDays
                FamilyProjects = [ residueProject ]
            }
        Read = fun p -> Map.tryFind p mapFiles
        Files = fun _ -> []
        ListsFile = "out/selection.lists"
        Command = "Select --base base0 --head head0"
    }

let private fresh = mapOver syntheticMap (Some 1.0)

/// Two methods nothing else calls: the recorder's case compiles one before
/// its window opens and one inside it.
type private RecorderBefore =
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    static member Touch() = System.Environment.ProcessId

type private RecorderInside =
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    static member Touch() = System.Environment.ProcessId

let private firedRules (m: Manifest) = m.Fired |> List.map _.Rule

/// Each rule a map adds, with a selection that must fire it and one that
/// must not. A rule the map adds without a row here fails the coverage case.
let private mapRuleTable: (string * (unit -> Manifest) * (unit -> Manifest)) list = [
    StaleMapRule, (fun () -> mapOver syntheticMap (Some 20.0) [ kbFile ]), (fun () -> fresh [ kbFile ])
    UnmappedRule, (fun () -> fresh [ unrunFile ]), (fun () -> fresh [ kbFile ])
    InlineRule, (fun () -> fresh [ inlineFile ]), (fun () -> fresh [ kbFile ])
]

/// The Platform family on the real tree, read off the gate manifest's rows.
let private realFamily () =
    familyOf (fst (GateReconcileTests.declared ()) |> List.map (fun p -> p.Name, p.Project))

/// Every pack row of the real manifest with its project.
let private realPackProjects () =
    fst (GateReconcileTests.declared ())
    |> List.map (fun p -> p.Name, normalise p.Project)

let private realRead (p: string) =
    let full = Path.Combine(GateReconcileTests.repoRoot, p)

    if File.Exists full then
        Some(File.ReadAllText full)
    else
        None

/// A synthetic project graph: Core; part A over Core and part B over A, both
/// compiled from the umbrella's folder; the umbrella over B; one pack per
/// part, a residue over the umbrella, and an unrelated pack over Core.
let private graphFiles =
    let proj (items: string list) (refs: string list) =
        "<Project>\n<ItemGroup>\n"
        + String.concat "" [ for i in items -> sprintf "<Compile Include=\"%s\" />\n" i ]
        + String.concat "" [ for r in refs -> sprintf "<ProjectReference Include=\"%s\" />\n" r ]
        + "</ItemGroup>\n</Project>\n"

    Map [
        "src/Core/Core.fsproj", proj [ @"Shared\C.fs" ] []
        "src/PartA/PartA.fsproj", proj [ @"..\Umbrella\Server\A1.fs" ] [ @"..\Core\Core.fsproj" ]
        "src/PartB/PartB.fsproj", proj [ @"..\Umbrella\Server\B1.fs" ] [ @"..\PartA\PartA.fsproj" ]
        "src/Umbrella/Umbrella.fsproj", proj [ @"Server\U1.fs" ] [ @"..\PartB\PartB.fsproj" ]
        "src/Tests.A/Tests.A.fsproj",
        proj [ @"..\Tests\InProcess\ATests.fs"; "Program.fs" ] [ @"..\PartA\PartA.fsproj" ]
        "src/Tests.B/Tests.B.fsproj",
        proj [ @"..\Tests\InProcess\BTests.fs"; "Program.fs" ] [ @"..\PartB\PartB.fsproj" ]
        "src/Tests/Tests.fsproj", proj [ @"InProcess\UTests.fs"; "Program.fs" ] [ @"..\Umbrella\Umbrella.fsproj" ]
        "src/Other.Tests/Other.Tests.fsproj", proj [ "OtherTests.fs" ] [ @"..\Core\Core.fsproj" ]
    ]

let private graphPacks = [
    "PA", "src/Tests.A/Tests.A.fsproj"
    "PB", "src/Tests.B/Tests.B.fsproj"
    "R", "src/Tests/Tests.fsproj"
    "Other", "src/Other.Tests/Other.Tests.fsproj"
]

let private graphOver (paths: string list) =
    select {
        Base = Some "base0"
        Head = Some "head0"
        Paths = paths
        Declared = []
        Packs = graphPacks |> List.map fst
        Family = []
        Graph =
            Some {
                PackProjects = graphPacks
                Cases = Map [ "PB", 7 ]
            }
        Map = None
        Read = fun p -> Map.tryFind p graphFiles
        Files = fun _ -> []
        ListsFile = "out/selection.lists"
        Command = "Select --source graph"
    }

let private selectedPacks (m: Manifest) =
    m.Graph
    |> Option.map (fun g -> g.Selected |> List.map fst)
    |> Option.defaultValue []

let private skippedPacks (m: Manifest) =
    m.Graph
    |> Option.map (fun g -> g.Skipped |> List.map fst)
    |> Option.defaultValue []

let private unitsFrom (source: Source) (m: Manifest) =
    m.Units |> List.filter (fun u -> u.Source = source) |> List.map _.Unit

/// Run every case of `tree` the way a runner would, returning the names of
/// the ones that failed. Enough of a runner for a go-red proof: it is the
/// filtered tree's own test code that runs.
let private failingCases (tree: Test) =
    Test.toTestCodeList tree
    |> List.choose (fun flat ->
        let run () =
            match flat.test with
            | Sync f -> f ()
            | SyncWithCancel f -> f System.Threading.CancellationToken.None
            | Async a -> Async.RunSynchronously a
            | AsyncFsCheck(_, _, f) -> Async.RunSynchronously(f FsCheckConfig.defaultConfig)

        try
            run ()
            None
        with _ ->
            Some(String.concat "/" flat.name))

/// A synthetic registered pack: one healthy list, one list holding a
/// deliberately failing case, one sequenced group.
let private healthy = testList "Healthy" [ testCase "passes" ignore ]

let private injected =
    testList "Injected" [ testCase "fails on purpose" (fun () -> failwith "injected failure") ]

let private grouped = testList "Grouped inner" [ testCase "passes" ignore ]

let private registered =
    testList "Synthetic.Tests" [ healthy; injected; testSequencedGroup "g" (testList "Group" [ grouped ]) ]

let private resolver (name: string) =
    match name with
    | "Synthetic.Tests.Inner.grouped" -> Some grouped
    | _ -> None

let private noDeclaration: TestLaneFilter.LaneDeclaration = { Slow = []; Pure = [] }

let private lists (names: string list) =
    TestLane.Lists.parse (String.concat "\n" names)

let private runLane (names: string list) =
    match TestLaneFilter.resolveKeep resolver (lists names) registered with
    | Ok keep ->
        let tree =
            TestLaneFilter.forLaneIn TestLane.Lane.Affected noDeclaration (Some keep) registered registered

        Ok(keep, failingCases tree)
    | Error why -> Error why

[<Tests>]
let tests =
    testList "The affected lane — selection, forcing paths and the keep" [
        testList "forcing paths" [
            for rule, fires, misses in forcingTable do
                testCase (sprintf "%s fires on its paths and not on its near misses" rule)
                <| fun () ->
                    for p in fires do
                        Expect.contains (rulesFiring p) rule (sprintf "%s should fire %s" p rule)

                    for p in misses do
                        Expect.isFalse (List.contains rule (rulesFiring p)) (sprintf "%s should not fire %s" p rule)

            testCase "every forcing rule has a row in the table"
            <| fun () ->
                let pinned = forcingTable |> List.map (fun (r, _, _) -> r) |> set
                let declared = forcingRules |> List.map _.Name |> set
                Expect.equal declared pinned "a forcing rule without a pinned row, or a row for a rule that is gone"

            testCase "the Platform pack's Program.fs is deliberately not a forcing path"
            <| fun () ->
                Expect.isEmpty (rulesFiring PlatformProgram) "Program.fs fires a rule"
                let m = selectOver [ PlatformProgram ] []
                Expect.isFalse m.Forced "a registration change alone forced the full lane"
                Expect.isEmpty (unitsFrom Source.Diffed m) "Program.fs selected lists of its own"

            testCase "a diff touching Directory.Build.props runs the full lane and names the rule"
            <| fun () ->
                let m =
                    selectOver [ "src/ToolUp.Platform.Tests/InProcess/AlphaTests.fs"; "Directory.Build.props" ] []

                Expect.isTrue m.Forced "not forced"

                Expect.equal
                    m.Fired
                    [
                        {
                            Rule = "msbuild-import"
                            Path = "Directory.Build.props"
                        }
                    ]
                    "the fired rule is not named"

                Expect.isEmpty m.Skipped "a full lane skipped lists"
                Expect.isTrue m.ClientTierMoved "a full lane skipped a leg"

                Expect.stringContains
                    (TestLane.Lists.render (Some "m.json") None m.Forced m.Lists)
                    "\n*\n"
                    "the lists file does not keep everything"

                Expect.stringContains
                    (String.concat "\n" (summaryLines m))
                    "msbuild-import: Directory.Build.props"
                    "the summary does not say which rule fired"
        ]

        testList "the registration and the modules a file defines" [
            testCase "entries are read at each list's item level; argument lines are not entries"
            <| fun () ->
                let regs = registrations programText

                Expect.equal
                    (regs |> List.map (fun r -> r.Text, r.Applied))
                    [
                        "AlphaTests.tests", false
                        "BetaTests.tests", false
                        "IWidgetContract.tests", true
                        "IWidgetContract.tests", true
                        "GammaTests.tests", false
                        "ToolUp.Platform.Tests.Composition.CompositionBaselineTests.tests", false
                        "PublicApiApprovalTests.tests", false
                    ]
                    "the registration was misread"

            testCase "a registration the formatter kept on one line is read item by item"
            <| fun () ->
                Expect.equal
                    (registrations "let private registeredTests =\n    testList \"P\" [ ATests.tests; BTests.more ]\n"
                     |> List.map _.Text)
                    [ "ATests.tests"; "BTests.more" ]
                    "an inline list was misread"

            testCase "top-level, namespaced and nested modules are qualified"
            <| fun () ->
                Expect.equal
                    (modulesDefinedIn
                        "namespace A.B\n\nmodule C =\n    let x = 1\n    module D =\n        let y = 2\nmodule E =\n    let z = 3\n")
                    [ "A.B.C"; "A.B.C.D"; "A.B.E" ]
                    "namespaced modules"

                Expect.equal
                    (modulesDefinedIn "module A.B.C\n\nmodule Inner =\n    ()\n")
                    [ "A.B.C"; "A.B.C.Inner" ]
                    "nested in a top-level module"

            testCase "the real family registers hundreds of entries, PublicApiApprovalTests in exactly one member"
            <| fun () ->
                let family = realFamily ()

                Expect.isGreaterThanOrEqual
                    family.Length
                    8
                    "the family is the residue, six part packs and the approval pack"

                let regs =
                    family
                    |> List.collect (fun (row, program) ->
                        packRegistrations realRead (filesUnder GateReconcileTests.repoRoot) program
                        |> List.map (fun r -> row, r))

                Expect.isGreaterThan regs.Length 900 "the registration parser read almost nothing"

                Expect.equal
                    (regs
                     |> List.filter (fun (_, r) -> r.Text = "PublicApiApprovalTests.tests")
                     |> List.map fst)
                    [ "Platform.PublicApi" ]
                    "the always-on list is registered once, in the approval pack"

                Expect.exists regs (fun (_, r) -> r.Applied) "no applied (contract) entry was recognised"

            testCase "a binding is a list by annotation, attribute, expression or name; a part of another is not"
            <| fun () ->
                Expect.equal
                    (testBindings
                        "module A.B\n\nlet helper = 1\nlet private hiddenTests = testList \"h\" []\nlet partTests =\n    testList \"p\" []\nlet tests =\n    testList \"all partTests2\" [ partTests ]\nlet cases x = testList x []\n[<Tests>]\nlet marked = build ()\nlet typed: Test = build ()\nlet sequenced =\n    // why\n    testSequenced (testList \"s\" [])\nlet lawTests =\n    let x = 1\n    testList \"l\" []\nlet count: int = 3\n")
                    [ "tests"; "marked"; "typed"; "sequenced"; "lawTests" ]
                    "the bindings were misread"

            testCase
                "a pack that discovers runs what its globs reach, less what Program.fs names or leaves to another pack"
            <| fun () ->
                let files =
                    Map.ofList [
                        "src/P.Tests/P.Tests.fsproj",
                        "<Project>\n<PropertyGroup><Parts>$([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory)..\\P.Tests.Part\\P.Tests.Part.fsproj'))</Parts></PropertyGroup>\n<ItemGroup>\n<Compile Include=\"Sub\\First.fs\" />\n<Compile Include=\"..\\Shared\\Linked.fs\" />\n<Compile Include=\"**\\*.fs\" Exclude=\"@(Compile);Program.fs;obj\\**\" />\n<Compile Remove=\"Sub\\Left.fs\" />\n</ItemGroup>\n</Project>\n"
                        "src/P.Tests.Part/P.Tests.Part.fsproj",
                        "<Project><ItemGroup><Compile Include=\"..\\P.Tests\\Sub\\Parts.fs\" /></ItemGroup></Project>"
                        "src/P.Tests/Program.fs",
                        "module P.Program\n\nlet private elsewhere = [ { Module = \"P.Borrowed\"; Pack = \"P.Part\" } ]\n\nlet private registeredTests =\n    testList \"P\" [\n        Contract.tests \"x\" create\n        Grouped.tests\n    ]\n    |> PackEntry.withDiscovered asm elsewhere\n"
                        "src/P.Tests/Sub/First.fs", "module P.First\nlet tests = testList \"f\" []\n"
                        "src/Shared/Linked.fs", "module P.Linked\nlet tests = testList \"k\" []\n"
                        "src/P.Tests/Root.fs", "module P.Root\nlet tests = testList \"r\" []\n"
                        "src/P.Tests/Sub/Grouped.fs", "module P.Grouped\nlet tests = testList \"g\" []\n"
                        "src/P.Tests/Sub/Left.fs", "module P.Left\nlet tests = testList \"l\" []\n"
                        "src/P.Tests/Sub/Parts.fs", "module P.Parts\nlet tests = testList \"p\" []\n"
                        "src/P.Tests/Borrowed.fs", "module P.Borrowed\nlet tests = testList \"b\" []\n"
                        "src/P.Tests/obj/Gen.fs", "module P.Gen\nlet tests = testList \"n\" []\n"
                    ]

                let read (p: string) = Map.tryFind p files

                let under (dir: string) =
                    files |> Map.toList |> List.map fst |> List.filter _.StartsWith(dir)

                Expect.equal
                    (packRegistrations read under "src/P.Tests/Program.fs"
                     |> List.map (fun r -> r.ModuleRef + "." + r.Binding, r.Applied))
                    [
                        "Contract.tests", true
                        "Grouped.tests", false
                        "P.First.tests", false
                        "P.Linked.tests", false
                        "P.Root.tests", false
                    ]
                    "the lists were misread"

                let graph =
                    projectGraph read [ "src/P.Tests/P.Tests.fsproj"; "src/P.Tests.Part/P.Tests.Part.fsproj" ]

                Expect.equal
                    (ownersOf graph "src/P.Tests/Brand/New.fs")
                    (set [ "src/P.Tests/P.Tests.fsproj" ])
                    "a new file is the globbing project's"

                Expect.equal
                    (ownersOf graph "src/P.Tests/Sub/Parts.fs")
                    (set [ "src/P.Tests.Part/P.Tests.Part.fsproj" ])
                    "a file a part pack names is that pack's alone"

            testCase "a module the Platform pack leaves to another pack has every list registered there"
            <| fun () ->
                let read = realRead
                let files = filesUnder GateReconcileTests.repoRoot
                let programs = realFamily () |> Map.ofList
                let elsewhere = listsRunElsewhere ((read PlatformProgram).Value)
                Expect.isNonEmpty elsewhere "the declaration was not read"

                let sources =
                    files PlatformTestRoot
                    |> List.filter (fun f -> f.EndsWith ".fs")
                    |> List.map (fun f -> (read f).Value)

                let missing = [
                    for m, pack in elsewhere do
                        let registered =
                            packRegistrations read files programs[pack] |> List.map _.Text |> set

                        for text in sources do
                            if modulesDefinedIn text |> List.tryHead = Some m then
                                for b in testBindings text do
                                    let entry = m.Substring(m.LastIndexOf '.' + 1) + "." + b

                                    if not (registered.Contains entry) then
                                        yield sprintf "%s is not registered in %s" entry pack
                ]

                Expect.isEmpty missing "a list neither pack runs"

            testCase "no source is both globbed by the Platform pack and named by a part pack"
            <| fun () ->
                let read = realRead
                let residue = PlatformTestRoot + "ToolUp.Platform.Tests.fsproj"
                let platform = (projectFile read residue).Value

                let partPacks =
                    Directory.GetFiles(
                        Path.Combine(GateReconcileTests.repoRoot, "src"),
                        "ToolUp.Platform.Tests.*.fsproj",
                        SearchOption.AllDirectories
                    )
                    |> Array.map (fun f -> Path.GetRelativePath(GateReconcileTests.repoRoot, f) |> normalise)
                    |> Array.filter ((<>) residue)
                    |> Array.toList

                Expect.isGreaterThanOrEqual partPacks.Length 8 "the part packs and the support library were not found"
                let graph = projectGraph read (residue :: partPacks)

                let twice = [
                    for p in partPacks do
                        for f in graph[p].Items do
                            if
                                f.StartsWith PlatformTestRoot
                                && not (platform.Items.Contains f)
                                && (ownersOf graph f).Contains residue
                            then
                                yield sprintf "%s (%s)" f p
                ]

                Expect.isEmpty
                    twice
                    "ToolUp.Platform.Tests.fsproj does not read this part pack's project file, so its lists run twice"

            testCase "a test file only a part pack compiles selects that pack's list, on the real tree"
            <| fun () ->
                // A part pack owns only its Program.fs and source-links its
                // test files from the residue's folder, so a diff touching
                // one of them is read by the diffed source and lands on the
                // part pack's row, not on nothing.
                let packs = realPackProjects ()

                let m =
                    select {
                        Base = Some "base0"
                        Head = Some "head0"
                        Paths = [ "src/ToolUp.Platform.Tests/InProcess/OpenCoreVocabularyNeutralityTests.fs" ]
                        Declared = []
                        Packs = packs |> List.map fst
                        Family = familyOf packs
                        Graph = None
                        Map = None
                        Read = realRead
                        Files = filesUnder GateReconcileTests.repoRoot
                        ListsFile = "out/selection.lists"
                        Command = "Select"
                    }

                Expect.isFalse m.Forced "a test file alone forces nothing"

                Expect.equal
                    (unitsFrom Source.Diffed m)
                    [
                        "Platform.Remoting/ToolUp.Platform.Tests.InProcess.OpenCoreVocabularyNeutralityTests.tests"
                    ]
                    "the part pack that compiles the file runs its list"
        ]

        testList "the selection" [
            testCase "a diffed test file selects its lists by binding; the rest are skipped by name"
            <| fun () ->
                let m =
                    selectOver [
                        "src/ToolUp.KnowledgeBase.Server/Server/Notes.fs"
                        "src/ToolUp.Platform.Tests/InProcess/BetaTests.fs"
                    ] []

                Expect.isFalse m.Forced "forced"

                Expect.equal
                    (unitsFrom Source.Diffed m)
                    [ "Platform/ToolUp.Platform.Tests.InProcess.BetaTests.tests" ]
                    "the diffed list"

                Expect.equal
                    m.Skipped
                    [
                        "AlphaTests.tests"
                        "IWidgetContract.tests …"
                        "IWidgetContract.tests …"
                        "GammaTests.tests"
                        "ToolUp.Platform.Tests.Composition.CompositionBaselineTests.tests"
                    ]
                    "the skipped lists are not each named"

                Expect.containsAll
                    (unitsFrom Source.Always m)
                    [
                        "Platform/ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests"
                        "Platform/" + RegistrationGuard
                        "Forms/*"
                        "Voice/*"
                        "leg/Analyzers"
                    ]
                    "the always-on set"

                Expect.isFalse m.ClientTierMoved "a server-only diff moved the client tier"

            testCase "declared lists are units as given; a label is resolved by the pack, not here"
            <| fun () ->
                let m =
                    selectOver [ "src/ToolUp.KnowledgeBase.Server/Server/Notes.fs" ] [
                        "Platform/ToolUp.Platform.Tests.InProcess.GammaTests.tests"
                        "AlphaTests.tests"
                        "Forms/Some list"
                        "A label"
                    ]

                Expect.equal
                    (unitsFrom Source.Declared m)
                    [
                        "Platform/ToolUp.Platform.Tests.InProcess.GammaTests.tests"
                        "Platform/AlphaTests.tests"
                        "Forms/Some list"
                        "Platform/A label"
                    ]
                    "the declared units"

                Expect.equal m.UnresolvedDeclared [ "A label" ] "only the label is unresolved here"
                Expect.isFalse (List.contains "GammaTests.tests" m.Skipped) "a declared binding was reported skipped"

                Expect.isFalse
                    (List.contains "AlphaTests.tests" m.Skipped)
                    "a declared short binding was reported skipped"

                Expect.equal
                    m.Lists
                    [
                        "ToolUp.Platform.Tests.InProcess.GammaTests.tests"
                        "AlphaTests.tests"
                        "A label"
                        "ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests"
                    ]
                    "the lists file names the Platform declarations and the always-on list, and nothing for another pack"

            testCase "a test file whose lists cannot be named forces the full lane"
            <| fun () ->
                let helper =
                    selectOver [ "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs" ] []

                let contract =
                    selectOver [ "src/ToolUp.Platform.Tests/Contracts/IWidgetContract.fs" ] []

                for m, path in
                    [
                        helper, "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs"
                        contract, "src/ToolUp.Platform.Tests/Contracts/IWidgetContract.fs"
                    ] do
                    Expect.equal m.Fired [ { Rule = UnpinnedRule; Path = path } ] (sprintf "%s did not force" path)

            testCase "a client-tier path runs the ClientTier leg and the sample transpiles"
            <| fun () ->
                Expect.isTrue (selectOver [ "src/ToolUp.Platform.Client/Client/Shell.fs" ] []).ClientTierMoved "client"
                Expect.isTrue (selectOver [ "samples/HelloWorld/x.fs" ] []).ClientTierMoved "sample"
                Expect.isTrue (selectOver [ "src/ToolUp.AI.Wire.Fable.Tests/x.fs" ] []).ClientTierMoved "fable tests"
                Expect.isFalse (selectOver [ "src/ToolUp.Forms.Server/x.fs"; "docs/a.md" ] []).ClientTierMoved "server"

            testCase "Samples leg runs only when samples, client tier, public-API baselines, or forcing paths move"
            <| fun () ->
                let samplesBuildOf (m: Manifest) =
                    use doc = System.Text.Json.JsonDocument.Parse(toJson m)
                    doc.RootElement.GetProperty("legs").GetProperty("samplesBuild").GetBoolean()

                let serverOnly = selectOver [ "src/ToolUp.Forms.Server/x.fs"; "docs/a.md" ] []
                Expect.isFalse serverOnly.SamplesMoved "internal server edit sets SamplesMoved = false"
                Expect.isFalse (samplesBuildOf serverOnly) "internal server edit skips Samples in JSON"

                Expect.stringContains
                    (String.concat "\n" (summaryLines serverOnly))
                    "ClientTier and Samples legs skipped"
                    "summary names both legs skipped"

                Expect.equal (ofJson (toJson serverOnly)) (Ok serverOnly) "server-only manifest round-trips"

                for label, path in
                    [
                        "samples/**", "samples/HelloWorld/x.fs"
                        "sample-exclusions.json", "sample-exclusions.json"
                        "SampleGate.fs", "SampleGate.fs"
                        "api-baselines/*.approved.txt", "api-baselines/ToolUp.Platform.Server.approved.txt"
                        "ClientTierMoved", "src/ToolUp.Platform.Client/Client/Shell.fs"
                    ] do
                    let m = selectOver [ path ] []
                    Expect.isTrue m.SamplesMoved (sprintf "%s sets SamplesMoved = true" label)
                    Expect.isTrue (samplesBuildOf m) (sprintf "%s keeps Samples in JSON" label)

                let apiOnly = selectOver [ "api-baselines/ToolUp.Platform.Server.approved.txt" ] []
                Expect.isFalse apiOnly.ClientTierMoved "baseline edit does not move client tier"
                Expect.isTrue apiOnly.SamplesMoved "baseline edit runs Samples"

                Expect.stringContains
                    (String.concat "\n" (summaryLines apiOnly))
                    "ClientTier leg skipped; Samples builds every sample without transpiling"
                    "summary names Samples build without transpile"

                let forced = selectOver [ "Directory.Build.props" ] []
                Expect.isTrue forced.Forced "forcing path runs Full"
                Expect.isTrue forced.SamplesMoved "forcing path sets SamplesMoved = true"
                Expect.isTrue (samplesBuildOf forced) "forcing path runs Samples in JSON"

                // Legacy manifest JSON lacking `legs.samplesBuild` defaults conservatively to true.
                let legacyJson =
                    (toJson serverOnly)
                        .Replace("\"samplesBuild\": false,\n", "")
                        .Replace("\"samplesBuild\": false,\r\n", "")

                match ofJson legacyJson with
                | Ok legacy -> Expect.isTrue legacy.SamplesMoved "legacy JSON without samplesBuild defaults to true"
                | Error err -> failtestf "legacy JSON failed to parse: %s" err

            testCase "the manifest omits map and forced when absent and reads back to itself"
            <| fun () ->
                let m =
                    selectOver [ "src/ToolUp.Platform.Tests/InProcess/BetaTests.fs" ] [
                        "A label"
                        "Platform/AlphaTests.tests"
                    ]

                let json = toJson m
                use doc = System.Text.Json.JsonDocument.Parse json
                let root = doc.RootElement
                let hasProp (name: string) = root.TryGetProperty(name) |> fst
                Expect.isFalse (hasProp "map") "map omitted when None"
                Expect.isFalse (hasProp "forced") "forced omitted when unforced"
                Expect.equal (root.GetProperty("base").GetString()) "base0" "range base preserved"
                Expect.equal (root.GetProperty("head").GetString()) "head0" "range head preserved"
                Expect.stringContains json "\"forcingChecked\": [" "top-level forcingChecked"
                Expect.stringContains json "\"derived\": []" "derived"
                Expect.stringContains json "\"kind\": \"selectionManifest\"" "kind"
                Expect.stringContains json "\"skippedExact\": false" "skippedExact"
                Expect.equal (ofJson json) (Ok m) "the manifest does not round-trip"

            testCase "acceptance: a KnowledgeBase server file and its test file, over the real tree"
            <| fun () ->
                let root = GateReconcileTests.repoRoot

                let read (p: string) =
                    let full = Path.Combine(root, p)

                    if File.Exists full then
                        Some(File.ReadAllText full)
                    else
                        None

                let family = realFamily ()

                let over paths declared =
                    select {
                        Base = None
                        Head = None
                        Paths = paths
                        Declared = declared
                        Packs = (family |> List.map fst) @ [ "Forms" ]
                        Family = family
                        Graph = None
                        Map = None
                        Read = read
                        Files = filesUnder GateReconcileTests.repoRoot
                        ListsFile = "selection.lists"
                        Command = "Select --paths p"
                    }

                let testFile = "src/ToolUp.Platform.Tests/AI/IngestionStatusStreamTests.fs"
                let binding = "ToolUp.Platform.Tests.AI.IngestionStatusStreamTests.tests"

                let m =
                    over [ "src/ToolUp.KnowledgeBase.Server/Server/IngestionStatusStream.fs"; testFile ] [ binding ]

                Expect.isFalse m.Forced (sprintf "forced: %A" m.Fired)
                // A unit carries one source, the first that admits it: declared.
                Expect.equal (unitsFrom Source.Declared m) [ "Platform/" + binding ] "the declared list"
                Expect.isEmpty (unitsFrom Source.Diffed m) "a declared unit was listed twice"

                Expect.equal
                    (unitsFrom Source.Diffed (over [ testFile ] []))
                    [ "Platform/" + binding ]
                    "undeclared, the test file's list is diffed"

                Expect.containsAll
                    (unitsFrom Source.Always m)
                    [
                        "Platform.PublicApi/ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests"
                        "Platform.Audit/" + RegistrationGuard
                        "Forms/*"
                    ]
                    "the always-on list in its own pack, every member's guard, the other packs whole"

                Expect.isEmpty m.UnresolvedDeclared "a declared binding was unresolved"
                Expect.isGreaterThan m.Skipped.Length 900 "the skipped lists are not named"

                Expect.isFalse
                    (List.contains "IngestionStatusStreamTests.tests" m.Skipped)
                    "the selected list is skipped"

                Expect.isFalse m.ClientTierMoved "a server change ran the ClientTier leg"

                Expect.isFalse
                    (System.Text.Json.JsonDocument.Parse(toJson m).RootElement.TryGetProperty("map")
                     |> fst)
                    "map omitted when None"

                let full = over [ testFile; "Directory.Build.props" ] [ binding ]
                Expect.isTrue full.Forced "Directory.Build.props did not force the full lane"
                Expect.exists full.Fired (fun f -> f.Rule = "msbuild-import") "the rule is not named"
        ]

        testList "the graph source — whole packs by the project graph" [
            testCase "a source compiled from the umbrella's folder belongs to the part that compiles it"
            <| fun () ->
                let graph =
                    projectGraph (fun p -> Map.tryFind p graphFiles) (graphPacks |> List.map snd)

                Expect.equal
                    (ownersOf graph "src/Umbrella/Server/B1.fs")
                    (set [ "src/PartB/PartB.fsproj" ])
                    "an item outranks the folder it sits in"

                Expect.equal
                    (ownersOf graph "src/Umbrella/README.md")
                    (set [ "src/Umbrella/Umbrella.fsproj" ])
                    "a file no item names is its folder's"

                Expect.equal
                    (ownersOf graph "src/Tests/InProcess/ATests.fs")
                    (set [ "src/Tests.A/Tests.A.fsproj" ])
                    "a test file is the pack's that compiles it, not the residue folder's"

                Expect.isEmpty (ownersOf graph "docs/x.md") "a path outside every project is owned by none"

                Expect.equal
                    (closureOf graph "src/Tests.B/Tests.B.fsproj")
                    (set [
                        "src/Tests.B/Tests.B.fsproj"
                        "src/PartB/PartB.fsproj"
                        "src/PartA/PartA.fsproj"
                        "src/Core/Core.fsproj"
                    ])
                    "the closure is the pack and everything it references"

            testCase "a diff confined to one part selects that part's pack and the packs above it, and skips the rest"
            <| fun () ->
                let m = graphOver [ "src/Umbrella/Server/B1.fs" ]
                Expect.isFalse m.Forced "forced"
                Expect.equal (selectedPacks m) [ "PB"; "R" ] "part B reaches its pack and the residue over the umbrella"
                Expect.equal (skippedPacks m) [ "PA"; "Other" ] "the pack below it and the unrelated pack run nothing"
                Expect.equal (unitsFrom Source.Graph m) [ "PB/*"; "R/*" ] "the selected packs run whole"
                Expect.equal m.Skipped [ "PA/*"; "Other/*" ] "the skipped packs are named"

                Expect.equal
                    m.Graph
                    (Some {
                        Selected = [ "PB", Some 7; "R", None ]
                        Skipped = [ "PA", None; "Other", None ]
                        Unowned = []
                    })
                    "the recorded case count rides beside each pack"

                let earlier = graphOver [ "src/Umbrella/Server/A1.fs" ]
                Expect.equal (selectedPacks earlier) [ "PA"; "PB"; "R" ] "part A is in every pack built over it"

            testCase "a test file selects only the pack that compiles it; an unowned path selects nothing"
            <| fun () ->
                let m = graphOver [ "src/Tests/InProcess/ATests.fs"; "docs/x.md" ]
                Expect.equal (selectedPacks m) [ "PA" ] "the test file's pack"
                Expect.equal (m.Graph |> Option.map _.Unowned) (Some [ "docs/x.md" ]) "the unowned path is named"

                Expect.stringContains
                    (String.concat "\n" (summaryLines m))
                    "unowned  docs/x.md"
                    "the summary does not name the unowned path"

            testCase "only the graph-blind forcing rules apply; the graph places the composition root itself"
            <| fun () ->
                Expect.isTrue (graphOver [ "Directory.Build.props" ]).Forced "an import did not force"
                let root = graphOver [ "src/ToolUp.Platform.Server/Server/ServerApp.fs" ]

                Expect.isEmpty
                    (rulesFiring "src/ToolUp.Platform.Server/Server/ServerApp.fs"
                     |> List.filter graphBlindRules.Contains)
                    "a blind rule"

                Expect.isFalse root.Forced "the composition root forced a graph selection"

            testCase "a release note is not an import: adding one forces nothing and the graph selects"
            <| fun () ->
                let code = graphOver [ "src/Umbrella/Server/B1.fs" ]
                let noted = graphOver [ "src/Umbrella/Server/B1.fs"; "release-notes/1234.md" ]
                Expect.isFalse noted.Forced (sprintf "a release note forced the full lane: %A" noted.Fired)
                Expect.isEmpty noted.Fired "a forcing rule fired on the release note"
                Expect.equal (selectedPacks noted) (selectedPacks code) "the note changed what the graph selects"
                Expect.equal (skippedPacks noted) (skippedPacks code) "the note changed what the graph skips"

                Expect.equal
                    (noted.Graph |> Option.map _.Unowned)
                    (Some [ "release-notes/1234.md" ])
                    "the note is an unowned path, which selects nothing"

                Expect.isTrue
                    (graphOver [ "src/Umbrella/Server/B1.fs"; "Directory.Build.props" ]).Forced
                    "falsifier: the same change with its note in the props forces the full lane"

            testCase "a held count is a record row: editing one forces nothing and the graph selects"
            <| fun () ->
                let code = graphOver [ "src/Umbrella/Server/B1.fs" ]
                let row = graphOver [ "src/Umbrella/Server/B1.fs"; "gate-exceptions.json" ]
                Expect.isFalse row.Forced (sprintf "a record row forced the full lane: %A" row.Fired)
                Expect.isEmpty row.Fired "a forcing rule fired on the record"
                Expect.equal (selectedPacks row) (selectedPacks code) "the row changed what the graph selects"
                Expect.equal (skippedPacks row) (skippedPacks code) "the row changed what the graph skips"

                Expect.equal
                    (row.Graph |> Option.map _.Unowned)
                    (Some [ "gate-exceptions.json" ])
                    "the record is an unowned path, which selects nothing"

                Expect.isTrue
                    (graphOver [ "src/Umbrella/Server/B1.fs"; "Build.fs" ]).Forced
                    "falsifier: the same change with its count held in the build script forces the full lane"

            testCase "the graph manifest says its source and reads back to itself"
            <| fun () ->
                let m = graphOver [ "src/Umbrella/Server/B1.fs"; "docs/x.md" ]
                let json = toJson m
                Expect.stringContains json "\"source\": \"graph\"" "source"

                Expect.isFalse
                    (System.Text.Json.JsonDocument.Parse(json).RootElement.TryGetProperty("map")
                     |> fst)
                    "map omitted when None"

                Expect.equal (ofJson json) (Ok m) "the manifest does not round-trip"

            testCase
                "acceptance: over the real tree, an Audit-part diff selects the Audit pack and skips the earlier parts' packs"
            <| fun () ->
                let over paths =
                    select {
                        Base = None
                        Head = None
                        Paths = paths
                        Declared = []
                        Packs = realPackProjects () |> List.map fst
                        Family = realFamily ()
                        Graph =
                            Some {
                                PackProjects = realPackProjects ()
                                Cases = Map.empty
                            }
                        Map = None
                        Read = realRead
                        Files = filesUnder GateReconcileTests.repoRoot
                        ListsFile = "selection.lists"
                        Command = "Select --source graph"
                    }

                let parts = [ "Remoting"; "Infra"; "Config"; "Scope"; "Jobs"; "Audit" ]
                let pack (part: string) = "Platform." + part

                // One source per part, as its project compiles it.
                for i, path in
                    [
                        0, "src/ToolUp.Platform.Server/Server/Remoting/MsgPack/TypeShape.fs"
                        4, "src/ToolUp.Platform.Server/Server/SseTraceContributor.fs"
                        5, "src/ToolUp.Platform.Server/Server/AuditFallbackStore.fs"
                    ] do
                    let m = over [ path ]
                    Expect.isFalse m.Forced (sprintf "%s forced: %A" path m.Fired)
                    let selected = selectedPacks m

                    for j, part in List.indexed parts do
                        if j < i then
                            Expect.contains
                                (skippedPacks m)
                                (pack part)
                                (sprintf "%s: %s should be skipped" path (pack part))
                        else
                            Expect.contains selected (pack part) (sprintf "%s: %s should be selected" path (pack part))

                    Expect.contains selected PlatformPack (sprintf "%s: the residue is built over every part" path)

                    Expect.contains
                        (unitsFrom Source.Always m)
                        "Platform.PublicApi/ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests"
                        "the approval gate is always on"

                // The composition root is the umbrella's: the residue, never a part's pack.
                let root = over [ "src/ToolUp.Platform.Server/Server/ServerApp.fs" ]
                Expect.isFalse root.Forced "the composition root forced a graph selection"
                Expect.contains (selectedPacks root) PlatformPack "the residue"

                for part in parts do
                    Expect.contains (skippedPacks root) (pack part) (sprintf "ServerApp.fs selected %s" (pack part))
        ]

        testList "the coverage map — the derived source and its rules" [
            for rule, fires, misses in mapRuleTable do
                testCase (sprintf "%s fires the full lane on its case and not on its near miss" rule)
                <| fun () ->
                    let m = fires ()
                    Expect.contains (firedRules m) rule (sprintf "%s did not fire" rule)
                    Expect.isTrue m.Forced "a fired map rule did not force the full lane"

                    Expect.isFalse
                        (List.contains rule (firedRules (misses ())))
                        (sprintf "%s fired on its near miss" rule)

            testCase "every rule a map adds has a row in the table, and none is checked without a map"
            <| fun () ->
                let pathRules = set ((forcingRules |> List.map _.Name) @ [ UnpinnedRule ])

                let added =
                    (fresh []).Checked
                    |> List.map fst
                    |> List.filter (pathRules.Contains >> not)
                    |> set

                Expect.equal added (mapRuleTable |> List.map (fun (r, _, _) -> r) |> set) "a map rule without a row"

                Expect.isTrue
                    ((selectOver [] []).Checked |> List.forall (fst >> pathRules.Contains))
                    "a selection with no map checked a map rule"

            testCase "acceptance: one KnowledgeBase server file runs a strict subset and names every skipped list"
            <| fun () ->
                let m = fresh [ kbFile ]
                Expect.isFalse m.Forced "a mapped server file forced the full lane"

                Expect.equal
                    (unitsFrom Source.Derived m)
                    [
                        "Platform/ToolUp.Platform.Tests.InProcess.AlphaTests.tests"
                        "Platform/Default"
                    ]
                    "the derived units are the lists whose recorded run executed the file"

                Expect.contains m.Lists "ToolUp.Platform.Tests.InProcess.AlphaTests.tests" "Alpha is not kept"
                Expect.contains m.Lists "Default" "the contract instance is not kept by its label"
                Expect.contains m.Skipped "BetaTests.tests" "Beta, which never ran the file, is not named as skipped"
                Expect.equal m.UnresolvedDerived [ "Default" ] "a label-only list is not marked unresolved"

                Expect.stringContains
                    (toJson m)
                    "\"skippedExact\": false"
                    "a label-only derived list leaves the skipped list exact"

            testCase "acceptance: Directory.Build.props runs the full lane whatever the map says, and says why"
            <| fun () ->
                let m = fresh [ kbFile; "Directory.Build.props" ]
                Expect.isTrue m.Forced "not forced"
                Expect.contains (firedRules m) "msbuild-import" "the rule is not named"
                Expect.isEmpty m.Skipped "a full lane skipped lists"

            testCase "a start-up file keeps its pack whole"
            <| fun () ->
                let m = fresh [ bootFile ]
                Expect.isFalse m.Forced "a start-up file forced the full lane"
                Expect.contains (unitsFrom Source.Derived m) "Platform/*" "the pack is not kept whole"
                Expect.contains m.Lists "Platform/*" "the lists file does not keep the residue whole"
                Expect.isEmpty m.Skipped "a pack kept whole named a skipped list"

            testCase "a start-up test source keeps the lists whose run executed it, and the whole pack when none did"
            <| fun () ->
                // A helper Alpha's run executed, initialised at start-up.
                let helper = "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs"
                let gamma = "src/ToolUp.Platform.Tests/InProcess/GammaTests.fs"

                let booted = {
                    syntheticMap with
                        Packs = [
                            {
                                syntheticMap.Packs.Head with
                                    Startup = List.sort [ bootFile; helper; gamma ]
                            }
                        ]
                }

                let m = mapOver booted (Some 1.0) [ helper ]
                let derived = unitsFrom Source.Derived m

                Expect.contains
                    derived
                    "Platform/ToolUp.Platform.Tests.InProcess.AlphaTests.tests"
                    "the list whose run executed it is not derived"

                Expect.isFalse (List.contains "Platform/*" derived) "a test source kept its pack whole"
                Expect.contains m.Skipped "BetaTests.tests" "Beta is not skipped"

                let only = mapOver booted (Some 1.0) [ gamma ]

                Expect.contains
                    (unitsFrom Source.Derived only)
                    "Platform/*"
                    "a start-up test source no run executed did not keep its pack whole"

            testCase "a shared test helper the map saw is derived, not forced; unseen, it still forces"
            <| fun () ->
                let helper = "src/ToolUp.Platform.Tests/InProcess/SharedFixtures.fs"
                Expect.contains (firedRules (selectOver [ helper ] [])) UnpinnedRule "without a map it forces"
                let m = fresh [ helper ]
                Expect.isFalse m.Forced "a helper the map saw forced the full lane"

                Expect.contains
                    (unitsFrom Source.Derived m)
                    "Platform/ToolUp.Platform.Tests.InProcess.AlphaTests.tests"
                    "the helper's list is not derived"

                let blind = {
                    syntheticMap with
                        Packs = [
                            {
                                syntheticMap.Packs.Head with
                                    Lists = []
                            }
                        ]
                }

                Expect.contains
                    (firedRules (mapOver blind (Some 1.0) [ helper ]))
                    UnpinnedRule
                    "a helper the map never saw did not force"

            testCase "a path the family neither compiles nor holds selects nothing and forces nothing"
            <| fun () ->
                let m = fresh [ "src/ToolUp.Forms.Server/Server/Forms.fs"; "docs/x.md" ]
                Expect.isFalse m.Forced "forced"
                Expect.isEmpty (unitsFrom Source.Derived m) "derived"

            testCase "a stale map forces, by age, by a tree outside the head's history, or by a missing family pack"
            <| fun () ->
                Expect.contains (firedRules (mapOver syntheticMap None [ kbFile ])) StaleMapRule "not in history"

                let missing =
                    select {
                        Base = None
                        Head = None
                        Paths = [ kbFile ]
                        Declared = []
                        Packs = [ PlatformPack; "Platform.Scope" ]
                        Family = [
                            PlatformPack, PlatformProgram
                            "Platform.Scope", "src/ToolUp.Platform.Tests.Scope/Program.fs"
                        ]
                        Graph = None
                        Map =
                            Some {
                                Map = syntheticMap
                                Digest = CoverageMap.digestOf syntheticMap
                                Path = CoverageMap.FileName
                                Age = Some(System.TimeSpan.FromDays 1.0)
                                FamilyProjects = [ residueProject ]
                            }
                        Read = fun p -> Map.tryFind p mapFiles
                        Files = fun _ -> []
                        ListsFile = "l"
                        Command = "c"
                    }

                Expect.contains (firedRules missing) StaleMapRule "a family pack the map lacks"

            testCase "the manifest names the map, its digest and age, and reads back to itself"
            <| fun () ->
                let m = fresh [ kbFile ]
                let json = toJson m
                Expect.stringContains json (CoverageMap.digestOf syntheticMap) "digest"
                Expect.stringContains json "\"ageHours\": 24" "ageHours"
                Expect.stringContains json "\"ageDays\": 1" "age"
                Expect.stringContains json "\"maxAgeDays\": 14" "bound"
                Expect.stringContains json "\"derived\": [" "derived"
                Expect.equal (ofJson json) (Ok m) "the manifest does not round-trip"
                let summary = String.concat "\n" (summaryLines m)
                Expect.stringContains summary (CoverageMap.digestOf syntheticMap) "the summary does not name the map"
                Expect.stringContains summary "1.0 days old (bound 14 days)" "the summary does not give the age"

                let lists =
                    TestLane.Lists.parse (TestLane.Lists.render (Some "m.json") (Some(mapLine m)) m.Forced m.Lists)

                Expect.equal lists.Map (Some(mapLine m)) "the lists file does not carry the map line"

            testCase "the map round-trips, its digest is of the content, and a hand edit is refused"
            <| fun () ->
                let text = CoverageMap.render syntheticMap
                Expect.equal (CoverageMap.parse text) (Ok(syntheticMap, CoverageMap.digestOf syntheticMap)) "round trip"

                Expect.isOk (CoverageMap.parse (text.Replace("\n", "\r\n"))) "a re-encoded line ending moved the digest"

                Expect.isError
                    (CoverageMap.parse (text.Replace("\"Beta\"", "\"Gamma\"")))
                    "a hand-edited map was accepted"

            testCase "a pack's record unions its processes' start-up sets and keeps list order"
            <| fun () ->
                let recorded (i: int) (startup: string list) : CoverageMap.Recorded = {
                    Row = "P"
                    Index = i
                    Count = 2
                    List = Some(list (sprintf "L%d" i) None [ "b.fs"; "a.fs"; "a.fs" ])
                    Startup = startup
                }

                let p =
                    CoverageMap.packOf "P" [ recorded 1 [ "y.fs" ]; recorded 0 [ "x.fs"; "y.fs" ] ]

                Expect.equal p.Startup [ "x.fs"; "y.fs" ] "start-up"
                Expect.equal (p.Lists |> List.map _.Label) [ "L0"; "L1" ] "order"
                Expect.equal p.Lists.Head.Files [ "a.fs"; "b.fs" ] "files"

                Expect.equal
                    (CoverageMap.parseRecorded (CoverageMap.renderRecorded (recorded 0 [ "x.fs" ])))
                    (Ok(recorded 0 [ "x.fs" ]))
                    "a process record does not round-trip"

            testCase "a document path is made repository-relative, and generated or outside paths are dropped"
            <| fun () ->
                Expect.equal (CoverageMap.relativeTo @"C:\r\w" @"c:\R\w\src\A\B.fs") (Some "src/A/B.fs") "root"
                Expect.equal (CoverageMap.relativeTo "/home/r" "/_/src/A/B.fs") (Some "src/A/B.fs") "deterministic"
                Expect.isNone (CoverageMap.relativeTo @"C:\r" @"C:\r\src\A\obj\Debug\X.fs") "obj"
                Expect.isNone (CoverageMap.relativeTo @"C:\r" @"D:\other\Y.fs") "outside"

            testCase
                "the recorder sees a method compiled inside its window, not one compiled before, and names its file"
            <| fun () ->
                CoverageMap.Recorder.start ()
                RecorderBefore.Touch() |> ignore
                CoverageMap.Recorder.flush ()
                let mark = CoverageMap.Recorder.mark ()
                RecorderBefore.Touch() |> ignore
                RecorderInside.Touch() |> ignore
                CoverageMap.Recorder.flush ()
                let before, ran = CoverageMap.Recorder.split mark
                let types (ms: (string * int) array) = ms |> Array.map fst |> set
                let inside = typeof<RecorderInside>.FullName
                let earlier = typeof<RecorderBefore>.FullName
                Expect.contains (types ran) inside "the method compiled in the window is not recorded in it"
                Expect.isFalse ((types ran).Contains earlier) "a method compiled before the window is recorded in it"
                Expect.contains (types before) earlier "a method compiled before the window is not recorded before it"

                Expect.contains
                    (CoverageMap.Recorder.resolve GateReconcileTests.repoRoot (ran |> Array.filter (fst >> (=) inside)))
                    "src/ToolUp.Platform.Build.Tests/AffectedLaneTests.fs"
                    "the recorded method's file is not named"
        ]

        testList "the keep — go-red proofs" [
            testCase "a failing case in a list NOT selected does not fail the lane, and is named as skipped"
            <| fun () ->
                match runLane [ "Healthy" ] with
                | Ok(keep, failing) ->
                    Expect.isEmpty failing "the unselected failing list ran"

                    Expect.equal
                        (keep.Skipped |> List.choose TestLaneFilter.labelOf)
                        [ "Injected"; "Group" ]
                        "the skipped lists are not named"
                | Error why -> failtest why

            testCase "the same case in a declared list fails the lane"
            <| fun () ->
                match runLane [ "Healthy"; "Injected" ] with
                | Ok(_, failing) ->
                    Expect.equal
                        failing
                        [ "Synthetic.Tests/Injected/fails on purpose" ]
                        "the selected failure did not fail"
                | Error why -> failtest why

            testCase "a declared name matching no list is red, never an empty run"
            <| fun () ->
                match runLane [ "Healthy"; "No such list" ] with
                | Ok _ -> failtest "an unmatched name was accepted"
                | Error why -> Expect.stringContains why "No such list" "the unmatched name is not named"

            testCase "a lists file naming nothing is refused by its reader"
            <| fun () ->
                let path = Path.GetTempFileName()

                try
                    File.WriteAllText(path, "# only a comment\n")
                    let before = System.Environment.GetEnvironmentVariable TestLane.ListsVariableName
                    System.Environment.SetEnvironmentVariable(TestLane.ListsVariableName, path)

                    try
                        match TestLane.Lists.read () with
                        | Ok _ -> failtest "an empty lists file was accepted"
                        | Error why -> Expect.stringContains why "names no list" "the refusal does not say why"
                    finally
                        System.Environment.SetEnvironmentVariable(TestLane.ListsVariableName, before)
                finally
                    File.Delete path

            testCase "a binding nested in a sequenced group keeps the group"
            <| fun () ->
                match runLane [ "Synthetic.Tests.Inner.grouped" ] with
                | Ok(keep, failing) ->
                    Expect.isEmpty failing "a failure ran"

                    Expect.equal
                        (keep.Kept |> List.choose (snd >> TestLaneFilter.labelOf))
                        [ "Group" ]
                        "the group was not kept"
                | Error why -> failtest why

            testCase "`*` keeps every list, so a forced selection runs whole"
            <| fun () ->
                match runLane [ "*" ] with
                | Ok(keep, failing) ->
                    Expect.isEmpty keep.Skipped "a list was skipped"
                    Expect.equal failing [ "Synthetic.Tests/Injected/fails on purpose" ] "the failing list did not run"
                | Error why -> failtest why

            testCase "the binding resolver reads a real binding by its full and its short name"
            <| fun () ->
                let resolve =
                    TestLaneFilter.bindingResolver (System.Reflection.Assembly.GetExecutingAssembly())

                let expected = PureLaneTests.tests

                for name in [ "ToolUp.Platform.Build.Tests.PureLaneTests.tests"; "PureLaneTests.tests" ] do
                    match resolve name with
                    | Some t ->
                        Expect.isTrue
                            (obj.ReferenceEquals(t, expected))
                            (sprintf "%s is not the registered object" name)
                    | None -> failtestf "%s did not resolve" name

                Expect.isNone
                    (resolve "ToolUp.Platform.Build.Tests.PureLaneTests.noSuchBinding")
                    "a missing member resolved"
        ]

        testList "selection manifest wire schema" [
            testCase "base/head, all four source tokens, forcingChecked, forced object, and unknown-tree map ageHours"
            <| fun () ->
                let unforcedWithAllSources =
                    select {
                        Base = Some "1111111111111111111111111111111111111111"
                        Head = Some "2222222222222222222222222222222222222222"
                        Paths = [ "src/ToolUp.Platform.Tests/InProcess/BetaTests.fs"; kbFile ]
                        Declared = [ "Platform/ToolUp.Platform.Tests.InProcess.GammaTests.tests" ]
                        Packs = [ PlatformPack; "Forms" ]
                        Family = []
                        Graph = None
                        Map =
                            Some {
                                Map = syntheticMap
                                Digest = CoverageMap.digestOf syntheticMap
                                Path = CoverageMap.FileName
                                Age = Some(System.TimeSpan.FromHours 5.2)
                                FamilyProjects = []
                            }
                        Read = fun p -> Map.tryFind p mapFiles
                        Files = fun _ -> []
                        ListsFile = "selection.lists"
                        Command = "Select --base a --head b --out m.json"
                    }

                let unforcedJson = toJson unforcedWithAllSources
                use unforcedDoc = System.Text.Json.JsonDocument.Parse unforcedJson
                let uRoot = unforcedDoc.RootElement
                Expect.equal (uRoot.GetProperty("base").GetString()) "1111111111111111111111111111111111111111" "base"
                Expect.equal (uRoot.GetProperty("head").GetString()) "2222222222222222222222222222222222222222" "head"
                Expect.isFalse (uRoot.TryGetProperty("forced") |> fst) "forced omitted when unforced"

                Expect.equal
                    (uRoot.GetProperty("command").GetString())
                    "Select --base a --head b --out m.json"
                    "command"

                let mapEl = uRoot.GetProperty "map"
                Expect.equal (mapEl.GetProperty("digest").GetString()) (CoverageMap.digestOf syntheticMap) "map digest"
                Expect.equal (mapEl.GetProperty("ageHours").GetInt32()) 5 "map ageHours"
                Expect.isGreaterThan (uRoot.GetProperty("forcingChecked").GetArrayLength()) 0 "forcingChecked populated"

                let sources =
                    [
                        for el in uRoot.GetProperty("units").EnumerateArray() -> el.GetProperty("source").GetString()
                    ]
                    |> set

                Expect.equal
                    sources
                    (set [ "declared"; "diffed"; "derived"; "always" ])
                    "all four canonical source tokens"

                Expect.equal (ofJson unforcedJson) (Ok unforcedWithAllSources) "unforced round-trip"

                let forcedMulti =
                    select {
                        Base = None
                        Head = None
                        Paths = [ "Build.fs"; "Directory.Build.props" ]
                        Declared = []
                        Packs = [ PlatformPack; "Forms" ]
                        Family = []
                        Graph = None
                        Map =
                            Some {
                                Map = syntheticMap
                                Digest = CoverageMap.digestOf syntheticMap
                                Path = CoverageMap.FileName
                                Age = None
                                FamilyProjects = []
                            }
                        Read = fun p -> Map.tryFind p mapFiles
                        Files = fun _ -> []
                        ListsFile = "selection.lists"
                        Command = "Select --paths p.txt --out m.json"
                    }

                let forcedJson = toJson forcedMulti
                use forcedDoc = System.Text.Json.JsonDocument.Parse forcedJson
                let fRoot = forcedDoc.RootElement
                Expect.equal (fRoot.GetProperty("base").GetString()) "" "paths mode base"
                Expect.equal (fRoot.GetProperty("head").GetString()) "paths" "paths mode head"
                let forcedEl = fRoot.GetProperty "forced"
                Expect.isNonEmpty (forcedEl.GetProperty("rule").GetString()) "forced.rule"
                Expect.isNonEmpty (forcedEl.GetProperty("path").GetString()) "forced.path"

                Expect.isGreaterThanOrEqual
                    (fRoot.GetProperty("map").GetProperty("ageHours").GetInt32())
                    0
                    "non-negative ageHours even when Age = None"

                Expect.isFalse (forcedJson.Contains ": null") "no JSON null anywhere"
                Expect.equal (ofJson forcedJson) (Ok forcedMulti) "forced multi round-trip"
        ]
    ]