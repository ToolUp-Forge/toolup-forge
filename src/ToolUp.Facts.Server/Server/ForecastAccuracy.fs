// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Globalization
open System.Numerics
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Jobs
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

    let private sourcePrefix = "source="

    /// The method of a forecast whose history was summed from `source`, a
    /// finer grain than it is declared at: `methodOf`'s, naming that grain
    /// last (`;source=day`).
    let private methodSummedFrom (source: ForecastPeriod option) (identity: string) (asOf: Instant) (history: string) =
        match source, methodOf identity asOf history with
        | Some fine, Computed(operationId, identity, parameters) ->
            Computed(operationId, identity, sprintf "%s;%s%s" parameters sourcePrefix (ForecastRollUp.name fine))
        | _, method -> method

    /// The grain a forecast fact's history was summed from, when its method
    /// names one.
    let internal sourceGrainOf (method: MethodRef) : ForecastPeriod option =
        match method with
        | Computed(operationId, _, parameters) when operationId = OperationId ->
            parameters.Split ';'
            |> Array.tryPick (fun part ->
                if part.StartsWith sourcePrefix then
                    ForecastRollUp.tryParseName (part.Substring sourcePrefix.Length)
                else
                    None)
        | _ -> None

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
    /// `now`, under the trigger ref `trigger`: one fact per period ahead,
    /// through one audited batch, read back and judged at the tool-result
    /// door. A point whose period has ended by `now` is refused, since it
    /// would not be a forecast once asserted.
    let assertRecordAs
        (trigger: string)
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
                (methodSummedFrom
                    (NarrativeForecasts.summedFrom record)
                    (sprintf "%s@%d" declaration.Name declaration.Version)
                    record.AsOf
                    (sprintf "%s..%s" record.From record.To))
                record.Inputs
                record.Reference
                (Some trigger)
            |> SpecTool.assertDrafts store (FactDisclosureGate.held disclosure) scope principal (fun metric ->
                registry |> Option.bind (fun r -> r.TryGetMetric metric))

    /// The forecast `record` asserted by the `forecast` tool for `principal`
    /// (`assertRecordAs`, the tool and the principal as the trigger).
    let assertRecord
        (now: DateTime)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (record: ForecastRecord)
        : Async<Result<SpecAssertion, string>> =
        assertRecordAs
            (sprintf "%s:%s" DeclaredForecast.ToolName principal)
            now
            store
            disclosure
            registry
            scope
            principal
            record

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

    /// The report over `request`'s series and as-of range for the forecast
    /// facts whose identity `made` accepts, measured by `declaration`, with
    /// each pair's exact error where its actual landed.
    let internal measure
        (declaration: ForecastDeclaration)
        (made: string -> bool)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (request: ForecastAccuracyRequest)
        : Async<ForecastAccuracyReport * (ForecastAccuracyPair * (BigInteger * BigInteger) option) list> =
        async {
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

            let forecastFacts =
                listing
                |> List.filter (fun fact ->
                    not (superseded.Contains fact.FactId)
                    && ForecastFacts.isForecast fact
                    && fact.AsOf >= from
                    && fact.AsOf < until
                    && ForecastFacts.identityOf fact.Method |> Option.exists made)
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

            let landedFacts =
                current
                |> List.filter (fun fact ->
                    not (NarrativeForecasts.isAssertedForecast fact)
                    && not (ForecastFacts.isForecast fact))

            let actualsAt (read: ForecastPeriod) : Map<int64, Fact list> =
                landedFacts
                |> List.choose (fun fact ->
                    ForecastPeriodIndex.ofExtent read fact.Period |> Option.map (fun i -> i, fact))
                |> List.groupBy fst
                |> Map.ofList
                |> Map.map (fun _ facts -> facts |> List.map snd)

            // A forecast summed from a finer grain is measured against its
            // actual summed the same way, so the two are compared at one grain.
            let summedFrom (fact: Fact) =
                ForecastFacts.sourceGrainOf fact.Method
                |> Option.filter (ForecastRollUp.contains grain)

            let actuals = actualsAt grain

            let finer =
                forecastFacts
                |> List.choose (snd >> summedFrom)
                |> List.distinct
                |> List.map (fun fine -> fine, actualsAt fine)
                |> Map.ofList

            let ids =
                (forecastFacts |> List.map (snd >> _.FactId))
                @ (actuals |> Map.toList |> List.collect (snd >> List.map _.FactId))
                @ (finer
                   |> Map.toList
                   |> List.collect (snd >> Map.toList >> List.collect (snd >> List.map _.FactId)))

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

                    // The forecast scored against the actual `id` names.
                    let scored (predicted: decimal) (id: string) (value: decimal) =
                        match
                            errorOf declaration predicted value
                            |> Option.bind (fun e -> round e |> Option.map (fun r -> e, r))
                        with
                        | None -> ForecastActual.ZeroActual id, None
                        | Some(exact, rounded) ->
                            let within =
                                ForecastFacts.intervalOf fact
                                |> Option.map (fun (lower, upper) -> value >= lower && value <= upper)

                            ForecastActual.Landed(id, value, rounded, within), Some exact

                    let actual, exact =
                        match withheld fact, forecast, summedFrom fact with
                        | Some policyRef, _, _ -> ForecastActual.ForecastWithheld policyRef, None
                        | None, None, _ -> ForecastActual.NotANumber fact.FactId, None
                        | None, Some predicted, None ->
                            match actuals.TryFind i |> Option.defaultValue [] with
                            | [] -> ForecastActual.Awaiting, None
                            | [ landed ] ->
                                match withheld landed, numberOf landed with
                                | Some policyRef, _ -> ForecastActual.Withheld(landed.FactId, policyRef), None
                                | None, None -> ForecastActual.NotANumber landed.FactId, None
                                | None, Some value -> scored predicted landed.FactId value
                            | many -> ForecastActual.Contested(many |> List.map _.FactId |> List.sort), None
                        | None, Some predicted, Some fine ->
                            let byFine = finer.TryFind fine |> Option.defaultValue Map.empty
                            let first, last = ForecastRollUp.span grain fine i

                            let spanned =
                                [ first..last ]
                                |> List.collect (fun j -> byFine.TryFind j |> Option.defaultValue [])

                            match ForecastRollUp.periodOf grain fine byFine i with
                            // An incomplete period has not landed: never a partial sum.
                            | Error ForecastRollUp.Missing -> ForecastActual.Awaiting, None
                            | summed ->
                                match
                                    spanned
                                    |> List.tryPick (fun a -> withheld a |> Option.map (fun p -> a.FactId, p)),
                                    summed
                                with
                                | Some(id, policyRef), _ -> ForecastActual.Withheld(id, policyRef), None
                                | None, Error(ForecastRollUp.Competing(_, ids)) ->
                                    ForecastActual.Contested(List.sort ids), None
                                | None, Error(ForecastRollUp.NotANumber id) -> ForecastActual.NotANumber id, None
                                | None, Error _ ->
                                    ForecastActual.NotANumber(spanned |> List.map _.FactId |> String.concat "+"), None
                                | None, Ok(facts, total) ->
                                    scored predicted (facts |> List.map _.FactId |> String.concat "+") total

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

            let report = {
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
                                CalculationDeclaration.renderIn declaration.Rounding.Places declaration.Format e
                            | ForecastErrorMeasure.Mape ->
                                CalculationDeclaration.renderIn declaration.Rounding.Places CalculationFormat.Percent e

                        sprintf
                            "%s %s over %d periods"
                            (ForecastDeclaration.measureName declaration)
                            shown
                            (List.length landed))
            }

            return report, List.zip pairs errors
        }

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
                let prefix = declaration.Name + "@"

                let! report, _ =
                    measure
                        declaration
                        (fun identity -> identity.StartsWith prefix)
                        store
                        disclosure
                        scope
                        principal
                        surface
                        request

                return Ok report
        }

// ─── A model line's rolling accuracy, its assessment and its evolution ───
//
// A line's forecasts are kept by its monitor: every assessment forecasts each
// watched series from the period before the one in progress, through
// `forecast_with_model`'s own path, and asserts the points as forecast facts
// whose method names `<line>@<promotion>`. Nothing else is kept, and nothing
// kept is ever retracted.
//
// **Supersession is a read-time selection by the line's history.** The
// forecasts in force are the ones made under a promotion of the artifact the
// line names now (`ModelLine.promotionsOf`): a promotion of a new artifact
// takes the earlier artifact's forecasts out of force without writing
// anything, and a rollback, which promotes the earlier artifact anew, brings
// them back by the same selection. The rolling accuracy reads only the
// forecasts in force; the evolution reads them all, and says which are.
//
// **The evaluation record is the assessment.** An evaluation run is keyed by
// an artifact and a scored holdout vintage, and the rolling accuracy is
// scored over no vintage: it pairs kept forecast facts with the actual facts
// that landed. So the assessment is its own record kind
// (`ModelLineAssessment`), naming the artifact in force, the window and every
// pair it scored, which the fact base re-derives.

/// One forecast a line made for a target period, at one as-of.
type ModelForecastEvolutionPoint = {
    /// When the forecast was kept: the forecast fact's transaction time.
    AsOf: Instant
    FactId: string
    /// The line entry whose artifact made it, and that artifact.
    Promotion: int
    ArtifactKey: string option
    /// The forecast in the metric's units; `None` when withheld or not a
    /// number.
    Value: decimal option
    /// The policy that withholds it at the surface, when one does.
    Withheld: string option
    /// Made by the artifact the line names now.
    InForce: bool
}

/// How a line's forecast of one period moved: one point per as-of, oldest
/// first.
type ModelForecastEvolution = {
    Line: string
    Series: ForecastSeries
    /// The target period, in the line's grain.
    Period: string
    Points: ModelForecastEvolutionPoint list
}

/// What an assessment runs over.
type ModelLineMonitoringDeps = {
    /// The allowlist and its substrate: the forecasts are scored through it,
    /// and its `Monitoring` store holds the records.
    Models: BoundModelForecasts
    Facts: IFactStore
    Disclosure: IFactDisclosureGate
    Metrics: Grounding.IMetricRegistry option
    /// The refresh policies whose staleness limits the assessments read.
    RefreshPolicies: ModelLineRefreshPolicy list
    /// Their substrate; `None` judges no line stale.
    Refresh: ModelLineRefreshDeps option
}

/// The monitors a deployment declares, and how their substrate is built from
/// the container.
type ModelLineMonitorsDeclaration = {
    Monitors: ModelLineMonitor list
    Deps: IServiceProvider -> ModelLineMonitoringDeps
}

/// A model line's rolling accuracy, its assessment and its forecast
/// evolution.
[<RequireQualifiedAccess>]
module ModelLineAccuracy =

    /// The principal an assessment forecasts, keeps and measures as.
    [<Literal>]
    let Actor = "model-line-monitor"

    /// The index of the period of `grain` holding `at`.
    let internal periodOf (grain: ForecastPeriod) (at: DateTime) : int64 =
        let day = at.Ticks / TimeSpan.TicksPerDay

        match grain with
        | ForecastPeriod.Day -> day
        | ForecastPeriod.IsoWeek -> day / 7L
        | ForecastPeriod.Month -> int64 at.Year * 12L + int64 (at.Month - 1)
        | ForecastPeriod.Quarter -> int64 at.Year * 4L + int64 ((at.Month - 1) / 3)
        | ForecastPeriod.Year -> int64 at.Year

    let private lineDeps (deps: ModelForecastDeps) : ModelLineDeps = {
        Registry = deps.Registry
        Lines = deps.Lines
        Audit = deps.Audit
        Now = deps.Now
    }

    /// The line's history, when it has one.
    let private lineOf (deps: ModelForecastDeps) (scopeId: string) (line: string) = async {
        match! deps.Lines.Get(scopeId, line) with
        | Ok found -> return Ok found
        | Error e -> return Error(ModelLineStoreError.describe e)
    }

    /// The promotion a kept forecast's identity names, when it names `line`.
    let private promotionOf (line: string) (identity: string) : int option =
        let prefix = line + "@"

        if identity.StartsWith prefix then
            match Int32.TryParse(identity.Substring prefix.Length, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, n -> Some n
            | _ -> None
        else
            None

    /// The identities in force on `line` now: every promotion of the
    /// artifact it names, and the artifact and its current promotion.
    let private inForce (history: ModelLine option) =
        match history with
        | None -> Set.empty, None, None
        | Some line ->
            match ModelLine.current line, List.tryLast line.History with
            | Some key, Some latest ->
                (ModelLine.promotionsOf key line
                 |> List.map (sprintf "%s@%d" line.Name)
                 |> Set.ofList),
                Some key,
                Some latest.Sequence
            | _ -> Set.empty, None, None

    /// Forecast `series` on `entry`'s line from the period before the one in
    /// progress, and keep it: the facts asserted, or why not.
    let private keep
        (deps: ModelLineMonitoringDeps)
        (scope: ResolvedScope)
        (entry: ModelForecastLine)
        (horizon: int)
        (now: DateTimeOffset)
        (series: ForecastSeries)
        : Async<Result<string list, string>> =
        async {
            let after =
                ForecastPeriodIndex.label entry.Period (periodOf entry.Period now.UtcDateTime - 1L)

            match!
                ModelForecasts.compute
                    deps.Models
                    deps.Facts
                    deps.Disclosure
                    scope
                    Actor
                    entry.Line
                    series
                    after
                    horizon
            with
            | Error refusal -> return Error(ModelForecastRefusal.describe refusal)
            | Ok record ->
                match!
                    ForecastFacts.assertRecordAs
                        (sprintf "%s:%s" Actor entry.Line)
                        now.UtcDateTime
                        deps.Facts
                        deps.Disclosure
                        deps.Metrics
                        scope
                        Actor
                        record.Record
                with
                | Error reason -> return Error reason
                | Ok asserted -> return Ok(asserted.Facts |> List.map _.FactId)
        }

    /// Assess `monitor`'s line at the clock's now: keep its forecast of every
    /// watched series, measure the forecasts in force kept in the window,
    /// read the line's freshness, and record the assessment and the flag it
    /// leaves (`ModelLineMonitoring.judge`). `Error` when the assessment
    /// could not run at all; every judgment is recorded.
    let assess
        (deps: ModelLineMonitoringDeps)
        (scope: ResolvedScope)
        (monitor: ModelLineMonitor)
        : Async<Result<ModelLineAssessment, string>> =
        async {
            let models = deps.Models
            let line = monitor.Line

            match
                models.Allow |> List.tryFind (fun e -> e.Line = line),
                models.Deps.Monitoring,
                ModelLineMonitoring.malformed [ monitor ]
            with
            | _, _, problem :: _ -> return Error problem
            | None, _, _ ->
                return
                    Error(
                        ModelForecastRefusal.describe (
                            ModelForecastRefusal.NotAllowlisted(line, models.Allow |> List.map _.Line)
                        )
                    )
            | Some _, None, _ -> return Error "no monitoring store is composed for the model lines"
            | Some entry, Some records, [] ->
                let now = models.Deps.Now()
                let scopeId = scope.ScopeId

                let! kept =
                    monitor.Series
                    |> List.map (keep deps scope entry monitor.Horizon now)
                    |> Async.Sequential

                match! lineOf models.Deps scopeId line with
                | Error reason -> return Error reason
                | Ok history ->
                    let accepted, artifactKey, promotion = inForce history

                    let declaration =
                        ModelForecasts.declarationOf entry (promotion |> Option.defaultValue 0)

                    let windowFrom = now - monitor.Window

                    let! measured =
                        monitor.Series
                        |> List.map (fun series ->
                            ForecastAccuracy.measure
                                declaration
                                accepted.Contains
                                deps.Facts
                                deps.Disclosure
                                scope
                                Actor
                                FactToolResult
                                {
                                    Forecast = line
                                    Series = series
                                    AsOfFrom = windowFrom.UtcDateTime
                                    AsOfTo = now.UtcDateTime
                                    ActualMethod = None
                                })
                        |> Async.Sequential

                    let landed = [
                        for (report, pairs) in measured do
                            for pair, exact in pairs do
                                match pair.Actual, exact with
                                | ForecastActual.Landed(actualId, _, rounded, _), Some e ->
                                    yield
                                        {
                                            Subject = Fact.subjectRendering report.Series.Subject
                                            Period = pair.Period
                                            ForecastFactId = pair.ForecastFactId
                                            ActualFactId = actualId
                                            Error = rounded
                                        },
                                        e
                                | _ -> ()
                    ]

                    let error =
                        match landed with
                        | [] -> None
                        | _ ->
                            ForecastDeclaration.divide
                                (ForecastDeclaration.sum (landed |> List.map snd))
                                (ForecastDeclaration.int' (int64 (List.length landed)))
                            |> Option.bind (CalculationDeclaration.round entry.Rounding)

                    let verdict =
                        match error with
                        | Some e when List.length landed >= monitor.MinimumPaired ->
                            if e > monitor.Band then
                                ModelLineAccuracyVerdict.OutsideBand
                            else
                                ModelLineAccuracyVerdict.InsideBand
                        | _ -> ModelLineAccuracyVerdict.Insufficient

                    let! freshness = async {
                        match deps.Refresh, deps.RefreshPolicies |> List.tryFind (fun p -> p.Line = line) with
                        | Some refresh, Some policy ->
                            match! ModelLineRefresh.freshness refresh scopeId policy with
                            | Ok f -> return Ok(Some(f, policy.StalenessLimit))
                            | Error e -> return Error(ModelLineRefreshError.describe e)
                        | _ -> return Ok None
                    }

                    match freshness with
                    | Error reason -> return Error reason
                    | Ok freshness ->
                        let! before = ModelLineMonitoring.flagInForce records scopeId line

                        let assessment: ModelLineAssessment = {
                            RecordId = ModelLineMonitoring.assessmentId scopeId line now
                            ScopeId = scopeId
                            Line = line
                            ArtifactKey = artifactKey
                            Promotion = promotion
                            AssessedAt = now
                            WindowFrom = windowFrom
                            Band = monitor.Band
                            MinimumPaired = monitor.MinimumPaired
                            Pairs = landed |> List.map fst
                            Error = error
                            Accuracy = verdict
                            DataAsOf = freshness |> Option.bind (fst >> _.DataAsOf)
                            StalenessLimit = freshness |> Option.bind snd
                            Stale = freshness |> Option.exists (fun (f, limit) -> limit.IsSome && f.Stale)
                            FlaggedSince = ModelLineMonitoring.judge monitor.Clearance before verdict now
                            Kept =
                                kept
                                |> Array.toList
                                |> List.collect (function
                                    | Ok ids -> ids
                                    | Error _ -> [])
                            Notes =
                                List.zip monitor.Series (Array.toList kept)
                                |> List.choose (fun (series, result) ->
                                    match result with
                                    | Ok _ -> None
                                    | Error reason ->
                                        Some(
                                            sprintf
                                                "%s of %s not kept: %s"
                                                series.Metric
                                                (Fact.subjectRendering series.Subject)
                                                reason
                                        ))
                        }

                        return! ModelLineMonitoring.record records models.Deps.Audit Actor assessment
        }

    /// How `line`'s forecast of `series` for `period` moved: every kept
    /// forecast of it, one point per as-of, as `principal` may see it at
    /// `surface`, each saying whether it is in force.
    let evolution
        (models: BoundModelForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (line: string)
        (series: ForecastSeries)
        (period: string)
        : Async<Result<ModelForecastEvolution, ModelForecastRefusal>> =
        async {
            match models.Allow |> List.tryFind (fun e -> e.Line = line) with
            | None -> return Error(ModelForecastRefusal.NotAllowlisted(line, models.Allow |> List.map _.Line))
            | Some entry when entry.Metric <> series.Metric ->
                return Error(ModelForecastRefusal.MetricMismatch(line, series.Metric, entry.Metric))
            | Some entry ->
                match ForecastPeriodIndex.tryParse entry.Period period with
                | None ->
                    return
                        Error(
                            ModelForecastRefusal.MalformedRequest(
                                sprintf "'%s' is not a period in model line '%s''s grain" period line
                            )
                        )
                | Some target ->
                    match! lineOf models.Deps scope.ScopeId line with
                    | Error reason -> return Error(ModelForecastRefusal.ScoringFailed(line, reason))
                    | Ok history ->
                        let accepted, _, _ = inForce history

                        let artifactOf (promotion: int) =
                            history
                            |> Option.bind (fun h -> h.History |> List.tryFind (fun e -> e.Sequence = promotion))
                            |> Option.map _.ArtifactKey

                        let! listing =
                            store.Query(
                                scope,
                                {
                                    FactQuery.all with
                                        Subject = Some series.Subject
                                        Metric = Some(MetricRef series.Metric)
                                        IncludeSuperseded = true
                                }
                            )
                            |> FactStoreResult.orRaiseAsync

                        let superseded = listing |> List.choose _.Supersedes |> Set.ofList

                        let made =
                            listing
                            |> List.filter (fun fact ->
                                not (superseded.Contains fact.FactId)
                                && ForecastFacts.isForecast fact
                                && ForecastPeriodIndex.ofExtent entry.Period fact.Period = Some target)
                            |> List.choose (fun fact ->
                                ForecastFacts.identityOf fact.Method
                                |> Option.bind (fun identity ->
                                    promotionOf line identity |> Option.map (fun p -> fact, identity, p)))
                            |> List.sortBy (fun (fact, _, _) -> fact.AsOf)

                        let! verdicts =
                            disclosure.Check(scope, principal, surface, made |> List.map (fun (f, _, _) -> f.FactId))

                        return
                            Ok {
                                Line = line
                                Series = series
                                Period = ForecastPeriodIndex.label entry.Period target
                                Points =
                                    made
                                    |> List.map (fun (fact, identity, promotion) ->
                                        let withheld =
                                            match verdicts.TryFind fact.FactId with
                                            | Some FactDisclosable -> None
                                            | Some(FactNotDisclosable policyRef) -> Some policyRef
                                            | None -> Some "unknown-fact"

                                        {
                                            AsOf = fact.AsOf
                                            FactId = fact.FactId
                                            Promotion = promotion
                                            ArtifactKey = artifactOf promotion
                                            Value =
                                                match withheld, fact.Value with
                                                | None, Scalar d -> Some(DecimalText.toDecimal d)
                                                | _ -> None
                                            Withheld = withheld
                                            InForce = accepted.Contains identity
                                        })
                            }
        }

/// What a monitoring job carries: the line to assess.
type ModelLineMonitorJobPayload = { Line: string }

/// The job that assesses a line. A deployment schedules it on a cadence of
/// its own (`registrationFor` with a cron trigger) and registers its handler
/// at startup (`hostedService`).
[<RequireQualifiedAccess>]
module ModelLineMonitorJob =

    /// The scheduler handler name.
    [<Literal>]
    let HandlerName = "_facts.model-line-monitor"

    /// The job for one line under `trigger`. Idempotency keys on the line and
    /// `cause`, so a replayed cause coalesces.
    let registrationFor (scopeId: string) (line: string) (cause: string) (trigger: Trigger) : JobRegistration = {
        ScopeId = scopeId
        Handler = HandlerName
        Payload = JobPayload.serialise { Line = line }
        Trigger = trigger
        Idempotency =
            Some {
                Key =
                    sprintf
                        "model-line-monitor-%s"
                        ((CanonicalFrame.digest [ "model-line-monitor"; line; cause ]).Substring(0, 24))
                TtlSeconds = 3600
            }
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = Some line
        Precision = JobPrecision.Minute
        CreatedBy = ModelLineAccuracy.Actor
        Tags = Map.ofList [ "origin", "model-line-monitor"; "line", line ]
    }

    /// The job: assess the payload's line under the job's resolved scope. An
    /// assessment that records succeeds, whatever it found; one that could
    /// not run is retried.
    let job (monitors: ModelLineMonitor list) (deps: ModelLineMonitoringDeps) : RunJob<ModelLineMonitorJobPayload> =
        RunJob.ofPayload HandlerName (fun ctx payload -> async {
            match monitors |> List.tryFind (fun m -> m.Line = payload.Line) with
            | None -> return Error(RunFailure.Terminal(sprintf "no monitor is declared for line '%s'" payload.Line))
            | Some _ when ctx.Scope.IsAnonymous ->
                return
                    Error(
                        RunFailure.Terminal
                            "a model line assessment must run under a resolved scope; this one runs anonymous"
                    )
            | Some monitor ->
                match! ModelLineAccuracy.assess deps ctx.Scope monitor with
                | Ok _ -> return Ok()
                | Error reason -> return Error(RunFailure.Retryable reason)
        })

    /// Register the job handler with the composed scheduler at startup.
    let hostedService
        (declaration: ModelLineMonitorsDeclaration)
        (sp: IServiceProvider)
        : Microsoft.Extensions.Hosting.IHostedService =
        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync(_ct) =
                match sp.GetService(typeof<IJobScheduler>) with
                | :? IJobScheduler as scheduler ->
                    let logger = sp.GetRequiredService<ILogger>()

                    scheduler.RegisterHandler(
                        HandlerName,
                        RunJob.handler logger (job declaration.Monitors (declaration.Deps sp))
                    )
                | _ -> ()

                Threading.Tasks.Task.CompletedTask

            member _.StopAsync(_ct) = Threading.Tasks.Task.CompletedTask
        }