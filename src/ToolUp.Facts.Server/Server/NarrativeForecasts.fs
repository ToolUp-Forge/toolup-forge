// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Globalization
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── Declared narrative forecasts ────────────────────────────────────
//
// A grounded report may state a forecast — "Forecast for 2026-W32: 412
// (backtest MAE 18)" — only as a DECLARED FORECAST, on the authorised
// calculation's rule: the model chooses the forecast and never computes it.
// The deployment declares its forecasts (`ForecastDeclaration`); the model
// names a declaration, a series and a horizon to the `forecast` tool, which
// takes no numbers; the server reads the series through the disclosure
// gate, fits, predicts and backtests; the grounding gate fits again from
// the cited Facts and refuses anything stated differently, or stated
// without its label word, its period and its accuracy.
//
// **The method** is a closed set (`ForecastMethod`). `linearTrend` fits
// y = a + b·t by least squares over the period index t, in closed form:
//
//     b = (nΣty − ΣtΣy) / (nΣt² − (Σt)²)      a = (ΣyΣt² − ΣtΣty) / (nΣt² − (Σt)²)
//
// so a prediction at t is (A + B·t) / D over exact sums, rounded once at
// the declared places. A design whose t are all equal has D = 0 and is a
// declared refusal on both paths.
//
// **The backtest** is rolling-origin, one period ahead: for each origin o
// from the third point on, the trend is fitted over the points before it
// and predicted at it, rounded as it would have been stated. MAE is the
// mean absolute error of those predictions, rounded once; MAPE is the mean
// of each origin's absolute percentage error, each rounded at the declared
// places, then rounded once more. A zero actual has no percentage error
// and is refused under MAPE.
//
// **The reference** carries everything the gate needs to fit again:
//
//     fcst:<declaration>@<version>/<series>/<from>..<to>/<horizon>/<as-of ticks>/<content address>
//
// The series is `<metric>~<hierarchy>~<path>`, each part escaped. The
// as-of is the latest transaction time among the inputs; the content
// address is the SHA-256 of the canonical tuple (declaration, version,
// method, series, range, horizon, as-of, the input Fact ids in period
// order, every point and the backtest error). The gate reads the series
// again as it is now: the same address holds; a declaration whose version
// moved, or a series one of whose points was revised since the as-of, is
// superseded, naming the reference the same forecast has now; any other
// difference is an address mismatch.
//
// **A finer grain, summed.** A series published only at a finer grain the
// declared one holds exactly (days into weeks, months, quarters or years;
// months into quarters or years; quarters into years) is read by summing
// each declared period's finer Facts, when the metric's registered roll-up
// is additive (`ForecastRollUp`). A declared period is a point only when
// every finer period it spans is present, so an incomplete period, the
// newest still-open one among them, is a gap and never a partial sum. The
// reference then names the grain in a last segment past the address
// (`…/<content address>/day`), the canonical tuple carries it, the inputs
// are every Fact summed, and the certificate's admission names it
// (`NarrativeForecasts.SourceGrainAttribute`). A series that holds any Fact
// at the declared grain is read at it, exactly as before. A non-additive
// metric, a declared grain finer than the Facts, and an ISO week under a
// month, quarter or year are each refused, naming why.
//
// **Two evaluations, held equal.** The tool fits `linearTrend` through
// `Fuaran.Compute`'s exact decimal column operations (`ForecastCompute`):
// `Derive`d t·y and t², a `GroupBy` of exact decimal `Sum`s, and one
// `Quotient` per prediction. The gate fits it through
// `ForecastDeclaration.evaluate`, exact rational arithmetic over
// `BigInteger`. Neither uses floating point.
//
// **The fitted methods.** `linearTrendSeasonal` adds a period-of-cycle
// indicator and the long-cycle flag to the trend; `linearTrendWithEvents`
// adds the declared event flags (a seasonal declaration may name events
// too). Both read the deployment's calendar features
// (`ForecastCalendarFeatures`), joined into the frame by the period's label,
// and are fitted by `Fuaran.Compute`'s `Fit` and scored by its `Predict`,
// which states the prediction interval at the declared level
// (`ForecastFit`). The gate re-evaluates them through the same pinned
// kernel, from the cited Facts as they are now, and its bytes must equal
// the tool's: the kernel is the re-derivation. A feature the history never
// sets is not a term; a target that sets one is refused, and so is a design
// with an aliased term or a fit that did not converge.
//
// **Always shown as a forecast.** A `fcst:` span states one point exactly as
// the tool rendered it: the label word, the period, the value, its interval
// where the declaration states one, and the backtest error. A value stated
// without one of those is refused (`IncompleteForecast`), and at a surface
// that publishes beyond the conversation
// (`NarrativeForecasts.requiresInterval`) a forecast without an interval is
// refused too.

/// The closed set of methods a forecast may be declared with.
[<RequireQualifiedAccess>]
type ForecastMethod =
    /// y = a + b·t over the period index, by least squares.
    | LinearTrend
    /// The trend, a period-of-cycle indicator, the long-cycle flag and any
    /// declared events, fitted by `Fit`. Needs calendar features.
    | LinearTrendSeasonal
    /// The trend and the declared event flags, fitted by `Fit`. Needs
    /// calendar features and at least one event.
    | LinearTrendWithEvents
    /// The artifact a model line names, scored with `Predict` over its stored
    /// coefficients by `forecast_with_model`. Never declared: a deployment
    /// allowlists the line on `FactsComposeOptions.ModelForecasts`.
    | ModelLine

module ForecastMethod =
    /// The method's wire name.
    let name (method: ForecastMethod) : string =
        match method with
        | ForecastMethod.LinearTrend -> "linearTrend"
        | ForecastMethod.LinearTrendSeasonal -> "linearTrendSeasonal"
        | ForecastMethod.LinearTrendWithEvents -> "linearTrendWithEvents"
        | ForecastMethod.ModelLine -> "modelLine"

    /// Is the method fitted by `Fit` over the calendar features?
    let isFitted (method: ForecastMethod) : bool =
        match method with
        | ForecastMethod.LinearTrend
        | ForecastMethod.ModelLine -> false
        | ForecastMethod.LinearTrendSeasonal
        | ForecastMethod.LinearTrendWithEvents -> true

/// How a forecast's backtest error is measured.
[<RequireQualifiedAccess>]
type ForecastErrorMeasure =
    /// The mean absolute error, in the forecast's own format.
    | Mae
    /// The mean absolute percentage error, as a percentage.
    | Mape

/// One forecast a deployment declares. `Version` is the deployment's: bump
/// it whenever anything else here changes, and every reference issued under
/// the old version is refused as superseded.
type ForecastDeclaration = {
    /// Letters, digits, `-` and `_`; unique within a deployment.
    Name: string
    /// 1 or more.
    Version: int
    Method: ForecastMethod
    /// The metric ids a series may carry. At least one.
    Metrics: string list
    Period: ForecastPeriod
    /// The fewest periods of history a forecast is fitted over, every one
    /// present: 3 to `NarrativeForecasts.MaxHistory`.
    MinimumHistory: int
    /// The most periods ahead a forecast reaches: 1 or more.
    MaximumHorizon: int
    /// The most periods ahead as a fraction of the history's length: above
    /// 0, at most 1. A horizon is refused over either cap.
    MaximumHorizonFraction: decimal
    /// Periods (labelled in the grain) at which the series is declared to
    /// break. A history whose window spans one is refused.
    StructuralBreaks: string list
    ErrorMeasure: ForecastErrorMeasure
    /// The word a forecast is always stated with (`Forecast`). Letters and
    /// spaces only.
    Label: string
    /// The precision of every point and of the backtest error.
    Rounding: CalculationRounding
    /// How a point is shown.
    Format: CalculationFormat
    /// The calendar events a fitted method adds as terms, each one the
    /// calendar features declare. None for `linearTrend`; at least one for
    /// `linearTrendWithEvents`.
    Events: string list
    /// The prediction interval's coverage, strictly between 0 and 1 (`0.8`
    /// for an 80% interval), which a fitted method states with every point.
    /// `None`: no interval, so the forecast may be stated in a tool result or
    /// retrieved context only. `linearTrend` states none.
    IntervalLevel: decimal option
}

/// The series a forecast is fitted over: one metric of one subject.
type ForecastSeries = { Metric: string; Subject: SubjectRef }

/// Why a forecast was refused — by the tool or, fitting it again, by the
/// gate. Refusal wording names Fact ids, periods and policies, never a
/// withheld value.
type ForecastRefusal =
    | UndeclaredForecast of name: string * declared: string list
    | MalformedRequest of reason: string
    | MetricUndeclared of forecast: string * metric: string * declared: string list
    | MetricUnregistered of metric: string
    | CurrencyMismatch of metric: string * unit: string * code: string
    | CurrencyUncheckable of forecast: string
    | TooLittleHistory of forecast: string * periods: int * minimum: int
    | HistoryTooLong of forecast: string * periods: int * maximum: int
    | HorizonOverCap of forecast: string * horizon: int * cap: int
    | StructuralBreak of forecast: string * period: string
    | PointWithheld of factId: string * policyRef: string
    | PointNotANumber of factId: string
    | CompetingPoints of period: string * factIds: string list
    | GapInHistory of forecast: string * period: string
    | DegenerateDesign of forecast: string
    | ZeroActual of forecast: string
    | ResultOutOfRange of forecast: string
    | EvaluationFailed of forecast: string * reason: string
    | MalformedReference of reference: string
    | AddressMismatch of reference: string
    /// A period of the history or of the horizon the calendar features do
    /// not label.
    | CalendarGap of
        /// The declaration's name.
        forecast: string *
        /// The period's label.
        period: string
    /// A period of the horizon sets a feature the history never sets, so no
    /// fit can state its effect.
    | FeatureUnseen of
        /// The declaration's name.
        forecast: string *
        /// The feature, as a refusal names it (`event 'promo'`).
        feature: string *
        /// The period ahead that sets it.
        period: string
    /// The fit's design has terms no history separates from the others.
    | RankDeficient of
        /// The declaration's name.
        forecast: string *
        /// The aliased terms, as the fit's coefficient table names them.
        aliased: string list
    /// The fit did not converge.
    | NotConverged of
        /// The declaration's name.
        forecast: string

module ForecastRefusal =
    /// The refusal's wording.
    let describe (refusal: ForecastRefusal) : string =
        match refusal with
        | UndeclaredForecast(name, []) -> sprintf "forecast '%s' is not declared; this deployment declares none" name
        | UndeclaredForecast(name, declared) ->
            sprintf "forecast '%s' is not declared; the declared ones are %s" name (String.concat ", " declared)
        | MalformedRequest reason -> reason
        | MetricUndeclared(name, metric, declared) ->
            sprintf "forecast '%s' is declared over %s, not '%s'" name (String.concat ", " declared) metric
        | MetricUnregistered metric -> sprintf "metric '%s' is not registered" metric
        | CurrencyMismatch(metric, unit, code) ->
            sprintf "metric '%s' is in '%s', and the forecast is declared in %s" metric unit code
        | CurrencyUncheckable name ->
            sprintf
                "forecast '%s' is declared in a currency, and no metric registry is composed to check its series' currency"
                name
        | TooLittleHistory(name, periods, minimum) ->
            sprintf "forecast '%s' needs %d periods of history, and %d were asked for" name minimum periods
        | HistoryTooLong(name, periods, maximum) ->
            sprintf "forecast '%s' fits at most %d periods of history, and %d were asked for" name maximum periods
        | HorizonOverCap(name, horizon, cap) ->
            sprintf
                "forecast '%s' reaches at most %d periods ahead over this history, and %d were asked for"
                name
                cap
                horizon
        | StructuralBreak(name, period) ->
            sprintf "forecast '%s' declares a break at %s, inside the history; start the history there" name period
        | PointWithheld(id, policyRef) ->
            sprintf
                "the series point '%s' is not disclosable here under policy %s; a withheld point is never filled in"
                id
                policyRef
        | PointNotANumber id -> sprintf "the series point '%s' is not a single number" id
        | CompetingPoints(period, ids) ->
            sprintf "the series has more than one point for %s (%s)" period (String.concat ", " ids)
        | GapInHistory(name, period) ->
            sprintf "forecast '%s' has no point for %s; a gap is never filled in" name period
        | DegenerateDesign name -> sprintf "forecast '%s' has no trend to fit: every point is at the same period" name
        | ZeroActual name -> sprintf "forecast '%s' measures MAPE, and the history holds a zero actual" name
        | ResultOutOfRange name -> sprintf "forecast '%s' has a result too large to state exactly" name
        | EvaluationFailed(name, reason) -> sprintf "forecast '%s' could not be evaluated: %s" name reason
        | MalformedReference reference -> sprintf "'%s' is not a forecast reference" reference
        | AddressMismatch reference -> sprintf "reference '%s' does not match the forecast it names" reference
        | CalendarGap(name, period) ->
            sprintf "forecast '%s' reads calendar features, and the calendar does not label %s" name period
        | FeatureUnseen(name, feature, period) ->
            sprintf
                "forecast '%s' has %s at %s, which the history never has; a feature's effect is fitted only from history that holds it"
                name
                feature
                period
        | RankDeficient(name, aliased) ->
            sprintf
                "forecast '%s' cannot separate %s from its other terms over this history"
                name
                (String.concat ", " aliased)
        | NotConverged name -> sprintf "forecast '%s' did not converge over this history" name

/// A point's prediction interval.
type ForecastInterval = {
    /// The declared coverage, as a fraction (`0.8`).
    Level: decimal
    /// The lower bound in display units, rounded to the declared places.
    Lower: decimal
    /// The upper bound in display units, rounded to the declared places.
    Upper: decimal
    /// As every rendering of the point states it: `80% interval 371–453`.
    Rendering: string
}

/// One predicted period.
type ForecastPoint = {
    /// The period's label in the grain (`2026-W32`).
    Period: string
    /// The prediction in display units, rounded to the declared places.
    Display: decimal
    /// The figure as the gate reads a stated value (`CalculationRecord.Stated`).
    Stated: decimal
    /// The value alone, as rendered (`412`, `£1,250.50`).
    Value: string
    /// The prediction interval, where the declaration states one.
    Interval: ForecastInterval option
    /// The whole statement: `<label> for <period>: <value> (backtest <measure>
    /// <error>)`, or with an interval `<label> for <period>: <value> (<level>%
    /// interval <lower>–<upper>, backtest <measure> <error>)`.
    Rendering: string
}

/// The fit's summary, for the reader of the tool's answer. Not citable: a
/// narrative never states it.
type ForecastFit = {
    /// The points fitted.
    Points: int
    /// The coefficient of determination at 4 places; `None` for a flat
    /// history, which has no variance to explain.
    RSquared: decimal option
    /// The residual standard error in the metric's units at the declared
    /// places; `None` with fewer than 3 points.
    Sigma: decimal option
}

/// What a fit and its backtest produce, before it is a record.
type ForecastResult = {
    /// Each predicted period's value, in display units.
    Points: decimal list
    /// Each predicted period's interval bounds (lower, upper), in display
    /// units; empty when the declaration states no interval.
    Intervals: (decimal * decimal) list
    /// The backtest error, in display units (MAE) or as a percentage (MAPE).
    Error: decimal
    /// The fit's summary as the evaluation stated it; `None` for
    /// `linearTrend`, whose summary is read off the history exactly.
    Fit: ForecastFit option
}

/// A computed forecast: what the tool returns and the gate admits.
type ForecastRecord = {
    Declaration: ForecastDeclaration
    Series: ForecastSeries
    /// The history's first and last periods, as labels.
    From: string
    To: string
    Horizon: int
    /// The latest transaction time among the inputs.
    AsOf: Instant
    /// The input Fact ids, in period order.
    Inputs: string list
    Points: ForecastPoint list
    /// The backtest error in display units, or as a percentage under MAPE.
    Error: decimal
    /// `backtest MAE 18`, as every point's rendering states it.
    Accuracy: string
    Fit: ForecastFit
    /// Lowercase-hex SHA-256 of the canonical tuple.
    Address: string
    Reference: string
    /// The inputs whose restriction the forecast would inherit at a surface it
    /// was judged at, each admitted because the declared declassification
    /// routine for the forecast's operation (`NarrativeForecasts.FactOperationId`)
    /// clears the policies it names, and each saying whether that surface
    /// withholds the input itself; empty when no input taints the forecast.
    /// Not part of the address: it is the surfaces' answer, not the forecast's
    /// content.
    Declassified: DeclassifiedInput list
}

/// What the pure grounding check reads of a forecast reference: the points
/// a span may state, the words each must be stated with, and whether the
/// surface requires an interval.
type ForecastStatement = {
    Label: string
    Points: ForecastPoint list
    Accuracy: string
    RequiresInterval: bool
}

/// The gate's reading of a `fcst:` reference.
type ForecastCheck =
    /// The forecast holds: fitted again from the series as it is now, with
    /// the same address.
    | ForecastHolds of ForecastRecord
    /// A point was revised since the as-of, or the declaration's version
    /// moved; the successor is the reference the same forecast has now.
    | ForecastMoved of successor: string option
    /// A point may not be disclosed at the surface.
    | ForecastWithheld of policyRef: string
    /// Anything else, named.
    | ForecastRefused of ForecastRefusal

/// A deployment's validated forecast declarations and the calendar features
/// they read. Build with `NarrativeForecasts.declare` or
/// `NarrativeForecasts.declareWithCalendar`; empty, there is no tool and no
/// kind.
type NarrativeForecasts = private {
    ByName: Map<string, ForecastDeclaration>
    Calendar: (ForecastCalendarFeatures * Map<int64, ForecastCalendarPeriod>) option
} with

    /// The declarations, by name.
    member this.Declarations: ForecastDeclaration list =
        this.ByName |> Map.toList |> List.map snd

    /// The calendar features the declarations read, when any are declared.
    member this.CalendarFeatures: ForecastCalendarFeatures option =
        this.Calendar |> Option.map fst

module ForecastDeclaration =

    // ── The declaration's own evaluation (the gate's path) ─────────

    type internal Q = BigInteger * BigInteger

    let private rational = CalculationDeclaration.rational
    let internal int' (n: int64) : Q = BigInteger n, BigInteger.One

    let internal add (x: Q) (y: Q) : Q = CalculationDeclaration.add x y
    let internal sub (x: Q) (y: Q) : Q = CalculationDeclaration.sub x y
    let internal mul ((a, b): Q) ((c, d): Q) : Q = a * c, b * d
    let internal absQ ((a, b): Q) : Q = BigInteger.Abs a, b

    /// `x / y`, with a positive denominator; `None` when `y` is zero.
    let internal divide (x: Q) (y: Q) : Q option = CalculationDeclaration.divide x y

    let internal sum (qs: Q list) : Q = qs |> List.fold add (int' 0L)

    /// The format's scaling from base units to display units, as a
    /// (multiplier, divisor) pair.
    let internal scaling (format: CalculationFormat) : BigInteger * BigInteger =
        match format with
        | CalculationFormat.Percent -> BigInteger 100, BigInteger.One
        | CalculationFormat.Scaled scale -> BigInteger.One, CalculationDeclaration.scaleFactor scale
        | CalculationFormat.Currency _
        | CalculationFormat.Number -> BigInteger.One, BigInteger.One

    /// The least-squares trend's sums over `points`: n, Σt, Σy, Σty, Σt².
    let private sums (points: (int64 * decimal) list) =
        let ts = points |> List.map (fst >> int')
        let ys = points |> List.map (snd >> rational)

        int' (int64 (List.length points)), sum ts, sum ys, sum (List.map2 mul ts ys), sum (List.map2 mul ts ts)

    /// The prediction at `t` from `points` in base units, exactly; `None`
    /// for a degenerate design.
    let private predictExact (points: (int64 * decimal) list) (t: int64) : Q option =
        let n, st, sy, sty, stt = sums points
        let d = sub (mul n stt) (mul st st)
        let a = sub (mul sy stt) (mul st sty)
        let b = sub (mul n sty) (mul st sy)
        divide (add a (mul b (int' t))) d

    /// `q` in display units, rounded once.
    let private display (declaration: ForecastDeclaration) ((p, q): Q) : decimal option =
        let m, s = scaling declaration.Format
        CalculationDeclaration.round declaration.Rounding (p * m, q * s)

    /// The declaration's own fit over `points` (period index, value; in
    /// period order) predicting at each of `targets`, and its backtest: exact
    /// rational arithmetic, each figure rounded once. The grounding gate fits
    /// every forecast again through this function, never through the tool's.
    let evaluate
        (declaration: ForecastDeclaration)
        (points: (int64 * decimal) list)
        (targets: int64 list)
        : Result<ForecastResult, ForecastRefusal> =
        let name = declaration.Name
        let m, s = scaling declaration.Format

        let predictions =
            targets
            |> List.map (fun t ->
                match predictExact points t with
                | None -> Error(DegenerateDesign name)
                | Some q ->
                    match display declaration q with
                    | Some d -> Ok d
                    | None -> Error(ResultOutOfRange name))

        // One period ahead from every origin from the third point on.
        let backtest =
            [ 2 .. List.length points - 1 ]
            |> List.map (fun o ->
                let t, y = List.item o points

                match predictExact (List.take o points) t with
                | None -> Error(DegenerateDesign name)
                | Some q ->
                    match display declaration q with
                    | None -> Error(ResultOutOfRange name)
                    | Some predicted ->
                        // The error of the prediction as it was stated, in
                        // display units: (y·m − p·s) / s.
                        let numerator =
                            absQ (
                                sub
                                    (mul (rational y) (m, BigInteger.One))
                                    (mul (rational predicted) (s, BigInteger.One))
                            )

                        Ok(y, numerator))

        let firstError (results: Result<'a, ForecastRefusal> list) =
            results
            |> List.tryPick (function
                | Error e -> Some e
                | Ok _ -> None)

        match firstError predictions, firstError backtest with
        | Some e, _
        | None, Some e -> Error e
        | None, None ->
            let points' = predictions |> List.choose Result.toOption
            let errors = backtest |> List.choose Result.toOption

            let error =
                match errors with
                | [] -> Error(TooLittleHistory(name, List.length points, 3))
                | _ ->
                    let count = int' (int64 (List.length errors))

                    match declaration.ErrorMeasure with
                    | ForecastErrorMeasure.Mae ->
                        match divide (sum (errors |> List.map snd)) (mul count (s, BigInteger.One)) with
                        | None -> Error(EvaluationFailed(name, "no backtest"))
                        | Some q ->
                            CalculationDeclaration.round declaration.Rounding q
                            |> Option.map Ok
                            |> Option.defaultValue (Error(ResultOutOfRange name))
                    | ForecastErrorMeasure.Mape when errors |> List.exists (fun (y, _) -> y = 0m) ->
                        Error(ZeroActual name)
                    | ForecastErrorMeasure.Mape ->
                        let unit = BigInteger.Pow(BigInteger 10, declaration.Rounding.Places)

                        // |e| / |y| × 100 = |y·m − p·s| × 100 / (|y|·m), each
                        // rounded at the declared places, held exactly.
                        let terms =
                            errors
                            |> List.choose (fun (y, numerator) ->
                                divide (mul numerator (int' 100L)) (mul (absQ (rational y)) (m, BigInteger.One)))
                            |> List.map (fun q -> CalculationDeclaration.roundedAt declaration.Rounding q, unit)

                        match divide (sum terms) count with
                        | None -> Error(EvaluationFailed(name, "no backtest"))
                        | Some q ->
                            CalculationDeclaration.round declaration.Rounding q
                            |> Option.map Ok
                            |> Option.defaultValue (Error(ResultOutOfRange name))

            error
            |> Result.map (fun e ->
                ({
                    Points = points'
                    Intervals = []
                    Error = e
                    Fit = None
                }
                : ForecastResult))

    /// ⌊√(p/q) · 10^places⌉ / 10^places for p/q ≥ 0, by integer square root.
    let private sqrtAt (places: int) ((p, q): Q) : decimal option =
        if p.Sign < 0 || q.IsZero then
            None
        else
            let scaled = p * BigInteger.Pow(BigInteger 10, 2 * (places + 1)) / q

            let isqrt (n: BigInteger) =
                if n.IsZero then
                    n
                else
                    let mutable x = BigInteger.One <<< (int ((n.GetBitLength() + 1L) / 2L))
                    let mutable y = (x + n / x) / BigInteger 2

                    while y < x do
                        x <- y
                        y <- (x + n / x) / BigInteger 2

                    x

            let root = isqrt scaled

            CalculationDeclaration.round
                {
                    Places = places
                    Mode = CalculationRoundingMode.HalfAwayFromZero
                }
                (root, BigInteger.Pow(BigInteger 10, places + 1))

    /// The fit's summary over `points`: n, R² at 4 places, σ̂ at the declared
    /// places. Informative only.
    let fitSummary (declaration: ForecastDeclaration) (points: (int64 * decimal) list) : ForecastFit =
        let count = List.length points
        let n, st, sy, sty, stt = sums points
        let syy = points |> List.map (snd >> rational) |> List.map (fun q -> mul q q) |> sum
        let d = sub (mul n stt) (mul st st)

        let sse =
            match divide (sub (mul sy stt) (mul st sty)) d, divide (sub (mul n sty) (mul st sy)) d with
            | Some a, Some b -> Some(sub (sub syy (mul a sy)) (mul b sty))
            | _ -> None

        let sst = divide (sub (mul n syy) (mul sy sy)) n

        let fourPlaces = {
            Places = 4
            Mode = CalculationRoundingMode.HalfEven
        }

        {
            Points = count
            RSquared =
                match sse, sst with
                | Some sse, Some((p, _) as sst) when not p.IsZero ->
                    divide sse sst
                    |> Option.bind (fun ratio -> CalculationDeclaration.round fourPlaces (sub (int' 1L) ratio))
                | _ -> None
            Sigma =
                match sse with
                | Some sse when count >= 3 ->
                    divide sse (int' (int64 (count - 2)))
                    |> Option.bind (sqrtAt declaration.Rounding.Places)
                | _ -> None
        }

    // ── What a forecast is stated as ──────────────────────────────

    /// The measure's word in a rendering.
    let measureName (declaration: ForecastDeclaration) : string =
        match declaration.ErrorMeasure with
        | ForecastErrorMeasure.Mae -> "MAE"
        | ForecastErrorMeasure.Mape -> "MAPE"

    /// `backtest <measure> <error>`, as every point states it; a model line's
    /// forecast, which has no backtest, states its fit's residual standard
    /// error instead: `fit sigma <error>`.
    let accuracy (declaration: ForecastDeclaration) (error: decimal) : string =
        let shown =
            match declaration.ErrorMeasure with
            | ForecastErrorMeasure.Mae ->
                CalculationDeclaration.renderIn declaration.Rounding.Places declaration.Format error
            | ForecastErrorMeasure.Mape ->
                CalculationDeclaration.renderIn declaration.Rounding.Places CalculationFormat.Percent error

        match declaration.Method with
        | ForecastMethod.ModelLine -> sprintf "fit sigma %s" shown
        | _ -> sprintf "backtest %s %s" (measureName declaration) shown

    /// An interval's coverage as a rendering states it: `80%`.
    let levelText (level: decimal) : string =
        (level * 100m).ToString("0.##########", CultureInfo.InvariantCulture) + "%"

    /// A figure as the content address hashes it: fixed at the declared
    /// places, invariant culture.
    let internal fixedText (declaration: ForecastDeclaration) (d: decimal) =
        d.ToString("F" + string declaration.Rounding.Places, CultureInfo.InvariantCulture)

    let private escape (part: string) =
        Uri.EscapeDataString(part).Replace("~", "%7E")

    /// The series as a reference writes it: `<metric>~<hierarchy>~<path>`,
    /// each part escaped, the path's members joined by `>`.
    let seriesKey (series: ForecastSeries) : string =
        String.concat "~" [
            escape series.Metric
            escape series.Subject.Hierarchy
            series.Subject.Path |> List.map escape |> String.concat ">"
        ]

    let private tryParseSeries (key: string) : ForecastSeries option =
        match key.Split '~' with
        | [| metric; hierarchy; path |] when metric <> "" && hierarchy <> "" ->
            try
                Some {
                    Metric = Uri.UnescapeDataString metric
                    Subject = {
                        Hierarchy = Uri.UnescapeDataString hierarchy
                        Path =
                            if path = "" then
                                []
                            else
                                path.Split '>' |> Array.map Uri.UnescapeDataString |> List.ofArray
                    }
                }
            with _ ->
                None
        | _ -> None

    /// The content address over the canonical tuple and `extra`, lines a model
    /// line's forecast adds (the artifact it was scored with); none for a
    /// declared forecast, whose address is unchanged by them.
    let internal addressWith
        (extra: string list)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (range: string)
        (horizon: int)
        (asOf: Instant)
        (inputs: string list)
        (result: ForecastResult)
        : string =
        let canonical =
            String.concat "\n" [
                "fcst/1"
                declaration.Name
                string declaration.Version
                ForecastMethod.name declaration.Method
                seriesKey series
                range
                string horizon
                string asOf.Ticks
                String.concat "," inputs
                result.Points |> List.map (fixedText declaration) |> String.concat ","
                measureName declaration + " " + fixedText declaration result.Error
                // An interval enters the tuple only where one is stated, so a
                // forecast without one keeps the address it always had.
                match declaration.IntervalLevel, result.Intervals with
                | Some level, (_ :: _ as bounds) ->
                    sprintf
                        "interval %s %s"
                        (level.ToString(CultureInfo.InvariantCulture))
                        (bounds
                         |> List.map (fun (lower, upper) ->
                             fixedText declaration lower + ".." + fixedText declaration upper)
                         |> String.concat ",")
                | _ -> ()
                yield! extra
            ]

        SHA256.HashData(Encoding.UTF8.GetBytes canonical)
        |> Convert.ToHexString
        |> _.ToLowerInvariant()

    /// The content address: lowercase-hex SHA-256 over the canonical tuple.
    let address
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (range: string)
        (horizon: int)
        (asOf: Instant)
        (inputs: string list)
        (result: ForecastResult)
        : string =
        addressWith [] declaration series range horizon asOf inputs result

    /// The record of `result` under the address `addressWith extra` names.
    let internal recordWith
        (extra: string list)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (first: int64)
        (last: int64)
        (horizon: int)
        (asOf: Instant)
        (inputs: string list)
        (history: (int64 * decimal) list)
        (result: ForecastResult)
        : Result<ForecastRecord, ForecastRefusal> =
        let label = ForecastPeriodIndex.label declaration.Period
        let range = sprintf "%s..%s" (label first) (label last)
        let accuracy = accuracy declaration result.Error

        let render =
            CalculationDeclaration.renderIn declaration.Rounding.Places declaration.Format

        let intervals =
            match declaration.IntervalLevel with
            | Some level when List.length result.Intervals = List.length result.Points ->
                result.Intervals
                |> List.map (fun (lower, upper) ->
                    Some {
                        Level = level
                        Lower = lower
                        Upper = upper
                        Rendering = sprintf "%s interval %s–%s" (levelText level) (render lower) (render upper)
                    })
            | _ -> result.Points |> List.map (fun _ -> None)

        let points =
            List.zip result.Points intervals
            |> List.mapi (fun k (display, interval) ->
                let period = label (last + int64 k + 1L)
                let value = render display

                let stated =
                    match interval with
                    | Some i -> sprintf "%s, %s" i.Rendering accuracy
                    | None -> accuracy

                CalculationDeclaration.statedIn declaration.Format display
                |> Option.map (fun figure -> {
                    Period = period
                    Display = display
                    Stated = figure
                    Value = value
                    Interval = interval
                    Rendering = sprintf "%s for %s: %s (%s)" declaration.Label period value stated
                }))

        if
            points |> List.exists Option.isNone
            || (declaration.IntervalLevel.IsSome && intervals |> List.exists Option.isNone)
        then
            Error(ResultOutOfRange declaration.Name)
        else
            let address = addressWith extra declaration series range horizon asOf inputs result

            Ok {
                Declaration = declaration
                Series = series
                From = label first
                To = label last
                Horizon = horizon
                AsOf = asOf
                Inputs = inputs
                Points = points |> List.choose id
                Error = result.Error
                Accuracy = accuracy
                Fit = result.Fit |> Option.defaultWith (fun () -> fitSummary declaration history)
                Address = address
                Reference =
                    sprintf
                        "%s:%s@%d/%s/%s/%d/%d/%s"
                        DeclaredForecast.ReferenceKind
                        declaration.Name
                        declaration.Version
                        (seriesKey series)
                        range
                        horizon
                        asOf.Ticks
                        address
                Declassified = []
            }

    /// The record of `result`, computed over `inputs` (period index, Fact id,
    /// in period order) as known at `asOf`.
    let record
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (first: int64)
        (last: int64)
        (horizon: int)
        (asOf: Instant)
        (inputs: string list)
        (history: (int64 * decimal) list)
        (result: ForecastResult)
        : Result<ForecastRecord, ForecastRefusal> =
        recordWith [] declaration series first last horizon asOf inputs history result

    /// The version of the forecast operation a forecast of `declaration` is
    /// computed at, `<name>@<version>`: the second field of an asserted
    /// forecast's `Computed` method, and the version a declassification
    /// routine for the operation is decided at when the forecast reads a
    /// withheld input. One definition, so the two cannot disagree.
    let methodVersion (declaration: ForecastDeclaration) : string =
        sprintf "%s@%d" declaration.Name declaration.Version

    /// A reference's parts — declaration name, version, series, range,
    /// horizon, as-of ticks, address — from the id after `fcst:`. `None`
    /// when it is not one.
    let parseReference
        (referenceId: string)
        : (string * int * ForecastSeries * string * string * int * int64 * string) option =
        let natural (text: string) =
            match Int64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, v -> Some v
            | _ -> None

        match referenceId.Split '/' with
        | [| head; series; range; horizon; asOf; address |] ->
            match head.Split '@', tryParseSeries series, range.Split([| ".." |], StringSplitOptions.None) with
            | [| name; version |], Some series, [| from; to' |] when
                name <> ""
                && address.Length = 64
                && address |> Seq.forall (fun c -> Char.IsAsciiDigit c || (c >= 'a' && c <= 'f'))
                ->
                match natural version, natural horizon, natural asOf with
                | Some v, Some h, Some ticks when v > 0L && v <= int64 Int32.MaxValue && h > 0L && h <= 10_000L ->
                    Some(name, int v, series, from, to', int h, ticks, address)
                | _ -> None
            | _ -> None
        | _ -> None

/// The tool's fit, through `Fuaran.Compute`'s exact decimal column
/// operations: `Derive`d t·y and t², a `GroupBy` of decimal `Sum`s, and one
/// `Quotient` per prediction, which rounds once under the declared mode.
/// Kept apart from `ForecastDeclaration.evaluate`, which the gate fits
/// through.
module internal ForecastCompute =
    open Fuaran.Core
    open Fuaran.Compute

    let private literal = CalculationCompute.literal
    let private text = CalculationCompute.text
    let private int' (n: int64) = literal (decimal n)
    let private ( *. ) a b = Binary(Mul, a, b)
    let private (-.) a b = Binary(Sub, a, b)
    let private (+.) a b = Binary(Add, a, b)

    let internal rounding (declaration: ForecastDeclaration) : Rounding = {
        Scale = Slot.Lit declaration.Rounding.Places
        Mode =
            match declaration.Rounding.Mode with
            | CalculationRoundingMode.HalfEven -> RoundingMode.HalfEven
            | CalculationRoundingMode.HalfAwayFromZero -> RoundingMode.HalfUp
    }

    let private table (columns: (string * decimal list) list) : Result<Table, string> =
        let built =
            columns
            |> List.map (fun (name, values) ->
                let cells = values |> List.map (fun v -> Cell.decimal (text v))

                if cells |> List.exists Option.isNone then
                    Error(sprintf "a value of '%s' is not decimal text" name)
                else
                    Column.ofCells name DecimalType (cells |> List.choose id)
                    |> Result.map (fun c -> Field.create name DecimalType, c)
                    |> Result.mapError (sprintf "%A"))

        match
            built
            |> List.tryPick (function
                | Error e -> Some e
                | Ok _ -> None)
        with
        | Some e -> Error e
        | None ->
            let pairs = built |> List.choose Result.toOption

            Ok {
                Schema = pairs |> List.map fst
                Columns = pairs |> List.map snd
            }

    /// Each named result column's one cell, as a decimal; `None` for a null
    /// (a zero divisor).
    let private run
        (name: string)
        (pipeline: Transform list)
        (source: Table)
        (columns: string list)
        : Result<decimal option list, ForecastRefusal> =
        match DataFrame.evalPipeline pipeline source with
        | Error e -> Error(EvaluationFailed(name, sprintf "%A" e))
        | Ok result ->
            columns
            |> List.map (fun column ->
                match Table.tryColumn column result |> Option.map Column.toCells with
                | Some [ cell ] ->
                    match cell with
                    | Null -> Ok None
                    | Cell.Int i -> Ok(Some(decimal i))
                    | Cell.Int64 i -> Ok(Some(decimal i))
                    | Cell.Decimal digits ->
                        match
                            Decimal.TryParse(
                                digits,
                                NumberStyles.AllowLeadingSign ||| NumberStyles.AllowDecimalPoint,
                                CultureInfo.InvariantCulture
                            )
                        with
                        | true, value when DecimalText.tryCanonical (text value) = DecimalText.tryCanonical digits ->
                            Ok(Some value)
                        | _ -> Error(ResultOutOfRange name)
                    | Cell.Float _
                    | Cell.Bool _
                    | Cell.Str _
                    | Cell.Date _
                    | Cell.Timestamp _ -> Error(EvaluationFailed(name, sprintf "unexpected result %A" cell))
                | other -> Error(EvaluationFailed(name, sprintf "unexpected result %A" other)))
            |> List.fold
                (fun acc r ->
                    match acc, r with
                    | Error e, _ -> Error e
                    | Ok xs, Ok x -> Ok(xs @ [ x ])
                    | Ok _, Error e -> Error e)
                (Ok [])

    /// The pipeline steps that reduce a `t`, `y` table to one row of sums.
    let private sumSteps: Transform list = [
        Derive("ty", Col "t" *. Col "y")
        Derive("tt", Col "t" *. Col "t")
        GroupBy(
            [],
            [
                {
                    Name = "st"
                    Fn = AggFn.Sum
                    Of = "t"
                    Weight = None
                }
                {
                    Name = "sy"
                    Fn = AggFn.Sum
                    Of = "y"
                    Weight = None
                }
                {
                    Name = "sty"
                    Fn = AggFn.Sum
                    Of = "ty"
                    Weight = None
                }
                {
                    Name = "stt"
                    Fn = AggFn.Sum
                    Of = "tt"
                    Weight = None
                }
            ]
        )
    ]

    /// The prediction at `t` over the sums row, in display units:
    /// (A + B·t)·m / (D·s), one `Quotient`.
    let private prediction (declaration: ForecastDeclaration) (count: int) (t: int64) : ColExpr =
        let m, s = ForecastDeclaration.scaling declaration.Format

        let n, st, sy, sty, stt =
            int' (int64 count), Col "st", Col "sy", Col "sty", Col "stt"

        let d = (n *. stt) -. (st *. st)
        let a = (sy *. stt) -. (st *. sty)
        let b = (n *. sty) -. (st *. sy)
        Quotient((a +. (b *. int' t)) *. literal (decimal m), d *. literal (decimal s), rounding declaration)

    let private predict
        (declaration: ForecastDeclaration)
        (points: (int64 * decimal) list)
        (targets: int64 list)
        : Result<decimal list, ForecastRefusal> =
        let name = declaration.Name

        match table [ "t", points |> List.map (fst >> decimal); "y", points |> List.map snd ] with
        | Error e -> Error(EvaluationFailed(name, e))
        | Ok source ->
            let columns = targets |> List.mapi (fun k _ -> sprintf "p%d" k)

            let steps =
                sumSteps
                @ (List.zip columns targets
                   |> List.map (fun (column, t) -> Derive(column, prediction declaration (List.length points) t)))

            run name steps source columns
            |> Result.bind (fun values ->
                if values |> List.exists Option.isNone then
                    Error(DegenerateDesign name)
                else
                    Ok(values |> List.choose id))

    /// The backtest error of `predicted` against `actuals` (one per origin,
    /// in display units), in the declared measure, rounded once. Every
    /// method's backtest is measured through it.
    let backtestError
        (declaration: ForecastDeclaration)
        (points: int)
        (actuals: decimal list)
        (predicted: decimal list)
        : Result<decimal, ForecastRefusal> =
        let name = declaration.Name
        let m, s = ForecastDeclaration.scaling declaration.Format

        if List.isEmpty actuals then
            Error(TooLittleHistory(name, points, 3))
        else
            match table [ "y", actuals; "p", predicted ] with
            | Error e -> Error(EvaluationFailed(name, e))
            | Ok source ->
                let count = int' (int64 (List.length actuals))
                // |y·m − p·s|: the error in display units, times s.
                let error =
                    ApplyFn(Abs, [ (Col "y" *. literal (decimal m)) -. (Col "p" *. literal (decimal s)) ])

                let steps =
                    match declaration.ErrorMeasure with
                    | ForecastErrorMeasure.Mae -> [
                        Derive("e", error)
                        GroupBy(
                            [],
                            [
                                {
                                    Name = "se"
                                    Fn = AggFn.Sum
                                    Of = "e"
                                    Weight = None
                                }
                            ]
                        )
                        Derive("error", Quotient(Col "se", count *. literal (decimal s), rounding declaration))
                      ]
                    | ForecastErrorMeasure.Mape -> [
                        Derive(
                            "pe",
                            Quotient(
                                error *. literal 100m,
                                ApplyFn(Abs, [ Col "y" ]) *. literal (decimal m),
                                rounding declaration
                            )
                        )
                        GroupBy(
                            [],
                            [
                                {
                                    Name = "spe"
                                    Fn = AggFn.Sum
                                    Of = "pe"
                                    Weight = None
                                }
                                {
                                    Name = "zeros"
                                    Fn = AggFn.Count
                                    Of = "pe"
                                    Weight = None
                                }
                            ]
                        )
                        Derive("error", Quotient(Col "spe", count, rounding declaration))
                      ]

                let columns =
                    match declaration.ErrorMeasure with
                    | ForecastErrorMeasure.Mae -> [ "error" ]
                    | ForecastErrorMeasure.Mape -> [ "error"; "zeros" ]

                match run name steps source columns with
                | Error e -> Error e
                | Ok [ Some error ] -> Ok error
                | Ok [ Some error; Some counted ] when counted = decimal (List.length actuals) -> Ok error
                // A null percentage error (a zero actual) is not counted.
                | Ok [ _; Some _ ] -> Error(ZeroActual name)
                | Ok _ -> Error(EvaluationFailed(name, "no backtest"))

    /// The tool's fit and backtest over `points`, predicting at `targets`.
    let evaluate
        (declaration: ForecastDeclaration)
        (points: (int64 * decimal) list)
        (targets: int64 list)
        : Result<ForecastResult, ForecastRefusal> =
        let origins () =
            [ 2 .. List.length points - 1 ]
            |> List.map (fun o -> predict declaration (List.take o points) [ fst (List.item o points) ])

        // The same order of refusal as the gate's: the forecast, then the
        // backtest's origins, then the backtest.
        match predict declaration points targets with
        | Error e -> Error e
        | Ok forecast ->
            let origins = origins ()

            match
                origins
                |> List.tryPick (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some e -> Error e
            | None ->
                let predicted = origins |> List.collect (Result.defaultValue [])
                let actuals = [ for o in 2 .. List.length points - 1 -> snd (List.item o points) ]

                backtestError declaration (List.length points) actuals predicted
                |> Result.map (fun error -> {
                    Points = forecast
                    Intervals = []
                    Error = error
                    Fit = None
                })

/// The fitted methods' evaluation: the series and the calendar features
/// joined by the period's label, fitted by `Fuaran.Compute`'s `Fit` and
/// scored by its `Predict`, each figure rounded once in decimal from the
/// kernel's float. The tool and the gate both evaluate through it: the
/// pinned kernel is the re-derivation, so the gate's bytes equal the tool's.
module internal ForecastFit =
    open Fuaran.Core
    open Fuaran.Compute

    let private literal = CalculationCompute.literal
    let private ( *. ) a b = Binary(Mul, a, b)

    /// One period of the frame: its index from the history's first period,
    /// its label, its value (none for a period ahead) and its features.
    type private Row = {
        T: int64
        Period: string
        Y: decimal option
        Features: ForecastCalendarPeriod
    }

    /// The features a fit over a window carries as terms: the
    /// period-of-cycle indicator under the seasonal method, the long-cycle
    /// flag and each declared event where the window holds it.
    type private Terms = {
        Season: bool
        LongCycle: bool
        Events: string list
    }

    let private seasonal (declaration: ForecastDeclaration) =
        declaration.Method = ForecastMethod.LinearTrendSeasonal

    let private termsOver (declaration: ForecastDeclaration) (window: Row list) : Terms = {
        Season = seasonal declaration
        LongCycle = seasonal declaration && window |> List.exists _.Features.LongCycle
        Events =
            declaration.Events
            |> List.filter (fun e -> window |> List.exists (fun r -> List.contains e r.Features.Events))
    }

    /// The design's width over `window`: the intercept, the trend, one
    /// indicator per period index past the first, and each flag.
    let private width (terms: Terms) (window: Row list) : int =
        let seasons =
            if terms.Season then
                (window |> List.map _.Features.PeriodIndex |> List.distinct |> List.length) - 1
            else
                0

        2 + seasons + (if terms.LongCycle then 1 else 0) + List.length terms.Events

    /// The first feature `row` has that a fit over `window` has no term for.
    let private unseen (declaration: ForecastDeclaration) (terms: Terms) (window: Row list) (row: Row) : string option =
        if
            terms.Season
            && not (
                window
                |> List.exists (fun r -> r.Features.PeriodIndex = row.Features.PeriodIndex)
            )
        then
            Some(sprintf "period index %d" row.Features.PeriodIndex)
        elif seasonal declaration && row.Features.LongCycle && not terms.LongCycle then
            Some "the long-cycle flag"
        else
            declaration.Events
            |> List.tryFind (fun e -> List.contains e row.Features.Events && not (List.contains e terms.Events))
            |> Option.map (sprintf "event '%s'")

    let private predictors (terms: Terms) : (string * ColExpr) list = [
        "t", Col "t"
        if terms.Season then
            ForecastCalendarFeatures.SeasonColumn, Col ForecastCalendarFeatures.SeasonColumn
        if terms.LongCycle then
            ForecastCalendarFeatures.LongCycleColumn, Col ForecastCalendarFeatures.LongCycleColumn
        for e in terms.Events do
            let column = ForecastCalendarFeatures.eventColumn e
            column, Col column
    ]

    let private spec (terms: Terms) (output: FitOutput) : FitSpec = {
        FitSpec.ols "y" (predictors terms) with
            Output = output
    }

    let private tableOf (columns: (string * ColumnType * Cell list) list) : Result<Table, string> =
        let built =
            columns
            |> List.map (fun (name, ty, cells) ->
                Column.ofCells name ty cells
                |> Result.map (fun c -> Field.create name ty, c)
                |> Result.mapError (sprintf "%A"))

        match
            built
            |> List.tryPick (function
                | Error e -> Some e
                | Ok _ -> None)
        with
        | Some e -> Error e
        | None ->
            let pairs = built |> List.choose Result.toOption

            Ok {
                Schema = pairs |> List.map fst
                Columns = pairs |> List.map snd
            }

    let private flag (set: bool) = Cell.Int(if set then 1 else 0)

    /// The calendar features as a table keyed by the period's label: the
    /// period index as text, the long-cycle flag and each declared event.
    let private calendarTable (calendar: ForecastCalendarFeatures) : Result<Table, string> =
        let periods = calendar.Periods

        tableOf [
            ForecastCalendarFeatures.PeriodColumn, StringType, periods |> List.map (fun p -> Str p.Period)
            ForecastCalendarFeatures.SeasonColumn, StringType, periods |> List.map (fun p -> Str(string p.PeriodIndex))
            ForecastCalendarFeatures.LongCycleColumn, IntType, periods |> List.map (fun p -> flag p.LongCycle)
            for e in calendar.Events do
                ForecastCalendarFeatures.eventColumn e,
                IntType,
                periods |> List.map (fun p -> flag (List.contains e p.Events))
        ]

    /// `rows` joined with the calendar features by the period's label, in
    /// period order.
    let private frame (calendar: Table) (rows: Row list) : Result<Table, string> =
        let values = rows |> List.choose _.Y

        let series =
            tableOf [
                ForecastCalendarFeatures.PeriodColumn, StringType, rows |> List.map (fun r -> Str r.Period)
                "t", IntType, rows |> List.map (fun r -> Cell.Int(int r.T))
                if values.Length = rows.Length then
                    "y", DecimalType, values |> List.choose (fun v -> Cell.decimal (CalculationCompute.text v))
            ]

        series
        |> Result.bind (fun source ->
            DataFrame.evalPipeline
                [
                    Join(
                        Embedded calendar,
                        [ ForecastCalendarFeatures.PeriodColumn, ForecastCalendarFeatures.PeriodColumn ],
                        Inner
                    )
                    Transform.sortBy [ "t", Asc ]
                ]
                source
            |> Result.mapError DataFrame.errorString)

    let private rowsOf (table: Table) (from: int) (count: int) : Result<Table, string> =
        DataFrame.evalPipeline [ Transform.limit count from ] table
        |> Result.mapError DataFrame.errorString

    let private decimalsOf (name: string) (column: string) (table: Table) : Result<decimal list, ForecastRefusal> =
        let cells =
            Table.tryColumn column table
            |> Option.map Column.toCells
            |> Option.defaultValue []

        cells
        |> List.map (fun cell ->
            match cell with
            | Cell.Decimal digits ->
                match
                    Decimal.TryParse(
                        digits,
                        NumberStyles.AllowLeadingSign ||| NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture
                    )
                with
                | true, value -> Ok value
                | _ -> Error(ResultOutOfRange name)
            | Null
            | Cell.Int _
            | Cell.Int64 _
            | Cell.Float _
            | Cell.Bool _
            | Cell.Str _
            | Cell.Date _
            | Cell.Timestamp _ -> Error(EvaluationFailed(name, sprintf "unexpected %s cell %A" column cell)))
        |> List.fold
            (fun acc r ->
                match acc, r with
                | Error e, _ -> Error e
                | Ok xs, Ok x -> Ok(xs @ [ x ])
                | Ok _, Error e -> Error e)
            (Ok [])

    /// A kernel figure in display units, rounded once in decimal.
    let private display (declaration: ForecastDeclaration) (column: string) : ColExpr =
        let m, s = ForecastDeclaration.scaling declaration.Format

        Quotient(
            Cast(DecimalType, Col column) *. literal (decimal m),
            literal (decimal s),
            ForecastCompute.rounding declaration
        )

    /// `targets` scored against a fit of `terms` over `training`, in display
    /// units, with the interval at `level` when one is asked for.
    let private score
        (declaration: ForecastDeclaration)
        (terms: Terms)
        (training: Table)
        (targets: Table)
        (level: decimal option)
        : Result<decimal list * (decimal * decimal) list, ForecastRefusal> =
        let name = declaration.Name

        let predict =
            Predict {
                Fit = spec terms FitOutput.Coefficients
                Model = PredictModel.Training(Embedded training)
                Scale = PredictScale.Response
                Interval =
                    level
                    |> Option.map (fun l -> {
                        Kind = IntervalKind.Prediction
                        Level = Slot.Lit(float l)
                    })
            }

        let steps = [
            predict
            Derive("point", display declaration "predicted")
            if level.IsSome then
                Derive("lower_bound", display declaration "lower")
                Derive("upper_bound", display declaration "upper")
        ]

        match DataFrame.evalPipeline steps targets with
        | Error e -> Error(EvaluationFailed(name, DataFrame.errorString e))
        | Ok result ->
            decimalsOf name "point" result
            |> Result.bind (fun points ->
                if level.IsNone then
                    Ok(points, [])
                else
                    decimalsOf name "lower_bound" result
                    |> Result.bind (fun lower ->
                        decimalsOf name "upper_bound" result
                        |> Result.map (fun upper -> points, List.zip lower upper)))

    /// The fit over `training` checked by its own tables: an aliased term is
    /// a rank-deficient design, and a fit that did not converge is refused;
    /// and its summary, for the reader.
    let private checkedFit
        (declaration: ForecastDeclaration)
        (terms: Terms)
        (training: Table)
        : Result<ForecastFit, ForecastRefusal> =
        let name = declaration.Name

        let run output =
            DataFrame.evalPipeline [ Fit(spec terms output) ] training
            |> Result.mapError (fun e -> EvaluationFailed(name, DataFrame.errorString e))

        let cells column table =
            Table.tryColumn column table
            |> Option.map Column.toCells
            |> Option.defaultValue []

        // The summary is informative and never cited, so its figures are
        // read as the kernel states them and rounded here.
        let rounded (places: int) (cell: Cell) =
            match cell with
            | Float f when Double.IsFinite f -> Some(Decimal.Round(decimal f, places, MidpointRounding.ToEven))
            | Float _
            | Null
            | Cell.Int _
            | Cell.Int64 _
            | Cell.Decimal _
            | Bool _
            | Str _
            | Cell.Date _
            | Cell.Timestamp _ -> None

        run FitOutput.Coefficients
        |> Result.bind (fun coefficients ->
            let aliased =
                List.zip (cells "term" coefficients) (cells "estimate" coefficients)
                |> List.choose CellRead.textWhereNull

            if not (List.isEmpty aliased) then
                Error(RankDeficient(name, aliased))
            else
                run FitOutput.Summary
                |> Result.bind (fun summary ->
                    if cells "converged" summary = [ Bool false ] then
                        Error(NotConverged name)
                    else
                        Ok {
                            Points = Table.rowCount training
                            RSquared = cells "r2" summary |> List.tryHead |> Option.bind (rounded 4)
                            Sigma =
                                cells "sigma" summary
                                |> List.tryHead
                                |> Option.bind (rounded declaration.Rounding.Places)
                        }))

    /// The fitted method's forecast over `points` (period index from
    /// `first`, value; in period order) at `targets`, with its interval and
    /// its backtest. The backtest is rolling-origin, one period ahead, from
    /// every origin whose earlier points hold each feature of the period it
    /// predicts and outnumber the design's columns; an origin that does not
    /// is not scored.
    let evaluate
        (calendar: ForecastCalendarFeatures * Map<int64, ForecastCalendarPeriod>)
        (declaration: ForecastDeclaration)
        (first: int64)
        (points: (int64 * decimal) list)
        (targets: int64 list)
        : Result<ForecastResult, ForecastRefusal> =
        let name = declaration.Name
        let features, byIndex = calendar
        let label = ForecastPeriodIndex.label declaration.Period
        let failed (e: string) = EvaluationFailed(name, e)

        let rowOf (t: int64) (y: decimal option) =
            let period = label (first + t)

            match byIndex.TryFind(first + t) with
            | None -> Error(CalendarGap(name, period))
            | Some f ->
                Ok {
                    T = t
                    Period = period
                    Y = y
                    Features = f
                }

        let collect (rows: Result<'a, ForecastRefusal> list) : Result<'a list, ForecastRefusal> =
            rows
            |> List.fold
                (fun acc r ->
                    match acc, r with
                    | Error e, _ -> Error e
                    | Ok xs, Ok x -> Ok(xs @ [ x ])
                    | Ok _, Error e -> Error e)
                (Ok [])

        // One period ahead from every origin the history can score.
        let backtest (history: Row list) (training: Table) =
            [ 2 .. List.length history - 1 ]
            |> List.choose (fun o ->
                let window = List.take o history
                let row = List.item o history
                let terms = termsOver declaration window

                if o > width terms window && (unseen declaration terms window row).IsNone then
                    Some(o, terms, row)
                else
                    None)
            |> List.map (fun (o, terms, row) ->
                match rowsOf training 0 o, rowsOf training o 1 with
                | Ok window, Ok target ->
                    score declaration terms window target None
                    |> Result.map (fun (predicted, _) -> row.Y.Value, List.exactlyOne predicted)
                | Error e, _
                | _, Error e -> Error(failed e))
            |> collect

        match
            collect (points |> List.map (fun (t, y) -> rowOf t (Some y))),
            collect (targets |> List.map (fun t -> rowOf t None))
        with
        | Error e, _
        | _, Error e -> Error e
        | Ok history, Ok ahead ->
            let terms = termsOver declaration history

            match
                ahead
                |> List.tryPick (fun r -> unseen declaration terms history r |> Option.map (fun f -> f, r))
            with
            | Some(feature, row) -> Error(FeatureUnseen(name, feature, row.Period))
            | None ->
                calendarTable features
                |> Result.mapError failed
                |> Result.bind (fun calendarFeatures ->
                    frame calendarFeatures history
                    |> Result.mapError failed
                    |> Result.bind (fun training ->
                        frame calendarFeatures ahead
                        |> Result.mapError failed
                        |> Result.map (fun scored -> training, scored)))
                |> Result.bind (fun (training, scored) ->
                    checkedFit declaration terms training
                    |> Result.bind (fun fit ->
                        score declaration terms training scored declaration.IntervalLevel
                        |> Result.bind (fun (forecast, intervals) ->
                            backtest history training
                            |> Result.bind (fun pairs ->
                                ForecastCompute.backtestError
                                    declaration
                                    (List.length history)
                                    (List.map fst pairs)
                                    (List.map snd pairs))
                            |> Result.map (fun error -> {
                                Points = forecast
                                Intervals = intervals
                                Error = error
                                Fit = Some fit
                            }))))

module NarrativeForecasts =

    /// The most periods of history a forecast is fitted over: periods of the
    /// declared grain, however fine the Facts summed into them.
    [<Literal>]
    let MaxHistory = 366

    /// The certificate attribute naming the grain a forecast's points were
    /// summed from (`day`), on the admission of a forecast whose series is
    /// published at a finer grain than it is declared at. Its inputs are then
    /// every Fact summed, in period order.
    [<Literal>]
    let SourceGrainAttribute = "sourceGrain"

    /// No forecasts: no tool, no kind.
    let empty: NarrativeForecasts = { ByName = Map.empty; Calendar = None }

    /// Is nothing declared?
    let isEmpty (forecasts: NarrativeForecasts) : bool = Map.isEmpty forecasts.ByName

    /// The declaration named `name`, when one is.
    let tryFind (name: string) (forecasts: NarrativeForecasts) : ForecastDeclaration option =
        forecasts.ByName.TryFind name

    /// Must a forecast carry an interval at `surface`? At every surface that
    /// publishes beyond the conversation — a published narrative, an export,
    /// a webhook, a peer — it must; in a tool result or retrieved context it
    /// may carry its backtest error instead.
    let requiresInterval (surface: FactEgressSurface) : bool =
        match surface with
        | FactToolResult
        | FactRetrieval -> false
        | _ -> true

    let private validName (name: string) =
        not (String.IsNullOrEmpty name)
        && name |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_')

    let private isCurrencyCode (code: string) =
        not (isNull code) && code.Length = 3 && code |> Seq.forall Char.IsAsciiLetter

    let private refusalsOf
        (calendar: ForecastCalendarFeatures option)
        (declaration: ForecastDeclaration)
        : string list =
        [
            let name = declaration.Name
            let methodName = ForecastMethod.name declaration.Method

            if not (validName name) then
                yield sprintf "forecast name '%s' must be letters, digits, '-' and '_'" name

            if declaration.Version < 1 then
                yield sprintf "forecast '%s' has version %d; a version is 1 or more" name declaration.Version

            if declaration.Method = ForecastMethod.ModelLine then
                yield
                    sprintf
                        "forecast '%s' cannot be declared %s; allowlist a model line on FactsComposeOptions.ModelForecasts"
                        name
                        methodName

            if
                List.isEmpty declaration.Metrics
                || declaration.Metrics |> List.exists String.IsNullOrWhiteSpace
            then
                yield sprintf "forecast '%s' must name at least one metric, and no empty one" name

            if declaration.MinimumHistory < 3 || declaration.MinimumHistory > MaxHistory then
                yield
                    sprintf
                        "forecast '%s' needs %d periods of history; a minimum history is 3 to %d"
                        name
                        declaration.MinimumHistory
                        MaxHistory

            if declaration.MaximumHorizon < 1 then
                yield
                    sprintf
                        "forecast '%s' reaches %d periods ahead; a horizon is 1 or more"
                        name
                        declaration.MaximumHorizon

            if
                declaration.MaximumHorizonFraction <= 0m
                || declaration.MaximumHorizonFraction > 1m
            then
                yield
                    sprintf
                        "forecast '%s' reaches %s of its history ahead; the fraction is above 0 and at most 1"
                        name
                        (declaration.MaximumHorizonFraction.ToString CultureInfo.InvariantCulture)

            for label in declaration.StructuralBreaks do
                if (ForecastPeriodIndex.tryParse declaration.Period label).IsNone then
                    yield
                        sprintf "forecast '%s' declares a break at '%s', which is not a period of its grain" name label

            if
                String.IsNullOrWhiteSpace declaration.Label
                || not (declaration.Label |> Seq.forall (fun c -> Char.IsLetter c || c = ' '))
            then
                yield sprintf "forecast '%s' has label '%s'; a label is letters and spaces" name declaration.Label

            if declaration.Rounding.Places < 0 || declaration.Rounding.Places > 10 then
                yield sprintf "forecast '%s' rounds to %d places; places are 0 to 10" name declaration.Rounding.Places

            match declaration.Format with
            | CalculationFormat.Currency code when not (isCurrencyCode code) ->
                yield sprintf "forecast '%s' names currency '%s', which is not an ISO 4217 code" name code
            | _ -> ()

            match declaration.IntervalLevel with
            | Some _ when declaration.Method = ForecastMethod.LinearTrend ->
                yield
                    sprintf
                        "forecast '%s' is declared linearTrend, which states no interval; declare a fitted method for one"
                        name
            | Some level when level <= 0m || level >= 1m ->
                yield
                    sprintf
                        "forecast '%s' states a %s interval; a level is strictly between 0 and 1"
                        name
                        (level.ToString CultureInfo.InvariantCulture)
            | _ -> ()

            for event, count in declaration.Events |> List.countBy id do
                if count > 1 then
                    yield sprintf "forecast '%s' names event '%s' more than once" name event

            match declaration.Method, calendar with
            | ForecastMethod.LinearTrend, _ when not (List.isEmpty declaration.Events) ->
                yield sprintf "forecast '%s' is declared linearTrend, which reads no event" name
            | ForecastMethod.LinearTrend, _ -> ()
            | _, None ->
                yield
                    sprintf
                        "forecast '%s' is declared %s, which reads calendar features, and none are declared"
                        name
                        methodName
            | _, Some calendar ->
                if calendar.Period <> declaration.Period then
                    yield
                        sprintf "forecast '%s' is read in another grain than its calendar features are labelled in" name

                for event in declaration.Events do
                    if not (List.contains event calendar.Events) then
                        yield
                            sprintf
                                "forecast '%s' names event '%s', which the calendar features do not declare"
                                name
                                event

                // The intercept, the trend, the period-of-cycle indicators and
                // each flag, and one point more, so the fit has a residual.
                let columns =
                    match declaration.Method with
                    | ForecastMethod.LinearTrendSeasonal -> calendar.CycleLength + 2 + List.length declaration.Events
                    | _ -> 2 + List.length declaration.Events

                if declaration.MinimumHistory <= columns then
                    yield
                        sprintf
                            "forecast '%s' is declared %s with a minimum history of %d periods; it needs more than %d"
                            name
                            methodName
                            declaration.MinimumHistory
                            columns

                if
                    declaration.Method = ForecastMethod.LinearTrendWithEvents
                    && List.isEmpty declaration.Events
                then
                    yield sprintf "forecast '%s' is declared linearTrendWithEvents and names no event" name
        ]

    let private declareOver
        (calendar: ForecastCalendarFeatures option)
        (declarations: ForecastDeclaration list)
        : Result<NarrativeForecasts, string list> =
        let duplicates =
            declarations
            |> List.countBy _.Name
            |> List.filter (fun (_, n) -> n > 1)
            |> List.map (fun (name, _) -> sprintf "forecast '%s' is declared more than once" name)

        let calendarRefusals =
            calendar
            |> Option.map ForecastCalendarFeatures.refusals
            |> Option.defaultValue []

        match
            calendarRefusals
            @ (declarations |> List.collect (refusalsOf calendar))
            @ duplicates
        with
        | [] ->
            Ok {
                ByName = declarations |> List.map (fun d -> d.Name, d) |> Map.ofList
                Calendar = calendar |> Option.map (fun c -> c, ForecastCalendarFeatures.byIndex c)
            }
        | refusals -> Error refusals

    /// Validate and hold `declarations`, with no calendar features. Every
    /// problem is refused by name: a malformed name, a version below 1, no
    /// metric, a minimum history outside 3 to `MaxHistory`, a horizon below
    /// 1, a horizon fraction outside (0, 1], a break that is not a period of
    /// the grain, a label that is not words, places outside 0 to 10, a
    /// currency code that is not ISO 4217, an interval level outside (0, 1)
    /// or on `linearTrend`, an event named twice or on `linearTrend`, a
    /// fitted method (which needs calendar features), and a name declared
    /// twice.
    let declare (declarations: ForecastDeclaration list) : Result<NarrativeForecasts, string list> =
        declareOver None declarations

    /// Validate and hold `declarations` over the deployment's calendar
    /// features. Every problem `declare` refuses is refused, and every
    /// problem with the calendar (`ForecastCalendarFeatures.refusals`), a
    /// fitted method's event the calendar does not declare, a grain other
    /// than the calendar's, a fitted method's minimum history no larger than
    /// its design, and `linearTrendWithEvents` naming no event.
    let declareWithCalendar
        (calendar: ForecastCalendarFeatures)
        (declarations: ForecastDeclaration list)
        : Result<NarrativeForecasts, string list> =
        declareOver (Some calendar) declarations

    let private declared (forecasts: NarrativeForecasts) (name: string) =
        match tryFind name forecasts with
        | Some declaration -> Ok declaration
        | None -> Error(UndeclaredForecast(name, forecasts.ByName |> Map.toList |> List.map fst))

    // ── Reading the series ────────────────────────────────────────

    /// The `Computed` operation id a forecast asserted as a fact carries
    /// (`ForecastFacts`): its method is `Computed(FactOperationId,
    /// <declaration>@<version>, <as-of and history>)`.
    [<Literal>]
    let FactOperationId = "toolup.facts.forecast"

    /// Whether `fact` is a forecast asserted as a fact. A series never reads
    /// one: a forecast is never history, and never fills a gap.
    let internal isAssertedForecast (fact: Fact) : bool =
        match fact.Method with
        | Computed(operationId, _, _) -> operationId = FactOperationId
        | HumanAsserted _
        | Imported _ -> false

    /// The request checked against the declaration: the history's first and
    /// last period indices.
    let private window
        (declaration: ForecastDeclaration)
        (registry: Grounding.IMetricRegistry option)
        (series: ForecastSeries)
        (from: string)
        (to': string)
        (horizon: int)
        : Result<int64 * int64, ForecastRefusal> =
        let name = declaration.Name
        let parse = ForecastPeriodIndex.tryParse declaration.Period

        let grain =
            sprintf "%s (%s)" (ForecastRollUp.one declaration.Period) (ForecastRollUp.example declaration.Period)

        match parse from, parse to' with
        | None, _ -> Error(MalformedRequest(sprintf "'%s' is not %s" from grain))
        | _, None -> Error(MalformedRequest(sprintf "'%s' is not %s" to' grain))
        | Some first, Some last when last < first ->
            Error(MalformedRequest(sprintf "the history ends at %s, before it starts at %s" to' from))
        | Some first, Some last ->
            let periods = int (min (last - first + 1L) (int64 Int32.MaxValue))

            let cap =
                min
                    declaration.MaximumHorizon
                    (int (Math.Floor(declaration.MaximumHorizonFraction * decimal (min periods MaxHistory))))

            let currency =
                match declaration.Format, registry with
                | CalculationFormat.Currency _, None -> Some(CurrencyUncheckable name)
                | CalculationFormat.Currency code, Some registry ->
                    match registry.TryGetMetric series.Metric with
                    | None -> Some(MetricUnregistered series.Metric)
                    | Some definition ->
                        let unit =
                            MetricUnit.currency definition.Unit
                            |> Option.defaultValue (MetricUnit.text definition.Unit)

                        if String.Equals(unit, code, StringComparison.OrdinalIgnoreCase) then
                            None
                        else
                            Some(CurrencyMismatch(series.Metric, unit, code.ToUpperInvariant()))
                | _ -> None

            let breaks =
                declaration.StructuralBreaks
                |> List.tryFind (fun label ->
                    match parse label with
                    | Some b -> b > first && b <= last
                    | None -> false)

            if not (List.contains series.Metric declaration.Metrics) then
                Error(MetricUndeclared(name, series.Metric, declaration.Metrics))
            elif currency.IsSome then
                Error currency.Value
            elif horizon < 1 then
                Error(MalformedRequest(sprintf "a horizon is 1 or more periods, and %d was asked for" horizon))
            elif periods < declaration.MinimumHistory then
                Error(TooLittleHistory(name, periods, declaration.MinimumHistory))
            elif periods > MaxHistory then
                Error(HistoryTooLong(name, periods, MaxHistory))
            elif horizon > cap then
                Error(HorizonOverCap(name, horizon, cap))
            else
                match breaks with
                | Some label -> Error(StructuralBreak(name, label))
                | None -> Ok(first, last)

    /// The grain the series' Facts are summed from at the declared grain, or
    /// `None` to read them at it: a finer grain only for a metric the
    /// registry declares additive.
    let private additive
        (registry: Grounding.IMetricRegistry option)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (source: ForecastPeriod option)
        : Result<ForecastPeriod option, ForecastRefusal> =
        match source, registry with
        | None, _ -> Ok None
        | Some fine, None ->
            Error(
                EvaluationFailed(
                    declaration.Name,
                    sprintf
                        "metric '%s' is published by %s, and no metric registry is composed to say whether it adds up"
                        series.Metric
                        (ForecastRollUp.prose fine)
                )
            )
        | Some fine, Some registry ->
            match registry.TryGetMetric series.Metric with
            | None -> Error(MetricUnregistered series.Metric)
            | Some definition when (Grounding.RollUp.additiveTolerance definition.RollUp).IsSome -> Ok(Some fine)
            | Some _ ->
                Error(
                    EvaluationFailed(
                        declaration.Name,
                        ForecastRollUp.describeNotAdditive series.Metric declaration.Period fine
                    )
                )

    /// The grain the tool reads the series from, judged from the Facts it
    /// holds over the history (`ForecastRollUp.sourceOf`).
    let private detected
        (registry: Grounding.IMetricRegistry option)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (facts: Fact list)
        : Result<ForecastPeriod option, ForecastRefusal> =
        match ForecastRollUp.sourceOf declaration.Period (facts |> List.map _.Period) with
        | Error mismatch ->
            Error(
                EvaluationFailed(
                    declaration.Name,
                    ForecastRollUp.describeMismatch series.Metric declaration.Period mismatch
                )
            )
        | Ok source -> additive registry declaration series source

    let private valueOf (fact: Fact) =
        match fact.Value with
        | Scalar d -> DecimalText.toDecimal d
        | _ -> 0m

    /// The series' points from `first` to `last` in period order (index,
    /// value, the Facts it reads) as the store holds them `asOf` (`None`:
    /// now), every one present, a single number, and admitted to a forecast at
    /// every one of `surfaces` (`DerivedFigure.judgeAt`); with the grain `sourceFor` reads it from, given the
    /// Facts over the history: `None`, a point is one Fact of the declared
    /// grain; a finer grain, a point is the sum of the Facts of every finer
    /// period it spans.
    let private readSeries
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surfaces: FactEgressSurface list)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (first: int64)
        (last: int64)
        (asOf: DateTime option)
        (sourceFor: Fact list -> Result<ForecastPeriod option, ForecastRefusal>)
        : Async<
              Result<
                  (ForecastPeriod option * (int64 * decimal * Fact list) list) *
                  (FactEgressSurface * DeclassifiedInput list) list,
                  ForecastRefusal
               >
           >
        =
        async {
            let grain = declaration.Period

            let query = {
                FactQuery.all with
                    Subject = Some series.Subject
                    Metric = Some(MetricRef series.Metric)
                    PeriodOverlaps =
                        Some {
                            From = Instant.ofDateTime (ForecastPeriodIndex.start grain first)
                            To = Instant.ofDateTime (ForecastPeriodIndex.start grain (last + 1L))
                            Label = None
                        }
                    AsOf = asOf
            }

            let! facts = store.Query(scope, query) |> FactStoreResult.orRaiseAsync

            // An asserted forecast is never a point of the series.
            let facts = facts |> List.filter (isAssertedForecast >> not)

            match sourceFor facts with
            | Error refusal -> return Error refusal
            | Ok source ->
                // A Fact of another extent is not a point of this series.
                let read, low, high =
                    match source with
                    | None -> grain, first, last
                    | Some fine ->
                        fine, fst (ForecastRollUp.span grain fine first), snd (ForecastRollUp.span grain fine last)

                let points =
                    facts
                    |> List.choose (fun fact ->
                        ForecastPeriodIndex.ofExtent read fact.Period
                        |> Option.filter (fun i -> i >= low && i <= high)
                        |> Option.map (fun i -> i, fact))

                let ids = points |> List.map (fun (_, f) -> f.FactId)

                let! judged =
                    DerivedFigure.judgeAt
                        disclosure
                        scope
                        principal
                        surfaces
                        FactOperationId
                        (ForecastDeclaration.methodVersion declaration)
                        ids

                let byIndex = points |> List.groupBy fst |> Map.ofList
                let label = ForecastPeriodIndex.label grain

                let pointAt (i: int64) : Result<decimal * Fact list, ForecastRefusal> =
                    match source with
                    | None ->
                        match byIndex.TryFind i |> Option.defaultValue [] with
                        | [] -> Error(GapInHistory(declaration.Name, label i))
                        | [ _, fact ] ->
                            match fact.Value with
                            | Scalar _ -> Ok(valueOf fact, [ fact ])
                            | Absent _ -> Error(GapInHistory(declaration.Name, label i))
                            | _ -> Error(PointNotANumber fact.FactId)
                        | many -> Error(CompetingPoints(label i, many |> List.map (fun (_, f) -> f.FactId)))
                    | Some fine ->
                        match ForecastRollUp.periodOf grain fine (byIndex |> Map.map (fun _ -> List.map snd)) i with
                        | Ok(summed, total) -> Ok(total, summed)
                        // An incomplete period is a gap, never a partial sum.
                        | Error ForecastRollUp.Missing -> Error(GapInHistory(declaration.Name, label i))
                        | Error(ForecastRollUp.Competing(period, ids)) -> Error(CompetingPoints(period, ids))
                        | Error(ForecastRollUp.NotANumber id) -> Error(PointNotANumber id)
                        | Error ForecastRollUp.TooLarge -> Error(ResultOutOfRange declaration.Name)

                match judged with
                | Error(id, policyRef) -> return Error(PointWithheld(id, policyRef))
                | Ok admitted ->
                    return
                        [ first..last ]
                        |> List.fold
                            (fun acc i ->
                                match acc with
                                | Error e -> Error e
                                | Ok xs -> pointAt i |> Result.map (fun (value, read) -> (i, value, read) :: xs))
                            (Ok [])
                        |> Result.map (fun xs -> (source, List.rev xs), admitted)
        }

    /// `record` released: its admitted inputs' crossings recorded at each
    /// surface that admitted one (`DerivedFigure.record`), and the record
    /// naming them. A surface that refuses (a declassification budget)
    /// withholds the forecast under its ref.
    let private released
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (admitted: (FactEgressSurface * DeclassifiedInput list) list)
        (record: ForecastRecord)
        : Async<Result<ForecastRecord, ForecastRefusal>> =
        async {
            match!
                DerivedFigure.record
                    disclosure
                    scope
                    principal
                    FactOperationId
                    (ForecastDeclaration.methodVersion record.Declaration)
                    record.Reference
                    record.Series.Metric
                    admitted
            with
            | Error(input, policyRef) -> return Error(PointWithheld(input.FactId, policyRef))
            | Ok() ->
                return
                    Ok {
                        record with
                            Declassified = DerivedFigure.declassified admitted
                    }
        }

    /// The evaluation the tool (`gate = false`) or the gate fits
    /// `declaration` through: `linearTrend`'s two independent exact
    /// evaluations, or the fitted methods' one pinned kernel.
    let private evaluation
        (forecasts: NarrativeForecasts)
        (gate: bool)
        (declaration: ForecastDeclaration)
        : int64 -> (int64 * decimal) list -> int64 list -> Result<ForecastResult, ForecastRefusal> =
        match declaration.Method, forecasts.Calendar with
        // `declare` refuses a model line: `forecast_with_model` scores it.
        | ForecastMethod.ModelLine, _ ->
            fun _ _ _ -> Error(EvaluationFailed(declaration.Name, "a model line is scored by forecast_with_model"))
        | ForecastMethod.LinearTrend, _ when gate -> fun _ -> ForecastDeclaration.evaluate declaration
        | ForecastMethod.LinearTrend, _ -> fun _ -> ForecastCompute.evaluate declaration
        | _, Some calendar -> ForecastFit.evaluate calendar declaration
        // `declare` refuses a fitted method without calendar features.
        | _, None -> fun _ _ _ -> Error(EvaluationFailed(declaration.Name, "no calendar features are declared"))

    /// The record of the series `points` under `evaluate` — the tool's
    /// evaluation or the gate's. A series summed from a finer grain enters
    /// that grain into the content address and names it in the reference's
    /// last segment; one read at its own grain keeps the address and the
    /// reference it always had.
    let private recordOver
        (evaluate: int64 -> (int64 * decimal) list -> int64 list -> Result<ForecastResult, ForecastRefusal>)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (first: int64)
        (last: int64)
        (horizon: int)
        (source: ForecastPeriod option, points: (int64 * decimal * Fact list) list)
        : Result<ForecastRecord, ForecastRefusal> =
        // The period index runs from 0 at the history's first period, so the
        // sums stay small whatever the calendar.
        let history = points |> List.map (fun (i, value, _) -> i - first, value)
        let targets = [ for k in 1..horizon -> last - first + int64 k ]
        let read = points |> List.collect (fun (_, _, facts) -> facts)
        let asOf = read |> List.map _.AsOf |> List.max
        let inputs = read |> List.map _.FactId

        let extra =
            source
            |> Option.map (fun fine -> [ "source " + ForecastRollUp.name fine ])
            |> Option.defaultValue []

        evaluate first history targets
        |> Result.bind (ForecastDeclaration.recordWith extra declaration series first last horizon asOf inputs history)
        |> Result.map (fun record ->
            match source with
            | None -> record
            | Some fine -> {
                record with
                    Reference = record.Reference + "/" + ForecastRollUp.name fine
              })

    /// A declared forecast's reference id read with the grain its points
    /// were summed from, which a last segment past the address names.
    let private parseSummed (referenceId: string) =
        match ForecastDeclaration.parseReference referenceId with
        | Some parts -> Some(parts, None)
        | None ->
            let cut = referenceId.LastIndexOf '/'

            if cut < 0 then
                None
            else
                match
                    ForecastRollUp.tryParseName (referenceId.Substring(cut + 1)),
                    ForecastDeclaration.parseReference (referenceId.Substring(0, cut))
                with
                | Some fine, Some parts -> Some(parts, Some fine)
                | _ -> None

    /// The grain `record`'s points were summed from, when they were.
    let internal summedFrom (record: ForecastRecord) : ForecastPeriod option =
        let prefix = DeclaredForecast.ReferenceKind + ":"

        if record.Reference.StartsWith prefix then
            parseSummed (record.Reference.Substring prefix.Length) |> Option.bind snd
        else
            None

    /// The tool's path: fit the forecast `name` over `series` through
    /// `Fuaran.Compute`, reading every point at the tool-result and the
    /// narrative-publication surfaces.
    let compute
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (name: string)
        (series: ForecastSeries)
        (from: string)
        (to': string)
        (horizon: int)
        : Async<Result<ForecastRecord, ForecastRefusal>> =
        async {
            match
                declared forecasts name
                |> Result.bind (fun d -> window d registry series from to' horizon |> Result.map (fun w -> d, w))
            with
            | Error refusal -> return Error refusal
            | Ok(declaration, (first, last)) ->
                let! points =
                    readSeries
                        store
                        disclosure
                        scope
                        principal
                        [ FactToolResult; FactNarrativePublication ]
                        declaration
                        series
                        first
                        last
                        None
                        (detected registry declaration series)

                match
                    points
                    |> Result.bind (fun (read, admitted) ->
                        recordOver (evaluation forecasts false declaration) declaration series first last horizon read
                        |> Result.map (fun record -> record, admitted))
                with
                | Error refusal -> return Error refusal
                | Ok(record, admitted) -> return! released disclosure scope principal admitted record
        }

    /// The gate's path: fit the forecast a `fcst:` reference names again,
    /// from its series as it is now at `surface`, through the declaration's
    /// own evaluation, and check its address.
    let rederive
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (referenceId: string)
        : Async<ForecastCheck> =
        let reference = sprintf "%s:%s" DeclaredForecast.ReferenceKind referenceId

        async {
            match parseSummed referenceId with
            | None -> return ForecastRefused(MalformedReference reference)
            | Some((name, version, series, from, to', horizon, asOfTicks, address), source) ->
                match
                    declared forecasts name
                    |> Result.bind (fun d -> window d registry series from to' horizon |> Result.map (fun w -> d, w))
                with
                | Error refusal -> return ForecastRefused refusal
                | Ok(declaration, _) when source |> Option.exists (ForecastRollUp.contains declaration.Period >> not) ->
                    return ForecastRefused(MalformedReference reference)
                | Ok(declaration, (first, last)) ->
                    // The grain the reference names, read again: the forecast
                    // as cited, whatever else the series has gained since.
                    let pinned _ =
                        additive registry declaration series source

                    let fit asOf = async {
                        let! points =
                            readSeries
                                store
                                disclosure
                                scope
                                principal
                                [ surface ]
                                declaration
                                series
                                first
                                last
                                asOf
                                pinned

                        return
                            points
                            |> Result.bind (fun (read, admitted) ->
                                recordOver
                                    (evaluation forecasts true declaration)
                                    declaration
                                    series
                                    first
                                    last
                                    horizon
                                    read
                                |> Result.map (fun record -> record, admitted))
                    }

                    match! fit None with
                    | Error(PointWithheld(_, policyRef)) -> return ForecastWithheld policyRef
                    | Error refusal -> return ForecastRefused refusal
                    | Ok(current, _) when version <> declaration.Version -> return ForecastMoved(Some current.Reference)
                    | Ok(current, admitted) when current.Address = address ->
                        match! released disclosure scope principal admitted current with
                        | Ok held -> return ForecastHolds held
                        | Error(PointWithheld(_, policyRef)) -> return ForecastWithheld policyRef
                        | Error refusal -> return ForecastRefused refusal
                    | Ok(current, _) ->
                        // Valid as known at its as-of, and a point revised since:
                        // superseded, naming what the forecast is now.
                        let asOf =
                            if asOfTicks >= DateTime.MinValue.Ticks && asOfTicks <= DateTime.MaxValue.Ticks then
                                Some(DateTime(asOfTicks, DateTimeKind.Utc))
                            else
                                None

                        match asOf with
                        | None -> return ForecastRefused(AddressMismatch reference)
                        | Some at ->
                            match! fit (Some at) with
                            | Ok(earlier, _) when earlier.Address = address ->
                                return ForecastMoved(Some current.Reference)
                            | _ -> return ForecastRefused(AddressMismatch reference)
        }

    /// What the pure check reads of `record` at `surface`.
    let statement (surface: FactEgressSurface) (record: ForecastRecord) : ForecastStatement = {
        Label = record.Declaration.Label
        Points = record.Points
        Accuracy = record.Accuracy
        RequiresInterval = requiresInterval surface
    }

    /// The certificate admission sealing `record`, cited at `location`.
    let admission (location: string) (record: ForecastRecord) : CertificateAdmission =
        let declaration = record.Declaration

        CertificateAdmission.ofForecast location record.Reference [
            CertificateAdmission.DeclarationAttribute, [ declaration.Name ]
            CertificateAdmission.DeclarationVersionAttribute, [ string declaration.Version ]
            CertificateAdmission.MethodAttribute, [ ForecastMethod.name declaration.Method ]
            CertificateAdmission.InputsAttribute, record.Inputs
            CertificateAdmission.AsOfAttribute, [ Instant.toWire record.AsOf ]
            CertificateAdmission.HistoryAttribute, [ record.From; record.To ]
            CertificateAdmission.HorizonAttribute, [ string record.Horizon ]
            CertificateAdmission.ResultAttribute,
            record.Points
            |> List.map (fun p ->
                let value = ForecastDeclaration.fixedText declaration p.Display

                match p.Interval with
                | None -> sprintf "%s=%s" p.Period value
                | Some i ->
                    sprintf
                        "%s=%s (%s %s..%s)"
                        p.Period
                        value
                        (ForecastDeclaration.levelText i.Level)
                        (ForecastDeclaration.fixedText declaration i.Lower)
                        (ForecastDeclaration.fixedText declaration i.Upper))
            CertificateAdmission.BacktestAttribute,
            [
                ForecastDeclaration.measureName declaration
                ForecastDeclaration.fixedText declaration record.Error
            ]
            CertificateAdmission.AddressAttribute, [ record.Address ]
            // Only a forecast summed from a finer grain names one, so every
            // other admission keeps its bytes.
            match summedFrom record with
            | Some fine -> SourceGrainAttribute, [ ForecastRollUp.name fine ]
            | None -> ()
            // Only a forecast a routine admitted names one.
            match record.Declassified with
            | [] -> ()
            | inputs -> CertificateAdmission.DeclassifiedAttribute, inputs |> List.map DeclassifiedInput.statement
        ]

    // ── The `forecast` tool ───────────────────────────────────────

    let private describeDeclaration (declaration: ForecastDeclaration) =
        sprintf
            "%s (%s over %s, by %s, %s; at least %d periods of history; at most %d ahead%s)"
            declaration.Name
            (ForecastMethod.name declaration.Method)
            (String.concat ", " declaration.Metrics)
            (ForecastRollUp.prose declaration.Period)
            (ForecastRollUp.example declaration.Period)
            declaration.MinimumHistory
            declaration.MaximumHorizon
            (match declaration.IntervalLevel with
             | Some level -> sprintf "; with a %s prediction interval" (ForecastDeclaration.levelText level)
             | None -> "")

    let private parameter (name: string) (type': string) (description: string) (required: bool) : ToolParameterSchema = {
        Name = name
        Type = type'
        Description = description
        Required = required
        Default = None
    }

    /// The `forecast` tool's declaration, listing the declared forecasts.
    let definition (forecasts: NarrativeForecasts) : AIToolDefinition = {
        Name = DeclaredForecast.ToolName
        Description =
            "Forecast a series of verified facts by a method this deployment declared. The server reads the series, fits it, predicts and backtests it; you never compute a forecast, and you pass no numbers. Name one declared forecast, the series (metric and subject), its history as the first and last periods, and how many periods ahead. The answer is a reference and, for each period ahead, the rendering to state: cite one as [[forecast|rendering|reference]], with the rendering exactly as given — always with its label, its period and its backtest error, so it never reads as an actual. A history with a gap, too short, spanning a declared break, or with a point you may not see is refused with the reason. The declared forecasts: "
            + (forecasts.Declarations |> List.map describeDeclaration |> String.concat "; ")
            + "."
        Parameters = [
            parameter "forecast" "string" "The name of a declared forecast." true
            parameter "metric" "string" "The metric id of the series." true
            parameter "subject_hierarchy" "string" "The subject hierarchy id of the series." true
            parameter
                "subject_path"
                "string"
                "The subject as ordered member ids from the hierarchy root, separated by \">\". Omit for the hierarchy root."
                false
            parameter "from" "string" "The history's first period, labelled in the forecast's grain." true
            parameter "to" "string" "The history's last period, labelled in the forecast's grain." true
            parameter "horizon" "integer" "How many periods ahead of the last to forecast." true
        ]
        SourceModule = FactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts ]
    }

    /// The arguments the `forecast` tool takes.
    let internal arguments =
        set [
            "forecast"
            "metric"
            "subject_hierarchy"
            "subject_path"
            "from"
            "to"
            "horizon"
        ]

    /// A request's declaration name, series, history and horizon, from an
    /// argument object holding no member outside `accepted`.
    let internal requestOf
        (accepted: Set<string>)
        (root: JsonElement)
        : Result<string * ForecastSeries * string * string * int, string> =
        let required = FactTool.requiredArg "see the tool's parameters"

        let extra =
            root.EnumerateObject()
            |> Seq.map _.Name
            |> Seq.filter (fun n -> not (accepted.Contains n))
            |> List.ofSeq

        if not (List.isEmpty extra) then
            Error(
                sprintf
                    "the forecast tool takes no %s; it reads the series itself and takes no numbers"
                    (String.concat ", " extra)
            )
        else
            required root "forecast"
            |> Result.bind (fun name ->
                required root "metric"
                |> Result.bind (fun metric ->
                    required root "subject_hierarchy"
                    |> Result.bind (fun hierarchy ->
                        FactTool.stringArg root "subject_path"
                        |> Result.bind (fun path ->
                            required root "from"
                            |> Result.bind (fun from ->
                                required root "to"
                                |> Result.bind (fun to' ->
                                    FactTool.intArg root "horizon"
                                    |> Result.bind (function
                                        | None -> Error "Argument 'horizon' is required."
                                        | Some horizon ->
                                            Ok(
                                                name,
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
                                                from,
                                                to',
                                                horizon
                                            ))))))))

    /// A computed forecast as the tool's answer states it.
    let internal answerOf (record: ForecastRecord) = {|
        reference = record.Reference
        forecast = record.Declaration.Name
        ``method`` = ForecastMethod.name record.Declaration.Method
        history = {|
            from = record.From
            ``to`` = record.To
            inputs = record.Inputs
            asOf = Instant.toWire record.AsOf
        |}
        points =
            record.Points
            |> List.map (fun p -> {|
                period = p.Period
                rendering = p.Rendering
                interval =
                    match p.Interval with
                    | Some i ->
                        box {|
                            level = i.Level
                            lower = i.Lower
                            upper = i.Upper
                        |}
                    | None -> null
                cite = sprintf "[[forecast|%s|%s]]" p.Rendering record.Reference
            |})
        backtest = record.Accuracy
        fit = {|
            n = record.Fit.Points
            rSquared = record.Fit.RSquared |> Option.toNullable
            sigma = record.Fit.Sigma |> Option.toNullable
        |}
    |}

    /// The executor over explicit dependencies, which `tools` adapts the
    /// request context onto.
    let executeWith
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<string> =
        async {
            match FactTool.parseObject argsJson |> Result.bind (requestOf arguments) with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok(name, series, from, to', horizon) ->
                match! compute forecasts store disclosure registry scope principal name series from to' horizon with
                | Error refusal ->
                    return
                        FactTool.serialize {|
                            error = ForecastRefusal.describe refusal
                        |}
                | Ok record -> return FactTool.serialize (answerOf record)
        }

    /// The narrative tools the forecasts give a grounded run: the `forecast`
    /// tool, or none when nothing is declared. Pass them beside
    /// `NarrativeGrounding.factTools`, and compose the same value as
    /// `FactsComposeOptions.NarrativeForecasts` so the gate can fit again what
    /// the tool computes.
    let tools (forecasts: NarrativeForecasts) : (AIToolDefinition * (HttpContext -> string -> Async<string>)) list =
        if isEmpty forecasts then
            []
        else
            [
                definition forecasts,
                FactTool.define DeclaredForecast.ToolName (fun c argsJson ->
                    executeWith forecasts c.Store c.Gate c.Registry c.Scope c.UserId.Value argsJson)
            ]