module ToolUp.Platform.Jobs.CronExpression

open ToolUp.Platform

open System

// ─── 5-field cron expression ─────────────────────────────────────
//
// Standard 5-field cron: `Minute Hour DayOfMonth Month DayOfWeek`.
//
// Supported syntax (intentional v1 subset):
//   * `*`         — every value in range
//   * `n`         — single integer
//   * `n,m,p`     — comma-separated list of values
//   * `n-m`       — inclusive range, in any field
//   * `n-m/s`     — range with a step (every sth value from `n`)
//   * `*/N`       — step (every Nth value, starting at the field minimum)
//   * names       — `JAN`..`DEC` in Month and `SUN`..`SAT` in DayOfWeek,
//                   singly, in lists and as range bounds (`MON-FRI`);
//                   case-insensitive, refused in every other field.
//                   `SUN` ends a range as 7 (`FRI-SUN`) and is 0 elsewhere.
//
// A list's items are values, ranges and stepped ranges. `*/N` stands
// alone, as the whole field. `n/s` (a step with no range) is refused.
//
// Not supported (flagged in `Trigger.CronTrigger` doc comment for
// module authors):
//   * Question marks, `L`, `W`, `#`, seconds field — Quartz-isms,
//     keep them out unless a concrete need arises
//
// Validation lives at parse time so `IJobScheduler.Schedule` can
// reject `Trigger.CronTrigger` with `ScheduleError.InvalidCron(expr,
// reason)` before any persistence work runs. Silent acceptance of
// nonsense expressions is the bug class this module exists to
// prevent.

type CronExpression = {
    Minutes: Set<int>
    Hours: Set<int>
    DaysOfMonth: Set<int>
    Months: Set<int>
    /// 0..6 with 0 = Sunday (matches `DateTime.DayOfWeek`'s
    /// `int`-cast semantics). `7` accepted as an alias for `0` on
    /// input, normalised to `0`.
    DaysOfWeek: Set<int>
}

// ─── Field parsing ───────────────────────────────────────────────

let private monthNames = [
    "JAN", 1
    "FEB", 2
    "MAR", 3
    "APR", 4
    "MAY", 5
    "JUN", 6
    "JUL", 7
    "AUG", 8
    "SEP", 9
    "OCT", 10
    "NOV", 11
    "DEC", 12
]

let private weekdayNames = [ "SUN", 0; "MON", 1; "TUE", 2; "WED", 3; "THU", 4; "FRI", 5; "SAT", 6 ]

let private parseField
    (fieldName: string)
    (token: string)
    (lo: int)
    (hi: int)
    (names: (string * int) list)
    : Result<Set<int>, string> =
    let inRange v = v >= lo && v <= hi

    let validate (xs: int list) =
        match xs |> List.tryFind (fun v -> not (inRange v)) with
        | Some bad -> Error $"{fieldName}: value %d{bad} outside range [%d{lo}, %d{hi}]"
        | None -> Ok(Set.ofList xs)

    let nameValue (text: string) =
        names
        |> List.tryFind (fun (n, _) -> String.Equals(n, text, StringComparison.OrdinalIgnoreCase))
        |> Option.map snd

    // One value: an integer, or a name where the field has names.
    let parseValue (notValue: string -> string) (text: string) : Result<int, string> =
        let text = text.Trim()

        match Int32.TryParse text with
        | true, v -> Ok v
        | false, _ ->
            match nameValue text with
            | Some v -> Ok v
            | None when text.Length > 0 && Seq.forall Char.IsLetter text ->
                if List.isEmpty names then
                    Error $"{fieldName}: '{text}' is a name, and names are accepted only in Month and DayOfWeek"
                else
                    Error $"{fieldName}: '{text}' is not an integer or a {fieldName} name"
            | None -> Error(notValue text)

    let range (element: string) (step: int) (startText: string) (endText: string) (notValue: string -> string) =
        match parseValue notValue startText, parseValue notValue endText with
        | Error e, _
        | _, Error e -> Error e
        | Ok first, Ok last ->
            // `SUN` closes a range as 7, so `FRI-SUN` runs Friday to Sunday.
            let last =
                if last = 0 && first > 0 && nameValue (endText.Trim()) = Some 0 then
                    7
                else
                    last

            match [ first; last ] |> List.tryFind (fun v -> not (inRange v)) with
            | Some bad -> Error $"{fieldName}: range bound %d{bad} outside range [%d{lo}, %d{hi}] in '{element}'"
            | None when first > last -> Error $"{fieldName}: range '{element}' starts after it ends"
            | None -> Ok [ first..step..last ]

    // One list item: a value, a range `n-m`, or a stepped range `n-m/s`.
    let parseElement (notValue: string -> string) (item: string) : Result<int list, string> =
        let element = item.Trim()
        let slash = element.IndexOf '/'
        let body = if slash < 0 then element else element.Substring(0, slash)

        let step =
            if slash < 0 then
                Ok 1
            else
                match Int32.TryParse(element.Substring(slash + 1)) with
                | false, _ -> Error $"{fieldName}: malformed step expression '{element}'"
                | true, s when s <= 0 -> Error $"{fieldName}: step must be positive, got %d{s}"
                | true, s -> Ok s

        match step with
        | Error e -> Error e
        | Ok step ->
            let dash = body.IndexOf '-'

            match Int32.TryParse body with
            | true, v when slash < 0 -> validate [ v ] |> Result.map Set.toList
            | _ when dash > 0 ->
                match body.Split '-' with
                | [| a; b |] when b <> "" -> range element step a b notValue
                | _ -> Error $"{fieldName}: malformed range '{element}'"
            | _ when slash >= 0 ->
                Error $"{fieldName}: a step needs a range or '*', as 'n-m/s' or '*/s', got '{element}'"
            | _ ->
                parseValue notValue body
                |> Result.bind (fun v -> validate [ v ] |> Result.map Set.toList)

    let trimmed = token.Trim()

    if trimmed = "*" then
        Ok(Set.ofList [ lo..hi ])
    elif trimmed.StartsWith "*/" then
        match Int32.TryParse(trimmed.Substring 2) with
        | false, _ -> Error $"{fieldName}: malformed step expression '{trimmed}'"
        | true, step when step <= 0 -> Error $"{fieldName}: step must be positive, got %d{step}"
        | true, step -> Ok(Set.ofList [ lo..step..hi ])
    else
        let notValue =
            if trimmed.Contains ',' then
                fun (p: string) -> $"{fieldName}: '{p}' is not an integer"
            else
                fun (p: string) -> $"{fieldName}: '{p}' is not a recognised expression"

        trimmed.Split(',')
        |> Array.toList
        |> List.fold
            (fun acc item ->
                match acc, parseElement notValue item with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok seen, Ok values -> Ok(Set.union seen (Set.ofList values)))
            (Ok Set.empty)

// ─── Parse / evaluate ────────────────────────────────────────────

/// Parse a 5-field cron expression. Returns `Error` with a specific
/// human-readable reason on any malformed field; `Ok` with the
/// pre-expanded `CronExpression` value on success. Implementations
/// must call this at registration time, not at tick time.
let tryParse (expr: string) : Result<CronExpression, string> =
    if String.IsNullOrWhiteSpace expr then
        Error "cron expression is empty"
    else
        let parts =
            expr.Trim().Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)

        if parts.Length <> 5 then
            Error
                $"cron expression must have 5 fields (Minute Hour DayOfMonth Month DayOfWeek), got %d{parts.Length}: '%s{expr}'"
        else
            let minutes = parseField "Minute" parts[0] 0 59 []
            let hours = parseField "Hour" parts[1] 0 23 []
            let domsRaw = parseField "DayOfMonth" parts[2] 1 31 []
            let months = parseField "Month" parts[3] 1 12 monthNames
            // Accept 0-7 for day-of-week and normalise 7 to 0 (Sunday).
            let dowsRaw = parseField "DayOfWeek" parts[4] 0 7 weekdayNames

            let normaliseDow (s: Set<int>) =
                if s.Contains 7 then s |> Set.remove 7 |> Set.add 0 else s

            match minutes, hours, domsRaw, months, dowsRaw with
            | Ok m, Ok h, Ok dom, Ok mo, Ok dow ->
                Ok {
                    Minutes = m
                    Hours = h
                    DaysOfMonth = dom
                    Months = mo
                    DaysOfWeek = normaliseDow dow
                }
            | Error e, _, _, _, _ -> Error e
            | _, Error e, _, _, _ -> Error e
            | _, _, Error e, _, _ -> Error e
            | _, _, _, Error e, _ -> Error e
            | _, _, _, _, Error e -> Error e

/// Does `t` fall on a moment when this expression fires? Checks all
/// five fields against `t`'s minute / hour / day / month / day-of-week
/// values. Day-of-month and day-of-week are an OR (vixie cron's "if
/// either is restricted, the union fires") — the in-process default
/// follows that convention because it's the more common one in
/// scheduling software.
let isDue (expr: CronExpression) (t: DateTime) : bool =
    let minuteMatch = expr.Minutes.Contains t.Minute
    let hourMatch = expr.Hours.Contains t.Hour
    let monthMatch = expr.Months.Contains t.Month
    let domRestricted = expr.DaysOfMonth.Count < 31
    let dowRestricted = expr.DaysOfWeek.Count < 7
    let domMatch = expr.DaysOfMonth.Contains t.Day
    let dowMatch = expr.DaysOfWeek.Contains(int t.DayOfWeek)

    let dayMatch =
        match domRestricted, dowRestricted with
        | true, true -> domMatch || dowMatch
        | true, false -> domMatch
        | false, true -> dowMatch
        | false, false -> true

    minuteMatch && hourMatch && monthMatch && dayMatch

/// Find the first minute strictly after `after` at which the
/// expression fires. Returns `None` if no match exists within one
/// year (defensive cap — `30 2 31 2 *` (Feb 31st) cannot fire and
/// the search would otherwise loop forever). Scans minute-by-minute,
/// which is cheap at minute precision: at most 525,600 checks per
/// year, completes in milliseconds.
let nextRunAfter (expr: CronExpression) (after: DateTime) : DateTime option =
    let start =
        (after.AddMinutes 1.0).AddSeconds(-float after.Second).AddMilliseconds(-float after.Millisecond)

    let limit = start.AddYears 1
    let mutable t = start
    let mutable result = None

    while Option.isNone result && t < limit do
        if isDue expr t then
            result <- Some t
        else
            t <- t.AddMinutes 1.0

    result

// ─── Time zones ──────────────────────────────────────────────────
//
// A cron trigger may name the IANA time zone its expression is read in
// (`Trigger.ZonedCronTrigger`). The zone rule lives here, once, for every
// job kind and every scheduler backend: which ids are zones, and when a
// zoned expression next fires.

/// The time zone `timeZoneId` names on this host, IANA or Windows id
/// alike; `None` when the id is unknown here. Both kinds of id resolve on
/// .NET 10 wherever ICU is present.
let tryFindZone (timeZoneId: string) : TimeZoneInfo option =
    if String.IsNullOrWhiteSpace timeZoneId then
        None
    else
        match TimeZoneInfo.TryFindSystemTimeZoneById timeZoneId with
        | true, zone -> Some zone
        | false, _ -> None

/// The zone a schedule names: an IANA time-zone id (`Europe/London`,
/// `America/New_York`, `UTC`) this host resolves. A Windows id is not a
/// schedule's zone, because a schedule is declared once and read on every
/// host. `Error` carries the refusal's reason, worded once for every door
/// that refuses an unknown zone.
let tryScheduleZone (timeZoneId: string) : Result<TimeZoneInfo, string> =
    let unknown =
        Error
            $"unknown time zone '%s{timeZoneId}': a schedule's zone is an IANA time-zone id this host knows, such as 'Europe/London'"

    match tryFindZone timeZoneId with
    | Some zone when zone.HasIanaId -> Ok zone
    | Some zone ->
        // `UTC` is an IANA id that Windows also uses for its own UTC zone,
        // which it reports without an IANA id, so ask the id itself.
        match TimeZoneInfo.TryConvertIanaIdToWindowsId timeZoneId with
        | true, _ -> Ok zone
        | false, _ -> unknown
    | None -> unknown

/// Parse a cron expression and the zone it is read in, as one schedule:
/// the expression's refusal first, then the zone's. `None` is UTC.
let tryParseIn (expr: string) (timeZone: string option) : Result<CronExpression * TimeZoneInfo option, string> =
    match tryParse expr with
    | Error reason -> Error reason
    | Ok cron ->
        match timeZone with
        | None -> Ok(cron, None)
        | Some id -> tryScheduleZone id |> Result.map (fun zone -> cron, Some zone)

/// The UTC instant a local wall-clock time names in `zone`, one instant per
/// local time: a local time a clock change skips is read as the instant the
/// change ends (01:30 on a day whose clocks jump from 01:00 to 02:00 is the
/// instant the clocks read 02:00), and a local time that occurs twice is
/// read at its first occurrence.
let private instantOf (zone: TimeZoneInfo) (local: DateTime) : DateTime =
    let local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified)

    if zone.IsInvalidTime local then
        // Walk forward to the first local minute after the gap. A gap is
        // bounded (a day at the very most), so the walk is too.
        let mutable ended = local.AddMinutes 1.0

        while zone.IsInvalidTime ended && ended < local.AddDays 2.0 do
            ended <- ended.AddMinutes 1.0

        TimeZoneInfo.ConvertTimeToUtc(ended, zone)
    elif zone.IsAmbiguousTime local then
        let earliest = zone.GetAmbiguousTimeOffsets local |> Array.max
        DateTime.SpecifyKind(local - earliest, DateTimeKind.Utc)
    else
        TimeZoneInfo.ConvertTimeToUtc(local, zone)

/// Find the first instant strictly after `after` (UTC) at which the
/// expression fires on `zone`'s wall clock. The scan walks local minutes,
/// so each local occurrence is considered once; an occurrence whose
/// instant (`instantOf`) is not after `after` has already fired, which is
/// how a local time that occurs twice fires once, and how the local times
/// a gap skips, which all name the instant it ends, fire once between
/// them. The result is UTC, in `after`'s `Kind`. `None` when nothing fires
/// within a year.
let nextRunAfterIn (zone: TimeZoneInfo) (expr: CronExpression) (after: DateTime) : DateTime option =
    let afterUtc = DateTime.SpecifyKind(after, DateTimeKind.Utc)
    let local = TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone)

    // The next whole local minute: an occurrence is a minute, so nothing
    // finer than one survives into the instant it names.
    let start =
        DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0).AddMinutes 1.0

    let limit = start.AddYears 1
    let mutable t = start
    let mutable result = None

    while Option.isNone result && t < limit do
        if isDue expr t then
            let instant = instantOf zone t

            if instant > afterUtc then
                result <- Some(DateTime.SpecifyKind(instant, after.Kind))

        t <- t.AddMinutes 1.0

    result