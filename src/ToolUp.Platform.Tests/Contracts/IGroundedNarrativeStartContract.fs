// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IGroundedNarrativeStartContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Compose

// ─── IGroundedNarrativeStart contract pack ───────────────────────────
//
// The laws any run started in two steps holds — the shipped run, and any run
// that wraps it (the offence learning decorator is the second
// implementation). A run that cannot start ends at its start: `Error` with
// the outcome its run would answer, never a continuation, and never a raise.
// Where the start is also a run, starting then finishing with the request's
// moves answers what the run answers. And it holds no state between
// invocations (GP 12 rule 4): the same request starts alike.
//
// `factory` builds the run over a composition that registers
// `registeredKey`, with a gate and a provider composed.

let private request (runKey: string) (scope: ResolvedScope) : GroundedNarrativeRequest = {
    RunKey = runKey
    Scope = scope
    Access = None
    Trigger = "contract"
    Moves = []
}

let private ended (started: Result<_, GroundedNarrativeOutcome>) : GroundedNarrativeOutcome option =
    match started with
    | Error outcome -> Some outcome
    | Ok _ -> None

let tests (name: string) (registeredKey: string) (scope: ResolvedScope) (factory: unit -> IGroundedNarrativeStart) =
    let startOf (key: string) (scope: ResolvedScope) =
        (factory ()).Start(request key scope) |> Async.RunSynchronously

    testList $"{name} — IGroundedNarrativeStart contract" [

        test "a run key nothing registered ends at its start with its reason, and does not raise" {
            let unknown = "unregistered-" + Guid.NewGuid().ToString "N"

            match ended (startOf unknown scope) with
            | Some(GroundedNarrativeFailed reason) -> Expect.stringContains reason unknown "the reason names the key"
            | other ->
                failtestf "an unregistered run key must end at its start as GroundedNarrativeFailed, got %A" other
        }

        test "the anonymous scope ends at its start, and does not raise" {
            Expect.isSome
                (ended (startOf registeredKey ResolvedScope.anonymous))
                "a grounded run never starts without a resolved scope"
        }

        test "a start that ends answers what the run answers" {
            let unknown = "unregistered-" + Guid.NewGuid().ToString "N"

            match box (factory ()) with
            | :? IGroundedNarrativeRun as run ->
                Expect.equal
                    (ended (startOf unknown scope))
                    (Some(run.Run(request unknown scope) |> Async.RunSynchronously))
                    "the start's outcome is the run's"
            | _ -> ()
        }

        test "the same failing request starts alike on a fresh run (no state between invocations)" {
            let unknown = "unregistered-" + Guid.NewGuid().ToString "N"
            Expect.equal (ended (startOf unknown scope)) (ended (startOf unknown scope)) "two starts, one answer"
        }
    ]