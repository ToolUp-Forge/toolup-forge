// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.NarrativeForecastTests

open System
open System.Text.Json
open Expecto
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Narrative
open ToolUp.Platform.Secrets
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

// ─── Declared narrative forecasts ───────────────────────────
//
// A grounded report states a forecast only as a `fcst:` reference the server
// fitted by a declared method, and the gate admits it only after fitting the
// same figure again on its own, stated with its label word, its period and
// its backtest error. Covered here: the declarations and their refusals; the
// closed form and the backtest worked by hand; the two evaluations held equal
// over a generated corpus (flat, rising, single-point, tied, huge-magnitude
// series); the tool and the gate over a real fact store; every refusal by
// name; the published-surface rule; the signed forecast admission and its
// tamper check; the run's instruction; and a deployment with no declarations
// seeing no change. And the fitted methods over declared calendar features:
// their refusals, a 53-week year, a moveable event, the interval at a
// published surface, and the gate's re-fit equal to the tool's bytes.

// ── Declarations ──────────────────────────────────────────────────

let private trend: ForecastDeclaration = {
    Name = "weekly-trend"
    Version = 1
    Method = ForecastMethod.LinearTrend
    Metrics = [ "revenue" ]
    Period = ForecastPeriod.IsoWeek
    MinimumHistory = 4
    MaximumHorizon = 4
    MaximumHorizonFraction = 0.5m
    StructuralBreaks = [ "2025-W40" ]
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

let private declared (declarations: ForecastDeclaration list) : NarrativeForecasts =
    match NarrativeForecasts.declare declarations with
    | Ok forecasts -> forecasts
    | Error refusals -> failtestf "the declarations must be accepted: %A" refusals

let private forecasts = declared [ trend ]

let declarationTests =
    testList "declarations" [

        test "a malformed declaration is refused naming each problem" {
            let bad = {
                trend with
                    Name = "bad name"
                    Version = 0
                    Metrics = []
                    MinimumHistory = 2
                    MaximumHorizon = 0
                    MaximumHorizonFraction = 1.5m
                    StructuralBreaks = [ "2026-08" ]
                    Label = "Forecast 2"
                    Rounding = { trend.Rounding with Places = 11 }
                    Format = CalculationFormat.Currency "POUND"
            }

            match NarrativeForecasts.declare [ bad; trend; trend ] with
            | Ok _ -> failtest "malformed declarations must be refused"
            | Error refusals ->
                let text = String.concat "\n" refusals

                for expected in
                    [
                        "forecast name 'bad name' must be letters, digits, '-' and '_'"
                        "has version 0; a version is 1 or more"
                        "must name at least one metric"
                        "needs 2 periods of history; a minimum history is 3 to 366"
                        "reaches 0 periods ahead; a horizon is 1 or more"
                        "the fraction is above 0 and at most 1"
                        "declares a break at '2026-08', which is not a period of its grain"
                        "has label 'Forecast 2'; a label is letters and spaces"
                        "rounds to 11 places; places are 0 to 10"
                        "names currency 'POUND', which is not an ISO 4217 code"
                        "forecast 'weekly-trend' is declared more than once"
                    ] do
                    Expect.stringContains text expected (sprintf "names: %s" expected)
        }

        test "no declaration, no tool; declarations give the run exactly the forecast tool" {
            Expect.isEmpty (NarrativeForecasts.tools NarrativeForecasts.empty) "empty: no tool (GP 13)"
            Expect.isEmpty (NarrativeForecasts.tools (declared [])) "an empty list is the same"

            Expect.equal
                (NarrativeForecasts.tools forecasts |> List.map (fun (d, _) -> d.Name))
                [ DeclaredForecast.ToolName ]
                "one tool"

            let description = (NarrativeForecasts.definition forecasts).Description
            Expect.stringContains description "weekly-trend (linearTrend over revenue" "the declarations are listed"
            Expect.stringContains description "you pass no numbers" "the model is told it computes nothing"
        }

        test "an ISO week, a month, a quarter, a day and a year each label and parse their own grain" {
            for grain, label in
                [
                    ForecastPeriod.IsoWeek, "2026-W32"
                    ForecastPeriod.IsoWeek, "2026-W01"
                    ForecastPeriod.IsoWeek, "2020-W53"
                    ForecastPeriod.Month, "2026-08"
                    ForecastPeriod.Quarter, "2026-Q3"
                    ForecastPeriod.Day, "2026-08-03"
                    ForecastPeriod.Year, "2026"
                ] do
                match ForecastPeriodIndex.tryParse grain label with
                | None -> failtestf "%s must parse as %A" label grain
                | Some index ->
                    Expect.equal (ForecastPeriodIndex.label grain index) label "the label round-trips"

                    Expect.equal
                        (ForecastPeriodIndex.label grain (index + 1L))
                        (ForecastPeriodIndex.label
                            grain
                            (ForecastPeriodIndex.tryParse grain label |> Option.get |> (+) 1L))
                        "consecutive periods are consecutive indices"

                    Expect.isTrue
                        (NarrativeGrounding.isPeriodLabel NarrativeGrounding.defaultPolicy label)
                        "every label is a period key to the gate"

            Expect.equal
                (ForecastPeriodIndex.tryParse ForecastPeriod.IsoWeek "2026-W01"
                 |> Option.map ((+) -1L)
                 |> Option.map (ForecastPeriodIndex.label ForecastPeriod.IsoWeek))
                (Some "2025-W52")
                "a week before the first of the year is the last of the year before"

            Expect.isNone (ForecastPeriodIndex.tryParse ForecastPeriod.IsoWeek "2026-W54") "no week 54"
            Expect.isNone (ForecastPeriodIndex.tryParse ForecastPeriod.Month "2026-W32") "a week is not a month"
            Expect.isNone (ForecastPeriodIndex.tryParse ForecastPeriod.Year "1250") "a free number is not a year"
        }
    ]

// ── The closed form and the two evaluations ───────────────────────

let private series (ys: decimal list) = ys |> List.mapi (fun i y -> int64 i, y)

let private targetsAfter (points: (int64 * decimal) list) (horizon: int) =
    let last = points |> List.map fst |> List.max
    [ for k in 1..horizon -> last + int64 k ]

let private bothPaths (declaration: ForecastDeclaration) (points: (int64 * decimal) list) (horizon: int) =
    let targets = targetsAfter points horizon
    ForecastCompute.evaluate declaration points targets, ForecastDeclaration.evaluate declaration points targets

let private asText (declaration: ForecastDeclaration) (result: Result<ForecastResult, ForecastRefusal>) =
    match result with
    | Ok r ->
        sprintf
            "points %s; error %s"
            (r.Points
             |> List.map (ForecastDeclaration.fixedText declaration)
             |> String.concat ",")
            (ForecastDeclaration.fixedText declaration r.Error)
    | Error e -> sprintf "refused: %s" (ForecastRefusal.describe e)

let differentialTests =
    let random = Random 1218

    let draw () =
        let n = random.Next(3, 14)
        let scale = [| 1m; 0.01m; 1000m; 1_000_000m |].[random.Next 4]

        [ for _ in 1..n -> decimal (random.Next(-5000, 50000)) * scale / 100m ]

    let corpus = [
        "flat", series [ 5m; 5m; 5m; 5m; 5m ]
        "rising", series [ 10m; 12m; 14m; 16m; 18m; 20m ]
        "falling and fractional", series [ 9.75m; 9.5m; 8.25m; 8m; 6.5m ]
        "noisy", series [ 10m; 13m; 13m; 17m ]
        "single point", series [ 7m ]
        "tied", [ 3L, 1m; 3L, 2m; 3L, 5m ]
        "huge magnitude", series [ 1e20m; 1.2e20m; 1.3e20m; 1.7e20m; 2e20m ]
        "beyond a decimal", series [ 7e28m; 7.5e28m; 7.9e28m; 7.9e28m ]
        "with a zero", series [ 0m; 4m; 0m; 6m; 7m ]
        yield! [ for k in 1..60 -> sprintf "generated %d" k, series (draw ()) ]
    ]

    let variants = [
        trend
        {
            trend with
                ErrorMeasure = ForecastErrorMeasure.Mape
                Rounding = {
                    Places = 2
                    Mode = CalculationRoundingMode.HalfAwayFromZero
                }
        }
        {
            trend with
                Format = CalculationFormat.Percent
                Rounding = { trend.Rounding with Places = 1 }
        }
        {
            trend with
                Format = CalculationFormat.Scaled CalculationScale.Thousand
                Rounding = { trend.Rounding with Places = 3 }
        }
        {
            trend with
                Format = CalculationFormat.Currency "GBP"
                ErrorMeasure = ForecastErrorMeasure.Mape
                Rounding = { trend.Rounding with Places = 2 }
        }
    ]

    testList "two independent evaluations, held equal" [

        test "the closed form and the rolling-origin backtest, worked by hand" {
            // y = 10, 13, 13, 17 at t = 0..3: b = 42/20 = 2.1, a = 202/20 = 10.1,
            // so t = 4 is 18.5, half-even to 18, and t = 5 is 20.6, to 21. Backtest: from two points,
            // 16 at t = 2 (error 3); from three, 15 at t = 3 (error 2); MAE
            // 2.5, half-even to 2.
            let compute, gate = bothPaths trend (series [ 10m; 13m; 13m; 17m ]) 2
            Expect.equal (asText trend gate) "points 18,21; error 2" "the gate's exact fit"
            Expect.equal (asText trend compute) (asText trend gate) "the tool's fit agrees"

            let mape = {
                trend with
                    ErrorMeasure = ForecastErrorMeasure.Mape
                    Rounding = { trend.Rounding with Places = 1 }
            }

            // |3| / 13 = 23.08% to 23.1; |2| / 17 = 11.76% to 11.8; mean 17.45,
            // half-even to 17.4.
            let compute, gate = bothPaths mape (series [ 10m; 13m; 13m; 17m ]) 1
            Expect.equal (asText mape gate) "points 18.5; error 17.4" "MAPE averages the stated percentages"
            Expect.equal (asText mape compute) (asText mape gate) "on both paths"
        }

        test "every series of the corpus gives one answer on both paths, under every format and measure" {
            for declaration in variants do
                for name, points in corpus do
                    for horizon in [ 1; 3 ] do
                        let compute, gate = bothPaths declaration points horizon

                        Expect.equal
                            (asText declaration compute)
                            (asText declaration gate)
                            (sprintf "%s, %A %A, horizon %d" name declaration.Format declaration.ErrorMeasure horizon)
        }

        test "a degenerate series is a declared refusal on both paths, never infinity or NaN" {
            for points in [ series [ 7m ]; [ 3L, 1m; 3L, 2m; 3L, 5m ] ] do
                let compute, gate = bothPaths trend points 1

                for result in [ compute; gate ] do
                    match result with
                    | Error(DegenerateDesign "weekly-trend") -> ()
                    | other -> failtestf "a design with every t equal must be refused, got %A" other
        }

        test "a zero actual under MAPE, and a result no decimal holds, are declared refusals on both paths" {
            let mape = {
                trend with
                    ErrorMeasure = ForecastErrorMeasure.Mape
            }

            let compute, gate = bothPaths mape (series [ 4m; 5m; 0m; 6m; 7m ]) 1
            Expect.equal compute (Error(ZeroActual "weekly-trend")) "the tool refuses"
            Expect.equal gate (Error(ZeroActual "weekly-trend")) "the gate refuses"

            let compute, gate = bothPaths trend (series [ 7e28m; 7.5e28m; 7.9e28m; 7.9e28m ]) 3
            Expect.equal compute (Error(ForecastRefusal.ResultOutOfRange "weekly-trend")) "the tool refuses"
            Expect.equal gate (Error(ForecastRefusal.ResultOutOfRange "weekly-trend")) "the gate refuses"
        }
    ]

// ── The tool and the gate over a real fact store ──────────────────

let private week (label: string) : int64 =
    ForecastPeriodIndex.tryParse ForecastPeriod.IsoWeek label
    |> Option.defaultWith (fun () -> failtestf "'%s' is not a week" label)

let private weekPeriod (index: int64) : TemporalExtent =
    KernelFixtures.period
        (ForecastPeriodIndex.start ForecastPeriod.IsoWeek index)
        (ForecastPeriodIndex.start ForecastPeriod.IsoWeek (index + 1L))
        (Some(ForecastPeriodIndex.label ForecastPeriod.IsoWeek index))

let private draft (index: int64) (value: decimal) (disclosure: Disclosure) : FactDraft = {
    Subject = {
        Hierarchy = "brand"
        Path = [ "acme" ]
    }
    Metric = MetricRef "revenue"
    Value = KernelFixtures.scalar value
    Period = weekPeriod index
    Method = HumanAsserted "analyst"
    Evidence = {
        ResultRef = None
        InputHashes = []
        TriggerRef = None
    }
    Confidence = None
    Disclosure = disclosure
}

let private acme: ForecastSeries = {
    Metric = "revenue"
    Subject = {
        Hierarchy = "brand"
        Path = [ "acme" ]
    }
}

type private Fixture = {
    Store: IFactStore
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Secrets: ISecretStore
    Scope: string
}

let private fixture () : Fixture =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = BlobFactStore.create (InMemoryBlobStorage()) events
    let disclosure = FactDisclosureGate.create store events
    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

    let secrets = Fakes.TestSecretStore() :> ISecretStore
    let audit = NoOpAuditLog() :> IAuditLog

    let signer =
        DefaultArtefactSigner.createSystem secrets audit "grounding-fcst" Ed25519

    {
        Store = store
        Disclosure = disclosure
        Issuer = GroundingCertificate.createIssuer graph store disclosure events (Some signer)
        Secrets = secrets
        Scope = "team-" + Guid.NewGuid().ToString "N"
    }

let private assertFact (f: Fixture) (d: FactDraft) : Fact =
    match f.Store.Assert(TestScope.resolved f.Scope, d) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

/// Revenue for 2026-W01 to W04: 10, 13, 13, 17 — the worked example.
let private history (f: Fixture) : Fact list =
    [ 10m; 13m; 13m; 17m ]
    |> List.mapi (fun i v -> assertFact f (draft (week "2026-W01" + int64 i) v Surfaceable))

let private gateOver (f: Fixture) (declared: NarrativeForecasts) =
    FactNarrativeGroundingGate.createWithDeclarations
        NarrativeCalculations.empty
        declared
        f.Store
        f.Disclosure
        None
        []
        f.Issuer

/// Ask the `forecast` tool, as the model would.
let private ask (f: Fixture) (declared: NarrativeForecasts) (args: obj) : JsonElement =
    let json =
        NarrativeForecasts.executeWith
            declared
            f.Store
            f.Disclosure
            None
            (TestScope.resolved f.Scope)
            "analyst"
            (JsonSerializer.Serialize args)
        |> Async.RunSynchronously

    JsonDocument.Parse(json).RootElement.Clone()

let private request (name: string) (from: string) (to': string) (horizon: int) : obj =
    box {|
        forecast = name
        metric = "revenue"
        subject_hierarchy = "brand"
        subject_path = "acme"
        from = from
        ``to`` = to'
        horizon = horizon
    |}

let private property (name: string) (root: JsonElement) =
    match root.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

/// The reference and the first point's rendering the tool returned.
let private requested (f: Fixture) declared args : string * string =
    let root = ask f declared args

    match property "reference" root with
    | Some reference -> reference, root.GetProperty("points").[0].GetProperty("rendering").GetString()
    | None -> failtestf "the forecast must be computed, got %s" (root.GetRawText())

let private refusalOf (f: Fixture) declared args : string =
    match ask f declared args |> property "error" with
    | Some error -> error
    | None -> failtestf "the forecast must be refused"

let private docOf (spans: InlineSpan list) : NarrativeDocument = {
    Title = "Weekly outlook"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "Next week"
            Subheading = None
            Elements = [ NarrativeElement.Paragraph spans ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private stating (value: string) (reference: string) =
    docOf [
        InlineSpan.Text "Revenue is expected to keep rising: "
        InlineSpan.Metric("forecast", value, Some reference)
        InlineSpan.Text "."
    ]

let private checkAt (surface: FactEgressSurface) (f: Fixture) (gate: INarrativeGroundingGate) document =
    gate.Check(TestScope.resolved f.Scope, "reader", surface, document)
    |> Async.RunSynchronously

/// An internal report or a chat answer: the surface a forecast may carry its
/// backtest error at.
let private check = checkAt FactToolResult

let private reasonsOf (verdict: NarrativeGroundingVerdict) : GroundingOffenceReason list =
    match verdict with
    | Ungrounded offences -> offences |> List.map _.Reason
    | Grounded _ -> []

let gateTests =
    testList "the forecast tool and the fcst reference kind" [

        test "a declared forecast is fitted by the server, rendered as a forecast, and passes the gate" {
            let f = fixture ()
            let facts = history f
            let root = ask f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 2)

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 2)

            Expect.equal rendering "Forecast for 2026-W05: 18 (backtest MAE 2)" "label, period, value and accuracy"

            Expect.equal
                (root.GetProperty("points").[1].GetProperty("rendering").GetString())
                "Forecast for 2026-W06: 21 (backtest MAE 2)"
                "every period ahead is rendered"

            Expect.stringStarts
                reference
                "fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/"
                "the reference names the declaration, its version, the series, the history and the horizon"

            Expect.equal
                [
                    for i in root.GetProperty("history").GetProperty("inputs").EnumerateArray() -> i.GetString()
                ]
                (facts |> List.map _.FactId)
                "the inputs, in period order"

            let fit = root.GetProperty "fit"
            Expect.equal (fit.GetProperty("n").GetInt32()) 4 "the points fitted"
            Expect.equal (fit.GetProperty("rSquared").GetDecimal()) 0.8909m "R² = 1 - 2.7/24.75"

            match check f (gateOver f forecasts) (stating rendering reference) with
            | Grounded citations ->
                Expect.contains
                    citations
                    {
                        ReferenceKind = DeclaredForecast.ReferenceKind
                        Reference = reference
                    }
                    "cited as a forecast"
            | other -> failtestf "the gate must admit what it fits again, got %A" other

            Expect.isEmpty
                (reasonsOf (
                    check f (gateOver f forecasts) (stating "Forecast for 2026-W06: 21 (backtest MAE 2)" reference)
                ))
                "any period ahead the reference covers may be stated"
        }

        test "a forecast stated without its label, its period or its accuracy is refused as incomplete" {
            let f = fixture ()
            history f |> ignore

            let reference, _ =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let gate = gateOver f forecasts

            for stated, missing in
                [
                    "18", [ "label"; "period"; "backtest error" ]
                    "Forecast: 18", [ "period"; "backtest error" ]
                    "2026-W05: 18 (backtest MAE 2)", [ "label" ]
                    "Forecast for 2026-W05: 18", [ "backtest error" ]
                    "18 in 2026-W05", [ "label"; "backtest error" ]
                ] do
                Expect.equal
                    (reasonsOf (check f gate (stating stated reference)))
                    [ IncompleteForecast(reference, missing) ]
                    (sprintf "'%s' never reads as an actual" stated)
        }

        test "a misquoted forecast value is MisstatedValue, naming the rendering the server fitted" {
            let f = fixture ()
            history f |> ignore

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            for stated in
                [
                    "19"
                    "Forecast for 2026-W05: 19 (backtest MAE 2)"
                    "Forecast for 2026-W05: 18 (backtest MAE 3)"
                ] do
                Expect.equal
                    (reasonsOf (check f (gateOver f forecasts) (stating stated reference)))
                    [ MisstatedValue(reference, stated, rendering) ]
                    (sprintf "'%s' is misstated" stated)
        }

        test "a published report refuses a forecast with no interval; chat and internal reports admit it" {
            let f = fixture ()
            history f |> ignore

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let gate = gateOver f forecasts

            for surface in [ FactNarrativePublication; FactExport; FactWebhook; FactPeerEgress ] do
                Expect.equal
                    (reasonsOf (checkAt surface f gate (stating rendering reference)))
                    [ IncompleteForecast(reference, [ "interval" ]) ]
                    (sprintf "%A requires an interval" surface)

            for surface in [ FactToolResult; FactRetrieval ] do
                Expect.isEmpty
                    (reasonsOf (checkAt surface f gate (stating rendering reference)))
                    (sprintf "%A admits it" surface)
        }

        test "a chart citing a forecast has no rendering to carry its label, and is refused" {
            let f = fixture ()
            history f |> ignore

            let reference, _ =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let chart =
                docOf [ InlineSpan.Text "Outlook" ]
                |> fun d -> {
                    d with
                        Sections = [
                            {
                                d.Sections.Head with
                                    Elements = [
                                        NarrativeElement.Component(
                                            "line-chart",
                                            Map.ofList [ NarrativeGrounding.FactRefsProp, reference ]
                                        )
                                    ]
                            }
                        ]
                }

            Expect.equal
                (reasonsOf (check f (gateOver f forecasts) chart))
                [ IncompleteForecast(reference, [ "label"; "period"; "backtest error" ]) ]
                "a forecast is stated in words, or not at all"
        }

        test "an undeclared forecast is refused by the tool and by the gate" {
            let f = fixture ()
            history f |> ignore

            Expect.stringContains
                (refusalOf f forecasts (request "monthly-trend" "2026-W01" "2026-W04" 1))
                "forecast 'monthly-trend' is not declared; the declared ones are weekly-trend"
                "the tool names what is declared"

            let forged =
                sprintf "fcst:monthly-trend@1/revenue~brand~acme/2026-W01..2026-W04/1/0/%s" (String('0', 64))

            Expect.equal
                (reasonsOf (
                    check f (gateOver f forecasts) (stating "Forecast for 2026-W05: 18 (backtest MAE 2)" forged)
                ))
                [ UnresolvedReference forged ]
                "the gate fits no undeclared forecast"
        }

        test "each request the declaration does not admit is refused by name" {
            let f = fixture ()
            history f |> ignore
            assertFact f (draft (week "2026-W06") 20m Surfaceable) |> ignore

            for args, expected in
                [
                    request "weekly-trend" "2026-W01" "2026-W03" 1,
                    "forecast 'weekly-trend' needs 4 periods of history, and 3 were asked for"
                    request "weekly-trend" "2026-W01" "2026-W04" 3,
                    "forecast 'weekly-trend' reaches at most 2 periods ahead over this history, and 3 were asked for"
                    request "weekly-trend" "2026-W01" "2026-W06" 1, "forecast 'weekly-trend' has no point for 2026-W05"
                    request "weekly-trend" "2025-W38" "2026-W04" 1,
                    "forecast 'weekly-trend' declares a break at 2025-W40, inside the history"
                    request "weekly-trend" "2026-08" "2026-W04" 1, "'2026-08' is not an ISO week (2026-W32)"
                    request "weekly-trend" "2026-W01" "2026-W04" 0, "a horizon is 1 or more periods"
                    box {|
                        forecast = "weekly-trend"
                        metric = "units"
                        subject_hierarchy = "brand"
                        subject_path = "acme"
                        from = "2026-W01"
                        ``to`` = "2026-W04"
                        horizon = 1
                    |},
                    "forecast 'weekly-trend' is declared over revenue, not 'units'"
                    box {|
                        forecast = "weekly-trend"
                        metric = "revenue"
                        subject_hierarchy = "brand"
                        from = "2026-W01"
                        ``to`` = "2026-W04"
                        horizon = 1
                        values = [ 10; 13; 13; 17 ]
                    |},
                    "the forecast tool takes no values; it reads the series itself and takes no numbers"
                ] do
                Expect.stringContains (refusalOf f forecasts args) expected expected
        }

        test "a point the caller may not read is refused, never filled in, by the tool and the gate" {
            let f = fixture ()

            let facts =
                [ 10m; 13m; 13m; 17m ]
                |> List.mapi (fun i v ->
                    assertFact f (draft (week "2026-W01" + int64 i) v (if i = 2 then Internal else Surfaceable)))

            Expect.stringContains
                (refusalOf f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1))
                (sprintf "the series point '%s' is not disclosable here" facts[2].FactId)
                "the tool checks disclosure before it fits"

            // A reference built by hand over the same points, as if issued
            // where the point was visible: the gate withholds it at a
            // publication surface.
            let points = facts |> List.mapi (fun i fact -> int64 i, [ 10m; 13m; 13m; 17m ][i])

            let result =
                ForecastDeclaration.evaluate trend points [ 4L ]
                |> Result.defaultWith (failtestf "%A")

            let record =
                ForecastDeclaration.record
                    trend
                    acme
                    (week "2026-W01")
                    (week "2026-W04")
                    1
                    (facts |> List.map _.AsOf |> List.max)
                    (facts |> List.map _.FactId)
                    points
                    result
                |> Result.defaultWith (failtestf "%A")

            match
                reasonsOf (
                    checkAt
                        FactNarrativePublication
                        f
                        (gateOver f forecasts)
                        (stating record.Points.Head.Rendering record.Reference)
                )
            with
            | [ UndisclosableReference(cited, _) ] -> Expect.equal cited record.Reference "withheld at the surface"
            | other -> failtestf "a withheld point must be refused, got %A" other
        }

        test "a revised point supersedes the forecast, naming the reference it has now" {
            let f = fixture ()
            history f |> ignore

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            // W04 is revised from 17 to 21.
            assertFact f (draft (week "2026-W04") 21m Surfaceable) |> ignore
            let now, _ = requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)
            Expect.notEqual now reference "the forecast moved with its input"

            Expect.equal
                (reasonsOf (check f (gateOver f forecasts) (stating rendering reference)))
                [ SupersededReference(reference, Some now) ]
                "the 1180 rule: superseded, naming the successor"
        }

        test "a declaration whose version moved, and an address that does not match, are refused" {
            let f = fixture ()
            history f |> ignore

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let moved = declared [ { trend with Version = 2 } ]
            let now, _ = requested f moved (request "weekly-trend" "2026-W01" "2026-W04" 1)

            Expect.equal
                (reasonsOf (check f (gateOver f moved) (stating rendering reference)))
                [ SupersededReference(reference, Some now) ]
                "a moved version supersedes every reference issued under the old one"

            let tampered = reference.Substring(0, reference.Length - 64) + String('a', 64)

            Expect.equal
                (reasonsOf (check f (gateOver f forecasts) (stating rendering tampered)))
                [ UnresolvedReference tampered ]
                "an address that matches nothing the series fits to is refused"
        }

        test "a deployment that declares no forecast sees a fcst reference as an unregistered kind" {
            let f = fixture ()
            history f |> ignore

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            for gate in
                [
                    gateOver f NarrativeForecasts.empty
                    FactNarrativeGroundingGate.create f.Store f.Disclosure None [] f.Issuer
                ] do
                Expect.equal
                    (reasonsOf (check f gate (stating rendering reference)))
                    [ UnregisteredReferenceKind(DeclaredForecast.ReferenceKind, reference) ]
                    "no declaration, no kind (GP 13)"
        }
    ]

// ── Composition ──────────────────────────────────────────────────

let compositionTests =
    testList "the options record" [

        test "declared forecasts put the forecast tool beside the fact tools; none change nothing" {
            let composed =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                        NarrativeForecasts = Some forecasts
                }

            let bare =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                        NarrativeForecasts = Some NarrativeForecasts.empty
                }

            let names (app: ServerApp) =
                app.AITools |> List.map (fun (d, _) -> d.Name)

            Expect.contains (names composed) DeclaredForecast.ToolName "the tool is declared"
            Expect.isFalse (List.contains DeclaredForecast.ToolName (names bare)) "empty: no tool (GP 13)"

            Expect.equal
                (names composed |> List.filter ((<>) DeclaredForecast.ToolName))
                (names bare)
                "and nothing else moves"
        }
    ]

// ── The run's instruction ─────────────────────────────────────────

let promptTests =
    testList "the run's instruction" [

        test "a run given the forecast tool is told to request, never compute; a run without it is unchanged" {
            let definition =
                GroundedNarrativeDefinition.create
                    "weekly"
                    "Weekly outlook"
                    "sales"
                    "narrator"
                    "Weekly outlook"
                    "Summarise the week and what comes next."
                    [
                        {
                            Id = "summary"
                            Heading = "Summary"
                            Guidance = "One paragraph."
                        }
                    ]

            let rule = ToolUp.AI.GroundedNarrativeRun.forecastRule DeclaredForecast.ToolName

            let without =
                ToolUp.AI.GroundedNarrativeRun.systemPrompt definition [ "query_facts" ]

            let given =
                ToolUp.AI.GroundedNarrativeRun.systemPrompt definition [ "query_facts"; DeclaredForecast.ToolName ]

            Expect.isFalse (without.Contains rule) "no tool, no rule"
            Expect.stringContains given rule "the tool brings the rule"

            Expect.stringContains
                rule
                "Never forecast, extrapolate or project a figure yourself"
                "request, never compute"

            Expect.equal
                (given.Replace(rule + Environment.NewLine, ""))
                (without.Replace("query_facts", "query_facts, forecast"))
                "and nothing else moves"
        }
    ]

// ── Signing ───────────────────────────────────────────────────────

let signingTests =
    testList "the signed forecast admission" [

        testCaseAsync "every forecast a report uses is sealed in its certificate as a forecast, and an edit fails"
        <| async {
            let f = fixture ()
            let facts = history f

            let reference, rendering =
                requested f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let gate = gateOver f forecasts
            let document = stating rendering reference
            let scope = TestScope.resolved f.Scope

            let! verdict = gate.Check(scope, "reader", FactToolResult, document)

            let citations =
                match verdict with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            let instructed = gate :?> IInstructedNarrativeGroundingGate

            match!
                instructed.CertifyWith(
                    scope,
                    "reader",
                    FactToolResult,
                    "narrative-fcst",
                    document,
                    GroundingCheckOptions.none,
                    citations
                )
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                Expect.containsAll
                    issued.CitedFactIds
                    (facts |> List.map _.FactId)
                    "the chain reaches the forecast's inputs"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                let admission =
                    match sealedCert.Body.Admissions with
                    | Some [ admission ] -> admission
                    | other -> failtestf "one admission must be sealed, got %A" other

                Expect.equal admission.Kind DeclaredForecast.AdmissionKind "Kind=forecast"
                Expect.equal admission.Reference reference "as cited"
                Expect.equal admission.Location "section 'summary' › element 1 › span 2" "where it is cited"

                let attribute name =
                    CertificateAdmission.attribute name admission |> Option.defaultValue []

                Expect.equal (attribute CertificateAdmission.MethodAttribute) [ "linearTrend" ] "its method"
                Expect.equal (attribute CertificateAdmission.InputsAttribute) (facts |> List.map _.FactId) "its inputs"
                Expect.equal (attribute CertificateAdmission.HistoryAttribute) [ "2026-W01"; "2026-W04" ] "its history"
                Expect.equal (attribute CertificateAdmission.HorizonAttribute) [ "1" ] "its horizon"
                Expect.equal (attribute CertificateAdmission.ResultAttribute) [ "2026-W05=18" ] "its points"
                Expect.equal (attribute CertificateAdmission.BacktestAttribute) [ "MAE"; "2" ] "its backtest"

                Expect.equal
                    (attribute CertificateAdmission.AsOfAttribute)
                    [ Instant.toWire (facts |> List.map _.AsOf |> List.max) ]
                    "its as-of"

                let verifier = DefaultArtefactVerifier.create f.Secrets

                match! GroundingCertificate.verify verifier sealedCert with
                | Ok() -> ()
                | Error e -> failtestf "the certificate must verify: %s" (VerificationError.describe e)

                let edited = {
                    admission with
                        Attributes =
                            admission.Attributes
                            |> List.map (fun a ->
                                if a.Name = CertificateAdmission.ResultAttribute then
                                    { a with Values = [ "2026-W05=19" ] }
                                else
                                    a)
                }

                let tampered = {
                    sealedCert with
                        Body = {
                            sealedCert.Body with
                                Admissions = Some [ edited ]
                        }
                }

                match! GroundingCertificate.verify verifier tampered with
                | Error Tampered -> ()
                | other -> failtestf "an edited forecast admission must fail verification; got %A" other
        }
    ]

// ── Seasonal and event forecasts on Fit ───────────────────────────

/// ISO weekly calendar features for `count` weeks from `from`: a week's
/// position is its week of the year, a 53rd week keeps position 52 and sets
/// the long-cycle flag, and `promo` is set at the weeks named in `promo`.
let private weeklyCalendar (from: string) (count: int) (promo: string list) : ForecastCalendarFeatures = {
    Period = ForecastPeriod.IsoWeek
    CycleLength = 52
    Events = [ "promo" ]
    Periods = [
        for i in week from .. week from + int64 count - 1L do
            let label = ForecastPeriodIndex.label ForecastPeriod.IsoWeek i
            let w = int (label.Substring 6)

            {
                Period = label
                PeriodIndex = min w 52
                LongCycle = (w = 53)
                Events = if List.contains label promo then [ "promo" ] else []
            }
    ]
}

/// A fitted declaration with an 80% interval.
let private fitted (method: ForecastMethod) (minimum: int) (events: string list) : ForecastDeclaration = {
    trend with
        Name = "weekly-fitted"
        Method = method
        MinimumHistory = minimum
        MaximumHorizon = 14
        MaximumHorizonFraction = 0.5m
        StructuralBreaks = []
        Events = events
        IntervalLevel = Some 0.8m
}

let private declaredOver (calendar: ForecastCalendarFeatures) (declarations: ForecastDeclaration list) =
    match NarrativeForecasts.declareWithCalendar calendar declarations with
    | Ok forecasts -> forecasts
    | Error refusals -> failtestf "the declarations must be accepted: %A" refusals

/// A small deterministic disturbance, -5 to 5, so every fit has a residual.
let private noise (i: int) = decimal ((i * 37) % 11 - 5)

/// `values` asserted as weekly revenue from `from`.
let private weekly (f: Fixture) (from: string) (values: decimal list) : Fact list =
    values
    |> List.mapi (fun i v -> assertFact f (draft (week from + int64 i) v Surfaceable))

/// The points the tool returned: each period, its value, its interval's
/// bounds and its rendering.
let private pointsOf (root: JsonElement) : (string * decimal * decimal * decimal * string) list = [
    for p in root.GetProperty("points").EnumerateArray() do
        let interval = p.GetProperty "interval"
        let rendering = p.GetProperty("rendering").GetString()

        let value =
            rendering.Substring(rendering.IndexOf(": ") + 2).Split(' ').[0].Replace(",", "")

        p.GetProperty("period").GetString(),
        Decimal.Parse(value, Globalization.CultureInfo.InvariantCulture),
        interval.GetProperty("lower").GetDecimal(),
        interval.GetProperty("upper").GetDecimal(),
        rendering
]

/// Weekly revenue from 2026-W01 to W30: a trend of 3 a week and 80 more in
/// each week the calendar sets `promo` at.
let private eventHistory (f: Fixture) (promo: string list) : Fact list =
    [
        for i in 0..29 ->
            let label =
                ForecastPeriodIndex.label ForecastPeriod.IsoWeek (week "2026-W01" + int64 i)

            500m
            + 3m * decimal i
            + (if List.contains label promo then 80m else 0m)
            + noise i
    ]
    |> weekly f "2026-W01"

let private eventForecasts (promo: string list) =
    declaredOver (weeklyCalendar "2026-W01" 45 promo) [ fitted ForecastMethod.LinearTrendWithEvents 10 [ "promo" ] ]

let private eventRequest = request "weekly-fitted" "2026-W01" "2026-W30" 6

let fittedTests =
    testList "seasonal and event forecasts on Fit" [

        test "calendar features are data, and a fitted method is refused by name without them or beyond them" {
            let calendar = weeklyCalendar "2026-W01" 45 []

            let refusalsOf result =
                match result with
                | Error refusals -> String.concat "\n" refusals
                | Ok _ -> failtest "the declarations must be refused"

            Expect.stringContains
                (refusalsOf (NarrativeForecasts.declare [ fitted ForecastMethod.LinearTrendSeasonal 60 [] ]))
                "forecast 'weekly-fitted' is declared linearTrendSeasonal, which reads calendar features, and none are declared"
                "a deployment without calendar features cannot declare a seasonal method"

            let refused =
                refusalsOf (
                    NarrativeForecasts.declareWithCalendar
                        {
                            calendar with
                                Periods =
                                    calendar.Periods
                                    @ [
                                        {
                                            Period = "2027-W30"
                                            PeriodIndex = 60
                                            LongCycle = false
                                            Events = [ "holiday" ]
                                        }
                                    ]
                        }
                        [
                            fitted ForecastMethod.LinearTrendWithEvents 10 [ "holiday" ]
                            {
                                fitted ForecastMethod.LinearTrendSeasonal 40 [] with
                                    Name = "short-seasonal"
                            }
                            {
                                fitted ForecastMethod.LinearTrendWithEvents 10 [] with
                                    Name = "no-event"
                            }
                            {
                                trend with
                                    Name = "trend-interval"
                                    IntervalLevel = Some 0.8m
                            }
                            {
                                fitted ForecastMethod.LinearTrendSeasonal 60 [] with
                                    Name = "full-cover"
                                    IntervalLevel = Some 1m
                            }
                        ]
                )

            for expected in
                [
                    "calendar period '2027-W30' is at position 60; a position is 1 to the cycle's 52"
                    "calendar period '2027-W30' sets event 'holiday', which the calendar features do not declare"
                    "forecast 'weekly-fitted' names event 'holiday', which the calendar features do not declare"
                    "forecast 'short-seasonal' is declared linearTrendSeasonal with a minimum history of 40 periods; it needs more than 54"
                    "forecast 'no-event' is declared linearTrendWithEvents and names no event"
                    "forecast 'trend-interval' is declared linearTrend, which states no interval"
                    "forecast 'full-cover' states a 1 interval; a level is strictly between 0 and 1"
                ] do
                Expect.stringContains refused expected (sprintf "refused by name: %s" expected)
        }

        test "a seasonal series with a 53-week year forecasts the right weeks, the long week by its own flag" {
            let f = fixture ()
            let calendar = weeklyCalendar "2020-W30" 340 []
            let positions = calendar.Periods |> List.map (fun p -> p.Period, p) |> Map.ofList
            let season (position: int) = decimal ((position * 7) % 13) * 10m
            let first = week "2020-W30"
            let count = int (week "2026-W40" - first) + 1

            [
                for i in 0 .. count - 1 ->
                    let p =
                        positions[ForecastPeriodIndex.label ForecastPeriod.IsoWeek (first + int64 i)]

                    1000m
                    + 2m * decimal i
                    + season p.PeriodIndex
                    + (if p.LongCycle then 300m else 0m)
                    + noise i
            ]
            |> weekly f "2020-W30"
            |> ignore

            let declared =
                declaredOver calendar [ fitted ForecastMethod.LinearTrendSeasonal 60 [] ]

            let root = ask f declared (request "weekly-fitted" "2020-W30" "2026-W40" 14)
            let points = pointsOf root

            Expect.equal
                (points |> List.map (fun (period, _, _, _, _) -> period))
                ([ for w in 41..53 -> sprintf "2026-W%02d" w ] @ [ "2027-W01" ])
                "the weeks ahead run through the 53rd week into the next year"

            let valueAt label =
                points |> List.pick (fun (p, v, _, _, _) -> if p = label then Some v else None)

            let truth (label: string) =
                let p = positions[label]
                let i = int (week label - first)

                1000m
                + 2m * decimal i
                + season p.PeriodIndex
                + (if p.LongCycle then 300m else 0m)

            for period, value, lower, upper, _ in points do
                Expect.isLessThanOrEqual
                    (abs (value - truth period))
                    10m
                    (sprintf "%s is forecast near its truth" period)

                Expect.isTrue (lower < value && value < upper) (sprintf "%s carries an interval around it" period)

            Expect.isGreaterThan
                (valueAt "2026-W53" - valueAt "2026-W52")
                250m
                "the long week takes its flag's effect, not its position's indicator alone"

            let _, _, _, _, rendering =
                points |> List.find (fun (p, _, _, _, _) -> p = "2026-W53")

            Expect.equal
                rendering
                "Forecast for 2026-W53: 1,971 (80% interval 1,966–1,976, backtest MAE 3)"
                "the long week's rendering, pinned from a run at this Compute pin"

            let reference = property "reference" root |> Option.get

            Expect.isEmpty
                (reasonsOf (checkAt FactNarrativePublication f (gateOver f declared) (stating rendering reference)))
                "a published report states a seasonal forecast with its interval"
        }

        test "an event week moves with the declared flag" {
            let bumpOf (promo: string list) =
                let f = fixture ()
                eventHistory f [ "2026-W08"; "2026-W19" ] |> ignore

                let points =
                    pointsOf (ask f (eventForecasts ([ "2026-W08"; "2026-W19" ] @ promo)) eventRequest)

                points
                |> List.pairwise
                |> List.map (fun ((_, a, _, _, _), (p, b, _, _, _)) -> p, b - a)

            let rises (bumps: (string * decimal) list) =
                bumps |> List.filter (fun (_, step) -> step > 40m) |> List.map fst

            Expect.equal (rises (bumpOf [ "2026-W33" ])) [ "2026-W33" ] "the event lifts the week it is declared at"

            Expect.equal
                (rises (bumpOf [ "2026-W35" ]))
                [ "2026-W35" ]
                "declared two weeks later, the lift moves with it"

            Expect.isEmpty (rises (bumpOf [])) "with no event ahead, nothing lifts"
        }

        test "a misquoted interval is refused, and a published report needs the interval stated" {
            let f = fixture ()
            eventHistory f [ "2026-W08"; "2026-W19" ] |> ignore
            let declared = eventForecasts [ "2026-W08"; "2026-W19"; "2026-W33" ]
            let root = ask f declared eventRequest
            let reference = property "reference" root |> Option.get
            let period, value, _, _, rendering = pointsOf root |> List.head
            let gate = gateOver f declared

            Expect.stringContains rendering "(80% interval " "the rendering states the interval at the declared level"

            Expect.isEmpty
                (reasonsOf (checkAt FactNarrativePublication f gate (stating rendering reference)))
                "stated as rendered, it is admitted at a published surface"

            let misquoted =
                Text.RegularExpressions.Regex.Replace(rendering, "–[^,]+(?=, backtest)", "–99999")

            Expect.equal
                (reasonsOf (checkAt FactNarrativePublication f gate (stating misquoted reference)))
                [ MisstatedValue(reference, misquoted, rendering) ]
                "a bound that is not the one fitted is misstated"

            let accuracy = rendering.Substring(rendering.IndexOf "backtest").TrimEnd(')')

            let withoutInterval =
                sprintf "Forecast for %s: %s (%s)" period (string value) accuracy

            Expect.equal
                (reasonsOf (checkAt FactNarrativePublication f gate (stating withoutInterval reference)))
                [ IncompleteForecast(reference, [ "interval" ]) ]
                "a published report refuses it stated without its interval"
        }

        test "the gate's re-fit equals the tool's bytes" {
            let f = fixture ()
            eventHistory f [ "2026-W08"; "2026-W19" ] |> ignore
            let declared = eventForecasts [ "2026-W08"; "2026-W19"; "2026-W33" ]
            let scope = TestScope.resolved f.Scope

            let tool =
                NarrativeForecasts.compute
                    declared
                    f.Store
                    f.Disclosure
                    None
                    scope
                    "analyst"
                    "weekly-fitted"
                    acme
                    "2026-W01"
                    "2026-W30"
                    6
                |> Async.RunSynchronously
                |> Result.defaultWith (fun refusal -> failtestf "%s" (ForecastRefusal.describe refusal))

            let id = tool.Reference.Substring(DeclaredForecast.ReferenceKind.Length + 1)

            match
                NarrativeForecasts.rederive
                    declared
                    f.Store
                    f.Disclosure
                    None
                    scope
                    "reader"
                    FactNarrativePublication
                    id
                |> Async.RunSynchronously
            with
            | ForecastHolds gate ->
                Expect.equal gate.Points tool.Points "every point, its interval and its rendering"
                Expect.equal gate.Error tool.Error "the backtest"
                Expect.equal gate.Address tool.Address "the content address"
                Expect.isSome (List.head gate.Points).Interval "the interval is part of what is re-fitted"
            | other -> failtestf "the gate must hold the forecast it fits again, got %A" other
        }

        test "a feature the history never sets, an aliased term and an unlabelled week are refused by name" {
            let f = fixture ()
            eventHistory f [] |> ignore

            Expect.equal
                (refusalOf f (eventForecasts [ "2026-W33" ]) eventRequest)
                "forecast 'weekly-fitted' has event 'promo' at 2026-W33, which the history never has; a feature's effect is fitted only from history that holds it"
                "an event ahead the history never sets"

            let everyWeek = [
                for i in 0..44 -> ForecastPeriodIndex.label ForecastPeriod.IsoWeek (week "2026-W01" + int64 i)
            ]

            Expect.stringStarts
                (refusalOf f (eventForecasts everyWeek) eventRequest)
                "forecast 'weekly-fitted' cannot separate event_promo"
                "an event set at every week is not separable from the intercept"

            Expect.equal
                (refusalOf
                    f
                    (declaredOver (weeklyCalendar "2026-W05" 40 []) [
                        fitted ForecastMethod.LinearTrendWithEvents 10 [ "promo" ]
                    ])
                    eventRequest)
                "forecast 'weekly-fitted' reads calendar features, and the calendar does not label 2026-W01"
                "a week the calendar does not label"
        }
    ]

// ── A series published at a finer grain ───────────────────────────

let private rollUpMetric (id: string) (rollUp: RollUp option) : MetricRegistration = {
    Module = "TestModule"
    Definition = {
        KernelFixtures.metric id id "GBP" "currency" "N0" with
            RollUp = rollUp
    }
}

/// Revenue adds up, a share does not, and units declare no roll-up.
let private rollUps: IMetricRegistry =
    MetricRegistry.build [
        rollUpMetric "revenue" (Some(Additive(DecimalText.ofDecimal 1m)))
        rollUpMetric "share" (Some NonAdditive)
        rollUpMetric "units" None
    ] []

let private anyMetric = {
    trend with
        Metrics = [ "revenue"; "share"; "units" ]
}

let private periodIn (grain: ForecastPeriod) (index: int64) : TemporalExtent =
    KernelFixtures.period
        (ForecastPeriodIndex.start grain index)
        (ForecastPeriodIndex.start grain (index + 1L))
        (Some(ForecastPeriodIndex.label grain index))

let private factIn (f: Fixture) (metric: string) (grain: ForecastPeriod) (index: int64) (value: decimal) : Fact =
    assertFact f {
        draft 0L value Surfaceable with
            Metric = MetricRef metric
            Period = periodIn grain index
    }

/// The index of 2026-W01's Monday, 2025-12-29.
let private firstDay =
    ForecastPeriodIndex.tryParse ForecastPeriod.Day "2025-12-29"
    |> Option.defaultWith (fun () -> failtest "a day")

/// The days of 2026-W01 to W04, whose weeks sum to the worked example's 10,
/// 13, 13 and 17; the day at `skip` (counted from 2025-12-29) is left out.
let private dailyHistoryWithout (skip: int option) (f: Fixture) (metric: string) : Fact list =
    [
        [ 1; 1; 1; 1; 2; 2; 2 ]
        [ 1; 2; 2; 2; 2; 2; 2 ]
        [ 1; 2; 2; 2; 2; 2; 2 ]
        [ 2; 2; 2; 2; 3; 3; 3 ]
    ]
    |> List.concat
    |> List.indexed
    |> List.filter (fun (k, _) -> Some k <> skip)
    |> List.map (fun (k, v) -> factIn f metric ForecastPeriod.Day (firstDay + int64 k) (decimal v))

let private dailyHistory = dailyHistoryWithout None

let private requestFor (metric: string) (name: string) (from: string) (to': string) (horizon: int) : obj =
    box {|
        forecast = name
        metric = metric
        subject_hierarchy = "brand"
        subject_path = "acme"
        from = from
        ``to`` = to'
        horizon = horizon
    |}

/// Ask the `forecast` tool over `registry`.
let private askOver (registry: IMetricRegistry option) (f: Fixture) (declared: NarrativeForecasts) (args: obj) =
    let json =
        NarrativeForecasts.executeWith
            declared
            f.Store
            f.Disclosure
            registry
            (TestScope.resolved f.Scope)
            "analyst"
            (JsonSerializer.Serialize args)
        |> Async.RunSynchronously

    JsonDocument.Parse(json).RootElement.Clone()

let private refusedOver (registry: IMetricRegistry option) (f: Fixture) declared args : string =
    let root = askOver registry f declared args

    match property "error" root with
    | Some error -> error
    | None -> failtestf "the forecast must be refused, got %s" (root.GetRawText())

let private gateOverRegistry (f: Fixture) (declared: NarrativeForecasts) =
    FactNarrativeGroundingGate.createWithDeclarations
        NarrativeCalculations.empty
        declared
        f.Store
        f.Disclosure
        (Some rollUps)
        []
        f.Issuer

let private inputsOf (root: JsonElement) : string list = [
    for i in root.GetProperty("history").GetProperty("inputs").EnumerateArray() -> i.GetString()
]

/// The tool's answer with every value a run mints (Fact ids, as-of,
/// address) replaced by a name, so two runs compare byte for byte.
let private normalised (facts: Fact list) (root: JsonElement) : string =
    let reference = property "reference" root |> Option.defaultValue ""
    let address = reference.Substring(reference.LastIndexOf '/' + 1)
    let asOf = facts |> List.map _.AsOf |> List.max

    facts
    |> List.indexed
    |> List.fold (fun (text: string) (k, fact) -> text.Replace(fact.FactId, sprintf "<fact %d>" k)) (root.GetRawText())
    |> _.Replace(address, "<address>")
    |> _.Replace(string asOf.Ticks, "<as-of ticks>")
    |> _.Replace(Instant.toWire asOf, "<as-of>")

let rollUpTests =
    testList "a series published at a finer grain" [

        test "a series at the declared grain answers byte for byte as it always has, address and all" {
            let f = fixture ()
            let facts = history f

            let root =
                askOver (Some rollUps) f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 2)

            Expect.equal
                (normalised facts root)
                """{"backtest":"backtest MAE 2","fit":{"n":4,"rSquared":0.8909,"sigma":1},"forecast":"weekly-trend","history":{"asOf":"<as-of>","from":"2026-W01","inputs":["<fact 0>","<fact 1>","<fact 2>","<fact 3>"],"to":"2026-W04"},"method":"linearTrend","points":[{"cite":"[[forecast|Forecast for 2026-W05: 18 (backtest MAE 2)|fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/<as-of ticks>/<address>]]","interval":null,"period":"2026-W05","rendering":"Forecast for 2026-W05: 18 (backtest MAE 2)"},{"cite":"[[forecast|Forecast for 2026-W06: 21 (backtest MAE 2)|fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/<as-of ticks>/<address>]]","interval":null,"period":"2026-W06","rendering":"Forecast for 2026-W06: 21 (backtest MAE 2)"}],"reference":"fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/<as-of ticks>/<address>"}"""
                "the answer as before"

            let reference = property "reference" root |> Option.defaultValue ""

            let expected =
                match
                    ForecastDeclaration.evaluate
                        trend
                        (series [ 10m; 13m; 13m; 17m ])
                        (targetsAfter (series [ 10m; 13m; 13m; 17m ]) 2)
                with
                | Ok result ->
                    ForecastDeclaration.address
                        trend
                        acme
                        "2026-W01..2026-W04"
                        2
                        (facts |> List.map _.AsOf |> List.max)
                        (facts |> List.map _.FactId)
                        result
                | Error e -> failtestf "the worked example must fit: %s" (ForecastRefusal.describe e)

            Expect.stringEnds reference ("/" + expected) "the canonical tuple is unchanged"
        }

        test "a weekly forecast over an additive metric published daily sums each week's days, and the gate admits it" {
            let f = fixture ()
            let days = dailyHistory f "revenue"

            let root =
                askOver (Some rollUps) f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 2)

            match property "reference" root with
            | None -> failtestf "the forecast must be computed, got %s" (root.GetRawText())
            | Some reference ->
                let rendering = root.GetProperty("points").[0].GetProperty("rendering").GetString()

                Expect.equal rendering "Forecast for 2026-W05: 18 (backtest MAE 2)" "the worked example, from its days"

                Expect.stringStarts
                    reference
                    "fcst:weekly-trend@1/revenue~brand~acme/2026-W01..2026-W04/2/"
                    "the reference reads as a weekly forecast"

                Expect.stringEnds reference "/day" "and names the grain its points were summed from"
                Expect.equal (inputsOf root) (days |> List.map _.FactId) "every day summed, in period order"

                match check f (gateOverRegistry f forecasts) (stating rendering reference) with
                | Grounded citations ->
                    Expect.contains
                        citations
                        {
                            ReferenceKind = DeclaredForecast.ReferenceKind
                            Reference = reference
                        }
                        "cited as a forecast"
                | other -> failtestf "the gate must admit what it sums and fits again, got %A" other

                // Weekly figures land beside the days: the reference still reads
                // the grain it names, so the forecast as cited holds.
                history f |> ignore

                Expect.isEmpty
                    (reasonsOf (check f (gateOverRegistry f forecasts) (stating rendering reference)))
                    "the cited forecast still holds"

                Expect.isNonEmpty
                    (reasonsOf (check f (gateOver f forecasts) (stating rendering reference)))
                    "a gate with no registry cannot say the days add up, so it never admits their sum"
        }

        test "a weekly forecast at its own grain is read at it, whatever finer facts the series also holds" {
            let f = fixture ()
            dailyHistory f "revenue" |> ignore
            let weeks = history f

            let root =
                askOver (Some rollUps) f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 2)

            Expect.equal (inputsOf root) (weeks |> List.map _.FactId) "the weekly facts, never the days"

            Expect.isFalse
                ((property "reference" root |> Option.defaultValue "").EndsWith "/day")
                "and the reference names no source grain"
        }

        test "a metric that does not add up is never summed, and the refusal says why" {
            let f = fixture ()
            let declared' = declared [ anyMetric ]
            dailyHistory f "share" |> ignore
            dailyHistory f "units" |> ignore
            dailyHistory f "revenue" |> ignore

            Expect.stringContains
                (refusedOver (Some rollUps) f declared' (requestFor "share" "weekly-trend" "2026-W01" "2026-W04" 1))
                "metric 'share' is published by day and is not declared additive, so its days are never summed into an ISO week"
                "a non-additive metric"

            Expect.stringContains
                (refusedOver (Some rollUps) f declared' (requestFor "units" "weekly-trend" "2026-W01" "2026-W04" 1))
                "metric 'units' is published by day and is not declared additive"
                "a metric that declares no roll-up adds up no more than a non-additive one"

            Expect.stringContains
                (refusedOver None f declared' (requestFor "revenue" "weekly-trend" "2026-W01" "2026-W04" 1))
                "metric 'revenue' is published by day, and no metric registry is composed to say whether it adds up"
                "no registry, no sum"
        }

        test "a week missing a day is a gap, never a partial sum; the newest, still-open week is never read" {
            let f = fixture ()
            // 2026-01-14, the Wednesday of W03.
            dailyHistoryWithout (Some 16) f "revenue" |> ignore

            Expect.equal
                (refusedOver (Some rollUps) f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1))
                "forecast 'weekly-trend' has no point for 2026-W03; a gap is never filled in"
                "the declaration's gap rule"

            let g = fixture ()
            dailyHistory g "revenue" |> ignore

            // W05 so far: Monday to Wednesday.
            for k in 28..30 do
                factIn g "revenue" ForecastPeriod.Day (firstDay + int64 k) 2m |> ignore

            Expect.equal
                (refusedOver (Some rollUps) g forecasts (request "weekly-trend" "2026-W02" "2026-W05" 1))
                "forecast 'weekly-trend' has no point for 2026-W05; a gap is never filled in"
                "an open week is incomplete"

            Expect.isSome
                (property
                    "reference"
                    (askOver (Some rollUps) g forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)))
                "a history that ends before it answers"
        }

        test "a forecast declared finer than its facts, or at a grain they do not nest in, is refused by name" {
            let f = fixture ()
            history f |> ignore

            let daily = {
                trend with
                    Name = "daily-trend"
                    Period = ForecastPeriod.Day
                    StructuralBreaks = []
            }

            let monthly = {
                trend with
                    Name = "monthly-trend"
                    Period = ForecastPeriod.Month
                    MinimumHistory = 3
                    StructuralBreaks = []
            }

            let declared' = declared [ daily; monthly ]

            Expect.stringContains
                (refusedOver (Some rollUps) f declared' (requestFor "revenue" "daily-trend" "2025-12-29" "2026-01-25" 1))
                "metric 'revenue' is published by ISO week, coarser than the forecast's day; a period is never split"
                "a declared grain finer than the facts"

            Expect.stringContains
                (refusedOver (Some rollUps) f declared' (requestFor "revenue" "monthly-trend" "2025-12" "2026-02" 1))
                "metric 'revenue' is published by ISO week, and an ISO week is not a part of a month"
                "a grain pair with no exact containment"
        }

        testCaseAsync "the certificate names the grain a forecast was summed from and seals every fact summed"
        <| async {
            let f = fixture ()
            let days = dailyHistory f "revenue"

            let root =
                askOver (Some rollUps) f forecasts (request "weekly-trend" "2026-W01" "2026-W04" 1)

            let reference =
                property "reference" root
                |> Option.defaultWith (fun () -> failtestf "computed, got %s" (root.GetRawText()))

            let rendering = root.GetProperty("points").[0].GetProperty("rendering").GetString()

            let gate = gateOverRegistry f forecasts
            let document = stating rendering reference
            let scope = TestScope.resolved f.Scope
            let! verdict = gate.Check(scope, "reader", FactToolResult, document)

            let citations =
                match verdict with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            match!
                (gate :?> IInstructedNarrativeGroundingGate)
                    .CertifyWith(
                        scope,
                        "reader",
                        FactToolResult,
                        "narrative-fcst-days",
                        document,
                        GroundingCheckOptions.none,
                        citations
                    )
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                Expect.containsAll issued.CitedFactIds (days |> List.map _.FactId) "the chain reaches every day"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                match sealedCert.Body.Admissions with
                | Some [ admission ] ->
                    let attribute name =
                        CertificateAdmission.attribute name admission |> Option.defaultValue []

                    Expect.equal (attribute CertificateAdmission.InputsAttribute) (days |> List.map _.FactId) "its days"
                    Expect.equal (attribute NarrativeForecasts.SourceGrainAttribute) [ "day" ] "the grain summed from"
                    Expect.equal (attribute CertificateAdmission.HistoryAttribute) [ "2026-W01"; "2026-W04" ] "in weeks"
                | other -> failtestf "one admission must be sealed, got %A" other
        }
    ]

// ── A forecast over a history its surfaces withhold ───────────────
//
// The revenue history is one supplier's data, restricted under a
// taint-propagating policy scoped to that supplier and permitted at no
// surface. The declared forecast is decided as a fact derived from it would
// be: a routine for `NarrativeForecasts.FactOperationId` that the supplier
// accepted admits it; none, or one the supplier did not accept, refuses it as
// before. A kept forecast is then a fact computed from the history by that
// same operation, so its own disclosure is the taint walk's.

let private sealedPolicy = "supplier-terms"
let private supplier = "supplier-a"

/// The ref a forecast refused for the supplier's taint names: the one the
/// denial of a kept forecast of the same inputs names, the party that did not
/// accept.
let private refusedRef = DisclosureContributorScope.unsatisfiedRef [ supplier ]
let private sealedHistory = [ 10.381m; 13.517m; 13.729m; 17.263m ]

/// The supplier's taint-propagating policy, permitted at `surfaces`, with
/// the routines `routines`.
let private termsPermitting (surfaces: FactEgressSurface list) (routines: DeclassificationRoutine list) =
    DisclosureTaintConfig.ofLists
        [
            {
                PolicyRef = sealedPolicy
                Mode = TaintPropagating
                PermitSurfaces = surfaces
                ContributorScope = Some supplier
            }
        ]
        routines

let private sealedTaint (routines: DeclassificationRoutine list) = termsPermitting [] routines

let private forecastRoutine (accepting: string list) : DeclassificationRoutine = {
    OperationId = NarrativeForecasts.FactOperationId
    Rationale = "a forecast states a projection of its history, never a point of it"
    AcceptingScopes = accepting
    Versions = []
}

type private SealedFixture = {
    Store: IFactStore
    Events: IEventStore
    Disclosure: IFactDisclosureGate
    Scope: ResolvedScope
    History: Fact list
}

/// 2026-W05 starts on Monday 2026-01-26: the store's clock, so a forecast of
/// W05 is still a forecast when it is kept.
let private mondayOfW05 = DateTime(2026, 1, 26, 9, 0, 0, DateTimeKind.Utc)

let private fixtureUnder (taint: DisclosureTaintConfig) : SealedFixture =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore(InMemoryBlobStorage(), events, None, (fun () -> mondayOfW05)) :> IFactStore

    let scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString "N")

    let history =
        sealedHistory
        |> List.mapi (fun i value ->
            match
                store.Assert(scope, draft (week "2026-W01" + int64 i) value (Restricted sealedPolicy))
                |> Async.RunSynchronously
            with
            | Ok fact -> fact
            | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e))

    {
        Store = store
        Events = events
        Disclosure = FactDisclosureGate.createWithTaint taint store events
        Scope = scope
        History = history
    }

let private sealedFixture (routines: DeclassificationRoutine list) : SealedFixture = fixtureUnder (sealedTaint routines)

let private computeSealed (f: SealedFixture) =
    NarrativeForecasts.compute
        forecasts
        f.Store
        f.Disclosure
        None
        f.Scope
        "analyst"
        "weekly-trend"
        acme
        "2026-W01"
        "2026-W04"
        1
    |> Async.RunSynchronously

let private rowsOf (f: SealedFixture) (eventType: string) =
    f.Events.ReadBySource(f.Scope.ScopeId, FactEvents.SourceModule)
    |> Async.RunSynchronously
    |> List.filter (fun e -> e.EventType = eventType)

let private statesNoHistoryValue (text: string) (what: string) =
    for value in sealedHistory do
        Expect.isFalse (text.Contains(string value)) (sprintf "%s never states the point %M" what value)

let sealedHistoryTests =
    testList "a declared forecast over a history its surfaces withhold" [

        test "a routine the supplier accepted admits the forecast, audited per crossing and naming no point's value" {
            let f = sealedFixture [ forecastRoutine [ supplier ] ]

            let record =
                match computeSealed f with
                | Ok record -> record
                | Error refusal -> failtestf "must be admitted, got %s" (ForecastRefusal.describe refusal)

            Expect.equal
                (record.Declassified
                 |> List.map (fun i -> i.FactId, i.Metric, i.Policies, i.Routine))
                [
                    for fact in f.History ->
                        fact.FactId, "revenue", [ sealedPolicy ], NarrativeForecasts.FactOperationId
                ]
                "every point names the policy cleared and the routine"

            let declassified = rowsOf f DisclosureEvents.DeclassifiedType
            Expect.equal declassified.Length 2 "one crossing at each surface the tool judged"

            for row in
                declassified
                @ rowsOf f DisclosureEvents.AccessedType
                @ rowsOf f DisclosureEvents.DeniedType do
                statesNoHistoryValue row.Payload "an audit row"

            let admission = NarrativeForecasts.admission "summary" record

            Expect.equal
                (CertificateAdmission.attribute CertificateAdmission.DeclassifiedAttribute admission
                 |> Option.map List.length)
                (Some 4)
                "the admission names each point it cleared"

            let answer =
                NarrativeForecasts.executeWith
                    forecasts
                    f.Store
                    f.Disclosure
                    None
                    f.Scope
                    "analyst"
                    (JsonSerializer.Serialize(request "weekly-trend" "2026-W01" "2026-W04" 1))
                |> Async.RunSynchronously

            Expect.stringContains answer record.Reference "the tool answers with the forecast"
            statesNoHistoryValue answer "the answer"
        }

        test "no routine, or a routine the supplier did not accept, refuses as before" {
            for routines in [ []; [ forecastRoutine [ "supplier-b" ] ] ] do
                let f = sealedFixture routines

                match computeSealed f with
                | Error(PointWithheld(id, policyRef) as refusal) ->
                    Expect.equal id f.History[0].FactId "the first point"
                    Expect.equal policyRef refusedRef "under the kept forecast's ref"

                    Expect.stringContains
                        (ForecastRefusal.describe refusal)
                        "a withheld point is never filled in"
                        "today's wording"
                | other -> failtestf "must be withheld, got %A" other

                Expect.isEmpty (rowsOf f DisclosureEvents.DeclassifiedType) "nothing crossed"
        }

        test
            "a routine narrowed to the declaration's name and version admits; one narrowed to another version withholds" {
            let narrowedTo (versions: string list) = [
                {
                    forecastRoutine [ supplier ] with
                        Versions = versions
                }
            ]

            Expect.equal
                (ForecastDeclaration.methodVersion trend)
                "weekly-trend@1"
                "the version a declared forecast crosses at"

            let admitted = sealedFixture (narrowedTo [ "weekly-trend@1" ])

            match computeSealed admitted with
            | Ok record -> Expect.equal record.Declassified.Length 4 "every point is cleared at the named version"
            | Error refusal -> failtestf "must be admitted, got %s" (ForecastRefusal.describe refusal)

            let audited = rowsOf admitted DisclosureEvents.DeclassifiedType

            for row in audited do
                Expect.stringContains row.Payload "weekly-trend@1" "the audit names the version that crossed"

            for versions in [ [ "weekly-trend@2" ]; [ "other-trend@1" ] ] do
                let f = sealedFixture (narrowedTo versions)

                match computeSealed f with
                | Error(PointWithheld(id, policyRef)) ->
                    Expect.equal id f.History[0].FactId "the first point"
                    Expect.equal policyRef refusedRef "under the kept forecast's ref"
                | other -> failtestf "a routine narrowed to %A must clear nothing here, got %A" versions other

                Expect.isEmpty (rowsOf f DisclosureEvents.DeclassifiedType) "nothing crossed"
        }

        test "the gate's re-fit admits and withholds at each surface by that surface's own answer" {
            let f = sealedFixture [ forecastRoutine [ supplier ] ]
            let record = computeSealed f |> Result.defaultWith (failtestf "%A")
            let id = record.Reference.Substring(DeclaredForecast.ReferenceKind.Length + 1)

            let unrouted = FactDisclosureGate.createWithTaint (sealedTaint []) f.Store f.Events

            for surface in [ FactToolResult; FactNarrativePublication ] do
                match
                    NarrativeForecasts.rederive forecasts f.Store f.Disclosure None f.Scope "reader" surface id
                    |> Async.RunSynchronously
                with
                | ForecastHolds again ->
                    Expect.equal again.Address record.Address "the same forecast"
                    Expect.equal again.Declassified record.Declassified "cleared as the tool cleared it"
                | other -> failtestf "must hold at %A, got %A" surface other

                Expect.equal
                    (NarrativeForecasts.rederive forecasts f.Store unrouted None f.Scope "reader" surface id
                     |> Async.RunSynchronously)
                    (ForecastWithheld refusedRef)
                    "withheld where the surface's own answer withholds it"
        }

        test "a kept forecast's own disclosure follows the taint walk unaided" {
            let f = sealedFixture [ forecastRoutine [ supplier ] ]
            let record = computeSealed f |> Result.defaultWith (failtestf "%A")

            let kept =
                match
                    ForecastFacts.assertRecord mondayOfW05 f.Store f.Disclosure None f.Scope "analyst" record
                    |> Async.RunSynchronously
                with
                | Ok asserted -> asserted.Facts
                | Error reason -> failtestf "the forecast must be kept: %s" reason

            Expect.isTrue
                (kept |> List.forall (fun fact -> fact.WithheldPolicy.IsNone))
                "the kept fact discloses at the tool-result door: its own operation is the routine"

            let ids = kept |> List.map _.FactId

            Expect.isTrue
                (rowsOf f DisclosureEvents.DeclassifiedType
                 |> List.exists (fun row -> ids |> List.exists row.Payload.Contains))
                "the walk recorded the kept fact's own crossing"

            let unrouted = FactDisclosureGate.createWithTaint (sealedTaint []) f.Store f.Events

            let verdicts =
                unrouted.Check(f.Scope, "reader", FactToolResult, ids) |> Async.RunSynchronously

            Expect.isTrue
                (ids
                 |> List.forall (fun id ->
                     match verdicts.TryFind id with
                     | Some(FactNotDisclosable _) -> true
                     | _ -> false))
                "a gate declaring no routine withholds the kept fact: the history's taint reaches it"
        }
    ]

// ── A forecast over a history its surfaces permit ─────────────────
//
// The supplier's policy permits the history at both surfaces the tool judges
// and taints whatever is derived from it, so the forecast inherits it, as a
// kept forecast of the same history does: admitted only through a routine the
// supplier accepted, and otherwise refused naming the policy.

let private permittedFixture (routines: DeclassificationRoutine list) =
    fixtureUnder (termsPermitting [ FactToolResult; FactNarrativePublication ] routines)

let permittedHistoryTests =
    testList "a declared forecast over a history its surfaces permit" [

        test "no routine, or one the supplier did not accept, refuses naming the policy and no point's value" {
            for routines in [ []; [ forecastRoutine [ "supplier-b" ] ] ] do
                let f = permittedFixture routines

                match computeSealed f with
                | Error(PointWithheld(id, policyRef) as refusal) ->
                    Expect.equal id f.History[0].FactId "the first point"
                    Expect.equal policyRef refusedRef "under the kept forecast's ref"
                    statesNoHistoryValue (ForecastRefusal.describe refusal) "the refusal"
                | other -> failtestf "must refuse, got %A" other

                Expect.isEmpty (rowsOf f DisclosureEvents.DeclassifiedType) "nothing crossed"
                let denied = rowsOf f DisclosureEvents.DeniedType
                Expect.isNonEmpty denied "the refusal is audited, as the kept forecast's denial is"

                for row in denied do
                    Expect.stringContains
                        row.Payload
                        ("\"FactId\":\""
                         + DisclosureStages.refusedFigure NarrativeForecasts.FactOperationId "")
                        "naming the refused forecast, never a point: each is shown itself"

                    Expect.stringContains row.Payload refusedRef "and the kept forecast's ref"
        }

        test "the supplier's routine admits it, one crossing per surface, each point cleared and still shown" {
            let f = permittedFixture [ forecastRoutine [ supplier ] ]

            let record =
                match computeSealed f with
                | Ok record -> record
                | Error refusal -> failtestf "must be admitted, got %s" (ForecastRefusal.describe refusal)

            Expect.equal
                (record.Declassified |> List.map (fun i -> i.FactId, i.Policies, i.InputWithheld))
                [ for fact in f.History -> fact.FactId, [ sealedPolicy ], false ]
                "every point cleared for the forecast, none withheld itself"

            let declassified = rowsOf f DisclosureEvents.DeclassifiedType
            Expect.equal declassified.Length 2 "one crossing at each surface the tool judged"

            for row in declassified @ rowsOf f DisclosureEvents.AccessedType do
                statesNoHistoryValue row.Payload "an audit row"

            Expect.equal
                (CertificateAdmission.attribute
                    CertificateAdmission.DeclassifiedAttribute
                    (NarrativeForecasts.admission "summary" record)
                 |> Option.map List.length)
                (Some 4)
                "the admission names each point it cleared"
        }

        test "a routine narrowed to another version withholds" {
            let f =
                permittedFixture [
                    {
                        forecastRoutine [ supplier ] with
                            Versions = [ "weekly-trend@2" ]
                    }
                ]

            match computeSealed f with
            | Error(PointWithheld(id, policyRef)) ->
                Expect.equal (id, policyRef) (f.History[0].FactId, refusedRef) "under the kept forecast's ref"
            | other -> failtestf "must refuse, got %A" other
        }

        test "the gate's re-fit admits with the routine and withholds without it, as a kept forecast is" {
            let f = permittedFixture [ forecastRoutine [ supplier ] ]
            let record = computeSealed f |> Result.defaultWith (failtestf "%A")
            let id = record.Reference.Substring(DeclaredForecast.ReferenceKind.Length + 1)

            let unrouted =
                FactDisclosureGate.createWithTaint
                    (termsPermitting [ FactToolResult; FactNarrativePublication ] [])
                    f.Store
                    f.Events

            for surface in [ FactToolResult; FactNarrativePublication ] do
                match
                    NarrativeForecasts.rederive forecasts f.Store f.Disclosure None f.Scope "reader" surface id
                    |> Async.RunSynchronously
                with
                | ForecastHolds again -> Expect.equal again.Address record.Address "the same forecast"
                | other -> failtestf "must hold at %A, got %A" surface other

                Expect.equal
                    (NarrativeForecasts.rederive forecasts f.Store unrouted None f.Scope "reader" surface id
                     |> Async.RunSynchronously)
                    (ForecastWithheld refusedRef)
                    (sprintf "withheld at %A with no routine" surface)

            let kept =
                match
                    ForecastFacts.assertRecord mondayOfW05 f.Store f.Disclosure None f.Scope "analyst" record
                    |> Async.RunSynchronously
                with
                | Ok asserted -> asserted.Facts |> List.map _.FactId
                | Error reason -> failtestf "the forecast must be kept: %s" reason

            let verdicts =
                unrouted.Check(f.Scope, "reader", FactToolResult, kept)
                |> Async.RunSynchronously

            Expect.isTrue
                (kept |> List.forall (fun id -> verdicts.TryFind id <> Some FactDisclosable))
                "and the kept forecast is withheld by the same gate"
        }
    ]

let doorTests =
    testList "the doors past publication" [

        testCaseAsync
            "a forecast a routine declassified commits and is retrieved, and is withheld at both without the routine"
        <| async {
            let f = sealedFixture [ forecastRoutine [ supplier ] ]

            let record =
                match computeSealed f with
                | Ok record -> record
                | Error refusal -> failtestf "must be admitted, got %s" (ForecastRefusal.describe refusal)

            let gateUnder disclosure =
                FactNarrativeGroundingGate.createWithDeclarations
                    NarrativeCalculations.empty
                    forecasts
                    f.Store
                    disclosure
                    None
                    []
                    Doors.noIssuer
                :?> ICitationDisclosureGate

            let! declassified =
                Doors.throughBothDoors (Some(gateUnder f.Disclosure)) f.Scope "analyst" "projected" record.Reference

            Expect.isOk declassified.Committed "committed under the routine"
            Expect.isTrue declassified.Retrieved "and retrieved"

            let unaccepted =
                FactDisclosureGate.createWithTaint (sealedTaint []) f.Store f.Events

            let! sealedOff =
                Doors.throughBothDoors (Some(gateUnder unaccepted)) f.Scope "analyst" "projected" record.Reference

            Expect.isError sealedOff.Committed "refused with no routine the supplier accepted"
            Expect.isFalse sealedOff.Retrieved "and its chunk is not retrieved"
        }
    ]

let tests =
    testList "declared narrative forecasts" [
        doorTests
        declarationTests
        differentialTests
        gateTests
        fittedTests
        compositionTests
        promptTests
        signingTests
        rollUpTests
        sealedHistoryTests
        permittedHistoryTests
    ]