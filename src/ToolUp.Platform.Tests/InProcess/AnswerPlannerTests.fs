// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.AnswerPlannerTests

open System
open System.Text.Json
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// ─── Phase 560 — the grounded answer planner ─────────────────────────
//
// Question → (subject, metric, period) triples → typed PlanStep
// resolution → the plan recorded into the answer's provenance chain
// ("EXPLAIN for answers"). Covered here: the compiler table (resolvable
// / partial / unrecognised — refusal over fabrication, never a
// similarity fallback), per-branch resolution (fresh ⇒ UseFact, stale ⇒
// RefreshFact, computable-miss ⇒ ComputeFact, no-path ⇒ RequestData,
// recorded-absence ⇒ RequestData), disclosure interplay (a denied fact
// plans as Refuse naming the policy, never UseFact), the plan-node
// round-trip through the Phase 524 chain walk, and the one-knob
// FactsCompose registration + GP 11/13 parity.

// ── Shared harness (mirrors FactQueryToolTests) ───────────────────

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

let private q2: TemporalExtent = {
    From = Instant.ofDateTime (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
    To = Instant.ofDateTime (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
    Label = Some "Q2-2026"
}

let private draft (metric: string) (inputHashes: string list) (value: FactValue) : FactDraft = {
    Subject = {
        Hierarchy = "brand"
        Path = [ "acme" ]
    }
    Metric = MetricRef metric
    Value = value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = inputHashes
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Surfaceable
}

let private assertFact (store: IFactStore) (scope: string) (d: FactDraft) : Fact =
    match store.Assert(TestScope.resolved scope, d) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

/// A real (Phase 519) registry: the `revenue` metric plus the two-level
/// `brand` subject hierarchy — the vocabulary the compiler-table tests
/// resolve against. `direction` is the Phase 706 axis: it is what
/// `best_first` resolves through, and `Neutral` is what makes it refuse.
let private registryDirected
    (direction: DirectionOfBetter)
    (staleness: StalenessPolicy)
    (producingOp: string option)
    : IMetricRegistry =
    MetricRegistry.build [
        {
            Module = "TestModule"
            Definition = {
                ToolUp.Platform.Tests.KernelFixtures.metric "revenue" "Revenue" "GBP" "currency" "N0" with
                    Direction = direction
                    Staleness = staleness
                    ProducingOperation = producingOp
            }
        }
    ] [
        {
            Module = "TestModule"
            Definition = {
                Id = "brand"
                Name = "Brand"
                Levels = [ "brand"; "sku" ]
                Calendar = None
            }
        }
    ]

let private registryWith (staleness: StalenessPolicy) (producingOp: string option) : IMetricRegistry =
    registryDirected HigherIsBetter staleness producingOp

let private candidate (hierarchy: string) (path: string list) (metric: string) : TripleCandidate = {
    SubjectHierarchy = hierarchy
    SubjectPath = path
    Metric = metric
    PeriodFrom = None
    PeriodTo = None
    PeriodLabel = None
}

/// A deterministic compiler emitting fixed candidates — the seam the
/// compiler-table tests drive without an LLM.
let private compilerOf (candidates: TripleCandidate list) : TripleCompiler = fun _ -> async { return Ok candidates }

/// A fully-wired planner over in-memory substrate. Returns the planner
/// plus the store / gate / event store it composes.
let private plannerWith
    (registry: IMetricRegistry option)
    (compiler: TripleCompiler)
    (clock: unit -> DateTime)
    : IAnswerPlanner * IFactStore * IEventStore =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = BlobFactStore.createWithClock (InMemoryBlobStorage()) events clock
    let gate = FactDisclosureGate.create store events

    AnswerPlanner.createWithClock store gate registry events compiler clock, store, events

let private utcNow () = DateTime.UtcNow

// ── Phase 706 harness: populations ────────────────────────────────

/// A draft for one named brand — several distinct subjects give a
/// population several *current* heads (one lineage each), which is what a
/// ranking needs.
let private brandDraft (brand: string) (value: FactValue) : FactDraft = {
    draft "revenue" [ "h1" ] value with
        Subject = {
            Hierarchy = "brand"
            Path = [ brand ]
        }
}

/// A deterministic compiler emitting fixed population triples — the
/// Phase 706 seam driven without an LLM.
let private populationCompilerOf (populations: PopulationTriple list) : QuestionCompiler =
    fun _ -> async {
        return
            Ok {
                Triples = []
                Populations = populations
            }
    }

let private plannerCompiling
    (registry: IMetricRegistry option)
    (compiler: QuestionCompiler)
    (clock: unit -> DateTime)
    : IAnswerPlanner * IFactStore * IEventStore =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    // The registry reaches the STORE here, not only the planner: a
    // population's ordering is resolved inside `QueryPopulation` against
    // the metric's declared direction-of-better, so a registry-less store
    // refuses every `best_first` however well the planner knows the
    // vocabulary. (Which is the point of the refusal — but it is not what
    // these cases are testing.)
    let store =
        BlobFactStore.createWithRegistryAndClock (InMemoryBlobStorage()) events registry clock

    let gate = FactDisclosureGate.create store events

    AnswerPlanner.createCompilingWithClock store gate registry events compiler clock, store, events

let private plan (planner: IAnswerPlanner) (scope: string) (question: string) : AnswerPlan =
    planner.Plan(TestScope.resolved scope, "user-1", question)
    |> Async.RunSynchronously

let private stepsOf (p: AnswerPlan) : PlanStep list = p.Steps |> List.map _.Step

/// The single `UseAggregate` a population plan resolved to.
let private aggregateOf (p: AnswerPlan) : AggregatePlan =
    match stepsOf p with
    | [ UseAggregate aggregate ] -> aggregate
    | other -> failtestf "expected one UseAggregate step, got %A" other

// ── The compiler table (560.B) ────────────────────────────────────

let compilerTests =
    testList "Phase 560 compiler table" [

        test "a resolvable triple against a fresh fact plans UseFact citing the real fact id" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scope = newScope ()

            let fact =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let result = plan planner scope "what was acme revenue in Q2?"

            Expect.equal (stepsOf result) [ UseFact fact.FactId ] "one UseFact step citing the stored fact"
            Expect.isNone result.Refusal "no plan-level refusal"
            Expect.equal result.Question "what was acme revenue in Q2?" "the plan records the question"
            Expect.equal (AnswerPlan.citedFactIds result) [ fact.FactId ] "the cited-fact projection"
        }

        test "a partial compilation resolves what it can and refuses the rest, naming the unrecognised id" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith
                    registry
                    (compilerOf [
                        candidate "brand" [ "acme" ] "revenue"
                        candidate "brand" [ "acme" ] "share_of_voice"
                    ])
                    utcNow

            let scope = newScope ()

            let fact =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let result = plan planner scope "revenue and share of voice for acme?"

            Expect.equal
                (stepsOf result)
                [ UseFact fact.FactId; Refuse(UnrecognisedMetric "share_of_voice") ]
                "the resolvable triple resolves; the unknown metric refuses, typed"

            Expect.equal
                (AnswerPlan.refusals result)
                [ UnrecognisedMetric "share_of_voice" ]
                "the refusal projection carries the typed reason"

            Expect.stringContains
                (PlanRefusalReason.describe (UnrecognisedMetric "share_of_voice"))
                "share_of_voice"
                "the canonical wording names what was unrecognised (GP 9)"
        }

        test "an unrecognised subject hierarchy refuses, naming the hierarchy" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, _, _ =
                plannerWith registry (compilerOf [ candidate "geography" [ "uk" ] "revenue" ]) utcNow

            let result = plan planner (newScope ()) "uk revenue?"

            Expect.equal (stepsOf result) [ Refuse(UnrecognisedSubject "geography") ] "typed subject refusal"
        }

        test "a near-miss metric id never resolves by similarity — refusal over fabrication (GP 9)" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenu" ]) utcNow

            let scope = newScope ()
            // A real revenue fact exists — the typo must still refuse.
            assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))
            |> ignore

            let result = plan planner scope "acme revenu?"

            Expect.equal
                (stepsOf result)
                [ Refuse(UnrecognisedMetric "revenu") ]
                "the typo refuses naming 'revenu' — never silently resolved to 'revenue'"
        }

        test "a subject path deeper than the declared levels refuses, typed" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, _, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme"; "widget-x"; "extra" ] "revenue" ]) utcNow

            let result = plan planner (newScope ()) "?"

            Expect.equal
                (stepsOf result)
                [ Refuse(InvalidSubjectPath("brand", [ "acme"; "widget-x"; "extra" ])) ]
                "a three-segment path under a two-level hierarchy refuses"
        }

        test "a compiler failure is a plan-level typed refusal, never an exception" {
            let failing: TripleCompiler =
                fun _ -> async { return Error "structured extraction failed: model unavailable" }

            let planner, _, _ =
                plannerWith (Some(registryWith UntilSuperseded None)) failing utcNow

            let result = plan planner (newScope ()) "anything"

            Expect.isEmpty result.Steps "no steps"

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "model unavailable" "the refusal carries the failure detail"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }

        test "an empty extraction (nothing maps to the vocabulary) is a typed unanswerable-question refusal" {
            let planner, _, _ =
                plannerWith (Some(registryWith UntilSuperseded None)) (compilerOf []) utcNow

            let result = plan planner (newScope ()) "what is the meaning of life?"

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "no registered subject or metric" "the refusal names the gap"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }

        test "with no compiler composed, every question refuses naming the missing substrate" {
            let planner, _, _ =
                plannerWith (Some(registryWith UntilSuperseded None)) AnswerPlanner.noCompiler utcNow

            let result = plan planner (newScope ()) "anything"

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "no question compiler" "names the missing compiler, typed (GP 9)"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }

        test "the vocabulary prompt enumerates the registered metric and subject ids" {
            let prompt =
                AnswerPlanner.vocabularyPrompt (Some(registryWith UntilSuperseded None))

            Expect.stringContains prompt "revenue" "metric id in the prompt"
            Expect.stringContains prompt "brand" "subject id in the prompt"
            Expect.stringContains prompt "Never invent" "the refusal-over-fabrication instruction"
        }
    ]

// ── Per-branch resolution (560.C) ─────────────────────────────────

let resolutionTests =
    testList "Phase 560 resolution branches" [

        test "a stale head plans RefreshFact with the derived stale-since instant — typed, deferred" {
            let mutable nowRef = DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)
            let window = TimeSpan.FromHours 1.0
            let registry = Some(registryWith (FreshFor(int window.TotalSeconds)) None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) (fun () -> nowRef)

            let scope = newScope ()

            let fact =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            // Two hours later the one-hour window has elapsed.
            nowRef <- nowRef.AddHours 2.0

            let result = plan planner scope "acme revenue?"

            Expect.equal
                (stepsOf result)
                [ RefreshFact(fact.FactId, Instant.toDateTime fact.AsOf + window) ]
                "stale ⇒ RefreshFact carrying the fact id + the derived stale-since"
        }

        test "a computable miss plans ComputeFact naming the registry's producing operation" {
            let registry = Some(registryWith UntilSuperseded (Some "rollup-op"))

            let planner, _, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let result = plan planner (newScope ()) "acme revenue?"

            Expect.equal (stepsOf result) [ ComputeFact "rollup-op" ] "miss + ProducingOperation ⇒ ComputeFact"
        }

        test "a miss with no computation path plans RequestData naming the metric" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, _, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let result = plan planner (newScope ()) "acme revenue?"

            match stepsOf result with
            | [ RequestData(metricId, detail) ] ->
                Expect.equal metricId "revenue" "names the metric"
                Expect.stringContains detail "no producing operation" "names why nothing can be computed"
            | other -> failtestf "expected one RequestData, got %A" other
        }

        test "a recorded absence fact plans RequestData with the recorded gap reason — never quoted as a value" {
            let registry = Some(registryWith UntilSuperseded (Some "rollup-op"))

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scope = newScope ()

            assertFact store scope (draft "revenue" [ "h1" ] (Absent "no data loaded for this period"))
            |> ignore

            let result = plan planner scope "acme revenue?"

            Expect.equal
                (stepsOf result)
                [ RequestData("revenue", "no data loaded for this period") ]
                "the queryable absence is re-surfaced as the acquisition step, not UseFact and not ComputeFact"
        }
    ]

// ── Disclosure interplay (560.C / 560.E) ──────────────────────────

let disclosureTests =
    testList "Phase 560 disclosure interplay" [

        testCaseAsync "an Internal-only head plans Refuse naming the policy — never UseFact — and the deny is audited"
        <| async {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, events =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scope = newScope ()

            let internalFact =
                assertFact store scope {
                    draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 19999m)) with
                        Disclosure = Internal
                }

            let! result = planner.Plan(TestScope.resolved scope, "user-1", "acme revenue?")

            Expect.equal
                (stepsOf result)
                [ Refuse(UndisclosableFact(internalFact.FactId, "Internal")) ]
                "the denied fact refuses, naming the classification"

            Expect.equal
                (PlanRefusalReason.describe (UndisclosableFact(internalFact.FactId, "Internal")))
                (FactDisclosureVerdict.refusalText "Internal")
                "the canonical Phase 525 refusal wording — never drifts between doors"

            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            let denies =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.equal (List.length denies) 1 "the gate audited the plan-time deny"
            Expect.stringContains denies.Head.Payload "Retrieval" "checked at the FactRetrieval surface"
        }

        test "a Restricted head refuses naming the restricting policy ref" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scope = newScope ()

            let restricted =
                assertFact store scope {
                    draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 555m)) with
                        Disclosure = Restricted "licence-x"
                }

            let result = plan planner scope "acme revenue?"

            Expect.equal
                (stepsOf result)
                [ Refuse(UndisclosableFact(restricted.FactId, "licence-x")) ]
                "the refusal names the policy, never the value"
        }

        test "competing Surfaceable and Internal heads: UseFact picks the disclosable one" {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scope = newScope ()

            let surfaceable =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            // A competing Internal fact (different method ⇒ both current).
            assertFact store scope {
                draft "revenue" [ "h2" ] (Scalar(DecimalText.ofDecimal 19999m)) with
                    Method = Computed("intermediate", "1", "p1")
                    Disclosure = Internal
            }
            |> ignore

            let result = plan planner scope "acme revenue?"

            Expect.equal
                (stepsOf result)
                [ UseFact surfaceable.FactId ]
                "the disclosable competitor is planned; the Internal one never surfaces"
        }
    ]

// ── Phase 706 — the population compiler table (706.B) ─────────────

let populationCompilerTests =
    testList "Phase 706 population compiler table" [

        test "a superlative question plans one UseAggregate citing the real top-k fact ids, best-first" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            let beta =
                assertFact store scope (brandDraft "beta" (Scalar(DecimalText.ofDecimal 200m)))

            let gamma =
                assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))

            let result = plan planner scope "which brand has the highest revenue?"
            let aggregate = aggregateOf result

            Expect.equal aggregate.Direction HighestFirst "higher-is-better resolves best_first to HighestFirst"

            Expect.equal
                aggregate.Ranked
                [
                    { Rank = 1; FactId = acme.FactId }
                    { Rank = 2; FactId = beta.FactId }
                    { Rank = 3; FactId = gamma.FactId }
                ]
                "the ranking cites real fact ids at their true ranks"

            Expect.equal
                (AnswerPlan.citedFactIds result)
                [ acme.FactId; beta.FactId; gamma.FactId ]
                "every ranked member is a cited fact — the chain walk reaches the ranking"

            Expect.equal aggregate.Stats.SubjectCount 3 "the summary describes what was ranked over"
            Expect.equal aggregate.Stats.Maximum (Some 300m) "nothing withheld ⇒ the magnitude block rides"
            Expect.isFalse aggregate.ValueStatisticsWithheld "no suppression on a wholly disclosable population"
            Expect.isNone aggregate.FreshnessCaveat "an UntilSuperseded population of current heads is fresh"
        }

        test "a lower-is-better metric ranks best_first ASCENDING — a registry fact, never a model judgement" {
            let registry = Some(registryDirected LowerIsBetter UntilSuperseded None)

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            let gamma =
                assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))

            let aggregate = aggregateOf (plan planner scope "which brand is best on revenue?")

            Expect.equal aggregate.Direction LowestFirst "lower-is-better resolves best_first to LowestFirst"

            Expect.equal
                (aggregate.Ranked |> List.map _.FactId |> List.head)
                gamma.FactId
                "the smallest value ranks first"
        }

        test "a top-k question applies the k and reports the truncation rather than implying it saw everything" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    TopK = 2
            }

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            assertFact store scope (brandDraft "beta" (Scalar(DecimalText.ofDecimal 200m)))
            |> ignore

            assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))
            |> ignore

            let aggregate = aggregateOf (plan planner scope "top 2 brands by revenue?")

            Expect.equal (List.length aggregate.Ranked) 2 "the ranking is bounded by k"
            Expect.equal aggregate.EffectiveTopK 2 "the k the store applied"
            Expect.isFalse aggregate.TopKCapped "2 is under the ceiling, so nothing was capped"
            Expect.isTrue aggregate.Truncated "comparable members exist below the ceiling — said, not implied"
            Expect.equal aggregate.Stats.ComparableCount 3 "the summary still describes the whole matched population"
        }

        test "a count-above question filters the population BEFORE the statistics" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    ValueAtLeast = Some 150m
            }

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            assertFact store scope (brandDraft "beta" (Scalar(DecimalText.ofDecimal 200m)))
            |> ignore

            assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))
            |> ignore

            let aggregate =
                aggregateOf (plan planner scope "how many brands reach at least 150?")

            Expect.equal aggregate.Stats.FactCount 2 "'how many' is answered by the filtered population's count"
            Expect.equal aggregate.Stats.Minimum (Some 200m) "the summary describes the population the query matched"
            Expect.equal (List.length aggregate.Ranked) 2 "and the ranking is the same filtered set"
        }

        test "an unrecognised ordering token refuses, naming the gap and the vocabulary — never a guessed sort order" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    Ordering = "sideways"
            }

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            let result = plan planner scope "rank the brands sideways?"

            Expect.equal (stepsOf result) [ Refuse(UnrecognisedOrdering "sideways") ] "typed ordering refusal (GP 9)"

            let described = PlanRefusalReason.describe (UnrecognisedOrdering "sideways")
            Expect.stringContains described "sideways" "names what was unrecognised"
            Expect.stringContains described "best_first" "and enumerates the accepted vocabulary"
        }

        test "a Neutral direction-of-better refuses best_first, carrying Phase 701's own remedy verbatim" {
            let registry = Some(registryDirected Neutral UntilSuperseded None)

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            match stepsOf (plan planner scope "which brand is best on revenue?") with
            | [ Refuse(PopulationNotOrderable(metricId, detail)) ] ->
                Expect.equal metricId "revenue" "names the metric"
                Expect.stringContains detail "Neutral" "the store's refusal reaches the plan verbatim"
                Expect.stringContains detail "Ascending" "including its remedy"

                Expect.equal
                    (PlanRefusalReason.describe (PopulationNotOrderable(metricId, detail)))
                    detail
                    "no second wording of one refusal"
            | other -> failtestf "expected PopulationNotOrderable, got %A" other
        }

        test "an explicit descending ordering ranks a Neutral metric — the caller's own choice needs no registry" {
            let registry = Some(registryDirected Neutral UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    Ordering = "descending"
            }

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))
            |> ignore

            let aggregate = aggregateOf (plan planner scope "brands by revenue, largest first")

            Expect.equal aggregate.Direction HighestFirst "explicit descending resolves without the registry"
            Expect.equal (aggregate.Ranked |> List.map _.FactId |> List.head) acme.FactId "largest first"
        }

        test "an unregistered metric or hierarchy on a population refuses exactly as a point triple does" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let planner, _, _ =
                plannerCompiling
                    registry
                    (populationCompilerOf [
                        PopulationTriple.create "brand" "share_of_voice"
                        PopulationTriple.create "geography" "revenue"
                    ])
                    utcNow

            Expect.equal
                (stepsOf (plan planner (newScope ()) "?"))
                [
                    Refuse(UnrecognisedMetric "share_of_voice")
                    Refuse(UnrecognisedSubject "geography")
                ]
                "vocabulary validation is the same deterministic step on both forms"
        }

        test "a path prefix deeper than the declared levels refuses, typed" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    PathPrefix = [ "acme"; "widget-x"; "extra" ]
            }

            let planner, _, _ =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            Expect.equal
                (stepsOf (plan planner (newScope ()) "?"))
                [ Refuse(InvalidSubjectPath("brand", [ "acme"; "widget-x"; "extra" ])) ]
                "a three-segment prefix under a two-level hierarchy refuses"
        }

        test "point and population triples compile side by side in one plan" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let compiler: QuestionCompiler =
                fun _ -> async {
                    return
                        Ok {
                            Triples = [ candidate "brand" [ "acme" ] "revenue" ]
                            Populations = [ PopulationTriple.create "brand" "revenue" ]
                        }
                }

            let planner, store, _ = plannerCompiling registry compiler utcNow
            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            match stepsOf (plan planner scope "acme's revenue, and who is highest?") with
            | [ UseFact factId; UseAggregate aggregate ] ->
                Expect.equal factId acme.FactId "the point triple resolves as it always did"
                Expect.equal (aggregate.Ranked |> List.map _.FactId) [ acme.FactId ] "the population resolves beside it"
            | other -> failtestf "expected a point step then an aggregate step, got %A" other
        }

        test "a point-only TripleCompiler plans byte-for-byte as it did — the 706 seam is additive (GP 11)" {
            let registry = Some(registryWith UntilSuperseded None)
            let candidates = [ candidate "brand" [ "acme" ] "revenue" ]

            let viaTriples, storeA, _ = plannerWith registry (compilerOf candidates) utcNow

            let viaQuestion, storeB, _ =
                plannerCompiling registry (QuestionCompiler.ofTriples (compilerOf candidates)) utcNow

            let scope = newScope ()

            let a =
                assertFact storeA scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let b =
                assertFact storeB scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            Expect.equal a.FactId b.FactId "harness sanity: content-addressed, so the same fact id both sides"

            Expect.equal
                (stepsOf (plan viaTriples scope "acme revenue?"))
                (stepsOf (plan viaQuestion scope "acme revenue?"))
                "the lifted compiler produces the identical step list"
        }
    ]

// ── Phase 706 — population resolution branches (706.C) ────────────

let populationResolutionTests =
    testList "Phase 706 population resolution branches" [

        test "a wholly stale population keeps its ranking and carries the refresh in the RefreshFact shape" {
            let mutable nowRef = DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)
            let window = TimeSpan.FromHours 1.0

            let registry =
                Some(registryDirected HigherIsBetter (FreshFor(int window.TotalSeconds)) None)

            let planner, store, _ =
                plannerCompiling
                    registry
                    (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ])
                    (fun () -> nowRef)

            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            let gamma =
                assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))

            nowRef <- nowRef.AddHours 2.0

            let aggregate =
                aggregateOf (plan planner scope "which brand has the highest revenue?")

            Expect.equal
                (List.length aggregate.Ranked)
                2
                "the ranking survives — a stale population is quotable with a caveat"

            Expect.equal
                aggregate.Refresh
                (Some {
                    FactId = acme.FactId
                    StaleSince = min (Instant.toDateTime acme.AsOf + window) (Instant.toDateTime gamma.AsOf + window)
                })
                "the deferred refresh names the top-ranked member and the earliest derived stale-since"

            match aggregate.FreshnessCaveat with
            | Some caveat -> Expect.stringContains caveat "every one of the 2" "the caveat names the whole ranking"
            | None -> failtest "a wholly stale ranking must carry a caveat"
        }

        test "a partially stale population resolves with a freshness caveat and no refresh" {
            let mutable nowRef = DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)
            let window = TimeSpan.FromHours 3.0

            let registry =
                Some(registryDirected HigherIsBetter (FreshFor(int window.TotalSeconds)) None)

            let planner, store, _ =
                plannerCompiling
                    registry
                    (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ])
                    (fun () -> nowRef)

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            // Four hours on, the first fact is past its window; assert the
            // second here so it is still inside its own.
            nowRef <- nowRef.AddHours 4.0

            assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))
            |> ignore

            let aggregate =
                aggregateOf (plan planner scope "which brand has the highest revenue?")

            Expect.isNone aggregate.Refresh "a partly fresh ranking plans no blanket refresh"

            match aggregate.FreshnessCaveat with
            | Some caveat -> Expect.stringContains caveat "1 of the 2" "the caveat counts what is stale"
            | None -> failtest "a partly stale ranking must carry a caveat"
        }

        test "an empty population with a producing operation plans ComputeFact — 560's miss rule, unchanged" {
            let registry =
                Some(registryDirected HigherIsBetter UntilSuperseded (Some "rollup-op"))

            let planner, _, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            Expect.equal
                (stepsOf (plan planner (newScope ()) "which brand has the highest revenue?"))
                [ ComputeFact "rollup-op" ]
                "nothing recorded anywhere in the hierarchy, but the metric is computable"
        }

        test "an empty population with no computation path plans RequestData naming the hierarchy" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let planner, _, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            match stepsOf (plan planner (newScope ()) "which brand has the highest revenue?") with
            | [ RequestData(metricId, detail) ] ->
                Expect.equal metricId "revenue" "names the metric"
                Expect.stringContains detail "brand" "and the hierarchy that has nothing in it"
            | other -> failtestf "expected one RequestData, got %A" other
        }

        test "a population of non-comparable values is an aggregate answer, not a gap" {
            let registry =
                Some(registryDirected HigherIsBetter UntilSuperseded (Some "rollup-op"))

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            assertFact store scope (brandDraft "acme" (Absent "no data loaded for this period"))
            |> ignore

            assertFact store scope (brandDraft "gamma" (Categorical "unavailable"))
            |> ignore

            let aggregate =
                aggregateOf (plan planner scope "which brand has the highest revenue?")

            Expect.isEmpty aggregate.Ranked "nothing carries a magnitude, so nothing is ordered (GP 9)"
            Expect.equal aggregate.Stats.NonComparableCount 2 "but both are counted — the queryable gaps stay visible"
            Expect.equal aggregate.Stats.FactCount 2 "the population matched real facts, so it is not a miss"
        }
    ]

// ── Phase 706 — disclosure interplay at population scale (706.E) ──

let populationDisclosureTests =
    testList "Phase 706 population disclosure interplay" [

        testCaseAsync
            "a restricted member is a withheld COUNT, leaves its rank as a gap, and suppresses the magnitude block"
        <| async {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let planner, store, events =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            assertFact store scope {
                brandDraft "beta" (Scalar(DecimalText.ofDecimal 200m)) with
                    Disclosure = Internal
            }
            |> ignore

            let gamma =
                assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))

            let! result = planner.Plan(TestScope.resolved scope, "user-1", "which brand has the highest revenue?")
            let aggregate = aggregateOf result

            Expect.equal
                aggregate.Ranked
                [ { Rank = 1; FactId = acme.FactId }; { Rank = 3; FactId = gamma.FactId } ]
                "true ranks kept — the withheld member leaves a gap, never promotes the one below it"

            Expect.equal aggregate.WithheldCount 1 "existence disclosed"
            Expect.equal aggregate.WithheldByPolicy [ "Internal", 1 ] "…as a count grouped by policy, never an id"

            Expect.isTrue aggregate.ValueStatisticsWithheld "the magnitude block is gated with the members"
            Expect.isNone aggregate.Stats.Minimum "a minimum IS some member's own value"
            Expect.isNone aggregate.Stats.Maximum "so is a maximum"
            Expect.isNone aggregate.Stats.Mean "and a mean narrows it further"

            Expect.equal aggregate.Stats.SubjectCount 3 "counts are existence-level and ride regardless"
            Expect.equal aggregate.Stats.Freshness.FreshCount 3 "so is the freshness histogram"

            Expect.equal
                (AnswerPlan.citedFactIds result)
                [ acme.FactId; gamma.FactId ]
                "the withheld member is cited nowhere — it was never in the ranking"

            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            let denies =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.equal (List.length denies) 1 "the gate audited the plan-time deny (GP 6)"
        }

        test "a wholly restricted population discloses counts and policies — never a fact id, never a value" {
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let planner, store, _ =
                plannerCompiling registry (populationCompilerOf [ PopulationTriple.create "brand" "revenue" ]) utcNow

            let scope = newScope ()

            for brand, value in [ "acme", 300m; "gamma", 100m ] do
                assertFact store scope {
                    brandDraft brand (Scalar(DecimalText.ofDecimal value)) with
                        Disclosure = Restricted "licence-x"
                }
                |> ignore

            let aggregate =
                aggregateOf (plan planner scope "which brand has the highest revenue?")

            Expect.isEmpty aggregate.Ranked "nothing is quotable"
            Expect.equal aggregate.WithheldByPolicy [ "licence-x", 2 ] "both withheld under the one policy"
            Expect.isNone aggregate.Stats.Maximum "and the magnitudes go with them"
            Expect.equal aggregate.Stats.SubjectCount 2 "the population's existence is not itself a secret"
            Expect.isNone aggregate.Refresh "an empty ranking plans no refresh"
        }

        test "the planner and the query_metric_population tool run the SAME disclosure fold" {
            // Not a re-derivation: the point is that both doors reduce to
            // `PopulationDisclosure.fold`, so one store cannot disclose
            // differently depending on which one the question came through.
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = BlobFactStore.create (InMemoryBlobStorage()) events
            let scope = newScope ()

            let ranked =
                [ "acme", 300m; "beta", 200m; "gamma", 100m ]
                |> List.map (fun (brand, value) ->
                    assertFact store scope (brandDraft brand (Scalar(DecimalText.ofDecimal value))))

            let restricted = ranked[1].FactId

            let verdictFor (factId: string) =
                if factId = restricted then
                    FactNotDisclosable "licence-x"
                else
                    FactDisclosable

            let folded = PopulationDisclosure.fold verdictFor ranked

            Expect.equal (folded.Disclosable |> List.map fst) [ 1; 3 ] "true ranks, gap preserved"
            Expect.equal folded.WithheldByPolicy [ "licence-x", 1 ] "policy-grouped count"

            Expect.isTrue
                (PopulationDisclosure.valuesWithheld folded)
                "and the magnitude gate is one predicate, not two"

            let stats =
                PopulationDisclosure.disclosedStats folded {
                    PopulationStats.empty with
                        Minimum = Some 100m
                        Maximum = Some 300m
                        Mean = Some 200m
                        SubjectCount = 3
                }

            Expect.equal (stats.Minimum, stats.Maximum, stats.Mean) (None, None, None) "magnitudes suppressed"
            Expect.equal stats.SubjectCount 3 "counts untouched"
        }
    ]

// ── A population query discloses nothing about a withheld member ──
//
// Two attacks, each run as the search an attacker would run, through both
// population doors that take a value filter — the `query_metric_population`
// tool and the planner's `UseAggregate` step. The THRESHOLD attack filters
// the population to the one restricted subject and binary-searches a value
// bound, reading whether anything still matched. The AGGREGATE attack ranks
// a visible member above a restricted one with `top_k = 1`, so the
// restricted member is never in the ranking the gate used to judge, and
// reads its value back from the minimum or the mean. Each test reports what
// the search recovered; a control runs the same search over a visible
// member, so a search that recovers nothing is shown to be able to.

/// The restricted member's value, and the visible member ranked above it.
let private secretValue = 6173
let private openValue = 9000

/// A store with its registry, its gate and its event log.
let private oracleSubstrate () =
    let registry = registryDirected HigherIsBetter UntilSuperseded None
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore.createWithRegistryAndClock (InMemoryBlobStorage()) events (Some registry) utcNow

    registry, store, FactDisclosureGate.create store events, events

/// The population an attack runs against: one restricted brand and one
/// visible brand ranked above it.
let private seedSecret (store: IFactStore) (scope: string) =
    assertFact store scope {
        brandDraft "secret" (Scalar(DecimalText.ofDecimal (decimal secretValue))) with
            Disclosure = Restricted "licence-x"
    }
    |> ignore

    assertFact store scope (brandDraft "open" (Scalar(DecimalText.ofDecimal (decimal openValue))))
    |> ignore

/// The binary search an attacker runs over a value bound in [0, 16384):
/// `probe t` says whether the subject's value is at least `t`, or `None`
/// when the door refused the probe. What the search recovered, if anything.
let private thresholdSearch (probe: decimal -> bool option) : int option =
    let rec go lo hi =
        if hi - lo <= 1 then
            Some lo
        else
            let mid = (lo + hi) / 2

            match probe (decimal mid) with
            | None -> None
            | Some true -> go mid hi
            | Some false -> go lo mid

    go 0 16384

let private toolAnswer
    (registry: IMetricRegistry)
    (store: IFactStore)
    (gate: IFactDisclosureGate)
    (scope: string)
    (argsJson: string)
    : string =
    PopulationQueryTool.executeWith store gate (Some registry) utcNow (TestScope.resolved scope) "user-1" argsJson
    |> Async.RunSynchronously

/// The tool's threshold probe over the population filtered to `brand`:
/// whether anything matched at `value_at_least = t` — a ranked member, a
/// withheld one, or a counted fact.
let private toolProbe registry store gate scope (brand: string) (t: decimal) : bool option =
    let raw =
        toolAnswer
            registry
            store
            gate
            scope
            (sprintf
                """{"metric":"revenue","subject_hierarchy":"brand","path_any_of":["%s"],"value_at_least":%M}"""
                brand
                t)

    let el = (JsonDocument.Parse raw).RootElement

    match el.TryGetProperty "error" with
    | true, _ -> None
    | _ ->
        let ranked = el.GetProperty("ranked").GetArrayLength()
        let withheld = el.GetProperty("withheldCount").GetInt32()
        let facts = el.GetProperty("population").GetProperty("factCount").GetInt32()
        Some(ranked + withheld + facts > 0)

/// A planner compiling every question to one population triple over
/// `prefix`, with whatever bound `bound` holds when the question is asked.
let private boundedPlanner
    (store: IFactStore)
    (events: IEventStore)
    (registry: IMetricRegistry)
    (triple: unit -> PopulationTriple)
    =
    let compiler: QuestionCompiler =
        fun _ -> async {
            return
                Ok {
                    Triples = []
                    Populations = [ triple () ]
                }
        }

    let gate = FactDisclosureGate.create store events
    AnswerPlanner.createCompilingWithClock store gate (Some registry) events compiler utcNow

/// The planner's threshold probe: the plan for "how many reach `t`?" over
/// `brand` alone.
let private plannerProbe store events registry scope (brand: string) (t: decimal) : bool option =
    let planner =
        boundedPlanner store events registry (fun () -> {
            PopulationTriple.create "brand" "revenue" with
                PathPrefix = [ brand ]
                ValueAtLeast = Some t
        })

    match stepsOf (plan planner scope "how many brands reach the bound?") with
    | [ UseAggregate aggregate ] -> Some(aggregate.Stats.FactCount + aggregate.WithheldCount > 0)
    | [ RequestData _ ]
    | [ ComputeFact _ ] -> Some false
    | _ -> None

let populationOracleTests =
    testList "Phase 1311 a population query discloses nothing about a withheld member" [

        test "the threshold search recovers a VISIBLE member's value through both doors — the control" {
            let registry, store, gate, events = oracleSubstrate ()
            let scope = newScope ()
            seedSecret store scope

            Expect.equal
                (thresholdSearch (toolProbe registry store gate scope "open"))
                (Some openValue)
                "over a population the caller may see whole, a threshold answers exactly as before"

            Expect.equal
                (thresholdSearch (plannerProbe store events registry scope "open"))
                (Some openValue)
                "and the planner's count over a bound does too"
        }

        test "the threshold search through the tool recovers nothing about a withheld member" {
            let registry, store, gate, _ = oracleSubstrate ()
            let scope = newScope ()
            seedSecret store scope

            let recovered = thresholdSearch (toolProbe registry store gate scope "secret")

            Expect.notEqual recovered (Some secretValue) "the search does not recover the withheld value"
            Expect.isNone recovered "because every threshold over a population holding it is refused"

            let raw =
                toolAnswer
                    registry
                    store
                    gate
                    scope
                    """{"metric":"revenue","subject_hierarchy":"brand","path_any_of":["secret"],"value_at_most":100}"""

            let el = (JsonDocument.Parse raw).RootElement
            Expect.stringContains (el.GetProperty("error").GetString()) "not permitted" "the refusal says why"
            Expect.isFalse (raw.Contains "6,173") "and carries no value"
        }

        test "the threshold search through the planner recovers nothing about a withheld member" {
            let registry, store, _, events = oracleSubstrate ()
            let scope = newScope ()
            seedSecret store scope

            let recovered = thresholdSearch (plannerProbe store events registry scope "secret")

            Expect.notEqual recovered (Some secretValue) "the search does not recover the withheld value"
            Expect.isNone recovered "because the planner refuses every threshold over a population holding it"
        }

        test "the aggregate attack through the tool reads no magnitude of a member ranked below the ceiling" {
            let registry, store, gate, events = oracleSubstrate ()
            let scope = newScope ()
            seedSecret store scope

            let raw =
                toolAnswer
                    registry
                    store
                    gate
                    scope
                    """{"metric":"revenue","subject_hierarchy":"brand","ordering":"descending","top_k":1}"""

            let el = (JsonDocument.Parse raw).RootElement
            let population = el.GetProperty "population"

            Expect.equal
                (el.GetProperty("ranked").EnumerateArray()
                 |> Seq.map (fun r -> r.GetProperty("rank").GetInt32())
                 |> List.ofSeq)
                [ 1 ]
                "the visible member is ranked first, so the withheld one is outside the ranking returned"

            let magnitude (name: string) =
                match population.GetProperty(name).ValueKind with
                | JsonValueKind.String -> Some(Decimal.Parse(population.GetProperty(name).GetString().Replace(",", "")))
                | _ -> None

            // The search: the minimum is the withheld value outright, and
            // the mean of two members gives it back from the visible one.
            let recovered =
                [
                    magnitude "minimum"
                    magnitude "maximum"
                    magnitude "mean" |> Option.map (fun mean -> mean * 2m - decimal openValue)
                ]
                |> List.choose id
                |> List.map int

            Expect.isFalse (List.contains secretValue recovered) "no magnitude gives the withheld value back"
            Expect.isEmpty recovered "because the magnitude block is withheld outright"
            Expect.isTrue (population.GetProperty("valueStatisticsWithheld").GetBoolean()) ""
            Expect.isFalse (raw.Contains "6,173") "the withheld value is nowhere in the payload"

            Expect.equal
                (el.GetProperty("withheldCount").GetInt32())
                1
                "the withheld count covers the whole matched population, not the ranking returned"

            Expect.equal (el.GetProperty("withheldCountCovers").GetString()) "population" ""

            let denies =
                events.ReadBySource(scope, FactEvents.SourceModule)
                |> Async.RunSynchronously
                |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.equal (List.length denies) 1 "the withheld member is judged, and audited, exactly once"
        }

        test "the aggregate attack through the planner reads no magnitude of a member ranked below the ceiling" {
            let registry, store, _, events = oracleSubstrate ()
            let scope = newScope ()
            seedSecret store scope

            let planner =
                boundedPlanner store events registry (fun () -> {
                    PopulationTriple.create "brand" "revenue" with
                        Ordering = "descending"
                        TopK = 1
                })

            let aggregate =
                aggregateOf (plan planner scope "which brand has the highest revenue?")

            Expect.equal (aggregate.Ranked |> List.map _.Rank) [ 1 ] "the withheld member is outside the ranking"

            let recovered =
                [
                    aggregate.Stats.Minimum
                    aggregate.Stats.Maximum
                    aggregate.Stats.Mean |> Option.map (fun mean -> mean * 2m - decimal openValue)
                ]
                |> List.choose id
                |> List.map int

            Expect.isFalse (List.contains secretValue recovered) "no magnitude gives the withheld value back"
            Expect.isTrue aggregate.ValueStatisticsWithheld "the magnitude block is withheld"
            Expect.equal aggregate.WithheldByPolicy [ "licence-x", 1 ] "counted over the whole matched population"
        }

        test "a population with no withheld member reads exactly as the store answers it" {
            let _, store, gate, _ = oracleSubstrate ()
            let scope = newScope ()

            for brand, value in [ "acme", 300m; "beta", 200m; "gamma", 100m; "delta", 50m ] do
                assertFact store scope (brandDraft brand (Scalar(DecimalText.ofDecimal value)))
                |> ignore

            let judge (facts: Fact list) =
                gate.Check(TestScope.resolved scope, "user-1", FactToolResult, facts |> List.map _.FactId)

            for query in
                [
                    PopulationQuery.create (MetricRef "revenue") "brand"
                    {
                        PopulationQuery.create (MetricRef "revenue") "brand" with
                            TopK = 2
                    }
                    {
                        PopulationQuery.create (MetricRef "revenue") "brand" with
                            Threshold = Some(AtLeast 100m)
                            TopK = 2
                    }
                    {
                        PopulationQuery.create (MetricRef "revenue") "brand" with
                            Ordering = Ascending
                            Threshold = Some(Between(60m, 250m))
                    }
                ] do
                let direct =
                    store.QueryPopulation(TestScope.resolved scope, query) |> Async.RunSynchronously

                match
                    JudgedPopulation.read store judge (TestScope.resolved scope) query
                    |> Async.RunSynchronously,
                    direct
                with
                | Ok judged, Ok expected ->
                    Expect.equal judged.Result expected "the ranking, the ceiling and the summary are the store's own"
                    Expect.equal judged.Judgement (WholePopulation []) "judged whole, nothing withheld"

                    let disclosed = JudgedPopulation.disclose judged
                    Expect.equal disclosed.Stats expected.Stats "and the magnitudes ride"
                    Expect.isFalse disclosed.ValuesWithheld ""
                | other -> failtestf "expected two answers, got %A" other
        }

        test "a population larger than one read is not judged whole, so its values stay closed" {
            let registry, store, gate, _ = oracleSubstrate ()
            let scope = newScope ()

            let drafts =
                [ 1 .. PopulationQuery.MaxTopK + 1 ]
                |> List.map (fun i -> brandDraft (sprintf "b%04d" i) (Scalar(DecimalText.ofDecimal (decimal i))))

            match store.AssertBatch(TestScope.resolved scope, drafts) |> Async.RunSynchronously with
            | Ok _ -> ()
            | Error e -> failtestf "batch failed: %s" (FactStoreError.describe e)

            let el =
                (JsonDocument.Parse(
                    toolAnswer registry store gate scope """{"metric":"revenue","subject_hierarchy":"brand"}"""
                ))
                    .RootElement

            let population = el.GetProperty "population"

            Expect.equal (el.GetProperty("ranked").GetArrayLength()) 10 "the ranking is answered as asked"
            Expect.isTrue (el.GetProperty("truncated").GetBoolean()) ""
            Expect.isTrue (population.GetProperty("valueStatisticsWithheld").GetBoolean()) "but no magnitude rides"

            Expect.equal
                (population.GetProperty("valueStatisticsWithheldReason").GetString())
                PopulationDisclosure.MagnitudesNotJudgedReason
                "and the reason says the population could not be checked, not that it holds a withheld member"

            Expect.equal (el.GetProperty("withheldCountCovers").GetString()) "ranking" ""

            let refused =
                (JsonDocument.Parse(
                    toolAnswer
                        registry
                        store
                        gate
                        scope
                        """{"metric":"revenue","subject_hierarchy":"brand","value_at_least":500}"""
                ))
                    .RootElement

            Expect.stringContains
                (refused.GetProperty("error").GetString())
                "more than 1000 rankable members"
                "a threshold over it is refused"
        }
    ]

// ── Plan-node round-trip through the chain walk (560.D) ───────────

let chainTests =
    testList "Phase 560 plan in the provenance chain" [

        test "withPlans stitches each plan ahead of the chain, byte for byte the shape both chains carried" {
            let chain: ProvenanceChain = {
                Root = "msg-1"
                Nodes = [
                    {
                        Id = "msg-1"
                        Kind = ConversationMessage
                        Disclosure = None
                        Label = "message"
                    }
                ]
                Edges = [
                    {
                        From = "msg-1"
                        To = "f-0"
                        Kind = CitesFact
                    }
                ]
            }

            let plan (id: string) = {
                PlanId = id
                Question = "q " + id
                CompiledAt = DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc)
                Steps = []
                Refusal = None
            }

            let stitched = AnswerPlanProvenance.withPlans "msg-1" [ plan "p1"; plan "p2" ] chain

            Expect.equal
                stitched
                {
                    chain with
                        Nodes =
                            [
                                {
                                    Id = "p1"
                                    Kind = AnswerPlanNode
                                    Disclosure = None
                                    Label = "answer plan: q p1"
                                }
                                {
                                    Id = "p2"
                                    Kind = AnswerPlanNode
                                    Disclosure = None
                                    Label = "answer plan: q p2"
                                }
                            ]
                            @ chain.Nodes
                        Edges =
                            [
                                {
                                    From = "msg-1"
                                    To = "p1"
                                    Kind = PlannedBy
                                }
                                {
                                    From = "msg-1"
                                    To = "p2"
                                    Kind = PlannedBy
                                }
                            ]
                            @ chain.Edges
                }
                "plan nodes and their edges first, the chain's own after"

            Expect.equal (AnswerPlanProvenance.withPlans "msg-1" [] chain) chain "no plan, the chain unchanged"
        }

        testCaseAsync "a recorded plan round-trips through the Phase 524 chain walk as a typed plan node"
        <| async {
            let registry = Some(registryWith UntilSuperseded None)
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = BlobFactStore.create (InMemoryBlobStorage()) events
            let gate = FactDisclosureGate.create store events

            let planner =
                AnswerPlanner.create store gate registry events (compilerOf [ candidate "brand" [ "acme" ] "revenue" ])

            let scope = newScope ()

            // A fact evidenced by result res-1, derived from object obj-1,
            // with the lineage link recorded — the full 524 island set.
            let fact =
                assertFact store scope {
                    draft "revenue" [ "obj-1" ] (Scalar(DecimalText.ofDecimal 21800m)) with
                        Evidence = {
                            ResultRef = Some "res-1"
                            InputHashes = [ "obj-1" ]
                            TriggerRef = None
                        }
                }

            let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

            let! _ =
                lineage.Record(
                    scope,
                    {
                        LinkId = Guid.NewGuid()
                        FromObjectId = "obj-1"
                        ToObjectId = "res-1"
                        ModuleName = "analytics"
                        LinkType = Derived
                        Timestamp = DateTime.UtcNow
                    }
                )

            let graph =
                ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

            // Compile → record → walk.
            let! compiled = planner.Plan(TestScope.resolved scope, "user-1", "acme revenue in Q2?")
            Expect.equal (stepsOf compiled) [ UseFact fact.FactId ] "harness sanity: the plan cites the fact"

            do! planner.Record(TestScope.resolved scope, "msg-1", compiled)

            // The durable record rides the _facts audit trail.
            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            Expect.isSome
                (rows |> List.tryFind (fun e -> e.EventType = PlanEvents.RecordedType))
                "an AnswerPlanRecorded event joined the fact audit trail"

            // The typed plan round-trips from the record.
            let! recorded = AnswerPlanProvenance.recordedFor events scope "msg-1"

            Expect.equal
                (recorded |> List.map (fun p -> p.PlanId, p.Steps))
                [ compiled.PlanId, compiled.Steps ]
                "the recorded plan deserialises back to the same typed steps"

            // The chain walk surfaces the plan node + edges + upstream.
            let! chain = AnswerPlanProvenance.chainForMessage graph events (TestScope.resolved scope) "msg-1" 5

            let planNode = chain.Nodes |> List.tryFind (fun n -> n.Id = compiled.PlanId)

            match planNode with
            | Some node ->
                Expect.equal node.Kind AnswerPlanNode "the plan is a typed AnswerPlanNode"
                Expect.stringContains node.Label "acme revenue in Q2?" "the node labels the question"
            | None -> failtest "the plan node did not surface in the chain"

            let hasEdge f t k =
                chain.Edges |> List.exists (fun e -> e.From = f && e.To = t && e.Kind = k)

            Expect.equal chain.Root "msg-1" "rooted at the answer message"
            Expect.isTrue (hasEdge "msg-1" compiled.PlanId PlannedBy) "message --PlannedBy--> plan"
            Expect.isTrue (hasEdge compiled.PlanId fact.FactId CitesFact) "plan --CitesFact--> fact"
            Expect.isTrue (hasEdge "msg-1" fact.FactId CitesFact) "message --CitesFact--> fact (524 shape kept)"

            Expect.isTrue
                (chain.Nodes |> List.exists (fun n -> n.Id = "obj-1"))
                "the walk still reaches the originating data object"
        }

        testCaseAsync "with no recorded plan the chain is exactly the graph's own message chain (GP 11)"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore
            let graph = ProvenanceGraph.create lineage
            let scope = newScope ()

            let! composed = AnswerPlanProvenance.chainForMessage graph events (TestScope.resolved scope) "msg-1" 5
            let! plain = graph.GetChainForMessage(TestScope.resolved scope, "msg-1", [], 5)

            Expect.equal composed plain "no plan node, no extra edge — byte-identical chain"
        }

        testCaseAsync
            "a recorded UseAggregate round-trips the population query + gated digest, and cites its ranking in the chain"
        <| async {
            // 706.D — "how was this ranking produced?" must be answerable
            // from the record alone: the triple that ran, the direction,
            // the ceiling, the ids cited, what was withheld, and the
            // summary. And NOT the member list.
            let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

            let triple = {
                PopulationTriple.create "brand" "revenue" with
                    TopK = 2
                    ValueAtLeast = Some 50m
            }

            let planner, store, events =
                plannerCompiling registry (populationCompilerOf [ triple ]) utcNow

            let scope = newScope ()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            let gamma =
                assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))

            let! compiled = planner.Plan(TestScope.resolved scope, "user-1", "which brand has the highest revenue?")
            do! planner.Record(TestScope.resolved scope, "msg-agg", compiled)

            let! recorded = AnswerPlanProvenance.recordedFor events scope "msg-agg"

            match recorded |> List.map _.Steps with
            | [ [ { Step = UseAggregate aggregate } ] ] ->
                Expect.equal aggregate.Population triple "the population triple that ran, recorded verbatim"
                Expect.equal aggregate.Direction HighestFirst "the resolved direction survives the round-trip"
                Expect.equal aggregate.EffectiveTopK 2 "so does the ceiling that applied"

                Expect.equal
                    aggregate.Ranked
                    [ { Rank = 1; FactId = acme.FactId }; { Rank = 2; FactId = gamma.FactId } ]
                    "and the cited ranking"

                Expect.equal aggregate.Stats.SubjectCount 2 "the stats digest deserialises"
                Expect.equal aggregate.Stats.Mean (Some 200m) "decimals included"

                Expect.equal
                    (aggregate.Stats.MethodMix |> List.map fst)
                    [ "computed:rollup:1:p0" ]
                    "and the method mix — a list of tuples, which is where a wire format usually gives up"
            | other -> failtestf "expected one recorded UseAggregate step, got %A" other

            // The chain walk cites every ranked member.
            let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

            let graph =
                ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

            let! chain = AnswerPlanProvenance.chainForMessage graph events (TestScope.resolved scope) "msg-agg" 5

            let hasEdge f t k =
                chain.Edges |> List.exists (fun e -> e.From = f && e.To = t && e.Kind = k)

            Expect.isTrue (hasEdge "msg-agg" compiled.PlanId PlannedBy) "message --PlannedBy--> plan"
            Expect.isTrue (hasEdge compiled.PlanId acme.FactId CitesFact) "plan --CitesFact--> the top-ranked fact"
            Expect.isTrue (hasEdge compiled.PlanId gamma.FactId CitesFact) "plan --CitesFact--> the second-ranked fact"

            Expect.isTrue
                (chain.Nodes
                 |> List.exists (fun n -> n.Id = compiled.PlanId && n.Kind = AnswerPlanNode))
                "the ranking-backed plan is a typed plan node, exactly as a point plan is"
        }

        testCaseAsync "a plan recorded in one scope is unreachable from another (GP 4)"
        <| async {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, events =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

            let graph =
                ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

            let scopeA = newScope ()
            let scopeB = newScope ()

            let! compiled = planner.Plan(TestScope.resolved scopeA, "user-1", "acme revenue?")
            do! planner.Record(TestScope.resolved scopeA, "msg-1", compiled)

            let! foreign = AnswerPlanProvenance.chainForMessage graph events (TestScope.resolved scopeB) "msg-1" 5

            Expect.isFalse (foreign.Nodes |> List.exists (fun n -> n.Kind = AnswerPlanNode)) "no cross-scope plan node"
        }
    ]

// ── Compose registration + the 67b compiler (560.B wiring) ────────

/// A stub 67b provider: `SendStructuredMessage` returns the canned
/// content and records the system prompt it was handed.
type private StubStructuredProvider(content: string) =
    member val LastSystemPrompt: string option = None with get, set

    interface IAIProvider with
        member _.Capabilities = AIProviderCapabilities.unknown

        member _.SendMessage(_, _, _, _, _) = async { return Error(MalformedResponse "SendMessage is not used") }

        member this.SendStructuredMessage(_, _, systemPrompt, _, _) = async {
            this.LastSystemPrompt <- systemPrompt

            return
                Ok {
                    Content = content
                    ToolCalls = []
                    StopReason = StopReason.EndTurn
                    Usage = None
                }
        }

/// The composed fact tier the way a deployment builds it — the
/// `FactsCompose.withOptions` under the knob, over a substrate-seeded collection.
let private composedUnder
    (knob: FeatureMode)
    (registry: IMetricRegistry option)
    (provider: IAIProvider option)
    : ServerApp * ServiceProvider =
    let app =
        {
            ServerApp.empty with
                Config = {
                    ServerConfig.defaults with
                        Stores = {
                            ServerConfig.defaults.Stores with
                                FactStore = knob
                        }
                }
        }
        |> FactsCompose.withOptions FactsComposeOptions.defaults

    let services = ServiceCollection()

    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage()) |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    registry
    |> Option.iter (fun r -> services.AddSingleton<IMetricRegistry>(r) |> ignore)

    provider
    |> Option.iter (fun p -> services.AddSingleton<IAIProvider>(p) |> ignore)

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    app, services.BuildServiceProvider()

let composeTests =
    testList "Phase 560 compose registration" [

        test "FeatureMode.Enabled registers IAnswerPlanner on the same knob as the store" {
            let _, sp = composedUnder FeatureMode.Enabled None None

            Expect.isFalse (isNull (box (sp.GetService<IAnswerPlanner>()))) "the planner rides the one knob"
        }

        test "FeatureMode.Enabled registers IProvenanceGraph, so 'show the working' is one resolve" {
            let _, sp = composedUnder FeatureMode.Enabled None None

            Expect.isFalse
                (isNull (box (sp.GetService<IProvenanceGraph>())))
                "the graph rides the same knob — no consumer has to rebuild lineage + evidence by hand"
        }

        test "FeatureMode.Disabled registers no IProvenanceGraph (GP 13)" {
            let _, sp = composedUnder FeatureMode.Disabled None None

            Expect.isTrue
                (isNull (sp.GetService(typeof<IProvenanceGraph>)))
                "a deployment that never composed the fact tier pays nothing for the graph"
        }

        testCaseAsync "the composed IProvenanceGraph walks the composed fact store's evidence"
        <| async {
            // Assert on what only the EVIDENCE SOURCE can produce, not on
            // the root node. A `FactRef` walk always seeds its own root —
            // with `Disclosure = None` and no edges — so "a FactNode with
            // this id exists" passes even on a graph composed with no
            // fact source at all, and pins nothing. The annotated
            // disclosure and the `DerivedFrom` edge to the fact's input
            // hash come only from `IFactEvidenceSource.GetFact`, so they
            // are what actually distinguishes a correctly-wired
            // registration. (Confirmed by probe: the root-node form
            // passed with the source cut out; these two do not.)
            let _, sp = composedUnder FeatureMode.Enabled None None
            let scope = newScope ()
            let store = sp.GetRequiredService<IFactStore>()
            let graph = sp.GetRequiredService<IProvenanceGraph>()

            let stored =
                assertFact store scope (draft "revenue" [ "hash-a" ] (Scalar(DecimalText.ofDecimal 100m)))

            let! chain = graph.GetChain(TestScope.resolved scope, FactRef stored.FactId, Upstream, 3)

            let factNode =
                chain.Nodes |> List.tryFind (fun n -> n.Id = stored.FactId && n.Kind = FactNode)

            match factNode with
            | None -> failtest "the composed graph did not resolve the fact at all"
            | Some n ->
                Expect.equal
                    n.Disclosure
                    (Some "Surfaceable")
                    "the node carries the disclosure class — which only the composed evidence source supplies"

            Expect.isTrue
                (chain.Edges
                 |> List.exists (fun e -> e.From = stored.FactId && e.To = "hash-a" && e.Kind = DerivedFrom))
                "the walk reaches the fact's input hash — the evidence source is wired to the composed store"
        }

        test "FeatureMode.Disabled composes byte-identically: no planner registered, the app untouched (GP 11 / GP 13)" {
            let before = {
                ServerApp.empty with
                    Config = {
                        ServerConfig.defaults with
                            Stores = {
                                ServerConfig.defaults.Stores with
                                    FactStore = FeatureMode.Disabled
                            }
                    }
            }

            let after = (FactsCompose.withOptions FactsComposeOptions.defaults) before

            Expect.isTrue (obj.ReferenceEquals(before, after)) "withFactStore returns the app itself unchanged"

            let services = ServiceCollection()

            match ServerApp.serviceConfig after with
            | Some cfg -> cfg services |> ignore
            | None -> ()

            let sp = services.BuildServiceProvider()
            Expect.isTrue (isNull (sp.GetService(typeof<IAnswerPlanner>))) "no planner in a no-store composition"
        }

        testCaseAsync
            "with no IAIProvider composed the DI planner refuses questions with the typed missing-compiler reason"
        <| async {
            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) None

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved (newScope ()), "user-1", "acme revenue?")

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "no question compiler" "typed, names the missing substrate"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }

        testCaseAsync
            "a composed IAIProvider arms the 67b structured compiler: extraction parses and resolves end-to-end"
        <| async {
            let stub =
                StubStructuredProvider(
                    """{"triples":[{"subject_hierarchy":"brand","subject_path":["acme"],"metric":"revenue","period_label":"Q2-2026"}]}"""
                )

            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) (Some(stub :> IAIProvider))

            let scope = newScope ()
            let store = sp.GetRequiredService<IFactStore>()

            let fact =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved scope, "user-1", "what was acme revenue in Q2?")

            Expect.equal (stepsOf result) [ UseFact fact.FactId ] "compiled through 67b, resolved to the fact"

            Expect.equal
                (result.Steps |> List.map _.Candidate.PeriodLabel)
                [ Some "Q2-2026" ]
                "the compiler's period label is carried on the candidate"

            match stub.LastSystemPrompt with
            | Some prompt -> Expect.stringContains prompt "revenue" "the vocabulary prompt reached the provider"
            | None -> failtest "no system prompt reached the provider"
        }

        testCaseAsync "non-JSON structured output degrades to a typed refusal, never a throw"
        <| async {
            let stub = StubStructuredProvider "the revenue was probably fine"

            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) (Some(stub :> IAIProvider))

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved (newScope ()), "user-1", "acme revenue?")

            match result.Refusal with
            | Some(QuestionNotCompiled detail) -> Expect.stringContains detail "non-JSON" "the parse failure is named"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }
    ]

// ── Phase 706 — the 67b question compiler through compose ─────────

let populationComposeTests =
    testList "Phase 706 question compiler through compose" [

        testCaseAsync "a composed IAIProvider compiles a superlative question to a population, end to end"
        <| async {
            let stub =
                StubStructuredProvider(
                    """{"triples":[],"populations":[{"subject_hierarchy":"brand","metric":"revenue","ordering":"best_first","top_k":2}]}"""
                )

            let _, sp =
                composedUnder
                    FeatureMode.Enabled
                    (Some(registryDirected HigherIsBetter UntilSuperseded None))
                    (Some(stub :> IAIProvider))

            let scope = newScope ()
            let store = sp.GetRequiredService<IFactStore>()

            let acme =
                assertFact store scope (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))

            assertFact store scope (brandDraft "gamma" (Scalar(DecimalText.ofDecimal 100m)))
            |> ignore

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved scope, "user-1", "which brand has the highest revenue?")

            match result.Steps |> List.map _.Step with
            | [ UseAggregate aggregate ] ->
                Expect.equal aggregate.Population.Metric "revenue" "the compiled population triple reached the planner"
                Expect.equal aggregate.Population.TopK 2 "including its k"
                Expect.equal (aggregate.Ranked |> List.map _.FactId |> List.head) acme.FactId "and it resolved"
            | other -> failtestf "expected one UseAggregate, got %A" other

            match stub.LastSystemPrompt with
            | Some prompt ->
                Expect.stringContains
                    prompt
                    "POPULATION question"
                    "the compiler is told what a population triple is for"

                Expect.stringContains
                    prompt
                    "higher is better"
                    "and which way each metric's declared direction points — a registry fact, not a guess"
            | None -> failtest "no system prompt reached the provider"
        }

        testCaseAsync "a compiler that emits no 'populations' key compiles exactly as it did before (GP 11)"
        <| async {
            let stub =
                StubStructuredProvider(
                    """{"triples":[{"subject_hierarchy":"brand","subject_path":["acme"],"metric":"revenue"}]}"""
                )

            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) (Some(stub :> IAIProvider))

            let scope = newScope ()
            let store = sp.GetRequiredService<IFactStore>()

            let fact =
                assertFact store scope (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved scope, "user-1", "what was acme revenue?")

            Expect.equal (result.Steps |> List.map _.Step) [ UseFact fact.FactId ] "the pre-706 document still compiles"
        }

        testCaseAsync "a malformed 'populations' array is a typed refusal, never a partial salvage"
        <| async {
            let stub =
                StubStructuredProvider """{"triples":[],"populations":"the top ten brands"}"""

            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) (Some(stub :> IAIProvider))

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved (newScope ()), "user-1", "top brands?")

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "'populations' is not an array" "the shape violation is named"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }

        testCaseAsync "an empty compilation — neither triples nor populations — is the unanswerable-question refusal"
        <| async {
            let stub = StubStructuredProvider """{"triples":[],"populations":[]}"""

            let _, sp =
                composedUnder FeatureMode.Enabled (Some(registryWith UntilSuperseded None)) (Some(stub :> IAIProvider))

            let planner = sp.GetRequiredService<IAnswerPlanner>()
            let! result = planner.Plan(TestScope.resolved (newScope ()), "user-1", "what is the meaning of life?")

            match result.Refusal with
            | Some(QuestionNotCompiled detail) ->
                Expect.stringContains detail "no registered subject or metric" "the refusal names the gap"
            | other -> failtestf "expected QuestionNotCompiled, got %A" other
        }
    ]

// ── Phase 821 — the planner takes the typed scope ─────────────────
//
// Phase 797 made scope a value only the resolver can mint and moved every
// fact door onto it. The answer planner — the assembly point the 792
// ladder's residual described — still took a string. These cases pin the
// typed form end to end: the planner's store reads and gate checks go
// through the `ResolvedScope` members, a minted scope reads its own shard
// and the anonymous scope reads nothing else, and a source scan pins that
// no shipped code constructs a `DisclosedFact` whose `Scope` is anything
// but a `ResolvedScope`'s.

/// A store and gate over `inner` that record each read and check they
/// forward, unchanged.
let private recordingTier
    (inner: IFactStore)
    (innerGate: IFactDisclosureGate)
    : IFactStore * IFactDisclosureGate * System.Collections.Concurrent.ConcurrentQueue<string> =
    let calls = System.Collections.Concurrent.ConcurrentQueue<string>()
    let note (form: string) (name: string) = calls.Enqueue(name + "(" + form + ")")

    let store =
        { new IFactStore with
            member _.Assert(scope: ResolvedScope, d) = inner.Assert(scope, d)
            member _.AssertBatch(scope: ResolvedScope, ds) = inner.AssertBatch(scope, ds)

            member _.Get(scope: ResolvedScope, factId: string) =
                note "typed" "Get"
                inner.Get(scope, factId)

            member _.Query(scope: ResolvedScope, query) =
                note "typed" "Query"
                inner.Query(scope, query)

            member _.QueryWithCompetition(scope: ResolvedScope, query) =
                note "typed" "QueryWithCompetition"
                inner.QueryWithCompetition(scope, query)

            member _.QuerySupersessionChain(scope: ResolvedScope, factId: string) =
                note "typed" "QuerySupersessionChain"
                inner.QuerySupersessionChain(scope, factId)

            member _.QueryPopulation(scope: ResolvedScope, query) =
                note "typed" "QueryPopulation"
                inner.QueryPopulation(scope, query)
        }

    let gate =
        { new IFactDisclosureGate with
            member _.Check(scope: ResolvedScope, principal, surface, factIds) =
                note "typed" "Check"
                innerGate.Check(scope, principal, surface, factIds)
        }

    store, gate, calls

/// A planner over the recording tier, compiling one point candidate and
/// one population triple so both resolution paths run.
let private recordedPlanner () =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let registry = Some(registryDirected HigherIsBetter UntilSuperseded None)

    let inner =
        BlobFactStore.createWithRegistryAndClock (InMemoryBlobStorage()) events registry utcNow

    let store, gate, calls =
        recordingTier inner (FactDisclosureGate.create inner events)

    let compiler: QuestionCompiler =
        fun _ -> async {
            return
                Ok {
                    Triples = [ candidate "brand" [ "acme" ] "revenue" ]
                    Populations = [ PopulationTriple.create "brand" "revenue" ]
                }
        }

    AnswerPlanner.createCompilingWithClock store gate registry events compiler utcNow, inner, calls

let private repoRoot () =
    let assemblyDir =
        System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)

    System.IO.Path.GetFullPath(System.IO.Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

/// The sanctioned spelling of a `DisclosedFact`'s scope: a minted scope's
/// shard key, read through `ResolvedScope.scopeId`.
let private sanctionedScope =
    System.Text.RegularExpressions.Regex(@"^ResolvedScope\.scopeId\s+[A-Za-z_][A-Za-z0-9_']*$")

/// Pure classifier: every `Scope = <expr>` a source writes into a
/// `DisclosedFact` whose expression is not the sanctioned spelling.
///
/// Two shapes are recognised. (1) A record literal carrying the four
/// `DisclosedFact` fields — `FactId`, `Value`, `Verdict`, `Scope` — in any
/// file, whatever its annotation. (2) Any `Scope =` assignment in a file
/// that names `DisclosedFact` at all, which covers a copy-and-update
/// (`{ fact with Scope = … }`) the literal shape cannot see. Comment lines
/// are stripped first, so prose naming the field is not an offence.
let private disclosedScopeOffences (source: string) : string list =
    let code =
        source.Split('\n')
        |> Array.filter (fun line -> not (line.TrimStart().StartsWith "//"))
        |> String.concat "\n"

    let scopeAssignment =
        System.Text.RegularExpressions.Regex(@"\bScope\s*=\s*([^\n;}]+)")

    let assignmentsIn (text: string) =
        scopeAssignment.Matches text
        |> Seq.map (fun m -> m.Groups.[1].Value.Trim())
        |> List.ofSeq

    let literals =
        System.Text.RegularExpressions.Regex(@"\{[^{}]*\}").Matches code
        |> Seq.map _.Value
        |> Seq.filter (fun body ->
            [ @"\bFactId\s*="; @"\bValue\s*="; @"\bVerdict\s*="; @"\bScope\s*=" ]
            |> List.forall (fun field -> System.Text.RegularExpressions.Regex.IsMatch(body, field)))
        |> Seq.collect assignmentsIn
        |> List.ofSeq

    let named =
        if code.Contains "DisclosedFact" then
            assignmentsIn code
        else
            []

    literals @ named
    |> List.distinct
    |> List.filter (fun expr -> not (sanctionedScope.IsMatch expr))

/// The non-test F# sources under `src/` — every project but the test
/// projects, whose fixtures construct `DisclosedFact` from model values on
/// purpose (the differential host feeds the F* model's own strings).
let private shippedSources () : string list =
    let src = System.IO.Path.Combine(repoRoot (), "src")

    System.IO.Directory.EnumerateFiles(src, "*.fs", System.IO.SearchOption.AllDirectories)
    |> Seq.filter (fun path ->
        let rel = System.IO.Path.GetRelativePath(src, path).Replace('\\', '/')
        let project = rel.Split('/').[0]

        not (project.EndsWith ".Tests")
        && not (rel.Contains "/obj/")
        && not (rel.Contains "/bin/"))
    |> List.ofSeq

let typedScopeTests =
    testList "Phase 821 the planner takes the typed scope" [

        testCaseAsync "the typed Plan reads and gates through the ResolvedScope members only"
        <| async {
            let planner, inner, calls = recordedPlanner ()
            let scopeId = newScope ()

            assertFact inner scopeId (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            let! result = planner.Plan(TestScope.resolved scopeId, "user-1", "acme revenue, and who leads?")

            Expect.equal (List.length result.Steps) 2 "both the point and the population step resolved"

            let seen = List.ofSeq calls
            Expect.isNonEmpty seen "the probe saw the planner's reads"

            Expect.isEmpty
                (seen |> List.filter (fun c -> c.EndsWith "(string)"))
                "no read or check on the typed path lowered the scope to a string"

            for name in [ "Query"; "QueryPopulation"; "Check" ] do
                Expect.contains seen (name + "(typed)") (sprintf "%s went through the typed member" name)
        }

        // Phase 1157 retired the string scope form; the string Plan (PlanScope.Legacy) is gone.

        // Phase 1157 retired the string scope form; the minted/string Plan equivalence is gone.
        testCaseAsync "a minted scope plans from its own shard"
        <| async {
            let registry = Some(registryWith UntilSuperseded None)

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            let scopeId = newScope ()

            let fact =
                assertFact store scopeId (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))

            let! typed = planner.Plan(TestScope.resolved scopeId, "user-1", "acme revenue?")

            Expect.equal (stepsOf typed) [ UseFact fact.FactId ] "the minted scope reads its own shard"
        }

        testCaseAsync "the anonymous scope reads its own shard and never another"
        <| async {
            let registry = Some(registryWith UntilSuperseded (Some "rollup-op"))

            let planner, store, _ =
                plannerWith registry (compilerOf [ candidate "brand" [ "acme" ] "revenue" ]) utcNow

            assertFact store (newScope ()) (draft "revenue" [ "h1" ] (Scalar(DecimalText.ofDecimal 21800m)))
            |> ignore

            let! result = planner.Plan(ResolvedScope.anonymous, "user-1", "acme revenue?")

            Expect.equal
                (stepsOf result)
                [ ComputeFact "rollup-op" ]
                "a fact in a resolved shard is a miss to the anonymous scope"
        }

        testCaseAsync "the clause planner's typed twin reaches the planner's typed form"
        <| async {
            let planner, inner, calls = recordedPlanner ()
            let scopeId = newScope ()

            assertFact inner scopeId (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            let feeder = AnswerPlanClausePlanner.create planner :> IFactClausePlanner
            let! planned = feeder.PlanClauses(TestScope.resolved scopeId, "user-1", "acme revenue?")

            Expect.isFalse (PlannedFactClauses.isEmpty planned) "the point fact is pushable"

            Expect.isEmpty
                (List.ofSeq calls |> List.filter (fun c -> c.EndsWith "(string)"))
                "the twin never lowered the scope"
        }

        test "the DisclosedFact scope classifier fires on every unsanctioned spelling (go-red)" {
            let planted =
                String.concat "\n" [
                    "let a = { FactId = f; Value = v; Verdict = FactDisclosable; Scope = \"team-x\" }"
                    "let b : DisclosedFact = {"
                    "    FactId = f"
                    "    Value = v"
                    "    Verdict = verdict"
                    "    Scope = ctx.Access.UserId"
                    "}"
                    "let c = { fact with Scope = principal }"
                ]

            Expect.equal
                (disclosedScopeOffences planted |> List.sort)
                ([ "\"team-x\""; "ctx.Access.UserId"; "principal" ] |> List.sort)
                "a literal string, a derived identity and a copy-and-update are each caught"
        }

        test "the classifier is quiet on the sanctioned spelling and on comments" {
            let clean =
                String.concat "\n" [
                    "// a DisclosedFact's Scope = whatever, in prose"
                    "let d : DisclosedFact = {"
                    "    FactId = factId"
                    "    Value = value"
                    "    Verdict = verdict"
                    "    Scope = ResolvedScope.scopeId scope"
                    "}"
                ]

            Expect.isEmpty (disclosedScopeOffences clean) "the minted scope's shard key is the one spelling"
        }

        test "no shipped source writes a DisclosedFact's Scope from anything but a ResolvedScope" {
            let sources = shippedSources ()
            Expect.isNonEmpty sources "the scan found the shipped sources"

            let offending =
                sources
                |> List.choose (fun path ->
                    match disclosedScopeOffences (System.IO.File.ReadAllText path) with
                    | [] -> None
                    | found -> Some(sprintf "%s: %s" path (String.concat ", " found)))

            Expect.isEmpty offending "every DisclosedFact scope in shipped code is a minted scope's"

            // Not vacuous: the scan must SEE the one sanctioned construction.
            // If `ModelInput.disclose` moved or changed spelling, a scan that
            // found nothing would pass on a tree it no longer understands.
            let sanctioned =
                sources
                |> List.filter (fun path ->
                    let source = System.IO.File.ReadAllText path

                    source.Contains "DisclosedFact"
                    && source.Contains "Scope = ResolvedScope.scopeId scope")

            Expect.equal
                (sanctioned |> List.map System.IO.Path.GetFileName)
                [ "ModelInput.fs" ]
                "the one assembly site is ModelInput.disclose"
        }

        test "the prompt path hands the clause planner the request's minted scope" {
            let source =
                System.IO.File.ReadAllText(
                    System.IO.Path.Combine(repoRoot (), "src", "ToolUp.RAG.Server", "Server", "RAGPromptBuilder.fs")
                )

            Expect.stringContains
                source
                "planner.PlanClauses(ctx.Scope, ctx.Access.UserId, query)"
                "the planner call takes the minted scope"

            Expect.isFalse (source.Contains "factScopeId") "the builder derives no fact scope of its own"
        }

        test "ModelInput.disclose writes the minted scope's shard key" {
            let fact =
                ToolUp.AI.ModelInput.disclose (TestScope.resolved "team-q") "f1" "£1" FactDisclosable

            Expect.equal fact.Scope "team-q" "the scope is the resolver's"

            Expect.equal
                (ToolUp.AI.ModelInput.disclose ResolvedScope.anonymous "f1" "£1" FactDisclosable).Scope
                ResolvedScope.AnonymousScopeId
                "the anonymous scope is its own shard key"
        }
    ]

// ─── The clause planner's retention is bounded and never wipes ──────
//
// Retention drained FIFO and, when a concurrent add left the queue empty
// with the dictionary over its bound, cleared every retained plan: the
// in-flight answers' `RecordPlanned` then returned `false` and their
// provenance silently lacked the plan node. Under a concurrent burst the
// bound must hold EXACTLY — the newest `retention` plans retained and each
// one recordable — never fewer.

/// A planner that hands back `template` under a fresh plan id per call.
let private freshPlans (template: AnswerPlan) (recorded: System.Collections.Concurrent.ConcurrentBag<string>) =
    let fresh () = {
        template with
            PlanId = "plan-" + Guid.NewGuid().ToString "N"
    }

    { new IAnswerPlanner with
        member _.Plan(_: ResolvedScope, _: string, _: string) = async { return fresh () }

        member _.Record(_, _, plan) = async { recorded.Add plan.PlanId }
    }

let retentionTests =
    testList "clause-planner retention" [

        testCaseAsync "a concurrent burst leaves exactly the bound retained, and every retained plan records"
        <| async {
            let planner, inner, _ = recordedPlanner ()
            let scopeId = newScope ()

            assertFact inner scopeId (brandDraft "acme" (Scalar(DecimalText.ofDecimal 300m)))
            |> ignore

            let! template = planner.Plan(TestScope.resolved scopeId, "user-1", "acme revenue?")
            let recorded = System.Collections.Concurrent.ConcurrentBag<string>()
            let bound = 4

            for round in 1..200 do
                let feeder =
                    AnswerPlanClausePlanner.createWithRetention (freshPlans template recorded) bound

                let clauses = feeder :> IFactClausePlanner

                let! planned =
                    [
                        for _ in 1..32 -> clauses.PlanClauses(TestScope.resolved scopeId, "user-1", "acme revenue?")
                    ]
                    |> Async.Parallel

                let retained =
                    planned
                    |> Array.filter (fun p -> (feeder.TryPlan p.PlanId).IsSome)
                    |> Array.map _.PlanId

                Expect.equal
                    retained.Length
                    bound
                    (sprintf "round %d: the bound holds exactly — no plan is wiped below it" round)

                for planId in retained do
                    let! ok =
                        (feeder :> IPlannedAnswerRecorder)
                            .RecordPlanned(TestScope.resolved scopeId, "msg-" + planId, planId)

                    Expect.isTrue ok (sprintf "round %d: a retained plan records" round)
        }
    ]

let tests =
    testList "Phase 560 grounded answer planner" [
        compilerTests
        resolutionTests
        disclosureTests
        populationCompilerTests
        populationResolutionTests
        populationDisclosureTests
        populationOracleTests
        chainTests
        composeTests
        populationComposeTests
        typedScopeTests
        retentionTests
    ]