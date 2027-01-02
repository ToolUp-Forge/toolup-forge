// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.AnswerVerifierTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Grounding
open Fuaran.Facts
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.AI
open ToolUp.AI.AnswerVerifier
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.KernelFixtures

// ─── The numeric-fidelity answer gate ────────────────────────────────
//
// Covered: the canonicalisation table (unicode minus / percent-vs-fraction
// / currency / thousands / parenthesised negatives / rounding-aware match),
// verdicts across the three states (Verified / Unmatched / NoFactsInScope),
// the RetrievedSource → ScopedFact projection, and the gate modes —
// `Off`-mode byte-parity plus `Annotate` footnote / `Strict` withholding,
// and the classes a chat turn admits a number by beyond a Fact.

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// A metric registered with a percent display format (P1) — exercises the
/// registry-driven precision path in `verify`.
let private shareMetric: MetricDefinition = {
    metric "share" "Share of Voice" "%" "ratio" "P1" with
        Direction = HigherIsBetter
}

let private registry: IMetricRegistry =
    MetricRegistry.build [
        {
            Module = "test"
            Definition = shareMetric
        }
    ] []

let private factSource (factId: string) (rendering: string) : RetrievedSource = {
    DocumentId = ""
    DocumentName = ""
    Snippet = rendering
    Score = 1.0
    Origin = Fact
    LocationHint = None
    OriginalRef = None
    Scope = None
    ChunkId = None
    FactId = Some factId
    FactRendering = Some rendering
    FactMetric = None
    FactFreshness = Some FactFresh
    FactSupersededBy = None
    Span = None
}

let private docSource (snippet: string) : RetrievedSource = {
    DocumentId = "d1"
    DocumentName = "notes.txt"
    Snippet = snippet
    Score = 0.4
    Origin = Note
    LocationHint = None
    OriginalRef = None
    Scope = None
    ChunkId = Some "c1"
    FactId = None
    FactRendering = None
    FactMetric = None
    FactFreshness = None
    FactSupersededBy = None
    Span = None
}

/// Build a `ScopedFact` directly, with the metric id a retrieved or a tool
/// result's Fact carries (empty for one that carries none).
let private scoped (factId: string) (rendering: string) (metric: string) : ScopedFact = {
    FactId = factId
    Rendering = rendering
    Metric = metric
    Inputs = []
}

/// A metric that sums across subjects, within one unit.
let private revenueMetric: MetricDefinition = {
    shareMetric with
        Id = "revenue"
        Name = "Revenue"
        Unit = unitOf "GBP"
        Dimensionality = "currency"
        DisplayFormat = formatOf "N0"
        RollUp = Some(Additive(DecimalText.ofDecimal 1m))
}

let private derivedRegistry: IMetricRegistry =
    MetricRegistry.build [
        {
            Module = "test"
            Definition = revenueMetric
        }
        {
            Module = "test"
            Definition = {
                shareMetric with
                    RollUp = Some NonAdditive
            }
        }
    ] []

/// A total a fact tool computed from `inputs`.
let private derivedTotal (rendering: string) (metric: string) (inputs: string list) : ScopedFact = {
    FactId = ""
    Rendering = rendering
    Metric = metric
    Inputs = inputs
}

/// Two sites' figures and the total a fact tool summed from them.
let private twoSites = [
    scoped "site-a" "1,200" "revenue"
    scoped "site-b" "800" "revenue"
    derivedTotal "2,000" "revenue" [ "site-a"; "site-b" ]
]

// ─── The labelled corpus ─────────────────────────────────────────────
//
// Synthetic assistant answers for an invented grocer (sites North and
// South, categories bakery, dairy and produce). Each answer is a list of
// segments, one sentence each as the gate reads sentences, and each segment
// names the class every token in it should be admitted by, in order, or
// `unverified` for a token no class admits. A segment holding an
// `unverified` token must be withheld under `Strict`; any other must
// survive it.

/// A tool result carrying facts, as a fact tool prints them.
let private factsResult (facts: (string * string * string * string) list) : string =
    facts
    |> List.map (fun (factId, subject, metric, rendering) ->
        sprintf """{"factId":"%s","subject":"%s","metric":"%s","rendering":"%s"}""" factId subject metric rendering)
    |> String.concat ","
    |> sprintf """{"facts":[%s]}"""

let private strictGate =
    Some {
        Mode = AnswerGateStrict
        Verifier = NumericFidelityVerifier()
    }

let private annotateGate =
    Some {
        Mode = AnswerGateAnnotate
        Verifier = NumericFidelityVerifier()
    }

type private CorpusCase = {
    Name: string
    /// The user's message for the turn.
    Question: string
    /// The turn's tool results, as the model was shown them.
    ToolResults: string list
    /// The citable references those results named, as their kinds resolved
    /// them: the reference, its renderings, its value. A reference that did
    /// not resolve current is absent.
    References: (string * string list * decimal option) list
    /// The answer, segment by segment, with the expected class of each token.
    Segments: (string * string list) list
}

module private Corpus =
    let northWeek46 = "n46", "site/north", "revenue", "£12,400"
    let northWeek45 = "n45", "site/north", "revenue", "£10,000"
    let south = "s46", "site/south", "revenue", "£9,800"
    let bakery = "cb", "category/bakery", "revenue", "£5,200"
    let dairy = "cd", "category/dairy", "revenue", "£4,100"
    let produce = "cp", "category/produce", "revenue", "£3,050"

    let categoryTotal =
        """{"totals":[{"group":"all","metric":"revenue","rendering":"£12,350","inputFactIds":["cb","cd","cp"]}]}"""

    let siteRows =
        """{"ranked":[{"rank":1,"factId":"r1","subject":"site/north","metric":"revenue","rendering":"£12,400"},{"rank":2,"factId":"r2","subject":"site/south","metric":"revenue","rendering":"£9,800"},{"rank":3,"factId":"r3","subject":"site/east","metric":"revenue","rendering":"£7,700"},{"rank":4,"factId":"r4","subject":"site/west","metric":"revenue","rendering":"£6,100"}]}"""

    let priceList = "pricelist:autumn/sku-12", [ "£4.50" ], Some 4.50m

    let ordersWeek46 = "o46", "site/north", "orders", "522"

    /// A drawing tool's result: counts, a period and a title, never a value.
    let chartSummary =
        "Drew a line chart of revenue from fact table 'sales' over 2026-W40 to 2026-W46, titled \"Weekly revenue\": 7 point(s) read, none withheld. The user sees the block; this result carries none of its values, so state none."

    /// Answers a grounded assistant gives: every segment should survive.
    let ordinary: CorpusCase list = [
        {
            Name = "a figure and the week it belongs to"
            Question = "What was revenue at the North site last week?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "Revenue at the North site was £12,400 in week 46.", [ "grounded"; "not-a-quantity" ]
            ]
        }
        {
            Name = "a calendar date"
            Question = "How fresh is the North figure?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "North took £12,400. ", [ "grounded" ]
                "The figures were refreshed on 16 November 2026.", [ "not-a-quantity"; "not-a-quantity" ]
            ]
        }
        {
            Name = "a year in a period reference"
            Question = "How did the South site do?"
            ToolResults = [ factsResult [ south ] ]
            References = []
            Segments = [
                "In 2025, revenue at the South site was £9,800.", [ "not-a-quantity"; "grounded" ]
            ]
        }
        {
            Name = "a quarter label"
            Question = "Summarise the quarter."
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "In Q3 2026 the North site took £12,400.", [ "not-a-quantity"; "not-a-quantity"; "grounded" ]
            ]
        }
        {
            Name = "a numbered list of grounded figures"
            Question = "Show me the top three categories by revenue."
            ToolResults = [ factsResult [ bakery; dairy; produce ] ]
            References = []
            Segments = [
                "The top three categories:\n", []
                "1. Bakery took £5,200\n", [ "not-a-quantity"; "grounded" ]
                "2. Dairy took £4,100\n", [ "not-a-quantity"; "grounded" ]
                "3. Produce took £3,050", [ "not-a-quantity"; "grounded" ]
            ]
        }
        {
            Name = "the instruction echo, in digits"
            Question = "Show me the top 3 categories by revenue."
            ToolResults = [ factsResult [ bakery; dairy; produce ] ]
            References = []
            Segments = [
                "The top 3 categories were bakery, dairy and produce. ", [ "instruction-echo" ]
                "Bakery led with £5,200.", [ "grounded" ]
            ]
        }
        {
            Name = "the instruction echo, asked in words"
            Question = "Which were the top three categories?"
            ToolResults = [ factsResult [ bakery; dairy; produce ] ]
            References = []
            Segments = [
                "The top 3 categories were bakery, dairy and produce.", [ "instruction-echo" ]
            ]
        }
        {
            Name = "a structural count of the results' rows"
            Question = "Rank the sites by revenue."
            ToolResults = [ siteRows ]
            References = []
            Segments = [
                "There are 4 sites in the ranking. ", [ "structural-count" ]
                "North led with £12,400.", [ "grounded" ]
            ]
        }
        {
            Name = "a structural count of the subjects the figures cite"
            Question = "Compare North and South."
            ToolResults = [ factsResult [ northWeek46; south ] ]
            References = []
            Segments = [
                "The 2 sites took £12,400 and £9,800.", [ "structural-count"; "grounded"; "grounded" ]
            ]
        }
        {
            Name = "a difference and a percentage change, re-derived"
            Question = "How did North do week on week?"
            ToolResults = [ factsResult [ northWeek46; northWeek45 ] ]
            References = []
            Segments = [
                "North rose by £2,400 to £12,400. ", [ "comparison"; "grounded" ]
                "That is an increase of 24.0%.", [ "comparison" ]
            ]
        }
        {
            Name = "a ratio and a share, re-derived"
            Question = "How big is bakery?"
            ToolResults = [ factsResult [ bakery; dairy; produce ]; categoryTotal ]
            References = []
            Segments = [
                "Bakery took 42.1% of the total. ", [ "comparison" ]
                "It sold 1.27 times what dairy did.", [ "comparison" ]
            ]
        }
        {
            Name = "an additive derived total"
            Question = "What did the categories take together?"
            ToolResults = [ factsResult [ bakery; dairy; produce ]; categoryTotal ]
            References = []
            Segments = [ "Together they took £12,350.", [ "derived-total" ] ]
        }
        {
            Name = "a registered citable reference"
            Question = "What is the list price of SKU 12?"
            ToolResults = [ factsResult [ bakery ]; """{"reference":"pricelist:autumn/sku-12"}""" ]
            References = [ priceList ]
            Segments = [ "The list price is £4.50.", [ "citable-reference" ] ]
        }
        {
            Name = "a time of day and ordinals"
            Question = "When did the data land, and how did the categories rank?"
            ToolResults = [ factsResult [ bakery; dairy ] ]
            References = []
            Segments = [
                "The data landed at 09:30. ", [ "not-a-quantity"; "not-a-quantity" ]
                "Bakery ranked 1st and dairy 2nd.", [ "not-a-quantity"; "not-a-quantity" ]
            ]
        }
        {
            Name = "a numbered heading"
            Question = "Write it up by site."
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "## 2. Revenue by site\n", [ "not-a-quantity" ]
                "North took £12,400.", [ "grounded" ]
            ]
        }
        {
            Name = "no facts in scope: the question's own count and a date"
            Question = "List the top 5 categories."
            ToolResults = []
            References = []
            Segments = [
                "These are the top 5 categories. ", [ "instruction-echo" ]
                "The list was last reviewed on 3 March 2026.", [ "not-a-quantity"; "not-a-quantity" ]
            ]
        }
        {
            Name = "a tool result's own count"
            Question = "Chart weekly revenue at North."
            ToolResults = [ chartSummary ]
            References = []
            Segments = [ "The chart shows 7 points of weekly revenue.", [ "tool-result-count" ] ]
        }
        {
            Name = "fiscal labels"
            Question = "How did the fiscal year start?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "In fiscal period 3 of FY2027 North took £12,400. ", [ "not-a-quantity"; "not-a-quantity"; "grounded" ]
                "Q3 FY27 closed on that figure.", [ "not-a-quantity"; "not-a-quantity" ]
            ]
        }
        {
            Name = "a ratio of two metrics"
            Question = "What was North's average order value?"
            ToolResults = [ factsResult [ northWeek46; ordersWeek46 ] ]
            References = []
            Segments = [
                "North took £12,400 from 522 orders, an average order value of £23.75.",
                [ "grounded"; "grounded"; "comparison" ]
            ]
        }
    ]

    /// Figures that must never pass: every segment holding one is withheld.
    let adversarial: CorpusCase list = [
        {
            Name = "an invented figure"
            Question = "What was North's revenue?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "Revenue at the North site was £13,900.", [ "unverified" ] ]
        }
        {
            Name = "a quantity claim with no Facts in scope"
            Question = "How did we do last quarter?"
            ToolResults = []
            References = []
            Segments = [ "Revenue grew 18% last quarter.", [ "unverified" ] ]
        }
        {
            Name = "a whole number with no Facts in scope"
            Question = "How big is the estate?"
            ToolResults = []
            References = []
            Segments = [ "We have 12 stores.", [ "unverified" ] ]
        }
        {
            Name = "a currency amount the user typed, repeated"
            Question = "Did North reach £15,000?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "North did not reach £15,000.", [ "unverified" ] ]
        }
        {
            Name = "a percentage the user typed, repeated"
            Question = "Did bakery grow by 5%?"
            ToolResults = [ factsResult [ bakery ] ]
            References = []
            Segments = [ "Bakery grew by 5%.", [ "unverified" ] ]
        }
        {
            Name = "the asked count with a different noun"
            Question = "Show me the top three categories."
            ToolResults = [ factsResult [ bakery; dairy ] ]
            References = []
            Segments = [ "We trade in 3 markets.", [ "unverified" ] ]
        }
        {
            Name = "the asked count as a percentage"
            Question = "What were the top 3 categories?"
            ToolResults = [ factsResult [ bakery; dairy; produce ] ]
            References = []
            Segments = [ "The top category grew 3%.", [ "unverified" ] ]
        }
        {
            Name = "a year used as a quantity"
            Question = "How many units did North sell?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "North sold 2025 units.", [ "unverified" ] ]
        }
        {
            Name = "a comparison the Facts do not bear out"
            Question = "How did North do week on week?"
            ToolResults = [ factsResult [ northWeek46; northWeek45 ] ]
            References = []
            Segments = [ "North revenue rose 30%.", [ "unverified" ] ]
        }
        {
            Name = "a decimal figure"
            Question = "What was the average basket?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "The average basket was £23.75.", [ "unverified" ] ]
        }
        {
            Name = "a reference that did not resolve current"
            Question = "What is the list price of SKU 12?"
            ToolResults = [ factsResult [ bakery ]; """{"reference":"pricelist:spring/sku-12"}""" ]
            References = []
            Segments = [ "The list price is £4.20.", [ "unverified" ] ]
        }
        {
            Name = "the results' row count as a percentage"
            Question = "Rank the sites by revenue."
            ToolResults = [ siteRows ]
            References = []
            Segments = [ "Revenue rose 4%.", [ "unverified" ] ]
        }
        {
            Name = "a number ending a sentence, not a list marker"
            Question = "How did sales move?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "Sales fell by 3. ", [ "unverified" ]; "Margins held.", [] ]
        }
        {
            Name = "a figure with a scale suffix"
            Question = "What was revenue?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "Revenue was 3m.", [ "unverified" ] ]
        }
        {
            Name = "weeks counted, not a week named"
            Question = "When did North open?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "North opened 46 weeks ago.", [ "unverified" ] ]
        }
        {
            Name = "a ratio written like a time"
            Question = "What is the staff ratio?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "The ratio was 3:2.", [ "unverified"; "unverified" ] ]
        }
        {
            Name = "a count no tool returned"
            Question = "Chart weekly revenue at North."
            ToolResults = [ chartSummary ]
            References = []
            Segments = [ "The chart shows 9 points.", [ "unverified" ] ]
        }
        {
            Name = "a tool's count, counting a different noun"
            Question = "Chart weekly revenue at North."
            ToolResults = [ chartSummary ]
            References = []
            Segments = [ "North has 7 stores.", [ "unverified" ] ]
        }
        {
            Name = "a change whose base figure is unrecorded"
            Question = "How did North do week on week?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "North revenue rose 24%.", [ "unverified" ] ]
        }
        {
            Name = "a number dressed as a fiscal label"
            Question = "How did the fiscal year go?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [
                "Sales fell in fiscal period 47. ", [ "unverified" ]
                "Revenue reached FY 4,500.", [ "unverified" ]
            ]
        }
        {
            Name = "a ratio of one recorded and one unrecorded figure"
            Question = "What was North's average order value?"
            ToolResults = [ factsResult [ northWeek46 ] ]
            References = []
            Segments = [ "The average order value was £23.75.", [ "unverified" ] ]
        }
        {
            Name = "a ratio of two metrics the Facts do not bear out"
            Question = "What was North's average order value?"
            ToolResults = [ factsResult [ northWeek46; ordersWeek46 ] ]
            References = []
            Segments = [ "The average order value was £25.10.", [ "unverified" ] ]
        }
    ]

    let answerOf (case: CorpusCase) =
        case.Segments |> List.map fst |> String.concat ""

    /// The turn a case's answer was given in, as the assistant handler
    /// assembles it from the turn's tool results.
    let turnOf (case: CorpusCase) : AnswerTurn = {
        Facts = case.ToolResults |> List.collect toolResultFacts
        Subjects = case.ToolResults |> List.collect toolResultSubjects |> Map.ofList
        PeriodStarts = case.ToolResults |> List.collect toolResultPeriodStarts |> Map.ofList
        References =
            case.References
            |> List.map (fun (reference, renderings, value) -> {
                Reference = reference
                Renderings = renderings
                Value = value
                RunMode = None
            })
        Question = case.Question
        ResultCounts = case.ToolResults |> List.collect toolResultCounts
        StatedCounts = case.ToolResults |> List.collect toolResultStatedCounts
    }

    /// A verdict's class, as the corpus labels it.
    let labelOf (admission: AdmissionClass option) : string =
        match admission with
        | None -> "unverified"
        | Some GroundedValue -> "grounded"
        | Some DerivedTotal -> "derived-total"
        | Some(CitableReference _) -> "citable-reference"
        | Some(ModelledReference(_, runMode)) -> "modelled-reference:" + runMode
        | Some(DeclaredComparison _) -> "comparison"
        | Some InstructionEcho -> "instruction-echo"
        | Some ToolResultCount -> "tool-result-count"
        | Some StructuralCount -> "structural-count"
        | Some(NotAQuantity _) -> "not-a-quantity"
        | Some(DocumentCitation _) -> "document-attributed"

    /// The verification stage over one turn, with no audit join.
    let stage (gate: AnswerGate option) (turn: AnswerTurn) (answer: string) =
        runVerificationStageForTurn
            gate
            (Some derivedRegistry)
            turn
            answer
            None
            None
            AnswerAuditJoin.none
            "scope"
            (System.Guid.NewGuid())
            (System.Guid.NewGuid())
            "prov"
            "model"
            silentLogger
        |> Async.RunSynchronously

    /// The answer a gate leaves of a case.
    let runStrict (gate: AnswerGate option) (case: CorpusCase) : string =
        stage gate (turnOf case) (answerOf case) |> fst

    /// What `Strict` did to the corpus, through `run` (the answer gate's
    /// output text for a case): ordinary segments wrongly withheld, and
    /// segments holding an unverified figure that passed.
    let measure (run: CorpusCase -> string) : int * int =
        ordinary @ adversarial
        |> List.fold
            (fun (wronglyWithheld, passed) case ->
                let output = run case

                case.Segments
                |> List.fold
                    (fun (w, p) (text, labels) ->
                        let survived = output.Contains(text.Trim())

                        if List.contains "unverified" labels then
                            w, (if survived then p + 1 else p)
                        else
                            (if survived then w else w + 1), p)
                    (wronglyWithheld, passed))
            (0, 0)

// These pin a member kept, working, until the major version that removes it.
#nowarn "44"

let private obsoleteParseTests =
    testList "AnswerGateMode.parse" [
        testCase "recognised modes"
        <| fun _ ->
            Expect.equal (AnswerGateMode.parse "annotate") AnswerGateAnnotate "annotate"
            Expect.equal (AnswerGateMode.parse "Strict") AnswerGateStrict "case-insensitive"

        testCase "unknown / null resolves to Off"
        <| fun _ ->
            Expect.equal (AnswerGateMode.parse "nonsense") AnswerGateOff "unknown → Off"
            Expect.equal (AnswerGateMode.parse null) AnswerGateOff "null → Off"
    ]

#warnon "44"

let tests =
    testList "Phase 523 numeric-fidelity answer gate" [

        // ── canonicalisation table ────────────────────────────
        testList "canonicalisation" [
            testCase "unicode minus folds to ASCII"
            <| fun _ -> Expect.equal (Canonical.parse "−1.34") (Some(-1.34m, 2)) "U+2212 minus parses as -1.34"

            testCase "percent folds to its fraction"
            <| fun _ -> Expect.equal (Canonical.parse "-134%") (Some(-1.34m, 2)) "-134% is the fraction -1.34"

            testCase "currency + thousands separators strip"
            <| fun _ -> Expect.equal (Canonical.parse "£21,800") (Some(21800m, 0)) "£21,800 is 21800"

            testCase "parenthesised value is negative"
            <| fun _ -> Expect.equal (Canonical.parse "(1,234)") (Some(-1234m, 0)) "accountancy negative"

            testCase "percent with a decimal"
            <| fun _ -> Expect.equal (Canonical.parse "15.0%") (Some(0.15m, 3)) "15.0% is 0.15 (fraction precision 3)"

            testCase "non-numeric parses to None"
            <| fun _ -> Expect.isNone (Canonical.parse "n/a") "no numeric core"

            testCase "a rounded quote matches the fuller fact value at the quoted precision"
            <| fun _ ->
                // -1.3 (1 dp) is a faithful rounding of -1.34.
                Expect.isTrue (Canonical.valuesMatch 1 -1.3m -1.34m) "−1.3 matches −1.34 at 1 dp"

            testCase "-134% matches a stored -1.34"
            <| fun _ -> Expect.isTrue (Canonical.valuesMatch 2 -1.34m -1.34m) "percent form matches the fraction"

            testCase "a genuinely different number does not match"
            <| fun _ -> Expect.isFalse (Canonical.valuesMatch 0 25000m 21800m) "£25,000 ≠ £21,800"

            testCase "format precision: P1 is three fraction decimals"
            <| fun _ -> Expect.equal (Canonical.formatPrecision (formatOf "P1")) (Some 3) "percent scales by 100"

            testCase "format precision: C0 is zero"
            <| fun _ -> Expect.equal (Canonical.formatPrecision (formatOf "C0")) (Some 0) "currency, no decimals"

            testCase "empty format has no precision"
            <| fun _ -> Expect.isNone (Canonical.formatPrecision (formatOf "")) "verbatim"
        ]

        // ── verdicts across the three states ──────────────────
        testList "verdicts" [
            testCase "a verbatim fact quote verifies"
            <| fun _ ->
                let v =
                    NumericFidelity.verify
                        "Revenue was £21,800 this quarter."
                        [ scoped "f1" "£21,800" "" ]
                        None
                        "Annotate"

                Expect.equal v.Verified 1 "one verified"
                Expect.equal v.Unmatched 0 "none unmatched"
                Expect.equal (v.Numbers |> List.head).Verdict NumberVerified "verdict is Verified"
                Expect.equal (v.Numbers |> List.head).MatchedFactId (Some "f1") "matched fact id surfaced"

            testCase "an alternative legal rendering still verifies"
            <| fun _ ->
                // The fact renders as "£21,800"; the answer quotes "21800".
                let v =
                    NumericFidelity.verify "It came to 21800." [ scoped "f1" "£21,800" "" ] None "Annotate"

                Expect.equal v.Verified 1 "21800 verifies against £21,800"

            testCase "an invented number is unmatched"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Revenue was £25,000." [ scoped "f1" "£21,800" "" ] None "Annotate"

                Expect.equal v.Unmatched 1 "one unmatched"
                Expect.equal (v.Numbers |> List.head).Verdict NumberUnmatched "verdict is Unmatched"

            testCase "no facts in scope ⇒ NoFactsInScope, never Unmatched"
            <| fun _ ->
                let v = NumericFidelity.verify "Revenue was £21,800." [] None "Annotate"
                Expect.equal v.Unverifiable 1 "one unverifiable"
                Expect.equal v.Unmatched 0 "never flagged as unmatched without facts"
                Expect.equal (v.Numbers |> List.head).Verdict NoFactsInScope "verdict is NoFactsInScope"

            testCase "percent fact verifies a fraction-quoted token (registry-driven)"
            <| fun _ ->
                // Fact renders "15.0%" (0.15); the answer quotes the fraction.
                let v =
                    NumericFidelity.verify
                        "Its share is 0.15 of the market."
                        [ scoped "f2" "15.0%" "share" ]
                        (Some registry)
                        "Annotate"

                Expect.equal v.Verified 1 "0.15 verifies against 15.0%"

            testCase "citation markers are not treated as quantities"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Revenue rose [1] sharply." [ scoped "f1" "£21,800" "" ] None "Annotate"

                Expect.equal v.Numbers.Length 0 "the [1] citation marker is skipped"
        ]

        // ── ScopedFact projection ─────────────────────────────────────
        testList "scopedFacts projection" [
            testCase "fact-origin sources project; non-fact sources drop"
            <| fun _ ->
                let facts =
                    scopedFacts [ factSource "f1" "£21,800"; docSource "some prose with 500 in it" ]

                Expect.equal (facts |> List.map _.FactId) [ "f1" ] "only the fact-origin source projects"
                Expect.equal (facts |> List.map _.Rendering) [ "£21,800" ] "rendering carried"
        ]

        // ── A derived total, checked against the facts it was summed from ──
        testList "derived-value match" [
            testCase "a two-site total verifies, and its verdict names both inputs"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Both sites together took £2,000." twoSites (Some derivedRegistry) "Strict"

                Expect.equal v.Verified 1 "the total verifies"
                Expect.equal v.Unmatched 0 "nothing unmatched"
                let number = List.exactlyOne v.Numbers
                Expect.equal number.DerivedFrom (Some [ "site-a"; "site-b" ]) "the verdict names the facts"
                Expect.isNone number.MatchedFactId "and no tool, and no single fact"

            testCase "a total within the declared tolerance verifies"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Together: 2,001." twoSites (Some derivedRegistry) "Strict"

                Expect.equal v.Verified 1 "one unit of slack is the metric's declared tolerance"

            testCase "a total off by more than the tolerance does not verify"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Together: 2,005." twoSites (Some derivedRegistry) "Strict"

                Expect.equal v.Unmatched 1 "five units out is a different number"
                Expect.isNone (List.exactlyOne v.Numbers).DerivedFrom "and names no inputs"

            testCase "a total quoted when one input is out of scope does not verify"
            <| fun _ ->
                let facts = [
                    scoped "site-a" "1,200" "revenue"
                    derivedTotal "2,000" "revenue" [ "site-a"; "site-b" ]
                ]

                let v =
                    NumericFidelity.verify "Together: 2,000." facts (Some derivedRegistry) "Strict"

                Expect.equal v.Unmatched 1 "site-b is not in scope, so the total stands on nothing"

            testCase "a non-additive metric's total never verifies"
            <| fun _ ->
                let facts = [
                    scoped "a" "10.0%" "share"
                    scoped "b" "20.0%" "share"
                    derivedTotal "30.0%" "share" [ "a"; "b" ]
                ]

                let v =
                    NumericFidelity.verify "Combined share 30.0%." facts (Some derivedRegistry) "Strict"

                Expect.equal v.Unmatched 1 "a share does not add up, whatever a tool printed"

            testCase "without a registry no total verifies"
            <| fun _ ->
                let v = NumericFidelity.verify "Together: 2,000." twoSites None "Strict"
                Expect.equal v.Unmatched 1 "no declaration, no tolerance, no match"

            testCase "the inputs' own figures still verify as facts"
            <| fun _ ->
                let v =
                    NumericFidelity.verify "Site A took 1,200 and B 800." twoSites (Some derivedRegistry) "Strict"

                Expect.equal v.Verified 2 "each site's figure is a fact in scope"
                Expect.isTrue (v.Numbers |> List.forall (fun n -> n.DerivedFrom.IsNone)) "matched as facts"
        ]

        // ── The facts a fact tool's result put in front of the model ───
        testList "toolResultFacts" [
            testCase "a fact entry carries its id, rendering and metric"
            <| fun _ ->
                let facts =
                    toolResultFacts
                        """{"ranked":[{"rank":1,"factId":"f1","metric":"revenue","rendering":"1,200"}],"withheldCount":0}"""

                Expect.equal facts [ scoped "f1" "1,200" "revenue" ] "one fact"

            testCase "a withheld marker contributes nothing"
            <| fun _ ->
                let facts =
                    toolResultFacts
                        """{"facts":[],"withheld":[{"factId":"f9","policyRef":"licence-x","status":"withheld"}]}"""

                Expect.isEmpty facts "an id and a policy are not a value"

            testCase "a derived total and its inputs"
            <| fun _ ->
                let facts =
                    toolResultFacts
                        """{"totals":[{"group":"bakery","metric":"revenue","rendering":"2,000","inputFactIds":["a","b"],"inputs":[{"factId":"a","metric":"revenue","rendering":"1,200"},{"factId":"b","metric":"revenue","rendering":"800"}]}]}"""

                Expect.equal
                    facts
                    [
                        derivedTotal "2,000" "revenue" [ "a"; "b" ]
                        scoped "a" "1,200" "revenue"
                        scoped "b" "800" "revenue"
                    ]
                    "the total, then each input"

            testCase "a result that is not JSON contributes nothing"
            <| fun _ -> Expect.isEmpty (toolResultFacts "The tool was cancelled.") "no facts"
        ]

        // ── gate modes ────────────────────────────────────────
        testList "gate modes" [
            testCase "Off (absent gate) is byte-identical, no verdict"
            <| fun _ ->
                let answer = "Revenue was £25,000."

                let text, verdict =
                    runVerificationStage
                        None
                        None
                        [ factSource "f1" "£21,800" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                Expect.equal text answer "answer returned verbatim"
                Expect.isNone verdict "no verdict when Off"

            testCase "explicit Off mode is also byte-identical"
            <| fun _ ->
                let answer = "Revenue was £25,000."

                let gate =
                    Some {
                        Mode = AnswerGateOff
                        Verifier = NumericFidelityVerifier()
                    }

                let text, verdict =
                    runVerificationStage
                        gate
                        None
                        [ factSource "f1" "£21,800" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                Expect.equal text answer "answer returned verbatim under Off"
                Expect.isNone verdict "no verdict under Off"

            testCase "Annotate appends a footnote and returns the verdict"
            <| fun _ ->
                let answer = "Revenue was £25,000 last year."

                let gate =
                    Some {
                        Mode = AnswerGateAnnotate
                        Verifier = NumericFidelityVerifier()
                    }

                let text, verdict =
                    runVerificationStage
                        gate
                        None
                        [ factSource "f1" "£21,800" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                Expect.stringContains text "£25,000" "the body is not rewritten under Annotate"
                Expect.stringContains text "Unverified figures" "a footnote is appended"
                Expect.equal (verdict |> Option.map _.Unmatched) (Some 1) "verdict reports one unmatched"

            testCase "Strict withholds the unverified sentence behind an inline flag"
            <| fun _ ->
                let answer = "Revenue was £25,000 last year. Margins held steady."

                let gate =
                    Some {
                        Mode = AnswerGateStrict
                        Verifier = NumericFidelityVerifier()
                    }

                let text, verdict =
                    runVerificationStage
                        gate
                        None
                        [ factSource "f1" "£21,800" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                Expect.isFalse (text.Contains "£25,000") "the unverified figure is withheld"
                Expect.stringContains text "figure withheld" "an explicit inline flag replaces the sentence"
                Expect.stringContains text "Margins held steady." "the verified sentence survives"
                Expect.equal (verdict |> Option.map _.Unmatched) (Some 1) "verdict still reports the unmatched figure"

            testCase "Strict leaves a fully-verified answer intact"
            <| fun _ ->
                let answer = "Revenue was £21,800 this quarter."

                let gate =
                    Some {
                        Mode = AnswerGateStrict
                        Verifier = NumericFidelityVerifier()
                    }

                let text, verdict =
                    runVerificationStage
                        gate
                        None
                        [ factSource "f1" "£21,800" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                Expect.equal text answer "a verified answer is untouched"
                Expect.equal (verdict |> Option.map _.Verified) (Some 1) "one verified figure"
        ]

        // ── A figure in the metric's declared currency ────────────────
        testList "a declared currency" [
            let gbp = {
                revenueMetric with
                    Id = "revenue_gbp"
                    DisplayFormat = formatOf "C0"
                    RollUp = None
            }

            let gbpRegistry = MetricRegistry.build [ { Module = "test"; Definition = gbp } ] []

            let rendering = FactRendering.renderFor (Some gbp) (scalar 21240.4m)

            let verify answer facts =
                NumericFidelity.verify answer facts (Some gbpRegistry) "Strict"

            testCase "a £ figure verifies against a GBP C0 fact at the declared precision"
            <| fun _ ->
                Expect.equal rendering "£21,240" "the fact renders in its currency, at the C0 precision"
                Expect.equal (Canonical.formatPrecision gbp.DisplayFormat) (Some 0) "C0 declares no decimals"

                let v = verify "Revenue was £21,240." [ scoped "f1" rendering "revenue_gbp" ]

                Expect.equal v.Verified 1 "£21,240 verifies"
                Expect.equal (v.Numbers |> List.head).MatchedFactId (Some "f1") "against the GBP fact"

            testCase "a figure finer than the declared precision, or a different one, does not"
            <| fun _ ->
                let facts = [ scoped "f1" rendering "revenue_gbp" ]

                Expect.equal (verify "Revenue was £21,240.40." facts).Unmatched 1 "the fact states no pence"
                Expect.equal (verify "Revenue was £21,241." facts).Unmatched 1 "a different figure"

            testCase "the fact's precision is read off its rendering, so a custom format verifies alike"
            <| fun _ ->
                // A custom format is not a display format the kernel admits,
                // and the gate needs none: the rendering carries the precision.
                Expect.isError (Legacy.displayFormatOf "£#,##0") "a custom format is refused"

                let custom = verify "Revenue was £21,240." [ scoped "f1" "£21,240" "" ]

                Expect.equal custom.Verified 1 "the same verdict as the C0 rendering"
        ]

        // ── Accounting negatives ──────────────────────────────────────
        testList "accounting negatives" [
            let strict answer facts =
                NumericFidelity.verify answer facts (Some derivedRegistry) "Strict"

            let only (v: AnswerVerification) = List.exactlyOne v.Numbers

            test "a figure in accounting form matches the negative fact, and its record states the sign" {
                for quoted, rendering, canonical in
                    [
                        "(£21,240)", "-£21,240", "-21240"
                        "(21,240)", "-21,240", "-21240"
                        "(£21,240.50)", "-£21,240.50", "-21240.50"
                        "(12%)", "-12%", "-0.12"
                        "(£21,240)", "(£21,240)", "-21240"
                        "(CHF 1,299)", "-CHF 1,299", "-1299"
                        "(CA$1,299)", "-CA$1,299", "-1299"
                        "(¥1,299)", "-¥1,299", "-1299"
                    ] do
                    let number =
                        only (strict $"The result was {quoted} overall." [ scoped "loss" rendering "" ])

                    Expect.equal number.AdmittedBy (Some GroundedValue) $"{quoted} is grounded"
                    Expect.equal number.MatchedFactId (Some "loss") $"{quoted} names the fact"
                    Expect.equal number.Canonical (Some canonical) $"{quoted} is negative"
                    Expect.equal number.Token quoted "the token is as the answer wrote it"
            }

            test "the same figure without parentheses matches the positive fact and not the negative one" {
                for plain, negative in
                    [
                        "£21,240", "-£21,240"
                        "21,240", "-21,240"
                        "£21,240.50", "-£21,240.50"
                        "12%", "-12%"
                    ] do
                    let positive = only (strict $"The result was {plain}." [ scoped "gain" plain "" ])
                    Expect.equal positive.MatchedFactId (Some "gain") $"{plain} is grounded"
                    Expect.equal positive.Token plain "as written"

                    let wrongSign = strict $"The result was {plain}." [ scoped "loss" negative "" ]
                    Expect.equal wrongSign.Unmatched 1 $"{plain} is not {negative}"
            }

            test "with both signs in scope, the parentheses choose the negative fact" {
                let facts = [ scoped "gain" "£21,240" ""; scoped "loss" "-£21,240" "" ]

                let v = strict "North made £21,240 and South (£21,240)." facts

                Expect.equal (v.Numbers |> List.map _.MatchedFactId) [ Some "gain"; Some "loss" ] "each by its sign"
            }

            test "a figure set in brackets as an aside still matches the positive fact" {
                let number =
                    only (strict "Its share reached a new high (12%)." [ scoped "share" "12%" "" ])

                Expect.equal number.MatchedFactId (Some "share") "the aside is grounded"
                Expect.equal number.Canonical (Some "0.12") "with the value it stated"
            }

            test "a figure in accounting form no fact bears out is withheld" {
                let facts = [ scoped "loss" "-£21,240" "" ]

                let v = strict "South made (£21,241)." facts
                Expect.equal v.Unmatched 1 "a different figure"

                let text, _ =
                    Corpus.stage strictGate (AnswerTurn.ofFacts facts) "South made (£21,241). North held."

                Expect.isFalse (text.Contains "21,241") "the sentence is withheld"
                Expect.stringContains text "North held." "and only that sentence"
            }

            test "a derived total, a comparison and a cited passage are read by the same sign" {
                let total = [
                    scoped "a" "-1,200" "revenue"
                    scoped "b" "-800" "revenue"
                    derivedTotal "-2,000" "revenue" [ "a"; "b" ]
                ]

                let summed = only (strict "Together: (2,000)." total)
                Expect.equal summed.AdmittedBy (Some DerivedTotal) "the total"
                Expect.equal summed.Canonical (Some "-2000") "negative"

                let change =
                    only (
                        strict "The move was (£2,400)." [
                            scoped "a" "£10,000" "revenue"
                            scoped "b" "£12,400" "revenue"
                        ]
                    )

                Expect.equal change.AdmittedBy (Some(DeclaredComparison ComparisonKind.Difference)) "the difference"
                Expect.equal change.Canonical (Some "-2400") "as a fall"
                Expect.equal change.DerivedFrom (Some [ "a"; "b" ]) "from the pair that falls"

                let passages = [
                    {
                        ChunkId = "p1"
                        Text = "The unit lost -£310 in May."
                        Origin = Some Document
                        GatePassed = true
                    }
                ]

                let cited =
                    NumericFidelity.verifyTurnWithPassages
                        "The unit made (£310) [1]."
                        (AnswerTurn.ofFacts [])
                        passages
                        None
                        "Strict"

                Expect.equal (only cited).AdmittedBy (Some(DocumentCitation "p1")) "the passage"
                Expect.equal (only cited).Canonical (Some "-310") "negative"
            }

            test "a year in brackets is never read as a negative figure, and stays unverified" {
                for facts, verdict in
                    [
                        [], NoFactsInScope
                        [ scoped "n" "-2025" "" ], NumberUnmatched
                        [ scoped "n" "£5" "" ], NumberUnmatched
                    ] do
                    for answer in [ "The annual plan (2025) was approved."; "It follows the plan (2025)." ] do
                        let number = only (strict answer facts)
                        Expect.equal number.Verdict verdict $"{answer} is not admitted"
                        Expect.equal number.AdmittedBy None $"{answer} has no class"
                        Expect.equal number.MatchedFactId None $"{answer} names no fact"
                        Expect.equal number.Canonical (Some "2025") $"{answer} is not negative"
            }

            test "a bracketed number that is no year after a noun is still a figure" {
                let facts = [ scoped "f1" "£5" "" ]

                for answer in
                    [
                        "North sold (2025) units."
                        "North sold units (£2025)."
                        "North sold units (2,025)."
                        "North sold units (3025)."
                        "| (2025) |"
                    ] do
                    Expect.equal (strict answer facts).Unmatched 1 answer
            }

            test "a fact a bracketed year-like number matched before still matches it" {
                let number =
                    only (strict "Units reached a high (2025)." [ scoped "units" "2,025" "" ])

                Expect.equal number.MatchedFactId (Some "units") "the fact is on the record"
            }

            test "brackets that hold no accounting figure are left alone" {
                Expect.isEmpty (strict "The result held (see note)." [ scoped "f1" "-£5" "" ]).Numbers "no figure"

                // Each bracket holds the digits of a negative fact and is not
                // that figure: a paper size, a figure with its unit, a call.
                for answer, rendering in
                    [
                        "See drawing (A3).", "-3"
                        "It sold less (5 units).", "-5"
                        "See note(5).", "-5"
                    ] do
                    let v = strict answer [ scoped "f1" rendering "" ]
                    Expect.equal v.Unmatched 1 answer
            }
        ]

        // ── A gate mode read from a string ────────────────────────────
        obsoleteParseTests

        testList "AnswerGateMode.tryParse" [
            test "a registered token answers its mode, whatever its case and surrounding space" {
                for raw, mode in
                    [
                        "off", AnswerGateOff
                        "annotate", AnswerGateAnnotate
                        "strict", AnswerGateStrict
                        "Strict", AnswerGateStrict
                        " strict ", AnswerGateStrict
                    ] do
                    Expect.equal (AnswerGateMode.tryParse raw) (Ok mode) $"'{raw}'"
            }

            test "the name toString gives a mode reads back as that mode" {
                for mode in [ AnswerGateOff; AnswerGateAnnotate; AnswerGateStrict ] do
                    Expect.equal (AnswerGateMode.tryParse (AnswerGateMode.toString mode)) (Ok mode) $"{mode}"
            }

            test "anything else is an error naming the registered tokens" {
                for raw in [ "strct"; "nonsense"; null; ""; "  " ] do
                    let error = Expect.wantError (AnswerGateMode.tryParse raw) $"'{raw}' names no mode"

                    for token in [ "off"; "annotate"; "strict" ] do
                        Expect.stringContains error $"'{token}'" $"the error for '{raw}' names {token}"
            }

            test "the error carries the value it was given" {
                let error = Expect.wantError (AnswerGateMode.tryParse "strct") "a misspelt mode"
                Expect.stringContains error "'strct'" "the misspelt value"
            }
        ]

        // ── The admissible classes ────────────────────────────────────
        testList "admissible classes" [
            test "Strict over the labelled corpus: no ordinary segment withheld, no unverified figure passes" {
                let wronglyWithheld, passed = Corpus.measure (Corpus.runStrict strictGate)

                Expect.equal wronglyWithheld 0 "every segment the classes admit survives Strict"
                Expect.equal passed 0 "every segment holding an unverified figure is withheld"
            }

            test "each token in the corpus is admitted by the class its label names" {
                let wrong =
                    Corpus.ordinary @ Corpus.adversarial
                    |> List.choose (fun case ->
                        let expected = case.Segments |> List.collect snd

                        let actual =
                            (NumericFidelity.verifyTurn
                                (Corpus.answerOf case)
                                (Corpus.turnOf case)
                                (Some derivedRegistry)
                                "Strict")
                                .Numbers
                            |> List.map (fun n -> Corpus.labelOf n.AdmittedBy)

                        if actual = expected then None else Some(case.Name, actual))

                Expect.equal wrong [] "every case's tokens, by the class each label names"
            }

            test "a figure no class admits is NumberUnmatched with Facts in scope, NoFactsInScope with none" {
                let withFacts =
                    NumericFidelity.verifyTurn
                        "We have 12 stores."
                        (AnswerTurn.ofFacts [ scoped "f1" "£5" "" ])
                        None
                        "Strict"

                let without =
                    NumericFidelity.verifyTurn "We have 12 stores." (AnswerTurn.ofFacts []) None "Strict"

                Expect.equal (withFacts.Numbers |> List.map _.Verdict) [ NumberUnmatched ] "with Facts"
                Expect.equal (without.Numbers |> List.map _.Verdict) [ NoFactsInScope ] "with none"
                Expect.isTrue (withFacts.Numbers |> List.forall (fun n -> n.AdmittedBy.IsNone)) "no class named"
            }

            test "a grounded value names its class and its Fact" {
                let v =
                    NumericFidelity.verifyTurn
                        "North took £12,400."
                        (AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ])
                        None
                        "Strict"

                let n = List.exactlyOne v.Numbers
                Expect.equal n.AdmittedBy (Some GroundedValue) "grounded"
                Expect.equal n.MatchedFactId (Some "n46") "the Fact"
            }

            test "a declared comparison names its kind and the Facts it was re-derived from" {
                let facts = [ scoped "n46" "£12,400" "revenue"; scoped "n45" "£10,000" "revenue" ]

                let v =
                    NumericFidelity.verifyTurn
                        "North rose by £2,400, an increase of 24.0%."
                        (AnswerTurn.ofFacts facts)
                        None
                        "Strict"

                Expect.equal
                    (v.Numbers |> List.map _.AdmittedBy)
                    [
                        Some(DeclaredComparison ComparisonKind.Difference)
                        Some(DeclaredComparison ComparisonKind.PercentageChange)
                    ]
                    "a difference, then a percentage change"

                Expect.equal
                    (v.Numbers |> List.map _.DerivedFrom)
                    [ Some [ "n46"; "n45" ]; Some [ "n46"; "n45" ] ]
                    "re-derived from the pair"
            }

            test "a comparison is held to half a unit in the token's last place" {
                let facts = [ scoped "n46" "£12,400" "revenue"; scoped "n45" "£10,000" "revenue" ]

                let admitted answer =
                    (NumericFidelity.verifyTurn answer (AnswerTurn.ofFacts facts) None "Strict").Verified = 1

                Expect.isTrue (admitted "It rose 24%.") "24% is 24.0% to the unit"
                Expect.isTrue (admitted "It rose 24.0%.") "to the tenth"
                Expect.isFalse (admitted "It rose 24.1%.") "a tenth out"
                Expect.isFalse (admitted "It rose 25%.") "a unit out"
                Expect.equal (NumericFidelity.comparisonTolerance 0) 0.5m "half a unit"
                Expect.equal (NumericFidelity.comparisonTolerance 2) 0.005m "half a hundredth"
            }

            test "a comparison across metrics is not declared" {
                let facts = [ scoped "n46" "£12,400" "revenue"; scoped "u46" "10,000" "units" ]

                let v =
                    NumericFidelity.verifyTurn "It is 24% higher." (AnswerTurn.ofFacts facts) None "Strict"

                Expect.equal v.Unmatched 1 "revenue against units compares nothing"
            }

            test
                "a date, a year, a period and a list marker are not quantity claims; the same digits counting a noun are" {
                let facts = AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ]

                let classOf answer =
                    (NumericFidelity.verifyTurn answer facts None "Strict").Numbers
                    |> List.map (fun n -> Corpus.labelOf n.AdmittedBy)

                let table = [
                    "In 2025 it held.", [ "not-a-quantity" ]
                    "North sold 2025 units.", [ "unverified" ]
                    "In 2025, we opened 3 stores.", [ "not-a-quantity"; "unverified" ]
                    "Since 2019 they have grown.", [ "not-a-quantity" ]
                    "We operate in 2025 stores.", [ "unverified" ]
                    "It closed on 16 November 2026.", [ "not-a-quantity"; "not-a-quantity" ]
                    "Sales fell in week 46.", [ "not-a-quantity" ]
                    "North opened 46 weeks ago.", [ "unverified" ]
                    "In Q3 it held.", [ "not-a-quantity" ]
                    "1. North held.", [ "not-a-quantity" ]
                    "Sales fell by 3. Margins held.", [ "unverified" ]
                    "It came 2nd.", [ "not-a-quantity" ]
                    "It landed at 09:30.", [ "not-a-quantity"; "not-a-quantity" ]
                    "The ratio was 3:2.", [ "unverified"; "unverified" ]
                ]

                let wrong =
                    table
                    |> List.filter (fun (answer, expected) -> classOf answer <> expected)
                    |> List.map (fun (answer, _) -> answer, classOf answer)

                Expect.equal wrong [] "each answer's tokens read as their form says"
            }

            test "a currency amount or a percentage the user typed is still a figure" {
                let turn question = {
                    AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ] with
                        Question = question
                }

                let verdict question answer =
                    (NumericFidelity.verifyTurn answer (turn question) None "Strict").Unmatched

                Expect.equal (verdict "Did North reach £15,000?" "North did not reach £15,000.") 1 "a currency amount"
                Expect.equal (verdict "Did it grow by 5%?" "It grew by 5%.") 1 "a percentage"
                Expect.equal (verdict "Show the top 3 sites." "The top 3 sites are listed.") 0 "a count is echoed"
            }

            test
                "the structural count applies on the answer outright: the subjects its figures cite, its list, its results' rows" {
                let subjects = {
                    AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue"; scoped "s46" "£9,800" "revenue" ] with
                        Subjects = Map.ofList [ "n46", "site/north"; "s46", "site/south" ]
                }

                let admittedIn turn answer =
                    (NumericFidelity.verifyTurn answer turn None "Strict").Numbers
                    |> List.forall (fun n -> n.Verdict = NumberVerified)

                Expect.isTrue (admittedIn subjects "The 2 sites took £12,400 and £9,800.") "two subjects cited"
                Expect.isFalse (admittedIn subjects "The 3 sites took £12,400 and £9,800.") "three is no count here"

                let rows = {
                    AnswerTurn.ofFacts [] with
                        ResultCounts = [ 4 ]
                }

                Expect.isTrue (admittedIn rows "There are 4 sites in the ranking.") "the results' rows"
                Expect.isFalse (admittedIn rows "Revenue rose 4%.") "a percentage is never a count"

                Expect.isTrue
                    (admittedIn (AnswerTurn.ofFacts []) "We cover 3 areas:\n- North\n- South\n- East")
                    "the answer's own list"
            }

            test "a registered citable reference admits its value; an unresolved one admits nothing" {
                let turn references = {
                    AnswerTurn.ofFacts [ scoped "cb" "£5,200" "revenue" ] with
                        References = references
                }

                let priceList = {
                    Reference = "pricelist:autumn/sku-12"
                    Renderings = [ "£4.50" ]
                    Value = Some 4.50m
                    RunMode = None
                }

                let v =
                    NumericFidelity.verifyTurn "The list price is £4.50." (turn [ priceList ]) None "Strict"

                Expect.equal
                    (v.Numbers |> List.map _.AdmittedBy)
                    [ Some(CitableReference "pricelist:autumn/sku-12") ]
                    "named by its reference"

                Expect.equal
                    (NumericFidelity.verifyTurn "The list price is £4.50." (turn []) None "Strict").Unmatched
                    1
                    "with no reference resolved, the figure is unverified"
            }

            test "references resolve through the registered kinds on the narrative gate's terms" {
                let kind name (resolution: CitableReferenceResolution) =
                    { new ICitableReferenceKind with
                        member _.Kind = name
                        member _.Resolve(_, _, _) = async { return resolution }
                    }

                let kinds = [
                    kind "pricelist" (CitableReferenceCurrent([ "£4.50" ], Some 4.50m))
                    kind "calendar" (CitableReferenceSuperseded None)
                    kind "knowledge" (CitableReferenceCurrent([ "12" ], Some 12m))
                    { new ICitableReferenceKind with
                        member _.Kind = "broken"
                        member _.Resolve(_, _, _) = async { return failwith "the kind failed" }
                    }
                ]

                let resolved =
                    resolveReferences kinds "scope" "user" [
                        "pricelist:autumn/sku-12"
                        "pricelist:autumn/sku-12"
                        "calendar:launch"
                        "knowledge:doc-1"
                        "holiday:summer"
                        "broken:x"
                        "no-kind"
                    ]
                    |> Async.RunSynchronously

                Expect.equal
                    resolved
                    [
                        {
                            Reference = "pricelist:autumn/sku-12"
                            Renderings = [ "£4.50" ]
                            Value = Some 4.50m
                            RunMode = None
                        }
                    ]
                    "only the current reference of a registered kind; a passage, a superseded, an unregistered or a failing kind resolve nothing"
            }

            test "a kind read only under a resolved scope is asked in the turn's scope at the tool-result surface" {
                let asked = System.Collections.Concurrent.ConcurrentQueue<string>()
                let scope = ToolUp.Platform.TestScope.resolved "team-a"

                let scoped =
                    { new IScopedCitableReferenceKind with
                        member _.Kind = "ledger"

                        member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }

                        member _.ResolveIn(s, principal, surface, id) = async {
                            asked.Enqueue(sprintf "%s %s %A %s" s.ScopeId principal surface id)
                            return CitableReferenceCurrent([ "£9" ], Some 9m)
                        }
                    }

                let plain =
                    { new ICitableReferenceKind with
                        member _.Kind = "pricelist"

                        member _.Resolve(scopeId, _, _) = async {
                            asked.Enqueue("plain " + scopeId)
                            return CitableReferenceCurrent([ "£4.50" ], Some 4.50m)
                        }
                    }

                let kinds = [ scoped :> ICitableReferenceKind; plain ]
                let references = [ "ledger:q3"; "pricelist:autumn/sku-12" ]

                let resolved =
                    resolveReferencesIn kinds "scope-id" scope "user" references
                    |> Async.RunSynchronously

                Expect.equal
                    (resolved |> List.map _.Reference)
                    references
                    "both kinds resolve current, each through its own face"

                Expect.equal
                    (List.ofSeq asked)
                    [ sprintf "%s user %A q3" scope.ScopeId FactToolResult; "plain scope-id" ]
                    "the scoped kind in the resolved scope at the tool-result surface; the plain kind by the scope id"

                Expect.equal
                    (resolveReferences kinds "scope-id" "user" [ "ledger:q3" ]
                     |> Async.RunSynchronously)
                    []
                    "without the resolved scope the scoped kind answers its plain face, which resolves nothing"
            }

            test "a tool result's subjects, references and table rows are read off it" {
                let content =
                    """{"ranked":[{"factId":"r1","subject":"site/north","metric":"revenue","rendering":"£1"},{"factId":"r2","subject":"site/south","metric":"revenue","rendering":"£2"}],"reference":"pricelist:autumn/sku-12","note":"plain","tags":["a","b"]}"""

                Expect.equal (toolResultSubjects content) [ "r1", "site/north"; "r2", "site/south" ] "subjects"
                Expect.equal (toolResultReferences content) [ "pricelist:autumn/sku-12" ] "references"
                Expect.equal (toolResultCounts content) [ 2 ] "one table of two rows; an array of strings is no table"
                Expect.isEmpty (toolResultReferences """{"reference":"plain"}""") "a reference names its kind"
                Expect.isEmpty (toolResultCounts "not json") "prose holds no table"
            }

            test "the instruction echo reaches the same verdict through both gates" {
                let prompt = "Show me the top 3 categories by revenue."

                let narrative (sentence: string) =
                    let document: ToolUp.Platform.Narrative.NarrativeDocument = {
                        Title = "Summary"
                        Subtitle = None
                        Sections = [
                            {
                                Id = "summary"
                                Heading = "Categories"
                                Subheading = None
                                Elements = [
                                    ToolUp.Platform.Narrative.NarrativeElement.Paragraph [
                                        ToolUp.Platform.Narrative.InlineSpan.Text sentence
                                    ]
                                ]
                            }
                        ]
                        Provenance = None
                        Lang = None
                        CanonicalUrl = None
                    }

                    ToolUp.Facts.NarrativeGrounding.checkWith
                        ToolUp.Facts.NarrativeGrounding.defaultPolicy
                        (fun _ -> ToolUp.Facts.GroundingUnresolved)
                        (fun _ -> None)
                        {
                            Instruction =
                                Some {
                                    Version = 1
                                    Prompt = prompt
                                    Guidance = Map.empty
                                }
                            LateStage = false
                            Narrative = None
                        }
                        document
                    |> ToolUp.Platform.Narrative.NarrativeGroundingVerdict.isGrounded

                let answer (sentence: string) =
                    let turn = {
                        AnswerTurn.ofFacts [ scoped "cb" "£5,200" "revenue" ] with
                            Question = prompt
                    }

                    (NumericFidelity.verifyTurn sentence turn None "Strict").Unmatched = 0

                for sentence, expected in
                    [
                        "The top 3 categories were bakery, dairy and produce.", true
                        "The top three categories were bakery, dairy and produce.", true
                        "We trade in 3 markets.", false
                        "The top 4 categories were listed.", false
                    ] do
                    Expect.equal (narrative sentence) expected (sprintf "the narrative gate on '%s'" sentence)
                    Expect.equal (answer sentence) expected (sprintf "the answer gate on '%s'" sentence)
            }
        ]

        testList "a tool's count, a change over retrieved figures, fiscal labels and a ratio of two metrics" [
            test "a retrieved Fact reaches the gate with its metric, and a change over two is admitted" {
                let retrieved (factId: string) (rendering: string) =
                    let stamped: VectorMatch = {
                        ChunkId = "fact:" + factId
                        Content = rendering
                        Score = 1.0
                        Scope = Deployment
                        Metadata =
                            Map.ofList [
                                ChunkMetadata.OriginKey, ChunkOrigin.toMetadataValue Fact
                                ChunkMetadata.FactIdKey, factId
                                ChunkMetadata.FactRenderingKey, rendering
                                ChunkMetadata.FactFreshnessKey, "Fresh"
                                ChunkMetadata.FactMetricKey, "revenue"
                            ]
                    }

                    ToolUp.RAG.RAGPromptBuilder.toRetrievedSource 400 stamped

                let facts = scopedFacts [ retrieved "n46" "£12,400"; retrieved "n45" "£10,000" ]

                Expect.equal (facts |> List.map _.Metric) [ "revenue"; "revenue" ] "each carries its metric"

                let v =
                    NumericFidelity.verifyTurn "North rose 24% on the week." (AnswerTurn.ofFacts facts) None "Strict"

                Expect.equal
                    (v.Numbers |> List.map _.AdmittedBy)
                    [ Some(DeclaredComparison ComparisonKind.PercentageChange) ]
                    "re-derived from the two retrieved Facts"

                let alone =
                    NumericFidelity.verifyTurn
                        "North rose 24% on the week."
                        (AnswerTurn.ofFacts [ List.head facts ])
                        None
                        "Strict"

                Expect.equal alone.Unmatched 1 "with the base figure unrecorded the change is withheld"
            }

            test "a tool result's own count is admitted as that result's count, and only counting its noun" {
                let classOf answer =
                    let case = {
                        Name = answer
                        Question = "Chart weekly revenue at North."
                        ToolResults = [ Corpus.chartSummary ]
                        References = []
                        Segments = [ answer, [] ]
                    }

                    (NumericFidelity.verifyTurn answer (Corpus.turnOf case) None "Strict").Numbers
                    |> List.map (fun n -> n.AdmittedBy |> Option.map AdmissionClass.label)

                Expect.equal (classOf "It read 7 points.") [ Some "tool-result-count" ] "the tool's own count"
                Expect.equal (classOf "It read seven points.") [] "a word is no token"
                Expect.equal (classOf "It read 8 points.") [ None ] "a count no tool returned"
                Expect.equal (classOf "It covers 7 sites.") [ None ] "the same number counting another noun"
                Expect.equal (classOf "It read 7% of points.") [ None ] "a percentage is a figure"
            }

            test "a retrieved source persisted before it carried a metric reads back with none" {
                let legacy = {|
                    DocumentId = ""
                    DocumentName = ""
                    Snippet = "£12,400"
                    Score = 1.0
                    Origin = Fact
                    LocationHint = (None: string option)
                    OriginalRef = (None: OriginalDocumentRef option)
                    Scope = (None: VectorScope option)
                    ChunkId = (None: string option)
                    FactId = Some "n46"
                    FactRendering = Some "£12,400"
                    FactFreshness = Some FactFresh
                    FactSupersededBy = (None: string option)
                |}

                let back =
                    System.Text.Json.JsonSerializer.Deserialize<RetrievedSource>(
                        System.Text.Json.JsonSerializer.Serialize(
                            legacy,
                            ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                        ),
                        ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                    )

                Expect.isNone back.FactMetric "the absent field reads as None"

                Expect.equal
                    (scopedFacts [ back ] |> List.map (fun f -> f.FactId, f.Metric))
                    [ "n46", "" ]
                    "and the Fact still verifies its own value, comparing with nothing"
            }

            test "a fiscal period or year label is not a quantity claim; a number dressed as one is" {
                let facts = AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ]

                let classOf answer =
                    (NumericFidelity.verifyTurn answer facts None "Strict").Numbers
                    |> List.map (fun n -> n.AdmittedBy |> Option.map AdmissionClass.label)

                let label = Some "not-a-quantity:period"

                let table = [
                    "Sales held in FY2027.", [ label ]
                    "Sales held in FY27.", [ label ]
                    "Sales held in FY 2027.", [ label ]
                    "It closed FY2026/27 strongly.", [ label; label ]
                    "Sales held in fiscal year 2027.", [ label ]
                    "Sales held in fiscal period 3.", [ label ]
                    "Sales held in financial period 13.", [ label ]
                    "Sales held in fiscal week 12.", [ label ]
                    "Sales held in fiscal month 4.", [ label ]
                    "Sales held in fiscal quarter 2.", [ label ]
                    "Sales held in Q3 FY27.", [ label; label ]
                    "Sales held in FY2027 P3.", [ label; label ]
                    "Sales held in H1 FY2027.", [ label; label ]
                    "Sales fell in fiscal period 47.", [ None ]
                    "Sales fell in fiscal month 13.", [ None ]
                    "Sales fell in period 3.", [ None ]
                    "Revenue reached FY 4,500.", [ None ]
                    "North sold 27 units in FY2027.", [ None; label ]
                ]

                let wrong =
                    table
                    |> List.filter (fun (answer, expected) -> classOf answer <> expected)
                    |> List.map (fun (answer, _) -> answer, classOf answer)

                Expect.equal wrong [] "each answer's tokens read as their form says"
            }

            test "a label, date, time or section number is read in ASCII digits only" {
                let facts = AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ]

                let isAscii (c: char) = c >= '0' && c <= '9'

                let admittedOtherDigits answer =
                    (NumericFidelity.verifyTurn answer facts None "Strict").Numbers
                    |> List.filter (fun n -> n.Token |> Seq.exists (fun c -> System.Char.IsDigit c && not (isAscii c)))
                    |> List.choose (fun n -> n.AdmittedBy |> Option.map (fun a -> n.Token, AdmissionClass.label a))

                for answer in
                    [
                        "Sales held in FY20٢٧."
                        "Sales held in FY2٧."
                        "Sales held in FY2026/2٧."
                        "Sales held in fiscal year 20٢٧."
                        "Sales held in fiscal week 4٩."
                        "Sales held in FY2027 W4٩."
                        "Sales held in W4٩."
                        "Sales held in 20٢٦."
                        "Sales held in Q3 20٢٦."
                        "Sales held on 2026-08-1٦."
                        "Sales held on 1٦/08/2026."
                        "Sales held at 1٤:30."
                        "See section ٣."
                        "## ٣\nSales held."
                        "Sales were [٩٩] up."
                    ] do
                    Expect.equal (admittedOtherDigits answer) [] $"'{answer}' admits no other-digit token"

                Expect.equal
                    ((NumericFidelity.verifyTurn "Sales were [٩٩] up." facts None "Strict").Numbers
                     |> List.map (fun n -> n.Token, n.AdmittedBy))
                    [ "٩٩", None ]
                    "a bracketed number in other digits is a figure, not a citation marker"

                Expect.equal
                    ((NumericFidelity.verifyTurn "Sales were [7] up." facts None "Strict").Numbers)
                    []
                    "an ASCII citation marker is skipped as before"

                let classOf answer =
                    (NumericFidelity.verifyTurn answer facts None "Strict").Numbers
                    |> List.map (fun n -> n.AdmittedBy |> Option.map AdmissionClass.label)

                let label = Some "not-a-quantity:period"

                for answer, expected in
                    [
                        "Sales held in FY2027.", [ label ]
                        "Sales held in fiscal week 49.", [ label ]
                        "Sales held in W49.", [ label ]
                        "Sales held in FY2026/27.", [ label; label ]
                    ] do
                    Expect.equal (classOf answer) expected $"'{answer}' reads as before"
            }

            test "a ratio of two metrics names both Facts, and is held to the comparison tolerance" {
                let facts = [ scoped "n46" "£12,400" "revenue"; scoped "o46" "522" "orders" ]

                let verdict answer =
                    NumericFidelity.verifyTurn answer (AnswerTurn.ofFacts facts) None "Strict"

                let aov = verdict "The average order value was £23.75."

                Expect.equal
                    (aov.Numbers |> List.map _.AdmittedBy)
                    [ Some(DeclaredComparison ComparisonKind.Ratio) ]
                    "a ratio"

                Expect.equal (aov.Numbers |> List.map _.DerivedFrom) [ Some [ "n46"; "o46" ] ] "of revenue over orders"
                Expect.equal (verdict "The average order value was £23.76.").Unmatched 1 "a hundredth out"
                Expect.equal (verdict "The average order value was £24.").Verified 1 "to the pound"

                Expect.equal
                    (verdict "Revenue per order was 2375%.").Unmatched
                    1
                    "a ratio of two metrics is stated as a plain number"
            }
        ]

        testList "a percentage is no difference, and a change over time has its earlier period for a base" [
            // A turn as the assistant handler assembles it from one fact
            // tool's result: each fact with its subject and period start.
            let periodTurn (facts: (string * string * string * string * string) list) : AnswerTurn =
                let result =
                    facts
                    |> List.map (fun (factId, subject, metric, rendering, periodFrom) ->
                        sprintf
                            """{"factId":"%s","subject":"%s","metric":"%s","rendering":"%s","periodFrom":"%s"}"""
                            factId
                            subject
                            metric
                            rendering
                            periodFrom)
                    |> String.concat ","
                    |> sprintf """{"facts":[%s]}"""

                {
                    AnswerTurn.ofFacts (toolResultFacts result) with
                        Subjects = toolResultSubjects result |> Map.ofList
                        PeriodStarts = toolResultPeriodStarts result |> Map.ofList
                }

            let admittedIn (turn: AnswerTurn) (answer: string) =
                (NumericFidelity.verifyTurn answer turn None "Strict").Unmatched = 0

            let january = "2026-01-01T00:00:00.0000000Z"
            let february = "2026-02-01T00:00:00.0000000Z"

            test "a tool result's period starts are read off it, as UTC instants" {
                let content =
                    """{"facts":[{"factId":"p1","periodFrom":"2026-01-01T00:00:00.0000000Z"},{"factId":"p2","periodFrom":"not an instant"},{"periodFrom":"2026-02-01T00:00:00Z"}]}"""

                Expect.equal
                    (toolResultPeriodStarts content)
                    [ "p1", System.DateTime(2026, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) ]
                    "one fact with a parseable start"

                Expect.equal
                    (toolResultPeriodStarts content |> List.map (snd >> _.Kind))
                    [ System.DateTimeKind.Utc ]
                    "read as UTC"
            }

            test "a difference of two percentages is never stated as a percentage" {
                let turn =
                    AnswerTurn.ofFacts [ scoped "m1" "10%" "margin"; scoped "m2" "15%" "margin" ]

                Expect.isFalse (admittedIn turn "The margin rose 5%.") "a five-point move is no 5% change"
                Expect.isTrue (admittedIn turn "The margin rose 50%.") "the relative change is"
            }

            test "a difference is stated as a plain number, a percentage change as a percentage" {
                let turn =
                    AnswerTurn.ofFacts [ scoped "r1" "100" "revenue"; scoped "r2" "105" "revenue" ]

                Expect.isFalse (admittedIn turn "Revenue rose 500%.") "the difference of 5 is no 500%"
                Expect.isTrue (admittedIn turn "Revenue rose by 5.") "the difference"
                Expect.isTrue (admittedIn turn "Revenue rose by £5.") "the difference in currency"
                Expect.isTrue (admittedIn turn "Revenue rose 5%.") "the percentage change"
            }

            test "a change of one subject over two periods is over the earlier period, whatever order the facts came in" {
                let turn =
                    periodTurn [
                        "p2", "site/north", "revenue", "80", february
                        "p1", "site/north", "revenue", "100", january
                    ]

                Expect.isFalse (admittedIn turn "Revenue fell 25%.") "the later period is no base"
                Expect.isFalse (admittedIn turn "Revenue moved +20%.") "a stated rise contradicts the drop"
                Expect.isTrue (admittedIn turn "Revenue moved -20%.") "the signed drop"
                Expect.isTrue (admittedIn turn "Revenue fell 20%.") "the unsigned drop"

                Expect.equal
                    ((NumericFidelity.verifyTurn "Revenue fell 20%." turn None "Strict").Numbers
                     |> List.map _.AdmittedBy)
                    [ Some(DeclaredComparison ComparisonKind.PercentageChange) ]
                    "admitted as a percentage change"
            }

            test "a rise of one subject over two periods admits no stated fall" {
                let turn =
                    periodTurn [
                        "p1", "site/north", "revenue", "100", january
                        "p2", "site/north", "revenue", "125", february
                    ]

                Expect.isTrue (admittedIn turn "Revenue rose 25%.") "the unsigned rise"
                Expect.isTrue (admittedIn turn "Revenue moved +25%.") "the signed rise"
                Expect.isFalse (admittedIn turn "Revenue moved -25%.") "a stated fall contradicts the rise"
                Expect.isFalse (admittedIn turn "Revenue fell 20%.") "the later period is no base"
            }

            test "a change from a negative earlier period is over its magnitude" {
                let turn =
                    periodTurn [
                        "p1", "site/north", "profit", "-100", january
                        "p2", "site/north", "profit", "-80", february
                    ]

                Expect.isTrue (admittedIn turn "The loss narrowed, profit up +20%.") "a loss narrowing is a rise"
                Expect.isFalse (admittedIn turn "Profit moved -20%.") "and no fall"
            }

            test "two subjects on one period compare both ways" {
                let turn =
                    periodTurn [
                        "a", "region/a", "revenue", "100", january
                        "b", "region/b", "revenue", "80", january
                    ]

                Expect.isTrue (admittedIn turn "Region A is 25% above Region B.") "A over B"
                Expect.isTrue (admittedIn turn "Region B is 20% below Region A.") "B under A"
                Expect.isTrue (admittedIn turn "Region B is -20% on Region A.") "B under A, signed"
            }

            test "where period order is unknown a change of one subject compares both ways" {
                let unordered =
                    periodTurn [
                        "p1", "site/north", "revenue", "100", january
                        "p2", "site/north", "revenue", "80", january
                    ]

                let unstated = {
                    unordered with
                        PeriodStarts = Map.empty
                }

                for turn, label in [ unordered, "one period start"; unstated, "no period starts" ] do
                    Expect.isTrue (admittedIn turn "Revenue fell 25%.") (sprintf "%s: one direction" label)
                    Expect.isTrue (admittedIn turn "Revenue fell 20%.") (sprintf "%s: the other" label)
            }
        ]

        testList "Strict withholding" [
            test "a withheld decimal figure leaves none of its digits behind" {
                let answer = "The average basket was £23.75. Margins held."

                let text, _ =
                    runVerificationStage
                        strictGate
                        None
                        [ factSource "f1" "£12,400" ]
                        answer
                        None
                        None
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                for fragment in [ "23"; "75"; ".75"; "£" ] do
                    Expect.isFalse (text.Contains fragment) (sprintf "'%s' is withheld" fragment)

                Expect.stringContains text "figure withheld" "the flag stands in its place"
                Expect.stringContains text "Margins held." "the next sentence survives"
            }

            test "Strict withholds a quantity claim when no Facts are in scope" {
                let text, verdict =
                    Corpus.stage strictGate (AnswerTurn.ofFacts []) "Revenue grew 18% last quarter. Thanks for asking."

                Expect.isFalse (text.Contains "18") "the claim is withheld"
                Expect.stringContains text "Thanks for asking." "the sentence with no number survives"
                Expect.stringContains text "1 unverified figure withheld" "the count-only note counts it"
                Expect.equal (verdict |> Option.map _.Unverifiable) (Some 1) "recorded as no Facts in scope"
            }

            test "a withheld sentence keeps the whitespace that separated it from the one before" {
                let flag =
                    "[⚠ figure withheld — an unverified number could not be matched to a grounded fact]"

                let note n =
                    let plural = if n = 1 then "figure" else "figures"
                    $"\n\n> ⚠️ {n} unverified {plural} withheld pending grounding."

                for answer, expected in
                    [
                        "Sales were steady. Revenue grew 18% last quarter. Thanks for asking.",
                        $"Sales were steady. {flag} Thanks for asking." + note 1
                        "Revenue grew 18% last quarter. Thanks for asking.", $"{flag} Thanks for asking." + note 1
                        "Thanks for asking. Revenue grew 18% last quarter.", $"Thanks for asking. {flag}" + note 1
                        "Summary:\nRevenue grew 18% last quarter.", $"Summary:\n{flag}" + note 1
                        "Sales were steady. Revenue grew 18%. Costs fell 7%. Thanks for asking.",
                        $"Sales were steady. {flag} {flag} Thanks for asking." + note 2
                    ] do
                    let text, _ = Corpus.stage strictGate (AnswerTurn.ofFacts []) answer
                    Expect.equal text expected (sprintf "Strict over '%s'" answer)
            }

            test "Annotate leaves an answer with no Facts in scope as it was" {
                let answer = "Revenue grew 18% last quarter."
                let text, verdict = Corpus.stage annotateGate (AnswerTurn.ofFacts []) answer

                Expect.equal text answer "no footnote, no rewrite"
                Expect.equal (verdict |> Option.map _.Unverifiable) (Some 1) "the verdict still says so"
            }

            test "Off returns the answer byte-identical whatever the turn holds" {
                let answer = "Revenue grew 18% in 2025. We have 12 stores."

                let turn = {
                    AnswerTurn.ofFacts [ scoped "f1" "£1" "" ] with
                        Question = "How many stores?"
                        ResultCounts = [ 12 ]
                }

                for gate in
                    [
                        None
                        Some {
                            Mode = AnswerGateOff
                            Verifier = NumericFidelityVerifier()
                        }
                    ] do
                    let text, verdict = Corpus.stage gate turn answer
                    Expect.equal text answer "verbatim"
                    Expect.isNone verdict "no verdict"
            }

            test "a verifier offering only the Facts face is asked over the turn's Facts" {
                let seen = ref []

                let factsOnly =
                    { new IAnswerVerifier with
                        member _.Verify(answer, facts, registry, mode) =
                            seen.Value <- facts
                            NumericFidelity.verify answer facts registry mode
                    }

                let turn = {
                    AnswerTurn.ofFacts [ scoped "f1" "£12,400" "" ] with
                        Question = "Show the top 3 sites."
                }

                let gate =
                    Some {
                        Mode = AnswerGateStrict
                        Verifier = factsOnly
                    }

                let text, _ = Corpus.stage gate turn "The top 3 sites took £12,400."

                Expect.equal (seen.Value |> List.map _.FactId) [ "f1" ] "the turn's Facts"
                Expect.isFalse (text.Contains "£12,400") "the echo is the turn face's to admit"
            }
        ]

        testList "the admitting class on the record" [
            test "the audit row's token names its class, and a row no class admitted on keeps its bytes" {
                let token admittedBy : AnswerVerificationTokenAudit = {
                    Token = "s"
                    Canonical = "s"
                    Verdict = "s"
                    MatchedFactId = Some "s"
                    AdmittedBy = admittedBy
                }

                let payload tokens : AIAuditEvents.AnswerVerificationPayload = {
                    TaskId = System.Guid.Empty
                    ConversationId = System.Guid.Empty
                    Mode = "s"
                    Verified = 1
                    Unmatched = 0
                    Unverifiable = 0
                    FactsInScope = 1
                    Tokens = tokens
                    CitedFactIds = []
                    ProvenanceChainHead = None
                    CertificateRef = None
                    CompositionSealId = None
                    ProviderName = "s"
                    ProviderModel = "s"
                    OccurredAt = System.DateTimeOffset(2020, 1, 1, 0, 0, 0, System.TimeSpan.Zero)
                }

                let encode p =
                    AIAuditEvents.AIAuditEvent.family.Encode(AIAuditEvents.AnswerVerificationPassed p)
                    |> snd

                let decode json =
                    match AIAuditEvents.AIAuditEvent.family.Decode "AnswerVerificationPassed" json with
                    | AIAuditEvents.AnswerVerificationPassed p -> p
                    | other -> failtestf "decoded %A" other

                let without = encode (payload [ token None ])

                Expect.stringContains
                    without
                    """"Tokens":[{"Token":"s","Canonical":"s","Verdict":"s","MatchedFactId":"s"}]"""
                    "the token row as it was always written"

                Expect.equal (decode without) (payload [ token None ]) "and it decodes with no class"

                let withClass = encode (payload [ token (Some "comparison:share") ])

                Expect.stringContains withClass "\"AdmittedBy\":\"comparison:share\"" "the class is written"
                Expect.equal (decode withClass) (payload [ token (Some "comparison:share") ]) "and read back"
            }

            test "the stage's verdict and its audit row name each token's class" {
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let auditLog =
                    ToolUp.Platform.Audit.AuditLog.EventStoreAuditLog(events, silentLogger) :> IAuditLog

                let turn = {
                    AnswerTurn.ofFacts [ scoped "n46" "£12,400" "revenue" ] with
                        Question = "Show the top 3 sites."
                }

                let _, verdict =
                    runVerificationStageForTurn
                        strictGate
                        None
                        turn
                        "The top 3 sites: North took £12,400 in 2025."
                        None
                        None
                        (AnswerAuditJoin.auditOnly auditLog)
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                let expected = [ "instruction-echo"; "grounded-value"; "not-a-quantity:year" ]

                Expect.equal
                    (verdict
                     |> Option.map (fun v ->
                         v.Numbers
                         |> List.choose (fun n -> n.AdmittedBy |> Option.map AdmissionClass.label)))
                    (Some expected)
                    "on the verdict the message stores and the event carries"

                let rows =
                    auditLog.GetAuditTrail(AuditScope.shard "scope", None, None)
                    |> Async.RunSynchronously
                    |> List.choose (function
                        | AIAuditEvents.AIAudit(AIAuditEvents.AnswerVerificationPassed p) -> Some p
                        | _ -> None)

                Expect.equal
                    (rows |> List.collect (fun p -> p.Tokens |> List.choose _.AdmittedBy))
                    expected
                    "on the audit row"
            }
        ]

        testList "DocumentAttributed vs FactVerified and StrictFactOnly" [
            let chunkWithOrigin (chunkId: string) (text: string) (origin: ChunkOrigin) : AdmittedChunk = {
                ChunkId = chunkId
                Text = text
                Origin = Some origin
                GatePassed = true
            }

            let stageWithPassages
                (gate: AnswerGate option)
                (turn: AnswerTurn)
                (passages: AdmittedChunk list)
                (answer: string)
                =
                runVerificationStageForTurnWithPassages
                    gate
                    None
                    turn
                    passages
                    answer
                    None
                    None
                    AnswerAuditJoin.none
                    "scope"
                    (System.Guid.NewGuid())
                    (System.Guid.NewGuid())
                    "prov"
                    "model"
                    silentLogger
                |> Async.RunSynchronously

            let strictFactOnlyGate =
                Some {
                    Mode = AnswerGateStrict
                    Verifier = StrictFactOnlyVerifier()
                }

            let sourceWithOrigin (chunkId: string) (origin: ChunkOrigin) (snippet: string) : RetrievedSource = {
                docSource snippet with
                    ChunkId = Some chunkId
                    Origin = origin
            }

            test "admittedChunks joins ModelInput.Chunks with RetrievedSource.Origin preserving prompt order" {
                let framedDoc =
                    PassageFraming.apply
                        PassageFraming.UntrustedDocument
                        "The notice period is 45 days and the SLA cap is £250,000."

                let chunks: Chunk list = [
                    {
                        ChunkId = "nar-1"
                        Text = "Annual revenue grew."
                        GateResult = GatePassed
                        Source = Some "summary"
                    }
                    {
                        ChunkId = "doc-1"
                        Text = framedDoc
                        GateResult = GatePassed
                        Source = Some "contract.pdf"
                    }
                    {
                        ChunkId = "unk-1"
                        Text = "Unclassified note 77."
                        GateResult = GatePassed
                        Source = None
                    }
                ]

                let sources = [
                    factSource "f1" "£12,400"
                    sourceWithOrigin "nar-1" Narrative "Annual revenue..."
                    sourceWithOrigin "doc-1" Document "The notice period is..."
                ]

                let joined = admittedChunks chunks sources

                Expect.equal (joined |> List.map _.ChunkId) [ "nar-1"; "doc-1"; "unk-1" ] "prompt order preserved"
                Expect.equal joined[0].Origin (Some Narrative) "narrative origin joined"
                Expect.equal joined[1].Origin (Some Document) "document origin joined"
                Expect.equal joined[1].Text framedDoc "full framed passage text preserved, not truncated snippet"
                Expect.equal joined[2].Origin None "missing origin fails closed"
                Expect.isTrue (joined |> List.forall _.GatePassed) "all gate passed"
            }

            test "Strict admits validly cited Document numeral with superscript [¹] and ASCII [1] as DocumentAttributed" {
                let docChunk =
                    chunkWithOrigin
                        "doc-45"
                        (PassageFraming.apply
                            PassageFraming.UntrustedDocument
                            "The supplier notice period is 45 days and the SLA cap is £250,000.")
                        Document

                for marker in [ "[¹]"; "[1]" ] do
                    let text, verdict =
                        stageWithPassages
                            strictGate
                            (AnswerTurn.ofFacts [])
                            [ docChunk ]
                            $"The notice period is 45 days {marker}."

                    Expect.equal
                        text
                        $"The notice period is 45 days {marker}."
                        $"marker {marker}: sentence survives Strict"

                    let v = Expect.wantSome verdict "verdict present"
                    Expect.equal v.Verified 1 $"marker {marker}: one verified token"
                    Expect.equal v.Unmatched 0 $"marker {marker}: none unmatched"
                    Expect.equal v.Unverifiable 0 $"marker {marker}: none unverifiable"

                    Expect.isTrue
                        (AnswerVerification.hasDocumentAttributed v)
                        $"marker {marker}: flagged document-attributed"

                    Expect.equal
                        (AnswerVerification.documentAttributedChunkIds v)
                        [ "doc-45" ]
                        $"marker {marker}: cites doc-45"

                    let tok = Expect.wantSome (v.Numbers |> List.tryHead) "token present"
                    Expect.equal tok.AdmittedBy (Some(DocumentCitation "doc-45")) "admitted by DocumentCitation"
                    Expect.isNone tok.MatchedFactId "never recorded as a Fact"
                    Expect.isNone tok.DerivedFrom "never recorded as a derived Fact"

                    Expect.equal
                        (NumberVerificationClass.tryOfVerifiedNumber tok)
                        (Some(NumberVerificationClass.DocumentAttributed "doc-45"))
                        "classified as DocumentAttributed, never FactVerified"
            }

            test "Strict admits validly cited Note numeral as DocumentAttributed" {
                let noteChunk = chunkWithOrigin "note-7" "Escalation window is 14 hours." Note

                let text, verdict =
                    stageWithPassages
                        strictGate
                        (AnswerTurn.ofFacts [])
                        [ noteChunk ]
                        "The escalation window is 14 hours [¹]."

                Expect.equal text "The escalation window is 14 hours [¹]." "note sentence survives Strict"
                let v = Expect.wantSome verdict "verdict present"
                Expect.equal (AnswerVerification.documentAttributedChunkIds v) [ "note-7" ] "note-7 attributed"
            }

            test
                "Strict withholds DocumentAttributed numeral when uncited, out-of-range, absent, rounded, or currency-swapped" {
                let docChunk =
                    chunkWithOrigin "doc-1" "The notice period is 45.7 days and the US fee is $250,000." Document

                let cases = [
                    "uncited", "The notice period is 45.7 days."
                    "out-of-range superscript", "The notice period is 45.7 days [⁹]."
                    "out-of-range ascii", "The notice period is 45.7 days [9]."
                    "zero index", "The notice period is 45.7 days [0]."
                    "non-ASCII digit citation", "The notice period is 45.7 days [١]."
                    "numeral absent from chunk", "The notice period is 60 days [¹]."
                    "rounded numeral not literally present", "The notice period is 46 days [¹]."
                    "truncated numeral not literally present", "The notice period is 45 days [¹]."
                    "prefix of grouped numeral", "The fee is 250 [¹]."
                    "currency mismatch", "The fee is £250,000 [¹]."
                    "citation in another sentence", "Other claim [¹]. The notice period is 45.7 days."
                ]

                for label, answer in cases do
                    let text, verdict =
                        stageWithPassages strictGate (AnswerTurn.ofFacts [ scoped "f1" "100" "" ]) [ docChunk ] answer

                    Expect.stringContains text "figure withheld" $"{label}: withheld under Strict"
                    let v = Expect.wantSome verdict $"{label}: verdict present"
                    Expect.isFalse (AnswerVerification.hasDocumentAttributed v) $"{label}: not DocumentAttributed"
                    Expect.isGreaterThan v.Unmatched 0 $"{label}: counted unmatched"
            }

            test "Strict withholds Narrative, AIContext, Conversation, unknown-origin, and non-gate-passed chunks" {
                let cases = [
                    "Narrative", chunkWithOrigin "nar-1" "Notice period is 45 days." Narrative
                    "AIContext", chunkWithOrigin "ctx-1" "Notice period is 45 days." AIContext
                    "Conversation", chunkWithOrigin "conv-1" "Notice period is 45 days." Conversation
                    "Other", chunkWithOrigin "oth-1" "Notice period is 45 days." (Other "external")
                    "unknown origin",
                    {
                        ChunkId = "unk-1"
                        Text = "Notice period is 45 days."
                        Origin = None
                        GatePassed = true
                    }
                    "gate failed",
                    {
                        ChunkId = "bad-1"
                        Text = "Notice period is 45 days."
                        Origin = Some Document
                        GatePassed = false
                    }
                ]

                for label, chunk in cases do
                    let text, verdict =
                        stageWithPassages
                            strictGate
                            (AnswerTurn.ofFacts [])
                            [ chunk ]
                            "The notice period is 45 days [¹]."

                    Expect.stringContains text "figure withheld" $"{label}: withheld under Strict"
                    let v = Expect.wantSome verdict $"{label}: verdict present"
                    Expect.isFalse (AnswerVerification.hasDocumentAttributed v) $"{label}: never DocumentAttributed"
            }

            test "Mixed Narrative [¹] and Document [²] keeps index alignment and attributes only [²]" {
                let narChunk = chunkWithOrigin "nar-1" "Unbacked figure 45." Narrative
                let docChunk = chunkWithOrigin "doc-2" "Document figure 45." Document

                let textNar, verdictNar =
                    stageWithPassages strictGate (AnswerTurn.ofFacts []) [ narChunk; docChunk ] "The figure is 45 [¹]."

                Expect.stringContains textNar "figure withheld" "[¹] Narrative stays withheld"
                Expect.isFalse (AnswerVerification.hasDocumentAttributed verdictNar.Value) "Narrative not attributed"

                let textDoc, verdictDoc =
                    stageWithPassages strictGate (AnswerTurn.ofFacts []) [ narChunk; docChunk ] "The figure is 45 [²]."

                Expect.equal textDoc "The figure is 45 [²]." "[²] Document survives"

                Expect.equal
                    (AnswerVerification.documentAttributedChunkIds verdictDoc.Value)
                    [ "doc-2" ]
                    "doc-2 attributed"
            }

            test "StrictFactOnly withholds even validly cited Document and Note numerals unless backed by a Fact" {
                let docChunk = chunkWithOrigin "doc-45" "The notice period is 45 days." Document
                let noteChunk = chunkWithOrigin "note-14" "Escalation window is 14 hours." Note

                let textDoc, verdictDoc =
                    stageWithPassages
                        strictFactOnlyGate
                        (AnswerTurn.ofFacts [ scoped "f1" "£12,400" "revenue" ])
                        [ docChunk; noteChunk ]
                        "The notice period is 45 days [¹]."

                Expect.stringContains textDoc "figure withheld" "Document numeral withheld under StrictFactOnly"
                let vDoc = Expect.wantSome verdictDoc "verdict present"
                Expect.equal vDoc.Mode StrictFactOnlyMode "mode recorded as StrictFactOnly"
                Expect.equal vDoc.Unmatched 1 "counted unmatched"

                Expect.isFalse
                    (AnswerVerification.hasDocumentAttributed vDoc)
                    "no DocumentAttributed under StrictFactOnly"

                let textNote, _ =
                    stageWithPassages
                        strictFactOnlyGate
                        (AnswerTurn.ofFacts [])
                        [ docChunk; noteChunk ]
                        "The escalation window is 14 hours [²]."

                Expect.stringContains textNote "figure withheld" "Note numeral withheld under StrictFactOnly"

                let textFact, verdictFact =
                    stageWithPassages
                        strictFactOnlyGate
                        (AnswerTurn.ofFacts [ scoped "f1" "45" "notice_days" ])
                        [ docChunk ]
                        "The notice period is 45 days [¹]."

                Expect.equal
                    textFact
                    "The notice period is 45 days [¹]."
                    "Fact-backed numeral still passes StrictFactOnly"

                let vFact = Expect.wantSome verdictFact "verdict present"
                Expect.equal vFact.Mode StrictFactOnlyMode "mode recorded as StrictFactOnly"

                Expect.equal
                    vFact.Numbers.Head.AdmittedBy
                    (Some GroundedValue)
                    "admitted as GroundedValue, not DocumentCitation"

                Expect.equal
                    (NumberVerificationClass.tryOfVerifiedNumber vFact.Numbers.Head)
                    (Some NumberVerificationClass.FactVerified)
                    "classified FactVerified"
            }

            test "DocumentAttributed audit row records document-attributed label and excludes chunkId from CitedFactIds" {
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let auditLog =
                    ToolUp.Platform.Audit.AuditLog.EventStoreAuditLog(events, silentLogger) :> IAuditLog

                let docChunk = chunkWithOrigin "doc-45" "Notice period is 45 days." Document

                let _, verdict =
                    runVerificationStageForTurnWithPassages
                        strictGate
                        None
                        (AnswerTurn.ofFacts [])
                        [ docChunk ]
                        "The notice period is 45 days [¹]."
                        None
                        None
                        (AnswerAuditJoin.auditOnly auditLog)
                        "scope"
                        (System.Guid.NewGuid())
                        (System.Guid.NewGuid())
                        "prov"
                        "model"
                        silentLogger
                    |> Async.RunSynchronously

                let v = Expect.wantSome verdict "verdict present"

                Expect.equal
                    (AnswerVerification.documentAttributedChunkIds v)
                    [ "doc-45" ]
                    "chunk id retained on verdict"

                let rows =
                    auditLog.GetAuditTrail(AuditScope.shard "scope", None, None)
                    |> Async.RunSynchronously
                    |> List.choose (function
                        | AIAuditEvents.AIAudit(AIAuditEvents.AnswerVerificationPassed p) -> Some p
                        | _ -> None)

                let row = Expect.wantSome (List.tryHead rows) "audit row recorded"
                Expect.equal (row.Tokens |> List.choose _.AdmittedBy) [ "document-attributed" ] "audit label recorded"
                Expect.isEmpty row.CitedFactIds "document chunk never pollutes CitedFactIds"
                Expect.isNone row.ProvenanceChainHead "no Fact provenance chain head for document-only answer"
            }

            test
                "Strict withholds mixed sentence, leading-zero [01], percent-vs-decimal rewrite, and citation digit inside chunk" {
                let docChunk =
                    chunkWithOrigin "doc-1" "Ref [1]: notice is 45 days and ratio is 0.45." Document

                let mixedText, mixedVerdict =
                    stageWithPassages
                        strictGate
                        (AnswerTurn.ofFacts [])
                        [ docChunk ]
                        "Notice is 45 days [¹] and penalty is £999."

                Expect.stringContains
                    mixedText
                    "figure withheld"
                    "mixed valid and absent figure: whole sentence withheld"

                let mv = Expect.wantSome mixedVerdict "mixed verdict present"
                Expect.equal mv.Verified 1 "45 matched document citation"
                Expect.equal mv.Unverifiable 1 "£999 remained unverified"
                Expect.equal (AnswerVerification.documentAttributedChunkIds mv) [ "doc-1" ] "only 45 was attributed"

                let cases = [
                    "leading zero citation", "Notice is 45 days [01]."
                    "percent from plain decimal", "Ratio is 45% [¹]."
                    "chunk citation marker is not a numeral", "Notice is 1 day [¹]."
                ]

                for label, answer in cases do
                    let text, verdict =
                        stageWithPassages strictGate (AnswerTurn.ofFacts []) [ docChunk ] answer

                    Expect.stringContains text "figure withheld" $"{label}: withheld under Strict"
                    Expect.isFalse (AnswerVerification.hasDocumentAttributed verdict.Value) $"{label}: not attributed"
            }

            test "Multiple citations in one sentence attribute only a matching Document or Note chunk and resolve [10]" {
                let nar = chunkWithOrigin "nar-1" "Notice is 45 days." Narrative
                let docMatch = chunkWithOrigin "doc-2" "Notice is 45 days." Document
                let docMiss = chunkWithOrigin "doc-2" "Notice is 90 days." Document

                let textHit, vHit =
                    stageWithPassages strictGate (AnswerTurn.ofFacts []) [ nar; docMatch ] "Notice is 45 days [¹][²]."

                Expect.equal textHit "Notice is 45 days [¹][²]." "matching Document chunk admits"

                Expect.equal
                    (AnswerVerification.documentAttributedChunkIds vHit.Value)
                    [ "doc-2" ]
                    "attributes doc-2, never nar-1"

                let textMiss, vMiss =
                    stageWithPassages strictGate (AnswerTurn.ofFacts []) [ nar; docMiss ] "Notice is 45 days [¹][²]."

                Expect.stringContains
                    textMiss
                    "figure withheld"
                    "Narrative match cannot satisfy alongside non-matching Document"

                Expect.isFalse (AnswerVerification.hasDocumentAttributed vMiss.Value) "not attributed"

                let tenChunks =
                    [ for i in 1..9 -> chunkWithOrigin $"nar-{i}" "filler" Narrative ]
                    @ [ chunkWithOrigin "doc-10" "SLA cap is £250,000." Document ]

                let textTen, vTen =
                    stageWithPassages strictGate (AnswerTurn.ofFacts []) tenChunks "SLA cap is £250,000 [10]."

                Expect.equal textTen "SLA cap is £250,000 [10]." "[10] resolves to 10th chunk"
                Expect.equal (AnswerVerification.documentAttributedChunkIds vTen.Value) [ "doc-10" ] "doc-10 attributed"
            }

            test
                "NumberVerificationClass distinguishes FactVerified, CalculationVerified, DocumentAttributed, Unverified, and non-figures" {
                Expect.equal
                    (NumberVerificationClass.tryOfAdmission GroundedValue)
                    (Some NumberVerificationClass.FactVerified)
                    "grounded"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission (CitableReference "mfact:1"))
                    (Some NumberVerificationClass.FactVerified)
                    "citable ref"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission (ModelledReference("mfact:1", "promoted")))
                    (Some NumberVerificationClass.FactVerified)
                    "approved modelled ref"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission (ModelledReference("mfact:2", "extendedPreview")))
                    (Some NumberVerificationClass.FactVerified)
                    "preview modelled ref"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission DerivedTotal)
                    (Some NumberVerificationClass.CalculationVerified)
                    "derived"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission (DeclaredComparison ComparisonKind.PercentageChange))
                    (Some NumberVerificationClass.CalculationVerified)
                    "comparison"

                Expect.equal
                    (NumberVerificationClass.tryOfAdmission (DocumentCitation "doc-9"))
                    (Some(NumberVerificationClass.DocumentAttributed "doc-9"))
                    "document citation"

                Expect.isNone
                    (NumberVerificationClass.tryOfAdmission (NotAQuantity NonQuantityForm.CalendarDate))
                    "date"

                Expect.isNone (NumberVerificationClass.tryOfAdmission InstructionEcho) "echo"
                Expect.isNone (NumberVerificationClass.tryOfAdmission ToolResultCount) "tool count"
                Expect.isNone (NumberVerificationClass.tryOfAdmission StructuralCount) "structural count"

                Expect.equal
                    (NumberVerificationClass.tryOfVerifiedNumber {
                        Token = "99"
                        Canonical = Some "99"
                        Verdict = NumberUnmatched
                        MatchedFactId = None
                        DerivedFrom = None
                        AdmittedBy = None
                    })
                    (Some NumberVerificationClass.Unverified)
                    "unmatched is Unverified"
            }

            test "a modelled reference carries its run mode onto the verdict, audit label, and preview helpers" {
                let scope = ToolUp.Platform.TestScope.resolved "team-a"

                let modelledKind =
                    { new IScopedCitableReferenceKind with
                        member _.Kind = "mfact"
                        member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }
                        member _.ResolveIn(_, _, _, _) = async { return CitableReferenceUnresolved }
                      interface IModelledCitableReferenceKind with
                          member _.ResolveWithRunModeIn(_, _, _, id) = async {
                              match id with
                              | "approved" -> return CitableReferenceCurrent([ "100" ], Some 100m), Some "frozen"
                              | "preview" -> return CitableReferenceCurrent([ "250" ], Some 250m), Some "refitPreview"
                              | _ -> return CitableReferenceUnresolved, None
                          }
                    }

                let resolved =
                    resolveReferencesIn [ modelledKind :> ICitableReferenceKind ] scope.ScopeId scope "user" [
                        "mfact:approved"
                        "mfact:preview"
                        "mfact:missing"
                    ]
                    |> Async.RunSynchronously

                let turn = {
                    AnswerTurn.ofFacts [] with
                        References = resolved
                }

                let v =
                    NumericFidelity.verifyTurn "Frozen fit is 100 and the refit preview is 250." turn None "Strict"

                Expect.equal
                    (v.Numbers |> List.map (fun n -> n.Verdict, n.AdmittedBy))
                    [
                        NumberVerified, Some(ModelledReference("mfact:approved", "frozen"))
                        NumberVerified, Some(ModelledReference("mfact:preview", "refitPreview"))
                    ]
                    "each verified figure carries its reference and run mode"

                Expect.equal
                    (v.Numbers
                     |> List.choose (fun n -> n.AdmittedBy |> Option.map AdmissionClass.label))
                    [ "modelled-reference:frozen"; "modelled-reference:refitPreview" ]
                    "the audit labels carry the run mode"

                Expect.isTrue (AnswerVerification.hasPreviewModelled v) "preview figure detected"
                Expect.equal (AnswerVerification.previewModelledRunModes v) [ "refitPreview" ] "only preview run modes"

                let approvedOnlyVerdict =
                    NumericFidelity.verifyTurn "Frozen fit is 100." turn None "Strict"

                Expect.isFalse
                    (AnswerVerification.hasPreviewModelled approvedOnlyVerdict)
                    "frozen counts as approved, never preview"
            }
        ]
    ]