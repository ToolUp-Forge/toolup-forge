module ToolUp.Platform.Tests.InProcess.CronExpressionTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Jobs

// ─── CronExpression — parser + evaluator tests ───────────────────
//
// `CronExpression` is a pure module — no IO, no DI — so tests can
// exercise it directly without the contract-pack indirection that
// the persistence interfaces use.

// ─── Zoned expressions — the 2026 UK clock changes ───────────────
//
// Clocks in Europe/London go forward at 01:00 UTC on 29 March 2026 (01:00
// GMT becomes 02:00 BST) and back at 01:00 UTC on 25 October 2026 (02:00
// BST becomes 01:00 GMT). Every instant here is fixed, so nothing reads the
// machine's clock or its zone.

let private utc (y: int) (mo: int) (d: int) (h: int) (mi: int) =
    DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc)

let private london =
    match CronExpression.tryScheduleZone "Europe/London" with
    | Ok zone -> zone
    | Error reason -> failwith reason

let private parsed (expression: string) =
    CronExpression.tryParse expression
    |> Result.defaultWith (fun reason -> failwith reason)

/// The first `count` fires of `expression` on `zone`'s wall clock after
/// `from`, each found from the one before, as a scheduler advances.
let private firesIn (zone: TimeZoneInfo) (expression: string) (from: DateTime) (count: int) =
    let cron = parsed expression

    List.unfold
        (fun (after, left) ->
            if left = 0 then
                None
            else
                CronExpression.nextRunAfterIn zone cron after
                |> Option.map (fun next -> next, (next, left - 1)))
        (from, count)

let private zonedTests =
    testList "zoned expressions" [

        test "0 7 * * * in Europe/London fires at 07:00 local on every day of 2026" {
            let fires = firesIn london "0 7 * * *" (utc 2025 12 31 12 0) 365

            Expect.equal (List.length fires) 365 "one fire a day"

            fires
            |> List.iteri (fun i fire ->
                let local = TimeZoneInfo.ConvertTimeFromUtc(fire, london)
                let day = DateTime(2026, 1, 1).AddDays(float i)
                let date = day.ToString "yyyy-MM-dd"
                Expect.equal (local.Date, local.Hour, local.Minute) (day, 7, 0) $"fire {i} is 07:00 on {date}"
                Expect.equal fire.Kind DateTimeKind.Utc "a fire is a UTC instant")

            let on (mo: int) (d: int) =
                fires |> List.find (fun f -> f.Month = mo && f.Day = d)

            Expect.equal (on 3 28) (utc 2026 3 28 7 0) "07:00 GMT the day before the clocks go forward"
            Expect.equal (on 3 29) (utc 2026 3 29 6 0) "07:00 BST the day they do"
            Expect.equal (on 10 24) (utc 2026 10 24 6 0) "07:00 BST the day before the clocks go back"
            Expect.equal (on 10 25) (utc 2026 10 25 7 0) "07:00 GMT the day they do"
        }

        test "a local time the spring change skips fires once, when the change ends" {
            Expect.equal
                (firesIn london "30 1 * * *" (utc 2026 3 28 12 0) 2)
                [ utc 2026 3 29 1 0; utc 2026 3 30 0 30 ]
                "01:30 does not exist on 29 March; it fires at 02:00 BST, then 01:30 BST the next day"

            Expect.equal
                (firesIn london "*/30 1 * * *" (utc 2026 3 28 12 0) 3)
                [ utc 2026 3 29 1 0; utc 2026 3 30 0 0; utc 2026 3 30 0 30 ]
                "01:00 and 01:30 are both skipped on 29 March, and fire once between them"
        }

        test "a local time the autumn change repeats fires once, at its first occurrence" {
            Expect.equal
                (firesIn london "30 1 * * *" (utc 2026 10 24 12 0) 2)
                [ utc 2026 10 25 0 30; utc 2026 10 26 1 30 ]
                "01:30 BST on 25 October, not 01:30 GMT an hour later"

            Expect.equal
                (firesIn london "*/30 1 * * *" (utc 2026 10 24 12 0) 3)
                [ utc 2026 10 25 0 0; utc 2026 10 25 0 30; utc 2026 10 26 1 0 ]
                "the repeated 01:00 and 01:30 each fire once"
        }

        test "an instant during a repeated hour still finds the next local occurrence" {
            // 01:15 GMT, the second 01:15 of 25 October: 01:30 BST has already
            // fired, so the next is 01:30 the following day.
            Expect.equal
                (firesIn london "30 1 * * *" (utc 2026 10 25 1 15) 1)
                [ utc 2026 10 26 1 30 ]
                "the second 01:30 is not a fire"
        }

        test "a zoned fire is a whole minute, whatever the instant it is found from" {
            let from = (utc 2026 6 1 5 17).AddTicks 123_456_789L

            Expect.equal
                (firesIn london "0 7 * * *" from 1)
                [ utc 2026 6 1 6 0 ]
                "07:00 BST exactly, with no seconds or ticks carried over"
        }

        test "an expression read in UTC is the zone-free expression" {
            let utcZone =
                match CronExpression.tryScheduleZone "UTC" with
                | Ok zone -> zone
                | Error reason -> failwith reason

            let cron = parsed "*/30 1 * * *"

            for from in [ utc 2026 3 28 12 0; utc 2026 10 24 12 0; utc 2026 6 1 1 10 ] do
                Expect.equal
                    (CronExpression.nextRunAfterIn utcZone cron from)
                    (CronExpression.nextRunAfter cron from)
                    $"from {from:O}"
        }

        test "tryParseIn reads the expression and an IANA zone as one schedule" {
            match CronExpression.tryParseIn "0 7 * * *" None with
            | Ok(_, None) -> ()
            | other -> failtestf "no zone is UTC, got %A" other

            for zone in [ "Europe/London"; "America/New_York"; "UTC"; "Etc/UTC" ] do
                match CronExpression.tryParseIn "0 7 * * *" (Some zone) with
                | Ok(_, Some _) -> ()
                | other -> failtestf "%s is an IANA zone, got %A" zone other
        }

        test "tryParseIn refuses a zone that is not an IANA zone this host knows" {
            for zone in [ "Mars/Olympus_Mons"; ""; "  "; "GMT Standard Time"; "europe/london/extra" ] do
                match CronExpression.tryParseIn "0 7 * * *" (Some zone) with
                | Error reason -> Expect.stringContains reason "unknown time zone" $"'{zone}' is refused by name"
                | Ok _ -> failtestf "'%s' is not a schedule's zone" zone
        }

        test "tryParseIn refuses a malformed expression before it reads the zone" {
            match CronExpression.tryParseIn "0 7 * *" (Some "Mars/Olympus_Mons") with
            | Error reason -> Expect.stringContains reason "5 fields" "the expression's refusal comes first"
            | Ok _ -> failtest "a four-field expression is refused"
        }
    ]

let tests =
    testList "CronExpression" [

        test "parses every-minute wildcard" {
            match CronExpression.tryParse "* * * * *" with
            | Ok expr ->
                Expect.equal expr.Minutes.Count 60 "every minute 0..59"
                Expect.equal expr.Hours.Count 24 "every hour 0..23"
                Expect.equal expr.DaysOfMonth.Count 31 "every day 1..31"
                Expect.equal expr.Months.Count 12 "every month 1..12"
                Expect.equal expr.DaysOfWeek.Count 7 "every dow 0..6"
            | Error e -> failtestf "Expected Ok, got Error '%s'" e
        }

        test "parses single-value field" {
            match CronExpression.tryParse "0 9 * * *" with
            | Ok expr ->
                Expect.equal expr.Minutes (Set.singleton 0) "minute = 0"
                Expect.equal expr.Hours (Set.singleton 9) "hour = 9"
            | Error e -> failtestf "Expected Ok, got Error '%s'" e
        }

        test "parses comma list" {
            match CronExpression.tryParse "0,15,30,45 * * * *" with
            | Ok expr -> Expect.equal expr.Minutes (Set.ofList [ 0; 15; 30; 45 ]) "quarter-hourly"
            | Error e -> failtestf "Expected Ok, got Error '%s'" e
        }

        test "parses step expression" {
            match CronExpression.tryParse "*/5 * * * *" with
            | Ok expr ->
                Expect.equal expr.Minutes (Set.ofList [ 0; 5; 10; 15; 20; 25; 30; 35; 40; 45; 50; 55 ]) "every 5 mins"
            | Error e -> failtestf "Expected Ok, got Error '%s'" e
        }

        test "normalises day-of-week 7 to 0 (Sunday)" {
            match CronExpression.tryParse "0 0 * * 7" with
            | Ok expr -> Expect.equal expr.DaysOfWeek (Set.singleton 0) "7 normalised to 0"
            | Error e -> failtestf "Expected Ok, got Error '%s'" e
        }

        test "rejects empty expression" {
            match CronExpression.tryParse "" with
            | Error _ -> ()
            | Ok _ -> failtest "Expected empty expression to be rejected"
        }

        test "rejects wrong-arity expression" {
            match CronExpression.tryParse "* * *" with
            | Error msg -> Expect.stringContains msg "5 fields" "field-count error"
            | Ok _ -> failtest "Expected wrong-arity to be rejected"
        }

        test "rejects out-of-range value" {
            match CronExpression.tryParse "60 * * * *" with
            | Error msg -> Expect.stringContains msg "Minute" "minute range error"
            | Ok _ -> failtest "Expected out-of-range minute to be rejected"
        }

        test "rejects malformed step" {
            match CronExpression.tryParse "*/abc * * * *" with
            | Error msg -> Expect.stringContains msg "step" "step parse error"
            | Ok _ -> failtest "Expected malformed step to be rejected"
        }

        test "parses ranges and stepped ranges" {
            let expr = parsed "10-12,30 9-17 * * *"
            Expect.equal expr.Minutes (Set.ofList [ 10; 11; 12; 30 ]) "range in a list"
            Expect.equal expr.Hours (Set.ofList [ 9..17 ]) "range"
            Expect.equal (parsed "0-30/10 * * * *").Minutes (Set.ofList [ 0; 10; 20; 30 ]) "stepped range"
            Expect.equal (parsed "* * 5-5 * *").DaysOfMonth (Set.singleton 5) "one-value range"
        }

        test "parses month and weekday names, singly, in lists and in ranges" {
            Expect.equal (parsed "0 0 1 jan *").Months (Set.singleton 1) "single name, any case"
            Expect.equal (parsed "0 0 1 MAR,Oct *").Months (Set.ofList [ 3; 10 ]) "list"
            Expect.equal (parsed "0 0 1 JAN-MAR *").Months (Set.ofList [ 1; 2; 3 ]) "range"
            Expect.equal (parsed "0 0 * * MON-FRI").DaysOfWeek (Set.ofList [ 1..5 ]) "weekday range"
            Expect.equal (parsed "0 0 * * SUN").DaysOfWeek (Set.singleton 0) "SUN is 0"
            Expect.equal (parsed "0 0 * * FRI-SUN").DaysOfWeek (Set.ofList [ 5; 6; 0 ]) "SUN ends a range as 7"
            Expect.equal (parsed "0 0 * * SUN-TUE").DaysOfWeek (Set.ofList [ 0; 1; 2 ]) "SUN starts a range as 0"
            Expect.equal (parsed "0 0 1 JAN-DEC/6 *").Months (Set.ofList [ 1; 7 ]) "stepped named range"
        }

        test "range and name forms fire when expected" {
            let expr = parsed "0 9 * * MON-FRI"
            // 2026-04-25 is a Saturday: next 09:00 weekday is Monday the 27th.
            Expect.equal
                (CronExpression.nextRunAfter expr (DateTime(2026, 4, 25, 10, 0, 0)))
                (Some(DateTime(2026, 4, 27, 9, 0, 0)))
                "skips the weekend"
        }

        test "refuses bad ranges, naming the field" {
            for expression, field in
                [
                    "* 17-9 * * *", "Hour"
                    "* 9-24 * * *", "Hour"
                    "70-80 * * * *", "Minute"
                    "* * * 0-3 *", "Month"
                    "* * * * 5-", "DayOfWeek"
                    "* * * * 1-2-3", "DayOfWeek"
                    "5/15 * * * *", "Minute"
                    "1-5/0 * * * *", "Minute"
                    "1-5/x * * * *", "Minute"
                ] do
                match CronExpression.tryParse expression with
                | Error msg -> Expect.stringContains msg field $"'{expression}' names {field}"
                | Ok _ -> failtestf "Expected '%s' to be refused" expression
        }

        test "refuses names outside Month and DayOfWeek, and unknown names" {
            for expression, field in
                [
                    "MON * * * *", "Minute"
                    "* JAN * * *", "Hour"
                    "* * MON * *", "DayOfMonth"
                    "* * * MON *", "Month"
                    "* * * * JAN", "DayOfWeek"
                    "* * * FOO-MAR *", "Month"
                    "* * * * MON-FOO", "DayOfWeek"
                ] do
                match CronExpression.tryParse expression with
                | Error msg -> Expect.stringContains msg field $"'{expression}' names {field}"
                | Ok _ -> failtestf "Expected '%s' to be refused" expression
        }

        test "isDue matches every-minute on any timestamp" {
            let expr =
                CronExpression.tryParse "* * * * *"
                |> Result.defaultWith (fun _ -> failwith "parse")

            Expect.isTrue (CronExpression.isDue expr (DateTime(2026, 4, 28, 14, 23, 17))) "matches arbitrary minute"
        }

        test "isDue matches hourly-on-the-hour" {
            let expr =
                CronExpression.tryParse "0 * * * *"
                |> Result.defaultWith (fun _ -> failwith "parse")

            Expect.isTrue (CronExpression.isDue expr (DateTime(2026, 4, 28, 14, 0, 0))) "matches at :00"
            Expect.isFalse (CronExpression.isDue expr (DateTime(2026, 4, 28, 14, 1, 0))) "does not match at :01"
        }

        test "nextRunAfter advances to next match" {
            let expr =
                CronExpression.tryParse "0 9 * * *"
                |> Result.defaultWith (fun _ -> failwith "parse")
            // 14:00 on 2026-04-28 -> next 09:00 should be 2026-04-29 09:00
            let after = DateTime(2026, 4, 28, 14, 0, 0)

            match CronExpression.nextRunAfter expr after with
            | Some next -> Expect.equal next (DateTime(2026, 4, 29, 9, 0, 0)) "rolls forward to next 09:00"
            | None -> failtest "Expected a next-run time"
        }

        test "nextRunAfter returns None for impossible Feb-31 expression" {
            let expr =
                CronExpression.tryParse "0 0 31 2 *"
                |> Result.defaultWith (fun _ -> failwith "parse")

            let after = DateTime(2026, 1, 1, 0, 0, 0)

            match CronExpression.nextRunAfter expr after with
            | None -> ()
            | Some t -> failtestf "Expected None for Feb 31, got %A" t
        }

        zonedTests
    ]