// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Globalization
open System.Numerics
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── Forecasts kept as facts, and how accurate they were ─────────────
//
// A `fcst:` reference is transient: it is fitted again whenever it is cited
// and names no fact. A deployment that wants its forecasts kept, tracked and
// briefed against opts in (`FactsComposeOptions.ForecastFacts`), and the
// `forecast` tool then takes `assert`: the forecast is asserted as `Computed`
// facts, one per period ahead, through one audited batch, read back and
// judged at the tool-result door exactly as an asserted pipeline result is.
//
// **What a forecast fact is.** Forecastness is derived, never declared: a
// fact is a forecast iff its valid time extends beyond its transaction time
// (`Period.To > AsOf`, `ForecastFacts.isForecast`). An asserted forecast is a
// fact of the SERIES' OWN metric, of the series' subject, for the period it
// predicts, so when the actual lands it is a competing fact of another method
// and forecast-vs-actual is a query over the two. A point whose period has
// already ended would not be a forecast once asserted, so it is refused.
//
//   - the method is `Computed(OperationId, <name>@<version>, asOf=<as-of>;
//     history=<from>..<to>)`: the declaration and its version, the
//     transaction time the history was known at, and the history it was
//     fitted over. A forecast made from another as-of is another lineage, so
//     every forecast stays current and queryable beside the next one;
//   - the value is the stated point in the metric's own units (the declared
//     format's scaling undone, exactly);
//   - the evidence names every history fact as `fact:<id>` and the `fcst:`
//     reference as its result, so the taint walk reads a computed lineage;
//   - a point stated with a prediction interval keeps it, as the fact's
//     confidence: the level as its value and `interval:<lower>..<upper>`, in
//     the metric's units, as its basis. It is carried, never part of the id.
//
// A series never reads an asserted forecast as history, so a forecast never
// fills a gap or competes with the point it predicts in a later fit.
//
// **Accuracy is a query** (`ForecastAccuracy.query`). For one declared
// forecast, one series and an as-of range, each forecast fact made in the
// range is paired with the actual that landed for its period: the current
// head of a lineage that is not a forecast, so a revised actual supersedes
// and the accuracy follows it. The error is the declaration's measure. An
// actual that has not landed is awaited, never interpolated; one the caller
// may not see, two that compete, a non-number, and a zero actual under MAPE
// are each named and never scored.

/// One period of a forecast as it is asserted: the period, the predicted
/// value in the metric's own units, and the prediction interval (level,
/// lower, upper, in the metric's units) where one is stated.
type ForecastFactPoint = {
    Period: TemporalExtent
    Value: decimal
    Interval: (decimal * decimal * decimal) option
}

/// Forecasts asserted as `Computed` facts: their method, their drafts, the
/// assertion and the `forecast` tool that offers it.
[<RequireQualifiedAccess>]
module ForecastFacts =

    /// The `Computed` operation id every forecast fact carries.
    [<Literal>]
    let OperationId = NarrativeForecasts.FactOperationId

    /// The argument the asserting `forecast` tool takes.
    [<Literal>]
    let AssertArgument = "assert"

    /// Whether `fact` is a forecast: its valid time extends beyond its
    /// transaction time. Derived from the timestamps, never stored.
    let isForecast (fact: Fact) : bool = fact.Period.To > fact.AsOf

    let private stamp (instant: Instant) : string =
        (Instant.toDateTime instant).ToString("yyyyMMdd'T'HHmmss.fffffff'Z'", CultureInfo.InvariantCulture)

    /// The method a forecast carries when asserted: `identity` names what
    /// forecast it (a declaration's `<name>@<version>`), `asOf` the
    /// transaction time its history was known at, and `history` the history
    /// it was fitted over.
    let methodOf (identity: string) (asOf: Instant) (history: string) : MethodRef =
        Computed(OperationId, identity, sprintf "asOf=%s;history=%s" (stamp asOf) history)

    /// The identity a forecast fact's method names, or `None` for any other
    /// method.
    let identityOf (method: MethodRef) : string option =
        match method with
        | Computed(operationId, identity, _) when operationId = OperationId -> Some identity
        | _ -> None

    let private basisPrefix = "interval:"

    let private text (d: decimal) =
        d.ToString(CultureInfo.InvariantCulture)

    /// The prediction interval (lower, upper, in the metric's units) a
    /// forecast fact keeps as its confidence, when it keeps one.
    let intervalOf (fact: Fact) : (decimal * decimal) option =
        fact.Confidence
        |> Option.bind _.Basis
        |> Option.filter (fun basis -> basis.StartsWith basisPrefix)
        |> Option.bind (fun basis ->
            match basis.Substring(basisPrefix.Length).Split([| ".." |], StringSplitOptions.None) with
            | [| lower; upper |] ->
                match
                    Decimal.TryParse(lower, NumberStyles.Number, CultureInfo.InvariantCulture),
                    Decimal.TryParse(upper, NumberStyles.Number, CultureInfo.InvariantCulture)
                with
                | (true, l), (true, u) -> Some(l, u)
                | _ -> None
            | _ -> None)

    /// The drafts asserting `points` of `series` under `method`: evidence
    /// naming every input fact and `resultRef` as the result, `trigger` as
    /// the trigger ref, and an interval kept as the confidence.
    let drafts
        (series: ForecastSeries)
        (method: MethodRef)
        (inputs: string list)
        (resultRef: string)
        (trigger: string option)
        (points: ForecastFactPoint list)
        : FactDraft list =
        points
        |> List.map (fun point ->
            let draft =
                SpecTool.draftOf method trigger {
                    Subject = series.Subject
                    Metric = series.Metric
                    Period = point.Period
                    Value = point.Value
                    Inputs = inputs
                }

            {
                draft with
                    Evidence = {
                        draft.Evidence with
                            ResultRef = Some resultRef
                    }
                    Confidence =
                        point.Interval
                        |> Option.map (fun (level, lower, upper) -> {
                            Value = DecimalText.ofDecimal level
                            Basis = Some(sprintf "%s%s..%s" basisPrefix (text lower) (text upper))
                        })
            })

    /// `display` (in the declared format's display units) in the metric's
    /// own units, exactly.
    let private inMetricUnits (declaration: ForecastDeclaration) (display: decimal) : decimal =
        let m, s = ForecastDeclaration.scaling declaration.Format
        display * decimal s / decimal m

    /// The points a computed forecast asserts, one per period ahead.
    let pointsOf (record: ForecastRecord) : ForecastFactPoint list =
        let declaration = record.Declaration
        let grain = declaration.Period
        let unit = inMetricUnits declaration

        record.Points
        |> List.choose (fun point ->
            ForecastPeriodIndex.tryParse grain point.Period
            |> Option.map (fun i -> {
                Period = {
                    From = Instant.ofDateTime (ForecastPeriodIndex.start grain i)
                    To = Instant.ofDateTime (ForecastPeriodIndex.start grain (i + 1L))
                    Label = None
                }
                Value = unit point.Display
                Interval = point.Interval |> Option.map (fun i -> i.Level, unit i.Lower, unit i.Upper)
            }))

    /// The forecast `record` asserted for `principal` in `scope`, as of
    /// `now`: one fact per period ahead, through one audited batch, read back
    /// and judged at the tool-result door. A point whose period has ended by
    /// `now` is refused, since it would not be a forecast once asserted.
    let assertRecord
        (now: DateTime)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (record: ForecastRecord)
        : Async<Result<SpecAssertion, string>> =
        let points = pointsOf record
        let declaration = record.Declaration
        let at = Instant.ofDateTime now

        match
            List.zip (record.Points |> List.map _.Period) points
            |> List.tryFind (fun (_, p) -> p.Period.To <= at)
        with
        | Some(period, _) -> async {
            return
                Error(
                    sprintf
                        "%s has ended, so a forecast of it would not be a forecast once asserted; assert a history whose periods ahead are still to come"
                        period
                )
          }
        | None ->
            points
            |> drafts
                record.Series
                (methodOf
                    (sprintf "%s@%d" declaration.Name declaration.Version)
                    record.AsOf
                    (sprintf "%s..%s" record.From record.To))
                record.Inputs
                record.Reference
                (Some(sprintf "%s:%s" DeclaredForecast.ToolName principal))
            |> SpecTool.assertDrafts store (FactDisclosureGate.held disclosure) scope principal (fun metric ->
                registry |> Option.bind (fun r -> r.TryGetMetric metric))

    /// The asserting `forecast` tool's declaration: the plain tool's, with
    /// `assert` and the write it may make declared beside its read.
    let definition (forecasts: NarrativeForecasts) : AIToolDefinition =
        let plain = NarrativeForecasts.definition forecasts

        {
            plain with
                Description =
                    plain.Description
                    + " Pass assert: true to keep the forecast as facts, one per period ahead, each a forecast until its period has passed; the answer then names each fact's id. A period ahead that has already ended is refused."
                Parameters =
                    plain.Parameters
                    @ [
                        {
                            Name = AssertArgument
                            Type = "boolean"
                            Description =
                                "true to keep the forecast as facts this deployment tracks against what happens. Omit to compute it only."
                            Required = false
                            Default = None
                        }
                    ]
                Effects = ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ]
        }

    let private accepted = NarrativeForecasts.arguments.Add AssertArgument

    /// The asserting executor over explicit dependencies: the plain tool's
    /// answer, and, when the arguments carry `assert: true`, the forecast
    /// asserted as of `now ()` and the facts it asserted.
    let executeWith
        (now: unit -> DateTime)
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<string> =
        async {
            let request =
                FactTool.parseObject argsJson
                |> Result.bind (fun root ->
                    NarrativeForecasts.requestOf accepted root
                    |> Result.bind (fun request ->
                        FactTool.boolArg root AssertArgument
                        |> Result.map (fun asserting -> request, asserting = Some true)))

            match request with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok((name, series, from, to', horizon), asserting) ->
                match!
                    NarrativeForecasts.compute
                        forecasts
                        store
                        disclosure
                        registry
                        scope
                        principal
                        name
                        series
                        from
                        to'
                        horizon
                with
                | Error refusal ->
                    return
                        FactTool.serialize {|
                            error = ForecastRefusal.describe refusal
                        |}
                | Ok record when not asserting -> return FactTool.serialize (NarrativeForecasts.answerOf record)
                | Ok record ->
                    match! assertRecord (now ()) store disclosure registry scope principal record with
                    | Error reason ->
                        return
                            FactTool.serialize {|
                                error = sprintf "the forecast was computed and not asserted: %s" reason
                            |}
                    | Ok asserted ->
                        return
                            FactTool.serialize {|
                                NarrativeForecasts.answerOf record with
                                    asserted = {|
                                        facts = SpecTool.factsJson asserted.Facts
                                        newFacts = asserted.AssertedCount
                                        superseding = asserted.SupersedingCount
                                        unchanged = asserted.IdempotentCount
                                        receiptDigest = asserted.ReceiptDigest
                                    |}
                            |}
        }

    /// The asserting `forecast` tool, or none when nothing is declared: the
    /// tool `FactsComposeOptions.ForecastFacts` declares in place of
    /// `NarrativeForecasts.tools`.
    let tools (forecasts: NarrativeForecasts) : (AIToolDefinition * (HttpContext -> string -> Async<string>)) list =
        if NarrativeForecasts.isEmpty forecasts then
            []
        else
            [
                definition forecasts,
                FactTool.define DeclaredForecast.ToolName (fun c argsJson ->
                    executeWith
                        (fun () -> DateTime.UtcNow)
                        forecasts
                        c.Store
                        c.Gate
                        c.Registry
                        c.Scope
                        c.UserId.Value
                        argsJson)
            ]

/// What one forecast fact's period holds as its actual.
[<RequireQualifiedAccess>]
type ForecastActual =
    /// The actual that landed, the head of its lineage, and the forecast's
    /// error against it by the declared measure, rounded at the declared
    /// places; whether it fell inside the forecast's interval, where the
    /// forecast keeps one.
    | Landed of factId: string * value: decimal * error: decimal * withinInterval: bool option
    /// No actual has landed for the period. Never interpolated.
    | Awaiting
    /// The forecast fact is not disclosable here.
    | ForecastWithheld of policyRef: string
    /// The actual is not disclosable here.
    | Withheld of factId: string * policyRef: string
    /// More than one actual is current for the period; name one method.
    | Contested of factIds: string list
    /// The forecast or the actual is not a single number.
    | NotANumber of factId: string
    /// The actual is zero, which has no percentage error under MAPE.
    | ZeroActual of factId: string

/// One forecast fact and what landed for its period.
type ForecastAccuracyPair = {
    /// The period's label in the forecast's grain.
    Period: string
    ForecastFactId: string
    /// The declaration and version that made it: `<name>@<version>`.
    Identity: string
    /// The forecast fact's transaction time.
    AsOf: Instant
    /// The forecast in the metric's units; `None` when it is withheld or not
    /// a number.
    Forecast: decimal option
    Actual: ForecastActual
}

/// How accurate one declared forecast was over a series.
type ForecastAccuracyReport = {
    Forecast: string
    Series: ForecastSeries
    Measure: ForecastErrorMeasure
    /// Every forecast fact made in the as-of range, in period order, then
    /// as-of order.
    Pairs: ForecastAccuracyPair list
    /// How many pairs have a landed actual.
    Paired: int
    /// The mean error over the landed pairs, rounded once at the declared
    /// places; `None` when no actual has landed.
    Error: decimal option
    /// `MAE 18 over 3 periods`, when there is an error to state.
    Rendering: string option
}

/// What to measure: one declared forecast over one series, for the
/// forecasts made at an as-of in `[AsOfFrom, AsOfTo)`.
type ForecastAccuracyRequest = {
    Forecast: string
    Series: ForecastSeries
    AsOfFrom: DateTime
    AsOfTo: DateTime
    /// The actuals' method. `None`: the store's own selection (a metric's
    /// declared canonical method, else every competing method).
    ActualMethod: MethodRef option
}

/// Forecast-vs-actual as a query over the fact base.
[<RequireQualifiedAccess>]
module ForecastAccuracy =

    let private numberOf (fact: Fact) : decimal option =
        match fact.Value with
        | Scalar d -> Some(DecimalText.toDecimal d)
        | _ -> None

    /// The error of `forecast` against `actual` (both in the metric's units)
    /// under `declaration`'s measure, exactly: in display units under MAE, as
    /// a percentage under MAPE; `None` for a zero actual under MAPE.
    let private errorOf (declaration: ForecastDeclaration) (forecast: decimal) (actual: decimal) =
        let q = CalculationDeclaration.rational

        let difference =
            ForecastDeclaration.absQ (ForecastDeclaration.sub (q forecast) (q actual))

        match declaration.ErrorMeasure with
        | ForecastErrorMeasure.Mae ->
            let m, s = ForecastDeclaration.scaling declaration.Format
            Some(ForecastDeclaration.mul difference (m, s))
        | ForecastErrorMeasure.Mape ->
            ForecastDeclaration.divide difference (ForecastDeclaration.absQ (q actual))
            |> Option.map (ForecastDeclaration.mul (BigInteger 100, BigInteger.One))

    /// How accurate the declared forecast `request.Forecast` was over
    /// `request.Series`, as `principal` may see it at `surface`.
    let query
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (request: ForecastAccuracyRequest)
        : Async<Result<ForecastAccuracyReport, ForecastRefusal>> =
        async {
            match NarrativeForecasts.tryFind request.Forecast forecasts with
            | None -> return Error(UndeclaredForecast(request.Forecast, forecasts.Declarations |> List.map _.Name))
            | Some _ when request.AsOfTo <= request.AsOfFrom ->
                return Error(MalformedRequest "the as-of range ends before it starts")
            | Some declaration ->
                let grain = declaration.Period
                let from = Instant.ofDateTime request.AsOfFrom
                let until = Instant.ofDateTime request.AsOfTo
                let series = request.Series

                let query = {
                    FactQuery.all with
                        Subject = Some series.Subject
                        Metric = Some(MetricRef series.Metric)
                }

                // Every forecast lineage's head: a method-less read would
                // return only a declared canonical method's lineage.
                let! listing =
                    store.Query(scope, { query with IncludeSuperseded = true })
                    |> FactStoreResult.orRaiseAsync

                let superseded = listing |> List.choose _.Supersedes |> Set.ofList
                let prefix = declaration.Name + "@"

                let forecastFacts =
                    listing
                    |> List.filter (fun fact ->
                        not (superseded.Contains fact.FactId)
                        && ForecastFacts.isForecast fact
                        && fact.AsOf >= from
                        && fact.AsOf < until
                        && ForecastFacts.identityOf fact.Method
                           |> Option.exists (fun identity -> identity.StartsWith prefix))
                    |> List.choose (fun fact ->
                        ForecastPeriodIndex.ofExtent grain fact.Period |> Option.map (fun i -> i, fact))
                    |> List.sortBy (fun (i, fact) -> i, fact.AsOf)

                // The actuals: the store's current heads, never a forecast.
                let! current =
                    store.Query(
                        scope,
                        {
                            query with
                                Method = request.ActualMethod
                        }
                    )
                    |> FactStoreResult.orRaiseAsync

                let actuals =
                    current
                    |> List.filter (fun fact ->
                        not (NarrativeForecasts.isAssertedForecast fact)
                        && not (ForecastFacts.isForecast fact))
                    |> List.choose (fun fact ->
                        ForecastPeriodIndex.ofExtent grain fact.Period |> Option.map (fun i -> i, fact))
                    |> List.groupBy fst
                    |> Map.ofList
                    |> Map.map (fun _ facts -> facts |> List.map snd)

                let ids =
                    (forecastFacts |> List.map (snd >> _.FactId))
                    @ (actuals |> Map.toList |> List.collect (snd >> List.map _.FactId))

                let! verdicts = disclosure.Check(scope, principal, surface, ids)

                // An id the gate returned no verdict for is denied.
                let withheld (fact: Fact) =
                    match verdicts.TryFind fact.FactId with
                    | Some FactDisclosable -> None
                    | Some(FactNotDisclosable policyRef) -> Some policyRef
                    | None -> Some "unknown-fact"

                let round = CalculationDeclaration.round declaration.Rounding

                let pairs, errors =
                    forecastFacts
                    |> List.map (fun (i, fact) ->
                        let forecast = numberOf fact

                        let actual, exact =
                            match withheld fact, forecast with
                            | Some policyRef, _ -> ForecastActual.ForecastWithheld policyRef, None
                            | None, None -> ForecastActual.NotANumber fact.FactId, None
                            | None, Some predicted ->
                                match actuals.TryFind i |> Option.defaultValue [] with
                                | [] -> ForecastActual.Awaiting, None
                                | [ landed ] ->
                                    match withheld landed, numberOf landed with
                                    | Some policyRef, _ -> ForecastActual.Withheld(landed.FactId, policyRef), None
                                    | None, None -> ForecastActual.NotANumber landed.FactId, None
                                    | None, Some value ->
                                        match
                                            errorOf declaration predicted value
                                            |> Option.bind (fun e -> round e |> Option.map (fun r -> e, r))
                                        with
                                        | None -> ForecastActual.ZeroActual landed.FactId, None
                                        | Some(exact, rounded) ->
                                            let within =
                                                ForecastFacts.intervalOf fact
                                                |> Option.map (fun (lower, upper) -> value >= lower && value <= upper)

                                            ForecastActual.Landed(landed.FactId, value, rounded, within), Some exact
                                | many -> ForecastActual.Contested(many |> List.map _.FactId |> List.sort), None

                        {
                            Period = ForecastPeriodIndex.label grain i
                            ForecastFactId = fact.FactId
                            Identity = ForecastFacts.identityOf fact.Method |> Option.defaultValue ""
                            AsOf = fact.AsOf
                            Forecast =
                                match actual with
                                | ForecastActual.ForecastWithheld _ -> None
                                | _ -> forecast
                            Actual = actual
                        },
                        exact)
                    |> List.unzip

                let landed = errors |> List.choose id

                let error =
                    match landed with
                    | [] -> None
                    | _ ->
                        ForecastDeclaration.divide
                            (ForecastDeclaration.sum landed)
                            (ForecastDeclaration.int' (int64 (List.length landed)))
                        |> Option.bind round

                return
                    Ok {
                        Forecast = declaration.Name
                        Series = series
                        Measure = declaration.ErrorMeasure
                        Pairs = pairs
                        Paired = List.length landed
                        Error = error
                        Rendering =
                            error
                            |> Option.map (fun e ->
                                let shown =
                                    match declaration.ErrorMeasure with
                                    | ForecastErrorMeasure.Mae ->
                                        CalculationDeclaration.renderIn
                                            declaration.Rounding.Places
                                            declaration.Format
                                            e
                                    | ForecastErrorMeasure.Mape ->
                                        CalculationDeclaration.renderIn
                                            declaration.Rounding.Places
                                            CalculationFormat.Percent
                                            e

                                sprintf
                                    "%s %s over %d periods"
                                    (ForecastDeclaration.measureName declaration)
                                    shown
                                    (List.length landed))
                    }
        }