// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open System
open System.Globalization
open System.Text.RegularExpressions
open ToolUp.Platform

// ─── A forecast's calendar ───────────────────────────────────────────
//
// The grain a declared forecast's series is read in (`ForecastPeriod`), its
// periods as consecutive integers (`ForecastPeriodIndex`), and the
// deployment's calendar features (`ForecastCalendarFeatures`).
//
// **Calendar features are data.** A seasonal forecast reads each period's
// position in its cycle, and an event forecast the events set at each
// period, from a calendar the deployment declares: one row per period,
// labelled in the grain, joined into the fit's frame by that label. A long
// cycle's extra period (the 53rd week of a 53-week year) and a moveable
// event are declared features with coefficients of their own, so no
// period-of-cycle indicator absorbs them and the years stay aligned.

/// The calendar grain a forecast's series is read in. A point is a Fact
/// whose period is exactly one period of the grain or, for an additive
/// metric published only at a finer grain the declared one holds exactly,
/// the sum of the Facts of every finer period it spans
/// (`ForecastRollUp`). A Fact of any other extent is not a point of the
/// series.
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

/// A series published at a finer grain than a forecast reads it in: which
/// grain its Facts are at, whether the declared grain holds a whole number of
/// that grain's periods, and each declared period summed from them. A
/// declared period is summed only when every finer period it spans is
/// present once as a single number; anything less is a gap, never a partial
/// sum. Whether the metric adds up is the caller's to check, against the
/// metric's declared roll-up.
[<RequireQualifiedAccess>]
module internal ForecastRollUp =

    let private grains = [
        ForecastPeriod.Day
        ForecastPeriod.IsoWeek
        ForecastPeriod.Month
        ForecastPeriod.Quarter
        ForecastPeriod.Year
    ]

    let private rank (grain: ForecastPeriod) = List.findIndex ((=) grain) grains

    /// The grain's name, as a reference and a kept forecast write it.
    let name (grain: ForecastPeriod) : string =
        match grain with
        | ForecastPeriod.Day -> "day"
        | ForecastPeriod.IsoWeek -> "isoWeek"
        | ForecastPeriod.Month -> "month"
        | ForecastPeriod.Quarter -> "quarter"
        | ForecastPeriod.Year -> "year"

    /// The grain `text` names, in `name`'s form only.
    let tryParseName (text: string) : ForecastPeriod option =
        grains |> List.tryFind (fun g -> name g = text)

    /// The grain as a refusal says it (`ISO week`).
    let prose (grain: ForecastPeriod) : string =
        match grain with
        | ForecastPeriod.IsoWeek -> "ISO week"
        | other -> name other

    /// The grain with its article (`an ISO week`).
    let one (grain: ForecastPeriod) : string =
        match grain with
        | ForecastPeriod.IsoWeek -> "an ISO week"
        | other -> "a " + prose other

    /// A period's label in the grain, as a description shows one.
    let example (grain: ForecastPeriod) : string =
        match grain with
        | ForecastPeriod.Day -> "2026-08-03"
        | ForecastPeriod.IsoWeek -> "2026-W32"
        | ForecastPeriod.Month -> "2026-08"
        | ForecastPeriod.Quarter -> "2026-Q3"
        | ForecastPeriod.Year -> "2026"

    /// The grain `extent` is exactly one period of, if any.
    let grainOf (extent: TemporalExtent) : ForecastPeriod option =
        grains |> List.tryFind (fun g -> (ForecastPeriodIndex.ofExtent g extent).IsSome)

    /// Whether every period of `coarse` is a whole number of periods of
    /// `fine`: a day of every other grain, a month of a quarter and a year, a
    /// quarter of a year. An ISO week is a part of no month, quarter or year.
    let contains (coarse: ForecastPeriod) (fine: ForecastPeriod) : bool =
        match fine, coarse with
        | ForecastPeriod.Day,
          (ForecastPeriod.IsoWeek | ForecastPeriod.Month | ForecastPeriod.Quarter | ForecastPeriod.Year)
        | ForecastPeriod.Month, (ForecastPeriod.Quarter | ForecastPeriod.Year)
        | ForecastPeriod.Quarter, ForecastPeriod.Year -> true
        | _ -> false

    /// The first and last periods of `fine` that period `index` of `coarse`
    /// spans, for a pair `contains` holds.
    let span (coarse: ForecastPeriod) (fine: ForecastPeriod) (index: int64) : int64 * int64 =
        let at i =
            ForecastPeriodIndex.ofStart fine (ForecastPeriodIndex.start coarse i)
            |> Option.defaultValue i

        at index, at (index + 1L) - 1L

    /// Why a series cannot be read at a declared grain.
    type Mismatch =
        /// Its Facts are at a finer grain the declared one holds no whole
        /// number of.
        | NotContained of facts: ForecastPeriod
        /// Its Facts are at a grain coarser than the declared one.
        | Coarser of facts: ForecastPeriod

    /// Why a mismatch refuses a forecast of `metric` declared at `declared`.
    let describeMismatch (metric: string) (declared: ForecastPeriod) (mismatch: Mismatch) : string =
        match mismatch with
        | NotContained fine ->
            sprintf
                "metric '%s' is published by %s, and %s is not a part of %s; a grain is summed only into one that holds a whole number of its periods"
                metric
                (prose fine)
                (one fine)
                (one declared)
        | Coarser coarse ->
            sprintf
                "metric '%s' is published by %s, coarser than the forecast's %s; a period is never split"
                metric
                (prose coarse)
                (prose declared)

    /// Why a metric published at `fine` that does not add up is never summed
    /// into `declared`.
    let describeNotAdditive (metric: string) (declared: ForecastPeriod) (fine: ForecastPeriod) : string =
        sprintf
            "metric '%s' is published by %s and is not declared additive, so its %ss are never summed into %s"
            metric
            (prose fine)
            (prose fine)
            (one declared)

    /// The grain a series is read from at `declared`, given its Facts'
    /// periods: `None` (the declared grain itself) when any Fact is one of its
    /// periods or none is a period of any grain; else the coarsest finer grain
    /// `declared` holds exactly; else why the series cannot be read.
    let sourceOf (declared: ForecastPeriod) (periods: TemporalExtent list) : Result<ForecastPeriod option, Mismatch> =
        let found = periods |> List.choose grainOf |> List.distinct

        if List.isEmpty found || List.contains declared found then
            Ok None
        else
            match found |> List.filter (contains declared) |> List.sortByDescending rank with
            | fine :: _ -> Ok(Some fine)
            | [] ->
                match
                    found
                    |> List.filter (fun g -> rank g < rank declared)
                    |> List.sortByDescending rank
                with
                | fine :: _ -> Error(NotContained fine)
                | [] -> Error(Coarser(List.minBy rank found))

    /// Why a declared period has no sum.
    type Miss =
        /// A finer period it spans has no point, or an absent one.
        | Missing
        /// A finer period it spans has more than one point.
        | Competing of period: string * factIds: string list
        /// A point is not a single number.
        | NotANumber of factId: string
        /// The sum is too large to hold exactly.
        | TooLarge

    /// Period `index` of `declared` summed from `byFine`, the points of
    /// `fine` by period index: its Facts in period order and their exact sum,
    /// when every finer period it spans holds exactly one single number.
    let periodOf
        (declared: ForecastPeriod)
        (fine: ForecastPeriod)
        (byFine: Map<int64, Fact list>)
        (index: int64)
        : Result<Fact list * decimal, Miss> =
        let first, last = span declared fine index

        [ first..last ]
        |> List.fold
            (fun acc j ->
                match acc with
                | Error miss -> Error miss
                | Ok(facts, total) ->
                    match byFine.TryFind j |> Option.defaultValue [] with
                    | [] -> Error Missing
                    | [ fact ] ->
                        match fact.Value with
                        | Scalar d ->
                            try
                                Ok(fact :: facts, total + DecimalText.toDecimal d)
                            with :? OverflowException ->
                                Error TooLarge
                        | Absent _ -> Error Missing
                        | _ -> Error(NotANumber fact.FactId)
                    | many -> Error(Competing(ForecastPeriodIndex.label fine j, many |> List.map _.FactId)))
            (Ok([], 0m))
        |> Result.map (fun (facts, total) -> List.rev facts, total)


/// One period of a deployment's calendar and the features it carries.
type ForecastCalendarPeriod = {
    /// The period's label in the calendar's grain (`2026-W32`).
    Period: string
    /// The period's position in its cycle, 1 to the calendar's cycle length:
    /// the level a seasonal forecast's period-of-cycle indicator reads.
    PeriodIndex: int
    /// The period is a long cycle's extra period (the 53rd week of a 53-week
    /// year). It keeps the indicator of its `PeriodIndex`, which the
    /// deployment maps within the cycle, and a seasonal forecast gives the
    /// flag a coefficient of its own.
    LongCycle: bool
    /// The event flags set at this period, each one the calendar declares.
    Events: string list
}

/// A deployment's calendar features, declared as data. Validated when the
/// forecasts are declared (`NarrativeForecasts.declareWithCalendar`); every
/// problem is refused by name.
type ForecastCalendarFeatures = {
    /// The grain every period is labelled in: the forecasts' grain.
    Period: ForecastPeriod
    /// The periods of one cycle, a long cycle's extra period aside: 52 for a
    /// weekly year, 12 for a monthly one. 2 or more.
    CycleLength: int
    /// The event flags a period may set: letters, digits, `-` and `_`.
    Events: string list
    /// The periods, each labelled once.
    Periods: ForecastCalendarPeriod list
}

/// Validation of calendar features, and the names of the columns a forecast's
/// fit frame reads them through.
[<RequireQualifiedAccess>]
module ForecastCalendarFeatures =

    /// The key a calendar row is joined into the fit's frame by: the
    /// period's label.
    [<Literal>]
    let PeriodColumn = "period"

    /// The period-of-cycle indicator's column: the period index as text, a
    /// categorical term.
    [<Literal>]
    let SeasonColumn = "season"

    /// The long-cycle flag's column: 1 at a long cycle's extra period, else 0.
    [<Literal>]
    let LongCycleColumn = "long_cycle"

    /// The column of event flag `event`: 1 where the period sets it, else 0.
    let eventColumn (event: string) : string = "event_" + event

    let private validName (name: string) =
        not (String.IsNullOrEmpty name)
        && name |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_')

    /// Every problem with `calendar`, by name: a cycle below 2 periods, an
    /// event name that is not letters, digits, `-` and `_`, or is declared
    /// twice, no period, a label that is not a period of the grain or is
    /// given twice, a period index outside the cycle, and a period setting an
    /// event the calendar does not declare.
    let refusals (calendar: ForecastCalendarFeatures) : string list = [
        if calendar.CycleLength < 2 then
            yield sprintf "the calendar features have a cycle of %d periods; a cycle is 2 or more" calendar.CycleLength

        for event in calendar.Events do
            if not (validName event) then
                yield sprintf "calendar event '%s' must be letters, digits, '-' and '_'" event

        for event, count in calendar.Events |> List.countBy id do
            if count > 1 then
                yield sprintf "calendar event '%s' is declared more than once" event

        if List.isEmpty calendar.Periods then
            yield "the calendar features declare no period"

        for period in calendar.Periods do
            if (ForecastPeriodIndex.tryParse calendar.Period period.Period).IsNone then
                yield sprintf "calendar period '%s' is not a period of the calendar's grain" period.Period

            if period.PeriodIndex < 1 || period.PeriodIndex > calendar.CycleLength then
                yield
                    sprintf
                        "calendar period '%s' is at position %d; a position is 1 to the cycle's %d"
                        period.Period
                        period.PeriodIndex
                        calendar.CycleLength

            for event in period.Events do
                if not (List.contains event calendar.Events) then
                    yield
                        sprintf
                            "calendar period '%s' sets event '%s', which the calendar features do not declare"
                            period.Period
                            event

        for label, count in calendar.Periods |> List.countBy _.Period do
            if count > 1 then
                yield sprintf "calendar period '%s' is given more than once" label
    ]

    /// The calendar's periods by period index in its grain.
    let byIndex (calendar: ForecastCalendarFeatures) : Map<int64, ForecastCalendarPeriod> =
        calendar.Periods
        |> List.choose (fun p ->
            ForecastPeriodIndex.tryParse calendar.Period p.Period
            |> Option.map (fun i -> i, p))
        |> Map.ofList