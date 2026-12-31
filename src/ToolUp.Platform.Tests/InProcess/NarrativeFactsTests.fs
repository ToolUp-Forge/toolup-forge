// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.NarrativeFactsTests

open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.PublicRendering
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests.Contracts

module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

// ─── Fact-referencing narrative `Metric` spans ───────────────────────
//
// Covers the additive `InlineSpan.Metric.factRef` field: wire round-trip
// with / without a ref, renderer pass-through (HTML `data-fact` / Markdown
// annotation / plaintext unchanged), the byte-identity guarantee for the
// fact-less form (GP 11), the fact-reference walk (`NarrativeFacts`), and
// the stale-narrative supersession discovery on a seeded store.

let private norm (s: string) = s.Replace("\r\n", "\n")

let private docOf (elements: NarrativeElement list) : NarrativeDocument = {
    Title = "T"
    Subtitle = None
    Sections = [
        {
            Id = "s"
            Heading = "H"
            Subheading = None
            Elements = elements
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private jsonOptions = PlatformJson.options

/// Seed a narrative into a store under scope `s1`, returning its id.
let private seed (store: INarrativeStore) (moduleId: string) (doc: NarrativeDocument) : NarrativeId =
    store.Publish("s1", moduleId, None, doc) |> Async.RunSynchronously

/// The citation gate a lone fact disclosure gate stands in as, and the same
/// with a session verifier composed: Facts judged by the fact gate, a
/// session's commitment by the verifier, every other kind not judged.
let private factGateHarness (sessions: ISessionCitationVerifier option) () =
    let facts =
        Doors.presetFacts (Map.ofList [ "f-ok", FactDisclosable; "f-secret", FactNotDisclosable "Internal" ])

    let session = NarrativeFacts.CitationRef.Session("sess-1", "c0ffee")
    let refused = NarrativeFacts.CitationRef.Session("sess-2", "c0ffee")

    let others = [
        NarrativeFacts.CitationRef.Calc "margin"
        NarrativeFacts.CitationRef.Forecast "weekly"
        NarrativeFacts.CitationRef.ModelledFact "mf-1"
        NarrativeFacts.CitationRef.View "trading/revenue"
        NarrativeFacts.CitationRef.Knowledge "policies/doc@1#0"
    ]

    let harness: ICitationDisclosureGateContract.CitationDisclosureGateHarness = {
        Gate = CitationDisclosure.withSessions sessions (CitationDisclosure.ofFactGate facts)
        Scope = TestScope.resolved "s1"
        Principal = "reader"
        Surface = FactRetrieval
        Disclosable = [ NarrativeFacts.CitationRef.Fact "f-ok" ]
        Withheld = [ NarrativeFacts.CitationRef.Fact "f-secret" ]
        Unjudged = others @ [ session ]
    }

    match sessions with
    | None -> harness
    | Some _ -> {
        harness with
            Disclosable = harness.Disclosable @ [ session ]
            Withheld = harness.Withheld @ [ refused ]
            Unjudged = others
      }

/// A verifier holding the one commitment of `sess-1`, and withholding the
/// commitments of any other session.
let private oneSession =
    { new ISessionCitationVerifier with
        member _.Verify(_, _, _, sessionId, _) =
            async.Return(
                if sessionId = "sess-1" then
                    CitationVerdict.Disclosable
                else
                    CitationVerdict.Withheld "session-scope"
            )
    }

let private gateContractTests =
    testList "the citation gate contract" [
        ICitationDisclosureGateContract.tests "CitationDisclosure.ofFactGate" (factGateHarness None)
        ICitationDisclosureGateContract.tests "CitationDisclosure.withSessions" (factGateHarness (Some oneSession))
    ]

let tests =
    testList "Phase 521 fact-referencing narratives" [
        gateContractTests

        // ─── Wire round-trip (STJ / FableConverters) ─────────────────
        test "a fact-less Metric span round-trips through the wire unchanged" {
            let doc = docOf [ Paragraph [ Metric("Spend", "£21,800", None) ] ]
            let json = JsonSerializer.Serialize(doc, jsonOptions)
            let back = JsonSerializer.Deserialize<NarrativeDocument>(json, jsonOptions)
            Expect.equal back doc "fact-less document round-trips to an equal value"
        }

        test "a fact-bearing Metric span round-trips through the wire carrying its ref" {
            let doc = docOf [ Paragraph [ Metric("Spend", "£21,800", Some "fact-abc123") ] ]
            let json = JsonSerializer.Serialize(doc, jsonOptions)
            let back = JsonSerializer.Deserialize<NarrativeDocument>(json, jsonOptions)
            Expect.equal back doc "fact-bearing document round-trips to an equal value"

            Expect.equal
                (NarrativeFacts.factRefs back |> Set.toList)
                [ "fact-abc123" ]
                "the ref survives the round-trip"
        }

        // ─── Renderer byte-identity when absent (GP 11) ──────────────
        test "renderers are byte-identical to the pre-fact form when factRef is None" {
            let doc = docOf [ Paragraph [ Metric("r", "0.42", None) ] ]

            Expect.stringContains
                (norm (NarrativeHtml.render doc))
                "<span class=\"narrative-metric\"><strong>r</strong> 0.42</span>"
                "HTML metric markup is unchanged (no data-fact attribute)"

            Expect.isFalse ((norm (NarrativeHtml.render doc)).Contains "data-fact") "no data-fact attribute emitted"
            Expect.stringContains (norm (NarrativeMarkdown.render doc)) "**r** 0.42" "Markdown metric is unchanged"
            Expect.isFalse ((NarrativeMarkdown.render doc).Contains "<!--fact") "no annotation comment emitted"
            Expect.stringContains (norm (NarrativePlaintext.render doc)) "r = 0.42" "plaintext metric is unchanged"
        }

        // ─── Renderer pass-through when present ──────────────────────
        test "HTML passes a fact ref through as a data-fact attribute" {
            let doc = docOf [ Paragraph [ Metric("r", "0.42", Some "fact-xyz") ] ]
            let html = norm (NarrativeHtml.render doc)
            Expect.stringContains html "data-fact=\"fact-xyz\"" "the ref rides a data-fact attribute"
            Expect.stringContains html "<strong>r</strong> 0.42" "the visible metric markup is preserved"
        }

        test "Markdown trails a fact ref as an annotation comment; plaintext drops it" {
            let doc = docOf [ Paragraph [ Metric("r", "0.42", Some "fact-xyz") ] ]

            Expect.stringContains
                (NarrativeMarkdown.render doc)
                "**r** 0.42<!--fact:fact-xyz-->"
                "Markdown annotation comment"

            Expect.isFalse ((NarrativePlaintext.render doc).Contains "fact-xyz") "plaintext carries no fact ref"

            Expect.stringContains
                (norm (NarrativePlaintext.render doc))
                "r = 0.42"
                "plaintext metric is the bare labelled value"
        }

        test "an empty-label fact metric drops the strong wrapper but keeps the ref" {
            let doc = docOf [ Paragraph [ Metric("", "£21,800", Some "fact-1") ] ]
            let html = norm (NarrativeHtml.render doc)

            Expect.stringContains
                html
                "<span class=\"narrative-metric\" data-fact=\"fact-1\">£21,800</span>"
                "no empty <strong>"

            Expect.isFalse (html.Contains "<strong></strong>") "empty strong is not emitted"
        }

        // ─── metricGridWithFacts ──────────────────────────────────────
        test
            "metricGridWithFacts emits fact-referencing value spans; a None row is byte-identical to the fact-less grid" {
            match
                NarrativeFromData.metricGridWithFacts [
                    "Spend", "£21,800", Some 0.23, Some "fact-spend"
                    "Plain", "5", None, None
                ]
            with
            | KeyValueGrid pairs ->
                let (_, v0) = pairs[0]

                Expect.equal
                    v0
                    [
                        Metric("", "£21,800", Some "fact-spend")
                        Text " "
                        Metric("▲", "+23.0%", None)
                    ]
                    "fact row: value is a fact-referencing metric span + delta"

                let (_, v1) = pairs[1]
                Expect.equal v1 [ Strong "5" ] "None row degrades to the fact-less Strong value"
            | other -> failtestf "expected KeyValueGrid, got %A" other
        }

        // ─── Fact-reference walk ──────────────────────────────────────
        test "factRefs / cites collect referenced fact ids across spans, links and table cells" {
            let doc =
                docOf [
                    Paragraph [ Text "Revenue is "; Metric("rev", "£1m", Some "fact-a") ]
                    Table(
                        [ "Metric", TableAlignment.Left; "Value", TableAlignment.Right ],
                        [ [ [ Text "Margin" ]; [ Metric("", "12%", Some "fact-b") ] ] ]
                    )
                    Paragraph [ Link("/x", [ Metric("share", "30%", Some "fact-c") ]) ]
                ]

            Expect.equal
                (NarrativeFacts.factRefs doc)
                (Set.ofList [ "fact-a"; "fact-b"; "fact-c" ])
                "all three refs collected"

            Expect.isTrue (NarrativeFacts.cites "fact-b" doc) "cites a referenced fact"
            Expect.isFalse (NarrativeFacts.cites "fact-z" doc) "does not cite an unreferenced fact"
        }

        test "factRefsInSection collects the ids narrative-commit stamps onto a chunk (Phase 521.D)" {
            let section: NarrativeSection = {
                Id = "s"
                Heading = "H"
                Subheading = None
                Elements = [ Paragraph [ Metric("a", "1", Some "fact-a"); Metric("b", "2", None) ] ]
            }

            Expect.equal
                (NarrativeFacts.factRefsInSection section)
                (Set.ofList [ "fact-a" ])
                "only the Some-ref is collected"
        }

        // ─── staleFlags on a seeded supersession chain ─────────────────
        test "staleFlags flags exactly the cited-and-superseded facts, carrying the superseding head" {
            let doc =
                docOf [
                    Paragraph [ Metric("rev", "£1m", Some "fact-a"); Metric("cost", "£2m", Some "fact-b") ]
                ]

            // fact-a was superseded by fact-a2; fact-c was superseded but is
            // not cited; fact-b is cited but not superseded.
            let supersededBy = Map.ofList [ "fact-a", Some "fact-a2"; "fact-c", None ]

            let flags = NarrativeFacts.staleFlags supersededBy doc

            Expect.equal
                flags
                [
                    {
                        SupersededFactId = "fact-a"
                        SupersededByFactId = Some "fact-a2"
                    }
                ]
                "only the cited-and-superseded fact is flagged, with its head"
        }

        test "findStaleNarratives surfaces exactly the store's narratives that cite a superseded fact" {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let citesA = docOf [ Paragraph [ Metric("rev", "£1m", Some "fact-a") ] ]
            let citesB = docOf [ Paragraph [ Metric("cost", "£2m", Some "fact-b") ] ]
            let citesNone = docOf [ Paragraph [ Text "no facts here" ] ]

            let idA = seed store "ModA" citesA
            seed store "ModB" citesB |> ignore
            seed store "ModNone" citesNone |> ignore

            let supersededBy = Map.ofList [ "fact-a", Some "fact-a2" ]

            let flagged =
                NarrativeSupersession.findStaleNarratives store "s1" 50 supersededBy
                |> Async.RunSynchronously

            Expect.equal (List.length flagged) 1 "exactly one narrative flagged"
            let (info, flags) = flagged[0]
            Expect.equal info.Id idA "the flagged narrative is the one citing fact-a"
            Expect.equal (flags |> List.map _.SupersededFactId) [ "fact-a" ] "flagged for fact-a"

            // Empty supersession set ⇒ no work, no flags.
            let none =
                NarrativeSupersession.findStaleNarratives store "s1" 50 Map.empty
                |> Async.RunSynchronously

            Expect.isEmpty none "an empty superseded set flags nothing"
        }

        testList "the citation algebra" [
            let seven = [
                NarrativeFacts.CitationRef.Fact "f-abc"
                NarrativeFacts.CitationRef.Calc "margin-ratio"
                NarrativeFacts.CitationRef.Forecast "weekly-trend"
                NarrativeFacts.CitationRef.ModelledFact "mf-1"
                NarrativeFacts.CitationRef.View "trading/revenue@site=s2;day=2026-10-02"
                NarrativeFacts.CitationRef.Knowledge "policies/doc-trading@1#1"
                NarrativeFacts.CitationRef.Session("sess-1", "c0ffee")
            ]

            test "each of the seven kinds renders as the reference it reads back from" {
                for citation in seven do
                    Expect.equal
                        (NarrativeFacts.CitationRef.tryParse (NarrativeFacts.CitationRef.render citation))
                        (Some citation)
                        (NarrativeFacts.CitationRef.render citation)

                Expect.equal
                    (seven |> List.map NarrativeFacts.CitationRef.render)
                    [
                        "f-abc"
                        "calc:margin-ratio"
                        "fcst:weekly-trend"
                        "mfact:mf-1"
                        "view:trading/revenue@site=s2;day=2026-10-02"
                        "knowledge:policies/doc-trading@1#1"
                        "session:sess-1:c0ffee"
                    ]
                    "the written forms"
            }

            test "a reference of no kind the algebra reads does not parse" {
                for reference in [ "wiki:page"; "calc:"; "session:sess-1"; "session::c0ffee"; "session:sess-1:" ] do
                    Expect.equal (NarrativeFacts.CitationRef.tryParse reference) None reference

                Expect.equal
                    (NarrativeFacts.CitationRef.parseAll [ "f1"; "wiki:page"; "calc:c" ])
                    ([ NarrativeFacts.CitationRef.Fact "f1"; NarrativeFacts.CitationRef.Calc "c" ], [ "wiki:page" ])
                    "the readable and the unreadable, apart"
            }

            test "chunk metadata carries every kind losslessly, and still reads a bare fact list" {
                let awkward = NarrativeFacts.CitationRef.Knowledge "notes/a,b%2C@1#0"
                let all = seven @ [ awkward ]
                let encoded = NarrativeFacts.CitationRef.encodeMetadata all

                Expect.equal (NarrativeFacts.CitationRef.decodeMetadata encoded) (all |> List.map Ok) "round trip"

                Expect.equal
                    (NarrativeFacts.CitationRef.decodeMetadata "f1, f2")
                    [
                        Ok(NarrativeFacts.CitationRef.Fact "f1")
                        Ok(NarrativeFacts.CitationRef.Fact "f2")
                    ]
                    "the legacy bare fact list"

                Expect.isError
                    (NarrativeFacts.CitationRef.decodeMetadata "wiki:page" |> List.head)
                    "an unreadable entry"
            }

            test "a chart's bindings are references wherever the chart sits" {
                let chart refs =
                    Component("line-chart", Map.ofList [ NarrativeFacts.FactRefsProp, refs; "title", "T" ])

                let doc =
                    docOf [
                        chart "f1, calc:c"
                        Card {
                            Heading = None
                            Image = None
                            Body = [ Tabs [ "a", [ chart "view:v;f2" ] ] ]
                        }
                        Accordion [ "b", [ chart "knowledge:k" ] ]
                    ]

                Expect.equal
                    (NarrativeFacts.factRefs doc)
                    (Set.ofList [ "f1"; "calc:c"; "view:v"; "f2"; "knowledge:k" ])
                    "every binding, nested or not"
            }

            test "a block's provenance cites each fact it served, once, in order" {
                let provenance: ToolUp.Platform.AI.BlockProvenance = {
                    Kind = "table"
                    Request = "{}"
                    FactIds = [ "f2"; "f1"; "f2" ]
                    Withheld = []
                    TableId = "t"
                    Metric = "revenue"
                    Period = "2026-10-01"
                    ViewCitations = Some []
                }

                Expect.equal
                    (ToolUp.Facts.Presentation.Provenance.citations provenance)
                    [ NarrativeFacts.CitationRef.Fact "f2"; NarrativeFacts.CitationRef.Fact "f1" ]
                    ""

                Expect.equal
                    (ToolUp.Facts.Presentation.Provenance.citations { provenance with ViewCitations = None })
                    (ToolUp.Facts.Presentation.Provenance.citations provenance)
                    "stored before blocks recorded view citations, it cites its facts as before"
            }

            test "a block mixing table reads and view reads cites both, each once, in the order served" {
                let provenance: ToolUp.Platform.AI.BlockProvenance = {
                    Kind = "proposed"
                    Request = "{}"
                    FactIds = [ "f2"; "f1"; "f2" ]
                    Withheld = []
                    TableId = "t"
                    Metric = "revenue"
                    Period = ""
                    ViewCitations = Some [ "view:v@1/b"; "view:v@1/a"; "view:v@1/b"; "v@1/c" ]
                }

                Expect.equal
                    (ToolUp.Facts.Presentation.Provenance.citations provenance)
                    [
                        NarrativeFacts.CitationRef.Fact "f2"
                        NarrativeFacts.CitationRef.Fact "f1"
                        NarrativeFacts.CitationRef.View "v@1/b"
                        NarrativeFacts.CitationRef.View "v@1/a"
                        NarrativeFacts.CitationRef.View "v@1/c"
                    ]
                    "the facts, then the view points; one recorded without its prefix is still a view's"
            }

            test "redaction drops a denied chart binding, and its series, and names it withheld" {
                let doc =
                    docOf [
                        Card {
                            Heading = None
                            Image = None
                            Body = [
                                Component(
                                    "chart",
                                    Map.ofList [
                                        "factRefs", "f1,f2"
                                        "chart.kind", "bar"
                                        "chart.title", "T"
                                        "chart.points", "Jan=4417;Feb=5528"
                                        "chart.artifactKey", "result-1"
                                    ]
                                )
                            ]
                        }
                        Component("gauge", Map.ofList [ "factRefs", "f2"; "value", "6639"; "caption", "up to 6639" ])
                    ]

                let redacted =
                    NarrativeFacts.redactDeniedFacts (Map.ofList [ "f2", "Internal" ]) doc

                match redacted.Sections.Head.Elements with
                | [ Card { Body = [ Component("chart", kept) ] }; Component("gauge", emptied) ] ->
                    Expect.equal
                        kept
                        (Map.ofList [
                            "factRefs", "f1"
                            "chart.kind", "bar"
                            "chart.title", "T"
                            NarrativeFacts.WithheldProp, NarrativeFacts.notDisclosableMarker "Internal"
                        ])
                        "the permitted binding and the chart's kind and title stay; the series goes, since no point says which reference it came from"

                    Expect.equal
                        emptied
                        (Map.ofList [ NarrativeFacts.WithheldProp, NarrativeFacts.notDisclosableMarker "Internal" ])
                        "a component whose props the platform does not know keeps none of them"
                | other -> failtestf "the document's shape changed: %A" other

                Expect.isEmpty
                    (NarrativeFacts.factRefs redacted |> Set.filter ((=) "f2"))
                    "the denied id is bound nowhere"
            }
        ]
    ]