// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FactPresentationTests

// ─── Fact presentation builders ──────────────────────────────────────
//
// From a presentation request and a gated fact series to a Fuaran-UI node and
// its provenance. The claims, each held to fixture facts under .NET:
//
//   1. The request's JSON codec round-trips every kind, and refuses a
//      malformed request BY NAME (an unknown kind, a missing table id, a
//      chart naming two metrics, a compare-to on a trend, a malformed day).
//   2. A withheld or absent point is never a number in any row: a trend drops
//      the day and marks it, a breakdown and a comparison drop the subject, a
//      table drops the cell — and each is named in the notes.
//   3. A series the read refused becomes a callout naming the refusal, and a
//      chart the lowering would refuse becomes a callout naming that.
//   4. A table draws a Fact node per published cell carrying its fact id.
//   5. Every built node passes the Fuaran-UI pre-emit validator, and the
//      validator probe is not vacuous: it refuses an ungrounded chart field.
//   6. The provenance names the request, the read's fact ids and its
//      withheld counts by policy, with the request kind as `Kind`.
//   7. A period that follows the reader's delivery has one canonical text,
//      reads nothing until it is anchored on a delivery, and anchored draws
//      exactly what the fixed period ending on that delivery draws.

open System
open Expecto
open Fuaran.Core
open Fuaran.UI
open Fuaran.UI.Types
open ToolUp.Platform.AI
open ToolUp.Facts
open ToolUp.Facts.Presentation

let private day (d: int) =
    DateTime(2026, 10, d, 0, 0, 0, DateTimeKind.Utc)

/// One point: `value = None` with `withheld = true` is a gated point.
let private point (subject: string) (d: int) (value: decimal option) (withheld: bool) : FactSeriesPoint = {
    Subject = "site/" + subject
    SubjectPath = [ subject ]
    PeriodFrom = day d
    PeriodTo = day (d + 1)
    PeriodLabel = None
    Value = (if withheld then None else value)
    Rendering =
        (if withheld then
             None
         else
             value |> Option.map (sprintf "£%M"))
    FactId = sprintf "fact-%s-%d" subject d
    AsOf = day 20
    Freshness = "fresh"
    Withheld = withheld
}

let private series (metric: string) (points: FactSeriesPoint list) : FactSeries = {
    TableId = "trade.site"
    Metric = metric
    SubjectPrefix = []
    SubjectLevel = "site"
    PeriodFrom = day 1
    PeriodTo = day 4
    DisplayFormat = ""
    RollUp = ""
    Points = points
    MaxPoints = 2000
    WithheldCount = points |> List.filter _.Withheld |> List.length
    Withheld =
        match points |> List.filter _.Withheld |> List.length with
        | 0 -> []
        | n -> [ { PolicyRef = "small-cells"; Count = n } ]
    View = None
    Grain = FactPeriodGrain.Native
}

/// Revenue for north and south over three days; south's 2 October point is
/// withheld by the gate.
let private revenue =
    series "revenue" [
        point "north" 1 (Some 100m) false
        point "north" 2 (Some 110m) false
        point "north" 3 (Some 120m) false
        point "south" 1 (Some 300m) false
        point "south" 2 None true
        point "south" 3 (Some 330m) false
    ]

let private orders =
    series "orders" [ point "north" 2 (Some 11m) false; point "south" 2 (Some 33m) false ]

let private request (kind: PresentationKind) (metrics: string list) (lastDay: int) : PresentationRequest = {
    Kind = kind
    TableId = "trade.site"
    Metrics = metrics
    SubjectPrefix = []
    SubjectLevel = None
    Period = PresentationPeriod.Ending(day lastDay, 3)
    CompareTo = None
    Title = None
    Annotations = []
    View = None
}

let private built (r: PresentationRequest) (answers: SeriesAnswer list) : PresentationBlock<unit> =
    match Presentation.build r answers with
    | Ok block -> block
    | Error defect -> failtestf "the builder refused: %s" (PresentationDefect.describe defect)

/// Every node of a tree, pre-order.
let rec private nodes (n: Node<'Msg>) : Node<'Msg> list =
    n
    :: (match n.Kind with
        | NodeKind.Box spec -> spec.Children |> List.collect nodes
        | _ -> [])

let private chartOf (n: Node<'Msg>) : ChartSpec<'Msg> option =
    nodes n
    |> List.tryPick (fun x ->
        match x.Kind with
        | NodeKind.Chart spec -> Some spec
        | _ -> None)

/// A chart's rows, read back from the columnar table it is drawn from.
let private rowsOf (spec: ChartSpec<'Msg>) : Row list =
    match spec.Source with
    | Binding.Transform(TransformSource.Data(Embedded table), [], _) ->
        let columns =
            List.zip table.Schema table.Columns
            |> List.map (fun (field, column) -> field.Name, Column.toCells column)

        let count = columns |> List.map (snd >> List.length) |> List.max

        [
            for i in 0 .. count - 1 ->
                columns
                |> List.map (fun (name, cells) ->
                    name,
                    match List.item i cells with
                    | Cell.Date s
                    | Cell.Str s -> box s
                    | Cell.Float f -> box f
                    | Cell.Null
                    | Cell.Int _
                    | Cell.Int64 _
                    | Cell.Decimal _
                    | Cell.Bool _
                    | Cell.Timestamp _ -> failtestf "a chart column holds %A" (List.item i cells))
                |> Map.ofList
        ]
    | other -> failtestf "the chart is not drawn from an embedded table: %A" other

let private callouts (n: Node<'Msg>) : CalloutSpec list =
    nodes n
    |> List.choose (fun x ->
        match x.Kind with
        | NodeKind.Callout spec -> Some spec
        | _ -> None)

let private literal (t: TextSource) =
    match t with
    | TextSource.Literal s -> s
    | other -> failtestf "not a literal: %A" other

let private notesContain (block: PresentationBlock<'Msg>) (text: string) =
    block.Notes |> List.exists (fun n -> n.Contains text)

let private codecTests =
    testList "the request codec" [
        test "every kind round-trips through JSON" {
            let full = {
                Kind = PresentationKind.Comparison
                TableId = "trade.channel"
                Metrics = [ "orders" ]
                SubjectPrefix = [ "uk"; "web" ]
                SubjectLevel = Some "channel"
                Period = PresentationPeriod.Between(day 1, day 15)
                CompareTo = Some PresentationCompareTo.PreviousDelivery
                Title = Some "Orders by channel"
                Annotations = [
                    {
                        On = day 4
                        Label = "Promotion starts"
                    }
                ]
                View = None
            }

            let requests = [
                full
                request PresentationKind.Trend [ "revenue" ] 3
                request PresentationKind.Breakdown [ "revenue" ] 2
                request PresentationKind.Table [ "revenue"; "orders" ] 2
                {
                    request PresentationKind.Trend [ "net" ] 3 with
                        View =
                            Some {
                                ViewId = "trade_net"
                                Arguments =
                                    Map [ "min", FactViewArgument.Integer 0; "rate", FactViewArgument.Decimal 2.5m ]
                            }
                }
            ]

            for r in requests do
                let json = PresentationRequest.toJson r
                Expect.equal (PresentationRequest.ofJson json) (Ok r) (sprintf "%s round-trips" json)
        }

        test "an unknown kind is refused by name" {
            let json =
                """{"kind":"pie","tableId":"trade.site","metrics":["revenue"],"period":{"day":"2026-10-02"}}"""

            let result = PresentationRequest.ofJson json
            Expect.equal result (Error(PresentationRequestError.UnknownKind "pie")) "refused as an unknown kind"

            match result with
            | Error e -> Expect.stringContains (PresentationRequestError.describe e) "'pie'" "the message names it"
            | Ok _ -> ()
        }

        test "a missing table id is refused by name" {
            let json =
                """{"kind":"trend","metrics":["revenue"],"period":{"day":"2026-10-02"}}"""

            let result = PresentationRequest.ofJson json
            Expect.equal result (Error(PresentationRequestError.MissingField "tableId")) "refused as missing"

            match result with
            | Error e -> Expect.stringContains (PresentationRequestError.describe e) "'tableId'" "the message names it"
            | Ok _ -> ()

            let blank =
                """{"kind":"trend","tableId":"  ","metrics":["revenue"],"period":{"day":"2026-10-02"}}"""

            Expect.equal
                (PresentationRequest.ofJson blank)
                (Error(PresentationRequestError.MissingField "tableId"))
                "a blank table id is missing too"
        }

        test "every other malformed request is refused naming its field" {
            let field json =
                match PresentationRequest.ofJson json with
                | Error(PresentationRequestError.InvalidField(f, _)) -> f
                | Error(PresentationRequestError.MissingField f) -> f
                | other -> failtestf "expected a named refusal for %s, got %A" json other

            Expect.equal
                (field """{"kind":"trend","tableId":"t","metrics":["a","b"],"period":{"day":"2026-10-02"}}""")
                "metrics"
                "a chart names one metric"

            Expect.equal
                (field
                    """{"kind":"trend","tableId":"t","metrics":["a"],"period":{"day":"2026-10-02"},"compareTo":"previousDelivery"}""")
                "compareTo"
                "a trend compares to nothing"

            Expect.equal
                (field """{"kind":"trend","tableId":"t","metrics":["a"],"period":{"day":"2026-02-30"}}""")
                "period.day"
                "a day that is not on the calendar"

            Expect.equal (field """{"kind":"trend","tableId":"t","metrics":["a"]}""") "period" "no period"

            Expect.equal
                (field """{"kind":"table","tableId":"t","period":{"day":"2026-10-02"}}""")
                "metrics"
                "no metric"

            Expect.equal
                (field
                    """{"kind":"trend","tableId":"t","metrics":["a"],"period":{"from":"2026-10-05","to":"2026-10-01"}}""")
                "period"
                "a range that ends before it starts"

            Expect.equal (PresentationRequest.ofJson "not json") (Error PresentationRequestError.NotAnObject) "not JSON"
        }

        test "the request asks for one series read per metric over its range" {
            let queries =
                PresentationRequest.toQueries 2000 (request PresentationKind.Table [ "revenue"; "orders" ] 3)

            Expect.equal (queries |> List.map _.Metric) [ "revenue"; "orders" ] "one per metric, in order"
            Expect.equal queries.Head.PeriodFrom (day 1) "the range starts rangeDays - 1 days before the day"
            Expect.equal queries.Head.PeriodTo (day 4) "and ends after the day (exclusive)"
        }
    ]

let private builderTests =
    testList "the builders" [
        test "a trend drops a day with a withheld point, marks it, and names it" {
            let block =
                built (request PresentationKind.Trend [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]

            let chart = chartOf block.Node |> Option.get
            let rows = rowsOf chart
            let days = rows |> List.map (fun r -> unbox<string> r.["day"])
            Expect.equal days [ "2026-10-01"; "2026-10-03" ] "the gap day is not a row"
            Expect.equal chart.YFields [ "north"; "south" ] "one line per subject"

            for r in rows do
                Expect.equal r.Count 3 "every drawn row carries every subject's number"

            Expect.isTrue (notesContain block "2026-10-02 is not drawn") "the gap day is named"
            Expect.isTrue (notesContain block "withheld from you by the disclosure gate") "with its reason"

            let markers =
                chart.Annotations
                |> Option.defaultValue []
                |> List.choose (function
                    | ChartAnnotation.EventMarker(ChartAnnotationX.Date d, _) -> Some d
                    | _ -> None)

            Expect.equal markers [ "2026-10-02" ] "the gap day is marked on the axis"
        }

        test "a breakdown leaves a withheld subject out of the rows and names it" {
            let block =
                built (request PresentationKind.Breakdown [ "revenue" ] 2) [ SeriesAnswer.Answered revenue ]

            let rows = chartOf block.Node |> Option.get |> rowsOf
            Expect.equal (rows |> List.map (fun r -> unbox<string> r.["subject"])) [ "north" ] "south is not a row"
            Expect.isTrue (notesContain block "south is not drawn") "south is named"
        }

        test "a breakdown draws its bars largest first" {
            let block =
                built (request PresentationKind.Breakdown [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]

            let rows = chartOf block.Node |> Option.get |> rowsOf
            let subjects = rows |> List.map (fun r -> unbox<string> r.["subject"])
            Expect.equal subjects [ "south"; "north" ] "largest first"

            Expect.equal
                (rows |> List.map (fun r -> unbox<float> r.["revenue"]))
                [ 330.0; 120.0 ]
                "the published numbers"
        }

        test "a comparison draws only subjects published on both deliveries" {
            let block =
                built (request PresentationKind.Comparison [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]

            let chart = chartOf block.Node |> Option.get
            Expect.equal chart.YFields [ "2026-10-02"; "2026-10-03" ] "this delivery against the one before"
            let rows = rowsOf chart
            Expect.equal (rows |> List.map (fun r -> unbox<string> r.["subject"])) [ "north" ] "south is not a row"
            Expect.isTrue (notesContain block "south is not drawn: 2026-10-02 withheld") "south is named, with why"
        }

        test "a table draws a Fact node per published cell carrying its fact id" {
            let block =
                built (request PresentationKind.Table [ "revenue"; "orders" ] 2) [
                    SeriesAnswer.Answered revenue
                    SeriesAnswer.Answered orders
                ]

            let facts =
                nodes block.Node
                |> List.choose (fun n ->
                    match n.Kind with
                    | NodeKind.Fact spec -> Some(literal spec.Label, literal spec.Value, n.ExtraAttributes)
                    | _ -> None)

            Expect.equal
                facts
                [
                    "revenue", "£110", Some(Map.ofList [ "data-fact", "fact-north-2" ])
                    "orders", "£11", Some(Map.ofList [ "data-fact", "fact-north-2" ])
                    "orders", "£33", Some(Map.ofList [ "data-fact", "fact-south-2" ])
                ]
                "three published cells; south's withheld revenue is not one"

            Expect.isTrue (notesContain block "south, revenue is not shown") "the withheld cell is named"
            Expect.isNone (chartOf block.Node) "a table draws no chart"
        }

        test "a series the read refused becomes a callout naming the refusal" {
            let why = "the series has 2,400 points; the cap is 2,000"

            let block =
                built (request PresentationKind.Trend [ "revenue" ] 3) [ SeriesAnswer.Refused("revenue", why) ]

            Expect.isNone (chartOf block.Node) "nothing is drawn"
            let bodies = callouts block.Node |> List.map (fun c -> literal c.Body)
            Expect.equal bodies [ why ] "the refusal, verbatim, in a callout"
            Expect.isEmpty block.Provenance.FactIds "a refused read cites no fact"
        }

        test "a table drawn around a refused column names the refusal and draws the rest" {
            let block =
                built (request PresentationKind.Table [ "revenue"; "orders" ] 2) [
                    SeriesAnswer.Answered revenue
                    SeriesAnswer.Refused("orders", "over the cap")
                ]

            Expect.equal (callouts block.Node |> List.map (fun c -> literal c.Body)) [ "over the cap" ] "a callout"

            let factCount =
                nodes block.Node
                |> List.filter (fun n ->
                    match n.Kind with
                    | NodeKind.Fact _ -> true
                    | _ -> false)
                |> List.length

            Expect.equal factCount 1 "north's revenue is still drawn"
        }

        test "a chart the lowering would refuse is a callout, never a truncated picture" {
            let wide =
                series "revenue" [ for i in 1..40 -> point (sprintf "s%02d" i) 1 (Some(decimal i)) false ]

            let block =
                built (request PresentationKind.Trend [ "revenue" ] 1) [ SeriesAnswer.Answered wide ]

            Expect.isNone (chartOf block.Node) "the chart is not emitted"

            Expect.exists
                (callouts block.Node)
                (fun c -> (literal c.Body).Contains "40 series")
                "the lowering's refusal is named"
        }

        test "subjects that share a last member are labelled by their readable path, the others by their member" {
            let at (key: string) (path: string list) (d: int) (value: decimal option) = {
                point key d value value.IsNone with
                    Subject = key
                    SubjectPath = path
            }

            let on (d: int) (subjects: (string * string list) list) =
                subjects
                |> List.mapi (fun i (key, path) -> at key path d (Some(decimal (100 - i))))

            let block (kind: PresentationKind) (points: FactSeriesPoint list) =
                let b =
                    built (request kind [ "revenue" ] 2) [ SeriesAnswer.Answered(series "revenue" points) ]

                Expect.isEmpty (Presentation.findings b.Node) "the block passes the pre-emit validator"
                b

            let chart (kind: PresentationKind) (points: FactSeriesPoint list) =
                match chartOf (block kind points).Node with
                | Some spec -> spec
                | None -> failtestf "a %A is a chart" kind

            let bars (spec: ChartSpec<unit>) =
                rowsOf spec |> List.map (fun row -> string row.["subject"])

            let headings (points: FactSeriesPoint list) =
                nodes (block PresentationKind.Table points).Node
                |> List.choose (fun n ->
                    match n.Kind with
                    | NodeKind.Box { Heading = Some heading } -> Some(literal heading)
                    | _ -> None)

            let shared = [
                "sales.site/A>UK", [ "A"; "UK" ]
                "sales.site/B>UK", [ "B"; "UK" ]
                "sales.site/A>France", [ "A"; "France" ]
            ]

            let drawn = [ "A > UK"; "B > UK"; "France" ]

            Expect.equal (chart PresentationKind.Trend (on 2 shared)).YFields drawn "a trend's lines"
            Expect.equal (bars (chart PresentationKind.Breakdown (on 2 shared))) drawn "a breakdown's bars"

            Expect.equal
                (bars (chart PresentationKind.Comparison (on 1 shared @ on 2 shared)))
                drawn
                "a comparison's bars"

            Expect.isTrue
                (drawn |> List.forall (fun label -> List.contains label (headings (on 2 shared))))
                "a table's groups"

            let withheld =
                block PresentationKind.Breakdown (at "sales.site/C>UK" [ "C"; "UK" ] 2 None :: on 2 shared)

            Expect.isTrue (notesContain withheld "C > UK is not drawn") "a note names the subject alike"

            let lines (subjects: (string * string list) list) =
                (chart PresentationKind.Trend (on 2 subjects)).YFields

            Expect.equal
                (lines [ "x/A>UK", [ "A"; "UK" ]; "y/A>UK", [ "A"; "UK" ]; "z/B>UK", [ "B"; "UK" ] ])
                [ "x/A>UK"; "y/A>UK"; "B > UK" ]
                "a path two subjects share tells them apart no better, so each keeps its key"

            Expect.equal
                (lines [ "UK", []; "x/A>UK", [ "A"; "UK" ] ])
                [ "UK"; "A > UK" ]
                "a subject with no path keeps its key"

            Expect.equal
                (lines [ "x/day", [ "day" ]; "x/A>day", [ "A"; "day" ] ])
                [ "day (subject)"; "A > day" ]
                "a label equal to a reserved column is still told apart from it"
        }

        test "answers that are not the request's reads are refused" {
            let r = request PresentationKind.Trend [ "revenue" ] 3

            let refusedWith answers =
                match Presentation.build r answers with
                | Error(PresentationDefect.AnswersMismatch _) -> true
                | _ -> false

            Expect.isTrue (refusedWith []) "no answer"
            Expect.isTrue (refusedWith [ SeriesAnswer.Answered orders ]) "another metric"
            Expect.isTrue (refusedWith [ SeriesAnswer.Answered { revenue with TableId = "other" } ]) "another table"

            Expect.isTrue
                (refusedWith [ SeriesAnswer.Answered revenue; SeriesAnswer.Answered revenue ])
                "the metric twice"

            match Presentation.build { r with TableId = "" } [ SeriesAnswer.Answered revenue ] with
            | Error(PresentationDefect.Request(PresentationRequestError.MissingField "tableId")) -> ()
            | other -> failtestf "a malformed request is refused by name: %A" other
        }
    ]

let private validationTests =
    testList "the pre-emit validator" [
        test "every built node passes it" {
            let blocks: PresentationBlock<unit> list = [
                built (request PresentationKind.Trend [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]
                built (request PresentationKind.Breakdown [ "revenue" ] 2) [ SeriesAnswer.Answered revenue ]
                built (request PresentationKind.Comparison [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]
                built (request PresentationKind.Table [ "revenue"; "orders" ] 2) [
                    SeriesAnswer.Answered revenue
                    SeriesAnswer.Answered orders
                ]
                built (request PresentationKind.Trend [ "revenue" ] 3) [ SeriesAnswer.Refused("revenue", "no") ]
                built
                    {
                        request PresentationKind.Trend [ "revenue" ] 3 with
                            Annotations = [ { On = day 1; Label = "Launch" }; { On = day 9; Label = "Later" } ]
                    }
                    [ SeriesAnswer.Answered revenue ]
            ]

            for b in blocks do
                Expect.isEmpty (Presentation.findings b.Node) (sprintf "%s passes" b.Node.Id)
        }

        test "the probe is not vacuous: an ungrounded chart field is refused" {
            let block =
                built (request PresentationKind.Breakdown [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]

            let chart = chartOf block.Node |> Option.get

            let broken: Node<unit> =
                Fuaran.chart "broken" {
                    chart with
                        YFields = [ "not-a-column" ]
                }

            Expect.isNonEmpty (Presentation.findings broken) "the validator names the ungrounded field"
        }
    ]

let private provenanceTests =
    testList "the provenance" [
        test "it records the request, the fact ids and the withheld counts" {
            let r = request PresentationKind.Trend [ "revenue" ] 3
            let block = built r [ SeriesAnswer.Answered revenue ]
            let p = block.Provenance
            Expect.equal p.Kind "trend" "the request's kind"
            Expect.isFalse (BlockProvenance.isTable p) "a trend is not a table"
            Expect.equal (PresentationRequest.ofJson p.Request) (Ok r) "the request, as JSON"
            Expect.equal p.FactIds (revenue.Points |> List.map _.FactId) "every point's id, in read order"
            Expect.equal p.Withheld [ { PolicyRef = "small-cells"; Count = 1 } ] "withheld by policy"
            Expect.equal (p.TableId, p.Metric, p.Period) ("trade.site", "revenue", "2026-10-01/2026-10-04") "the read"
        }

        test "a table block's kind is the table kind" {
            let block =
                built (request PresentationKind.Table [ "revenue"; "orders" ] 2) [
                    SeriesAnswer.Answered revenue
                    SeriesAnswer.Answered orders
                ]

            Expect.isTrue (BlockProvenance.isTable block.Provenance) "exports as a table"
            Expect.equal block.Provenance.Metric "revenue,orders" "both metrics"
            Expect.equal block.Provenance.Withheld [ { PolicyRef = "small-cells"; Count = 1 } ] "summed by policy"
        }
    ]

// ─── Comparison deliveries with a day offset ────────────────────────
//
// `DaysBefore` draws the delivery against the one a number of days before it:
// 364 is the same weekday last year. The comparison day is a second read, so
// it is gated as the period's read is, and the builders' rule holds: a
// withheld point is absent from every row and counted, and a missing
// comparison delivery is named, never drawn as zero.

/// 364 days before 3 October 2026: the same weekday, 4 October 2025.
let private lastYear = DateTime(2025, 10, 4, 0, 0, 0, DateTimeKind.Utc)

/// The comparison day's read of revenue.
let private lastYearRevenue (points: (string * decimal option * bool) list) : FactSeries =
    let withheld = points |> List.filter (fun (_, _, w) -> w) |> List.length

    {
        series "revenue" [] with
            PeriodFrom = lastYear
            PeriodTo = lastYear.AddDays 1.0
            Points =
                points
                |> List.map (fun (subject, value, w) -> {
                    point subject 1 value w with
                        PeriodFrom = lastYear
                        PeriodTo = lastYear.AddDays 1.0
                        FactId = sprintf "fact-%s-last-year" subject
                })
            WithheldCount = withheld
            Withheld =
                if withheld = 0 then
                    []
                else
                    [
                        {
                            PolicyRef = "small-cells"
                            Count = withheld
                        }
                    ]
    }

let private yearOnYear: PresentationRequest = {
    request PresentationKind.Comparison [ "revenue" ] 3 with
        CompareTo = Some(PresentationCompareTo.DaysBefore 364)
}

let private offsetTests =
    testList "comparisons with a day offset" [
        test "the offset round-trips in its one canonical text and is refused out of bounds by name" {
            let json = PresentationRequest.toJson yearOnYear
            Expect.stringContains json "\"compareTo\":\"daysBefore:364\"" "the canonical text"
            Expect.equal (PresentationRequest.ofJson json) (Ok yearOnYear) "round-trips"

            let withCompare (text: string) =
                "{\"kind\":\"comparison\",\"tableId\":\"t\",\"metrics\":[\"a\"],\"period\":{\"day\":\"2026-10-03\"},\"compareTo\":\""
                + text
                + "\"}"
                |> PresentationRequest.ofJson

            Expect.equal
                (withCompare " DaysBefore:7 " |> Result.map _.CompareTo)
                (Ok(Some(PresentationCompareTo.DaysBefore 7)))
                "case and space are ignored"

            for bad in
                [
                    "daysBefore:0"
                    "daysBefore:3661"
                    "daysBefore:"
                    "daysBefore:-7"
                    "daysBefore:1y"
                ] do
                match withCompare bad with
                | Error(PresentationRequestError.InvalidField("compareTo", _)) -> ()
                | other -> failtestf "'%s' should be refused naming compareTo, got %A" bad other

            match withCompare "daysBefore:3661" with
            | Error e -> Expect.stringContains (PresentationRequestError.describe e) "3660" "the bound is named"
            | Ok _ -> failtest "an offset past the bound is refused"

            Expect.equal
                (PresentationRequest.validate {
                    yearOnYear with
                        Kind = PresentationKind.Trend
                })
                (Error(PresentationRequestError.InvalidField("compareTo", "a trend compares to nothing")))
                "a trend still compares to nothing"
        }

        test "the comparison day is a second read of the metric over that day alone" {
            let queries = PresentationRequest.toQueries 2000 yearOnYear
            Expect.equal (queries |> List.map _.Metric) [ "revenue"; "revenue" ] "the period's read, then the day's"
            let second = List.item 1 queries
            Expect.equal (second.PeriodFrom, second.PeriodTo) (lastYear, lastYear.AddDays 1.0) "the one day"
            Expect.equal (PresentationRequest.comparisonDay yearOnYear) (Some lastYear) "364 days before"

            Expect.equal
                (PresentationRequest.toQueries 2000 (request PresentationKind.Comparison [ "revenue" ] 3)
                 |> List.length)
                1
                "the delivery before needs no second read"
        }

        test "a 364-day comparison draws the same weekday last year, a withheld point absent and counted" {
            let offset = lastYearRevenue [ "north", Some 90m, false; "south", Some 280m, true ]

            let block =
                built yearOnYear [ SeriesAnswer.Answered revenue; SeriesAnswer.Answered offset ]

            let chart = chartOf block.Node |> Option.get
            Expect.equal chart.YFields [ "2025-10-04"; "2026-10-03" ] "this delivery against last year's"
            let rows = rowsOf chart
            Expect.equal (rows |> List.map (fun r -> unbox<string> r.["subject"])) [ "north" ] "south is not a row"
            Expect.equal (unbox<float> rows.Head.["2025-10-04"]) 90.0 "last year's published number"

            Expect.isFalse
                (rows |> List.exists (fun r -> r |> Map.exists (fun _ v -> v = box 0.0)))
                "nothing is drawn as zero"

            Expect.isTrue (notesContain block "south is not drawn: 2025-10-04 withheld") "south is named, with why"

            Expect.isTrue
                (notesContain block "1 point(s) of revenue on 2025-10-04 are withheld from you (small-cells: 1).")
                "the comparison day's withheld point is counted"

            Expect.equal
                (chart.Title |> Option.map literal)
                (Some "trade.site: revenue, 2026-10-03 against 2025-10-04, 364 days before")
                "the title says what it is drawn against"

            Expect.equal
                block.Provenance.Withheld
                [ { PolicyRef = "small-cells"; Count = 2 } ]
                "both reads' withheld points, by policy"

            Expect.isTrue
                (block.Provenance.FactIds |> List.contains "fact-south-last-year")
                "the withheld point's id is read, never its value"

            Expect.isEmpty (Presentation.findings block.Node) "the node passes the pre-emit validator"
        }

        test "a stored page and a built block draw the same offset rows" {
            let answers = [
                SeriesAnswer.Answered revenue
                SeriesAnswer.Answered(lastYearRevenue [ "north", Some 90m, false; "south", Some 280m, true ])
            ]

            let block = built yearOnYear answers

            match Presentation.data yearOnYear answers with
            | Ok data ->
                let chart = chartOf block.Node |> Option.get

                match chart.Source, data.Table with
                | Binding.Transform(TransformSource.Data(Embedded table), [], _), Some drawn ->
                    Expect.equal drawn table "the same table"
                | other -> failtestf "expected an embedded table and a data table, got %A" other

                Expect.equal data.Notes block.Notes "the same notes"
                Expect.equal data.Provenance block.Provenance "the same provenance"
            | Error defect -> failtestf "the data step refused: %s" (PresentationDefect.describe defect)
        }

        test "a missing comparison delivery is named, never drawn as zero" {
            let block =
                built yearOnYear [ SeriesAnswer.Answered revenue; SeriesAnswer.Answered(lastYearRevenue []) ]

            Expect.isNone (chartOf block.Node) "no chart"
            Expect.isTrue (notesContain block "No delivery on 2025-10-04, 364 days before 2026-10-03.") "named"

            let refused =
                built yearOnYear [
                    SeriesAnswer.Answered revenue
                    SeriesAnswer.Refused("revenue", "over the point cap")
                ]

            Expect.isNone (chartOf refused.Node) "no chart"
            Expect.isTrue (notesContain refused "could not be read") "the unread delivery is named"

            Expect.equal
                (callouts refused.Node |> List.map (fun c -> c.Heading |> Option.map literal))
                [ Some "The fact series read refused revenue on 2025-10-04" ]
                "the refusal is a callout naming the day"
        }

        test "an offset comparison missing its second answer is a mismatch, not a drawing" {
            match Presentation.build<unit> yearOnYear [ SeriesAnswer.Answered revenue ] with
            | Error(PresentationDefect.AnswersMismatch reason) -> Expect.stringContains reason "comparison day" "named"
            | other -> failtestf "expected a mismatch, got %A" other
        }
    ]

/// The three days ending on the reader's delivery, not yet anchored.
let private following (kind: PresentationKind) : PresentationRequest = {
    request kind [ "revenue" ] 3 with
        Period = PresentationPeriod.EndingAtDelivery 3
}

let private relativeTests =
    testList "a period that follows the reader's delivery" [
        test "it has one canonical text, round-trips, and every fixed period's text is unchanged" {
            let json = PresentationRequest.toJson (following PresentationKind.Trend)

            Expect.equal
                json
                """{"kind":"trend","tableId":"trade.site","metrics":["revenue"],"period":{"anchor":"delivery","rangeDays":3}}"""
                "the golden text"

            Expect.equal (PresentationRequest.ofJson json) (Ok(following PresentationKind.Trend)) "round-trips"

            Expect.equal
                (PresentationRequest.toJson (request PresentationKind.Trend [ "revenue" ] 3))
                """{"kind":"trend","tableId":"trade.site","metrics":["revenue"],"period":{"day":"2026-10-03","rangeDays":3}}"""
                "a fixed Ending is written as it always was"

            let withPeriod (period: string) =
                "{\"kind\":\"trend\",\"tableId\":\"t\",\"metrics\":[\"a\"],\"period\":"
                + period
                + "}"
                |> PresentationRequest.ofJson
                |> Result.map _.Period

            Expect.equal
                (withPeriod """{"anchor":"delivery"}""")
                (Ok(PresentationPeriod.EndingAtDelivery 1))
                "the range defaults to one day"

            Expect.equal
                (withPeriod """{"day":"2026-10-03","rangeDays":28}""")
                (Ok(PresentationPeriod.Ending(day 3, 28)))
                "a stored Ending is fixed, as it says"

            for bad, field in
                [
                    """{"anchor":"delivery","day":"2026-10-03"}""", "period"
                    """{"anchor":"delivery","from":"2026-10-01","to":"2026-10-03"}""", "period"
                    """{"anchor":"today","rangeDays":3}""", "period.anchor"
                    """{"anchor":"delivery","rangeDays":"28"}""", "period.rangeDays"
                ] do
                match withPeriod bad with
                | Error(PresentationRequestError.InvalidField(f, _)) when f = field -> ()
                | other -> failtestf "%s should be refused naming '%s', got %A" bad field other

            match withPeriod """{"anchor":"delivery","rangeDays":0}""" with
            | Error(PresentationRequestError.InvalidField("period", reason)) ->
                Expect.stringContains reason "at least 1" "a range of at least one day"
            | other -> failtestf "a zero range is refused, got %A" other
        }

        test "anchoring makes it the fixed period ending on the delivery; a fixed period keeps its days" {
            let delivery = DateTime(2026, 10, 3, 17, 30, 0, DateTimeKind.Utc)

            Expect.equal
                (PresentationRequest.atDelivery delivery (following PresentationKind.Trend))
                (request PresentationKind.Trend [ "revenue" ] 3)
                "the delivery's UTC day ends the range"

            let fixedEnding = request PresentationKind.Trend [ "revenue" ] 2

            let between = {
                fixedEnding with
                    Period = PresentationPeriod.Between(day 1, day 3)
            }

            Expect.equal (PresentationRequest.atDelivery delivery fixedEnding) fixedEnding "an Ending stays on its day"
            Expect.equal (PresentationRequest.atDelivery delivery between) between "a range stays as it is"
            Expect.isTrue (PresentationRequest.followsDelivery (following PresentationKind.Trend)) "it follows"
            Expect.isFalse (PresentationRequest.followsDelivery fixedEnding) "a fixed one does not"
        }

        test "unanchored it reads nothing and is never drawn; anchored it draws the resolved days" {
            let relative = following PresentationKind.Trend

            Expect.isEmpty (PresentationRequest.toQueries 2000 relative) "no read at a guessed day"

            Expect.isEmpty
                (PresentationRequest.toQueries 2000 {
                    following PresentationKind.Comparison with
                        CompareTo = Some(PresentationCompareTo.DaysBefore 7)
                })
                "nor a comparison day"

            Expect.equal (PresentationRequest.periodText relative) "P3D/delivery" "its canonical period"

            match Presentation.build<unit> relative [ SeriesAnswer.Answered revenue ] with
            | Error(PresentationDefect.Request(PresentationRequestError.InvalidField("period", reason))) ->
                Expect.stringContains reason "delivery" "named as unanchored"
            | other -> failtestf "an unanchored period is refused, got %A" other

            let anchored = PresentationRequest.atDelivery (day 3) relative
            let fixedOne = request PresentationKind.Trend [ "revenue" ] 3
            let drawn = built anchored [ SeriesAnswer.Answered revenue ]
            let expected = built fixedOne [ SeriesAnswer.Answered revenue ]

            Expect.equal
                (Fuaran.UI.Generated.encodeNode drawn.Node)
                (Fuaran.UI.Generated.encodeNode expected.Node)
                "the same node as the fixed request"

            Expect.equal drawn.Notes expected.Notes "the same gap, named the same way"
            Expect.equal drawn.Provenance.Period "2026-10-01/2026-10-04" "the resolved days are recorded"
        }
    ]

/// A request naming a view: the codec carries it, a request without one is
/// the bytes it always was, and a malformed view is refused by name.
let private viewSourceTests =
    let roundTrip (json: string) =
        match PresentationRequest.ofJson json with
        | Ok r -> PresentationRequest.toJson r
        | Error e -> failtestf "%s was refused: %s" json (PresentationRequestError.describe e)

    testList "a request names a view" [
        test "a request with no view encodes and decodes byte for byte as before" {
            for json in
                [
                    """{"kind":"trend","tableId":"trade.site","metrics":["revenue"],"period":{"day":"2026-10-02","rangeDays":3}}"""
                    """{"kind":"comparison","tableId":"trade.channel","metrics":["orders"],"subjectPrefix":["uk","web"],"subjectLevel":"channel","period":{"from":"2026-10-01","to":"2026-10-15"},"compareTo":"daysBefore:7","title":"Orders","annotations":[{"on":"2026-10-04","label":"Promotion starts"}]}"""
                    """{"kind":"table","tableId":"t","metrics":["a","b"],"period":{"anchor":"delivery","rangeDays":2}}"""
                ] do
                Expect.equal (roundTrip json) json "the same bytes"
        }

        test "a view and its typed arguments round-trip" {
            let json =
                """{"kind":"trend","tableId":"trade.site","metrics":["revenue"],"period":{"day":"2026-10-02","rangeDays":3},"view":{"id":"trade_revenue","arguments":{"flag":true,"min":0,"rate":2.0,"region":"north","share":0.25}}}"""

            Expect.equal (roundTrip json) json "the view survives the round trip, every argument typed as written"
        }

        test "every series read names the view" {
            let json =
                """{"kind":"table","tableId":"trade.site","metrics":["revenue","margin"],"period":{"day":"2026-10-02"},"view":{"id":"trade_net","arguments":{"min":0}}}"""

            match PresentationRequest.ofJson json with
            | Error e -> failtestf "refused: %s" (PresentationRequestError.describe e)
            | Ok r ->
                let views =
                    PresentationRequest.toQueries 10 r
                    |> List.map (fun q -> q.View |> Option.map (fun v -> v.ViewId, Map.toList v.Arguments))

                Expect.equal
                    views
                    [
                        Some("trade_net", [ "min", FactViewArgument.Integer 0 ])
                        Some("trade_net", [ "min", FactViewArgument.Integer 0 ])
                    ]
                    "each read carries the view and its arguments"
        }

        test "a malformed view is refused naming its field" {
            let field json =
                match PresentationRequest.ofJson json with
                | Error(PresentationRequestError.InvalidField(f, _)) -> f
                | Error(PresentationRequestError.MissingField f) -> f
                | other -> failtestf "expected a named refusal for %s, got %A" json other

            let at (view: string) =
                sprintf
                    """{"kind":"trend","tableId":"t","metrics":["a"],"period":{"day":"2026-10-02"},"view":%s}"""
                    view

            Expect.equal (field (at "\"trade_revenue\"")) "view" "a view is an object"
            Expect.equal (field (at "{}")) "view.id" "a view names its id"
            Expect.equal (field (at """{"id":"  "}""")) "view.id" "a blank id is missing"
            Expect.equal (field (at """{"id":"v","arguments":[1]}""")) "view.arguments" "arguments are an object"

            Expect.equal
                (field (at """{"id":"v","arguments":{"min":[0]}}"""))
                "view.arguments.min"
                "an argument is a scalar"

            Expect.equal
                (field
                    """{"kind":"trend","tableId":"t","metrics":["a"],"subjectLevel":"site","period":{"day":"2026-10-02"},"view":{"id":"v"}}""")
                "subjectLevel"
                "a view decides its own rows"
        }
    ]

/// Each chart kind the builders emit, fixed as the wire tree it encodes to. A
/// raise of the Fuaran-UI pin that changes what any of these charts draws (a new
/// chart member taking a value other than the one that reproduces today's
/// picture, or a changed encoding) turns one of these red.
let private chartPinTests =
    let pinned (name: string) (expected: string) (block: PresentationBlock<unit>) =
        Expect.isSome (chartOf block.Node) (sprintf "the %s block draws a chart" name)
        Expect.equal (Fuaran.UI.Generated.encodeNode block.Node) expected (sprintf "the %s tree, byte for byte" name)

    testList "each chart kind's tree is fixed" [
        test "a trend is a line chart over the published days" {
            built (request PresentationKind.Trend [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]
            |> pinned
                "trend"
                """{"id":"trend-trade-site-revenue","kind":{"$type":"Box","children":[{"accessibility":{"liveRegion":"polite","role":"region"},"id":"trend-trade-site-revenue-chart","kind":{"$type":"Chart","annotations":[{"$type":"EventMarker","at":{"$type":"Date","iso":"2026-10-02"},"label":"not drawn"}],"kind":"Line","source":{"$type":"Transform","pipeline":[],"source":{"columns":{"day":{"validity":[true,true],"values":["2026-10-01","2026-10-03"]},"north":{"validity":[true,true],"values":[100,120]},"south":{"validity":[true,true],"values":[300,330]}},"schema":[{"name":"day","type":"date"},{"name":"north","type":"float"},{"name":"south","type":"float"}]}},"title":"trade.site: revenue","xField":"day","xScale":"Temporal","yFields":["north","south"],"yTitle":"revenue"}},{"id":"trend-trade-site-revenue-notes","kind":{"$type":"List","items":["1 point(s) of revenue are withheld from you (small-cells: 1).","2026-10-02 is not drawn: south on 2026-10-02: withheld from you by the disclosure gate."]}}],"layout":{"$type":"Flex","direction":"Vertical"}}}"""
        }

        test "a breakdown is a bar chart, largest first" {
            built (request PresentationKind.Breakdown [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]
            |> pinned
                "breakdown"
                """{"id":"breakdown-trade-site-revenue","kind":{"$type":"Box","children":[{"accessibility":{"liveRegion":"polite","role":"region"},"id":"breakdown-trade-site-revenue-chart","kind":{"$type":"Chart","kind":"Bar","source":{"$type":"Transform","pipeline":[],"source":{"columns":{"revenue":{"validity":[true,true],"values":[330,120]},"subject":{"validity":[true,true],"values":["south","north"]}},"schema":[{"name":"subject","type":"string"},{"name":"revenue","type":"float"}]}},"title":"trade.site: revenue, 2026-10-03","xField":"subject","yFields":["revenue"],"yTitle":"revenue"}},{"id":"breakdown-trade-site-revenue-notes","kind":{"$type":"List","items":["1 point(s) of revenue are withheld from you (small-cells: 1)."]}}],"layout":{"$type":"Flex","direction":"Vertical"}}}"""
        }

        test "a comparison is a bar chart of this delivery against the one before" {
            built (request PresentationKind.Comparison [ "revenue" ] 3) [ SeriesAnswer.Answered revenue ]
            |> pinned
                "comparison"
                """{"id":"comparison-trade-site-revenue","kind":{"$type":"Box","children":[{"accessibility":{"liveRegion":"polite","role":"region"},"id":"comparison-trade-site-revenue-chart","kind":{"$type":"Chart","kind":"Bar","source":{"$type":"Transform","pipeline":[],"source":{"columns":{"2026-10-02":{"validity":[true],"values":[110]},"2026-10-03":{"validity":[true],"values":[120]},"subject":{"validity":[true],"values":["north"]}},"schema":[{"name":"subject","type":"string"},{"name":"2026-10-02","type":"float"},{"name":"2026-10-03","type":"float"}]}},"title":"trade.site: revenue, 2026-10-03 against the delivery before","xField":"subject","yFields":["2026-10-02","2026-10-03"],"yTitle":"revenue"}},{"id":"comparison-trade-site-revenue-notes","kind":{"$type":"List","items":["1 point(s) of revenue are withheld from you (small-cells: 1).","south is not drawn: 2026-10-02 withheld from you by the disclosure gate."]}}],"layout":{"$type":"Flex","direction":"Vertical"}}}"""
        }
    ]

[<Tests>]
let tests =
    testList "Phase 1129 — fact presentation builders" [
        codecTests
        viewSourceTests
        builderTests
        validationTests
        provenanceTests
        offsetTests
        relativeTests
        chartPinTests
    ]