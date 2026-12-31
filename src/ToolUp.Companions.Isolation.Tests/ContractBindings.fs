// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Phase 687 — the contract-pack bindings that make the two seams this
/// phase touches PROVEN replaceable (GP 12: a portable interface is not
/// proven until a second implementation runs the same pack):
///
///   * `ICompanionIsolationContract` over both implementations of the
///     seam — in-process and out-of-process — so the promise that a
///     caller cannot tell them apart on a well-behaved entry point is a
///     law, not a description;
///   * `IDerivativeRendererContract` over the isolated Skia renderer,
///     whose in-process twin binds the same pack from the Platform pack.
module ToolUp.Companions.Isolation.Tests.ContractBindings

open System
open Expecto
open ToolUp.AssetStore
open ToolUp.Companions.Isolation
open ToolUp.Companions.Isolation.Tests.Entries
open ToolUp.Platform.Tests.Contracts

let private generous = {
    Timeout = TimeSpan.FromSeconds 60.0
    MemoryCap = Some(512L * 1024L * 1024L)
}

/// What the shared laws leave open: an `OutOfMemoryException` that ends an
/// entry point is the memory cap where one was set, and an ordinary managed
/// failure where none was.
let private outOfMemoryLaws =
    let run (isolation: ICompanionIsolation) =
        CompanionIsolation.run<WrappedOutOfMemoryEntry> isolation { Args = []; Input = [||] }
        |> Async.RunSynchronously

    testList "an OutOfMemoryException out of an entry point" [
        testCase "under a cap it is MemoryCapExceeded"
        <| fun () ->
            match run (ProcessIsolation.create generous) with
            | Error(IsolationRefusal.MemoryCapExceeded(cap, _)) ->
                Expect.equal (Some cap) generous.MemoryCap "the cap it was run under"
            | other -> failtestf "expected MemoryCapExceeded; got %A" other

        for name, isolation in
            [
                "InProcessIsolation", InProcessIsolation.instance
                "ProcessIsolation without a cap", ProcessIsolation.create { generous with MemoryCap = None }
            ] do
            testCase $"{name}: it is EntryFailed, like any other raise"
            <| fun () ->
                match run isolation with
                | Error(IsolationRefusal.EntryFailed message) ->
                    Expect.stringContains message "the parse failed" "the exception's message is carried"
                | other -> failtestf "expected EntryFailed; got %A" other
    ]

let tests =
    testList "Phase 687 — contract-pack bindings" [
        ICompanionIsolationContract.tests "InProcessIsolation" (fun () -> InProcessIsolation.instance)
        ICompanionIsolationContract.tests "ProcessIsolation" (fun () -> ProcessIsolation.create generous)
        IDerivativeRendererContract.tests "IsolatedSkiaDerivativeRenderer (through the worker)" (fun () ->
            IsolatedSkiaDerivativeRenderer.create (ProcessIsolation.create generous))
        outOfMemoryLaws
    ]