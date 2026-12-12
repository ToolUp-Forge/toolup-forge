// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.ICitationDisclosureGateContract

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative.NarrativeFacts
open ToolUp.Platform.VectorKnowledgeTypes

// ─── ICitationDisclosureGate contract pack ───────────────────────────
//
// Parametrised laws for any `ICitationDisclosureGate`: the judgement of
// every kind a narrative cites, at the doors past publication.
//
//   1. Every distinct citation asked about has exactly one verdict, and
//      nothing else is answered; an empty ask answers an empty map.
//   2. A citation the principal may see at the surface is `Disclosable`.
//   3. A citation the principal may not see is `Withheld`, naming a policy.
//   4. A citation of a kind the gate holds no resolver for is exactly
//      `CitationDisclosure.uncomposed` of it — never `Disclosable`.
//   5. A citation is judged alike alone and beside the others (no verdict
//      depends on what else was asked).
//   6. The gate holds no state between calls (GP 12 rule 4): the same ask
//      answers alike twice.
//
// The factory hands back a fresh harness, so concurrent runs cannot
// interfere.

/// What a binding supplies.
type CitationDisclosureGateHarness = {
    Gate: ICitationDisclosureGate
    Scope: ResolvedScope
    Principal: string
    Surface: FactEgressSurface
    /// Citations the principal may see at the surface. Non-empty.
    Disclosable: CitationRef list
    /// Citations the principal may not see at the surface.
    Withheld: CitationRef list
    /// Citations of kinds the gate holds no resolver for. Non-empty.
    Unjudged: CitationRef list
}

let private ask (h: CitationDisclosureGateHarness) (citations: CitationRef list) =
    h.Gate.Disclose(h.Scope, h.Principal, h.Surface, citations)

let private everything (h: CitationDisclosureGateHarness) = h.Disclosable @ h.Withheld @ h.Unjudged

let tests (name: string) (factory: unit -> CitationDisclosureGateHarness) =
    testList $"{name} — ICitationDisclosureGate contract" [

        testCaseAsync "every citation asked about has exactly one verdict, and an empty ask answers nothing"
        <| async {
            let h = factory ()
            let asked = everything h @ everything h
            let! verdicts = ask h asked
            Expect.equal (verdicts |> Map.keys |> Set.ofSeq) (Set.ofList asked) "one verdict per distinct citation"
            let! none = ask h []
            Expect.isEmpty none "an empty ask answers an empty map"
        }

        testCaseAsync "a citation the principal may see is disclosable"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Disclosable "the binding names a disclosable citation"
            let! verdicts = ask h h.Disclosable

            for citation in h.Disclosable do
                Expect.equal
                    (CitationDisclosure.verdictFor verdicts citation)
                    CitationVerdict.Disclosable
                    $"{CitationRef.render citation}"
        }

        testCaseAsync "a citation the principal may not see is withheld by a named policy"
        <| async {
            let h = factory ()
            let! verdicts = ask h h.Withheld

            for citation in h.Withheld do
                match CitationDisclosure.verdictFor verdicts citation with
                | CitationVerdict.Withheld policyRef ->
                    Expect.isFalse (System.String.IsNullOrWhiteSpace policyRef) "the policy is named"
                | other -> failtestf "%s must be withheld, got %A" (CitationRef.render citation) other
        }

        testCaseAsync "a citation of a kind the gate cannot judge is uncomposed, never disclosable"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Unjudged "the binding names an unjudged citation"
            let! verdicts = ask h h.Unjudged

            for citation in h.Unjudged do
                Expect.equal
                    (CitationDisclosure.verdictFor verdicts citation)
                    (CitationDisclosure.uncomposed citation)
                    $"{CitationRef.render citation}"
        }

        testCaseAsync "a citation is judged alike alone and beside the others"
        <| async {
            let h = factory ()
            let! together = ask h (everything h)

            for citation in everything h do
                let! alone = ask h [ citation ]

                Expect.equal
                    (CitationDisclosure.verdictFor alone citation)
                    (CitationDisclosure.verdictFor together citation)
                    $"{CitationRef.render citation}"
        }

        testCaseAsync "the same ask answers alike twice"
        <| async {
            let h = factory ()
            let! first = ask h (everything h)
            let! second = ask h (everything h)
            Expect.equal second first "no state between calls"
        }
    ]