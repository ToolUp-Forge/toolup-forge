// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// This pack finds its lists by reflection; the affected-lane selector, which
/// runs before anything is built, finds them in the sources. The two readings
/// are held equal here, because a list only the pack sees is one no selection
/// can name, and one only the selector sees is a name the pack refuses.
module ToolUp.Platform.Tests.InProcess.DiscoveredListsTests

open System.IO
open System.Reflection
open Expecto
open ToolUp.Forge
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Support

let tests =
    testList "discovered lists" [
        testCase "the selector reads the lists the pack discovers"
        <| fun () ->
            let root = ArchitectureFitness.repoRoot ()
            let full (relative: string) = Path.Combine(root, relative)

            let read (relative: string) =
                if File.Exists(full relative) then
                    Some(File.ReadAllText(full relative))
                else
                    None

            let program = TestLane.Selection.PlatformProgram

            let elsewhere: PackEntry.RunElsewhere list =
                read program
                |> Option.defaultValue ""
                |> TestLane.Selection.listsRunElsewhere
                |> List.map (fun (m, pack) -> { Module = m; Pack = pack })

            let asm = Assembly.GetExecutingAssembly()

            let resolve = TestLaneFilter.bindingResolver asm

            // Nothing is named, so the lists `Program.fs` groups are found too.
            let discovered = PackEntry.discover asm elsewhere (testList "" [])

            let selectable =
                TestLane.Selection.packRegistrations read (TestLane.Selection.filesUnder root) program
                |> List.filter (fun r -> not r.Applied)
                |> List.map (fun r ->
                    let name = r.ModuleRef + "." + r.Binding
                    name, resolve name)

            // Compared by identity: two bindings may name one list.
            let notIn (others: Test list) (value: Test) =
                not (others |> List.exists (fun o -> obj.ReferenceEquals(o, value)))

            Expect.isGreaterThan discovered.Length 500 "discovery found the pack's lists"

            Expect.equal
                (discovered
                 |> List.filter (snd >> notIn (selectable |> List.choose snd))
                 |> List.map fst)
                []
                "a list the selector cannot see: annotate its binding (`let tests: Test = …`), at the top level of its file's module"

            Expect.equal
                (selectable
                 |> List.filter (snd >> Option.forall (notIn (discovered |> List.map snd)))
                 |> List.map fst)
                []
                "a name the selector takes for a list and the pack does not: rename the binding, or make it private"
    ]