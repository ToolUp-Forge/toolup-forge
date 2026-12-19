// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IAnswerPassageVerifierContract

open Expecto
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.AI
open ToolUp.AI.AnswerVerifier

// ─── IAnswerPassageVerifier contract pack ────────────────────────────
//
// Conformance bar for `IAnswerPassageVerifier` implementations
// (`NumericFidelityVerifier`, `StrictFactOnlyVerifier`, and any future
// passage-aware verifier). Pins agreement with `VerifyTurn` when no
// passages are supplied, FactVerified priority, fail-closed rejection of
// ineligible/uncited passages, `IStrictFactOnlyVerifier` enforcement, and
// non-pollution of `MatchedFactId` / `DerivedFrom`.

let private fact (factId: string) (rendering: string) : ScopedFact = {
    FactId = factId
    Rendering = rendering
    Metric = ""
    Inputs = []
}

let private chunk (chunkId: string) (text: string) (origin: ChunkOrigin option) (gatePassed: bool) : AdmittedChunk = {
    ChunkId = chunkId
    Text = text
    Origin = origin
    GatePassed = gatePassed
}

let private assertCountConsistency (v: AnswerVerification) =
    let verified =
        v.Numbers |> List.filter (fun n -> n.Verdict = NumberVerified) |> List.length

    let unmatched =
        v.Numbers |> List.filter (fun n -> n.Verdict = NumberUnmatched) |> List.length

    let unverifiable =
        v.Numbers |> List.filter (fun n -> n.Verdict = NoFactsInScope) |> List.length

    Expect.equal v.Verified verified "Verified count must equal NumberVerified tokens"
    Expect.equal v.Unmatched unmatched "Unmatched count must equal NumberUnmatched tokens"
    Expect.equal v.Unverifiable unverifiable "Unverifiable count must equal NoFactsInScope tokens"

    Expect.equal (v.Verified + v.Unmatched + v.Unverifiable) v.Numbers.Length "Verdict counts must partition Numbers"

/// The `IAnswerPassageVerifier` contract pack. `name` labels the implementation;
/// `factory` constructs a fresh `IAnswerPassageVerifier` instance per case.
let tests (name: string) (factory: unit -> IAnswerPassageVerifier) =
    testList (sprintf "IAnswerPassageVerifier contract — %s" name) [
        test "empty answer with empty passages yields zero tokens and never throws" {
            let verifier = factory ()

            let v =
                verifier.VerifyTurnWithPassages("", AnswerTurn.ofFacts [], [], None, "Strict")

            Expect.isEmpty v.Numbers "no numeric tokens should be extracted"
            assertCountConsistency v
        }

        test "VerifyTurnWithPassages agrees with VerifyTurn when passages is empty" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£21,800" ]
            let answer = "Revenue was £21,800 and target was £40,000."

            let viaTurn = verifier.VerifyTurn(answer, turn, None, "Strict")
            let viaPassages = verifier.VerifyTurnWithPassages(answer, turn, [], None, "Strict")

            assertCountConsistency viaPassages
            Expect.equal viaPassages viaTurn "empty passages must produce the same verdict as VerifyTurn"
        }

        test "grounded Facts still verify as GroundedValue when passages are present" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£21,800" ]
            let passages = [ chunk "c-doc-1" "Revenue was £21,800." (Some Document) true ]

            let v =
                verifier.VerifyTurnWithPassages("Revenue was £21,800 [¹].", turn, passages, None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 1 "fact numeral should verify"
            Expect.equal v.Unmatched 0 "no unmatched tokens"
            Expect.equal v.Numbers.[0].MatchedFactId (Some "f-1") "FactVerified must retain MatchedFactId"

            Expect.equal
                v.Numbers.[0].AdmittedBy
                (Some GroundedValue)
                "FactVerified takes precedence over DocumentCitation"

            Expect.isFalse (AnswerVerification.hasDocumentAttributed v) "fact-backed numeral is not DocumentAttributed"
        }

        test "ineligible passages never admit a cited numeral" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£10" ]

            let ineligiblePassages = [
                "GateFailed Document", chunk "c-fail" "Quarterly target is 420 units." (Some Document) false
                "Unknown origin", chunk "c-none" "Quarterly target is 420 units." None true
                "Narrative", chunk "c-nar" "Quarterly target is 420 units." (Some Narrative) true
                "AIContext", chunk "c-ctx" "Quarterly target is 420 units." (Some AIContext) true
                "Conversation", chunk "c-conv" "Quarterly target is 420 units." (Some Conversation) true
                "Other", chunk "c-oth" "Quarterly target is 420 units." (Some(Other "misc")) true
            ]

            for label, passage in ineligiblePassages do
                let v =
                    verifier.VerifyTurnWithPassages(
                        "Quarterly target is 420 units [¹].",
                        turn,
                        [ passage ],
                        None,
                        "Strict"
                    )

                assertCountConsistency v
                Expect.equal v.Verified 0 (sprintf "%s passage must not verify numeral" label)
                Expect.equal v.Unmatched 1 (sprintf "%s passage numeral must be unmatched" label)

                Expect.isFalse
                    (AnswerVerification.hasDocumentAttributed v)
                    (sprintf "%s must not be DocumentAttributed" label)
        }

        test "uncited document prose numeral is never admitted" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£10" ]
            let passages = [ chunk "c-doc-1" "Quarterly target is 420 units." (Some Document) true ]

            let v =
                verifier.VerifyTurnWithPassages("Quarterly target is 420 units.", turn, passages, None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 0 "uncited document numeral must not verify"
            Expect.equal v.Unmatched 1 "uncited document numeral must be unmatched"
            Expect.isFalse (AnswerVerification.hasDocumentAttributed v) "uncited numeral must not be DocumentAttributed"
        }

        test
            "cited gate-passed Document numeral honours IStrictFactOnlyVerifier policy and never pollutes MatchedFactId" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£10" ]
            let passages = [ chunk "c-doc-1" "Quarterly target is 420 units." (Some Document) true ]

            let v =
                verifier.VerifyTurnWithPassages("Quarterly target is 420 units [¹].", turn, passages, None, "Strict")

            assertCountConsistency v

            match box verifier with
            | :? IStrictFactOnlyVerifier ->
                Expect.equal v.Verified 0 "IStrictFactOnlyVerifier must withhold cited document prose numerals"
                Expect.equal v.Unmatched 1 "cited document prose numeral must be unmatched under StrictFactOnly"
                Expect.equal v.Mode StrictFactOnlyMode "IStrictFactOnlyVerifier must record StrictFactOnlyMode"

                Expect.isFalse
                    (AnswerVerification.hasDocumentAttributed v)
                    "StrictFactOnly must never emit DocumentAttributed"
            | _ ->
                Expect.equal v.Verified 1 "cited gate-passed Document numeral should verify"
                Expect.equal v.Unmatched 0 "cited gate-passed Document numeral should not be unmatched"

                Expect.equal
                    v.Numbers.[0].AdmittedBy
                    (Some(DocumentCitation "c-doc-1"))
                    "must be admitted as DocumentCitation with chunk id"

                Expect.isNone v.Numbers.[0].MatchedFactId "DocumentCitation must never enter MatchedFactId"
                Expect.isNone v.Numbers.[0].DerivedFrom "DocumentCitation must never enter DerivedFrom"

                Expect.equal
                    (AnswerVerification.documentAttributedChunkIds v)
                    [ "c-doc-1" ]
                    "documentAttributedChunkIds must surface the cited chunk id"
        }

        test "VerifyTurnWithPassages is stateless across repeated calls (GP 12)" {
            let verifier = factory ()
            let turn = AnswerTurn.ofFacts [ fact "f-1" "£10" ]
            let passages = [ chunk "c-doc-1" "Quarterly target is 420 units." (Some Document) true ]
            let answer = "Quarterly target is 420 units [¹] and revenue is £10."

            let first = verifier.VerifyTurnWithPassages(answer, turn, passages, None, "Strict")
            let second = verifier.VerifyTurnWithPassages(answer, turn, passages, None, "Strict")

            assertCountConsistency first
            Expect.equal second first "repeated identical calls must return identical verdicts"
        }
    ]