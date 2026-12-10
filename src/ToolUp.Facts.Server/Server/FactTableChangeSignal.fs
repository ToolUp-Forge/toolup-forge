// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Collections.Generic
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics

// ─── The fact-table change signal ───────────────────────────────────
//
// A reader that keeps what it read — a cache of resolved page requests, a
// view that holds a slice — must learn when the facts under it changed. Two
// writes change them: a fact-table run committing (its table), and a data
// object landing that fact invalidation reacts to (any table of the scope,
// since the walk does not say which). This signal carries both, as a scope
// and the tables changed; an empty table list means any table of the scope.
//
// **Raised only when demanded.** A deployment with no reader of the signal
// composes it dormant: `Raise` returns at once, the writer decoration and the
// data-change arming cost nothing (GP 13). A reader that needs it registers
// the demand (`FactTableChangeSignal.demand`) beside its own registration.
//
// **Across replicas through the notification channel.** A raise notifies
// this process's listeners directly, and publishes one notification to the
// change's scope on the composed `INotificationChannel`; a listener's
// subscription to that scope hears the raises of every other process the
// channel reaches, and ignores its own. A channel that delivers nothing
// (the no-op channel, or none composed) leaves each process hearing only its
// own writes, which is exact for a single replica.

/// The signal a fact table's change is raised on.
type IFactTableChangeSignal =
    /// Raise a change: `tableIds` changed in `scope`; empty when any table of
    /// the scope may have changed. Returns once this process's listeners have
    /// been told and the notification is on the channel.
    abstract Raise: scope: ResolvedScope * tableIds: string list -> Async<unit>

    /// Listen for the changes of one scope. `listener` is told the tables
    /// changed (empty: any table of the scope), synchronously, and must not
    /// block. Dispose the result to stop.
    abstract Listen: scopeId: string * listener: (string list -> unit) -> Async<IDisposable>

/// The demand a reader of the signal registers: its presence arms the
/// signal's sources.
type FactTableChangeDemand() = class end

/// The notification a raise publishes to other processes.
type FactTableChangeNotice = {
    /// The raising process's signal, so it ignores its own notice.
    Origin: string
    /// The tables changed; empty for any table of the scope.
    TableIds: string list
}

/// Building and composing the signal.
[<RequireQualifiedAccess>]
module FactTableChangeSignal =

    /// The `CustomNotification` key a raise publishes under.
    [<Literal>]
    let NotificationKey = "Facts.TableChanged"

    let private noticeOptions =
        ToolUp.Remoting.Json.SystemTextJson.FableConverters.shared

    /// The signal over `channel`. `armed` is consulted on every raise; a raise
    /// while it is false does nothing.
    let create (channel: INotificationChannel option) (armed: unit -> bool) : IFactTableChangeSignal =
        let origin = Guid.NewGuid().ToString "N"
        let sync = obj ()
        let listeners = Dictionary<string, Dictionary<Guid, string list -> unit>>()
        let channelSubscriptions = Dictionary<string, NotificationSubscriptionId>()

        let tell (scopeId: string) (tableIds: string list) =
            let current =
                lock sync (fun () ->
                    match listeners.TryGetValue scopeId with
                    | true, byId -> List.ofSeq byId.Values
                    | false, _ -> [])

            for listener in current do
                try
                    listener tableIds
                with _ ->
                    ()

        let onEnvelope (envelope: NotificationEnvelope) =
            match envelope.Notification with
            | CustomNotification(key, payload) when key = NotificationKey ->
                let notice =
                    try
                        Some(JsonSerializer.Deserialize<FactTableChangeNotice>(payload, noticeOptions))
                    with _ ->
                        None

                match notice with
                | Some notice when not (isNull (box notice)) && notice.Origin <> origin ->
                    tell envelope.ScopeId (if isNull (box notice.TableIds) then [] else notice.TableIds)
                | _ -> ()
            | _ -> ()

        { new IFactTableChangeSignal with
            member _.Raise(scope: ResolvedScope, tableIds: string list) = async {
                if armed () then
                    let tableIds = tableIds |> List.distinct |> List.sort
                    tell scope.ScopeId tableIds

                    match channel with
                    | Some channel ->
                        let payload =
                            JsonSerializer.Serialize({ Origin = origin; TableIds = tableIds }, noticeOptions)

                        try
                            do! channel.Publish(scope.ScopeId, CustomNotification(NotificationKey, payload))
                        with _ ->
                            ()
                    | None -> ()
            }

            member _.Listen(scopeId: string, listener: string list -> unit) = async {
                let id = Guid.NewGuid()

                let first =
                    lock sync (fun () ->
                        match listeners.TryGetValue scopeId with
                        | true, byId ->
                            byId.[id] <- listener
                            false
                        | false, _ ->
                            let byId = Dictionary<Guid, string list -> unit>()
                            byId.[id] <- listener
                            listeners.[scopeId] <- byId
                            true)

                match channel with
                | Some channel when first ->
                    let! subscription = channel.Subscribe(scopeId, onEnvelope)

                    let duplicate =
                        lock sync (fun () ->
                            if channelSubscriptions.ContainsKey scopeId then
                                true
                            else
                                channelSubscriptions.[scopeId] <- subscription
                                false)

                    if duplicate then
                        do! channel.Unsubscribe subscription
                | _ -> ()

                return
                    { new IDisposable with
                        member _.Dispose() =
                            lock sync (fun () ->
                                match listeners.TryGetValue scopeId with
                                | true, byId -> byId.Remove id |> ignore
                                | false, _ -> ())
                    }
            }
        }

    /// Decorate a table writer so each successful `Commit` raises a change
    /// of its table. Every other member passes straight through, the orphan
    /// sweep included. A raise failure never fails the commit.
    let raisingWriter (signal: IFactTableChangeSignal) (inner: IFactTableWriter) : IFactTableWriter =
        { new IFactTableWriter with
            member _.OpenRun(scope, tableId, ?provenance, ?options) =
                inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

            member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)

            member _.Commit(scope: ResolvedScope, runId) = async {
                let! outcome = inner.Commit(scope, runId)

                match outcome with
                | Ok commit ->
                    try
                        do! signal.Raise(scope, [ commit.Watermark.TableId ])
                    with _ ->
                        ()
                | Error _ -> ()

                return outcome
            }

            member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)
            member _.Runs(scope, tableId) = inner.Runs(scope, tableId)
            member _.Status(scope, tableId) = inner.Status(scope, tableId)
          interface IFactTableOrphanSweep with
              member _.SweepOrphans(scope) = FactTableOrphanSweep.sweep inner scope
          interface IFactTableRunObservation with
              member _.Observe(scope, tableId, runId) =
                  FactTableRunObservation.observe inner scope tableId runId

              member _.RunKeys(scope, tableId) =
                  FactTableRunObservation.keys inner scope tableId

              member _.RunRecords(scope, tableId, runIds) =
                  FactTableRunObservation.records inner scope tableId runIds
        }

    /// The data-change reaction that raises: a landed data object may change
    /// any table of its scope, so the change names none.
    let reaction (signal: unit -> IFactTableChangeSignal) : FactDataChangeReaction =
        fun scope _ -> signal().Raise(scope, [])

    /// Register the demand that arms the signal. A reader of the signal calls
    /// this beside its own registration; idempotent.
    let demand (services: IServiceCollection) : IServiceCollection =
        services.TryAddSingleton<FactTableChangeDemand>(FactTableChangeDemand())
        services

    /// Whether a reader of the signal is composed.
    let demanded (sp: IServiceProvider) : bool =
        (ServiceComposition.tryService<FactTableChangeDemand> sp).IsSome


// ─── The tolerance trigger ──────────────────────────────────────────
//
// A standing question over a fact table: did this metric move beyond a tolerance?
// It is asked when a unit of work that moved the table completes, not on the signal
// above: a listener hears table ids in a scope it already named, on every replica
// the channel reaches, and a run needs the resolved scope of the one write. The
// evaluation is pure (`read`), and the decoration shares its unit of work with the
// once-per-delivery trigger.

/// What a tolerance trigger compares the newest period against.
[<RequireQualifiedAccess>]
type ToleranceComparison =
    /// The latest earlier period the table holds any fact of the metric for.
    | PreviousDelivery
    /// The period `days` days before the newest. Positive, and at most
    /// `ToleranceTrigger.MaxDaysBefore`.
    | DaysBefore of days: int

/// How far a figure may move before it is news. Neither is negative. A move is
/// beyond it only when strictly greater, so zero admits any move.
[<RequireQualifiedAccess>]
type Tolerance =
    /// The move's size, in the metric's own unit.
    | Absolute of decimal
    /// The move's size over the comparison's magnitude: 0.10 is ten per cent. Any
    /// move from a comparison of zero is beyond it.
    | Relative of decimal

/// The figure a trigger compares at each period: what it reads of the table's
/// facts. A level is a label of the table's subject hierarchy above the table's
/// own; a subject's path is ordered from the top, so a figure summed to a level
/// keeps that level and every level above it. Summing more than one cell needs a
/// metric declared additive.
[<RequireQualifiedAccess>]
type ToleranceFigure =
    /// Each subject's own figure of the trigger's metric, cell by cell.
    | Cell
    /// The metric summed to `level`: one figure per subject at that level, the
    /// sum of the cells beneath it.
    | RollUp of level: string
    /// The metric over `denominator`, another scalar column of the table: cell by
    /// cell when `level` is `None`, otherwise the sum of each to `level`, divided.
    /// A zero or absent denominator gives no figure, so no move.
    | Ratio of denominator: string * level: string option

/// A standing question that enqueues a grounded narrative run.
type ToleranceTrigger = {
    /// The run the move enqueues.
    RunKey: string
    /// The declared fact table whose commits ask the question.
    Table: string
    /// A scalar column of that table: the figure's metric, a ratio's numerator.
    Metric: string
    /// The figure compared: `Cell` for the metric as each cell states it.
    Figure: ToleranceFigure
    /// The subjects asked about, each its path joined by `>`. `None` is all of
    /// them; there is no empty list.
    Subjects: string list option
    /// What the newest period is compared against.
    Comparison: ToleranceComparison
    /// How far a figure may move before the run is enqueued.
    Tolerance: Tolerance
}

/// One subject's figure beyond a trigger's tolerance.
type ToleranceMove = {
    /// The trigger whose tolerance it is beyond; its `Figure` names what moved.
    Trigger: ToleranceTrigger
    /// The subject's path, joined by `>`: through the figure's level, when it
    /// names one.
    Subject: string
    /// The facts the compared figure is read from: a cell's one fact, or every
    /// cell a derived figure sums, a ratio's numerator cells before its
    /// denominator's. Never empty, and all of the compared period.
    From: Fact list
    /// The facts the newest figure is read from, as `From` is.
    To: Fact list
    /// The figure `From` states.
    FromValue: decimal
    /// The figure `To` states.
    ToValue: decimal
}

/// What asking a trigger's question of the facts came to.
[<RequireQualifiedAccess>]
type ToleranceReading =
    /// The series has no period to compare the newest against, so nothing moved.
    | NothingToCompare of reason: string
    /// The subjects beyond the tolerance, none when nothing is; and each selected
    /// subject whose figure is undefined at either period, a sentence saying why
    /// (a ratio's zero or absent denominator). An undefined figure did not move.
    | Compared of moves: ToleranceMove list * undefined: string list

/// The firing rule of `FactsComposeOptions.ToleranceTriggers`, and the decoration.
[<RequireQualifiedAccess>]
module ToleranceTrigger =

    /// The largest day offset a comparison may name: ten years, as a presented
    /// comparison's.
    [<Literal>]
    let MaxDaysBefore = 3660

    /// Whether a move from `from` to `current` is beyond `tolerance`.
    let beyond (tolerance: Tolerance) (from: decimal) (current: decimal) : bool =
        let size = abs (current - from)

        match tolerance with
        | Tolerance.Absolute limit -> size > limit
        | Tolerance.Relative limit -> if from = 0m then size <> 0m else size / abs from > limit

    /// The figure a trigger compares, as its run is told it: the metric, or what
    /// is derived from it ("revenue summed to region").
    let figureName (trigger: ToleranceTrigger) : string =
        match trigger.Figure with
        | ToleranceFigure.Cell -> trigger.Metric
        | ToleranceFigure.RollUp level -> sprintf "%s summed to %s" trigger.Metric level
        | ToleranceFigure.Ratio(denominator, None) -> sprintf "%s over %s" trigger.Metric denominator
        | ToleranceFigure.Ratio(denominator, Some level) ->
            sprintf "%s over %s, each summed to %s" trigger.Metric denominator level

    let private levelOf (figure: ToleranceFigure) : string option =
        match figure with
        | ToleranceFigure.Cell
        | ToleranceFigure.Ratio(_, None) -> None
        | ToleranceFigure.RollUp level
        | ToleranceFigure.Ratio(_, Some level) -> Some level

    let private denominatorOf (figure: ToleranceFigure) : string option =
        match figure with
        | ToleranceFigure.Ratio(denominator, _) -> Some denominator
        | ToleranceFigure.Cell
        | ToleranceFigure.RollUp _ -> None

    let private periodOf (fact: Fact) : DateTime = Instant.toDateTime fact.Period.From

    /// A figure at one period: its value and the facts it is read from, or why it
    /// has none.
    type private Figure =
        | Stated of value: decimal * facts: Fact list
        | Undefined of reason: string

    /// Ask `trigger`'s question of `heads`, the current facts of its metric (and a
    /// ratio's denominator) over the table's hierarchy, whose level labels, from the
    /// top, are `levels`. The newest period is the newest any subject states the
    /// metric for, and each selected subject's figure is compared at that period.
    /// A subject with no fact at either period, or a recorded gap in any cell its
    /// figure reads, did not move: a gap is never a zero. A ratio whose denominator
    /// is zero or absent at either period has no figure there, did not move, and the
    /// reading says so.
    let read (trigger: ToleranceTrigger) (levels: string list) (heads: Fact list) : ToleranceReading =
        let of' (metric: string) =
            heads |> List.filter (fun fact -> fact.Metric.Value = metric)

        let numerators = of' trigger.Metric

        let denominators =
            denominatorOf trigger.Figure |> Option.map of' |> Option.defaultValue []

        match
            levelOf trigger.Figure
            |> Option.map (fun level -> level, List.tryFindIndex ((=) level) levels)
        with
        | Some(level, None) ->
            ToleranceReading.NothingToCompare(
                sprintf "the table's hierarchy has no level '%s', so nothing is summed to it" level
            )
        | kept ->
            let depth = kept |> Option.bind snd |> Option.map ((+) 1)

            let groupOf (fact: Fact) =
                let path =
                    match depth with
                    | Some kept -> List.truncate kept fact.Subject.Path
                    | None -> fact.Subject.Path

                String.concat ">" path

            let periods =
                numerators |> List.map periodOf |> List.distinct |> List.sortDescending

            let comparedWith (newest: DateTime) =
                match trigger.Comparison with
                | ToleranceComparison.PreviousDelivery -> periods |> List.tryFind (fun period -> period < newest)
                | ToleranceComparison.DaysBefore days ->
                    let period = newest.AddDays(-(float days))
                    if List.contains period periods then Some period else None

            /// The cells of `facts` at `period`, each subject's latest assertion,
            /// grouped by the subject the figure is of.
            let cellsAt (facts: Fact list) (period: DateTime) : Map<string, Fact list> =
                facts
                |> List.filter (fun fact -> periodOf fact = period)
                |> List.groupBy _.Subject.Path
                |> List.map (fun (_, asserted) -> asserted |> List.maxBy _.AsOf)
                |> List.sortBy _.Subject.Path
                |> List.groupBy groupOf
                |> Map.ofList

            /// The cells' total; none when any cell is not a figure.
            let sum (cells: Fact list) : decimal option =
                (Some 0m, cells)
                ||> List.fold (fun total fact ->
                    match total, fact.Value with
                    | Some total, Scalar value -> Some(total + DecimalText.toDecimal value)
                    | _ -> None)

            let figuresAt (period: DateTime) : Map<string, Figure> =
                let under = cellsAt denominators period
                let at = period.ToString "o"

                cellsAt numerators period
                |> Map.toList
                |> List.choose (fun (subject, cells) ->
                    match sum cells, denominatorOf trigger.Figure with
                    | None, _ -> None
                    | Some value, None -> Some(subject, Stated(value, cells))
                    | Some value, Some denominator ->
                        let undefined (why: string) =
                            Some(subject, Undefined(sprintf "its denominator '%s' %s at %s" denominator why at))

                        match under |> Map.tryFind subject with
                        | None -> undefined "is absent (no fact states it)"
                        | Some divisors ->
                            match sum divisors with
                            | None -> undefined "is absent (a gap is recorded)"
                            | Some divisor when divisor = 0m -> undefined "is zero"
                            | Some divisor ->
                                try
                                    Some(subject, Stated(value / divisor, cells @ divisors))
                                with :? OverflowException ->
                                    Some(subject, Undefined(sprintf "its ratio at %s is beyond a decimal's range" at)))
                |> Map.ofList

            match periods with
            | [] -> ToleranceReading.NothingToCompare "the table holds no fact of the metric"
            | newest :: _ ->
                match comparedWith newest with
                | None ->
                    ToleranceReading.NothingToCompare(
                        sprintf "the table holds nothing to compare the period of %s against" (newest.ToString "o")
                    )
                | Some earlier ->
                    let compared = figuresAt earlier

                    let selected (subject: string) =
                        trigger.Subjects |> Option.forall (List.contains subject)

                    let asked =
                        figuresAt newest
                        |> Map.toList
                        |> List.filter (fst >> selected)
                        |> List.map (fun (subject, current) -> subject, compared.TryFind subject, current)

                    let moves =
                        asked
                        |> List.choose (fun (subject, from, current) ->
                            match from, current with
                            | Some(Stated(before, fromFacts)), Stated(now, toFacts) when
                                beyond trigger.Tolerance before now
                                ->
                                Some {
                                    Trigger = trigger
                                    Subject = subject
                                    From = fromFacts
                                    To = toFacts
                                    FromValue = before
                                    ToValue = now
                                }
                            | _ -> None)

                    let undefined = [
                        for subject, from, current in asked do
                            for figure in [ from; Some current ] do
                                match figure with
                                | Some(Undefined reason) -> sprintf "%s did not move: %s" subject reason
                                | _ -> ()
                    ]

                    ToleranceReading.Compared(moves, undefined)

    /// How many times the search below the newest period for the one before it
    /// doubles its window, which starts at the newest period's length, before it
    /// reads every earlier period: twelve doublings of a day are eleven years.
    [<Literal>]
    let private Widenings = 12

    /// The extent `[from, until)`, in ticks.
    let private extent (from: int64) (until: int64) : TemporalExtent = {
        From = Instant.ofTicks from
        To = Instant.ofTicks until
        Label = None
    }

    let private startOf (fact: Fact) : int64 = fact.Period.From.Ticks

    /// The facts `read` asks `trigger`'s question of, through `query`: a metric, and
    /// the extent its facts' periods overlap (`None` for every period). `touched` is
    /// where the periods a unit's commits replaced begin, in ticks. The facts from
    /// there on name the newest period, the comparison period is then read on its
    /// own, and a ratio's denominator only at those two periods, so the read follows
    /// what the commits touched, not what the table holds. With no `touched` (a run
    /// that replaced the whole table), or when nothing from there on states the
    /// metric, every period is read. `read` comes to the same reading over these
    /// facts as over every current fact of the metric.
    let private factsFor
        (trigger: ToleranceTrigger)
        (touched: int64 option)
        (query: string -> TemporalExtent option -> Async<Result<Fact list, FactStoreError>>)
        : Async<Result<Fact list, FactStoreError>> =
        let all (reads: Async<Result<Fact list, FactStoreError>> list) = async {
            let! answers = Async.Sequential reads

            return
                match
                    answers
                    |> Array.tryPick (function
                        | Error fault -> Some fault
                        | Ok _ -> None)
                with
                | Some fault -> Error fault
                | None ->
                    answers
                    |> Seq.collect (Result.defaultValue [])
                    |> Seq.distinctBy _.FactId
                    |> List.ofSeq
                    |> Ok
        }

        let denominator = denominatorOf trigger.Figure
        let numerators = query trigger.Metric

        let everything () =
            trigger.Metric :: Option.toList denominator
            |> List.map (fun metric -> query metric None)
            |> all

        /// The facts of the latest period that starts before `from`, read in windows
        /// below it that double from `length`; with the latest earlier period's start.
        let rec below (from: int64) (length: int64) (widening: int) = async {
            let span =
                if widening > Widenings || length > (from >>> widening) then
                    from
                else
                    length <<< widening

            let! found = numerators (Some(extent (from - span) from))

            match found with
            | Ok facts when
                span < from
                && not (facts |> List.exists (fun fact -> startOf fact >= from - span))
                ->
                return! below from length (widening + 1)
            | Ok facts ->
                return
                    Ok(
                        facts,
                        facts
                        |> List.map startOf
                        |> List.filter (fun start -> start < from)
                        |> function
                            | [] -> None
                            | starts -> Some(List.max starts)
                    )
            | Error fault -> return Error fault
        }

        match touched with
        | None -> everything ()
        | Some from -> async {
            match! numerators (Some(extent from Instant.maxTicks)) with
            | Error fault -> return Error fault
            | Ok since ->
                match since |> List.map startOf |> List.filter (fun start -> start >= from) with
                | [] -> return! everything ()
                | starts ->
                    let newest = List.max starts

                    let length =
                        since
                        |> List.filter (fun fact -> startOf fact = newest)
                        |> List.map (fun fact -> fact.Period.To.Ticks - newest)
                        |> List.max
                        |> max 1L

                    let! compared =
                        match trigger.Comparison with
                        | ToleranceComparison.DaysBefore days ->
                            let at = newest - int64 days * TimeSpan.TicksPerDay

                            if at < 0L then
                                async.Return(Ok([], None))
                            elif at >= from then
                                async.Return(Ok([], Some at))
                            else
                                async {
                                    let! found = numerators (Some(extent at (at + 1L)))
                                    return found |> Result.map (fun facts -> facts, Some at)
                                }
                        | ToleranceComparison.PreviousDelivery ->
                            match starts |> List.filter (fun start -> start < newest) with
                            | [] -> below from length 0
                            | earlier -> async.Return(Ok([], Some(List.max earlier)))

                    match compared with
                    | Error fault -> return Error fault
                    | Ok(earlier, at) ->
                        let divisors =
                            match denominator with
                            | None -> []
                            | Some metric ->
                                newest :: Option.toList at
                                |> List.map (fun start -> query metric (Some(extent start (start + 1L))))

                        return! all (async.Return(Ok since) :: async.Return(Ok earlier) :: divisors)
          }

    /// One commit of a watched table, as a unit of work holds it until it completes.
    type private Held = {
        Commit: FactTableCommit
        /// Whether its run was opened as a history load.
        History: bool
        /// Where the slice its run replaced begins, in ticks: `None` when the run
        /// replaced the whole table, or its record could not be read.
        From: int64 option
    }

    /// The fact a change-set entry names a side of `move` by: the one cell of a
    /// cell figure. A derived figure's side is named by its period instead.
    let private namedBy (move: ToleranceMove) (facts: Fact list) : Fact option =
        match move.Trigger.Figure, facts with
        | ToleranceFigure.Cell, [ fact ] -> Some fact
        | _ -> None

    /// Quote each fact `moves` name that `facts` does not hold, through the
    /// store's point read of its subject, metric, method and period, so the run
    /// they are enqueued for reads it as it stands. A store answers a read naming
    /// a branch from where its facts are kept and may hold none of them (a
    /// delegated table stores only what is quoted); a fact the store holds costs
    /// one `Get` and is not read again.
    let private quoteNamed
        (facts: IFactStore)
        (scope: ResolvedScope)
        (moves: ToleranceMove list)
        : Async<Result<unit, FactStoreError>> =
        let named =
            moves
            |> List.collect (fun move -> [ namedBy move move.From; namedBy move move.To ] |> List.choose id)
            |> List.distinctBy _.FactId

        let rec quote (remaining: Fact list) = async {
            match remaining with
            | [] -> return Ok()
            | fact :: rest ->
                match! facts.Get(scope, fact.FactId) with
                | Error fault -> return Error fault
                | Ok(Some _) -> return! quote rest
                | Ok None ->
                    let point = {
                        FactQuery.forSubjectMetric fact.Subject fact.Metric with
                            Method = Some fact.Method
                            PeriodOverlaps = Some fact.Period
                    }

                    match! facts.Query(scope, point) with
                    | Error fault -> return Error fault
                    | Ok _ -> return! quote rest
        }

        quote named

    /// The change-set entry naming a move: what moved, and the two facts that say
    /// so. It carries no figure, because a job's payload is not a disclosure surface.
    let moveEntry (move: ToleranceMove) : string =
        let side (facts: Fact list) =
            match namedBy move facts with
            | Some fact -> fact.FactId
            | None -> GroundedNarrativeTrigger.periodMark (periodOf (List.head facts))

        sprintf
            "%s%s:%s:%s:%s->%s"
            GroundedNarrativeTrigger.MovePrefix
            move.Trigger.Table
            (figureName move.Trigger)
            move.Subject
            (side move.From)
            (side move.To)

    [<Literal>]
    let private FiguresPrefix = "moves:"

    /// What the moves say apart from which facts say it, digested: a re-delivery
    /// asserts the same figures as new facts, and there is nothing new to say.
    let private figures (moves: ToleranceMove list) : string =
        moves
        |> List.map (fun move ->
            sprintf
                "%s|%s|%s|%s|%s|%M|%M"
                move.Trigger.Table
                (figureName move.Trigger)
                move.Subject
                ((periodOf (List.head move.From)).ToString "o")
                ((periodOf (List.head move.To)).ToString "o")
                move.FromValue
                move.ToValue)
        |> List.sort
        |> fun lines -> FiguresPrefix + CanonicalFrame.digest ("tolerance-moves" :: lines)

    /// The change a run is enqueued over: each move and the period it was observed
    /// at, and the digest of what they say.
    let change (moves: ToleranceMove list) : Set<string> =
        Set.unionMany [
            Set.ofList (moves |> List.map moveEntry)
            Set.ofList (
                moves
                |> List.map (fun move -> "period:" + (periodOf (List.head move.To)).ToString "o")
            )
            Set.singleton (figures moves)
        ]

    /// Whether the newest job of `runKey` that names moves already says what `change`
    /// says. A job naming none is one of the run's other triggers', and says nothing here.
    let alreadySaid (runKey: string) (change: Set<string>) (jobs: JobDefinition list) : bool =
        let saying (entries: string seq) =
            entries |> Seq.tryFind _.StartsWith(FiguresPrefix, StringComparison.Ordinal)

        jobs
        |> List.filter (fun job ->
            job.Handler = GroundedNarrativeTrigger.HandlerName
            && job.Status <> JobStatus.Cancelled)
        |> List.choose (fun job ->
            GroundedNarrativeTrigger.tryParsePayload job.Payload
            |> Option.filter (fun payload -> payload.RunKey = runKey)
            |> Option.bind (fun payload -> saying payload.InvalidatedInputs)
            |> Option.map (fun said -> job.CreatedAt, said))
        |> function
            | [] -> false
            | said -> Some(said |> List.maxBy fst |> snd) = saying change

    /// What is wrong with `triggers` as written, each a sentence. Empty when each
    /// is well formed.
    let malformed (triggers: ToleranceTrigger list) : string list = [
        for trigger in triggers do
            let name = sprintf "the tolerance trigger of run '%s'" trigger.RunKey

            if String.IsNullOrWhiteSpace trigger.RunKey then
                "a tolerance trigger names no run"

            if String.IsNullOrWhiteSpace trigger.Table then
                sprintf "%s names no table" name

            if String.IsNullOrWhiteSpace trigger.Metric then
                sprintf "%s names no metric" name

            match trigger.Subjects with
            | Some [] -> sprintf "%s selects no subject; all of them is None" name
            | Some subjects when subjects |> List.exists String.IsNullOrWhiteSpace ->
                sprintf "%s selects a blank subject" name
            | Some subjects when List.distinct subjects <> subjects -> sprintf "%s selects a subject twice" name
            | _ -> ()

            match trigger.Comparison with
            | ToleranceComparison.DaysBefore days when days < 1 || days > MaxDaysBefore ->
                sprintf "%s compares %d days back; it must be from 1 to %d" name days MaxDaysBefore
            | _ -> ()

            match trigger.Tolerance with
            | Tolerance.Absolute limit
            | Tolerance.Relative limit when limit < 0m -> sprintf "%s has a negative tolerance" name
            | _ -> ()

            match trigger.Figure with
            | ToleranceFigure.RollUp level
            | ToleranceFigure.Ratio(_, Some level) when String.IsNullOrWhiteSpace level ->
                sprintf "%s names no level" name
            | ToleranceFigure.Ratio(denominator, _) when String.IsNullOrWhiteSpace denominator ->
                sprintf "%s names no denominator" name
            | ToleranceFigure.Ratio(denominator, _) when denominator = trigger.Metric ->
                sprintf "%s divides metric '%s' by itself" name denominator
            | _ -> ()
    ]

    /// What `triggers` name that `tables` and `registry` do not declare, each a
    /// sentence. A non-scalar column has no figure to compare, so it is refused with
    /// them; so is a level that is not above the table's own, and a sum of a metric
    /// not declared additive.
    let undeclared
        (tables: IFactTableRegistry option)
        (registry: IMetricRegistry option)
        (triggers: ToleranceTrigger list)
        : string list =
        [
            for trigger in triggers do
                let name = sprintf "the tolerance trigger of run '%s'" trigger.RunKey

                match tables |> Option.bind (fun registry -> registry.TryGetTable trigger.Table) with
                | None -> sprintf "%s names table '%s', which no module declares" name trigger.Table
                | Some table ->
                    for role, metric in
                        ("metric", trigger.Metric)
                        :: (denominatorOf trigger.Figure
                            |> Option.map (fun d -> "denominator", d)
                            |> Option.toList) do
                        match table.Columns |> List.tryFind (fun column -> column.Metric = metric) with
                        | None -> sprintf "%s names %s '%s', which table '%s' does not carry" name role metric table.Id
                        | Some column when column.Shape <> FactTableValueShape.Scalar ->
                            sprintf
                                "%s names %s '%s', which table '%s' does not carry as a scalar"
                                name
                                role
                                metric
                                table.Id
                        | Some _ -> ()

                    match levelOf trigger.Figure, registry with
                    | None, _ -> ()
                    | Some level, None ->
                        sprintf "%s sums to level '%s', and no metric registry is composed to declare it" name level
                    | Some level, Some metrics ->
                        match metrics.TryGetSubject table.Hierarchy with
                        | None ->
                            sprintf
                                "%s sums to level '%s' of hierarchy '%s', which no module declares"
                                name
                                level
                                table.Hierarchy
                        | Some hierarchy ->
                            let index (label: string) =
                                hierarchy.Levels |> List.tryFindIndex ((=) label)

                            match index level, index table.Level with
                            | None, _ ->
                                sprintf
                                    "%s names level '%s', which hierarchy '%s' does not have"
                                    name
                                    level
                                    hierarchy.Id
                            | Some kept, Some own when kept = own ->
                                sprintf
                                    "%s names level '%s', the table's own level: its figure cell by cell is ToleranceFigure.Cell"
                                    name
                                    level
                            | Some kept, Some own when kept > own ->
                                sprintf
                                    "%s names level '%s', below the table's own level '%s', so nothing is summed to it"
                                    name
                                    level
                                    table.Level
                            | _ ->
                                for metric in trigger.Metric :: Option.toList (denominatorOf trigger.Figure) do
                                    match metrics.TryGetMetric metric |> Option.bind _.RollUp with
                                    | Some(RollUp.Additive _) -> ()
                                    | _ -> sprintf "%s sums metric '%s', which is not declared additive" name metric
        ]

    /// `inner`, asking `triggers` when a unit of work that moved one of their tables
    /// completes, under the scope the platform resolved for it. A run is enqueued at
    /// most once per unit, naming every subject its triggers found beyond tolerance.
    /// A move within tolerance enqueues nothing and says nothing. A table the unit
    /// moved only by runs opened as a history load is not asked about, and the log
    /// says so as it says a refusal. Every refusal on
    /// the path is logged at Warning with the run key and the table, none of them
    /// reaches the commit, and a fault reading the facts is one of them: it is never
    /// read as nothing having moved.
    let decorate
        (triggers: ToleranceTrigger list)
        (tables: unit -> IFactTableRegistry option)
        (registry: unit -> IMetricRegistry option)
        (store: unit -> IFactStore option)
        (scheduler: unit -> ToolUp.Platform.Jobs.IJobScheduler option)
        (accessor: unit -> Microsoft.AspNetCore.Http.IHttpContextAccessor option)
        (logger: ILogger)
        (inner: IFactTableWriter)
        : IFactTableWriter =

        let refused (runKey: string) (table: string) (reason: string) =
            logger.Warn(sprintf "[ToleranceTrigger] run '%s' on a commit of table '%s': %s" runKey table reason)

        let triggersOf (table: string) =
            triggers |> List.filter (fun trigger -> trigger.Table = table)

        /// The moves one trigger finds, reading from `touched` on (in ticks; `None`
        /// reads every period). A refusal is logged here and finds none.
        let moves (resolved: ResolvedScope) (touched: int64 option) (trigger: ToleranceTrigger) = async {
            match store (), tables () |> Option.bind (fun registry -> registry.TryGetTable trigger.Table) with
            | None, _ ->
                refused trigger.RunKey trigger.Table "no IFactStore is composed, so the facts could not be read"
                return []
            | _, None ->
                refused trigger.RunKey trigger.Table "the table is not declared, so the facts could not be read"
                return []
            | Some facts, Some table ->
                let levels =
                    registry ()
                    |> Option.bind (fun metrics -> metrics.TryGetSubject table.Hierarchy)
                    |> Option.map _.Levels

                let said (reason: string) =
                    logger.Info(
                        sprintf
                            "[ToleranceTrigger] run '%s' on table '%s', metric '%s': %s"
                            trigger.RunKey
                            trigger.Table
                            (figureName trigger)
                            reason
                    )

                match levelOf trigger.Figure, levels with
                | Some level, None ->
                    refused
                        trigger.RunKey
                        trigger.Table
                        (sprintf
                            "no metric registry declares hierarchy '%s', so level '%s' could not be read"
                            table.Hierarchy
                            level)

                    return []
                | _ ->
                    let query (metric: string) (overlapping: TemporalExtent option) =
                        facts.Query(
                            resolved,
                            {
                                FactQuery.all with
                                    Metric = Some(MetricRef metric)
                                    SubjectBranch = Some(SubjectBranch.ofHierarchy table.Hierarchy)
                                    PeriodOverlaps = overlapping
                            }
                        )

                    match! factsFor trigger touched query with
                    | Error fault ->
                        refused
                            trigger.RunKey
                            trigger.Table
                            (sprintf
                                "the facts could not be read (%s), so nothing was asked"
                                (FactStoreError.describe fault))

                        return []
                    | Ok heads ->
                        match read trigger (Option.defaultValue [] levels) heads with
                        | ToleranceReading.Compared(found, undefined) ->
                            undefined |> List.iter said

                            match! quoteNamed facts resolved found with
                            | Ok() -> return found
                            | Error fault ->
                                refused
                                    trigger.RunKey
                                    trigger.Table
                                    (sprintf
                                        "the facts a move names could not be quoted (%s), so nothing was asked"
                                        (FactStoreError.describe fault))

                                return []
                        | ToleranceReading.NothingToCompare reason ->
                            said reason
                            return []
        }

        /// One run's triggers, each reading from where its table was touched. Whether
        /// the change was already said reads the run's own jobs, the narrative
        /// handler's under the run's key, whatever else the scope holds.
        let ask (resolved: ResolvedScope) touched (runKey: string) (asked: ToleranceTrigger list) = async {
            let! found =
                asked
                |> List.map (fun trigger -> moves resolved (touched trigger.Table) trigger)
                |> Async.Sequential

            match List.concat found with
            | [] -> ()
            | found ->
                let change = change found

                let enqueue =
                    CommitUnit.enqueue scheduler refused resolved runKey found.Head.Trigger.Table

                match scheduler () with
                | None -> do! enqueue change
                | Some jobs ->
                    let! listed = jobs.ListJobsUnderKey(resolved.ScopeId, GroundedNarrativeTrigger.HandlerName, runKey)

                    if not (alreadySaid runKey change listed) then
                        do! enqueue change
        }

        /// A unit's commits, each with what its run's record says.
        let flush (pending: CommitUnit.Pending<Held>) (resolved: ResolvedScope) = async {
            let mine, foreign = CommitUnit.split pending resolved

            for scopeId, held in foreign do
                let table = held.Commit.Watermark.TableId

                for trigger in triggersOf table do
                    refused trigger.RunKey table (CommitUnit.foreignReason resolved scopeId)

            let moving (history: bool) =
                mine
                |> List.filter (fun held -> held.History = history && DeliveryTrigger.moved held.Commit)

            let tablesOf (commits: Held list) =
                commits |> List.map _.Commit.Watermark.TableId |> Set.ofList

            let delivered = moving false
            let movedTables = tablesOf delivered
            let loadedTables = tablesOf (moving true)

            /// Where the table's delivered commits begin: none when one replaced the
            /// whole table.
            let touched (table: string) : int64 option =
                let froms =
                    delivered
                    |> List.filter (fun held -> held.Commit.Watermark.TableId = table)
                    |> List.map _.From

                if List.isEmpty froms || List.exists Option.isNone froms then
                    None
                else
                    froms |> List.choose id |> List.min |> Some

            for trigger in triggers do
                if loadedTables.Contains trigger.Table && not (movedTables.Contains trigger.Table) then
                    refused
                        trigger.RunKey
                        trigger.Table
                        "the unit moved the table only by runs opened as a history load, so nothing was asked"

            for runKey, asked in
                triggers
                |> List.filter (fun trigger -> movedTables.Contains trigger.Table)
                |> List.groupBy _.RunKey do
                match! Async.Catch(ask resolved touched runKey asked) with
                | Choice1Of2() -> ()
                | Choice2Of2 ex -> refused runKey asked.Head.Table (sprintf "asking threw (%s)" ex.Message)
        }

        let pendingOfUnit = CommitUnit.pendingOfUnit accessor logger flush

        { new IFactTableWriter with
            member _.OpenRun(scope, tableId, ?provenance, ?options) =
                inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

            member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)

            member _.Commit(scope, runId) = async {
                let! result = inner.Commit(scope, runId)

                match result with
                | Error _ -> ()
                | Ok commit ->
                    let table = commit.Watermark.TableId

                    match triggersOf table with
                    | [] -> ()
                    | watching ->
                        try
                            match pendingOfUnit () with
                            | Some pending ->
                                // A commit that moved nothing is never asked about,
                                // so only one that moved reads its run's record.
                                let! history, from = async {
                                    if not (DeliveryTrigger.moved commit) then
                                        return false, None
                                    else
                                        match! FactTableRunObservation.observe inner scope table runId with
                                        | Ok(Some observed) ->
                                            let options = observed.Record.Options

                                            return
                                                options.History,
                                                options.Slice
                                                |> Option.map (fun slice -> (Instant.ofDateTime slice.From).Ticks)
                                        | Ok None -> return false, None
                                        | Error error ->
                                            for trigger in watching do
                                                refused
                                                    trigger.RunKey
                                                    table
                                                    (sprintf
                                                        "its run could not be read (%s), so it is asked about as a delivery"
                                                        (FactTableWriteError.describe error))

                                            return false, None
                                }

                                pending.Add(
                                    scope.ScopeId,
                                    {
                                        Commit = commit
                                        History = history
                                        From = from
                                    }
                                )
                            | None ->
                                for trigger in watching do
                                    refused
                                        trigger.RunKey
                                        table
                                        "the commit is off the request path and outside any delivery, so no resolved scope can carry the run"
                        with ex ->
                            for trigger in watching do
                                refused trigger.RunKey table (sprintf "the commit could not be held (%s)" ex.Message)

                return result
            }

            member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)
            member _.Runs(scope, tableId) = inner.Runs(scope, tableId)
            member _.Status(scope, tableId) = inner.Status(scope, tableId)
          interface IFactTableOrphanSweep with
              member _.SweepOrphans(scope) = FactTableOrphanSweep.sweep inner scope
          interface IFactTableRunObservation with
              member _.Observe(scope, tableId, runId) =
                  FactTableRunObservation.observe inner scope tableId runId

              member _.RunKeys(scope, tableId) =
                  FactTableRunObservation.keys inner scope tableId

              member _.RunRecords(scope, tableId, runIds) =
                  FactTableRunObservation.records inner scope tableId runIds
        }