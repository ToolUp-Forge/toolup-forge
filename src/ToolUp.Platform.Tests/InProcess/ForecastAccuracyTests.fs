// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ForecastAccuracyTests

open System
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── Forecasts kept as facts, and forecast accuracy as a query ──────
//
// Off by default: the forecast tool takes no `assert`, and nothing is kept.
// On: a forecast is asserted as Computed facts of the series' metric, one per
// period ahead, each a forecast because its period lies beyond its as-of; a
// period that has ended is refused; a later fit never reads one as history.
// Accuracy pairs each forecast fact with the actual that landed for its
// period, never interpolates one that has not, and follows a revised actual
// to the head of its lineage. The store runs on a test clock, so a period
// can pass between a forecast and its actual.

let private trend: ForecastDeclaration = {
    Name = "weekly-trend"
    Version = 1
    Method = ForecastMethod.LinearTrend
    Metrics = [ "revenue" ]
    Period = ForecastPeriod.IsoWeek
    MinimumHistory = 4
    MaximumHorizon = 4
    MaximumHorizonFraction = 0.5m
    StructuralBreaks = []
    ErrorMeasure = ForecastErrorMeasure.Mae
    Label = "Forecast"
    Rounding = {
        Places = 0
        Mode = CalculationRoundingMode.HalfEven
    }
    Format = CalculationFormat.Number
    Events = []
    IntervalLevel = None
}

let private forecasts =
    match NarrativeForecasts.declare [ trend ] with
    | Ok declared -> declared
    | Error refusals -> failtestf "the declaration must be accepted: %A" refusals

let private week (label: string) : int64 =
    ForecastPeriodIndex.tryParse ForecastPeriod.IsoWeek label
    |> Option.defaultWith (fun () -> failtestf "'%s' is not a week" label)

let private weekPeriod (index: int64) : TemporalExtent =
    KernelFixtures.period
        (ForecastPeriodIndex.start ForecastPeriod.IsoWeek index)
        (ForecastPeriodIndex.start ForecastPeriod.IsoWeek (index + 1L))
        (Some(ForecastPeriodIndex.label ForecastPeriod.IsoWeek index))

let private acme: ForecastSeries = {
    Metric = "revenue"
    Subject = {
        Hierarchy = "brand"
        Path = [ "acme" ]
    }
}

let private actual (label: string) (value: decimal) (method: MethodRef) (disclosure: Disclosure) : FactDraft = {
    Subject = acme.Subject
    Metric = MetricRef "revenue"
    Value = KernelFixtures.scalar value
    Period = weekPeriod (week label)
    Method = method
    Evidence = {
        ResultRef = None
        InputHashes = []
        TriggerRef = None
    }
    Confidence = None
    Disclosure = disclosure
}

type private Fixture = {
    Store: IFactStore
    Disclosure: IFactDisclosureGate
    Scope: ResolvedScope
    Clock: DateTime ref
} with

    member f.Now
        with get () = f.Clock.Value
        and set (t: DateTime) = f.Clock.Value <- t

/// 2026-W05 starts on Monday 2026-01-26.
let private mondayOfW05 = DateTime(2026, 1, 26, 9, 0, 0, DateTimeKind.Utc)

/// A store on a test clock, set to the Monday of W05.
let private fixture () : Fixture =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let clock = ref mondayOfW05

    let store =
        BlobFactStore(InMemoryBlobStorage(), events, None, (fun () -> clock.Value)) :> IFactStore

    {
        Store = store
        Disclosure = FactDisclosureGate.create store events
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString "N")
        Clock = clock
    }

let private assertFact (f: Fixture) (d: FactDraft) : Fact =
    match f.Store.Assert(f.Scope, d) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private analyst = HumanAsserted "analyst"

let private history (f: Fixture) : Fact list = [
    for label, value in [ "2026-W01", 10m; "2026-W02", 13m; "2026-W03", 13m; "2026-W04", 17m ] ->
        assertFact f (actual label value analyst Surfaceable)
]

let private request (asserting: bool option) : string =
    JsonSerializer.Serialize(
        match asserting with
        | Some a ->
            box {|
                forecast = "weekly-trend"
                metric = "revenue"
                subject_hierarchy = "brand"
                subject_path = "acme"
                from = "2026-W01"
                ``to`` = "2026-W04"
                horizon = 2
                ``assert`` = a
            |}
        | None ->
            box {|
                forecast = "weekly-trend"
                metric = "revenue"
                subject_hierarchy = "brand"
                subject_path = "acme"
                from = "2026-W01"
                ``to`` = "2026-W04"
                horizon = 2
            |}
    )

let private parse (json: string) =
    JsonDocument.Parse(json).RootElement.Clone()

let private keep (f: Fixture) (asserting: bool option) : JsonElement =
    ForecastFacts.executeWith
        (fun () -> f.Now)
        forecasts
        f.Store
        f.Disclosure
        None
        f.Scope
        "analyst"
        (request asserting)
    |> Async.RunSynchronously
    |> parse

let private plain (f: Fixture) (asserting: bool option) : JsonElement =
    NarrativeForecasts.executeWith forecasts f.Store f.Disclosure None f.Scope "analyst" (request asserting)
    |> Async.RunSynchronously
    |> parse

let private errorOf (root: JsonElement) : string option =
    match root.TryGetProperty "error" with
    | true, e -> Some(e.GetString())
    | _ -> None

/// Every revenue fact the store holds, superseded ones included.
let private stored (f: Fixture) : Fact list =
    match
        f.Store.Query(
            f.Scope,
            {
                FactQuery.all with
                    Metric = Some(MetricRef "revenue")
                    IncludeSuperseded = true
            }
        )
        |> Async.RunSynchronously
    with
    | Ok facts -> facts
    | Error e -> failtestf "query failed: %s" (FactStoreError.describe e)

let private forecastFactsIn (f: Fixture) =
    stored f
    |> List.filter (fun fact -> ForecastFacts.identityOf fact.Method |> Option.isSome)

let private accuracyOf (f: Fixture) (actualMethod: MethodRef option) : ForecastAccuracyReport =
    match
        ForecastAccuracy.query forecasts f.Store f.Disclosure f.Scope "analyst" FactToolResult {
            Forecast = "weekly-trend"
            Series = acme
            AsOfFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            AsOfTo = DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)
            ActualMethod = actualMethod
        }
        |> Async.RunSynchronously
    with
    | Ok report -> report
    | Error refusal -> failtestf "the accuracy query must answer: %s" (ForecastRefusal.describe refusal)

let private names (app: ServerApp) =
    app.AITools |> List.map (fun (d, _) -> d)

let private forecastTool (app: ServerApp) =
    names app
    |> List.tryFind (fun d -> d.Name = DeclaredForecast.ToolName)
    |> Option.defaultWith (fun () -> failtest "the forecast tool must be declared")

let optInTests =
    testList "the opt-in" [

        test "off by default: the tool takes no assert, declares no write, and keeps nothing" {
            let app =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                        NarrativeForecasts = Some forecasts
                }

            let tool = forecastTool app

            Expect.isFalse (tool.Parameters |> List.exists (fun p -> p.Name = ForecastFacts.AssertArgument)) "no assert"

            Expect.equal
                tool.Effects
                (ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts ])
                "a read and a computation only"

            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0

            let refused = plain f (Some true) |> errorOf

            Expect.equal
                refused
                (Some "the forecast tool takes no assert; it reads the series itself and takes no numbers")
                "assert is not an argument here"

            Expect.isNone (plain f None |> errorOf) "the forecast is still computed"
            Expect.isEmpty (forecastFactsIn f) "nothing asserted"
        }

        test "on: the tool takes assert and declares its write beside its read" {
            let app =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                        NarrativeForecasts = Some forecasts
                        ForecastFacts = true
                }

            let tool = forecastTool app

            Expect.isTrue (tool.Parameters |> List.exists (fun p -> p.Name = ForecastFacts.AssertArgument)) "assert"

            Expect.equal
                tool.Effects
                (ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ])
                "the write is declared beside the read and the computation"
        }

        test "on without forecasts is refused, naming the field" {
            let refusals =
                FactsComposeOptions.refusals {
                    FactsComposeOptions.defaults with
                        ForecastFacts = true
                }

            Expect.exists
                refusals
                (function
                | CompositionRefusal.MissingDependency("FactsComposeOptions.ForecastFacts", "NarrativeForecasts", _) ->
                    true
                | _ -> false)
                "ForecastFacts needs NarrativeForecasts"
        }
    ]

let assertionTests =
    testList "asserting a forecast" [

        test "asserted forecasts are Computed facts of the series, forecasts by their own timestamps" {
            let f = fixture ()
            let inputs = history f
            f.Now <- f.Now.AddHours 1.0

            let root = keep f (Some true)
            Expect.isNone (errorOf root) "asserted"

            let asserted = root.GetProperty "asserted"
            Expect.equal (asserted.GetProperty("facts").GetArrayLength()) 2 "one fact per period ahead"
            Expect.equal (asserted.GetProperty("newFacts").GetInt32()) 2 "both new"

            let kept = forecastFactsIn f |> List.sortBy _.Period.From

            Expect.equal
                (kept
                 |> List.map (fun fact -> ForecastPeriodIndex.ofExtent ForecastPeriod.IsoWeek fact.Period))
                [ Some(week "2026-W05"); Some(week "2026-W06") ]
                "the two weeks ahead"

            // The worked trend over 10, 13, 13, 17: 18.5 and 20.6, rounded half-even.
            Expect.equal
                (kept |> List.map _.Value)
                [ KernelFixtures.scalar 18m; KernelFixtures.scalar 21m ]
                "the points"

            Expect.isTrue
                (kept |> List.forall ForecastFacts.isForecast)
                "each a forecast: its period lies beyond its as-of"

            Expect.isFalse (inputs |> List.exists ForecastFacts.isForecast) "the history is not"

            for fact in kept do
                Expect.equal (ForecastFacts.identityOf fact.Method) (Some "weekly-trend@1") "declaration@version"

                match fact.Method with
                | Computed(_, _, parameters) ->
                    Expect.stringContains parameters "asOf=20260126T090000.0000000Z" "the history's as-of"
                    Expect.stringContains parameters "history=2026-W01..2026-W04" "and its range"
                | other -> failtestf "a Computed method, got %A" other

                Expect.equal
                    fact.Evidence.InputHashes
                    (inputs |> List.map (_.FactId >> FactInput.ofFactId))
                    "the history facts are its inputs"

                Expect.stringStarts (fact.Evidence.ResultRef |> Option.defaultValue "") "fcst:" "the reference"
                Expect.isNone fact.Confidence "no interval declared, none kept"

            let again = keep f (Some true)

            Expect.equal
                (again.GetProperty("asserted").GetProperty("unchanged").GetInt32())
                2
                "re-asserting is idempotent"

            Expect.isNone (keep f None |> errorOf) "the same fit computes again"
        }

        test "a later fit never reads a kept forecast as history, nor fills a gap with one" {
            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keep f (Some true) |> ignore
            f.Now <- mondayOfW05.AddDays 7.0
            assertFact f (actual "2026-W05" 20m analyst Surfaceable) |> ignore

            let fit (from: string) (until: string) =
                NarrativeForecasts.compute
                    forecasts
                    f.Store
                    f.Disclosure
                    None
                    f.Scope
                    "analyst"
                    "weekly-trend"
                    acme
                    from
                    until
                    1
                |> Async.RunSynchronously

            match fit "2026-W02" "2026-W05" with
            | Ok record -> Expect.hasLength record.Inputs 4 "W05 reads its actual alone, not its forecast beside it"
            | Error refusal -> failtestf "the fit must compute, got %s" (ForecastRefusal.describe refusal)

            Expect.equal
                (fit "2026-W03" "2026-W06")
                (Error(GapInHistory("weekly-trend", "2026-W06")))
                "W06 holds only a forecast: a gap"
        }

        test "a period ahead that has already ended is refused, and nothing is kept" {
            let f = fixture ()
            history f |> ignore
            // The Monday of W06: W05 has ended.
            f.Now <- mondayOfW05.AddDays 7.0

            let refused = keep f (Some true) |> errorOf
            Expect.isSome refused "refused"
            Expect.stringContains refused.Value "2026-W05 has ended" "naming the period"
            Expect.isEmpty (forecastFactsIn f) "nothing asserted"
        }

        test "an interval is kept as the fact's confidence and read back" {
            let point = {
                Period = weekPeriod (week "2026-W05")
                Value = 18m
                Interval = Some(0.8m, 15m, 21m)
            }

            let draft =
                ForecastFacts.drafts
                    acme
                    (ForecastFacts.methodOf "weekly-trend@1" (Instant.ofDateTime mondayOfW05) "2026-W01..2026-W04")
                    [ "fact-1" ]
                    "fcst:x"
                    None
                    [ point ]
                |> List.exactlyOne

            Expect.equal draft.Confidence.Value.Value (DecimalText.ofDecimal 0.8m) "the level"

            let f = fixture ()
            let fact = assertFact f draft
            Expect.equal (ForecastFacts.intervalOf fact) (Some(15m, 21m)) "the bounds, in the metric's units"
        }
    ]

let accuracyTests =
    testList "accuracy" [

        test "an actual that has not landed is awaited, never interpolated" {
            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keep f (Some true) |> ignore

            let report = accuracyOf f None

            Expect.equal
                (report.Pairs |> List.map _.Actual)
                [ ForecastActual.Awaiting; ForecastActual.Awaiting ]
                "both awaited"

            Expect.equal report.Error None "no error to state"
            Expect.equal report.Paired 0 "nothing paired"
        }

        test "the actual that lands for a period is paired with its forecast; a revision moves the accuracy to the head" {
            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keep f (Some true) |> ignore

            // W05 ends; its actual lands.
            f.Now <- mondayOfW05.AddDays 7.0
            let landed = assertFact f (actual "2026-W05" 20m analyst Surfaceable)

            let report = accuracyOf f None

            Expect.equal
                (report.Pairs |> List.map (fun p -> p.Period, p.Forecast, p.Actual))
                [
                    "2026-W05", Some 18m, ForecastActual.Landed(landed.FactId, 20m, 2m, None)
                    "2026-W06", Some 21m, ForecastActual.Awaiting
                ]
                "W05 against its actual, W06 still awaited"

            Expect.equal report.Error (Some 2m) "MAE over the landed"
            Expect.equal report.Rendering (Some "MAE 2 over 1 periods") "as stated"

            // The actual is revised: the analyst's new value supersedes.
            f.Now <- f.Now.AddHours 1.0
            let revised = assertFact f (actual "2026-W05" 17m analyst Surfaceable)
            Expect.equal revised.Supersedes (Some landed.FactId) "a revision of the same lineage"

            let after = accuracyOf f None

            Expect.equal
                (after.Pairs |> List.head |> _.Actual)
                (ForecastActual.Landed(revised.FactId, 17m, 1m, None))
                "the accuracy follows the head"

            Expect.equal after.Error (Some 1m) "and so does the mean"
        }

        test "two competing actuals are named, and naming a method picks one" {
            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keep f (Some true) |> ignore
            f.Now <- mondayOfW05.AddDays 7.0
            let first = assertFact f (actual "2026-W05" 20m analyst Surfaceable)

            let second =
                assertFact f (actual "2026-W05" 19m (HumanAsserted "finance") Surfaceable)

            Expect.equal
                (accuracyOf f None).Pairs.Head.Actual
                (ForecastActual.Contested(List.sort [ first.FactId; second.FactId ]))
                "contested, never averaged"

            Expect.equal
                (accuracyOf f (Some(HumanAsserted "finance"))).Pairs.Head.Actual
                (ForecastActual.Landed(second.FactId, 19m, 1m, None))
                "the named method's actual"
        }

        test "an actual the caller may not see is withheld and not scored" {
            let f = fixture ()
            history f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keep f (Some true) |> ignore
            f.Now <- mondayOfW05.AddDays 7.0
            let hidden = assertFact f (actual "2026-W05" 20m analyst Internal)

            match (accuracyOf f None).Pairs.Head.Actual with
            | ForecastActual.Withheld(id, _) -> Expect.equal id hidden.FactId "named by id, never by value"
            | other -> failtestf "withheld, got %A" other
        }

        test "an interval kept on a forecast fact says whether the actual fell inside it" {
            let f = fixture ()
            let inputs = history f

            let method =
                ForecastFacts.methodOf "weekly-trend@1" (Instant.ofDateTime mondayOfW05) "2026-W01..2026-W04"

            ForecastFacts.drafts acme method (inputs |> List.map _.FactId) "fcst:x" None [
                {
                    Period = weekPeriod (week "2026-W05")
                    Value = 18m
                    Interval = Some(0.8m, 16m, 19m)
                }
            ]
            |> List.iter (assertFact f >> ignore)

            f.Now <- mondayOfW05.AddDays 7.0
            assertFact f (actual "2026-W05" 20m analyst Surfaceable) |> ignore

            match (accuracyOf f None).Pairs.Head.Actual with
            | ForecastActual.Landed(_, _, _, within) -> Expect.equal within (Some false) "20 is outside 16 to 19"
            | other -> failtestf "landed, got %A" other
        }

        test "an undeclared forecast and an empty as-of range are refused by name" {
            let f = fixture ()

            let ask name (from: DateTime) (until: DateTime) =
                ForecastAccuracy.query forecasts f.Store f.Disclosure f.Scope "analyst" FactToolResult {
                    Forecast = name
                    Series = acme
                    AsOfFrom = from
                    AsOfTo = until
                    ActualMethod = None
                }
                |> Async.RunSynchronously

            Expect.equal
                (ask "monthly" mondayOfW05 (mondayOfW05.AddDays 1.0))
                (Error(UndeclaredForecast("monthly", [ "weekly-trend" ])))
                "undeclared"

            Expect.equal
                (ask "weekly-trend" mondayOfW05 mondayOfW05)
                (Error(MalformedRequest "the as-of range ends before it starts"))
                "empty range"
        }
    ]

// ── A forecast summed from daily facts ────────────────────────────

/// Revenue adds up.
let private rollUps: Grounding.IMetricRegistry =
    Grounding.MetricRegistry.build [
        {
            Module = "TestModule"
            Definition = {
                KernelFixtures.metric "revenue" "revenue" "GBP" "currency" "N0" with
                    RollUp = Some(Additive(DecimalText.ofDecimal 1m))
            }
        }
    ] []

/// The index of 2026-W01's Monday, 2025-12-29.
let private firstDay =
    ForecastPeriodIndex.tryParse ForecastPeriod.Day "2025-12-29"
    |> Option.defaultWith (fun () -> failtest "a day")

let private daily (f: Fixture) (k: int) (value: decimal) : Fact =
    assertFact f {
        actual "2026-W01" value analyst Surfaceable with
            Period =
                KernelFixtures.period
                    (ForecastPeriodIndex.start ForecastPeriod.Day (firstDay + int64 k))
                    (ForecastPeriodIndex.start ForecastPeriod.Day (firstDay + int64 k + 1L))
                    None
    }

/// The days of 2026-W01 to W04, whose weeks sum to 10, 13, 13 and 17.
let private dailyHistory (f: Fixture) : Fact list =
    [
        [ 1; 1; 1; 1; 2; 2; 2 ]
        [ 1; 2; 2; 2; 2; 2; 2 ]
        [ 1; 2; 2; 2; 2; 2; 2 ]
        [ 2; 2; 2; 2; 3; 3; 3 ]
    ]
    |> List.concat
    |> List.mapi (fun k v -> daily f k (decimal v))

let private keepOver (f: Fixture) : JsonElement =
    ForecastFacts.executeWith
        (fun () -> f.Now)
        forecasts
        f.Store
        f.Disclosure
        (Some rollUps)
        f.Scope
        "analyst"
        (request (Some true))
    |> Async.RunSynchronously
    |> parse

let rollUpTests =
    testList "a forecast summed from a finer grain" [

        test "a kept forecast names the grain it was summed from and every fact summed" {
            let f = fixture ()
            let days = dailyHistory f
            f.Now <- f.Now.AddHours 1.0

            let root = keepOver f
            Expect.isNone (errorOf root) "asserted"

            let kept = forecastFactsIn f |> List.sortBy _.Period.From

            Expect.equal
                (kept |> List.map _.Value)
                [ KernelFixtures.scalar 18m; KernelFixtures.scalar 21m ]
                "the points"

            for fact in kept do
                match fact.Method with
                | Computed(_, _, parameters) ->
                    Expect.stringContains parameters "history=2026-W01..2026-W04" "its weeks"
                    Expect.stringContains parameters ";source=day" "the grain its history was summed from"
                | other -> failtestf "a Computed method, got %A" other

                Expect.equal
                    fact.Evidence.InputHashes
                    (days |> List.map (_.FactId >> FactInput.ofFactId))
                    "every day summed is an input"
        }

        test "the accuracy reads the actual summed the same way: a week lands only when all its days have" {
            let f = fixture ()
            dailyHistory f |> ignore
            f.Now <- f.Now.AddHours 1.0
            keepOver f |> ignore

            // W05 ends with five of its days published.
            f.Now <- mondayOfW05.AddDays 7.0
            let w05 = [ for k in 28..32 -> daily f k 3m ]

            Expect.equal
                (accuracyOf f None |> _.Pairs |> List.map _.Actual)
                [ ForecastActual.Awaiting; ForecastActual.Awaiting ]
                "an incomplete week is awaited, never a partial sum"

            let rest = [ daily f 33 2m; daily f 34 3m ]
            let report = accuracyOf f None

            Expect.equal
                (report.Pairs |> List.map (fun p -> p.Period, p.Forecast, p.Actual))
                [
                    "2026-W05",
                    Some 18m,
                    ForecastActual.Landed(w05 @ rest |> List.map _.FactId |> String.concat "+", 20m, 2m, None)
                    "2026-W06", Some 21m, ForecastActual.Awaiting
                ]
                "W05's seven days, summed, against its forecast"

            Expect.equal report.Error (Some 2m) "MAE over the landed"
        }
    ]

let tests =
    testList "forecast facts and forecast accuracy" [ optInTests; assertionTests; accuracyTests; rollUpTests ]