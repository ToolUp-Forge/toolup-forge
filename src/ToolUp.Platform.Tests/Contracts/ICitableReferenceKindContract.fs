// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.ICitableReferenceKindContract

open System
open Expecto
open ToolUp.Platform.Compose

// ─── ICitableReferenceKind contract pack ─────────────────────────────
//
// Parametrised laws for any `ICitableReferenceKind`, read off the seam's
// documented contract:
//
//   1. The kind's name is the prefix before the `:` in a reference, so it is
//      non-empty and made only of letters, digits, `-` and `_`; it is the
//      same value on every read (identity by value).
//   2. A reference the kind holds in the scope resolves `Current` with at
//      least one rendering, its canonical rendering first.
//   3. A reference the principal may not read resolves `Withheld`, naming a
//      policy and never a rendering.
//   4. A reference the kind does not resolve in the scope — unknown,
//      malformed, empty — resolves `Unresolved`, never `Current`.
//   5. A reference current in the scope is never current in a scope that
//      does not hold it (GP 4).
//   6. The kind holds no state between calls (GP 12 rule 4): the same
//      reference resolves alike twice.
//
// The factory hands back a fresh harness, so concurrent runs cannot
// interfere. A kind whose references are read only under a resolved scope
// answers the plain `Resolve` with `Unresolved`; its binding lists its
// references under `Unresolved` and leaves `Current` and `Withheld` empty.

/// What a binding supplies. Reference ids are the part after the `:`.
type CitableReferenceKindHarness = {
    Kind: ICitableReferenceKind
    ScopeId: string
    Principal: string
    /// References the kind holds in `ScopeId` and `Principal` may read.
    Current: string list
    /// References the kind holds in `ScopeId` that `Principal` may not read.
    Withheld: string list
    /// References this face does not resolve in `ScopeId`. Non-empty.
    Unresolved: string list
    /// `(scope id, reference)`: a reference of `Current` and another scope
    /// that does not hold it.
    NotHeldIn: (string * string) list
}

let private resolve (h: CitableReferenceKindHarness) (scopeId: string) (referenceId: string) =
    h.Kind.Resolve(scopeId, h.Principal, referenceId)

let private nameCharacter (c: char) =
    Char.IsAsciiLetterOrDigit c || c = '-' || c = '_'

let tests (name: string) (factory: unit -> CitableReferenceKindHarness) =
    testList $"{name} — ICitableReferenceKind contract" [

        test "the kind's name is a reference prefix: non-empty letters, digits, '-' and '_', stable across reads" {
            let h = factory ()
            let kind = h.Kind.Kind

            Expect.isFalse (String.IsNullOrEmpty kind) "a kind has a name"
            Expect.isTrue (kind |> Seq.forall nameCharacter) $"'{kind}' holds only letters, digits, '-' and '_'"
            Expect.equal h.Kind.Kind kind "the same name on every read"
        }

        testCaseAsync "a reference the kind holds resolves current, with its canonical rendering first"
        <| async {
            let h = factory ()

            for referenceId in h.Current do
                match! resolve h h.ScopeId referenceId with
                | CitableReferenceCurrent(rendering :: _, _) ->
                    Expect.isFalse (String.IsNullOrWhiteSpace rendering) $"{referenceId}: a canonical rendering"
                | other -> failtestf "%s must resolve current with a rendering, got %A" referenceId other
        }

        testCaseAsync "a reference the principal may not read is withheld by a named policy, never rendered"
        <| async {
            let h = factory ()

            for referenceId in h.Withheld do
                match! resolve h h.ScopeId referenceId with
                | CitableReferenceWithheld policyRef ->
                    Expect.isFalse (String.IsNullOrWhiteSpace policyRef) $"{referenceId}: the policy is named"
                | other -> failtestf "%s must be withheld, got %A" referenceId other
        }

        testCaseAsync "a reference the kind does not resolve is unresolved, never current"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Unresolved "the binding names references the kind does not resolve"

            for referenceId in h.Unresolved @ [ "" ] do
                let! resolution = resolve h h.ScopeId referenceId
                Expect.equal resolution CitableReferenceUnresolved $"'{referenceId}' is unresolved"
        }

        testCaseAsync "a reference current in its scope is not current in a scope that does not hold it"
        <| async {
            let h = factory ()

            for otherScopeId, referenceId in h.NotHeldIn do
                Expect.notEqual otherScopeId h.ScopeId "the other scope is another scope"

                match! resolve h h.ScopeId referenceId with
                | CitableReferenceCurrent _ -> ()
                | other -> failtestf "%s must be current in its own scope, got %A" referenceId other

                match! resolve h otherScopeId referenceId with
                | CitableReferenceCurrent _ -> failtestf "%s resolved current in %s" referenceId otherScopeId
                | _ -> ()
        }

        testCaseAsync "the same reference resolves alike twice"
        <| async {
            let h = factory ()

            for referenceId in h.Current @ h.Withheld @ h.Unresolved do
                let! first = resolve h h.ScopeId referenceId
                let! second = resolve h h.ScopeId referenceId
                Expect.equal second first $"'{referenceId}' resolves alike"
        }
    ]