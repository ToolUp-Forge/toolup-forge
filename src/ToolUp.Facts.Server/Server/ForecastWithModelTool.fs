// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open System
open System.Globalization
open System.Numerics
open System.Text.Json
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── Forecasts from an approved, Compute-native model ───────────────────
//
// `forecast_with_model` is the assistant's door onto the model registry. It
// takes a model line, a series and a horizon, and states nothing the gate
// cannot re-derive:
//
//  - the line must be on the deployment's allowlist
//    (`FactsComposeOptions.ModelForecasts`); an empty allowlist offers no
//    tool at all;
//  - the line is resolved at the request's as-of (`ModelLines.resolve`); a
//    vacant line, and one whose artifact was retired outside it, are refused
//    by name;
//  - the artifact must be `Approved`, and its provider must be the Compute
//    fit provider: an artifact of any other provider is refused even when
//    approved and allowlisted, because the gate could not score it again;
//  - every input is a Fact of the series' subject at the period ahead, read
//    through the disclosure gate: an input the caller may not see, or one
//    whose restriction the forecast would inherit, is refused, naming the
//    Fact and the ref a kept forecast of the same inputs is denied under,
//    never its value, unless the routine declared for a forecast's operation
//    admits it (`DerivedFigure.judgeAt`);
//  - the model is never extrapolated: every value the score reads must lie
//    inside the support the artifact declares (`FitSupport`), and an input
//    outside it is refused, naming the input, the bound it crossed and the
//    line. For an input the answering surface withholds, the refusal and the
//    certificate name which way it lay and the policy, and never the bound,
//    a value of a series that surface may not disclose. An artifact in the
//    earlier format declares no support, and its line is refused until it
//    is refitted.
//
// The frame scored for each period ahead is `subject`, `period_from`,
// `period_to` and one decimal column per declared input metric, scored with
// `Predict` over the artifact's stored coefficients
// (`ComputeFitModelProvider.predictWith`). The forecast is a `fcst:`
// reference like a declared forecast's, written
// `fcst:<line>@<promotion>/<series>/<after>..<after>/<horizon>/<as-of>/<address>`:
// the promotion is the line entry that made the artifact current, the as-of
// is the latest of that promotion and the inputs' transaction times, and the
// content address covers the artifact's composite key. The gate scores it
// again through the same function, so its bytes equal the tool's.
//
// A line its monitoring has suspended (`ModelLineMonitoring.status`) still
// forecasts in the conversation, every point's rendering carrying the
// warning, and the gate refuses its reference at every surface that
// publishes beyond the conversation, naming the reason and its date.
//
// A model-backed forecast states no prediction interval: the stored
// coefficients carry no covariance, so `Predict` over them gives point
// estimates. It states its fit's residual standard error instead (`fit
// sigma`), and a surface that requires an interval refuses it, as it refuses
// any interval-less forecast.

/// One model line a deployment allows the assistant to forecast with.
type ModelForecastLine = {
    /// The model line's name (`ModelLine.nameProblem` holds it).
    Line: string
    /// The metric the line forecasts: the series' metric.
    Metric: string
    /// The grain of the periods ahead.
    Period: ForecastPeriod
    /// The most periods ahead a forecast reaches: 1 or more.
    MaximumHorizon: int
    /// The metric ids read as the model's input columns, each the Fact of the
    /// series' subject at the period ahead. None for a model that reads only
    /// the period columns.
    Inputs: string list
    /// The word a forecast is always stated with (`Forecast`).
    Label: string
    /// The precision of every point and of the fit sigma.
    Rounding: CalculationRounding
    /// How a point is shown.
    Format: CalculationFormat
}

/// The substrate `forecast_with_model` and the gate read.
type ModelForecastDeps = {
    Registry: IModelRegistry
    Lines: IModelLineStore
    /// Where the Compute fit provider keeps its artifacts.
    Artifacts: IDataObjectStore
    Audit: IAuditLog
    /// The compute budget a tool's scoring call is charged to; `None`
    /// charges nothing. The gate's re-score is never charged.
    Budget: ComputeBudgetGuard option
    Now: unit -> DateTimeOffset
    /// Where the lines' monitoring keeps its assessments and clearances
    /// (`ModelLineMonitoring`). A suspended line's forecast is refused at a
    /// surface that publishes beyond the conversation and stated with its
    /// warning in it. `None`: no line is monitored, and none is suspended.
    Monitoring: IDataObjectStore option
}

/// The model lines a deployment allows (`FactsComposeOptions.ModelForecasts`),
/// and how their substrate is built from the container.
type ModelForecastsDeclaration = {
    /// The allowlist. Empty: the tool is not offered (default deny).
    Allow: ModelForecastLine list
    Deps: IServiceProvider -> ModelForecastDeps
}

/// The allowlist with its substrate resolved: what the gate holds.
type BoundModelForecasts = {
    Allow: ModelForecastLine list
    Deps: ModelForecastDeps
}

/// Why a model-backed forecast was refused, by the tool or by the gate. The
/// one wording (`ModelForecastRefusal.describe`) is what a chat and a report
/// both state.
[<RequireQualifiedAccess>]
type ModelForecastRefusal =
    | NotAllowlisted of line: string * allowed: string list
    | LineRefused of ModelLineRefusal
    | VacantLine of line: string * vacancy: ModelLineVacancy
    | ArtifactUnavailable of artifactKey: string * reason: string
    | Retired of artifactKey: string
    | NotApproved of artifactKey: string * status: string
    | ExternalProvider of artifactKey: string * provider: string
    | MetricMismatch of line: string * metric: string * declared: string
    | HorizonOverCap of line: string * horizon: int * cap: int
    /// An input the surface withholds, or whose restriction the forecast
    /// would inherit, that nothing clears, and the ref the gate refused it
    /// under. One case and one wording for both.
    | InputWithheld of metric: string * factId: string * policyRef: string
    | InputMissing of metric: string * period: string
    | CompetingInputs of metric: string * period: string * factIds: string list
    | InputNotANumber of factId: string
    /// The artifact records no support: its line needs a refit.
    | NoSupport of line: string * artifactKey: string
    /// A value the score reads lies outside the artifact's declared support.
    | OutsideSupport of line: string * breach: FitSupportBreach
    | NoFitSigma of artifactKey: string
    | ScoringFailed of line: string * reason: string
    | BudgetDenied of reason: string
    | MalformedRequest of reason: string
    | MalformedReference of reference: string
    | AddressMismatch of reference: string

[<RequireQualifiedAccess>]
module ModelForecastRefusal =
    /// The refusal's wording, in chat and in reports alike.
    let describe (refusal: ModelForecastRefusal) : string =
        match refusal with
        | ModelForecastRefusal.NotAllowlisted(line, []) ->
            sprintf "model line '%s' is not allowlisted; this deployment allows no model line" line
        | ModelForecastRefusal.NotAllowlisted(line, allowed) ->
            sprintf "model line '%s' is not allowlisted; the allowed lines are %s" line (String.concat ", " allowed)
        | ModelForecastRefusal.LineRefused refusal -> ModelLineRefusal.describe refusal
        | ModelForecastRefusal.VacantLine(line, ModelLineVacancy.RetiredOutsideLine key) ->
            sprintf
                "model line '%s' names artifact '%s', which was retired outside the line; nothing is forecast from it"
                line
                key
        | ModelForecastRefusal.VacantLine(line, vacancy) ->
            sprintf "model line '%s' is vacant: %s" line (ModelLineVacancy.describe vacancy)
        | ModelForecastRefusal.ArtifactUnavailable(key, reason) ->
            sprintf "model artifact '%s' is unavailable: %s" key reason
        | ModelForecastRefusal.Retired key -> sprintf "model artifact '%s' is retired" key
        | ModelForecastRefusal.NotApproved(key, status) ->
            sprintf "model artifact '%s' is '%s'; only an approved artifact forecasts" key status
        | ModelForecastRefusal.ExternalProvider(key, provider) ->
            sprintf
                "model artifact '%s' was fitted by provider '%s'; only a %s artifact, which the gate scores again, forecasts"
                key
                provider
                ComputeFitModelProvider.Kind
        | ModelForecastRefusal.MetricMismatch(line, metric, declared) ->
            sprintf "model line '%s' forecasts '%s', not '%s'" line declared metric
        | ModelForecastRefusal.HorizonOverCap(line, horizon, cap) ->
            sprintf "model line '%s' reaches at most %d periods ahead, and %d were asked for" line cap horizon
        | ModelForecastRefusal.InputWithheld(metric, id, policyRef) ->
            sprintf
                "input '%s' is not disclosable here: fact '%s' is withheld under policy %s, and a withheld input is never filled in"
                metric
                id
                policyRef
        | ModelForecastRefusal.InputMissing(metric, period) ->
            sprintf "input '%s' has no fact for %s; a missing input is never filled in" metric period
        | ModelForecastRefusal.CompetingInputs(metric, period, ids) ->
            sprintf "input '%s' has more than one fact for %s (%s)" metric period (String.concat ", " ids)
        | ModelForecastRefusal.InputNotANumber id -> sprintf "the input fact '%s' is not a single number" id
        | ModelForecastRefusal.NoSupport(line, key) ->
            sprintf
                "model line '%s' names artifact '%s', which declares no support: it records nothing of the inputs it was trained on, so the line needs a refit before it forecasts"
                line
                key
        | ModelForecastRefusal.OutsideSupport(line, breach) ->
            sprintf
                "model line '%s' is not forecast outside its training: %s; a model is never extrapolated past its support"
                line
                (FitSupport.describe breach)
        | ModelForecastRefusal.NoFitSigma key ->
            sprintf "model artifact '%s' states no fit sigma, so its forecast could not state its uncertainty" key
        | ModelForecastRefusal.ScoringFailed(line, reason) ->
            sprintf "model line '%s' could not be scored: %s" line reason
        | ModelForecastRefusal.BudgetDenied reason -> sprintf "the compute budget refused the scoring: %s" reason
        | ModelForecastRefusal.MalformedRequest reason -> reason
        | ModelForecastRefusal.MalformedReference reference ->
            sprintf "'%s' is not a model forecast reference" reference
        | ModelForecastRefusal.AddressMismatch reference ->
            sprintf "reference '%s' does not match the forecast its model line states" reference

/// A model-backed forecast: the record the gate's pure check reads, and the
/// line, promotion and artifact it was scored with.
type ModelForecastRecord = {
    Record: ForecastRecord
    Line: string
    /// The sequence of the line entry that made the artifact current.
    Promotion: int
    Artifact: FitCompositeKey
    /// The support the artifact declares, every input of which the scored
    /// values lay inside.
    Support: FitInputSupport list
}

/// The gate's reading of a model-backed `fcst:` reference.
type ModelForecastCheck =
    /// Scored again from the line and the inputs as they are now: the same
    /// address.
    | ModelForecastHolds of ModelForecastRecord
    /// Valid as known at its as-of; since then the line moved or an input was
    /// revised. The successor is the reference the forecast has now.
    | ModelForecastMoved of successor: string option
    /// An input may not be disclosed at the surface, or the line is
    /// suspended from it (`ModelLineSuspension.policyRef`).
    | ModelForecastWithheld of policyRef: string
    /// Anything else, named.
    | ModelForecastRefused of ModelForecastRefusal

[<RequireQualifiedAccess>]
module ModelForecasts =

    /// The tool's name.
    [<Literal>]
    let ToolName = "forecast_with_model"

    /// The compute-budget surface a scoring call is admitted at.
    [<Literal>]
    let BudgetSurface = ComputeBudgetSurface.ModelForecast

    /// The frame's subject column.
    [<Literal>]
    let SubjectColumn = "subject"

    /// The frame's period-start column.
    [<Literal>]
    let PeriodFromColumn = "period_from"

    /// The frame's period-end column.
    [<Literal>]
    let PeriodToColumn = "period_to"

    /// The fit diagnostic a forecast states as its uncertainty.
    [<Literal>]
    let SigmaDiagnostic = "sigma"

    let private reserved = set [ SubjectColumn; PeriodFromColumn; PeriodToColumn ]

    /// Every problem with an allowlist: a line name `ModelLine.nameProblem`
    /// refuses, a line allowed twice, an empty metric, label or input, an
    /// input named like a frame column or named twice, and a maximum horizon
    /// below 1.
    let malformed (allow: ModelForecastLine list) : string list = [
        for line, count in allow |> List.countBy _.Line do
            if count > 1 then
                yield sprintf "model line '%s' is allowed more than once" line

        for entry in allow do
            let line = entry.Line

            match ModelLine.nameProblem line with
            | Some reason -> yield sprintf "'%s' cannot name a model line: %s" line reason
            | None -> ()

            if String.IsNullOrWhiteSpace entry.Metric then
                yield sprintf "model line '%s' names no metric" line

            if String.IsNullOrWhiteSpace entry.Label then
                yield sprintf "model line '%s' has no label" line

            if entry.MaximumHorizon < 1 then
                yield
                    sprintf
                        "model line '%s' reaches %d periods ahead; a maximum horizon is 1 or more"
                        line
                        entry.MaximumHorizon

            for input in entry.Inputs do
                if String.IsNullOrWhiteSpace input then
                    yield sprintf "model line '%s' names an empty input" line
                elif reserved.Contains input then
                    yield sprintf "model line '%s' names input '%s', which is a frame column" line input

            for input, count in entry.Inputs |> List.countBy id do
                if count > 1 then
                    yield sprintf "model line '%s' names input '%s' more than once" line input
    ]

    /// The allowlist with its substrate built from `services`.
    let bind (services: IServiceProvider) (declared: ModelForecastsDeclaration) : BoundModelForecasts = {
        Allow = declared.Allow
        Deps = declared.Deps services
    }

    /// The allowed line `name`.
    let private allowed (allow: ModelForecastLine list) (name: string) =
        match allow |> List.tryFind (fun e -> e.Line = name) with
        | Some entry -> Ok entry
        | None -> Error(ModelForecastRefusal.NotAllowlisted(name, allow |> List.map _.Line))

    /// Is `name` an allowed line?
    let allows (models: BoundModelForecasts) (name: string) : bool =
        models.Allow |> List.exists (fun e -> e.Line = name)

    /// The declaration a model-backed record is stated under: the line as its
    /// name and the promotion as its version, so a kept forecast's method
    /// names the line, never the composite key.
    let internal declarationOf (entry: ModelForecastLine) (promotion: int) : ForecastDeclaration = {
        Name = entry.Line
        Version = promotion
        Method = ForecastMethod.ModelLine
        Metrics = [ entry.Metric ]
        Period = entry.Period
        MinimumHistory = 0
        MaximumHorizon = entry.MaximumHorizon
        MaximumHorizonFraction = 1m
        StructuralBreaks = []
        ErrorMeasure = ForecastErrorMeasure.Mae
        Label = entry.Label
        Rounding = entry.Rounding
        Format = entry.Format
        Events = []
        IntervalLevel = None
    }

    let private lineDeps (deps: ModelForecastDeps) : ModelLineDeps = {
        Registry = deps.Registry
        Lines = deps.Lines
        Audit = deps.Audit
        Now = deps.Now
    }

    /// A kernel figure in the declared display units, rounded once.
    let private display (entry: ModelForecastLine) (value: decimal) : decimal option =
        let m, s = ForecastDeclaration.scaling entry.Format

        CalculationDeclaration.round
            entry.Rounding
            (ForecastDeclaration.mul (CalculationDeclaration.rational value) (m, s))

    let private decimalOf (value: DatasetValue) : decimal option =
        match value with
        | DatasetValue.Float f when Double.IsFinite f && abs f < 7.9e27 -> Some(decimal f)
        | DatasetValue.Int i -> Some(decimal i)
        | DatasetValue.Decimal digits ->
            match Decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, d -> Some d
            | _ -> None
        | _ -> None

    let private stamp (t: DateTime) =
        DatasetValue.Timestamp(DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)))

    let private collect (results: Result<'a, 'e> list) : Result<'a list, 'e> =
        results
        |> List.fold
            (fun acc r ->
                match acc, r with
                | Error e, _ -> Error e
                | Ok xs, Ok x -> Ok(xs @ [ x ])
                | Ok _, Error e -> Error e)
            (Ok [])

    /// Each input metric's Fact at each period ahead (`targets`), as the store
    /// holds them `asOf` (`None`: now), every one present, a single number and,
    /// at every one of `surfaces`, disclosable with nothing for the forecast to
    /// inherit, or admitted there through the declared routine for a
    /// forecast's operation, decided at `version` of it
    /// (the line and its promotion, as a kept forecast's method names them;
    /// `DerivedFigure.judgeAt`); in input order, then period order, with what
    /// each surface admitted.
    let private readInputs
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surfaces: FactEgressSurface list)
        (entry: ModelForecastLine)
        (version: string)
        (series: ForecastSeries)
        (targets: int64 list)
        (asOf: DateTime option)
        : Async<
              Result<(string * Fact list) list * (FactEgressSurface * DeclassifiedInput list) list, ModelForecastRefusal>
           >
        =
        async {
            let grain = entry.Period
            let first, last = List.head targets, List.last targets

            let! read =
                entry.Inputs
                |> List.map (fun metric -> async {
                    let query = {
                        FactQuery.all with
                            Subject = Some series.Subject
                            Metric = Some(MetricRef metric)
                            PeriodOverlaps =
                                Some {
                                    From = Instant.ofDateTime (ForecastPeriodIndex.start grain first)
                                    To = Instant.ofDateTime (ForecastPeriodIndex.start grain (last + 1L))
                                    Label = None
                                }
                            AsOf = asOf
                    }

                    let! facts = store.Query(scope, query) |> FactStoreResult.orRaiseAsync

                    return
                        metric,
                        facts
                        |> List.filter (NarrativeForecasts.isAssertedForecast >> not)
                        |> List.choose (fun fact ->
                            ForecastPeriodIndex.ofExtent grain fact.Period
                            |> Option.filter (fun i -> i >= first && i <= last)
                            |> Option.map (fun i -> i, fact))
                })
                |> Async.Sequential

            let ids =
                read |> Array.toList |> List.collect (snd >> List.map (fun (_, f) -> f.FactId))

            let! judged =
                DerivedFigure.judgeAt disclosure scope principal surfaces NarrativeForecasts.FactOperationId version ids

            let metricOf (id: string) =
                read
                |> Array.tryPick (fun (metric, points) ->
                    if points |> List.exists (fun (_, f) -> f.FactId = id) then
                        Some metric
                    else
                        None)
                |> Option.defaultValue ""

            let label = ForecastPeriodIndex.label grain

            match judged with
            | Error(id, policyRef) -> return Error(ModelForecastRefusal.InputWithheld(metricOf id, id, policyRef))
            | Ok admitted ->
                return
                    read
                    |> Array.toList
                    |> List.map (fun (metric, points) ->
                        targets
                        |> List.map (fun i ->
                            match points |> List.filter (fun (j, _) -> j = i) with
                            | [] -> Error(ModelForecastRefusal.InputMissing(metric, label i))
                            | [ _, fact ] ->
                                match fact.Value with
                                | Scalar _ -> Ok fact
                                | Absent _ -> Error(ModelForecastRefusal.InputMissing(metric, label i))
                                | _ -> Error(ModelForecastRefusal.InputNotANumber fact.FactId)
                            | many ->
                                Error(
                                    ModelForecastRefusal.CompetingInputs(
                                        metric,
                                        label i,
                                        many |> List.map (fun (_, f) -> f.FactId)
                                    )
                                ))
                        |> collect
                        |> Result.map (fun facts -> metric, facts))
                    |> collect
                    |> Result.map (fun inputs -> inputs, admitted)
        }

    /// The scored frame: one row per period ahead.
    let private frame
        (entry: ModelForecastLine)
        (series: ForecastSeries)
        (targets: int64 list)
        (inputs: (string * Fact list) list)
        : Result<DatasetSchema * DatasetRow list, ModelForecastRefusal> =
        let grain = entry.Period

        let column name dtype role = {
            Name = name
            DType = dtype
            Nullable = false
            Role = role
        }

        let schema = {
            Columns = [
                column SubjectColumn DatasetDType.Categorical DatasetColumnRole.PanelUnit
                column PeriodFromColumn DatasetDType.Timestamp DatasetColumnRole.PanelPeriod
                column PeriodToColumn DatasetDType.Timestamp DatasetColumnRole.Plain
                for metric, _ in inputs do
                    column metric DatasetDType.Decimal DatasetColumnRole.Plain
            ]
        }

        let cellOf (fact: Fact) =
            match fact.Value with
            | Scalar d ->
                match DatasetDecimal.tryParse d.Text with
                | Some digits -> Ok(DatasetValue.Decimal digits)
                | None -> Error(ModelForecastRefusal.InputNotANumber fact.FactId)
            | _ -> Error(ModelForecastRefusal.InputNotANumber fact.FactId)

        targets
        |> List.mapi (fun k i ->
            inputs
            |> List.map (fun (_, facts) -> cellOf (List.item k facts))
            |> collect
            |> Result.map (fun cells -> {
                Cells =
                    [
                        DatasetValue.Categorical(Fact.subjectRendering series.Subject)
                        stamp (ForecastPeriodIndex.start grain i)
                        stamp (ForecastPeriodIndex.start grain (i + 1L))
                    ]
                    @ cells
            }))
        |> collect
        |> Result.map (fun rows -> schema, rows)

    /// The artifact `key` on `line` checked for forecasting: approved, not
    /// retired, fitted by the Compute fit provider and declaring a support,
    /// with that support.
    let private artifactOf (deps: ModelForecastDeps) (scopeId: string) (line: string) (key: string) = async {
        match! deps.Registry.Get(scopeId, key) with
        | Error e -> return Error(ModelForecastRefusal.ArtifactUnavailable(key, ModelRegistryError.describe e))
        | Ok artifact when artifact.CompositeKey.ProviderId <> ComputeFitModelProvider.Kind ->
            return Error(ModelForecastRefusal.ExternalProvider(key, artifact.CompositeKey.ProviderId))
        | Ok artifact when artifact.Status = ModelArtifactStatus.Retired ->
            return Error(ModelForecastRefusal.Retired key)
        | Ok artifact when artifact.Status <> ModelArtifactStatus.Approved ->
            return Error(ModelForecastRefusal.NotApproved(key, ModelArtifactStatus.name artifact.Status))
        | Ok artifact ->
            match! ComputeFitModelProvider.support deps.Artifacts scopeId artifact.ArtifactRef with
            | Error refusal ->
                return Error(ModelForecastRefusal.ArtifactUnavailable(key, ComputeFitRefusal.describe refusal))
            | Ok(FitSupport.Undeclared _) -> return Error(ModelForecastRefusal.NoSupport(line, key))
            | Ok(FitSupport.Declared support) -> return Ok(artifact, support)
    }

    /// The forecast of `series` for the `horizon` periods after `after`, from
    /// the artifact `entry`'s line names at `at`, with the inputs as the store
    /// holds them `inputsAsOf` (`None`: now), disclosable at `surfaces`.
    /// A breach of the support is stated as `answering` may state it: with no
    /// value and no bound for an input that surface withholds.
    /// Shared by the tool and the gate, so the gate's bytes are the tool's.
    let private score
        (deps: ModelForecastDeps)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surfaces: FactEgressSurface list)
        (answering: FactEgressSurface)
        (entry: ModelForecastLine)
        (series: ForecastSeries)
        (after: int64)
        (horizon: int)
        (at: DateTimeOffset)
        (inputsAsOf: DateTime option)
        : Async<Result<ModelForecastRecord * (FactEgressSurface * DeclassifiedInput list) list, ModelForecastRefusal>> =
        async {
            let line = entry.Line
            let targets = [ for k in 1..horizon -> after + int64 k ]

            match! ModelLines.resolve (lineDeps deps) scope.ScopeId line at with
            | Error refusal -> return Error(ModelForecastRefusal.LineRefused refusal)
            | Ok(ModelLineResolution.NoCurrentArtifact(_, _, vacancy)) ->
                return Error(ModelForecastRefusal.VacantLine(line, vacancy))
            | Ok(ModelLineResolution.Resolved(_, _, key, promotion)) ->
                match! artifactOf deps scope.ScopeId line key with
                | Error refusal -> return Error refusal
                | Ok(artifact, support) ->
                    match artifact.Diagnostics.TryFind SigmaDiagnostic with
                    | None -> return Error(ModelForecastRefusal.NoFitSigma key)
                    | Some sigma ->
                        let version =
                            ForecastDeclaration.methodVersion (declarationOf entry promotion.Sequence)

                        match!
                            readInputs store disclosure scope principal surfaces entry version series targets inputsAsOf
                        with
                        | Error refusal -> return Error refusal
                        | Ok(inputs, admitted) ->
                            let withheldHere =
                                admitted
                                |> List.filter (fst >> (=) answering)
                                |> List.collect snd
                                |> List.filter _.InputWithheld

                            match
                                frame entry series targets inputs
                                |> Result.bind (fun (schema, rows) ->
                                    match FitSupport.breach support schema rows with
                                    | Some breach ->
                                        Error(
                                            ModelForecastRefusal.OutsideSupport(
                                                line,
                                                FitSupport.redact withheldHere breach
                                            )
                                        )
                                    | None -> Ok(schema, rows))
                            with
                            | Error refusal -> return Error refusal
                            | Ok(schema, rows) ->
                                let context = {
                                    ScopeId = scope.ScopeId
                                    CompositeKey = artifact.CompositeKey
                                    Artifact = artifact.ArtifactRef
                                    Status = artifact.Status
                                    Spec = None
                                    Annotations = artifact.Annotations
                                    // The frame is built in memory and is no
                                    // stored vintage: version 0 names none.
                                    Input = {
                                        ScopeId = scope.ScopeId
                                        DatasetId = ToolName + "/" + line
                                        Version = 0
                                    }
                                }

                                match! ComputeFitModelProvider.predictWith deps.Artifacts context schema rows with
                                | Error refusal ->
                                    return
                                        Error(
                                            ModelForecastRefusal.ScoringFailed(line, ComputeFitRefusal.describe refusal)
                                        )
                                | Ok prediction ->
                                    let failed reason =
                                        Error(ModelForecastRefusal.ScoringFailed(line, reason))

                                    match
                                        prediction.Schema.Columns
                                        |> List.tryFindIndex (fun c -> c.Name = ComputeFitModelProvider.PredictedColumn)
                                    with
                                    | None -> return failed "the scored frame has no prediction"
                                    | Some at ->
                                        let points =
                                            prediction.Rows
                                            |> List.map (fun r ->
                                                List.item at r.Cells |> decimalOf |> Option.bind (display entry))

                                        let rounded4 (f: float) =
                                            if Double.IsFinite f then
                                                Some(Decimal.Round(decimal f, 4, MidpointRounding.ToEven))
                                            else
                                                None

                                        match
                                            points |> List.exists Option.isNone,
                                            Double.IsFinite sigma
                                            |> function
                                                | true -> display entry (decimal sigma)
                                                | false -> None
                                        with
                                        | true, _ ->
                                            return failed "a prediction is not a number this forecast can state"
                                        | _, None -> return Error(ModelForecastRefusal.NoFitSigma key)
                                        | false, Some sigmaShown ->
                                            let inputFacts = inputs |> List.collect snd
                                            let declaration = declarationOf entry promotion.Sequence

                                            let asOf =
                                                (Instant.ofDateTime promotion.RecordedAt.UtcDateTime)
                                                :: (inputFacts |> List.map _.AsOf)
                                                |> List.max

                                            let result = {
                                                Points = points |> List.choose id
                                                Intervals = []
                                                Error = sigmaShown
                                                Fit =
                                                    Some {
                                                        Points =
                                                            artifact.Diagnostics.TryFind "n"
                                                            |> Option.filter Double.IsFinite
                                                            |> Option.map int
                                                            |> Option.defaultValue 0
                                                        RSquared =
                                                            artifact.Diagnostics.TryFind "r2" |> Option.bind rounded4
                                                        Sigma = Some sigmaShown
                                                    }
                                            }

                                            let k = artifact.CompositeKey

                                            let extra = [
                                                "model"
                                                line
                                                k.Hash
                                                k.SpecHash
                                                k.DatasetVersion
                                                string k.Seed
                                                k.ProviderId
                                                k.ProviderVersion
                                            ]

                                            match
                                                ForecastDeclaration.recordWith
                                                    extra
                                                    declaration
                                                    series
                                                    after
                                                    after
                                                    horizon
                                                    asOf
                                                    (inputFacts |> List.map _.FactId)
                                                    []
                                                    result
                                            with
                                            | Error refusal -> return failed (ForecastRefusal.describe refusal)
                                            | Ok record ->
                                                return
                                                    Ok(
                                                        {
                                                            Record = record
                                                            Line = line
                                                            Promotion = promotion.Sequence
                                                            Artifact = k
                                                            Support = support
                                                        },
                                                        admitted
                                                    )
        }

    /// `record` released: its admitted inputs' crossings recorded at each
    /// surface that admitted one (`DerivedFigure.record`), and the record
    /// naming them. A surface that refuses (a declassification budget)
    /// withholds the input under its ref.
    let private released
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (record: ModelForecastRecord, admitted: (FactEgressSurface * DeclassifiedInput list) list)
        : Async<Result<ModelForecastRecord, ModelForecastRefusal>> =
        async {
            match!
                DerivedFigure.record
                    disclosure
                    scope
                    principal
                    NarrativeForecasts.FactOperationId
                    (ForecastDeclaration.methodVersion record.Record.Declaration)
                    record.Record.Reference
                    record.Record.Series.Metric
                    admitted
            with
            | Error(input, policyRef) ->
                return Error(ModelForecastRefusal.InputWithheld(input.Metric, input.FactId, policyRef))
            | Ok() ->
                return
                    Ok {
                        record with
                            Record = {
                                record.Record with
                                    Declassified = DerivedFigure.declassified admitted
                            }
                    }
        }

    /// Why the line `record` was scored on is suspended now; empty when it is
    /// not, or when no monitoring is composed.
    let suspensions (deps: ModelForecastDeps) (scopeId: string) (record: ModelForecastRecord) = async {
        match deps.Monitoring with
        | None -> return []
        | Some store -> return! ModelLineMonitoring.status store scopeId record.Line record.Promotion (deps.Now())
    }

    /// `record` with the warning of `suspended` stated after every point's
    /// rendering, so a conversation shows it beside the number; unchanged
    /// when the line is not suspended. The address is the forecast's and does
    /// not move.
    let warned (suspended: ModelLineSuspension list) (record: ModelForecastRecord) : ModelForecastRecord =
        match suspended with
        | [] -> record
        | _ ->
            let warning = ModelLineSuspension.warning record.Line suspended

            {
                record with
                    Record = {
                        record.Record with
                            Points =
                                record.Record.Points
                                |> List.map (fun p -> {
                                    p with
                                        Rendering = sprintf "%s; %s" p.Rendering warning
                                })
                    }
            }

    /// The tool's path, and why the line is suspended: the request checked
    /// against the allowlist, charged to the compute budget where a guard is
    /// composed, and scored at the request's as-of, reading every input at
    /// the tool-result and the narrative-publication surfaces.
    let private computeWith
        (models: BoundModelForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (line: string)
        (series: ForecastSeries)
        (after: string)
        (horizon: int)
        : Async<Result<ModelForecastRecord * ModelLineSuspension list, ModelForecastRefusal>> =
        async {
            let deps = models.Deps

            let request =
                allowed models.Allow line
                |> Result.bind (fun entry ->
                    if series.Metric <> entry.Metric then
                        Error(ModelForecastRefusal.MetricMismatch(line, series.Metric, entry.Metric))
                    elif horizon < 1 then
                        Error(
                            ModelForecastRefusal.MalformedRequest(
                                sprintf "a horizon is 1 or more periods, and %d was asked for" horizon
                            )
                        )
                    elif horizon > entry.MaximumHorizon then
                        Error(ModelForecastRefusal.HorizonOverCap(line, horizon, entry.MaximumHorizon))
                    else
                        match ForecastPeriodIndex.tryParse entry.Period after with
                        | None ->
                            Error(
                                ModelForecastRefusal.MalformedRequest(
                                    sprintf "'%s' is not a period in model line '%s''s grain" after line
                                )
                            )
                        | Some index -> Ok(entry, index))

            match request with
            | Error refusal -> return Error refusal
            | Ok(entry, index) ->
                let! admitted = async {
                    match deps.Budget with
                    | None -> return Ok None
                    | Some guard ->
                        match!
                            guard.Admit(
                                scope.ScopeId,
                                SubmitterClass.AgentInitiated,
                                ToolName,
                                principal,
                                BudgetSurface,
                                Map.empty,
                                None
                            )
                        with
                        | Ok(reservation, _) -> return Ok(Some(guard, reservation))
                        | Error denial -> return Error denial
                }

                match admitted with
                | Error denial -> return Error(ModelForecastRefusal.BudgetDenied(ComputeBudgetGuard.describe denial))
                | Ok reservation ->
                    let! scored =
                        score
                            deps
                            store
                            disclosure
                            scope
                            principal
                            [ FactToolResult; FactNarrativePublication ]
                            FactToolResult
                            entry
                            series
                            index
                            horizon
                            (deps.Now())
                            None

                    let! scored =
                        match scored with
                        | Ok scoredWith -> released disclosure scope principal scoredWith
                        | Error refusal -> async.Return(Error refusal)

                    match reservation, scored with
                    | Some(guard, r), Ok _ -> do! guard.Settle r
                    | Some(guard, r), Error _ -> do! guard.Release r
                    | None, _ -> ()

                    match scored with
                    | Error refusal -> return Error refusal
                    | Ok record ->
                        let! suspended = suspensions deps scope.ScopeId record
                        return Ok(warned suspended record, suspended)
        }

    /// The tool's path: the request checked against the allowlist, charged to
    /// the compute budget where a guard is composed, and scored at the
    /// request's as-of, reading every input at the tool-result and the
    /// narrative-publication surfaces. A suspended line's renderings carry
    /// its warning.
    let compute
        (models: BoundModelForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (line: string)
        (series: ForecastSeries)
        (after: string)
        (horizon: int)
        : Async<Result<ModelForecastRecord, ModelForecastRefusal>> =
        async {
            let! computed = computeWith models store disclosure scope principal line series after horizon
            return computed |> Result.map fst
        }

    /// The gate's path: score the forecast a model-backed `fcst:` reference
    /// names again, from its line and inputs as they are now at `surface`,
    /// and check its address. A reference whose line is no longer allowlisted
    /// is refused, and so is one whose artifact has been retired or is no
    /// longer approved; one valid as known at its as-of and moved since is
    /// superseded. A forecast that holds from a suspended line is withheld
    /// at a surface that publishes beyond the conversation, naming the
    /// suspension, and holds with its warning in the conversation.
    let rederive
        (models: BoundModelForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (referenceId: string)
        : Async<ModelForecastCheck> =
        let reference = sprintf "%s:%s" DeclaredForecast.ReferenceKind referenceId
        let deps = models.Deps

        async {
            match ForecastDeclaration.parseReference referenceId with
            | None -> return ModelForecastRefused(ModelForecastRefusal.MalformedReference reference)
            | Some(line, promotion, series, from, to', horizon, asOfTicks, address) ->
                match allowed models.Allow line with
                | Error refusal -> return ModelForecastRefused refusal
                | Ok entry ->
                    match ForecastPeriodIndex.tryParse entry.Period from with
                    | Some after when from = to' && series.Metric = entry.Metric && horizon <= entry.MaximumHorizon ->
                        let scoreAt at inputsAsOf =
                            score
                                deps
                                store
                                disclosure
                                scope
                                principal
                                [ surface ]
                                surface
                                entry
                                series
                                after
                                horizon
                                at
                                inputsAsOf

                        let holds (r: ModelForecastRecord) =
                            r.Promotion = promotion && r.Record.Address = address

                        match! scoreAt (deps.Now()) None with
                        | Error(ModelForecastRefusal.InputWithheld(_, _, policyRef)) ->
                            return ModelForecastWithheld policyRef
                        | Error refusal -> return ModelForecastRefused refusal
                        | Ok(current, admitted) when holds current ->
                            match! suspensions deps scope.ScopeId current with
                            | suspended when not (List.isEmpty suspended) && NarrativeForecasts.requiresInterval surface ->
                                return ModelForecastWithheld(ModelLineSuspension.policyRef line suspended)
                            | suspended ->
                                match! released disclosure scope principal (current, admitted) with
                                | Ok held -> return ModelForecastHolds(warned suspended held)
                                | Error(ModelForecastRefusal.InputWithheld(_, _, policyRef)) ->
                                    return ModelForecastWithheld policyRef
                                | Error refusal -> return ModelForecastRefused refusal
                        | Ok(current, _) ->
                            if asOfTicks < DateTime.MinValue.Ticks || asOfTicks > DateTime.MaxValue.Ticks then
                                return ModelForecastRefused(ModelForecastRefusal.AddressMismatch reference)
                            else
                                let at = DateTime(asOfTicks, DateTimeKind.Utc)

                                match! scoreAt (DateTimeOffset at) (Some at) with
                                | Ok(earlier, _) when holds earlier ->
                                    return ModelForecastMoved(Some current.Record.Reference)
                                | Error(ModelForecastRefusal.Retired _ as refusal)
                                | Error(ModelForecastRefusal.NotApproved _ as refusal) ->
                                    return ModelForecastRefused refusal
                                | _ -> return ModelForecastRefused(ModelForecastRefusal.AddressMismatch reference)
                    | _ -> return ModelForecastRefused(ModelForecastRefusal.MalformedReference reference)
        }

    /// The certificate admission sealing `record`, cited at `location`: the
    /// line, the artifact's composite key and the as-of, with the inputs,
    /// the horizon, the points, the fit sigma, the declared support the
    /// inputs lay inside (with no range for an input the record names as
    /// declassified), and the address.
    let admission (location: string) (record: ModelForecastRecord) : CertificateAdmission =
        let r = record.Record
        let declaration = r.Declaration
        let k = record.Artifact

        CertificateAdmission.ofForecast location r.Reference [
            CertificateAdmission.LineAttribute, [ record.Line ]
            CertificateAdmission.ArtifactAttribute,
            [
                k.Hash
                k.SpecHash
                k.DatasetVersion
                string k.Seed
                k.ProviderId
                k.ProviderVersion
            ]
            CertificateAdmission.MethodAttribute, [ ForecastMethod.name declaration.Method ]
            CertificateAdmission.InputsAttribute, r.Inputs
            CertificateAdmission.AsOfAttribute, [ Instant.toWire r.AsOf ]
            CertificateAdmission.HorizonAttribute, [ string r.Horizon ]
            CertificateAdmission.ResultAttribute,
            r.Points
            |> List.map (fun p -> sprintf "%s=%s" p.Period (ForecastDeclaration.fixedText declaration p.Display))
            CertificateAdmission.FitSigmaAttribute, [ ForecastDeclaration.fixedText declaration r.Error ]
            CertificateAdmission.SupportAttribute,
            record.Support
            |> List.map (FitSupport.statement (r.Declassified |> List.filter _.InputWithheld))
            CertificateAdmission.AddressAttribute, [ r.Address ]
            // Only a forecast a routine admitted names one, so every other
            // admission keeps its bytes.
            match r.Declassified with
            | [] -> ()
            | inputs -> CertificateAdmission.DeclassifiedAttribute, inputs |> List.map DeclassifiedInput.statement
        ]

    // ── The `forecast_with_model` tool ────────────────────────────

    let private parameter (name: string) (type': string) (description: string) (required: bool) : ToolParameterSchema = {
        Name = name
        Type = type'
        Description = description
        Required = required
        Default = None
    }

    let private describeLine (entry: ModelForecastLine) =
        sprintf
            "%s (%s, by %s, %s; at most %d ahead%s)"
            entry.Line
            entry.Metric
            (ForecastRollUp.prose entry.Period)
            (ForecastRollUp.example entry.Period)
            entry.MaximumHorizon
            (match entry.Inputs with
             | [] -> ""
             | inputs -> sprintf "; reads %s" (String.concat ", " inputs))

    /// The tool's declaration, listing the allowed lines. It reads facts,
    /// scores a model, writes nothing, and spends the compute budget: each
    /// scoring call is charged to it where a guard is composed. The spend is
    /// declared always, because the definition is fixed before the
    /// substrate is bound and a tool that may spend declares it. A
    /// deployment that holds tools to their declared spend
    /// (`DeclaredSpend.enforce`) holds this one to the compute budget.
    let definition (allow: ModelForecastLine list) : AIToolDefinition = {
        Name = ToolName
        Description =
            "Forecast a series with an approved model this deployment allowlists, by its model line. The server resolves the line to its current approved model, reads the model's inputs as verified facts, and scores them; you never compute a forecast, and you pass no numbers. Name one allowed line, the series (metric and subject), the last period before the forecast, and how many periods ahead. The answer is a reference and, for each period ahead, the rendering to state: cite one as [[forecast|rendering|reference]], with the rendering exactly as given — always with its label, its period and its fit sigma, so it never reads as an actual. A line that is not allowed, vacant or retired, a model that is not approved or not Compute-native, and an input that is missing or that you may not see are refused with the reason. The allowed lines: "
            + (allow |> List.map describeLine |> String.concat "; ")
            + "."
        Parameters = [
            parameter "line" "string" "The name of an allowed model line." true
            parameter "metric" "string" "The metric id of the series: the line's metric." true
            parameter "subject_hierarchy" "string" "The subject hierarchy id of the series." true
            parameter
                "subject_path"
                "string"
                "The subject as ordered member ids from the hierarchy root, separated by \">\". Omit for the hierarchy root."
                false
            parameter "after" "string" "The last period before the forecast, labelled in the line's grain." true
            parameter "horizon" "integer" "How many periods after it to forecast." true
        ]
        SourceModule = FactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; Spend ComputeBudget.Domain ]
    }

    let private arguments =
        set [ "line"; "metric"; "subject_hierarchy"; "subject_path"; "after"; "horizon" ]

    let private requestOf (root: JsonElement) : Result<string * ForecastSeries * string * int, string> =
        let required = FactTool.requiredArg "see the tool's parameters"

        let extra =
            root.EnumerateObject()
            |> Seq.map _.Name
            |> Seq.filter (fun n -> not (arguments.Contains n))
            |> List.ofSeq

        if not (List.isEmpty extra) then
            Error(
                sprintf
                    "the forecast_with_model tool takes no %s; it reads the inputs itself and takes no numbers"
                    (String.concat ", " extra)
            )
        else
            required root "line"
            |> Result.bind (fun line ->
                required root "metric"
                |> Result.bind (fun metric ->
                    required root "subject_hierarchy"
                    |> Result.bind (fun hierarchy ->
                        FactTool.stringArg root "subject_path"
                        |> Result.bind (fun path ->
                            required root "after"
                            |> Result.bind (fun after ->
                                FactTool.intArg root "horizon"
                                |> Result.bind (function
                                    | None -> Error "Argument 'horizon' is required."
                                    | Some horizon ->
                                        Ok(
                                            line,
                                            {
                                                Metric = metric
                                                Subject = {
                                                    Hierarchy = hierarchy
                                                    Path =
                                                        path
                                                        |> Option.map FactTool.pathSegments
                                                        |> Option.defaultValue []
                                                }
                                            },
                                            after,
                                            horizon
                                        )))))))

    /// A model-backed forecast as the tool's answer states it, with the
    /// warning a suspended line's forecast is stated with.
    let internal answerOf (record: ModelForecastRecord) (suspended: ModelLineSuspension list) =
        let r = record.Record

        {|
            warning =
                match suspended with
                | [] -> null
                | _ -> ModelLineSuspension.warning record.Line suspended
            reference = r.Reference
            line = record.Line
            promotion = record.Promotion
            artifact = record.Artifact.Hash
            asOf = Instant.toWire r.AsOf
            inputs = r.Inputs
            points =
                r.Points
                |> List.map (fun p -> {|
                    period = p.Period
                    rendering = p.Rendering
                    cite = sprintf "[[forecast|%s|%s]]" p.Rendering r.Reference
                |})
            uncertainty = r.Accuracy
            fit = {|
                n = r.Fit.Points
                rSquared = r.Fit.RSquared |> Option.toNullable
                sigma = r.Fit.Sigma |> Option.toNullable
            |}
        |}

    /// The executor over explicit dependencies, which `tools` adapts the
    /// request context onto. A refusal is stated in `describe`'s words.
    let executeWith
        (models: BoundModelForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<string> =
        async {
            match FactTool.parseObject argsJson |> Result.bind requestOf with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok(line, series, after, horizon) ->
                match! computeWith models store disclosure scope principal line series after horizon with
                | Error refusal ->
                    return
                        FactTool.serialize {|
                            error = ModelForecastRefusal.describe refusal
                        |}
                | Ok(record, suspended) -> return FactTool.serialize (answerOf record suspended)
        }

    /// The `forecast_with_model` tool, or none when the allowlist is empty
    /// (default deny). It reads the allowlist with its substrate as the
    /// `BoundModelForecasts` the same knob registers.
    let tools
        (declared: ModelForecastsDeclaration)
        : (AIToolDefinition * (HttpContext -> string -> Async<string>)) list =
        if List.isEmpty declared.Allow then
            []
        else
            [
                definition declared.Allow,
                FactTool.defineWithService<BoundModelForecasts> ToolName (fun c models args ->
                    match models with
                    | Some models -> executeWith models c.Store c.Gate c.Scope c.UserId.Value args
                    | None -> async {
                        return
                            FactTool.serialize {|
                                error = $"No model line is composed in this deployment — `{ToolName}` is unavailable."
                            |}
                      })
            ]