// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IScopedCitableReferenceKindContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.VectorKnowledgeTypes

// ─── IScopedCitableReferenceKind contract pack ───────────────────────
//
// Parametrised laws for any `IScopedCitableReferenceKind`: a citable
// reference kind whose references are read only under a scope the platform
// resolved, judged for disclosure at the surface the reader names.
//
//   1. The plain `Resolve` cannot read a store keyed on a resolved scope
//      from a scope id, so it answers `Unresolved` for every reference —
//      the ones `ResolveIn` finds current included.
//   2. Through `ResolveIn`, a reference the scope holds and the principal
//      may see at the surface resolves `Current` with at least one
//      rendering, its canonical rendering first.
//   3. A reference the principal may not see at the surface resolves
//      `Withheld`, naming a policy and never a rendering.
//   4. A reference the scope does not hold — unknown, malformed, empty —
//      resolves `Unresolved`.
//   5. A reference current in the scope is never current read in another
//      scope (GP 4).
//   6. The kind holds no state between calls (GP 12 rule 4): the same
//      reference resolves alike twice.
//
// The factory hands back a fresh harness, so concurrent runs cannot
// interfere.

/// What a binding supplies. Reference ids are the part after the `:`.
type ScopedCitableReferenceKindHarness = {
    Kind: IScopedCitableReferenceKind
    Scope: ResolvedScope
    /// A scope that holds none of the references below.
    OtherScope: ResolvedScope
    Principal: string
    Surface: FactEgressSurface
    /// References `Scope` holds that `Principal` may see at `Surface`. Non-empty.
    Current: string list
    /// References `Scope` holds that `Principal` may not see at `Surface`.
    Withheld: string list
    /// References `Scope` does not hold. Non-empty.
    Unresolved: string list
}

let private resolveIn (h: ScopedCitableReferenceKindHarness) (scope: ResolvedScope) (referenceId: string) =
    h.Kind.ResolveIn(scope, h.Principal, h.Surface, referenceId)

let tests (name: string) (factory: unit -> ScopedCitableReferenceKindHarness) =
    testList $"{name} — IScopedCitableReferenceKind contract" [

        testCaseAsync "the plain Resolve answers unresolved, even for a reference the scoped face finds current"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Current "the binding names a current reference"

            for referenceId in h.Current @ h.Withheld @ h.Unresolved do
                let! plain = h.Kind.Resolve(h.Scope.ScopeId, h.Principal, referenceId)
                Expect.equal plain CitableReferenceUnresolved $"'{referenceId}' through the plain face"
        }

        testCaseAsync "a reference the scope holds and the principal may see resolves current, rendering first"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Current "the binding names a current reference"

            for referenceId in h.Current do
                match! resolveIn h h.Scope referenceId with
                | CitableReferenceCurrent(rendering :: _, _) ->
                    Expect.isFalse (String.IsNullOrWhiteSpace rendering) $"{referenceId}: a canonical rendering"
                | other -> failtestf "%s must resolve current with a rendering, got %A" referenceId other
        }

        testCaseAsync "a reference the principal may not see at the surface is withheld by a named policy"
        <| async {
            let h = factory ()

            for referenceId in h.Withheld do
                match! resolveIn h h.Scope referenceId with
                | CitableReferenceWithheld policyRef ->
                    Expect.isFalse (String.IsNullOrWhiteSpace policyRef) $"{referenceId}: the policy is named"
                | other -> failtestf "%s must be withheld, got %A" referenceId other
        }

        testCaseAsync "a reference the scope does not hold is unresolved"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Unresolved "the binding names references the scope does not hold"

            for referenceId in h.Unresolved @ [ "" ] do
                let! resolution = resolveIn h h.Scope referenceId
                Expect.equal resolution CitableReferenceUnresolved $"'{referenceId}' is unresolved"
        }

        testCaseAsync "a reference current in its scope is not current read in another scope"
        <| async {
            let h = factory ()
            Expect.notEqual h.OtherScope.ScopeId h.Scope.ScopeId "the other scope is another scope"

            for referenceId in h.Current @ h.Withheld do
                match! resolveIn h h.OtherScope referenceId with
                | CitableReferenceCurrent _ -> failtestf "%s resolved current in another scope" referenceId
                | _ -> ()
        }

        testCaseAsync "the same reference resolves alike twice"
        <| async {
            let h = factory ()

            for referenceId in h.Current @ h.Withheld @ h.Unresolved do
                let! first = resolveIn h h.Scope referenceId
                let! second = resolveIn h h.Scope referenceId
                Expect.equal second first $"'{referenceId}' resolves alike"
        }
    ]