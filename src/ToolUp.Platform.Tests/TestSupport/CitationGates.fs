// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Citation-gate fixtures for the doors a narrative's citations pass: one
/// citation of each kind, and a preset citation gate that records what it was
/// asked. Platform.Server types only, so every test pack can link it.
module ToolUp.Platform.Tests.CitationGates

open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Compose

/// One citation of each kind other than a Fact, named as the tests name it.
let nonFactKinds: (string * NarrativeFacts.CitationRef) list = [
    "calculation", NarrativeFacts.CitationRef.Calc "margin-q3"
    "forecast", NarrativeFacts.CitationRef.Forecast "revenue-2027"
    "modelled fact", NarrativeFacts.CitationRef.ModelledFact "churn-model/q3"
    "view", NarrativeFacts.CitationRef.View "regional-sales"
    "knowledge", NarrativeFacts.CitationRef.Knowledge "handbook/pricing"
    "session", NarrativeFacts.CitationRef.Session("s-17", "c-4")
]

/// The policy a `CitationGate` built by `admitting` withholds under.
[<Literal>]
let RestrictedPolicy = "restricted-to-board"

/// One question a door asked a gate.
type CitationQuestion = {
    Principal: string
    Surface: FactEgressSurface
    Citations: NarrativeFacts.CitationRef list
}

/// A citation gate answering each citation with `judge principal citation`;
/// `None` gives the citation no verdict at all. Records every question.
type CitationGate(judge: string -> NarrativeFacts.CitationRef -> CitationVerdict option) =
    let asked = ResizeArray<CitationQuestion>()

    /// Every question asked, in order.
    member _.Asked = List.ofSeq asked

    interface ICitationDisclosureGate with
        member _.Disclose(_: ResolvedScope, principal, surface, citations) = async {
            asked.Add {
                Principal = principal
                Surface = surface
                Citations = citations
            }

            return
                citations
                |> List.distinct
                |> List.choose (fun citation -> judge principal citation |> Option.map (fun v -> citation, v))
                |> Map.ofList
        }

/// A gate disclosing every citation to `readers` and withholding it from
/// every other principal under `RestrictedPolicy`.
let admitting (readers: Set<string>) : CitationGate =
    CitationGate(fun principal _ ->
        Some(
            if readers.Contains principal then
                CitationVerdict.Disclosable
            else
                CitationVerdict.Withheld RestrictedPolicy
        ))

/// A gate disclosing `answered` and giving every other citation no verdict.
let answeringOnly (answered: Set<NarrativeFacts.CitationRef>) : CitationGate =
    CitationGate(fun _ citation ->
        if answered.Contains citation then
            Some CitationVerdict.Disclosable
        else
            None)