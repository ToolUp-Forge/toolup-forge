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
// **Two evaluations, held equal.** The tool fits through `Fuaran.Compute`'s
// exact decimal column operations (`ForecastCompute`): `Derive`d t·y and t²,
// a `GroupBy` of exact decimal `Sum`s, and one `Quotient` per prediction.
// The gate fits through `ForecastDeclaration.evaluate`, exact rational
// arithmetic over `BigInteger`. Neither uses floating point.
//
// **Always shown as a forecast.** A `fcst:` span states one point exactly as
// the tool rendered it: the label word, the period, the value and the
// backtest error. A value stated without one of those is refused
// (`IncompleteForecast`), and so is any forecast at a surface that publishes
// beyond the conversation (`NarrativeForecasts.requiresInterval`), until
// forecasts carry an interval.

/// The closed set of methods a forecast may be declared with.
[<RequireQualifiedAccess>]
type ForecastMethod =
    /// y = a + b·t over the period index, by least squares.
    | LinearTrend

module ForecastMethod =
    /// The method's wire name.
    let name (method: ForecastMethod) : string =
        match method with
        | ForecastMethod.LinearTrend -> "linearTrend"

/// The calendar grain a forecast's series is read in. A point is a Fact
/// whose period is exactly one period of the grain; a Fact of another
/// extent is not a point of the series.
[<RequireQualifiedAccess>]
type ForecastPeriod =
    /// A UTC day, labelled `2026-08-03`.
    | Day
    /// An ISO week from its Monday, labelled `2026-W32`.
    | IsoWeek
    /// A calendar month, labelled `2026-08`.
    | Month
    /// A calendar quarter, labelled `2026-Q3`.
    | Quarter
    /// A calendar year, labelled `2026`.
    | Year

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
    /// The whole statement: `<label> for <period>: <value> (backtest <measure> <error>)`.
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
    /// The backtest error, in display units (MAE) or as a percentage (MAPE).
    Error: decimal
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

/// A deployment's validated forecast declarations. Build with
/// `NarrativeForecasts.declare`; empty, there is no tool and no kind.
type NarrativeForecasts = private {
    ByName: Map<string, ForecastDeclaration>
} with

    /// The declarations, by name.
    member this.Declarations: ForecastDeclaration list =
        this.ByName |> Map.toList |> List.map snd

/// Periods of each grain as consecutive integers, and their labels.
module ForecastPeriodIndex =
    let private ticksPerDay = TimeSpan.TicksPerDay

    let private week = Regex(@"^(\d{4})-W(\d{2})$", RegexOptions.CultureInvariant)
    let private month = Regex(@"^(\d{4})-(\d{2})$", RegexOptions.CultureInvariant)
    let private quarter = Regex(@"^(\d{4})-Q([1-4])$", RegexOptions.CultureInvariant)
    let private year = Regex(@"^(\d{4})$", RegexOptions.CultureInvariant)

    let private inRange (y: int) = y >= 1900 && y <= 2199

    /// The UTC instant period `index` starts at.
    let start (grain: ForecastPeriod) (index: int64) : DateTime =
        match grain with
        | ForecastPeriod.Day -> DateTime(index * ticksPerDay, DateTimeKind.Utc)
        // 0001-01-01 is a Monday, so a week index is the Monday's day over 7.
        | ForecastPeriod.IsoWeek -> DateTime(index * 7L * ticksPerDay, DateTimeKind.Utc)
        | ForecastPeriod.Month -> DateTime(int (index / 12L), int (index % 12L) + 1, 1, 0, 0, 0, DateTimeKind.Utc)
        | ForecastPeriod.Quarter -> DateTime(int (index / 4L), int (index % 4L) * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc)
        | ForecastPeriod.Year -> DateTime(int index, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    /// The index of the period that starts exactly at `at`, if one does.
    let ofStart (grain: ForecastPeriod) (at: DateTime) : int64 option =
        let midnight = at.TimeOfDay = TimeSpan.Zero

        match grain with
        | ForecastPeriod.Day when midnight -> Some(at.Ticks / ticksPerDay)
        | ForecastPeriod.IsoWeek when midnight && at.DayOfWeek = DayOfWeek.Monday -> Some(at.Ticks / ticksPerDay / 7L)
        | ForecastPeriod.Month when midnight && at.Day = 1 -> Some(int64 at.Year * 12L + int64 (at.Month - 1))
        | ForecastPeriod.Quarter when midnight && at.Day = 1 && (at.Month - 1) % 3 = 0 ->
            Some(int64 at.Year * 4L + int64 ((at.Month - 1) / 3))
        | ForecastPeriod.Year when midnight && at.Day = 1 && at.Month = 1 -> Some(int64 at.Year)
        | _ -> None

    /// The period's label: one the grounding gate reads as a period key.
    let label (grain: ForecastPeriod) (index: int64) : string =
        let s = start grain index

        match grain with
        | ForecastPeriod.Day -> s.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        | ForecastPeriod.IsoWeek -> sprintf "%04d-W%02d" (ISOWeek.GetYear s) (ISOWeek.GetWeekOfYear s)
        | ForecastPeriod.Month -> s.ToString("yyyy-MM", CultureInfo.InvariantCulture)
        | ForecastPeriod.Quarter -> sprintf "%04d-Q%d" s.Year ((s.Month - 1) / 3 + 1)
        | ForecastPeriod.Year -> sprintf "%04d" s.Year

    /// The index a label names, in the grain's own form only, for a year
    /// from 1900 to 2199.
    let tryParse (grain: ForecastPeriod) (text: string) : int64 option =
        let text = if isNull text then "" else text.Trim()

        let number (m: Match) (g: int) =
            Int32.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture)

        match grain with
        | ForecastPeriod.Day ->
            match
                DateTime.TryParseExact(
                    text,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal
                )
            with
            | true, d when inRange d.Year -> ofStart grain (DateTime.SpecifyKind(d.Date, DateTimeKind.Utc))
            | _ -> None
        | ForecastPeriod.IsoWeek ->
            let m = week.Match text

            if not m.Success || not (inRange (number m 1)) then
                None
            else
                let y, w = number m 1, number m 2

                if w < 1 || w > ISOWeek.GetWeeksInYear y then
                    None
                else
                    ofStart grain (DateTime.SpecifyKind(ISOWeek.ToDateTime(y, w, DayOfWeek.Monday), DateTimeKind.Utc))
        | ForecastPeriod.Month ->
            let m = month.Match text

            if m.Success && inRange (number m 1) && number m 2 >= 1 && number m 2 <= 12 then
                Some(int64 (number m 1) * 12L + int64 (number m 2 - 1))
            else
                None
        | ForecastPeriod.Quarter ->
            let m = quarter.Match text

            if m.Success && inRange (number m 1) then
                Some(int64 (number m 1) * 4L + int64 (number m 2 - 1))
            else
                None
        | ForecastPeriod.Year ->
            let m = year.Match text

            if m.Success && inRange (number m 1) then
                Some(int64 (number m 1))
            else
                None

    /// The index of `extent` when it is exactly one period of the grain.
    let ofExtent (grain: ForecastPeriod) (extent: TemporalExtent) : int64 option =
        ofStart grain (Instant.toDateTime extent.From)
        |> Option.filter (fun i -> Instant.toDateTime extent.To = start grain (i + 1L))

module ForecastDeclaration =

    // ── The declaration's own evaluation (the gate's path) ─────────

    type private Q = BigInteger * BigInteger

    let private rational = CalculationDeclaration.rational
    let private int' (n: int64) : Q = BigInteger n, BigInteger.One

    let private add ((a, b): Q) ((c, d): Q) : Q = a * d + c * b, b * d
    let private sub ((a, b): Q) ((c, d): Q) : Q = a * d - c * b, b * d
    let private mul ((a, b): Q) ((c, d): Q) : Q = a * c, b * d
    let private absQ ((a, b): Q) : Q = BigInteger.Abs a, b

    /// `x / y`, with a positive denominator; `None` when `y` is zero.
    let private divide ((a, b): Q) ((c, d): Q) : Q option =
        if c.IsZero then
            None
        else
            let n, m = a * d, b * c

            Some(
                if m.Sign < 0 then
                    BigInteger.Negate n, BigInteger.Negate m
                else
                    n, m
            )

    let private sum (qs: Q list) : Q = qs |> List.fold add (int' 0L)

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

            error |> Result.map (fun e -> ({ Points = points'; Error = e }: ForecastResult))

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

    /// `backtest <measure> <error>`, as every point states it.
    let accuracy (declaration: ForecastDeclaration) (error: decimal) : string =
        let shown =
            match declaration.ErrorMeasure with
            | ForecastErrorMeasure.Mae ->
                CalculationDeclaration.renderIn declaration.Rounding.Places declaration.Format error
            | ForecastErrorMeasure.Mape ->
                CalculationDeclaration.renderIn declaration.Rounding.Places CalculationFormat.Percent error

        sprintf "backtest %s %s" (measureName declaration) shown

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
            ]

        SHA256.HashData(Encoding.UTF8.GetBytes canonical)
        |> Convert.ToHexString
        |> _.ToLowerInvariant()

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
        let label = ForecastPeriodIndex.label declaration.Period
        let range = sprintf "%s..%s" (label first) (label last)
        let accuracy = accuracy declaration result.Error

        let points =
            result.Points
            |> List.mapi (fun k display ->
                let period = label (last + int64 k + 1L)

                let value =
                    CalculationDeclaration.renderIn declaration.Rounding.Places declaration.Format display

                CalculationDeclaration.statedIn declaration.Format display
                |> Option.map (fun stated -> {
                    Period = period
                    Display = display
                    Stated = stated
                    Value = value
                    Rendering = sprintf "%s for %s: %s (%s)" declaration.Label period value accuracy
                }))

        if points |> List.exists Option.isNone then
            Error(ResultOutOfRange declaration.Name)
        else
            let address = address declaration series range horizon asOf inputs result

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
                Fit = fitSummary declaration history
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
            }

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

    let private rounding (declaration: ForecastDeclaration) : Rounding = {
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
                | Some [ Null ] -> Ok None
                | Some [ Cell.Int i ] -> Ok(Some(decimal i))
                | Some [ Cell.Decimal digits ] ->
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
                }
                {
                    Name = "sy"
                    Fn = AggFn.Sum
                    Of = "y"
                }
                {
                    Name = "sty"
                    Fn = AggFn.Sum
                    Of = "ty"
                }
                {
                    Name = "stt"
                    Fn = AggFn.Sum
                    Of = "tt"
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

    /// The tool's fit and backtest over `points`, predicting at `targets`.
    let evaluate
        (declaration: ForecastDeclaration)
        (points: (int64 * decimal) list)
        (targets: int64 list)
        : Result<ForecastResult, ForecastRefusal> =
        let name = declaration.Name
        let m, s = ForecastDeclaration.scaling declaration.Format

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

                let backtest () =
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
                                        }
                                        {
                                            Name = "zeros"
                                            Fn = AggFn.Count
                                            Of = "pe"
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

                if List.isEmpty actuals then
                    Error(TooLittleHistory(name, List.length points, 3))
                else
                    backtest ()
                    |> Result.map (fun error -> ({ Points = forecast; Error = error }: ForecastResult))

module NarrativeForecasts =

    /// The most periods of history a forecast is fitted over.
    [<Literal>]
    let MaxHistory = 366

    /// No forecasts: no tool, no kind.
    let empty: NarrativeForecasts = { ByName = Map.empty }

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

    let private refusalsOf (declaration: ForecastDeclaration) : string list = [
        let name = declaration.Name

        if not (validName name) then
            yield sprintf "forecast name '%s' must be letters, digits, '-' and '_'" name

        if declaration.Version < 1 then
            yield sprintf "forecast '%s' has version %d; a version is 1 or more" name declaration.Version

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
                sprintf "forecast '%s' reaches %d periods ahead; a horizon is 1 or more" name declaration.MaximumHorizon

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
                yield sprintf "forecast '%s' declares a break at '%s', which is not a period of its grain" name label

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
    ]

    /// Validate and hold `declarations`. Every problem is refused by name: a
    /// malformed name, a version below 1, no metric, a minimum history
    /// outside 3 to `MaxHistory`, a horizon below 1, a horizon fraction
    /// outside (0, 1], a break that is not a period of the grain, a label
    /// that is not words, places outside 0 to 10, a currency code that is not
    /// ISO 4217, and a name declared twice.
    let declare (declarations: ForecastDeclaration list) : Result<NarrativeForecasts, string list> =
        let duplicates =
            declarations
            |> List.countBy _.Name
            |> List.filter (fun (_, n) -> n > 1)
            |> List.map (fun (name, _) -> sprintf "forecast '%s' is declared more than once" name)

        match (declarations |> List.collect refusalsOf) @ duplicates with
        | [] ->
            Ok {
                ByName = declarations |> List.map (fun d -> d.Name, d) |> Map.ofList
            }
        | refusals -> Error refusals

    let private declared (forecasts: NarrativeForecasts) (name: string) =
        match tryFind name forecasts with
        | Some declaration -> Ok declaration
        | None -> Error(UndeclaredForecast(name, forecasts.ByName |> Map.toList |> List.map fst))

    // ── Reading the series ────────────────────────────────────────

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
            match declaration.Period with
            | ForecastPeriod.Day -> "a day (2026-08-03)"
            | ForecastPeriod.IsoWeek -> "an ISO week (2026-W32)"
            | ForecastPeriod.Month -> "a month (2026-08)"
            | ForecastPeriod.Quarter -> "a quarter (2026-Q3)"
            | ForecastPeriod.Year -> "a year (2026)"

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

    /// The series' points from `first` to `last` in period order (index,
    /// Fact) as the store holds them `asOf` (`None`: now), every one present,
    /// a single number, and disclosable at every one of `surfaces`.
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
        : Async<Result<(int64 * Fact) list, ForecastRefusal>> =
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

            // A Fact of another extent is not a point of this series.
            let points =
                facts
                |> List.choose (fun fact ->
                    ForecastPeriodIndex.ofExtent grain fact.Period
                    |> Option.filter (fun i -> i >= first && i <= last)
                    |> Option.map (fun i -> i, fact))

            let ids = points |> List.map (fun (_, f) -> f.FactId)

            let! verdicts =
                surfaces
                |> List.map (fun surface -> disclosure.Check(scope, principal, surface, ids))
                |> Async.Sequential

            // An id a surface returned no verdict for is denied: the door
            // never fails open.
            let withheld =
                points
                |> List.tryPick (fun (_, fact) ->
                    verdicts
                    |> Array.tryPick (fun byId ->
                        match Map.tryFind fact.FactId byId with
                        | Some FactDisclosable -> None
                        | Some(FactNotDisclosable policyRef) -> Some(fact.FactId, policyRef)
                        | None -> Some(fact.FactId, "unknown-fact")))

            let byIndex = points |> List.groupBy fst |> Map.ofList
            let label = ForecastPeriodIndex.label grain

            match withheld with
            | Some(id, policyRef) -> return Error(PointWithheld(id, policyRef))
            | None ->
                return
                    [ first..last ]
                    |> List.fold
                        (fun acc i ->
                            match acc with
                            | Error e -> Error e
                            | Ok xs ->
                                match byIndex.TryFind i |> Option.defaultValue [] with
                                | [] -> Error(GapInHistory(declaration.Name, label i))
                                | [ _, fact ] ->
                                    match fact.Value with
                                    | Scalar _ -> Ok((i, fact) :: xs)
                                    | Absent _ -> Error(GapInHistory(declaration.Name, label i))
                                    | _ -> Error(PointNotANumber fact.FactId)
                                | many -> Error(CompetingPoints(label i, many |> List.map (fun (_, f) -> f.FactId))))
                        (Ok [])
                    |> Result.map List.rev
        }

    let private valueOf (fact: Fact) =
        match fact.Value with
        | Scalar d -> DecimalText.toDecimal d
        | _ -> 0m

    /// The record of the series `points` under `evaluate` — the tool's
    /// evaluation or the gate's.
    let private recordOver
        (evaluate:
            ForecastDeclaration -> (int64 * decimal) list -> int64 list -> Result<ForecastResult, ForecastRefusal>)
        (declaration: ForecastDeclaration)
        (series: ForecastSeries)
        (first: int64)
        (last: int64)
        (horizon: int)
        (points: (int64 * Fact) list)
        : Result<ForecastRecord, ForecastRefusal> =
        // The period index runs from 0 at the history's first period, so the
        // sums stay small whatever the calendar.
        let history = points |> List.map (fun (i, fact) -> i - first, valueOf fact)
        let targets = [ for k in 1..horizon -> last - first + int64 k ]
        let asOf = points |> List.map (fun (_, f) -> f.AsOf) |> List.max
        let inputs = points |> List.map (fun (_, f) -> f.FactId)

        evaluate declaration history targets
        |> Result.bind (ForecastDeclaration.record declaration series first last horizon asOf inputs history)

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

                return
                    points
                    |> Result.bind (recordOver ForecastCompute.evaluate declaration series first last horizon)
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
            match ForecastDeclaration.parseReference referenceId with
            | None -> return ForecastRefused(MalformedReference reference)
            | Some(name, version, series, from, to', horizon, asOfTicks, address) ->
                match
                    declared forecasts name
                    |> Result.bind (fun d -> window d registry series from to' horizon |> Result.map (fun w -> d, w))
                with
                | Error refusal -> return ForecastRefused refusal
                | Ok(declaration, (first, last)) ->
                    let fit asOf = async {
                        let! points =
                            readSeries store disclosure scope principal [ surface ] declaration series first last asOf

                        return
                            points
                            |> Result.bind (
                                recordOver ForecastDeclaration.evaluate declaration series first last horizon
                            )
                    }

                    match! fit None with
                    | Error(PointWithheld(_, policyRef)) -> return ForecastWithheld policyRef
                    | Error refusal -> return ForecastRefused refusal
                    | Ok current when version <> declaration.Version -> return ForecastMoved(Some current.Reference)
                    | Ok current when current.Address = address -> return ForecastHolds current
                    | Ok current ->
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
                            | Ok earlier when earlier.Address = address -> return ForecastMoved(Some current.Reference)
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
            |> List.map (fun p -> sprintf "%s=%s" p.Period (ForecastDeclaration.fixedText declaration p.Display))
            CertificateAdmission.BacktestAttribute,
            [
                ForecastDeclaration.measureName declaration
                ForecastDeclaration.fixedText declaration record.Error
            ]
            CertificateAdmission.AddressAttribute, [ record.Address ]
        ]

    // ── The `forecast` tool ───────────────────────────────────────

    let private describeDeclaration (declaration: ForecastDeclaration) =
        sprintf
            "%s (%s over %s, by %s; at least %d periods of history; at most %d ahead)"
            declaration.Name
            (ForecastMethod.name declaration.Method)
            (String.concat ", " declaration.Metrics)
            (match declaration.Period with
             | ForecastPeriod.Day -> "day, 2026-08-03"
             | ForecastPeriod.IsoWeek -> "ISO week, 2026-W32"
             | ForecastPeriod.Month -> "month, 2026-08"
             | ForecastPeriod.Quarter -> "quarter, 2026-Q3"
             | ForecastPeriod.Year -> "year, 2026")
            declaration.MinimumHistory
            declaration.MaximumHorizon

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
        Effects = ToolEffectDeclaration.readFacts
    }

    let private arguments =
        set [
            "forecast"
            "metric"
            "subject_hierarchy"
            "subject_path"
            "from"
            "to"
            "horizon"
        ]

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
            let required = FactTool.requiredArg "see the tool's parameters"

            let args =
                FactTool.parseObject argsJson
                |> Result.bind (fun root ->
                    let extra =
                        root.EnumerateObject()
                        |> Seq.map _.Name
                        |> Seq.filter (fun n -> not (arguments.Contains n))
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
                                                        )))))))))

            match args with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok(name, series, from, to', horizon) ->
                match! compute forecasts store disclosure registry scope principal name series from to' horizon with
                | Error refusal ->
                    return
                        FactTool.serialize {|
                            error = ForecastRefusal.describe refusal
                        |}
                | Ok record ->
                    return
                        FactTool.serialize {|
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
                                    cite = sprintf "[[forecast|%s|%s]]" p.Rendering record.Reference
                                |})
                            backtest = record.Accuracy
                            fit = {|
                                n = record.Fit.Points
                                rSquared = record.Fit.RSquared |> Option.toNullable
                                sigma = record.Fit.Sigma |> Option.toNullable
                            |}
                        |}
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