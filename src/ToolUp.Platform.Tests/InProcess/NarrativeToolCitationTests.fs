// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The assistant's narrative tools as a citation door: each citation is judged,
/// each kind by the composed `ICitationDisclosureGate`, and a narrative is
/// served with every citation not cleared withheld and named, as the report
/// doors serve it; only publication refuses a narrative whole.
module ToolUp.Platform.Tests.InProcess.NarrativeToolCitationTests

open System
open System.Collections.Concurrent
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.AI
open ToolUp.AI.AIToolRegistry

module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

let private scopeId = "team-a"

/// The reader every preset gate admits.
let private admitted = "reader-admitted"

/// The reader every preset gate refuses a restricted citation to.
let private refused = "reader-refused"

/// The policy a preset gate withholds under; a refusal must never name it.
let private policy = "policy-board-only"

/// A citation gate that withholds each of `restricted` from `refused` under
/// `policy` and admits everything else, recording each surface it was asked at.
let private presetGate (restricted: Set<string>) (asked: ConcurrentQueue<FactEgressSurface>) =
    { new ICitationDisclosureGate with
        member _.Disclose(_, principal, surface, citations) =
            asked.Enqueue surface

            citations
            |> List.map (fun citation ->
                citation,
                if
                    principal = refused
                    && restricted.Contains(NarrativeFacts.CitationRef.render citation)
                then
                    CitationVerdict.Withheld policy
                else
                    CitationVerdict.Disclosable)
            |> Map.ofList
            |> async.Return
    }

/// A page publisher that publishes at the slug it is given.
let private publisher (published: ConcurrentQueue<string>) =
    { new INarrativePagePublisher with
        member _.PublishAsync(_, slug, _, _, _, _, _) =
            published.Enqueue slug
            async.Return(PublishSucceeded slug)
    }

type private Deployment = {
    Services: IServiceProvider
    Narratives: INarrativeStore
}

let private deployment (register: IServiceCollection -> unit) : Deployment =
    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    register s

    {
        Services = s.BuildServiceProvider() :> IServiceProvider
        Narratives = narratives
    }

let private withGate (gate: ICitationDisclosureGate) (s: IServiceCollection) =
    s.AddSingleton<ICitationDisclosureGate>(gate) |> ignore

/// A request signed in as `principal`, in the team scope, as the scope
/// middleware records it.
let private signedIn (d: Deployment) (principal: string) : HttpContext =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- d.Services
    AccessContexts.stampUserId ctx.Items principal

    let storage: StorageScope = {
        ScopeId = scopeId
        Container = "team-" + scopeId
        Persist = true
    }

    AccessContexts.stampScope ctx.Items storage
    StorageScopeResolver.ScopeResolution.remember ctx storage |> ignore
    AccessContexts.stampSubject ctx.Items (TeamMember(principal, scopeId))
    AccessContexts.stampPermissions ctx.Items []
    ctx :> HttpContext

/// A narrative stating `value` with each of `references` cited on it; no
/// reference states it uncited.
let private stating (value: string) (references: string list) : NarrativeDocument =
    let metrics =
        match references with
        | [] -> [ Metric("figure", value, None) ]
        | references -> references |> List.map (fun r -> Metric("figure", value, Some r))

    {
        (Doors.stating value "unused").Document with
            Sections = [
                {
                    Id = "s1"
                    Heading = "Results"
                    Subheading = None
                    Elements = [ Paragraph(Text "The figure was " :: metrics) ]
                }
            ]
    }

let private publish (d: Deployment) (document: NarrativeDocument) : Guid =
    d.Narratives.Publish(scopeId, "citations", None, document)
    |> Async.RunSynchronously

let private call (name: string) (ctx: HttpContext) (args: string) : JsonElement =
    let tool =
        NarrativeTools.builtInTools |> List.find (fun t -> t.Definition.Name = name)

    let json = tool.Execute ctx args |> Async.RunSynchronously
    (JsonDocument.Parse json).RootElement.Clone()

let private get (ctx: HttpContext) (id: Guid) =
    call "get_narrative" ctx (sprintf """{"id":"%O"}""" id)

let private getSectionNamed (sectionId: string) (ctx: HttpContext) (id: Guid) =
    call "get_narrative_section" ctx (sprintf """{"id":"%O","sectionId":"%s"}""" id sectionId)

let private getSection = getSectionNamed "s1"

let private listed (ctx: HttpContext) : Guid list =
    let root = call "list_narratives" ctx "{}"

    [
        for entry in root.EnumerateArray() do
            entry.GetProperty("Id").GetGuid()
    ]

let private served (answer: JsonElement) (value: string) : bool =
    match answer.TryGetProperty "markdown" with
    | true, markdown -> markdown.GetString().Contains value
    | _ -> false

let private notVisible (answer: JsonElement) : bool =
    match answer.TryGetProperty "error" with
    | true, error -> error.GetString().StartsWith "No narrative with that id is visible"
    | _ -> false

/// One reference of each kind other than a Fact.
let private nonFactKinds = [
    "calculation", "calc:margin@1/abc"
    "forecast", "fcst:sales@1/units/2026/3/2026-06-30/abc"
    "modelled fact", "mfact:price-model@2/elasticity/sku-1"
    "view", "view:sales@1/total/sku/2026-01-01/2026-12-31/sku-1/2026-01-01/2026-03-31"
    "knowledge passage", "knowledge:policies/handbook/p-12"
    "session commitment", "session:s-1:abc123"
]

/// The `(reference, policyRef)` of each entry in an answer's `withheld` list.
let private withheldIn (answer: JsonElement) : (string * string) list = [
    for entry in answer.GetProperty("withheld").EnumerateArray() do
        entry.GetProperty("reference").GetString(), entry.GetProperty("policyRef").GetString()
]

/// Whether the answer's body carries the marker naming `policyRef`.
let private marked (answer: JsonElement) (policyRef: string) : bool =
    served answer (NarrativeFacts.notDisclosableMarker policyRef)

/// A narrative of one section per `(sectionId, metrics)`, each metric stating
/// its own value with its own reference cited on it.
let private citing (sections: (string * (string * string) list) list) : NarrativeDocument = {
    (stating "unused" []) with
        Sections = [
            for sectionId, metrics in sections do
                {
                    Id = sectionId
                    Heading = "Results " + sectionId
                    Subheading = None
                    Elements = [
                        Paragraph(
                            Text "The figures were "
                            :: [ for value, reference in metrics -> Metric("figure", value, Some reference) ]
                        )
                    ]
                }
        ]
}

/// What every tool that reads a narrative answered `principal` about one
/// narrative citing `reference` (stating 7,777) beside a cleared Fact
/// (stating 4,210), under a gate restricting `reference`.
let private doorsFor (principal: string) (reference: string) =
    let asked = ConcurrentQueue()
    let d = deployment (withGate (presetGate (Set.singleton reference) asked))

    let id =
        publish d (citing [ "s1", [ "4,210", "fact-cleared"; "7,777", reference ] ])

    let ctx = signedIn d principal
    get ctx id, getSection ctx id, listed ctx |> List.contains id, List.ofSeq asked

/// The answer withholds exactly `reference` under `policyRef`, by marker, by
/// typed entry and in the note, and serves the cleared figure in full.
let private expectWithheldAndNamed (answer: JsonElement) (reference: string) (policyRef: string) (door: string) =
    Expect.isFalse (served answer "7,777") $"{door} never serves the withheld value"
    Expect.isTrue (marked answer policyRef) $"{door} replaces it with the marker naming the policy"
    Expect.equal (withheldIn answer) [ reference, policyRef ] $"{door} carries a typed entry for it alone"
    Expect.isTrue (served answer "Withheld values") $"{door} appends the withheld-values note"
    Expect.isTrue (served answer reference) $"{door}'s note names the reference"
    Expect.isTrue (served answer "4,210") $"{door} serves the cleared citation in full"

let tests =
    testList "Narrative tools serve every citation kind withheld and named" [
        for kind, reference in ("Fact", "fact-revenue-q1") :: nonFactKinds do
            test $"a {kind} the gate withholds is withheld and named, and the narrative is still served" {
                let got, section, isListed, asked = doorsFor refused reference
                Expect.isTrue isListed "list_narratives lists the narrative"
                expectWithheldAndNamed got reference policy "get_narrative"
                expectWithheldAndNamed section reference policy "get_narrative_section"
                Expect.all asked ((=) FactToolResult) "every reading tool asks at the tool-result surface"
            }

            test $"a {kind} the gate admits is served in full" {
                let got, section, isListed, _ = doorsFor admitted reference
                Expect.isTrue isListed "list_narratives lists it"

                for answer in [ got; section ] do
                    Expect.isTrue (served answer "7,777") $"the admitted {kind} is served"
                    Expect.isTrue (served answer "4,210") "and so is the cleared Fact"
                    Expect.isEmpty (withheldIn answer) "nothing is withheld"
                    Expect.isFalse (served answer "Withheld values") "and no note is appended"
            }

        test "a section fetch names only what that section withholds" {
            let restricted = Set.ofList [ "calc:margin@1/abc"; "view:sales@1/total" ]
            let d = deployment (withGate (presetGate restricted (ConcurrentQueue())))

            let id =
                publish
                    d
                    (citing [
                        "s1", [ "4,210", "fact-cleared"; "7,777", "calc:margin@1/abc" ]
                        "s2", [ "5,555", "view:sales@1/total" ]
                    ])

            let ctx = signedIn d refused
            let whole = get ctx id

            Expect.equal
                (withheldIn whole |> List.sort)
                [ "calc:margin@1/abc", policy; "view:sales@1/total", policy ]
                "get_narrative names every withheld citation"

            expectWithheldAndNamed (getSectionNamed "s1" ctx id) "calc:margin@1/abc" policy "section s1"

            let s2 = getSectionNamed "s2" ctx id
            Expect.equal (withheldIn s2) [ "view:sales@1/total", policy ] "section s2 names only its own"
            Expect.isFalse (served s2 "calc:margin") "and not the other section's"
        }

        test "a reference of no citable kind is withheld as unresolved" {
            let d = deployment (withGate (presetGate Set.empty (ConcurrentQueue())))

            let id =
                publish d (citing [ "s1", [ "4,210", "fact-cleared"; "7,777", "bogus:thing" ] ])

            let ctx = signedIn d admitted
            Expect.contains (listed ctx) id "it is listed"
            expectWithheldAndNamed (get ctx id) "bogus:thing" "unresolved" "get_narrative"
        }

        test "with no citation gate composed every citation is withheld and named, and the narrative is served" {
            let d = deployment ignore
            let cited = publish d (stating "4,210" [ "fact-revenue-q1" ])
            let ctx = signedIn d admitted
            Expect.contains (listed ctx) cited "it is listed"

            for answer in [ get ctx cited; getSection ctx cited ] do
                Expect.isFalse (served answer "4,210") "nothing can clear a citation"

                Expect.isTrue
                    (marked answer FactDisclosureVerdict.NoDisclosureGateRef)
                    "the marker names the absent gate"

                Expect.equal
                    (withheldIn answer)
                    [ "fact-revenue-q1", FactDisclosureVerdict.NoDisclosureGateRef ]
                    "and the typed entry says so"
        }

        test "with no citation gate composed a narrative citing nothing is listed and served" {
            let d = deployment ignore
            let plain = publish d (stating "4,210" [])
            let ctx = signedIn d admitted
            Expect.isTrue (served (get ctx plain) "4,210") "there is nothing to clear"
            Expect.isEmpty (withheldIn (get ctx plain)) "nothing is withheld"
            Expect.contains (listed ctx) plain "it is listed"
        }

        test "with only a fact disclosure gate composed, a cleared Fact is served and every other kind withheld" {
            let facts =
                Doors.presetFacts (
                    Map.ofList [
                        "fact-revenue-q1", FactDisclosable
                        "fact-margin-q1", FactNotDisclosable policy
                    ]
                )

            let d = deployment (fun s -> s.AddSingleton<IFactDisclosureGate>(facts) |> ignore)

            let ctx = signedIn d admitted
            let cleared = publish d (stating "4,210" [ "fact-revenue-q1" ])
            let denied = publish d (stating "4,210" [ "fact-margin-q1" ])
            let viewCited = publish d (stating "4,210" [ "view:sales@1/total" ])

            Expect.isTrue (served (get ctx cleared) "4,210") "the fact gate clears the Fact"
            Expect.equal (withheldIn (get ctx denied)) [ "fact-margin-q1", policy ] "and withholds the Fact it refuses"

            Expect.equal
                (withheldIn (get ctx viewCited))
                [ "view:sales@1/total", "no-resolver:view" ]
                "a fact gate judges no other kind"

            Expect.equal
                (listed ctx |> List.sort)
                (List.sort [ cleared; denied; viewCited ])
                "every narrative is listed"
        }

        test "a kind with no resolver composed is withheld naming the missing resolver" {
            let facts = Doors.presetFacts (Map.ofList [ "fact-revenue-q1", FactDisclosable ])

            let d = deployment (withGate (Doors.factTierGate facts []))
            let ctx = signedIn d admitted
            let factOnly = publish d (stating "4,210" [ "fact-revenue-q1" ])
            let viewCited = publish d (stating "4,210" [ "view:sales@1/total" ])

            let knowledgeCited =
                publish d (stating "4,210" [ "knowledge:policies/handbook/p-12" ])

            Expect.isTrue (served (get ctx factOnly) "4,210") "the fact tier's gate admits a disclosable Fact"

            Expect.equal
                (withheldIn (get ctx viewCited))
                [ "view:sales@1/total", "no-resolver:view" ]
                "no view resolver is composed"

            Expect.equal
                (withheldIn (get ctx knowledgeCited))
                [ "knowledge:policies/handbook/p-12", "no-resolver:knowledge" ]
                "no knowledge resolver is composed"
        }

        test "a narrative in another scope reads as not found" {
            let d = deployment (withGate (presetGate Set.empty (ConcurrentQueue())))

            let elsewhere =
                d.Narratives.Publish("team-b", "citations", None, stating "4,210" [ "fact-revenue-q1" ])
                |> Async.RunSynchronously

            let ctx = signedIn d admitted
            Expect.isTrue (notVisible (get ctx elsewhere)) "get_narrative does not find it"
            Expect.isTrue (notVisible (getSection ctx elsewhere)) "nor does get_narrative_section"
            Expect.isFalse (listed ctx |> List.contains elsewhere) "nor is it listed"
            Expect.isFalse ((get ctx elsewhere).GetRawText().Contains "4,210") "and nothing of it is served"
        }

        test "publish_narrative refuses a narrative with a withheld citation, naming none" {
            let reference = "mfact:price-model@2/elasticity/sku-1"
            let published = ConcurrentQueue()
            let asked = ConcurrentQueue()

            let d =
                deployment (fun s ->
                    withGate (presetGate (Set.singleton reference) asked) s
                    s.AddSingleton<INarrativePagePublisher>(publisher published) |> ignore)

            let id = publish d (stating "4,210" [ reference ])
            let args = sprintf """{"id":"%O","slug":"blog/q1"}""" id

            Expect.equal
                (withheldIn (get (signedIn d refused) id))
                [ reference, policy ]
                "the refused reader is served the narrative withheld and named"

            let refusal = call "publish_narrative" (signedIn d refused) args
            Expect.isTrue published.IsEmpty "but nothing is published for the refused reader"

            let raw = refusal.GetRawText()
            Expect.isTrue (refusal.TryGetProperty "error" |> fst) "the refusal is an error"
            Expect.isFalse (raw.Contains "price-model") "no citation is named"
            Expect.isFalse (raw.Contains policy) "no policy is named"

            let ok = call "publish_narrative" (signedIn d admitted) args
            Expect.isTrue (ok.GetProperty("published").GetBoolean()) "the admitted reader publishes"
            Expect.contains (List.ofSeq asked) FactNarrativePublication "publication is judged at its own surface"
        }

        test "publish_narrative with no citation gate composed refuses a narrative citing anything" {
            let published = ConcurrentQueue()

            let d =
                deployment (fun s -> s.AddSingleton<INarrativePagePublisher>(publisher published) |> ignore)

            let id = publish d (stating "4,210" [ "fact-revenue-q1" ])

            let refusal =
                call "publish_narrative" (signedIn d admitted) (sprintf """{"id":"%O","slug":"blog/q1"}""" id)

            Expect.isTrue (refusal.TryGetProperty "error" |> fst) "the refusal is an error"
            Expect.isTrue published.IsEmpty "nothing is published"
        }
    ]