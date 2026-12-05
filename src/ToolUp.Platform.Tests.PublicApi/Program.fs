// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.PublicApiPack

open System.Reflection
open System.Threading
open Expecto
open ToolUp.Platform.Tests.Contracts.PublicApiApproval
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.Support

/// The explicitly-enumerated list this pack runs: the public-API approval gate, over the built
/// assemblies of every packable project. Which list is in which pack, and why:
/// docs/migrations/1194-platform-pack-partition.md. `[<Tests>]` alone does NOT get a list into this
/// run, which is why the registration guard runs over it.
let private registeredTests =
    testList "ToolUp.Platform.Tests.PublicApi" [ PublicApiApprovalTests.tests ]

/// Announces each per-assembly case on the console as it starts, so a long run reads as progress
/// rather than a hang. The index is the order cases START in (they may run in parallel); the
/// total is the packable set. Other cases are left untouched.
let private withProgress (tests: Test) : Test =
    let names =
        discoverPackable (repoRoot ()) |> List.map (fun a -> a.Name) |> Set.ofList

    let total = Set.count names
    let started = ref 0

    let wrap (announce: unit -> unit) (code: TestCode) : TestCode =
        match code with
        | Sync f ->
            Sync(fun () ->
                announce ()
                f ())
        | SyncWithCancel f ->
            SyncWithCancel(fun ct ->
                announce ()
                f ct)
        | Async a ->
            Async(
                async {
                    announce ()
                    return! a
                }
            )
        | other -> other

    // Walk the tree and wrap only a labelled leaf whose label IS a packable assembly's name,
    // leaving every label, grouping and focus state as it was.
    let rec walk (t: Test) : Test =
        match t with
        | TestLabel(label, TestCase(code, focus), state) when names.Contains label ->
            let announce () =
                eprintfn "%s" (progressLine (Interlocked.Increment started) total label)

            TestLabel(label, TestCase(wrap announce code, focus), state)
        | TestLabel(label, inner, state) -> TestLabel(label, walk inner, state)
        | TestList(children, state) -> TestList(List.map walk children, state)
        | Test.Sequenced(method, inner) -> Test.Sequenced(method, walk inner)
        | TestCase _ -> t

    walk tests

let private deliberatelyUnregistered: TestRegistrationGuard.Exemption list = []

/// The pack's measured slow lists. The rule, and how to re-derive it, are
/// beside the residue pack's declaration in src/ToolUp.Platform.Tests/Program.fs.
let private laneDeclaration: TestLaneFilter.LaneDeclaration = {
    Slow = []
    // No list here is audited to the `pure` standard (no filesystem, process,
    // socket or environment variable), so that lane runs the guard alone.
    Pure = []
}

/// The guard's floor is a LOWER BOUND on the `[<Tests>]` bindings its sweep
/// finds (about 85 % of them), so adding a list never needs an edit here.
[<EntryPoint>]
let main argv =
    PackEntry.run
        {
            Row = "Platform.PublicApi"
            Assembly = Assembly.GetExecutingAssembly()
            GuardFloor = 1
            Exemptions = deliberatelyUnregistered
            Lanes = laneDeclaration
            Registered = withProgress registeredTests
        }
        argv