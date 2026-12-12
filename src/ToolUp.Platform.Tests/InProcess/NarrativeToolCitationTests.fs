// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The assistant's narrative tools as a citation door: a narrative reaches the
/// model only when every citation it carries is cleared, each kind by the
/// composed `ICitationDisclosureGate`, and a refusal reads exactly as a
/// narrative that does not exist.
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

let private getSection (ctx: HttpContext) (id: Guid) =
    call "get_narrative_section" ctx (sprintf """{"id":"%O","sectionId":"s1"}""" id)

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

/// What every tool that reads a narrative answered `principal` about one
/// narrative citing `reference` under a gate restricting it.
let private doorsFor (principal: string) (reference: string) =
    let asked = ConcurrentQueue()
    let d = deployment (withGate (presetGate (Set.singleton reference) asked))
    let id = publish d (stating "4,210" [ reference ])
    let ctx = signedIn d principal
    get ctx id, getSection ctx id, listed ctx |> List.contains id, List.ofSeq asked

let tests =
    testList "Narrative tools judge every citation kind" [
        for kind, reference in nonFactKinds do
            test $"a {kind} the gate withholds keeps the narrative from the reader" {
                let got, section, isListed, _ = doorsFor refused reference
                Expect.isTrue (notVisible got) $"get_narrative refuses a narrative citing a withheld {kind}"
                Expect.isTrue (notVisible section) $"get_narrative_section refuses it too"
                Expect.isFalse isListed "list_narratives does not list it"
            }

            test $"a {kind} the gate admits serves the narrative to the reader" {
                let got, section, isListed, asked = doorsFor admitted reference
                Expect.isTrue (served got "4,210") $"get_narrative serves a narrative citing an admitted {kind}"
                Expect.isTrue (served section "4,210") "get_narrative_section serves it"
                Expect.isTrue isListed "list_narratives lists it"

                Expect.all asked ((=) FactToolResult) "every reading tool asks at the tool-result surface"
            }

        test "a Fact is judged by the same gate, and a withheld one keeps the narrative back whole" {
            let got, section, isListed, _ = doorsFor refused "fact-revenue-q1"
            Expect.isTrue (notVisible got) "no redacted copy is served"
            Expect.isTrue (notVisible section) "nor a redacted section"
            Expect.isFalse isListed "nor is it listed"

            let got, _, _, _ = doorsFor admitted "fact-revenue-q1"
            Expect.isTrue (served got "4,210") "an admitted Fact serves the narrative"
        }

        test "one withheld citation among admitted ones keeps the narrative back" {
            let asked = ConcurrentQueue()
            let d = deployment (withGate (presetGate (Set.singleton "calc:margin@1/abc") asked))

            let id =
                publish d (stating "4,210" [ "fact-revenue-q1"; "view:sales@1/total"; "calc:margin@1/abc" ])

            Expect.isTrue (notVisible (get (signedIn d refused) id)) "every citation must clear"
            Expect.isTrue (served (get (signedIn d admitted) id) "4,210") "and does for the admitted reader"
        }

        test "a reference of no citable kind keeps the narrative back" {
            let d = deployment (withGate (presetGate Set.empty (ConcurrentQueue())))
            let id = publish d (stating "4,210" [ "bogus:thing" ])
            Expect.isTrue (notVisible (get (signedIn d admitted) id)) "an unreadable reference is not cleared"
            Expect.isFalse (listed (signedIn d admitted) |> List.contains id) "nor listed"
        }

        test "with no citation gate composed a narrative citing anything is neither listed nor visible" {
            let d = deployment ignore
            let citing = publish d (stating "4,210" [ "fact-revenue-q1" ])
            let ctx = signedIn d admitted
            Expect.isTrue (notVisible (get ctx citing)) "nothing can clear a citation"
            Expect.isTrue (notVisible (getSection ctx citing)) "nor a section of it"
            Expect.isFalse (listed ctx |> List.contains citing) "it is not listed"
        }

        test "with no citation gate composed a narrative citing nothing is listed and served" {
            let d = deployment ignore
            let plain = publish d (stating "4,210" [])
            let ctx = signedIn d admitted
            Expect.isTrue (served (get ctx plain) "4,210") "there is nothing to clear"
            Expect.contains (listed ctx) plain "it is listed"
        }

        test "with only a fact disclosure gate composed, a cleared Fact is served and every other kind kept back" {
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
            Expect.isTrue (notVisible (get ctx denied)) "and withholds the Fact it refuses"
            Expect.isTrue (notVisible (get ctx viewCited)) "a fact gate judges no other kind"
            Expect.equal (listed ctx) [ cleared ] "only the cleared narrative is listed"
        }

        test "a kind with no resolver composed keeps the narrative back" {
            let facts = Doors.presetFacts (Map.ofList [ "fact-revenue-q1", FactDisclosable ])

            let d = deployment (withGate (Doors.factTierGate facts []))
            let ctx = signedIn d admitted
            let factOnly = publish d (stating "4,210" [ "fact-revenue-q1" ])
            let viewCited = publish d (stating "4,210" [ "view:sales@1/total" ])

            let knowledgeCited =
                publish d (stating "4,210" [ "knowledge:policies/handbook/p-12" ])

            Expect.isTrue (served (get ctx factOnly) "4,210") "the fact tier's gate admits a disclosable Fact"
            Expect.isTrue (notVisible (get ctx viewCited)) "no view resolver is composed"
            Expect.isTrue (notVisible (get ctx knowledgeCited)) "no knowledge resolver is composed"
            Expect.equal (listed ctx) [ factOnly ] "only the cleared narrative is listed"
        }

        test "the refusal names no citation and no policy, and reads as an absent narrative" {
            let reference = "view:sales@1/total/secret-subject"

            let d =
                deployment (withGate (presetGate (Set.singleton reference) (ConcurrentQueue())))

            let id = publish d (stating "4,210" [ reference ])
            let ctx = signedIn d refused
            let refusal = (get ctx id).GetRawText()
            let absent = (get ctx (Guid.NewGuid())).GetRawText()
            let section = (getSection ctx id).GetRawText()

            for answer in [ refusal; section ] do
                Expect.isFalse (answer.Contains "sales") "no citation is named"
                Expect.isFalse (answer.Contains policy) "no policy is named"
                Expect.isFalse (answer.Contains "4,210") "no value is served"
                Expect.isFalse (answer.Contains "withheld") "no withheld list rides the answer"

            let errorOf (raw: string) =
                (JsonDocument.Parse raw).RootElement.GetProperty("error").GetString()

            Expect.equal (errorOf refusal) (errorOf absent) "a withheld narrative reads as one that does not exist"
            Expect.equal (errorOf section) (errorOf absent) "so does a section of it"
        }

        test "publish_narrative refuses a narrative with a citation withheld at publication, naming none" {
            let reference = "mfact:price-model@2/elasticity/sku-1"
            let published = ConcurrentQueue()
            let asked = ConcurrentQueue()

            let d =
                deployment (fun s ->
                    withGate (presetGate (Set.singleton reference) asked) s
                    s.AddSingleton<INarrativePagePublisher>(publisher published) |> ignore)

            let id = publish d (stating "4,210" [ reference ])
            let args = sprintf """{"id":"%O","slug":"blog/q1"}""" id
            let refusal = call "publish_narrative" (signedIn d refused) args
            Expect.isTrue published.IsEmpty "nothing is published for the refused reader"

            let raw = refusal.GetRawText()
            Expect.isTrue (refusal.TryGetProperty "error" |> fst) "the refusal is an error"
            Expect.isFalse (raw.Contains "price-model") "no citation is named"
            Expect.isFalse (raw.Contains policy) "no policy is named"

            let ok = call "publish_narrative" (signedIn d admitted) args
            Expect.isTrue (ok.GetProperty("published").GetBoolean()) "the admitted reader publishes"
            Expect.contains (List.ofSeq asked) FactNarrativePublication "publication is judged at its own surface"
        }
    ]