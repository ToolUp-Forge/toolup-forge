// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The entry point every pack of the Platform family shares.
///
/// The Platform test pack is partitioned by server part: one pack per part,
/// the umbrella's pack as the residue, and the public-API approval gate's own
/// pack (docs/migrations/1194-platform-pack-partition.md). Each pack runs the
/// same three steps over its own registered list, and they live here once:
///
/// 1. the registration guard, over everything the pack REGISTERS, in every lane
///    (an unregistered `[<Tests>]` binding fails loud);
/// 2. the lane filter, over what RUNS, applied after the guard, so the guard
///    never sees a lane's projection;
/// 3. under the `affected` lane, the pack's share of the lists file (its
///    `<row>/<list>` entries, and for the residue the unqualified ones), with
///    an account of what it kept and skipped printed before anything runs.
///
/// Every pack runs sequenced by default: Expecto deadlocks when parallel tests
/// write to the console. `--parallel` still overrides (see
/// docs/platform/testing-conventions.md).
module ToolUp.Platform.Tests.Support.PackEntry

open System.Collections.Generic
open System.Reflection
open Expecto
open ToolUp.Forge

/// What one pack declares about itself.
type Pack = {
    /// The pack's gate-manifest row, which a lists-file entry `<row>/<list>` names.
    Row: string
    /// The pack's own assembly, which the guard sweeps for `[<Tests>]` bindings.
    Assembly: Assembly
    /// A lower bound on the bindings the guard's sweep finds, so a sweep gone
    /// blind fails rather than passing vacuously.
    GuardFloor: int
    /// The `[<Tests>]` bindings this pack deliberately does not run, each with its reason.
    Exemptions: TestRegistrationGuard.Exemption list
    /// The pack's measured slow lists and audited pure lists.
    Lanes: TestLaneFilter.LaneDeclaration
    /// The list the pack runs.
    Registered: Test
}

let private describe (tree: Test) =
    sprintf
        "%s — %d case(s)"
        (TestLaneFilter.labelOf tree |> Option.defaultValue "<unlabelled list>")
        (TestLaneFilter.caseCount tree)

/// Every node of `tree`, itself included, by physical identity.
let private nodesOf (tree: Test) : HashSet<Test> =
    let seen = HashSet<Test>(HashIdentity.Reference)

    let rec walk (t: Test) =
        if seen.Add t then
            match t with
            | TestCase _ -> ()
            | TestList(tests, _) -> tests |> Seq.iter walk
            | TestLabel(_, inner, _) -> walk inner
            | Test.Sequenced(_, inner) -> walk inner

    walk tree
    seen

/// Every public static `Test` value of `asm`, by the name a lists file gives
/// it (`Namespace.Module.binding`, as the source spells the module), in name
/// order.
let private testValues (asm: Assembly) : (string * Test) list =
    let types =
        try
            asm.GetTypes()
        with :? ReflectionTypeLoadException as ex ->
            ex.Types |> Array.filter (isNull >> not)

    // The compiler adds `Module` to a module that shares its name with a type.
    let sourceName (t: System.Type) =
        let suffixed =
            t.GetCustomAttributes(typeof<CompilationRepresentationAttribute>, false)
            |> Array.exists (fun a ->
                (a :?> CompilationRepresentationAttribute).Flags.HasFlag CompilationRepresentationFlags.ModuleSuffix)

        let full = t.FullName.Replace('+', '.')

        if suffixed then
            full.Substring(0, full.Length - "Module".Length)
        else
            full

    [
        for t in types do
            if not (t.FullName.Contains "<" || t.FullName.Contains "$" || t.FullName.Contains "@") then
                for p in t.GetProperties(BindingFlags.Public ||| BindingFlags.Static) do
                    if p.PropertyType = typeof<Test> && p.GetIndexParameters().Length = 0 then
                        match p.GetValue null with
                        | :? Test as v -> yield sourceName t + "." + p.Name, v
                        | _ -> ()
    ]
    |> List.sortWith (fun (a, _) (b, _) -> System.String.CompareOrdinal(a, b))

/// The `Namespace.Module.binding` whose value is `child` or lies inside it,
/// read by physical identity off the pack's static `Test` members.
let private bindingOf (asm: Assembly) (child: Test) : string option =
    let inside = nodesOf child

    testValues asm
    |> List.filter (fun (_, v) -> inside.Contains v)
    |> List.sortBy (fun (_, v) -> not (obj.ReferenceEquals(v, child)))
    |> List.tryHead
    |> Option.map fst

/// A module this assembly compiles whose lists another pack runs: this pack's
/// tests borrow its fixtures. `Pack` is that pack's gate-manifest row.
type RunElsewhere = { Module: string; Pack: string }

/// The lists of `asm` that nothing names: every public `Test` value that
/// `named` does not hold already, that no other such value is built from, and
/// whose module is not in `elsewhere`. In name order, so the run does not
/// depend on the order the files compile in.
let discover (asm: Assembly) (elsewhere: RunElsewhere list) (named: Test) : (string * Test) list =
    let values = testValues asm
    let moduleOf (name: string) = name.Substring(0, name.LastIndexOf '.')
    let modules = values |> List.map (fst >> moduleOf) |> set

    match elsewhere |> List.filter (fun e -> not (modules.Contains e.Module)) with
    | [] -> ()
    | stale ->
        failwithf
            "%s leaves module(s) to another pack that hold no list here; delete the entry: %s"
            (asm.GetName().Name)
            (stale |> List.map _.Module |> String.concat ", ")

    let leftOut = elsewhere |> List.map _.Module |> set
    let held = nodesOf named

    for _, v in values do
        held.UnionWith(nodesOf v |> Seq.filter (fun n -> not (obj.ReferenceEquals(n, v))))

    // `Add` is false for a value a second binding also names.
    values
    |> List.filter (fun (name, v) -> not (leftOut.Contains(moduleOf name)) && held.Add v)

/// `named` (a `testList "<pack>" [ … ]`) with the lists `discover` finds
/// appended, so a new test file joins the pack without an entry anywhere.
///
/// The affected-lane selector reads the same lists off the sources
/// (`TestLane.Selection.packRegistrations`); it knows a discovering pack by this
/// call in its `Program.fs`, and reads `elsewhere` there.
let withDiscovered (asm: Assembly) (elsewhere: RunElsewhere list) (named: Test) : Test =
    match named with
    | TestLabel(label, TestList(children, listState), labelState) ->
        TestLabel(
            label,
            TestList(List.ofSeq children @ (discover asm elsewhere named |> List.map snd), listState),
            labelState
        )
    | TestCase _
    | TestList _
    | TestLabel _
    | Test.Sequenced _ -> invalidArg (nameof named) "the pack's root is not `testList \"<pack>\" [ … ]`"

/// Record one registered list's coverage (`CoverageMap`): run the list the
/// request names alone, and write which sources its run executed, and which
/// the pack's start-up did. The variables are cleared first, so a child
/// process a list starts is not recorded as this one.
let private record (pack: Pack) (argv: string array) (outDir: string) : int =
    let index =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable CoverageMap.ListVariableName) with
        | true, i -> i
        | _ -> 0

    let root =
        match System.Environment.GetEnvironmentVariable CoverageMap.RootVariableName with
        | null
        | "" -> System.Environment.CurrentDirectory
        | r -> r

    for v in
        [
            CoverageMap.OutVariableName
            CoverageMap.ListVariableName
            CoverageMap.RootVariableName
            CoverageMap.StartupHooksVariableName
        ] do
        System.Environment.SetEnvironmentVariable(v, null)

    if not (CoverageMap.Recorder.running ()) then
        eprintfn
            "%s is set but the recorder is not running: start the pack with %s naming ToolUp.Platform.Tests.Support.dll, or what its start-up executed is lost."
            CoverageMap.OutVariableName
            CoverageMap.StartupHooksVariableName

        2
    else
        let everything: TestLane.Lists.File = {
            Manifest = None
            Map = None
            Everything = true
            Names = []
        }

        let children =
            match TestLaneFilter.resolveKeep (fun _ -> None) everything pack.Registered with
            | Ok k -> k.Kept |> List.map snd
            | Error _ -> []

        let mark = CoverageMap.Recorder.mark ()

        let list, exit =
            match List.tryItem index children with
            | None -> None, 0
            | Some child ->
                let clock = System.Diagnostics.Stopwatch.StartNew()

                let exit =
                    runTestsWithCLIArgs [ CLIArguments.Sequenced ] argv (testList pack.Row [ child ])

                clock.Stop()

                Some {
                    CoverageMap.ListRecord.Label =
                        TestLaneFilter.labelOf child |> Option.defaultValue "<unlabelled list>"
                    CoverageMap.ListRecord.Binding = bindingOf pack.Assembly child
                    CoverageMap.ListRecord.Seconds = System.Math.Round(clock.Elapsed.TotalSeconds, 1)
                    CoverageMap.ListRecord.Failed = exit <> 0
                    CoverageMap.ListRecord.Files = []
                },
                exit

        CoverageMap.Recorder.flush ()
        let startup, ran = CoverageMap.Recorder.split mark

        let recorded: CoverageMap.Recorded = {
            Row = pack.Row
            Index = index
            Count = children.Length
            List =
                list
                |> Option.map (fun l -> {
                    l with
                        Files = CoverageMap.Recorder.resolve root ran
                })
            Startup = CoverageMap.Recorder.resolve root startup
        }

        System.IO.Directory.CreateDirectory outDir |> ignore

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(outDir, sprintf "%s-%d.json" pack.Row index),
            CoverageMap.renderRecorded recorded
        )

        exit

/// Run `pack` under the lane this process reads.
let private runLane (pack: Pack) (argv: string array) : int =
    // The lists the lane names (the `affected` lane's file, the `prose` lane's
    // declared lists), resolved against the registered list once, so the tree
    // that runs and the account printed of it are one resolution.
    let lanesLists = TestLane.Lists.forLane TestLane.current

    let affectedKeep =
        lanesLists
        |> Option.map (
            Result.bind (fun (_, lists) ->
                TestLaneFilter.resolveKeep
                    (TestLaneFilter.bindingResolver pack.Assembly)
                    (TestLane.Lists.forPack pack.Row lists)
                    pack.Registered)
        )

    let map =
        match lanesLists with
        | Some(Ok(_, lists)) -> lists.Map |> Option.defaultValue "none"
        | _ -> "none"

    match affectedKeep with
    | Some(Error why) ->
        eprintfn "%s" why
        2
    | _ ->
        let keep =
            match affectedKeep with
            | Some(Ok k) -> Some k
            | Some(Error _)
            | None -> None

        let dropped =
            TestLaneFilter.droppedIn TestLane.current pack.Lanes keep pack.Registered

        // Silent under `full` (the default), so the shipping gate's output is
        // unchanged; any other lane names itself and what it left out.
        TestLane.announce (
            sprintf
                "%d case(s) in %d registered list(s) are not in this run"
                (dropped |> List.sumBy TestLaneFilter.caseCount)
                (List.length dropped)
        )

        match keep with
        | Some k ->
            printfn
                "  kept %d list(s), %d case(s); skipped %d list(s); map: %s"
                k.Kept.Length
                (k.Kept |> List.sumBy (snd >> TestLaneFilter.caseCount))
                k.Skipped.Length
                map

            for line, tree in k.Kept do
                printfn "  kept     %s  [%s]" (describe tree) line

            for tree in k.Skipped do
                printfn "  skipped  %s" (describe tree)
        | None -> ()

        let guarded =
            TestRegistrationGuard.withGuardExempting pack.Assembly pack.GuardFloor pack.Exemptions pack.Registered
            |> TestLaneFilter.forLaneIn TestLane.current pack.Lanes keep pack.Registered

        runTestsWithCLIArgs [ CLIArguments.Sequenced ] argv guarded

/// Run `pack` under the lane this process reads, and return the exit code;
/// or, with `TOOLUP_COVERAGE_OUT` set, record one list's coverage.
let run (pack: Pack) (argv: string array) : int =
    match System.Environment.GetEnvironmentVariable CoverageMap.OutVariableName with
    | null
    | "" -> runLane pack argv
    | outDir -> record pack argv outDir