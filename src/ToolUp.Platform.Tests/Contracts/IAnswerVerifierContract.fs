// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IAnswerVerifierContract

open Expecto
open ToolUp.AI
open ToolUp.AI.AnswerVerifier

// ─── IAnswerVerifier contract pack ───────────────────────────────────
//
// Conformance bar for `IAnswerVerifier` implementations
// (`NumericFidelityVerifier`, `StrictFactOnlyVerifier`, and any future
// answer-verification tier). Pins GP 12 totality/statelessness, grounded
// fact matching, unmatched/no-facts-in-scope verdicts, and verdict count
// consistency.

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

/// The `IAnswerVerifier` contract pack. `name` labels the implementation;
/// `factory` constructs a fresh `IAnswerVerifier` instance per case.
let tests (name: string) (factory: unit -> IAnswerVerifier) =
    testList (sprintf "IAnswerVerifier contract — %s" name) [
        test "empty or prose-only answer yields zero tokens and never throws" {
            let verifier = factory ()

            for input in [ ""; "   "; "No numeric claims in this reply." ] do
                let v = verifier.Verify(input, [ fact "f-1" "£21,800" ], None, "Strict")
                Expect.isEmpty v.Numbers "no numeric tokens should be extracted"
                assertCountConsistency v
        }

        test "matching fact numeral verifies as GroundedValue with MatchedFactId" {
            let verifier = factory ()

            let v =
                verifier.Verify("Revenue was £21,800.", [ fact "f-rev-1" "£21,800" ], None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 1 "one grounded numeral should verify"
            Expect.equal v.Unmatched 0 "no numeral should be unmatched"
            Expect.equal v.Numbers.Length 1 "one token expected"
            Expect.equal v.Numbers.[0].Verdict NumberVerified "token verdict must be NumberVerified"
            Expect.equal v.Numbers.[0].MatchedFactId (Some "f-rev-1") "MatchedFactId must name the matched fact"
            Expect.equal v.Numbers.[0].AdmittedBy (Some GroundedValue) "grounded fact must be admitted as GroundedValue"
        }

        test "unmatched numeral with facts in scope is flagged NumberUnmatched" {
            let verifier = factory ()

            let v =
                verifier.Verify("Revenue was £99,999.", [ fact "f-rev-1" "£21,800" ], None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 0 "ungrounded numeral must not verify"
            Expect.equal v.Unmatched 1 "ungrounded numeral must be flagged unmatched"
            Expect.equal v.Numbers.[0].Verdict NumberUnmatched "token verdict must be NumberUnmatched"
            Expect.isNone v.Numbers.[0].MatchedFactId "unmatched token must have no MatchedFactId"
            Expect.isNone v.Numbers.[0].AdmittedBy "unmatched token must have no AdmittedBy"
        }

        test "numeral with no facts in scope yields NoFactsInScope" {
            let verifier = factory ()
            let v = verifier.Verify("Revenue was £21,800.", [], None, "Strict")

            assertCountConsistency v
            Expect.equal v.Verified 0 "cannot verify against empty fact scope"
            Expect.equal v.Unmatched 0 "not unmatched when no facts are in scope"
            Expect.equal v.Unverifiable 1 "must be marked unverifiable"
            Expect.equal v.Numbers.[0].Verdict NoFactsInScope "token verdict must be NoFactsInScope"
        }

        test "verdict counts are consistent and calls are stateless (GP 12)" {
            let verifier = factory ()
            let facts = [ fact "f-1" "£21,800" ]
            let answer = "Revenue was £21,800, up from £99,999."

            let first = verifier.Verify(answer, facts, None, "Annotate")
            let second = verifier.Verify(answer, facts, None, "Annotate")

            assertCountConsistency first
            Expect.equal first.Verified 1 "one matched numeral"
            Expect.equal first.Unmatched 1 "one unmatched numeral"
            Expect.equal second first "repeated identical calls must return identical verdicts"
        }
    ]