// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IAnswerTurnVerifierContract

open Expecto
open ToolUp.AI
open ToolUp.AI.AnswerVerifier

// ─── IAnswerTurnVerifier contract pack ───────────────────────────────
//
// Conformance bar for `IAnswerTurnVerifier` implementations
// (`NumericFidelityVerifier`, `StrictFactOnlyVerifier`, and any future
// turn-aware verifier). Pins agreement with `IAnswerVerifier.Verify` on
// Facts-only turns, non-Fact turn classes (question echo and citable
// reference admission), unmatched flagging, and GP 12 statelessness.

let private fact (factId: string) (rendering: string) : ScopedFact = {
    FactId = factId
    Rendering = rendering
    Metric = ""
    Inputs = []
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

/// The `IAnswerTurnVerifier` contract pack. `name` labels the implementation;
/// `factory` constructs a fresh `IAnswerTurnVerifier` instance per case.
let tests (name: string) (factory: unit -> IAnswerTurnVerifier) =
    testList (sprintf "IAnswerTurnVerifier contract — %s" name) [
        test "empty answer and empty turn yield zero tokens and never throws" {
            let verifier = factory ()
            let v = verifier.VerifyTurn("", AnswerTurn.ofFacts [], None, "Strict")

            Expect.isEmpty v.Numbers "no numeric tokens should be extracted"
            assertCountConsistency v
        }

        test "VerifyTurn agrees with Verify on a Facts-only turn" {
            let verifier = factory ()
            let facts = [ fact "f-1" "£21,800" ]
            let answer = "Revenue was £21,800 against a target of £50,000."

            let viaVerify = verifier.Verify(answer, facts, None, "Strict")
            let viaTurn = verifier.VerifyTurn(answer, AnswerTurn.ofFacts facts, None, "Strict")

            assertCountConsistency viaTurn
            Expect.equal viaTurn viaVerify "Facts-only VerifyTurn must match Verify"
        }

        test "admits a number echoed from the user question as InstructionEcho" {
            let verifier = factory ()

            let turn = {
                AnswerTurn.ofFacts [ fact "f-1" "£21,800" ] with
                    Question = "Show the top 5 accounts"
            }

            let v = verifier.VerifyTurn("Here are the top 5 accounts.", turn, None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 1 "echoed question count should verify"
            Expect.equal v.Unmatched 0 "echoed question count should not be unmatched"
            Expect.equal v.Numbers.[0].AdmittedBy (Some InstructionEcho) "must be admitted as InstructionEcho"
            Expect.isNone v.Numbers.[0].MatchedFactId "question echo must not claim a MatchedFactId"
        }

        test "admits a resolved CitableReference value without setting MatchedFactId" {
            let verifier = factory ()

            let turn = {
                AnswerTurn.ofFacts [ fact "f-1" "£21,800" ] with
                    References = [
                        {
                            Reference = "model:m1"
                            Renderings = [ "42.5%" ]
                            Value = Some 0.425m
                            RunMode = None
                        }
                    ]
            }

            let v = verifier.VerifyTurn("The forecast is 42.5%.", turn, None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 1 "resolved citable reference should verify"
            Expect.equal v.Unmatched 0 "resolved citable reference should not be unmatched"

            Expect.equal
                v.Numbers.[0].AdmittedBy
                (Some(CitableReference "model:m1"))
                "must be admitted as CitableReference"

            Expect.isNone v.Numbers.[0].MatchedFactId "citable reference must not set MatchedFactId"
        }

        test "unmatched numeral in a turn with facts in scope is flagged NumberUnmatched" {
            let verifier = factory ()

            let turn = {
                AnswerTurn.ofFacts [ fact "f-1" "£100" ] with
                    Question = "What were sales?"
            }

            let v = verifier.VerifyTurn("Sales were £500.", turn, None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 0 "ungrounded figure must not verify"
            Expect.equal v.Unmatched 1 "ungrounded figure must be unmatched"
            Expect.equal v.Numbers.[0].Verdict NumberUnmatched "token verdict must be NumberUnmatched"
        }

        test "VerifyTurn is stateless across repeated calls (GP 12)" {
            let verifier = factory ()

            let turn = {
                AnswerTurn.ofFacts [ fact "f-1" "£21,800" ] with
                    Question = "Show the top 5 accounts"
            }

            let answer = "Top 5 accounts had £21,800 and £999."
            let first = verifier.VerifyTurn(answer, turn, None, "Annotate")
            let second = verifier.VerifyTurn(answer, turn, None, "Annotate")

            assertCountConsistency first
            Expect.equal second first "repeated identical calls must return identical verdicts"
        }
    ]