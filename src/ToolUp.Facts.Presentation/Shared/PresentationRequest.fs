// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts.Presentation

open System
open ToolUp.AI.Wire
open ToolUp.Remoting.Json
open ToolUp.Platform.AI
open ToolUp.Facts

// ─── The presentation request ──────────────────────────
//
// A block a reader sees — a chart or a table of facts — is built from a
// REQUEST and a gated read, never from rows anyone wrote. The request names
// what to draw: the kind, the fact table, its metric(s), the subjects, the
// period and the labels. It carries no number, so a model that authors one
// cannot put a figure on the page: every number comes from the fact series
// read, under the disclosure gate the facts are published under.
//
// The JSON codec is the request's one wire shape — a tool argument, a stored
// block's provenance, a report's projection request. It refuses a malformed
// request BY NAME (the field it is missing, the kind it does not know), so the
// author repairs from the message alone.
//
// Compiled by both compilers: no reflection, no System.Text.Json, and dates
// are parsed and rendered by hand in their one canonical form, `yyyy-MM-dd`.

/// What a presentation request draws.
[<RequireQualifiedAccess>]
type PresentationKind =
    /// One line per subject over the days of the period.
    | Trend
    /// One bar per subject for one delivery, largest first.
    | Breakdown
    /// One delivery against the delivery before it, per subject.
    | Comparison
    /// Subjects by metrics for one delivery, one Fact node per cell.
    | Table

/// The period a request covers. Every period is whole UTC days.
[<RequireQualifiedAccess>]
type PresentationPeriod =
    /// The `rangeDays` days ending on `day` (inclusive). A breakdown, a
    /// comparison and a table draw `day`; a trend draws the whole range.
    | Ending of day: DateTime * rangeDays: int
    /// The days from `from` (inclusive) to `until` (exclusive). A breakdown,
    /// a comparison and a table draw the last day of the range.
    | Between of from: DateTime * until: DateTime
    /// The `rangeDays` days ending on the delivery the reader chose
    /// (inclusive): a stored page's period that follows its reader. It names
    /// no day until it is anchored on one (`PresentationRequest.atDelivery`),
    /// which the page request resolver does with the caller's chosen
    /// delivery before it reads; anchored, it is `Ending(delivery, rangeDays)`.
    | EndingAtDelivery of rangeDays: int

/// What a comparison draws its delivery against.
[<RequireQualifiedAccess>]
type PresentationCompareTo =
    /// The latest earlier day the series holds any fact for.
    | PreviousDelivery
    /// The delivery `days` days before the drawn one: 7 is the same day last
    /// week, 364 the same weekday last year. Positive, and at most
    /// `PresentationCompareTo.MaxDaysBefore`.
    | DaysBefore of days: int

/// A comparison baseline's canonical text.
[<RequireQualifiedAccess>]
module PresentationCompareTo =
    /// The largest day offset a comparison may draw against: ten years.
    [<Literal>]
    let MaxDaysBefore = 3660

    /// The prefix of an offset baseline's canonical text, `daysBefore:<days>`.
    [<Literal>]
    let DaysBeforePrefix = "daysBefore:"

    /// The baseline's canonical text: `previousDelivery`, or
    /// `daysBefore:<days>` for an offset.
    let text (compareTo: PresentationCompareTo) : string =
        match compareTo with
        | PresentationCompareTo.PreviousDelivery -> "previousDelivery"
        | PresentationCompareTo.DaysBefore days -> DaysBeforePrefix + string days

    /// The baseline `s` names (case and surrounding space ignored), or `None`
    /// when it names none. The offset's bound is the validator's to hold, so
    /// an offset out of range parses and is refused by name.
    let tryParse (s: string) : PresentationCompareTo option =
        let t = s.Trim().ToLowerInvariant()
        let prefix = DaysBeforePrefix.ToLowerInvariant()

        if t = "previousdelivery" then
            Some PresentationCompareTo.PreviousDelivery
        elif t.StartsWith prefix then
            let digits = t.Substring prefix.Length

            if
                digits.Length > 0
                && digits.Length <= 9
                && digits |> Seq.forall (fun c -> c >= '0' && c <= '9')
            then
                Some(PresentationCompareTo.DaysBefore(int digits))
            else
                None
        else
            None

/// A labelled day the author marks: an event marker on a trend's axis, and a
/// note beside any other kind. A label is text, never a number to plot.
type PresentationAnnotation = {
    /// The day marked.
    On: DateTime
    /// What the mark says.
    Label: string
}

/// What a block draws — the whole of what a model may author for it.
type PresentationRequest = {
    /// What to draw.
    Kind: PresentationKind
    /// The fact table to read.
    TableId: string
    /// The metric columns to read. A trend, a breakdown and a comparison draw
    /// exactly one; a table draws one column per metric.
    Metrics: string list
    /// Subject path prefix (member ids from the hierarchy root). Empty admits
    /// every subject of the table.
    SubjectPrefix: string list
    /// The hierarchy level the subjects sit at. `None` is the table's
    /// declared level.
    SubjectLevel: string option
    /// The period covered.
    Period: PresentationPeriod
    /// What a comparison draws against. `None` on any other kind; a
    /// comparison with `None` compares to the previous delivery.
    CompareTo: PresentationCompareTo option
    /// The block's title. `None` derives one from the table and metric.
    Title: string option
    /// Days the author marks.
    Annotations: PresentationAnnotation list
    /// The registered view the series read in place of the table's metric
    /// columns: its id and its typed arguments. `TableId` is then the view's
    /// own table and each metric one of the view's result columns, and the
    /// read refuses an unknown view, an argument the view does not take and a
    /// column it does not answer, by name, before it reads anything. `None`
    /// reads the table, and is absent from the wire.
    View: FactSeriesViewSource option
}

/// Why a presentation request was refused. Each case names what to repair.
[<RequireQualifiedAccess>]
type PresentationRequestError =
    /// The text is not JSON, or not a JSON object.
    | NotAnObject
    /// A required field is absent (or null).
    | MissingField of field: string
    /// The `kind` names no presentation kind.
    | UnknownKind of kind: string
    /// A field is present and malformed.
    | InvalidField of field: string * reason: string

/// Reading a refusal.
[<RequireQualifiedAccess>]
module PresentationRequestError =
    /// The refusal as one sentence naming what to repair.
    let describe (error: PresentationRequestError) : string =
        match error with
        | PresentationRequestError.NotAnObject -> "the presentation request is not a JSON object"
        | PresentationRequestError.MissingField field -> sprintf "the presentation request has no '%s'" field
        | PresentationRequestError.UnknownKind kind ->
            sprintf
                "the presentation request's kind '%s' is not one of 'trend', 'breakdown', 'comparison', 'table'"
                kind
        | PresentationRequestError.InvalidField(field, reason) ->
            sprintf "the presentation request's '%s' is invalid: %s" field reason

/// Days in the one canonical form, `yyyy-MM-dd`, parsed and rendered by hand
/// so both compilers agree byte for byte.
[<RequireQualifiedAccess>]
module PresentationDay =
    /// The UTC midnight starting the day `d` falls on.
    let ofDateTime (d: DateTime) : DateTime =
        DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Utc)

    /// `yyyy-MM-dd`.
    let iso (d: DateTime) : string =
        sprintf "%04d-%02d-%02d" d.Year d.Month d.Day

    /// The UTC day `yyyy-MM-dd` names, or `None` when the text is not a
    /// calendar day in that form.
    let tryParse (s: string) : DateTime option =
        let digitsAt (start: int) (count: int) : int option =
            let mutable value = 0
            let mutable ok = true

            for i in start .. start + count - 1 do
                let c = s.[i]

                if c >= '0' && c <= '9' then
                    value <- value * 10 + int c - int '0'
                else
                    ok <- false

            if ok then Some value else None

        if isNull s || s.Length <> 10 || s.[4] <> '-' || s.[7] <> '-' then
            None
        else
            match digitsAt 0 4, digitsAt 5 2, digitsAt 8 2 with
            | Some y, Some m, Some d when y >= 1 && m >= 1 && m <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m) ->
                Some(DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc))
            | _ -> None

/// The presentation request: its vocabulary, its checks, its read and its
/// JSON codec.
[<RequireQualifiedAccess>]
module PresentationRequest =

    /// A kind's name in the request vocabulary — the `kind` the JSON carries
    /// and the `Kind` a block's provenance records. The table kind is
    /// `BlockProvenance.TableKind`, so a table block exports as a table.
    let kindName (kind: PresentationKind) : string =
        match kind with
        | PresentationKind.Trend -> "trend"
        | PresentationKind.Breakdown -> "breakdown"
        | PresentationKind.Comparison -> "comparison"
        | PresentationKind.Table -> BlockProvenance.TableKind

    /// The kind a name denotes (compared without case).
    let tryKind (name: string) : PresentationKind option =
        match (if isNull name then "" else name.Trim().ToLowerInvariant()) with
        | "trend" -> Some PresentationKind.Trend
        | "breakdown" -> Some PresentationKind.Breakdown
        | "comparison" -> Some PresentationKind.Comparison
        | "table" -> Some PresentationKind.Table
        | _ -> None

    /// The wire value of a period that follows the reader's delivery: its
    /// `anchor` member, `{"anchor":"delivery","rangeDays":<days>}`.
    [<Literal>]
    let DeliveryAnchor = "delivery"

    /// True when the request's period follows the reader's delivery and is
    /// not yet anchored on one.
    let followsDelivery (request: PresentationRequest) : bool =
        match request.Period with
        | PresentationPeriod.EndingAtDelivery _ -> true
        | PresentationPeriod.Ending _
        | PresentationPeriod.Between _ -> false

    /// The request with a period that follows the reader's delivery anchored
    /// on `delivery` (its UTC day): `Ending(delivery, rangeDays)`. A request
    /// whose period names its own days is returned as it is, so a stored
    /// `Ending` stays on its day.
    let atDelivery (delivery: DateTime) (request: PresentationRequest) : PresentationRequest =
        match request.Period with
        | PresentationPeriod.EndingAtDelivery rangeDays -> {
            request with
                Period = PresentationPeriod.Ending(PresentationDay.ofDateTime delivery, rangeDays)
          }
        | PresentationPeriod.Ending _
        | PresentationPeriod.Between _ -> request

    /// The half-open day range `[from, until)` the request reads. A period
    /// that follows the reader's delivery names no day until it is anchored
    /// (`atDelivery`): its range is empty, at `DateTime.MinValue`, and it
    /// reads nothing.
    let range (request: PresentationRequest) : DateTime * DateTime =
        match request.Period with
        | PresentationPeriod.Ending(day, rangeDays) ->
            let last = PresentationDay.ofDateTime day
            last.AddDays(float (1 - max 1 rangeDays)), last.AddDays 1.0
        | PresentationPeriod.Between(from, until) -> PresentationDay.ofDateTime from, PresentationDay.ofDateTime until
        | PresentationPeriod.EndingAtDelivery _ -> DateTime.MinValue, DateTime.MinValue

    /// The one delivery a breakdown, a comparison or a table draws: the last
    /// day of the range; `DateTime.MinValue` for a period not yet anchored.
    let delivery (request: PresentationRequest) : DateTime =
        if followsDelivery request then
            DateTime.MinValue
        else
            (snd (range request)).AddDays -1.0

    /// The period in its canonical rendering: the half-open range as an
    /// ISO 8601 interval, `yyyy-MM-dd/yyyy-MM-dd` (the end exclusive); for a
    /// period not yet anchored, its duration ending on the reader's delivery,
    /// `P<days>D/delivery`.
    let periodText (request: PresentationRequest) : string =
        match request.Period with
        | PresentationPeriod.EndingAtDelivery rangeDays -> sprintf "P%dD/%s" rangeDays DeliveryAnchor
        | PresentationPeriod.Ending _
        | PresentationPeriod.Between _ ->
            let from, until = range request
            PresentationDay.iso from + "/" + PresentationDay.iso until

    /// The block's title: the request's own, or one derived from the table and
    /// the metrics.
    let title (request: PresentationRequest) : string =
        match request.Title with
        | Some t when not (String.IsNullOrWhiteSpace t) -> t
        | _ ->
            sprintf
                "%s: %s"
                (match request.View with
                 | Some view -> view.ViewId
                 | None -> request.TableId)
                (String.concat ", " request.Metrics)

    let private blank (s: string) = String.IsNullOrWhiteSpace s

    /// The request when it is well formed, or the first refusal naming what
    /// to repair. The codec runs this on every decode, and every builder runs
    /// it before drawing, so a request built in code is held to the same
    /// rules as one read from JSON.
    let validate (request: PresentationRequest) : Result<PresentationRequest, PresentationRequestError> =
        let invalid field reason =
            Error(PresentationRequestError.InvalidField(field, reason))

        if blank request.TableId then
            Error(PresentationRequestError.MissingField "tableId")
        elif List.isEmpty request.Metrics then
            Error(PresentationRequestError.MissingField "metrics")
        elif request.Metrics |> List.exists blank then
            invalid "metrics" "a metric name is blank"
        elif List.length (List.distinct request.Metrics) <> List.length request.Metrics then
            invalid "metrics" "a metric is named twice"
        elif request.Kind <> PresentationKind.Table && List.length request.Metrics <> 1 then
            invalid
                "metrics"
                (sprintf
                    "a %s draws exactly one metric, and %d were named"
                    (kindName request.Kind)
                    (List.length request.Metrics))
        elif request.SubjectPrefix |> List.exists blank then
            invalid "subjectPrefix" "a member id is blank"
        elif request.SubjectLevel |> Option.exists blank then
            invalid "subjectLevel" "the level is blank"
        elif request.CompareTo.IsSome && request.Kind <> PresentationKind.Comparison then
            invalid "compareTo" (sprintf "a %s compares to nothing" (kindName request.Kind))
        elif
            (match request.CompareTo with
             | Some(PresentationCompareTo.DaysBefore days) -> days < 1 || days > PresentationCompareTo.MaxDaysBefore
             | _ -> false)
        then
            let days =
                match request.CompareTo with
                | Some(PresentationCompareTo.DaysBefore days) -> days
                | _ -> 0

            invalid
                "compareTo"
                (sprintf "the offset is %d days; it must be from 1 to %d" days PresentationCompareTo.MaxDaysBefore)
        elif request.Annotations |> List.exists (fun a -> blank a.Label) then
            invalid "annotations" "an annotation's label is blank"
        elif request.View |> Option.exists (fun v -> blank v.ViewId) then
            Error(PresentationRequestError.MissingField "view.id")
        elif
            request.View
            |> Option.exists (fun v -> v.Arguments |> Map.exists (fun name _ -> blank name))
        then
            invalid "view.arguments" "a parameter name is blank"
        elif request.View.IsSome && request.SubjectLevel.IsSome then
            invalid "subjectLevel" "a view decides its own rows, so a request over one takes no subject level"
        else
            match request.Period with
            | PresentationPeriod.Ending(_, rangeDays)
            | PresentationPeriod.EndingAtDelivery rangeDays when rangeDays < 1 ->
                invalid "period" (sprintf "rangeDays is %d; it must be at least 1" rangeDays)
            | PresentationPeriod.Between(from, until) when
                PresentationDay.ofDateTime until <= PresentationDay.ofDateTime from
                ->
                invalid
                    "period"
                    (sprintf "'to' (%s) is not after 'from' (%s)" (PresentationDay.iso until) (PresentationDay.iso from))
            | _ -> Ok request

    /// The day a comparison with a day offset draws against: the delivery
    /// `days` before the drawn one. `None` for any other request, and for one
    /// whose period is not yet anchored on a delivery.
    let comparisonDay (request: PresentationRequest) : DateTime option =
        match request.Kind, request.CompareTo with
        | PresentationKind.Comparison, Some(PresentationCompareTo.DaysBefore days) when not (followsDelivery request) ->
            Some((delivery request).AddDays(float -days))
        | _ -> None

    /// The series reads the request asks for, at `maxPoints` (clamped by the
    /// read itself), its metrics read together: one read of them all over the
    /// period, in the order the request names them (one more for each
    /// `FactBrowseApi.MaxSeriesColumns` of them); then, for a comparison with
    /// a day offset, a second read of its one metric over the comparison day
    /// alone, so the comparison delivery is read under the same gate however
    /// far outside the period it lies. The builders take the answers in this
    /// order, one per metric of each read. A request whose period is not yet
    /// anchored on a delivery asks for no read. A request over a view names it
    /// on every read.
    let toColumnQueries (maxPoints: int) (request: PresentationRequest) : FactSeriesColumnsQuery list =
        let from, until = range request

        let query (metrics: string list) (from: DateTime) (until: DateTime) : FactSeriesColumnsQuery = {
            TableId = request.TableId
            Metrics = metrics
            SubjectPrefix = request.SubjectPrefix
            SubjectLevel = request.SubjectLevel
            PeriodFrom = from
            PeriodTo = until
            MaxPoints = maxPoints
            View = request.View
            Grain = None
        }

        if followsDelivery request then
            []
        else
            [
                yield!
                    request.Metrics
                    |> List.chunkBySize FactBrowseApi.MaxSeriesColumns
                    |> List.map (fun metrics -> query metrics from until)
                match comparisonDay request, request.Metrics with
                | Some day, metric :: _ -> query [ metric ] day (day.AddDays 1.0)
                | _ -> ()
            ]

    /// The reads of `toColumnQueries` one metric at a time, in the same order:
    /// for a caller holding only the single-column read.
    let toQueries (maxPoints: int) (request: PresentationRequest) : FactSeriesQuery list =
        toColumnQueries maxPoints request
        |> List.collect (fun query ->
            query.Metrics
            |> List.map (fun metric -> FactSeriesColumnsQuery.single metric query))

    // ── The JSON codec ────────────────────────────────────────────────

    /// A view argument as JSON: a string, a whole number, a decimal number
    /// written with its point (so it reads back as a decimal), or true/false.
    let private argumentJson (value: FactViewArgument) : JsonValue =
        match value with
        | FactViewArgument.Text s -> jstr s
        | FactViewArgument.Integer n -> jint n
        | FactViewArgument.Decimal d ->
            match jdecimal d with
            | JsonValue.Number text when JsonValue.isIntegralToken text -> JsonValue.Number(text + ".0")
            | number -> number
        | FactViewArgument.Boolean b -> JsonValue.Bool b

    /// A view source as JSON: `{"id":<view>,"arguments":{<name>:<value>}}`,
    /// the arguments omitted when there are none.
    let private viewJson (view: FactSeriesViewSource) : JsonValue =
        jobj [
            "id", jstr view.ViewId
            if not view.Arguments.IsEmpty then
                "arguments", jobj (view.Arguments |> Map.toList |> List.map (fun (n, v) -> n, argumentJson v))
        ]

    /// The request as a JSON value. Absent options and empty lists are
    /// omitted, so the shape is the smallest that says the request.
    let toJsonValue (request: PresentationRequest) : JsonValue =
        let period =
            match request.Period with
            | PresentationPeriod.Ending(day, rangeDays) ->
                jobj [ "day", jstr (PresentationDay.iso day); "rangeDays", jint rangeDays ]
            | PresentationPeriod.Between(from, until) ->
                jobj [
                    "from", jstr (PresentationDay.iso from)
                    "to", jstr (PresentationDay.iso until)
                ]
            | PresentationPeriod.EndingAtDelivery rangeDays ->
                jobj [ "anchor", jstr DeliveryAnchor; "rangeDays", jint rangeDays ]

        jobj [
            "kind", jstr (kindName request.Kind)
            "tableId", jstr request.TableId
            "metrics", jarr (request.Metrics |> List.map jstr)
            if not (List.isEmpty request.SubjectPrefix) then
                "subjectPrefix", jarr (request.SubjectPrefix |> List.map jstr)
            match request.SubjectLevel with
            | Some level -> "subjectLevel", jstr level
            | None -> ()
            "period", period
            match request.CompareTo with
            | Some compareTo -> "compareTo", jstr (PresentationCompareTo.text compareTo)
            | None -> ()
            match request.Title with
            | Some t -> "title", jstr t
            | None -> ()
            if not (List.isEmpty request.Annotations) then
                "annotations",
                jarr (
                    request.Annotations
                    |> List.map (fun a -> jobj [ "on", jstr (PresentationDay.iso a.On); "label", jstr a.Label ])
                )
            match request.View with
            | Some view -> "view", viewJson view
            | None -> ()
        ]

    /// The request as compact JSON text.
    let toJson (request: PresentationRequest) : string =
        JsonHost.serialize (toJsonValue request)

    let private field (name: string) (v: JsonValue) : JsonValue option =
        match JsonValue.tryMember name v with
        | Some JsonValue.Null
        | None -> None
        | some -> some

    let private requiredString (name: string) (v: JsonValue) : Result<string, PresentationRequestError> =
        match field name v with
        | None -> Error(PresentationRequestError.MissingField name)
        | Some j ->
            match JsonValue.asString j with
            | Some s when not (String.IsNullOrWhiteSpace s) -> Ok s
            | Some _ -> Error(PresentationRequestError.MissingField name)
            | None -> Error(PresentationRequestError.InvalidField(name, "it is not a string"))

    let private optionalString (name: string) (v: JsonValue) : Result<string option, PresentationRequestError> =
        match field name v with
        | None -> Ok None
        | Some j ->
            match JsonValue.asString j with
            | Some s -> Ok(Some s)
            | None -> Error(PresentationRequestError.InvalidField(name, "it is not a string"))

    let private stringList (name: string) (v: JsonValue) : Result<string list, PresentationRequestError> =
        match field name v with
        | None -> Ok []
        | Some j ->
            match JsonValue.asArray j with
            | None -> Error(PresentationRequestError.InvalidField(name, "it is not an array"))
            | Some items ->
                let strings = items |> Array.choose JsonValue.asString

                if strings.Length = items.Length then
                    Ok(List.ofArray strings)
                else
                    Error(PresentationRequestError.InvalidField(name, "an item is not a string"))

    let private day (name: string) (j: JsonValue) : Result<DateTime, PresentationRequestError> =
        match JsonValue.asString j |> Option.bind PresentationDay.tryParse with
        | Some d -> Ok d
        | None -> Error(PresentationRequestError.InvalidField(name, "it is not a day written yyyy-MM-dd"))

    let private requiredDay (owner: string) (name: string) (v: JsonValue) =
        match field name v with
        | None -> Error(PresentationRequestError.MissingField(owner + "." + name))
        | Some j -> day (owner + "." + name) j

    let private period (v: JsonValue) : Result<PresentationPeriod, PresentationRequestError> =
        match field "period" v with
        | None -> Error(PresentationRequestError.MissingField "period")
        | Some p when (JsonValue.asObject p).IsNone ->
            Error(PresentationRequestError.InvalidField("period", "it is not an object"))
        | Some p ->
            let rangeDays () =
                match field "rangeDays" p with
                | None -> Ok 1
                | Some r ->
                    match JsonValue.asInt r with
                    | Some n -> Ok n
                    | None ->
                        Error(PresentationRequestError.InvalidField("period.rangeDays", "it is not a whole number"))

            match field "anchor" p, field "day" p, field "from" p with
            | Some _, Some _, _ ->
                Error(PresentationRequestError.InvalidField("period", "it names both 'anchor' and 'day'"))
            | Some _, None, Some _ ->
                Error(PresentationRequestError.InvalidField("period", "it names both 'anchor' and 'from'"))
            | Some a, None, None ->
                match JsonValue.asString a with
                | Some anchor when anchor = DeliveryAnchor ->
                    rangeDays () |> Result.map PresentationPeriod.EndingAtDelivery
                | _ ->
                    Error(
                        PresentationRequestError.InvalidField(
                            "period.anchor",
                            sprintf "it is not '%s', the one anchor a period may follow" DeliveryAnchor
                        )
                    )
            | None, Some _, Some _ ->
                Error(PresentationRequestError.InvalidField("period", "it names both 'day' and 'from'"))
            | None, Some _, None ->
                requiredDay "period" "day" p
                |> Result.bind (fun d -> rangeDays () |> Result.map (fun n -> PresentationPeriod.Ending(d, n)))
            | None, None, Some _ ->
                requiredDay "period" "from" p
                |> Result.bind (fun from ->
                    requiredDay "period" "to" p
                    |> Result.map (fun until -> PresentationPeriod.Between(from, until)))
            | None, None, None -> Error(PresentationRequestError.MissingField "period.day")

    let private compareTo (v: JsonValue) : Result<PresentationCompareTo option, PresentationRequestError> =
        optionalString "compareTo" v
        |> Result.bind (fun s ->
            match s with
            | None -> Ok None
            | Some text ->
                match PresentationCompareTo.tryParse text with
                | Some compareTo -> Ok(Some compareTo)
                | None ->
                    Error(
                        PresentationRequestError.InvalidField(
                            "compareTo",
                            sprintf "'%s' is not 'previousDelivery' or 'daysBefore:<days>'" text
                        )
                    ))

    let private annotations (v: JsonValue) : Result<PresentationAnnotation list, PresentationRequestError> =
        match field "annotations" v with
        | None -> Ok []
        | Some j ->
            match JsonValue.asArray j with
            | None -> Error(PresentationRequestError.InvalidField("annotations", "it is not an array"))
            | Some items ->
                let folder (acc: Result<PresentationAnnotation list, PresentationRequestError>) (item: JsonValue) =
                    acc
                    |> Result.bind (fun done' ->
                        requiredDay "annotations" "on" item
                        |> Result.bind (fun on ->
                            requiredString "label" item
                            |> Result.mapError (fun _ -> PresentationRequestError.MissingField "annotations.label")
                            |> Result.map (fun label -> { On = on; Label = label } :: done')))

                items |> Array.fold folder (Ok []) |> Result.map List.rev

    /// A view argument a JSON scalar says: a string is text, a number written
    /// whole (and in range) an integer, any other number a decimal, and
    /// true/false a boolean.
    let private argumentOf (name: string) (j: JsonValue) : Result<FactViewArgument, PresentationRequestError> =
        let invalid () =
            Error(
                PresentationRequestError.InvalidField(
                    "view.arguments." + name,
                    "it is not a string, a number, true or false"
                )
            )

        match j with
        | JsonValue.String s -> Ok(FactViewArgument.Text s)
        | JsonValue.Bool b -> Ok(FactViewArgument.Boolean b)
        | JsonValue.Number text ->
            match
                (if JsonValue.isIntegralToken text then
                     JsonValue.asInt j
                 else
                     None),
                JsonValue.asDecimal j
            with
            | Some n, _ -> Ok(FactViewArgument.Integer n)
            | None, Some d -> Ok(FactViewArgument.Decimal d)
            | None, None -> invalid ()
        | _ -> invalid ()

    let private view (v: JsonValue) : Result<FactSeriesViewSource option, PresentationRequestError> =
        match field "view" v with
        | None -> Ok None
        | Some j when (JsonValue.asObject j).IsNone ->
            Error(PresentationRequestError.InvalidField("view", "it is not an object"))
        | Some j ->
            requiredString "id" j
            |> Result.mapError (function
                | PresentationRequestError.MissingField _ -> PresentationRequestError.MissingField "view.id"
                | PresentationRequestError.InvalidField(_, reason) ->
                    PresentationRequestError.InvalidField("view.id", reason)
                | other -> other)
            |> Result.bind (fun id ->
                match field "arguments" j |> Option.map (fun a -> a, JsonValue.asObject a) with
                | None -> Ok(Some { ViewId = id; Arguments = Map.empty })
                | Some(_, None) ->
                    Error(PresentationRequestError.InvalidField("view.arguments", "it is not an object"))
                | Some(_, Some members) ->
                    members
                    |> Array.fold
                        (fun acc (name, value) ->
                            acc
                            |> Result.bind (fun (args: Map<string, FactViewArgument>) ->
                                if args.ContainsKey name then
                                    Error(
                                        PresentationRequestError.InvalidField(
                                            "view.arguments",
                                            sprintf "'%s' is named twice" name
                                        )
                                    )
                                else
                                    argumentOf name value |> Result.map (fun a -> Map.add name a args)))
                        (Ok Map.empty)
                    |> Result.map (fun args -> Some { ViewId = id; Arguments = args }))

    /// The request a JSON value says, or the refusal naming what to repair.
    let ofJsonValue (v: JsonValue) : Result<PresentationRequest, PresentationRequestError> =
        match JsonValue.asObject v with
        | None -> Error PresentationRequestError.NotAnObject
        | Some _ ->
            requiredString "kind" v
            |> Result.bind (fun k ->
                match tryKind k with
                | Some kind -> Ok kind
                | None -> Error(PresentationRequestError.UnknownKind k))
            |> Result.bind (fun kind ->
                requiredString "tableId" v
                |> Result.bind (fun tableId ->
                    stringList "metrics" v
                    |> Result.bind (fun metrics ->
                        stringList "subjectPrefix" v
                        |> Result.bind (fun prefix ->
                            optionalString "subjectLevel" v
                            |> Result.bind (fun level ->
                                period v
                                |> Result.bind (fun period ->
                                    compareTo v
                                    |> Result.bind (fun compare ->
                                        optionalString "title" v
                                        |> Result.bind (fun title ->
                                            annotations v
                                            |> Result.bind (fun annotations ->
                                                view v
                                                |> Result.map (fun source -> {
                                                    Kind = kind
                                                    TableId = tableId
                                                    Metrics = metrics
                                                    SubjectPrefix = prefix
                                                    SubjectLevel = level
                                                    Period = period
                                                    CompareTo = compare
                                                    Title = title
                                                    Annotations = annotations
                                                    View = source
                                                }))))))))))
            |> Result.bind validate

    /// The request JSON text says, or the refusal naming what to repair.
    let ofJson (json: string) : Result<PresentationRequest, PresentationRequestError> =
        match
            (if String.IsNullOrWhiteSpace json then
                 None
             else
                 JsonHost.parse json)
        with
        | Some v -> ofJsonValue v
        | None -> Error PresentationRequestError.NotAnObject

/// A presentation request drawn as the narrative elements a grounded
/// narrative publishes: a `Table` whose every value cell is a `Metric` span
/// citing the Fact it states, so the narrative grounding gate checks each
/// number as it checks the model's own citations. A chart is not drawn here:
/// the gate checks a chart component's references with no stated value, so
/// a drawn figure goes where its value is checked, in a table cell.
///
/// A row's first cell and each column header are key positions to the gate:
/// a day is a key there, and so is a subject's label naming the subject of
/// the Facts its row or column cites. A trend is therefore drawn as a table
/// with a row per day and a column per subject.
///
/// The builders' rule holds: a gap is never drawn as a number. A point the
/// read withheld, or one with no single number, leaves its cell empty and
/// is named, with its reason, in a note after the table. The note names a
/// subject and a metric, never a day, a count or a value. It is prose to the
/// gate, so a subject whose name holds a number is said to be one, not named.
///
/// What the gate would refuse is refused here first, by name and before
/// any read: annotations, which would be notes, and a date in a note is a
/// figure. A metric whose NAME carries a digit is drawn, and the gate
/// refuses the table — the grounded run then refuses that request on its
/// audit row; it is never published with the figure unchecked.
[<RequireQualifiedAccess>]
module PresentationNarrative =
    open ToolUp.Platform.Narrative

    let private dayOf = PresentationDay.ofDateTime

    let private pointsOn (day: DateTime) (series: FactSeries) : FactSeriesPoint list =
        series.Points |> List.filter (fun p -> dayOf p.PeriodFrom = day)

    /// A display label per subject: its own member where that is unique,
    /// its readable path where two subjects share a member, and its key only
    /// where they share the path too or it has none. The builders label by
    /// this rule as well, so a chart and a narrative name a subject alike.
    let internal labels (points: FactSeriesPoint list) : Map<string, string> =
        let subjects = points |> List.distinctBy _.Subject

        let short (p: FactSeriesPoint) =
            p.SubjectPath |> List.tryLast |> Option.defaultValue p.Subject

        let path (p: FactSeriesPoint) = String.concat " > " p.SubjectPath

        let shorts = subjects |> List.countBy short |> Map.ofList
        let paths = subjects |> List.countBy path |> Map.ofList

        let label (p: FactSeriesPoint) =
            if Map.find (short p) shorts = 1 then
                short p
            elif not (List.isEmpty p.SubjectPath) && Map.find (path p) paths = 1 then
                path p
            else
                p.Subject

        subjects |> List.map (fun p -> p.Subject, label p) |> Map.ofList

    /// The cell stating `p`, citing it by the reference `cite` mints, or why
    /// it states nothing.
    let private cell
        (cite: FactSeriesPoint -> Result<string, string>)
        (metric: string)
        (p: FactSeriesPoint)
        : Result<InlineSpan list, string> =
        match p.Withheld, p.Value with
        | true, _ -> Error "withheld from you by the disclosure gate"
        | false, Some v ->
            cite p
            |> Result.map (fun reference -> [
                InlineSpan.Metric(metric, p.Rendering |> Option.defaultValue (string v), Some reference)
            ])
        | false, None -> Error "a fact with no single number (an absence or an interval)"

    /// The title, the table, then `notes`. `headers` is the key column's then
    /// one per value column; each row is its key's label and one cell per
    /// value column.
    let private tableOf
        (request: PresentationRequest)
        (headers: string list)
        (rows: (string * Result<InlineSpan list, string> list) list)
        (notes: NarrativeElement list)
        : NarrativeElement list =
        let level = List.head headers
        let valueHeaders = List.tail headers

        let heading =
            match request.Title with
            | Some t when not (String.IsNullOrWhiteSpace t) -> t
            | _ -> sprintf "%s by %s" (String.concat ", " request.Metrics) level

        let drawn =
            rows
            |> List.filter (fun (_, cells) -> cells |> List.exists Result.isOk)
            |> List.map (fun (subject, cells) ->
                [ InlineSpan.Text subject ]
                :: (cells
                    |> List.map (function
                        | Ok spans -> spans
                        | Error _ -> [])))

        [
            NarrativeElement.Heading(3, [ InlineSpan.Text heading ])
            NarrativeElement.Table(
                (level, TableAlignment.Left)
                :: (valueHeaders |> List.map (fun h -> h, TableAlignment.Right)),
                drawn
            )
            yield! notes
        ]

    /// The words the grounding gate reads as numbers in English prose. Its own
    /// list (`GroundingGrammar.englishNumberWords`) is the server's, which
    /// this package does not reference.
    let private numberWords =
        [
            "zero one two three four five six seven eight nine ten eleven twelve"
            "thirteen fourteen fifteen sixteen seventeen eighteen nineteen"
            "twenty thirty forty fifty sixty seventy eighty ninety"
            "hundred hundreds thousand thousands million millions billion billions trillion"
            "dozen dozens percent twice double doubled triple tripled quadrupled halved"
        ]
        |> List.collect (fun line -> line.Split([| ' ' |]) |> List.ofArray)
        |> Set.ofList

    /// Does `name` hold a number, in digits or in words, as the gate reads
    /// prose?
    let private holdsNumber (name: string) : bool =
        let words =
            name.ToLowerInvariant()
            |> String.map (fun c -> if Char.IsLetter c then c else ' ')

        name |> Seq.exists Char.IsNumber
        || words.Split([| ' ' |])
           |> Array.exists (fun word -> Set.contains word numberWords)

    /// The note saying `column` of the subject labelled `label` is not shown,
    /// and why; `where` qualifies "not shown".
    let private note (where: string) (label: string) (column: string) (why: string) : NarrativeElement =
        let subject =
            if holdsNumber label then
                "a subject whose name holds a number"
            else
                label

        NarrativeElement.Paragraph [ InlineSpan.Text(sprintf "Not shown%s: %s, %s, %s." where subject column why) ]

    /// A subject table: `tableOf` with a note per point not drawn, naming
    /// its subject, its column and why; points whose notes read alike share
    /// one.
    let private subjectTable
        (request: PresentationRequest)
        (headers: string list)
        (rows: (string * Result<InlineSpan list, string> list) list)
        : NarrativeElement list =
        rows
        |> List.collect (fun (subject, cells) ->
            List.zip (List.tail headers) cells
            |> List.choose (fun (header, c) ->
                match c with
                | Error why -> Some(note "" subject header why)
                | Ok _ -> None))
        |> List.distinct
        |> tableOf request headers rows

    /// Why `request` draws nothing in a grounded narrative whatever its
    /// facts, when it does not. A request over a view draws only where its
    /// points can be cited by the reference the view mints (`citeView`).
    let private undrawable
        (citeView: (FactSeries -> FactSeriesViewSource -> FactSeriesPoint -> Result<string, string>) option)
        (request: PresentationRequest)
        : string option =
        if not (List.isEmpty request.Annotations) then
            Some
                "annotations would be drawn as notes, and a date in a note is a figure to the grounding gate; a projected table takes none"
        else
            match request.View, citeView with
            | Some view, None ->
                Some(
                    sprintf
                        "the request reads view '%s', and a view's figure is cited by the reference the view mints; draw it with drawCiting or projectCiting"
                        view.ViewId
                )
            | _ -> None

    let private drawWith
        (citeView: (FactSeries -> FactSeriesViewSource -> FactSeriesPoint -> Result<string, string>) option)
        (request: PresentationRequest)
        (series: FactSeries list)
        : Result<NarrativeElement list, string> =
        match PresentationRequest.validate request with
        | Error e -> Error(PresentationRequestError.describe e)
        | Ok request ->
            // A table's point cites its fact; a view's point the reference
            // the view mints for it on the series it was drawn in.
            let citeOf (s: FactSeries) : FactSeriesPoint -> Result<string, string> =
                match request.View, citeView with
                | Some source, Some cite -> cite s source
                | _ -> fun p -> Ok p.FactId

            match undrawable citeView request, series with
            | Some why, _ -> Error why
            | None, _ when
                List.map (fun (s: FactSeries) -> s.Metric) series
                <> (PresentationRequest.toQueries 1 request |> List.map _.Metric)
                ->
                Error "the series are not the reads the request asks for, in its order"
            | None, _ when series |> List.exists (fun s -> s.TableId <> request.TableId) ->
                Error(sprintf "a series is not of table '%s'" request.TableId)
            | None, [] -> Error "the request names no metric"
            | None, first :: _ ->
                let level = first.SubjectLevel
                let day = PresentationRequest.delivery request
                let onDay = series |> List.map (pointsOn day)
                let names = labels (List.concat onDay)

                let subjects (points: FactSeriesPoint list) =
                    points |> List.map _.Subject |> List.distinct

                let labelOf (known: Map<string, string>) (s: string) =
                    known |> Map.tryFind s |> Option.defaultValue s

                let at
                    (missing: string)
                    (metric: string)
                    (read: FactSeries)
                    (points: FactSeriesPoint list)
                    (s: string)
                    =
                    match points |> List.tryFind (fun p -> p.Subject = s) with
                    | Some p -> cell (citeOf read) metric p
                    | None -> Error missing

                match request.Kind with
                | PresentationKind.Trend ->
                    // A row per day the period holds a fact for, a column per
                    // subject drawn on any of them. A note names a subject,
                    // never a day.
                    let metric = request.Metrics.Head
                    let from, until = PresentationRequest.range request

                    let points =
                        first.Points
                        |> List.filter (fun p -> dayOf p.PeriodFrom >= from && dayOf p.PeriodFrom < until)

                    let days =
                        points |> List.map (fun p -> dayOf p.PeriodFrom) |> List.distinct |> List.sort

                    let known = labels points

                    let pointsByDay = days |> List.map (fun d -> pointsOn d first)

                    let columns =
                        subjects points
                        |> List.map (fun s ->
                            labelOf known s, pointsByDay |> List.map (fun onDay -> at "no fact" metric first onDay s))

                    let drawn, undrawn =
                        columns |> List.partition (fun (_, cells) -> cells |> List.exists Result.isOk)

                    let rows =
                        days
                        |> List.mapi (fun i d -> PresentationDay.iso d, drawn |> List.map (fun (_, cells) -> cells[i]))

                    let notesOf where columns =
                        columns
                        |> List.collect (fun (label, cells) ->
                            cells
                            |> List.choose (function
                                | Error why -> Some(note where label metric why)
                                | Ok _ -> None))

                    let notes = notesOf " on some days" drawn @ notesOf "" undrawn |> List.distinct

                    if List.isEmpty days then
                        Error "the period holds no fact to draw"
                    else
                        Ok(tableOf request ("day" :: List.map fst drawn) rows notes)
                | _ when onDay |> List.forall List.isEmpty -> Error "the period's last day holds no fact to draw"
                | PresentationKind.Breakdown ->
                    // Largest first; a point with no published number last.
                    let metric = request.Metrics.Head

                    let order =
                        onDay.Head
                        |> List.sortByDescending (fun p -> if p.Withheld then None else p.Value)
                        |> subjects

                    Ok(
                        subjectTable
                            request
                            [ level; metric ]
                            (order
                             |> List.map (fun s -> labelOf names s, [ at "no fact" metric first onDay.Head s ]))
                    )
                | PresentationKind.Comparison ->
                    let metric = request.Metrics.Head

                    // An offset comparison reads its comparison day as the
                    // second series; the delivery before reads the period's.
                    let before, header =
                        match PresentationRequest.comparisonDay request, series with
                        | Some offsetDay, [ _; offset ] when not (List.isEmpty (pointsOn offsetDay offset)) ->
                            Some(offset, pointsOn offsetDay offset), sprintf "%s, offset delivery" metric
                        | Some _, _ -> None, ""
                        | None, _ ->
                            first.Points
                            |> List.map (fun p -> dayOf p.PeriodFrom)
                            |> List.filter (fun d -> d < day)
                            |> List.sortDescending
                            |> List.tryHead
                            |> Option.map (fun d -> first, pointsOn d first),
                            sprintf "%s, previous delivery" metric

                    match before with
                    | None when (PresentationRequest.comparisonDay request).IsSome ->
                        Error "the comparison day holds no fact to draw"
                    | None -> Error "the period holds no delivery before the one compared"
                    | Some(earlierRead, earlier) ->
                        let known = labels (onDay.Head @ earlier)

                        Ok(
                            subjectTable
                                request
                                [ level; metric; header ]
                                (subjects (onDay.Head @ earlier)
                                 |> List.map (fun s ->
                                     labelOf known s,
                                     [
                                         at "no fact for that delivery" metric first onDay.Head s
                                         at "no fact for that delivery" metric earlierRead earlier s
                                     ]))
                        )
                | _ ->
                    // A table: subjects by metrics.
                    Ok(
                        subjectTable
                            request
                            (level :: request.Metrics)
                            (subjects (List.concat onDay)
                             |> List.map (fun s ->
                                 labelOf names s,
                                 List.zip series onDay
                                 |> List.map (fun (read, points) -> at "no fact" read.Metric read points s)))
                    )

    /// The elements `request` draws from `series` — one series per metric
    /// the request names, in its order, each as the gated read returned it.
    /// Each cell cites its fact. Pure. `Error` names why the request draws
    /// nothing; a request over a view is refused by name, since its points
    /// are cited by the reference the view mints (`drawCiting`).
    let draw (request: PresentationRequest) (series: FactSeries list) : Result<NarrativeElement list, string> =
        drawWith None request series

    /// `draw`, a request over a view drawn too: each of its cells cites the
    /// reference `citeView` mints for the point on the series it was drawn in
    /// (the series, the view source, the point: `ViewRegistry.citationOf`),
    /// so the grounding gate reads the view again for the narrative's reader.
    /// A point `citeView` refuses is left out and named, as a withheld one is.
    let drawCiting
        (citeView: FactSeries -> FactSeriesViewSource -> FactSeriesPoint -> Result<string, string>)
        (request: PresentationRequest)
        (series: FactSeries list)
        : Result<NarrativeElement list, string> =
        drawWith (Some citeView) request series

    let private projectWith
        (citeView: (FactSeries -> FactSeriesViewSource -> FactSeriesPoint -> Result<string, string>) option)
        (read: FactSeriesQuery -> Async<Result<FactSeries, string>>)
        (requestJson: string)
        : Async<Result<NarrativeElement list, string>> =
        let rec readAll (queries: FactSeriesQuery list) (acc: FactSeries list) = async {
            match queries with
            | [] -> return Ok(List.rev acc)
            | q :: rest ->
                match! read q with
                | Ok s -> return! readAll rest (s :: acc)
                | Error why -> return Error(sprintf "the fact series read refused %s: %s" q.Metric why)
        }

        async {
            match PresentationRequest.ofJson requestJson with
            | Error e -> return Error(PresentationRequestError.describe e)
            | Ok request ->
                match undrawable citeView request with
                | Some why -> return Error why
                | None ->
                    match! readAll (PresentationRequest.toQueries FactBrowseApi.MaxSeriesPoints request) [] with
                    | Error why -> return Error why
                    | Ok series -> return drawWith citeView request series
        }

    /// Decode `requestJson` (the request's one wire shape), read each of its
    /// series through `read` — the gated read, which judges every point for
    /// the reader before anything is drawn — and draw it. `Error` names the
    /// malformed field, the refused read, or why the request draws nothing;
    /// a request over a view is refused before any read (`projectCiting`).
    let project
        (read: FactSeriesQuery -> Async<Result<FactSeries, string>>)
        (requestJson: string)
        : Async<Result<NarrativeElement list, string>> =
        projectWith None read requestJson

    /// `project`, a request over a view drawn too, each cell citing the
    /// reference `citeView` mints for its point (`drawCiting`).
    let projectCiting
        (citeView: FactSeries -> FactSeriesViewSource -> FactSeriesPoint -> Result<string, string>)
        (read: FactSeriesQuery -> Async<Result<FactSeries, string>>)
        (requestJson: string)
        : Async<Result<NarrativeElement list, string>> =
        projectWith (Some citeView) read requestJson