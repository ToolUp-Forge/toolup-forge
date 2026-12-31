// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Collections.Generic
open System.Text.Json
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

// ─── FactBrowseHandler ───────────────────────────────────────────────
//
// The server side of `IFactBrowseApi`: the tables a scope holds, their
// run history, one run's largest movers, paged drill-down rows, one
// fact's provenance and one metric's series over a period
// range — every one a bounded answer, and every served fact judged at the
// `FactBrowse` egress door.
//
// **The drill-down IS the population tool's read.** A page is answered
// by `IFactStore.QueryPopulation` with `TopK` set to the end of the
// requested window, gated through `PopulationDisclosure.fold` exactly as
// `PopulationQueryTool.executeWith` gates its ranking, and then sliced to
// the window. So page `p` of size `n` serves ranks `p·n+1 … (p+1)·n` of
// precisely the ranking the tool returns for `top_k = (p+1)·n`, and the
// population summary beside it is the tool's, suppressed on the same
// condition. The only thing the browse read adds to the question is the
// table's own method lineage (`OneMethod`), so the rows are the table's
// rows and no other producer's.
//
// **What reaches the client.** Row counts, run counts, change counts and
// freshness are existence-level and always ride. Values — a row's
// rendering, a mover's previous and current value, the population's
// magnitudes, a fact's supersession chain — ride only after the gate
// admitted the fact that carries them. A withheld row is absent from the
// page; the page reports a count grouped by policy, never a value, a
// subject or an id.
//
// **Judged over what was read.** Each read hands the gate,
// in its held form, the facts it has just taken from the store in this
// scope and this request, so a served fact is downloaded once — never
// again at the gate. The verdicts and audit are the id form's. The series
// read goes further: it answers from the metric surface's rows
// and hands the gate those rows, so a chart downloads no fact at all.
//
// **Per run, never per fact.** `withFactBrowse` also decorates the
// composed `IFactTableWriter` so that a committed run publishes ONE
// notification to its scope, carrying the run's counts. Nothing in this
// file notifies per fact.
//
// GP 12: identity by value (strings and records), async at every
// boundary, failure as data (`Result<_, string>` naming the refusal),
// stateless between calls (every answer is read from the stores), the
// scope is the shard key, and no timing primitive beyond the injected
// clock the freshness derivations read.

/// One head of a series read, from whichever form the store
/// returned it in: a fact (`Fact`), or a surface row with the head the gate
/// judges it by (`Row`). The point mapping reads only these fields, so a
/// point is the same whichever form it came from.
type internal SeriesHead = {
    FactId: string
    Subject: SubjectRef
    PeriodFrom: DateTime
    PeriodTo: DateTime
    Label: string option
    Value: FactValue
    AsOf: DateTime
    /// The fact, when the head was read as one.
    Fact: Fact option
    /// The gate's row, when the head was read as a surface row. A row whose
    /// classification does not parse has none, and is denied as an id the
    /// read holds nothing for.
    Row: HeldFactRow option
}

module internal SeriesHead =

    let ofFact (f: Fact) : SeriesHead = {
        FactId = f.FactId
        Subject = f.Subject
        PeriodFrom = Instant.toDateTime f.Period.From
        PeriodTo = Instant.toDateTime f.Period.To
        Label = f.Period.Label
        Value = f.Value
        AsOf = Instant.toDateTime f.AsOf
        Fact = Some f
        Row = None
    }

    let ofRow (metric: string) (r: FactSurfaceRow) : SeriesHead = {
        FactId = r.Member.FactId
        Subject = r.Member.Subject
        PeriodFrom = r.Member.PeriodFrom
        PeriodTo = r.Member.PeriodTo
        Label = r.Label
        Value = r.Value
        AsOf = r.Member.AsOf
        Fact = None
        Row = HeldFactRow.ofSurfaceRow metric r
    }

/// The registered views a series may read in place of its table's metric
/// column (`FactSeriesQuery.View`). The browse resolves a view-sourced series
/// through it; `ViewRegistry.seriesReader` is the implementation, over the
/// views a deployment registers.
type IFactViewSeriesReader =
    /// The series `request` asks of the view `source` names, every slice read
    /// through `readSlice`, the browse's own gated slice read for the caller,
    /// at `readAt`: a refusal names what to repair.
    abstract ReadSeries:
        readSlice: (FactSliceQuery -> Async<Result<FactSlice, string>>) *
        readAt: DateTime *
        request: FactSeriesQuery *
        source: FactSeriesViewSource ->
            Async<Result<FactSeries, string>>

/// One table as a view's evaluation reads it on the server: the slice query,
/// naming the metric columns the view reads, the metrics whose ranking
/// columns it reads, which alone are ranked, and the period grain its heads
/// are summed into before the view sees them.
type internal FactViewTableRead = {
    /// The slice to read. Its `Metrics` names the columns the view reads.
    Slice: FactSliceQuery
    /// The metrics whose ranking columns the view reads.
    Ranked: string list
    /// The period grain the slice's rows sit at (`FactPeriodGrain`):
    /// `Native` reads the table's own periods.
    Grain: string
    /// The read carries the table's rows and the view reads none of its
    /// values: `Slice.Metrics` names one metric only so the slice has rows.
    /// At a coarser grain that metric is not checked for adding up, and a
    /// bucket of one that does not add up holds no number.
    RowsOnly: bool
}

/// One table's read, held before the gate: nothing of it is judged, charged
/// or audited until `Judge` is asked, which gives the slice.
type internal FactViewHeldSlice = {
    /// Whether every metric read has the same rows under the same headings:
    /// subject, period and period label. Where one has not, its own read
    /// holds other rows than the slice, or heads them by another label, so a
    /// column reading it is not answered from the slice.
    SameRows: Lazy<bool>
    /// The gate over the read's heads, and the slice they are encoded as. Each
    /// call asks the gate again, which charges and audits it as a new read.
    Judge: unit -> Async<Result<FactSlice, string>>
    /// The held read of [`from`, `until`), a range inside this one's, taken
    /// from the heads held here: the same heads in the same order as a read
    /// of that range alone holds, so its `Judge` asks the gate what that
    /// read's would. `None` for a read that holds sums, whose heads the
    /// narrower range would sum again.
    Within: DateTime * DateTime -> FactViewHeldSlice option
}

/// The reads a view's evaluation makes on the server, for one caller.
/// `Shape` answers a table's declared metrics (with their display formats
/// and roll-ups) and the subject levels its slice carries, from the
/// declarations alone; `Read` reads one table's slice under the caller's
/// gate, ranking only `Ranked`, bounded by
/// `FactBrowseHandler.MaxViewInputCells` rather than the browser's
/// `FactBrowseApi.MaxSliceCells`. Never served to a client.
type internal FactViewInputs = {
    Shape: string -> Result<FactSliceMetric list * string list, string>
    Read: FactViewTableRead -> Async<Result<FactSlice, string>>
    /// `Read` of a view's own table, given the subject depth of its
    /// pipeline's leading roll-up or why it has none: the store's grouped
    /// result answers the roll-up where the browse takes it.
    ReadLeading: FactViewTableRead -> Result<int, string> -> Async<Result<FactSlice, string>>
    /// `Read` (given `None`) or `ReadLeading`, for several drawn columns at
    /// once, held before the gate.
    ReadTogether: FactViewTableRead -> Result<int, string> option -> Async<Result<FactViewHeldSlice, string>>
    /// Why `Read` refuses a table read before reading anything: a metric it
    /// would sum into a coarser grain does not add up.
    Unsummable: FactViewTableRead -> string option
    /// The registry's definition of a metric id, or `None`: what a view's
    /// drawn column renders by, its currency included.
    Metric: string -> MetricDefinition option
}

/// A view series reader that reads its tables through `FactViewInputs`: the
/// browse asks a reader offering it, and reads any other through
/// `IFactViewSeriesReader.ReadSeries` and the browser slice.
/// `ViewRegistry.seriesReader` offers it; a decorator over one does not,
/// unless it says so itself.
type internal IFactViewInputSeriesReader =
    abstract ReadSeriesFrom:
        inputs: FactViewInputs * readAt: DateTime * request: FactSeriesQuery * source: FactSeriesViewSource ->
            Async<Result<FactSeries, string>>

    /// The series of each column `request` names of the view `source` names,
    /// in the order named, each as `ReadSeriesFrom` answers it alone: from one
    /// read of the view's tables and one evaluation where that is what the
    /// columns' own reads would hold, and otherwise by its own read. The
    /// caller asks it only of a gate that may judge the columns together.
    abstract ReadSeriesColumnsFrom:
        inputs: FactViewInputs * readAt: DateTime * request: FactSeriesColumnsQuery * source: FactSeriesViewSource ->
            Async<FactSeriesColumn list>

/// The fact browse read surface over explicit dependencies, and its
/// composition.
module FactBrowseHandler =

    /// What the browse handler reads. Resolved per request from DI by the
    /// `HttpContext` adapter; constructed directly by tests.
    type FactBrowseDeps = {
        /// The declared fact tables.
        Tables: IFactTableRegistry
        /// The composed table writer — the run records and table standing.
        /// `None` when no writer is composed: every table then reads as
        /// never refreshed.
        Writer: IFactTableWriter option
        /// The fact store — the population read and point reads.
        Store: IFactStore
        /// The disclosure gate every served fact passes, at `FactBrowse`, in
        /// its held form: each read hands the gate the facts it
        /// has just read from `Store`, so a fact is downloaded once, not
        /// again at the gate. `FactDisclosureGate.held` gives the held form
        /// of any `IFactDisclosureGate`.
        Gate: IHeldFactDisclosureGate
        /// The metric registry: display formats, staleness policies and
        /// the hierarchy levels a table sits at.
        Registry: IMetricRegistry option
        /// The clock freshness is derived against.
        Clock: unit -> DateTime
        /// The registered views a series may read. `None` when the deployment
        /// registers none: a view-sourced series is then refused by name.
        Views: IFactViewSeriesReader option
    }

    /// `inner` asked at `surface` whichever door a read names — the browse
    /// reads ask at `FactBrowse`, and a reader whose answer is a tool result
    /// (the render tools, `evaluate_pipeline`) is judged at `FactToolResult`.
    /// The row form is offered exactly when `inner` offers it, so a read keeps
    /// its one-download path and a decorator is never bypassed.
    let atSurface (surface: FactEgressSurface) (inner: IHeldFactDisclosureGate) : IHeldFactDisclosureGate =
        match inner with
        | :? IHeldFactRowDisclosureGate as rows ->
            { new IHeldFactDisclosureGate with
                member _.CheckHeld(scope, principal, _, factIds, held) =
                    inner.CheckHeld(scope, principal, surface, factIds, held)
              interface IHeldFactRowDisclosureGate with
                  member _.CheckHeldRows(scope, principal, _, factIds, held) =
                      rows.CheckHeldRows(scope, principal, surface, factIds, held)
            }
        | _ ->
            { new IHeldFactDisclosureGate with
                member _.CheckHeld(scope, principal, _, factIds, held) =
                    inner.CheckHeld(scope, principal, surface, factIds, held)
            }

    // ── Projections ──────────────────────────────────────────────

    let private freshnessLabel (freshness: FactTableFreshness) : string * int64 option =
        match freshness with
        | FactTableFreshness.NeverRefreshed -> "never-refreshed", None
        | FactTableFreshness.Fresh _ -> "fresh", None
        | FactTableFreshness.Stale(_, overdueBy) -> "stale", Some(int64 overdueBy.TotalSeconds)

    let private outcomeLabel (outcome: FactTableRunOutcome) : string * string option =
        match outcome with
        | FactTableRunOutcome.InProgress -> "in-progress", None
        | FactTableRunOutcome.Succeeded -> "succeeded", None
        | FactTableRunOutcome.Failed reason -> "failed", Some reason
        | FactTableRunOutcome.Discarded reason -> "discarded", Some reason

    let private statusLabel (status: FactTableRunStatus) : string =
        match status with
        | FactTableRunStatus.Open -> "open"
        | FactTableRunStatus.Committed _ -> "committed"
        | FactTableRunStatus.Rejected _ -> "rejected"
        | FactTableRunStatus.Abandoned _ -> "abandoned"

    let private tableDisclosureLabel (d: FactTableDisclosure) : string =
        match d with
        | FactTableDisclosure.Surfaceable -> "Surfaceable"
        | FactTableDisclosure.Internal -> "Internal"
        | FactTableDisclosure.Restricted policy -> sprintf "Restricted(%s)" policy

    /// The method every fact a table's run writes carries — the writer's
    /// `Computed(producingOperation, "v<schemaVersion>", tableId)`. The
    /// drill-down reads this lineage and no other.
    let tableMethod (table: FactTableDefinition) : MethodRef =
        Computed(table.ProducingOperation, sprintf "v%d" table.SchemaVersion, table.Id)

    /// The trigger reference the writer stamps on every fact of a run.
    let runTrigger (tableId: string) (runId: string) : string =
        sprintf "fact-table-run:%s/%s" tableId runId

    /// The table and run a fact's trigger reference names, when a declared
    /// table's run wrote it.
    let private tableRunOf (triggerRef: string option) : (string * string) option =
        match triggerRef with
        | Some trigger when trigger.StartsWith "fact-table-run:" ->
            let rest = trigger.Substring "fact-table-run:".Length
            let slash = rest.LastIndexOf '/'

            if slash > 0 && slash < rest.Length - 1 then
                Some(rest.Substring(0, slash), rest.Substring(slash + 1))
            else
                None
        | _ -> None

    /// The description the browse serves for `table`, on the detail and
    /// (within its bound) the listing alike: `FactBrowseApi.describedFor`
    /// over the declared description and the columns' classifications.
    let private described (deps: FactBrowseDeps) (table: FactTableDefinition) : string option =
        FactBrowseApi.describedFor
            (FactTableRegistry.tryDescription deps.Tables table.Id
             |> Option.map _.Description)
            (table.Columns
             |> List.map (fun column ->
                 FactTableDefinition.columnDisclosure table column = FactTableDisclosure.Surfaceable))

    let private listing
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        : Async<FactTableListing> =
        async {
            let declaringModule = deps.Tables.DeclaringModule table.Id |> Option.defaultValue ""

            let blank = {
                TableId = table.Id
                Module = declaringModule
                Metrics = FactTableDefinition.metrics table
                Hierarchy = table.Hierarchy
                Level = table.Level
                PeriodGrain = sprintf "%A" table.PeriodGrain
                HistoryMode = sprintf "%A" table.HistoryMode
                RowCount = None
                LastRefreshedAt = None
                Freshness = "never-refreshed"
                OverdueBySeconds = None
                LatestRunOutcome = None
                LatestRunReason = None
                RunStamp = None
                Description = FactBrowseApi.listingDescription (described deps table)
            }

            match deps.Writer with
            | None -> return blank
            | Some writer ->
                match! writer.Status(scope, table.Id) with
                | Error e ->
                    return {
                        blank with
                            Freshness = "unavailable"
                            LatestRunReason = Some(FactTableWriteError.describe e)
                    }
                | Ok status ->
                    let freshness, overdue = freshnessLabel status.Freshness
                    let outcome = status.LatestRunOutcome |> Option.map outcomeLabel

                    return {
                        blank with
                            RowCount = status.LastCommit |> Option.map _.RowCount
                            LastRefreshedAt = status.LastCommit |> Option.map _.Watermark.CommittedAt
                            RunStamp = status.LastCommit |> Option.map (fun c -> FactTableWatermark.render c.Watermark)
                            Freshness = freshness
                            OverdueBySeconds = overdue
                            LatestRunOutcome = outcome |> Option.map fst
                            LatestRunReason = outcome |> Option.bind snd
                    }
        }

    let private runView (table: FactTableDefinition) (now: DateTime) (run: FactTableRunRecord) : FactTableRunView =
        let outcome, reason = outcomeLabel (FactTableRun.outcome table now run)

        let commit =
            match run.Status with
            | FactTableRunStatus.Committed c -> Some c
            | _ -> None

        {
            RunId = run.RunId
            OpenedAt = run.OpenedAt
            Status = statusLabel run.Status
            Outcome = outcome
            Reason = reason
            StagedRows = run.StagedRows
            RowsWritten = commit |> Option.map _.RowCount
            FactsWritten = commit |> Option.map _.FactsWritten
            Sequence = commit |> Option.map _.Watermark.Sequence
            CommittedAt = commit |> Option.map _.Watermark.CommittedAt
            Change =
                commit
                |> Option.map (fun c -> {
                    New = c.Change.New
                    Changed = c.Change.Changed
                    Unchanged = c.Change.Unchanged
                    Removed = c.Change.Removed
                    MoverCount = List.length c.Change.LargestMovers
                })
        }

    let private declared (deps: FactBrowseDeps) (tableId: string) : Result<FactTableDefinition, string> =
        match deps.Tables.TryGetTable tableId with
        | Some table -> Ok table
        | None -> Error(sprintf "No fact table '%s' is declared in this deployment." tableId)

    let private displayFormatOf (deps: FactBrowseDeps) (metric: string) : string =
        deps.Registry
        |> Option.bind (fun r -> r.TryGetMetric metric)
        |> Option.map (fun d -> DisplayFormatText.ofFormat d.DisplayFormat)
        |> Option.defaultValue ""

    /// The roll-up the registry declares for `metric`, as the browse wire
    /// spells it (`FactRollUp`).
    let private rollUpOf (deps: FactBrowseDeps) (metric: string) : string =
        match
            deps.Registry
            |> Option.bind (fun r -> r.TryGetMetric metric)
            |> Option.bind _.RollUp
        with
        | Some(RollUp.Additive _) -> FactRollUp.Additive
        | Some RollUp.NonAdditive -> FactRollUp.NonAdditive
        | None -> FactRollUp.Undeclared

    /// The rendering of a value of `metric`, as the registry declares it.
    let private renderOf (deps: FactBrowseDeps) (metric: string) : FactValue -> string =
        FactRendering.renderFor (deps.Registry |> Option.bind (fun r -> r.TryGetMetric metric))

    let private stalenessOf (deps: FactBrowseDeps) (metric: string) : StalenessPolicy =
        deps.Registry
        |> Option.bind (fun r -> r.TryGetMetric metric)
        |> Option.map _.Staleness
        |> Option.defaultValue UntilSuperseded

    /// One gate call over the facts a read has just taken from the store,
    /// in this scope and this request — the held form's contract.
    let private checkHeld
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (facts: Fact list)
        : Async<Map<string, FactDisclosureVerdict>> =
        if List.isEmpty facts then
            async.Return Map.empty
        else
            deps.Gate.CheckHeld(scope, principal, FactBrowse, facts |> List.map _.FactId |> List.distinct, facts)

    /// `checkHeld` as a total verdict: an id the gate returned nothing for is
    /// denied, so the door never fails open.
    let private judge
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (facts: Fact list)
        : Async<string -> FactDisclosureVerdict> =
        async {
            let! verdicts = checkHeld deps scope principal facts
            return FactDisclosureGate.verdictFor verdicts
        }

    /// The row form of `judge`: one gate call over the rows a
    /// series read has just taken from the store's surface, in this scope
    /// and this request. An id the gate returned nothing for is denied.
    let private judgeRows
        (gate: IHeldFactRowDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (factIds: string list)
        (held: HeldFactRow list)
        : Async<string -> FactDisclosureVerdict> =
        async {
            let! verdicts =
                if List.isEmpty factIds then
                    async.Return Map.empty
                else
                    gate.CheckHeldRows(scope, principal, FactBrowse, List.distinct factIds, held)

            return FactDisclosureGate.verdictFor verdicts
        }

    let private withheldCounts (policies: string list) : FactWithheldCount list =
        policies
        |> List.countBy id
        |> List.sortBy fst
        |> List.map (fun (policyRef, count) -> { PolicyRef = policyRef; Count = count })

    /// A fact's freshness under its metric's staleness policy; `isCurrent` is
    /// whether it is its lineage's head, which an `UntilSuperseded` metric
    /// reads as fresh and a superseded fact never is.
    let private freshnessOf (staleness: StalenessPolicy) (now: DateTime) (asOf: DateTime) (isCurrent: bool) : string =
        match Freshness.deriveAt staleness (Instant.ofDateTime asOf) isCurrent (Instant.ofDateTime now) with
        | FactFreshness.Fresh -> "fresh"
        | FactFreshness.Stale _ -> "stale"

    let private rowOf (deps: FactBrowseDeps) (now: DateTime) (rank: int) (isCurrent: bool) (fact: Fact) : FactRowView =
        let metric = fact.Metric |> fun (MetricRef m) -> m

        let freshness =
            freshnessOf (stalenessOf deps metric) now (Instant.toDateTime fact.AsOf) isCurrent

        {
            Rank = rank
            FactId = fact.FactId
            Subject = Fact.subjectRendering fact.Subject
            SubjectPath = fact.Subject.Path
            Rendering = renderOf deps metric fact.Value
            PeriodFrom = Instant.toDateTime fact.Period.From
            PeriodTo = Instant.toDateTime fact.Period.To
            PeriodLabel = fact.Period.Label
            AsOf = Instant.toDateTime fact.AsOf
            Freshness = freshness
        }

    // ── The seven reads ──────────────────────────────────────────

    /// Every declared table with its standing, ordered by table id.
    let listTables (deps: FactBrowseDeps) (scope: ResolvedScope) : Async<Result<FactTableListing list, string>> = async {
        let! rows =
            deps.Tables.Tables
            |> List.sortBy _.Id
            |> List.map (listing deps scope)
            |> Async.Sequential

        return Ok(List.ofArray rows)
    }

    /// A table's detail beside the listing row `listTables` read for it: the
    /// declaration and its description, with no further read, so its
    /// `RunDays` are empty (the run history is not read). Public so the
    /// table listing tool (`FactTablesTool`) projects the rows `listTables`
    /// answered rather than reading each table's standing a second time.
    let detailOf (deps: FactBrowseDeps) (table: FactTableDefinition) (row: FactTableListing) : FactTableDetail =
        let description = FactTableRegistry.tryDescription deps.Tables table.Id

        let columnDescription (metric: string) =
            description
            |> Option.bind (fun d -> d.Columns |> List.tryFind (fun (m, _) -> m = metric) |> Option.map snd)

        {
            Listing = row
            Columns =
                table.Columns
                |> List.map (fun column -> {
                    Metric = column.Metric
                    Shape = sprintf "%A" column.Shape
                    Disclosure = tableDisclosureLabel (FactTableDefinition.columnDisclosure table column)
                    Description = columnDescription column.Metric
                })
            ProducingOperation = table.ProducingOperation
            SchemaVersion = table.SchemaVersion
            RefreshCadenceSeconds = int64 table.RefreshCadence.TotalSeconds
            Requirement = sprintf "%A" table.Requirement
            Description = described deps table
            RunDays = []
            AsOfDay = None
        }

    /// A table's run keys as the writer keeps them, newest first: what a run
    /// listing is ordered, paged and dated by, read without a run record.
    /// `Ok []` with no writer composed.
    let private keysOf
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (tableId: string)
        : Async<Result<FactTableRunKey list, string>> =
        async {
            match deps.Writer with
            | None -> return Ok []
            | Some writer ->
                let! keys = FactTableRunObservation.keys writer scope tableId
                return keys |> Result.mapError FactTableWriteError.describe
        }

    /// The records of the named runs, read by their ids. `Ok []` with no
    /// writer composed.
    let private recordsOf
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (tableId: string)
        (runIds: string list)
        : Async<Result<FactTableRunRecord list, string>> =
        async {
            match deps.Writer, runIds with
            | None, _
            | _, [] -> return Ok []
            | Some writer, _ ->
                let! records = FactTableRunObservation.records writer scope tableId runIds
                return records |> Result.mapError FactTableWriteError.describe
        }

    let private committedOf (run: FactTableRunRecord) : FactTableCommit option =
        match run.Status with
        | FactTableRunStatus.Committed c -> Some c
        | _ -> None

    /// The UTC days a run of `table` committed on, newest first. None for a
    /// `Replace` table, which keeps only its latest run.
    let private runDaysOf (table: FactTableDefinition) (keys: FactTableRunKey list) : DateTime list =
        match table.HistoryMode with
        | FactTableHistoryMode.Replace -> []
        | _ ->
            keys
            |> List.choose _.Committed
            |> List.map (fst >> FactBrowseApi.dayOf)
            |> List.distinct
            |> List.sortDescending

    /// The refusal of an as-of read, or `None` when `table` can be read as of
    /// `day`. A `Replace` table keeps only its latest run, and a day with no
    /// committed run has nothing to answer; either is refused, never
    /// answered with the current run.
    let private asOfRefusal (table: FactTableDefinition) (runDays: DateTime list) (day: DateTime) : string option =
        match table.HistoryMode with
        | FactTableHistoryMode.Replace ->
            Some(
                sprintf
                    "Table '%s' keeps only its latest run (history mode Replace), so it cannot be read as of %s."
                    table.Id
                    (FactBrowseApi.dayText day)
            )
        | _ when not (List.contains (FactBrowseApi.dayOf day) runDays) ->
            Some(
                sprintf
                    "Table '%s' has no committed run on %s, so it cannot be read as of that day."
                    table.Id
                    (FactBrowseApi.dayText day)
            )
        | _ -> None

    /// The runs a listing row's standing at `at` is read from: the last run
    /// committed by then, and the last run opened by then.
    let private standingRunsAt (keys: FactTableRunKey list) (at: DateTime) : string option * string option =
        let lastCommit =
            keys
            |> List.choose (fun k ->
                k.Committed
                |> Option.map (fun (committedAt, sequence) -> k, committedAt, sequence))
            |> List.filter (fun (_, committedAt, _) -> committedAt <= at)
            |> List.sortBy (fun (_, _, sequence) -> sequence)
            |> List.tryLast
            |> Option.map (fun (k, _, _) -> k.RunId)

        let latest =
            keys
            |> List.filter (fun k -> k.OpenedAt <= at)
            |> List.sortBy _.OpenedAt
            |> List.tryLast
            |> Option.map _.RunId

        lastCommit, latest

    /// A listing row's standing as it stood at `at`, from the run last
    /// committed by then and the run last opened by then: freshness against
    /// the cadence at `at`, and that run's outcome.
    let private standingAt
        (table: FactTableDefinition)
        (lastCommitted: FactTableRunRecord option)
        (latest: FactTableRunRecord option)
        (at: DateTime)
        (row: FactTableListing)
        : FactTableListing =
        let lastCommit = lastCommitted |> Option.bind committedOf

        let freshness, overdue =
            FactTableFreshness.derive table.RefreshCadence at (lastCommit |> Option.map _.Watermark.CommittedAt)
            |> freshnessLabel

        let outcome =
            latest
            |> Option.map (fun run -> outcomeLabel (FactTableRun.outcome table at run))

        {
            row with
                RowCount = lastCommit |> Option.map _.RowCount
                LastRefreshedAt = lastCommit |> Option.map _.Watermark.CommittedAt
                RunStamp = lastCommit |> Option.map (fun c -> FactTableWatermark.render c.Watermark)
                Freshness = freshness
                OverdueBySeconds = overdue
                LatestRunOutcome = outcome |> Option.map fst
                LatestRunReason = outcome |> Option.bind snd
        }

    /// One table's declaration and standing, with the days it can be read
    /// as of.
    let getTable
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (tableId: string)
        : Async<Result<FactTableDetail, string>> =
        async {
            match declared deps tableId with
            | Error e -> return Error e
            | Ok table ->
                let! row = listing deps scope table

                match! keysOf deps scope tableId with
                | Error e -> return Error e
                | Ok keys ->
                    return
                        Ok {
                            detailOf deps table row with
                                RunDays = runDaysOf table keys
                        }
        }

    /// One table's declaration and its standing at the close of a UTC day
    /// the table has a committed run on. Any other day is refused.
    let getTableAsOf
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (tableId: string, day: DateTime)
        : Async<Result<FactTableDetail, string>> =
        async {
            match declared deps tableId with
            | Error e -> return Error e
            | Ok table ->
                match! keysOf deps scope tableId with
                | Error e -> return Error e
                | Ok keys ->
                    let runDays = runDaysOf table keys

                    match asOfRefusal table runDays day with
                    | Some refusal -> return Error refusal
                    | None ->
                        let at = FactBrowseApi.closeOfDay day
                        let lastCommitId, latestId = standingRunsAt keys at

                        match!
                            recordsOf deps scope tableId (List.choose id [ lastCommitId; latestId ] |> List.distinct)
                        with
                        | Error e -> return Error e
                        | Ok records ->
                            let named id =
                                id |> Option.bind (fun id -> records |> List.tryFind (fun r -> r.RunId = id))

                            let! row = listing deps scope table

                            return
                                Ok {
                                    detailOf deps table (standingAt table (named lastCommitId) (named latestId) at row) with
                                        RunDays = runDays
                                        AsOfDay = Some(FactBrowseApi.dayOf day)
                                }
        }

    /// One page of a table's run history, most recently opened first. The
    /// page reads the records it shows and no other.
    let listRuns
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (tableId: string, page: int, pageSize: int)
        : Async<Result<FactRunPage, string>> =
        async {
            match declared deps tableId with
            | Error e -> return Error e
            | Ok table ->
                let size = FactBrowseApi.clampPageSize pageSize
                let index = FactBrowseApi.clampPage page

                let empty = {
                    TableId = tableId
                    Runs = []
                    Page = index
                    PageSize = size
                    MaxPageSize = FactBrowseApi.MaxPageSize
                    TotalRuns = 0
                }

                match! keysOf deps scope tableId with
                | Error e -> return Error e
                | Ok keys ->
                    let shown =
                        keys
                        |> List.skip (min (List.length keys) (index * size))
                        |> List.truncate size
                        |> List.map _.RunId

                    match! recordsOf deps scope tableId shown with
                    | Error e -> return Error e
                    | Ok runs ->
                        let now = deps.Clock().ToUniversalTime()

                        return
                            Ok {
                                empty with
                                    TotalRuns = List.length keys
                                    Runs = runs |> List.map (runView table now)
                            }
        }

    let private subjectPathOf (hierarchy: string) (subjectText: string) : string list option =
        let prefix = hierarchy + "/"

        if subjectText.StartsWith prefix then
            let rest = subjectText.Substring prefix.Length

            if rest = "" then
                Some []
            else
                Some(rest.Split '>' |> List.ofArray)
        else
            None

    let private periodText (period: TemporalExtent) : string =
        match period.Label with
        | Some label -> label
        | None ->
            sprintf
                "%s..%s"
                ((Instant.toDateTime period.From).ToString("o"))
                ((Instant.toDateTime period.To).ToString("o"))

    /// One committed run's largest movers. Each mover names a cell the run
    /// rewrote; it is served only when the gate admits BOTH the run's fact
    /// for that cell and the fact it replaced, since the mover carries both
    /// values. A mover whose facts cannot be found is withheld, never
    /// served on the run record's word.
    let getRunMovers
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (tableId: string, runId: string)
        : Async<Result<FactRunMovers, string>> =
        async {
            match declared deps tableId, deps.Writer with
            | Error e, _ -> return Error e
            | Ok _, None -> return Error "No fact table writer is composed in this deployment."
            | Ok table, Some writer ->
                match! writer.Runs(scope, tableId) with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok runs ->
                    match runs |> List.tryFind (fun r -> r.RunId = runId) with
                    | None -> return Error(sprintf "Table '%s' has no run '%s'." tableId runId)
                    | Some run ->
                        match run.Status with
                        | FactTableRunStatus.Committed commit ->
                            let trigger = runTrigger tableId runId
                            let method = tableMethod table

                            // Resolve each mover to (current, previous) facts.
                            let! resolved =
                                commit.Change.LargestMovers
                                |> List.map (fun mover -> async {
                                    match subjectPathOf table.Hierarchy mover.Subject with
                                    | None -> return mover, None
                                    | Some path ->
                                        let query: FactQuery = {
                                            FactQuery.all with
                                                Subject =
                                                    Some {
                                                        Hierarchy = table.Hierarchy
                                                        Path = path
                                                    }
                                                Metric = Some(MetricRef mover.Metric)
                                                Method = Some method
                                                IncludeSuperseded = true
                                        }

                                        let! history = deps.Store.Query(scope, query) |> FactStoreResult.orRaiseAsync

                                        let samePeriod =
                                            history |> List.filter (fun f -> periodText f.Period = mover.Period)

                                        let candidates = if List.isEmpty samePeriod then history else samePeriod

                                        let current =
                                            candidates
                                            |> List.filter (fun f -> f.Evidence.TriggerRef = Some trigger)
                                            |> List.sortByDescending _.AsOf
                                            |> List.tryHead

                                        let previous =
                                            current
                                            |> Option.bind (fun c ->
                                                candidates
                                                |> List.filter (fun f -> f.AsOf < c.AsOf && f.FactId <> c.FactId)
                                                |> List.sortByDescending _.AsOf
                                                |> List.tryHead)

                                        match current, previous with
                                        | Some c, Some p -> return mover, Some(c, p)
                                        | _ -> return mover, None
                                })
                                |> Async.Sequential

                            let held =
                                resolved
                                |> Array.toList
                                |> List.collect (fun (_, pair) ->
                                    match pair with
                                    | Some(c, p) -> [ c; p ]
                                    | None -> [])

                            let! verdictFor = judge deps scope principal held

                            let judged =
                                resolved
                                |> Array.toList
                                |> List.map (fun (mover, pair) ->
                                    match pair with
                                    | None -> mover, Error "unknown-fact"
                                    | Some(c, p) ->
                                        match verdictFor c.FactId, verdictFor p.FactId with
                                        | FactDisclosable, FactDisclosable -> mover, Ok()
                                        | FactNotDisclosable policy, _
                                        | _, FactNotDisclosable policy -> mover, Error policy)

                            let render (metric: string) (value: decimal) =
                                renderOf deps metric (Scalar(DecimalText.ofDecimal value))

                            let shown =
                                judged
                                |> List.choose (fun (mover, verdict) ->
                                    match verdict with
                                    | Ok() ->
                                        Some {
                                            FactMoverView.Metric = mover.Metric
                                            Subject = mover.Subject
                                            Period = mover.Period
                                            Previous = render mover.Metric mover.Previous
                                            Current = render mover.Metric mover.Current
                                            Delta = render mover.Metric mover.Delta
                                        }
                                    | Error _ -> None)

                            let withheld =
                                judged
                                |> List.choose (fun (_, verdict) ->
                                    match verdict with
                                    | Error policy -> Some policy
                                    | Ok() -> None)

                            return
                                Ok {
                                    TableId = tableId
                                    RunId = runId
                                    Movers = shown
                                    WithheldCount = List.length withheld
                                    Withheld = withheldCounts withheld
                                }
                        | _ -> return Error(sprintf "Run '%s' did not commit, so it has no movers." runId)
        }

    /// The population read a page of a drill-down of `table` makes, for a
    /// ranking `topK` deep, read at `asOf` (`None`: the current heads).
    let private pageQuery
        (deps: FactBrowseDeps)
        (table: FactTableDefinition)
        (request: FactRowQuery)
        (topK: int)
        (asOf: DateTime option)
        : PopulationQuery =
        let level =
            deps.Registry
            |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy)
            |> Option.bind (fun subject -> FactTableDefinition.levelDepth subject table.Level)

        {
            Metric = MetricRef request.Metric
            Hierarchy = table.Hierarchy
            Level = level
            PathPrefix =
                if List.isEmpty request.SubjectPrefix then
                    None
                else
                    Some request.SubjectPrefix
            PathAnyOf = None
            PathExclude = None
            PeriodOverlaps = None
            Threshold = None
            Ordering =
                match request.Direction with
                | TopOfRanking -> Descending
                | BottomOfRanking -> Ascending
            TopK = topK
            AsOf = asOf
            Methods = OneMethod(tableMethod table)
        }

    /// One page of a drill-down of `table`, read at `asOf` (`None`: the
    /// current heads).
    let private rankedPage
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (table: FactTableDefinition)
        (request: FactRowQuery)
        (asOf: DateTime option)
        : Async<Result<FactRowPage, string>> =
        async {
            let size = FactBrowseApi.clampPageSize request.PageSize
            let index = FactBrowseApi.clampPage request.Page
            let windowStart = index * size
            let windowEnd = windowStart + size
            let ceiling = PopulationQuery.MaxTopK

            let query = pageQuery deps table request (max 1 (min windowEnd ceiling)) asOf

            // The page's own read for this top-k: one gate call over every
            // rankable member of the population, so the magnitude
            // suppression below covers members ranked past the window as
            // well as in it.
            match! JudgedPopulation.read deps.Store (checkHeld deps scope principal) scope query with
            | Error refusal -> return Error(FactStoreError.describe refusal)
            | Ok judged ->
                let result = judged.Result
                let verdictFor = judged.VerdictFor
                let disclosed = JudgedPopulation.disclose judged
                let disclosure = disclosed.Disclosure
                // An as-of page is one day's view: its freshness is read
                // at the close of that day.
                let now = asOf |> Option.defaultWith (fun () -> deps.Clock().ToUniversalTime())

                let inWindow (rank: int) = rank > windowStart && rank <= windowEnd

                let rows =
                    disclosure.Disclosable
                    |> List.filter (fst >> inWindow)
                    |> List.map (fun (rank, fact) -> rowOf deps now rank true fact)

                let withheld =
                    result.Ranked
                    |> List.mapi (fun i fact -> i + 1, fact)
                    |> List.filter (fst >> inWindow)
                    |> List.choose (fun (_, fact) ->
                        match verdictFor fact.FactId with
                        | FactDisclosable -> None
                        | FactNotDisclosable policy -> Some policy)

                let stats = disclosed.Stats
                let render = renderOf deps request.Metric
                let renderStat = Option.map (DecimalText.ofDecimal >> Scalar >> render)

                return
                    Ok {
                        TableId = table.Id
                        Metric = request.Metric
                        Direction = request.Direction
                        SubjectPrefix = request.SubjectPrefix
                        Page = index
                        PageSize = size
                        MaxPageSize = FactBrowseApi.MaxPageSize
                        RankCeiling = ceiling
                        Rows = rows
                        WithheldCount = List.length withheld
                        Withheld = withheldCounts withheld
                        HasMore = result.Truncated && windowEnd < ceiling
                        ReachedRankCeiling = result.Truncated && windowEnd >= ceiling
                        Population = {
                            SubjectCount = stats.SubjectCount
                            FactCount = stats.FactCount
                            ComparableCount = stats.ComparableCount
                            NonComparableCount = stats.NonComparableCount
                            PeriodFrom = stats.PeriodFrom
                            PeriodTo = stats.PeriodTo
                            FreshCount = stats.Freshness.FreshCount
                            StaleCount = stats.Freshness.StaleCount
                            Methods =
                                stats.MethodMix
                                |> List.map (fun (identity, count) -> { Method = identity; FactCount = count })
                            Minimum = renderStat stats.Minimum
                            Maximum = renderStat stats.Maximum
                            Mean = renderStat stats.Mean
                            ValueStatisticsWithheld = disclosed.ValuesWithheld
                        }
                    }
        }

    /// One page of a drill-down — see the file header for why this is the
    /// population tool's read. A page read as of a day ranks the heads as
    /// they stood at the close of that day.
    let queryRows
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (request: FactRowQuery)
        : Async<Result<FactRowPage, string>> =
        async {
            match declared deps request.TableId with
            | Error e -> return Error e
            | Ok table when not (List.contains request.Metric (FactTableDefinition.metrics table)) ->
                return Error(sprintf "Table '%s' has no metric column '%s'." table.Id request.Metric)
            | Ok table ->
                match request.AsOfDay with
                | None -> return! rankedPage deps scope principal table request None
                | Some day ->
                    match! keysOf deps scope table.Id with
                    | Error e -> return Error e
                    | Ok keys ->
                        match asOfRefusal table (runDaysOf table keys) day with
                        | Some refusal -> return Error refusal
                        | None ->
                            return! rankedPage deps scope principal table request (Some(FactBrowseApi.closeOfDay day))
        }

    /// The periods the population of a drill-down covers: the page's own
    /// `Population.PeriodFrom` and `PeriodTo`, refused where the page is
    /// refused. A store that records the coverage of the current population
    /// answers it without the ranking (`IFactCoverageRead`, through any
    /// decorator above it); every other
    /// question is answered by reading the page.
    let queryCoverage
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (request: FactRowQuery)
        : Async<Result<FactCoverage, string>> =
        async {
            let covered (from: DateTime option) (until: DateTime option) = {
                TableId = request.TableId
                Metric = request.Metric
                SubjectPrefix = request.SubjectPrefix
                PeriodFrom = from
                PeriodTo = until
            }

            let! recorded = async {
                match request.AsOfDay, declared deps request.TableId with
                | None, Ok table when List.contains request.Metric (FactTableDefinition.metrics table) ->
                    return! FactCoverageRead.over deps.Store scope (pageQuery deps table request 1 None)
                | _ -> return None
            }

            match recorded with
            | Some range -> return Ok(covered (Option.map fst range) (Option.map snd range))
            | None ->
                let! page = queryRows deps scope principal request

                return
                    page
                    |> Result.map (fun page -> covered page.Population.PeriodFrom page.Population.PeriodTo)
        }

    /// One fact by id and its supersession chain, each step gated. A fact
    /// the viewer may not see is refused naming the policy, never the value.
    let getFact
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (factId: string)
        : Async<Result<FactDetailView, string>> =
        async {
            match! deps.Store.Get(scope, factId) with
            | Error fault -> return Error(FactStoreError.describe fault)
            | Ok None -> return Error "No fact with that id is visible in this scope."
            | Ok(Some fact) ->
                match! deps.Store.QuerySupersessionChain(scope, factId) with
                | Error fault -> return Error(FactStoreError.describe fault)
                | Ok chain ->
                    let! verdictFor = judge deps scope principal (fact :: chain)

                    match verdictFor fact.FactId with
                    | FactNotDisclosable policy -> return Error(FactDisclosureVerdict.refusalText policy)
                    | FactDisclosable ->
                        let now = deps.Clock().ToUniversalTime()
                        let metric = fact.Metric |> fun (MetricRef m) -> m
                        let render = renderOf deps metric

                        let steps =
                            chain
                            |> List.filter (fun f -> f.FactId <> fact.FactId)
                            |> List.sortByDescending _.AsOf

                        let visible, hidden =
                            steps |> List.partition (fun f -> verdictFor f.FactId = FactDisclosable)

                        // Read over the whole chain, withheld steps included: a
                        // fact a later one supersedes is not current, whether or
                        // not the viewer may see the later one.
                        let superseded = steps |> List.exists (fun f -> f.Supersedes = Some fact.FactId)

                        let run = tableRunOf fact.Evidence.TriggerRef

                        let tableId =
                            match fact.Method, run with
                            | Computed(_, _, paramHash), Some(t, _) when
                                t = paramHash && (deps.Tables.TryGetTable t).IsSome
                                ->
                                Some t
                            | _ -> None

                        return
                            Ok {
                                Row = rowOf deps now 0 (not superseded) fact
                                Metric = metric
                                Disclosure = Disclosure.toString fact.Disclosure
                                Method = Fact.methodIdentity fact.Method
                                TableId = tableId
                                RunId = tableId |> Option.bind (fun _ -> run |> Option.map snd)
                                ResultRef = fact.Evidence.ResultRef
                                InputHashes = fact.Evidence.InputHashes
                                TriggerRef = fact.Evidence.TriggerRef
                                Chain =
                                    visible
                                    |> List.map (fun f -> {
                                        FactId = f.FactId
                                        Rendering = render f.Value
                                        AsOf = Instant.toDateTime f.AsOf
                                        Method = Fact.methodIdentity f.Method
                                        Supersedes = f.Supersedes
                                    })
                                ChainWithheldCount = List.length hidden
                                Superseded = superseded
                            }
        }

    /// The head query the series and slice reads ask the store: one
    /// metric's current heads under the table's lineage, over a subject
    /// branch at a depth, whose period overlaps `[from, to)`.
    let private headQuery
        (table: FactTableDefinition)
        (prefix: string list)
        (depth: int option)
        (metric: string)
        (from: DateTime)
        (until: DateTime)
        : FactQuery =
        {
            FactQuery.all with
                SubjectBranch =
                    Some {
                        Hierarchy = table.Hierarchy
                        PathPrefix = if List.isEmpty prefix then None else Some prefix
                        Level = depth
                    }
                Metric = Some(MetricRef metric)
                Method = Some(tableMethod table)
                PeriodOverlaps =
                    Some {
                        From = Instant.ofDateTime from
                        To = Instant.ofDateTime until
                        Label = None
                    }
        }

    /// The row form, when the store can project heads as its
    /// surface rows and the gate can judge rows.
    let private rowForm (deps: FactBrowseDeps) : (IFactSeriesRowRead * IHeldFactRowDisclosureGate) option =
        match deps.Store, deps.Gate with
        | (:? IFactSeriesRowRead as store), (:? IHeldFactRowDisclosureGate as gate) -> Some(store, gate)
        | _ -> None

    /// Two heads sharing a subject and period (only two
    /// overlapping-but-unequal extents can) are one, the later `AsOf`.
    let private distinctHeads (heads: SeriesHead list) : SeriesHead list =
        heads
        |> List.groupBy (fun h -> h.Subject.Path, h.PeriodFrom, h.PeriodTo)
        |> List.map (fun (_, group) -> group |> List.maxBy _.AsOf)

    /// One metric's heads for a head query: as surface rows in the row form
    /// (one snapshot download, no fact), otherwise as facts — the same
    /// heads either way.
    let private readHeads
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (metric: string)
        (query: FactQuery)
        : Async<SeriesHead list> =
        async {
            let! rows =
                match rowForm deps with
                | Some(store, _) -> store.QuerySeriesRows(scope, query)
                | None -> async.Return None

            let! heads = async {
                match rows with
                | Some rows -> return rows |> List.map (SeriesHead.ofRow metric)
                | None ->
                    let! facts = deps.Store.Query(scope, query) |> FactStoreResult.orRaiseAsync
                    return facts |> List.map SeriesHead.ofFact
            }

            return distinctHeads heads
        }

    /// Every metric's heads for a slice, in the order of `metrics`: one call
    /// in the row form when the store reads several metrics at once
    /// (`IFactSliceRowRead`), otherwise each metric's head query in turn — the
    /// same heads either way. `queryOf` is a metric's head query.
    let private readSliceHeads
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (queryOf: string -> FactQuery)
        (metrics: string list)
        : Async<(string * SeriesHead list) list> =
        async {
            let refs = metrics |> List.map MetricRef

            let! groups =
                match rowForm deps, deps.Store, metrics with
                | Some _, (:? IFactSliceRowRead as store), first :: _ ->
                    store.QuerySliceRows(scope, queryOf first, refs)
                | _ -> async.Return None

            match groups with
            | Some groups when List.map fst groups = refs ->
                return
                    List.map2
                        (fun metric (_, rows) -> metric, rows |> List.map (SeriesHead.ofRow metric) |> distinctHeads)
                        metrics
                        groups
            | _ ->
                let! perMetric =
                    metrics
                    |> List.map (fun metric -> async {
                        let! heads = readHeads deps scope metric (queryOf metric)
                        return metric, heads
                    })
                    |> Async.Sequential

                return List.ofArray perMetric
        }

    /// The gate over a read's heads: one row-form call over the heads read
    /// as rows, one held-form call over the heads read as facts. An id the
    /// gate returned nothing for is denied.
    let private judgeHeads
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (heads: SeriesHead list)
        : Async<string -> FactDisclosureVerdict> =
        async {
            let asRows, asFacts = heads |> List.partition (fun h -> h.Fact.IsNone)

            let! rowVerdict =
                match rowForm deps, asRows with
                | Some(_, gate), _ :: _ ->
                    judgeRows gate scope principal (asRows |> List.map _.FactId) (asRows |> List.choose _.Row)
                | _ -> async.Return(fun _ -> FactNotDisclosable "unknown-fact")

            let! factVerdict = judge deps scope principal (asFacts |> List.choose _.Fact)
            let rowIds = asRows |> List.map _.FactId |> Set.ofList

            return
                fun factId ->
                    if rowIds.Contains factId then
                        rowVerdict factId
                    else
                        factVerdict factId
        }

    /// The policy the gate withheld the fact `factId` under, or `None` when it
    /// admitted it.
    let private policyOf (verdictFor: string -> FactDisclosureVerdict) (factId: string) : string option =
        match verdictFor factId with
        | FactDisclosable -> None
        | FactNotDisclosable policy -> Some policy

    /// `f` over every item of `items`, or the first refusal, in order.
    let private allOk (f: 'a -> Result<'b, string>) (items: 'a list) : Result<'b list, string> =
        let rec go acc rest =
            match rest with
            | [] -> Ok(List.rev acc)
            | item :: rest ->
                match f item with
                | Ok b -> go (b :: acc) rest
                | Error e -> Error e

        go [] items

    /// The most rows one server-side read that sums or evaluates may hold —
    /// a view's read of one table, and a series summed into a coarser grain:
    /// the server's own safety ceiling, which the browser's
    /// `FactBrowseApi.MaxSliceCells` does not set. It counts what the server
    /// holds: the heads read, or, where the store sums a coarse-grain read
    /// (`IFactBucketRowRead`), the buckets it returned. The output is bounded
    /// where it is served (`FactBrowseApi.MaxSeriesPoints`).
    let internal MaxViewInputCells = 1_000_000

    /// Whether `metric`'s heads may be summed into a coarser period: only when
    /// its registry declaration says it adds up (`FactRollUp.Additive`, the
    /// reading the browse already serves as `RollUp`). A metric declared
    /// non-additive, undeclared or unregistered is refused by name and never
    /// summed. The one place a bucketed read decides it, so a declaration of
    /// how a metric aggregates over time is read here and nowhere else.
    let private summedOverTime
        (deps: FactBrowseDeps)
        (tableId: string)
        (grain: string)
        (metric: string)
        : Result<unit, string> =
        match rollUpOf deps metric with
        | FactRollUp.Additive -> Ok()
        | declared ->
            Error(
                sprintf
                    "Metric '%s' of table '%s' cannot be read at the period grain '%s': its registry declaration does not say it adds up (%s), so its periods are never summed into a coarser one. Read it at the table's own periods."
                    metric
                    tableId
                    grain
                    (if declared = FactRollUp.Undeclared then
                         "undeclared"
                     else
                         declared)
            )

    /// The refusal of the first of `metrics` a read of table `tableId` at
    /// `grain` cannot sum (`summedOverTime`), or `None`: a read of the table's
    /// own periods, and one made for its rows only, sum nothing they refuse.
    let private unsummable
        (deps: FactBrowseDeps)
        (tableId: string)
        (grain: string)
        (rowsOnly: bool)
        (metrics: string list)
        : string option =
        if grain = FactPeriodGrain.Native || rowsOnly then
            None
        else
            metrics
            |> List.tryPick (fun metric ->
                match summedOverTime deps tableId grain metric with
                | Error refusal -> Some refusal
                | Ok() -> None)

    /// One subject's bucket of a coarser grain: the ids of the heads summed
    /// into it, which the gate judges, and its value beside its oldest head's
    /// `AsOf`, or the refusal of a sum outside the decimal range.
    type private Bucket = {
        Subject: SubjectRef
        From: DateTime
        To: DateTime
        FactIds: string list
        Total: Result<FactValue * DateTime, string>
    }

    /// The value of a bucket one of whose heads holds no number.
    let private noNumber = Absent "a period of the bucket holds no number"

    /// The value of a bucket a read carries for its rows only, of a metric
    /// that does not add up: never summed, so no number.
    let private notSummed =
        Absent "the metric does not add up, and the read carries the bucket for its rows only"

    /// `heads` grouped into the buckets of `grain` they fall in, ordered by
    /// subject path then bucket start, each summed; or the refusal naming the
    /// first head whose period straddles a bucket boundary, which no one bucket
    /// holds, or two heads of one bucket whose periods overlap, which a sum
    /// would count twice. Pure; reads nothing.
    let private bucketsOf (grain: string) (heads: SeriesHead list) : Result<Bucket list, string> =
        let placed =
            heads
            |> List.map (fun h ->
                match FactPeriodGrain.bucketOf grain h.PeriodFrom with
                | Some(from, until) when h.PeriodTo <= until -> Ok(from, until, h)
                | _ -> Error h)

        let period (h: SeriesHead) =
            sprintf
                "%s..%s of %s"
                (h.PeriodFrom.ToString "o")
                (h.PeriodTo.ToString "o")
                (Fact.subjectRendering h.Subject)

        let totalOf (subject: SubjectRef) (from: DateTime) (heads: SeriesHead list) =
            let values = heads |> List.map (fun h -> PopulationValue.comparable h.Value)
            let asOf = heads |> List.map _.AsOf |> List.min

            if values |> List.forall Option.isSome then
                try
                    Ok(Scalar(DecimalText.ofDecimal (values |> List.sumBy Option.get)), asOf)
                with :? OverflowException ->
                    Error(
                        sprintf
                            "The sum of %s's heads from %s at the period grain '%s' is outside the decimal range."
                            (Fact.subjectRendering subject)
                            (from.ToString "o")
                            grain
                    )
            else
                Ok(noNumber, asOf)

        match
            placed
            |> List.tryPick (function
                | Error h -> Some h
                | Ok _ -> None)
        with
        | Some h ->
            Error(
                sprintf
                    "The period %s straddles a bucket boundary of the period grain '%s', so no one bucket holds it. Read the table at its own periods."
                    (period h)
                    grain
            )
        | None ->
            let grouped =
                placed
                |> List.choose Result.toOption
                |> List.groupBy (fun (from, _, h) -> h.Subject.Path, from)
                |> List.sortBy fst
                |> List.map (fun (_, group) ->
                    let from, until, first = List.head group

                    first.Subject,
                    from,
                    until,
                    group
                    |> List.map (fun (_, _, h) -> h)
                    |> List.sortBy (fun h -> h.PeriodFrom, h.PeriodTo))

            let overlapping =
                grouped
                |> List.tryPick (fun (_, _, _, heads) ->
                    heads
                    |> List.pairwise
                    |> List.tryFind (fun (earlier, later) -> later.PeriodFrom < earlier.PeriodTo))

            match overlapping with
            | Some(earlier, later) ->
                Error(
                    sprintf
                        "The periods %s and %s overlap, so a sum at the period grain '%s' would count them twice. Read the table at its own periods."
                        (period earlier)
                        (period later)
                        grain
                )
            | None ->
                grouped
                |> List.map (fun (subject, from, until, heads) -> {
                    Subject = subject
                    From = from
                    To = until
                    FactIds = heads |> List.map _.FactId
                    Total = totalOf subject from heads
                })
                |> Ok

    /// A bucket the store summed (`IFactBucketRowRead`).
    let private storeBucket (row: FactBucketRow) : Bucket = {
        Subject = row.Subject
        From = row.PeriodFrom
        To = row.PeriodTo
        FactIds = row.Contributors |> List.map _.FactId
        Total =
            Ok(
                (match row.Sum with
                 | Some sum -> Scalar(DecimalText.ofDecimal sum)
                 | None -> noNumber),
                row.AsOf
            )
    }

    /// Each bucket as one head, beside the policy that withholds it: its value
    /// the sum of its heads' values (`Absent` when one holds no number), its
    /// `AsOf` its oldest head's, and no fact id. A bucket holding a head the
    /// gate withheld is withheld under the first such policy by name, since its
    /// sum would carry the withheld value. A sum outside the decimal range is
    /// refused by name.
    let private summed
        (grain: string)
        (verdictFor: string -> FactDisclosureVerdict)
        (buckets: Bucket list)
        : Result<(SeriesHead * string option) list, string> =
        buckets
        |> allOk (fun b ->
            b.Total
            |> Result.map (fun (value, asOf) ->
                {
                    FactId = ""
                    Subject = b.Subject
                    PeriodFrom = b.From
                    PeriodTo = b.To
                    Label = FactPeriodGrain.label grain b.From
                    Value = value
                    AsOf = asOf
                    Fact = None
                    Row = None
                },
                b.FactIds |> List.choose (policyOf verdictFor) |> List.sort |> List.tryHead))

    /// A coarse-grain read before the gate: each metric's buckets, in the
    /// order named, and the one gate call over every head summed into those
    /// of the metrics it is given.
    type private CoarseRead = {
        Buckets: (string * Bucket list) list
        Judge: string list -> Async<string -> FactDisclosureVerdict>
    }

    /// The buckets of the coarser `grain` each of `metrics`' heads under
    /// `queryOf` are summed into: the one place a coarse-grain read decides
    /// where it is summed. When the store sums them (`IFactBucketRowRead`),
    /// the gate judges rows (`IHeldFactRowDisclosureGate`) and the store
    /// answers, the store's buckets are read, and the gate judges every head
    /// the store summed, by its id and classification, exactly as it judges
    /// the heads themselves. Otherwise `heads` reads every head and they are
    /// summed here (`bucketsOf`). `overCeiling` is asked, before the gate,
    /// about the count of what the server holds for the read, with what that
    /// is: the buckets the store returned, or the heads read.
    let private coarseRead
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (grain: string)
        (queryOf: string -> FactQuery)
        (metrics: string list)
        (heads: unit -> Async<(string * SeriesHead list) list>)
        (overCeiling: int -> string -> string option)
        : Async<Result<CoarseRead, string>> =
        async {
            let refs = metrics |> List.map MetricRef

            let! summedByStore =
                match deps.Store, deps.Gate, metrics with
                | (:? IFactBucketRowRead as store), (:? IHeldFactRowDisclosureGate as gate), first :: _ -> async {
                    let! groups =
                        store.QueryBucketRows(
                            scope,
                            queryOf first,
                            refs,
                            {
                                FactBucketGrouping.none with
                                    Grain = grain
                            }
                        )

                    return
                        match groups with
                        | Some groups when List.map fst groups = refs -> Some(gate, groups)
                        | _ -> None
                  }
                | _ -> async.Return None

            match summedByStore with
            | Some(gate, groups) ->
                let buckets =
                    groups
                    |> List.map (fun (metric, rows) -> metric.Value, rows |> List.map storeBucket)

                let held = buckets |> List.sumBy (snd >> List.length)

                match overCeiling held (sprintf "hold %d buckets" held) with
                | Some refusal -> return Error refusal
                | None ->
                    let judge (judged: string list) =
                        let contributors =
                            groups
                            |> List.filter (fun (metric, _) -> List.contains metric.Value judged)
                            |> List.collect (fun (metric, rows) ->
                                rows
                                |> List.collect (fun r ->
                                    r.Contributors
                                    |> List.map (fun c -> c.FactId, HeldFactRow.ofContributor metric.Value r c)))

                        judgeRows gate scope principal (contributors |> List.map fst) (contributors |> List.choose snd)

                    return Ok { Buckets = buckets; Judge = judge }
            | None ->
                let! perMetric = heads ()

                let held = perMetric |> List.sumBy (snd >> List.length)

                match overCeiling held (sprintf "sum %d heads" held) with
                | Some refusal -> return Error refusal
                | None ->
                    return
                        perMetric
                        |> allOk (fun (metric, heads) -> bucketsOf grain heads |> Result.map (fun b -> metric, b))
                        |> Result.map (fun buckets -> {
                            Buckets = buckets
                            Judge =
                                fun judged ->
                                    perMetric
                                    |> List.filter (fun (metric, _) -> List.contains metric judged)
                                    |> List.collect snd
                                    |> judgeHeads deps scope principal
                        })
        }

    // ── The store's grouped result, or the row path ───────────────

    /// The store's grouped result for a read, before the gate: each metric's
    /// buckets in the order named, how many classes are held beside them, and
    /// the gate's verdict on the classes.
    type private StorePath = {
        Buckets: (string * Bucket list) list
        Classes: int
        Decide: unit -> Async<FactClassVerdict>
    }

    /// A grouped result's buckets, as the row path would sum them: a bucket's
    /// subject is its first head's, so the slice orders its rows as the row
    /// path's slice does, and its value is what the row path's sum would be.
    /// At the table's own periods a head with no number adds nothing to a
    /// roll-up; at a coarser grain a period's bucket with one is no number,
    /// which a roll-up to a subject level cannot tell from its subject's other
    /// periods, so that read is refused with the reason.
    let private storeBuckets
        (grouping: FactBucketGrouping)
        (groups: FactBucketClassGroup list)
        : Result<(string * Bucket list) list, string> =
        let bucketOf (metric: string) (b: FactBucketTotal) =
            let total (value: FactValue) = Ok(value, b.AsOf)

            let sum () =
                Scalar(DecimalText.ofDecimal (Option.defaultValue 0m b.Sum))

            match b.Numbered with
            | numbered when numbered = b.Heads -> total (sum ())
            | 0 -> total noNumber
            | _ when grouping.Grain = FactPeriodGrain.Native -> total (sum ())
            | _ when grouping.SubjectDepth.IsNone -> total noNumber
            | _ ->
                Error(sprintf "a period of metric '%s' it sums at the grain '%s' holds no number" metric grouping.Grain)
            |> Result.map (fun total -> {
                Subject = b.First
                From = b.PeriodFrom
                To = b.PeriodTo
                FactIds = []
                Total = Ok total
            })

        groups
        |> allOk (fun g ->
            g.Buckets
            |> allOk (bucketOf g.Metric.Value)
            |> Result.map (fun buckets -> g.Metric.Value, buckets))

    /// The one place a read that sums chooses between the store's grouped
    /// result and the row path, and names why when it is the row path. Where
    /// the store offers no grouped read by classification
    /// (`IFactBucketClassRead`) or the gate does not judge one
    /// (`IFactClassDisclosureGate`), the read is the row path it always was,
    /// and no reason is named. Otherwise the grouped result is asked when the
    /// read names a grouping (`Error` names why it does not), and taken when
    /// the store answers it and the gate admits its classes.
    let private storePath
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (grouping: Result<FactBucketGrouping, string option>)
        (queryOf: string -> FactQuery)
        (metrics: string list)
        : Async<Result<StorePath, string option>> =
        async {
            let refs = metrics |> List.map MetricRef

            match deps.Store, deps.Gate, grouping, metrics with
            | (:? IFactBucketClassRead as store), (:? IFactClassDisclosureGate as gate), Ok grouping, first :: _ ->
                let! groups = store.QueryBucketClasses(scope, queryOf first, refs, grouping)

                match groups with
                | Some groups when groups |> List.map (fun (g: FactBucketClassGroup) -> g.Metric) = refs ->
                    return
                        storeBuckets grouping groups
                        |> Result.map (fun buckets -> {
                            Buckets = buckets
                            Classes = groups |> List.sumBy _.Classes.Length
                            Decide = fun () -> gate.JudgeClasses(scope, principal, FactBrowse, groups)
                        })
                        |> Result.mapError Some
                | _ -> return Error(Some "the store declined its grouped read")
            | (:? IFactBucketClassRead), (:? IFactClassDisclosureGate), Error reason, _ -> return Error reason
            | _ -> return Error None
        }

    /// `refusal`, naming why the read took the row path where it did.
    let private becauseRows (reason: string option) (refusal: string) : string =
        match reason with
        | Some reason -> sprintf "%s It reads rows, not the store's grouped result, because %s." refusal reason
        | None -> refusal

    /// Each metric's heads, or buckets, beside the policy that withholds it.
    type private JudgedHeads = (string * (SeriesHead * string option) list) list

    /// What a read holds before its heads are judged.
    type private HeldRead = {
        /// Every metric has the same rows, under the same headings, and a
        /// value the read can answer at each (`FactViewHeldSlice.SameRows`).
        SameRows: Lazy<bool>
        /// The gate over the heads. A read answered from the store's grouped
        /// result has none left to judge.
        Judge: unit -> Async<Result<JudgedHeads, string>>
        /// The heads whose period overlaps a range inside the read's, held
        /// alone (`FactViewHeldSlice.Within`).
        Within: DateTime * DateTime -> HeldRead option
    }

    /// Whether each metric has the same row headings as the others: subject
    /// path, period start, period end and period label. The label is one of
    /// them because it is a row's, not a cell's: a slice heads a row by the
    /// first metric's, and two heads of one subject and period may carry two.
    let private sameHeadings (rows: struct (string list * DateTime * DateTime * string option) seq list) : bool =
        match rows |> List.map HashSet with
        | [] -> true
        | first :: rest -> rest |> List.forall first.SetEquals

    /// Each metric's heads, or buckets, held for the gate, for a read that
    /// sums them or may: the store's grouped result where `storePath` takes
    /// it, every bucket admitted; otherwise the row path, the heads at the
    /// table's own periods (`heads`) or the coarse-grain read (`coarseRead`),
    /// judged when `Judge` is asked. Up to there nothing is charged and no
    /// audit row is written: a grouped result's classes are judged as a whole,
    /// which does neither (`IFactClassDisclosureGate`). `overCeiling` is
    /// asked, before the gate, about the count of what the server holds, with
    /// what that is. A refusal on the row path names why the read took it.
    let private summedRead
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (grain: string)
        (grouping: Result<FactBucketGrouping, string option>)
        (queryOf: string -> FactQuery)
        (metrics: string list)
        (heads: unit -> Async<(string * SeriesHead list) list>)
        (overCeiling: int -> string -> string option)
        : Async<Result<HeldRead, string>> =
        let heldBuckets
            (judge: unit -> Async<string -> FactDisclosureVerdict>)
            (buckets: (string * Bucket list) list)
            : HeldRead =
            {
                SameRows =
                    lazy
                        (buckets |> List.forall (snd >> List.forall _.Total.IsOk)
                         && buckets
                            |> List.map (snd >> Seq.map (fun b -> struct (b.Subject.Path, b.From, b.To, None)))
                            |> sameHeadings)
                Judge =
                    fun () -> async {
                        let! verdictFor = judge ()

                        return
                            buckets
                            |> allOk (fun (metric, buckets) ->
                                summed grain verdictFor buckets |> Result.map (fun j -> metric, j))
                    }
                Within = fun _ -> None
            }

        // The heads at the table's own periods. A range inside the read's keeps
        // those the head query's own test of a period keeps (`headQuery`), and
        // two heads are made one only where they share a period
        // (`distinctHeads`), so it holds what a read of that range alone would.
        let rec heldHeads (perMetric: (string * SeriesHead list) list) : HeldRead = {
            SameRows =
                lazy
                    (perMetric
                     |> List.map (
                         snd
                         >> Seq.map (fun h -> struct (h.Subject.Path, h.PeriodFrom, h.PeriodTo, h.Label))
                     )
                     |> sameHeadings)
            Judge =
                fun () -> async {
                    let! verdictFor = judgeHeads deps scope principal (perMetric |> List.collect snd)

                    return
                        perMetric
                        |> List.map (fun (metric, heads) ->
                            metric, heads |> List.map (fun h -> h, policyOf verdictFor h.FactId))
                        |> Ok
                }
            Within =
                fun (from, until) ->
                    let from, until = Instant.ofDateTime from, Instant.ofDateTime until

                    perMetric
                    |> List.map (fun (metric, heads) ->
                        metric,
                        heads
                        |> List.filter (fun h ->
                            from < Instant.ofDateTime h.PeriodTo && Instant.ofDateTime h.PeriodFrom < until))
                    |> heldHeads
                    |> Some
        }

        let rows (reason: string option) = async {
            let overCeiling held what =
                overCeiling held what |> Option.map (becauseRows reason)

            if grain = FactPeriodGrain.Native then
                let! perMetric = heads ()
                let held = perMetric |> List.sumBy (snd >> List.length)

                match overCeiling held (sprintf "hold %d heads" held) with
                | Some refusal -> return Error refusal
                | None -> return Ok(heldHeads perMetric)
            else
                let! read = coarseRead deps scope principal grain queryOf metrics heads overCeiling

                return
                    read
                    |> Result.map (fun read -> heldBuckets (fun () -> read.Judge metrics) read.Buckets)
        }

        async {
            match! storePath deps scope principal grouping queryOf metrics with
            | Error reason -> return! rows reason
            | Ok path ->
                let buckets = path.Buckets |> List.sumBy (snd >> List.length)
                let held = buckets + path.Classes

                // Its groups over the ceiling too: the row path, which holds
                // more, refuses it as it always did.
                match overCeiling held (sprintf "hold %d groups" held) with
                | Some _ ->
                    return! rows (Some(sprintf "its %d groups and classifications are over the ceiling as well" held))
                | None ->
                    match! path.Decide() with
                    | FactClassVerdict.Admitted ->
                        return Ok(heldBuckets (fun () -> async.Return(fun _ -> FactDisclosable)) path.Buckets)
                    | FactClassVerdict.RowsNeeded reason -> return! rows (Some reason)
        }

    /// The series of each metric a request names, over a subject branch across
    /// a period range, as numbers. See the `FactBrowseApi` header for the
    /// contract; what the handler decides is recorded here:
    ///
    /// - **The read is the store's own head read**, `IFactStore.Query`
    ///   under the table's lineage (`OneMethod`-equivalent: `Method` is the
    ///   table's `tableMethod`) with `IncludeSuperseded = false`, so each
    ///   returned fact is the current head of its (subject, period)
    ///   lineage. That is the "head for that period" rule: a later run
    ///   that rewrote a cell superseded the old fact, and the head is the
    ///   revision; a period a later slice-scoped run left alone keeps the
    ///   head the earlier run wrote. A superseded fact is never served as
    ///   a point — it is on the head's chain through `GetFact`.
    /// - **What the read costs is the store's.** The
    ///   hierarchy, prefix and level travel to the store as the query's
    ///   `SubjectBranch`, so on the blob store a metric-only head query
    ///   rides the metric surface and downloads the branch's heads in the
    ///   range — not the scope, and not the metric's other branches.
    /// - **A chart is one download.** When the store can return
    ///   the heads as its surface rows (`IFactSeriesRowRead`) and the gate
    ///   can judge rows (`IHeldFactRowDisclosureGate`), the points are built
    ///   from the rows and judged as rows: one snapshot download, no fact.
    ///   Otherwise the heads are read as facts and judged in the held form.
    ///   Either way they are the same heads in the same order, and every
    ///   rule below applies to both.
    /// - **Period membership is overlap**, `FactQuery.PeriodOverlaps` over
    ///   `[PeriodFrom, PeriodTo)`: a period straddling the range's edge is
    ///   a point, since a chart of the window wants it, and an aligned
    ///   grain gives exactly the periods inside the window.
    /// - **Level and prefix filter the subject path**; neither aggregates.
    ///   A `SubjectLevel` the hierarchy lacks is refused; without a metric
    ///   registry the level cannot be resolved to a depth, and the depth
    ///   filter is not applied (the drill-down makes the same concession).
    /// - **Should two heads ever share a subject and period** (two
    ///   overlapping-but-unequal extents are two points; two equal ones
    ///   cannot both be heads of one lineage), the later `AsOf` is the
    ///   point. Stated so the rule is a rule and not an accident of order;
    ///   for the same reason two points sharing a subject and a start are
    ///   ordered by their end, as the view slice orders rows.
    /// - **The cap is checked before the gate**, so a refusal reveals only
    ///   a count — existence-level, like every count this surface serves.
    /// - **At a coarser grain** (`FactPeriodGrain`) the same heads are summed
    ///   into each subject's buckets, by the store or here (`coarseRead`),
    ///   and the gate judges every head summed; a bucket is a point: the cap
    ///   counts buckets, a metric that does not add up is refused before
    ///   anything is read (`summedOverTime`), and what the server holds for
    ///   the read is bounded by `MaxViewInputCells`.
    /// - **Several metrics are one read** (`readSliceHeads`, which a store
    ///   reading several at once answers in one call) and one gate call, and
    ///   each is its own answer: a metric the table lacks, one that does not
    ///   add up at the grain and one over the cap are each refused alone, and
    ///   no head of a refused metric is judged. One metric is read as
    ///   `readHeads` reads it. What the read itself is refused for (the range,
    ///   the level, the ceiling, a period no bucket holds) refuses them all,
    ///   before the gate, and `querySeriesColumns` then reads each alone.
    let private tableColumns
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (grain: string)
        (request: FactSeriesColumnsQuery)
        : Async<Result<FactSeriesColumn list, string>> =
        async {
            match declared deps request.TableId with
            | Error e -> return Error e
            | Ok table ->
                let tableMetrics = FactTableDefinition.metrics table

                let missing metric =
                    if List.contains metric tableMetrics then
                        None
                    else
                        Some(sprintf "Table '%s' has no metric column '%s'." table.Id metric)

                let refused metric reason : FactSeriesColumn = {
                    Metric = metric
                    Series = Error reason
                }

                let level = request.SubjectLevel |> Option.defaultValue table.Level

                let subject =
                    deps.Registry |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy)

                let depth = subject |> Option.bind (fun s -> FactTableDefinition.levelDepth s level)

                match request.Metrics |> List.choose (fun m -> missing m |> Option.map (refused m)) with
                | refusals when refusals.Length = request.Metrics.Length -> return Ok refusals
                | _ when request.PeriodFrom >= request.PeriodTo ->
                    return Error(FactBrowseApi.periodRangeRefusal request.PeriodFrom request.PeriodTo)
                | _ when subject.IsSome && depth.IsNone ->
                    return Error(sprintf "Hierarchy '%s' has no level '%s'." table.Hierarchy level)
                | _ ->
                    let cap = FactBrowseApi.clampSeriesPoints request.MaxPoints

                    // The refusals known before anything is read, and the
                    // metrics left to read.
                    let planned =
                        request.Metrics
                        |> List.map (fun metric ->
                            metric,
                            missing metric
                            |> Option.orElseWith (fun () -> unsummable deps table.Id grain false [ metric ]))

                    let metrics =
                        planned
                        |> List.choose (fun (metric, refusal) -> if refusal.IsNone then Some metric else None)

                    let queryOf metric =
                        headQuery table request.SubjectPrefix depth metric request.PeriodFrom request.PeriodTo

                    let readAll () =
                        match metrics with
                        | [ metric ] -> async {
                            let! heads = readHeads deps scope metric (queryOf metric)
                            return [ metric, heads ]
                          }
                        | _ -> readSliceHeads deps scope queryOf metrics

                    // Each metric's points, judged. The cap is checked on a
                    // metric's points before the gate, so a refusal reveals
                    // only a count, and the gate judges the others' alone.
                    let judged
                        (judge: string list -> Async<string -> FactDisclosureVerdict>)
                        (answer:
                            (string -> FactDisclosureVerdict)
                                -> 'point list
                                -> Result<(SeriesHead * string option) list, string>)
                        (read: (string * 'point list) list)
                        =
                        async {
                            let over, within =
                                read |> List.partition (fun (_, points) -> List.length points > cap)

                            let! verdictFor =
                                if within.IsEmpty then
                                    async.Return(fun _ -> FactDisclosable)
                                else
                                    judge (List.map fst within)

                            return
                                [
                                    for metric, points in over do
                                        metric, Error(FactBrowseApi.seriesCapRefusal (List.length points) cap)
                                    for metric, points in within do
                                        metric, answer verdictFor points
                                ]
                                |> Map.ofList
                        }

                    let! answers = async {
                        if metrics.IsEmpty then
                            return Ok Map.empty
                        elif grain = FactPeriodGrain.Native then
                            let! read = readAll ()

                            let read =
                                read
                                |> List.map (fun (metric, heads) ->
                                    metric, heads |> List.sortBy (fun h -> h.Subject.Path, h.PeriodFrom, h.PeriodTo))

                            let judge (within: string list) =
                                read
                                |> List.filter (fun (metric, _) -> List.contains metric within)
                                |> List.collect snd
                                |> judgeHeads deps scope principal

                            let! answers =
                                read
                                |> judged judge (fun verdictFor heads ->
                                    heads |> List.map (fun h -> h, policyOf verdictFor h.FactId) |> Ok)

                            return Ok answers
                        else
                            let overCeiling held what =
                                if held > MaxViewInputCells then
                                    Some(
                                        sprintf
                                            "The series would %s, over the server's ceiling of %d. Narrow the period range or the subject prefix."
                                            what
                                            MaxViewInputCells
                                    )
                                else
                                    None

                            match! coarseRead deps scope principal grain queryOf metrics readAll overCeiling with
                            | Error e -> return Error e
                            | Ok read ->
                                let! answers = read.Buckets |> judged read.Judge (summed grain)
                                return Ok answers
                    }

                    match answers with
                    | Error e -> return Error e
                    | Ok answers ->
                        let now = deps.Clock().ToUniversalTime()

                        let seriesOf (metric: string) (judged: (SeriesHead * string option) list) : FactSeries =
                            let render = renderOf deps metric
                            let staleness = stalenessOf deps metric

                            let pointOf (head: SeriesHead, policy: string option) : FactSeriesPoint = {
                                Subject = Fact.subjectRendering head.Subject
                                SubjectPath = head.Subject.Path
                                PeriodFrom = head.PeriodFrom
                                PeriodTo = head.PeriodTo
                                PeriodLabel = head.Label
                                Value =
                                    match policy, head.Value with
                                    | None, Scalar d -> Some(DecimalText.toDecimal d)
                                    | _ -> None
                                Rendering = if policy.IsSome then None else Some(render head.Value)
                                FactId = head.FactId
                                AsOf = head.AsOf
                                Freshness = freshnessOf staleness now head.AsOf true
                                Withheld = policy.IsSome
                            }

                            let withheld = judged |> List.choose snd

                            {
                                TableId = table.Id
                                Metric = metric
                                SubjectPrefix = request.SubjectPrefix
                                SubjectLevel = level
                                PeriodFrom = request.PeriodFrom
                                PeriodTo = request.PeriodTo
                                DisplayFormat = displayFormatOf deps metric
                                RollUp = rollUpOf deps metric
                                Points = judged |> List.map pointOf
                                MaxPoints = cap
                                WithheldCount = List.length withheld
                                Withheld = withheldCounts withheld
                                View = None
                                Grain = grain
                            }

                        return
                            planned
                            |> List.map (fun (metric, refusal) ->
                                match refusal with
                                | Some reason -> refused metric reason
                                | None -> {
                                    Metric = metric
                                    Series = answers[metric] |> Result.map (seriesOf metric)
                                  })
                            |> Ok
        }

    /// One metric's series: `tableColumns` naming it alone.
    let private tableSeries
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (grain: string)
        (request: FactSeriesQuery)
        : Async<Result<FactSeries, string>> =
        async {
            let! columns =
                tableColumns deps scope principal grain (FactSeriesColumnsQuery.ofSingle [ request.Metric ] request)

            return columns |> Result.bind (fun columns -> columns.Head.Series)
        }

    /// The depth of `table`'s level in its hierarchy, and the subject levels
    /// its slice carries as columns (`FactBrowseSlice.tableLevels`): none,
    /// when the hierarchy is not registered.
    let private levelsOf (deps: FactBrowseDeps) (table: FactTableDefinition) : int option * string list =
        let subject =
            deps.Registry |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy)

        let depth =
            subject
            |> Option.bind (fun subject -> FactTableDefinition.levelDepth subject table.Level)

        let levels =
            subject
            |> Option.map (fun subject -> FactBrowseSlice.tableLevels subject.Levels table.Level)
            |> Option.defaultValue []

        depth, levels

    let private sliceMetricOf (deps: FactBrowseDeps) (metric: string) : FactSliceMetric = {
        Metric = metric
        DisplayFormat = displayFormatOf deps metric
        RollUp = rollUpOf deps metric
    }

    /// One slice of a table, held before the gate (`FactViewHeldSlice`): the
    /// heads `request` names, to be judged, summed into the buckets of `grain`
    /// when it is coarser than the table's own periods, ranked where `ranked`
    /// says, encoded. `overCap` refuses the count of
    /// what the server holds — the heads, or the buckets a store that sums
    /// them returned (`summedRead`) — before the gate; `cap` is the bound the
    /// slice reports. `leading` is the subject depth a view's pipeline rolls
    /// the slice up to before anything else reads it (or why it has none):
    /// where the store's grouped result is taken at that depth, the slice
    /// holds one cell per metric and group, under the group's first subject,
    /// which the pipeline's roll-up combines into what it makes of the heads.
    /// `rowsOnly` (`FactViewTableRead.RowsOnly`) reads the table for its rows
    /// alone: at a coarser grain no metric is refused for not adding up, and
    /// the buckets of one that does not are kept for their rows with no
    /// number in them.
    let private heldSlice
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (overCap: int -> string option)
        (cap: int)
        (ranked: string -> bool)
        (grain: string)
        (rowsOnly: bool)
        (leading: Result<int, string> option)
        (request: FactSliceQuery)
        : Async<Result<FactViewHeldSlice, string>> =
        async {
            match declared deps request.TableId with
            | Error e -> return Error e
            | Ok table ->
                let tableMetrics = FactTableDefinition.metrics table

                let metrics =
                    if List.isEmpty request.Metrics then
                        tableMetrics
                    else
                        tableMetrics |> List.filter (fun m -> List.contains m request.Metrics)

                let unsummable = unsummable deps table.Id grain rowsOnly metrics

                match request.Metrics |> List.tryFind (fun m -> not (List.contains m tableMetrics)) with
                | Some missing -> return Error(sprintf "Table '%s' has no metric column '%s'." table.Id missing)
                | None when request.PeriodFrom >= request.PeriodTo ->
                    return Error(FactBrowseApi.periodRangeRefusal request.PeriodFrom request.PeriodTo)
                | None when unsummable.IsSome -> return Error unsummable.Value
                | None ->
                    let depth, levels = levelsOf deps table
                    let! listingRow = listing deps scope table

                    let queryOf metric =
                        headQuery table request.SubjectPrefix depth metric request.PeriodFrom request.PeriodTo

                    // The grouping the store's grouped result is asked at: the
                    // grain's buckets, to the subject depth of a view's
                    // leading roll-up; or why there is none.
                    let grouping =
                        match leading with
                        | Some(Ok _) when List.exists ranked metrics ->
                            Error(Some "the view reads a ranking, which ranks every head")
                        | Some(Ok depth) ->
                            Ok {
                                Grain = grain
                                SubjectDepth = Some depth
                            }
                        | Some(Error reason) ->
                            Error(
                                Some(
                                    sprintf
                                        "the view's pipeline does not begin with a roll-up the store answers: %s"
                                        reason
                                )
                            )
                        | None -> Error None

                    let! held =
                        summedRead
                            deps
                            scope
                            principal
                            grain
                            grouping
                            queryOf
                            metrics
                            (fun () -> readSliceHeads deps scope queryOf metrics)
                            (fun held _ -> overCap held)

                    let encoded (request: FactSliceQuery) (judged: JudgedHeads) : Result<FactSlice, string> =
                        let judged =
                            if rowsOnly && grain <> FactPeriodGrain.Native then
                                judged
                                |> List.map (fun (metric, heads) ->
                                    match rollUpOf deps metric with
                                    | FactRollUp.Additive -> metric, heads
                                    | _ ->
                                        metric,
                                        heads |> List.map (fun (h, policy) -> { h with Value = notSummed }, policy))
                            else
                                judged

                        let now = deps.Clock().ToUniversalTime()

                        let cellsOf (metric: string, heads: (SeriesHead * string option) list) =
                            let render = renderOf deps metric
                            let staleness = stalenessOf deps metric

                            // Positions by place in the read, so a bucket,
                            // which has no fact id, is ranked as a head is.
                            let positions (direction: RankDirection) =
                                heads
                                |> List.indexed
                                |> PopulationRanking.rankBy
                                    direction
                                    (fun (_, (h, _)) -> PopulationValue.comparable h.Value)
                                    (fun (_, (h, _)) -> h.FactId)
                                |> List.mapi (fun rank (i, _) -> i, rank + 1)
                                |> Map.ofList

                            let descending, ascending =
                                if ranked metric then
                                    positions HighestFirst, positions LowestFirst
                                else
                                    Map.empty, Map.empty

                            heads
                            |> List.mapi (fun i (h, policy) ->
                                {
                                    Metric = metric
                                    FactId = h.FactId
                                    Subject = Fact.subjectRendering h.Subject
                                    SubjectPath = h.Subject.Path
                                    PeriodFrom = h.PeriodFrom
                                    PeriodTo = h.PeriodTo
                                    PeriodLabel = h.Label
                                    Value =
                                        match policy, h.Value with
                                        | None, Scalar d -> Some(DecimalText.toDecimal d)
                                        | _ -> None
                                    Rendering =
                                        match policy with
                                        | None -> Some(render h.Value)
                                        | Some _ -> None
                                    AsOf = h.AsOf
                                    Freshness = freshnessOf staleness now h.AsOf true
                                    WithheldPolicy = policy
                                    RankDescending = descending.TryFind i
                                    RankAscending = ascending.TryFind i
                                }
                                : FactSliceCell)

                        let cells = judged |> Seq.collect cellsOf |> List.ofSeq
                        let withheld = cells |> List.choose _.WithheldPolicy

                        FactBrowseSlice.buildWithLevels levels metrics cells
                        |> Result.bind FactBrowseSlice.encode
                        |> Result.map (fun encoded -> {
                            TableId = table.Id
                            Hierarchy = table.Hierarchy
                            Level = table.Level
                            Method = Fact.methodIdentity (tableMethod table)
                            PeriodFrom = request.PeriodFrom
                            PeriodTo = request.PeriodTo
                            SubjectPrefix = request.SubjectPrefix
                            Metrics = metrics |> List.map (sliceMetricOf deps)
                            Table = encoded
                            RunStamp = listingRow.RunStamp
                            CellCount = List.length cells
                            MaxCells = cap
                            RankCeiling = PopulationQuery.MaxTopK
                            WithheldCount = List.length withheld
                            Withheld = withheldCounts withheld
                        })

                    let rec slice (request: FactSliceQuery) (held: HeldRead) : FactViewHeldSlice = {
                        SameRows = held.SameRows
                        Judge =
                            fun () -> async {
                                let! judged = held.Judge()
                                return judged |> Result.bind (encoded request)
                            }
                        Within =
                            fun (from, until) ->
                                held.Within(from, until)
                                |> Option.map (
                                    slice {
                                        request with
                                            PeriodFrom = from
                                            PeriodTo = until
                                    }
                                )
                    }

                    return held |> Result.map (slice request)
        }

    /// A held slice judged as soon as it is read: the read of one caller's
    /// own columns.
    let private judgedAtOnce (read: Async<Result<FactViewHeldSlice, string>>) : Async<Result<FactSlice, string>> = async {
        match! read with
        | Error e -> return Error e
        | Ok held -> return! held.Judge()
    }

    /// One view slice. See the `FactBrowseApi` header for the
    /// contract; what the handler decides is recorded here:
    ///
    /// - **The read is the series read, for every metric at once.** Each
    ///   metric's heads are the answer to the same head query `QuerySeries`
    ///   asks (`headQuery`): the table's lineage, the branch at the table's
    ///   level, the period overlap. With the row-form gate and a store that
    ///   reads several metrics at once (`IFactSliceRowRead`) the slice is one
    ///   call — one statement on PostgreSQL, one census and a surface download
    ///   per metric on the blob store — and no fact. A store that offers only
    ///   the series row read is asked a metric at a time, and without the row
    ///   form the heads are read as facts, exactly as the series read falls
    ///   back.
    /// - **The run stamp is read first**, before any head, so a run that
    ///   commits during the read leaves a stamp OLDER than the data: the next
    ///   check sees it move and the slice is read again. The other order
    ///   could hand a client a stamp newer than its data, which nothing
    ///   would ever correct.
    /// - **The cap is checked before the gate**, over every metric's heads,
    ///   so a refusal reveals only a count. It is judged on the heads the
    ///   read returned: no store counts a slice before reading it, since the
    ///   count would be a second read of the same rows.
    /// - **The ranking positions are the drill-down's.** Each metric's
    ///   comparable heads are ranked over the whole slice by
    ///   `PopulationRanking.rankBy` — the population read's own order, value
    ///   then fact id — in both directions, withheld heads included. A
    ///   drill-down's ranking under any prefix inside the slice is that order
    ///   restricted to the prefix, so a client numbers it without a value it
    ///   was not shown.
    let querySlice
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (request: FactSliceQuery)
        : Async<Result<FactSlice, string>> =
        let overCap cells =
            if cells > FactBrowseApi.MaxSliceCells then
                Some(
                    sprintf
                        "The slice would hold %d cells, over the cap of %d (FactBrowseApi.MaxSliceCells). Narrow the period range, the subject prefix or the metric set."
                        cells
                        FactBrowseApi.MaxSliceCells
                )
            else
                None

        heldSlice
            deps
            scope
            principal
            overCap
            FactBrowseApi.MaxSliceCells
            (fun _ -> true)
            FactPeriodGrain.Native
            false
            None
            request
        |> judgedAtOnce

    /// The reads a view's evaluation makes on the server for `principal`
    /// (`FactViewInputs`): a table's shape from its declarations, and its
    /// slice read as `querySlice` reads it — the same heads, the same gate at
    /// the same door, the same cells — except that only the metrics a view
    /// reads are named, only those whose ranking columns it reads are ranked,
    /// and one table's read is bounded by `ceiling` rows held: its heads, or
    /// the buckets (and classes) a store that sums them returned.
    /// `ReadLeading` reads a view's own table given its pipeline's leading
    /// roll-up (`PipelineTool.leadingRollUp`), which the store's grouped
    /// result may answer (`summedRead`).
    let internal viewInputsWithin
        (ceiling: int)
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        : FactViewInputs =
        let overCap (tableId: string) cells =
            if cells > ceiling then
                Some(
                    sprintf
                        "The view's read of table '%s' would hold %d cells, over the server's view-evaluation ceiling of %d. Narrow the period range or the subject prefix."
                        tableId
                        cells
                        ceiling
                )
            else
                None

        let read (leading: Result<int, string> option) (read: FactViewTableRead) =
            heldSlice
                deps
                scope
                principal
                (overCap read.Slice.TableId)
                ceiling
                (fun metric -> List.contains metric read.Ranked)
                read.Grain
                read.RowsOnly
                leading
                read.Slice

        {
            Shape =
                fun tableId ->
                    declared deps tableId
                    |> Result.map (fun table ->
                        FactTableDefinition.metrics table |> List.map (sliceMetricOf deps), snd (levelsOf deps table))
            Read = read None >> judgedAtOnce
            ReadLeading = fun table leading -> read (Some leading) table |> judgedAtOnce
            ReadTogether = fun table leading -> read leading table
            Unsummable = fun read -> unsummable deps read.Slice.TableId read.Grain read.RowsOnly read.Slice.Metrics
            Metric = fun metric -> deps.Registry |> Option.bind (fun r -> r.TryGetMetric metric)
        }

    /// `viewInputsWithin MaxViewInputCells`: the reads every view-sourced
    /// series and `view:` citation re-check make.
    let internal viewInputs (deps: FactBrowseDeps) (scope: ResolvedScope) (principal: string) : FactViewInputs =
        viewInputsWithin MaxViewInputCells deps scope principal

    /// Where a series request is answered from.
    [<RequireQualifiedAccess>]
    type private SeriesSource =
        /// The table's own metric columns, at the period grain.
        | Table of grain: string
        /// A registered view, its tables read by the view-input read.
        | ViewInputs of IFactViewInputSeriesReader * FactSeriesViewSource
        /// A registered view, its tables read through the browser slice.
        | ViewSlices of IFactViewSeriesReader * FactSeriesViewSource

    /// Where a request naming `grain`, the range and `view` is answered from,
    /// or its refusal. The grain is checked first: one not offered, or a range
    /// off its bucket boundaries, is refused by name. A view is resolved by the
    /// deployment's registered views (`FactBrowseDeps.Views`): by the
    /// view-input read when the reader offers it (`IFactViewInputSeriesReader`),
    /// otherwise by `querySlice`. With no views registered it is refused by
    /// name. A coarser grain sums each table's heads into its buckets before a
    /// view sees them, so only the view-input read answers it; a reader through
    /// the browser slice, which carries the table's own periods, is refused it.
    let private seriesSource
        (deps: FactBrowseDeps)
        (grain: string option)
        (from: DateTime)
        (until: DateTime)
        (view: FactSeriesViewSource option)
        : Result<SeriesSource, string> =
        match FactPeriodGrain.check grain from until, view, deps.Views with
        | Error refusal, _, _ -> Error refusal
        | Ok grain, None, _ -> Ok(SeriesSource.Table grain)
        | Ok _, Some source, None ->
            Error(
                sprintf
                    "The series names view '%s', and this deployment registers no views for series to read."
                    source.ViewId
            )
        | Ok _, Some source, Some(:? IFactViewInputSeriesReader as views) -> Ok(SeriesSource.ViewInputs(views, source))
        | Ok grain, Some source, Some _ when grain <> FactPeriodGrain.Native ->
            Error(
                sprintf
                    "The series reads view '%s' at the period grain '%s', and the registered view reader reads through the browser slice, which carries the table's own periods."
                    source.ViewId
                    grain
            )
        | Ok _, Some source, Some views -> Ok(SeriesSource.ViewSlices(views, source))

    /// One series: a table-sourced request by the table read above, a
    /// view-sourced one (`FactSeriesQuery.View`) by the registered views
    /// (`seriesSource`), every table read for the same caller, so it passes the
    /// same gate at the same door.
    let querySeries
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (request: FactSeriesQuery)
        : Async<Result<FactSeries, string>> =
        match seriesSource deps request.Grain request.PeriodFrom request.PeriodTo request.View with
        | Error refusal -> async.Return(Error refusal)
        | Ok(SeriesSource.Table grain) -> tableSeries deps scope principal grain request
        | Ok(SeriesSource.ViewInputs(views, source)) ->
            views.ReadSeriesFrom(viewInputs deps scope principal, deps.Clock(), request, source)
        | Ok(SeriesSource.ViewSlices(views, source)) ->
            views.ReadSeries(querySlice deps scope principal, deps.Clock(), request, source)

    /// Whether the gate may judge the heads of several columns in one call and
    /// decide of each column what it decides of it alone. It decides a head by
    /// the head, whichever others it is asked with, except where it charges a
    /// declassification budget: that is charged once for a head in each call,
    /// so columns sharing a head would spend less together than apart. A gate
    /// that does not say (`IBudgetedDisclosureGate`) may charge one.
    let private judgesTogether (deps: FactBrowseDeps) : bool =
        match deps.Gate with
        | :? IBudgetedDisclosureGate as gate -> not gate.ChargesBudget
        | _ -> false

    /// Several columns of one table or one view, each answered as `querySeries`
    /// answers it alone. They are one read where one read is shown to decide
    /// each as its own does, and otherwise each is read alone:
    ///
    /// - under a gate that charges a declassification budget, or does not say
    ///   (`judgesTogether`);
    /// - over a reader through the browser slice, which has no read of several
    ///   columns;
    /// - where the one read is refused before the gate (its range, its level,
    ///   its input over the ceiling, a period no bucket holds), since the
    ///   refusal may be one column's, or none's;
    /// - where a view's one read would not hold each column's own rows
    ///   (`IFactViewInputSeriesReader.ReadSeriesColumnsFrom`).
    let querySeriesColumns
        (deps: FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (request: FactSeriesColumnsQuery)
        : Async<Result<FactSeriesColumn list, string>> =
        async {
            let eachAlone () = async {
                let! columns =
                    request.Metrics
                    |> List.map (fun metric -> async {
                        let! series = querySeries deps scope principal (FactSeriesColumnsQuery.single metric request)

                        return { Metric = metric; Series = series }
                    })
                    |> Async.Sequential

                return Ok(List.ofArray columns)
            }

            match
                FactBrowseApi.seriesColumnsRefusal request.Metrics,
                seriesSource deps request.Grain request.PeriodFrom request.PeriodTo request.View
            with
            | Some refusal, _
            | None, Error refusal -> return Error refusal
            | None, Ok source ->
                let together = List.length request.Metrics > 1 && judgesTogether deps

                match source with
                | SeriesSource.Table grain when together ->
                    match! tableColumns deps scope principal grain request with
                    | Ok columns -> return Ok columns
                    | Error _ -> return! eachAlone ()
                | SeriesSource.ViewInputs(views, source) when together ->
                    let! columns =
                        views.ReadSeriesColumnsFrom(viewInputs deps scope principal, deps.Clock(), request, source)

                    return Ok columns
                | _ -> return! eachAlone ()
        }

    /// The API record over explicit dependencies, for one caller.
    let api (deps: FactBrowseDeps) (scope: ResolvedScope) (principal: string) : IFactBrowseApi = {
        ListTables = fun () -> listTables deps scope
        GetTable = getTable deps scope
        GetTableAsOf = getTableAsOf deps scope
        ListRuns = listRuns deps scope
        GetRunMovers = getRunMovers deps scope principal
        QueryRows = queryRows deps scope principal
        GetFact = getFact deps scope principal
        QuerySeries = querySeries deps scope principal
        QuerySeriesColumns = querySeriesColumns deps scope principal
        QuerySlice = querySlice deps scope principal
        QueryCoverage = queryCoverage deps scope principal
    }

    // ── HttpContext adapter ──────────────────────────────────────

    let private serviceOf<'T when 'T: not struct> (ctx: HttpContext) : 'T option =
        ServiceComposition.tryService<'T> ctx.RequestServices

    let private userIdOf (ctx: HttpContext) : string =
        match AccessContext.callerIdOf ctx.Items with
        | Some id -> id
        | _ -> "anonymous"

    let private unavailable: IFactBrowseApi =
        let refusal () = async {
            return Error "The fact store is not composed in this deployment — fact browsing is unavailable."
        }

        {
            ListTables = fun () -> refusal ()
            GetTable = fun _ -> refusal ()
            GetTableAsOf = fun _ -> refusal ()
            ListRuns = fun _ -> refusal ()
            GetRunMovers = fun _ -> refusal ()
            QueryRows = fun _ -> refusal ()
            GetFact = fun _ -> refusal ()
            QuerySeries = fun _ -> refusal ()
            QuerySeriesColumns = fun _ -> refusal ()
            QuerySlice = fun _ -> refusal ()
            QueryCoverage = fun _ -> refusal ()
        }

    /// The browse dependencies the request's composition holds, or `None`
    /// when the fact store or its disclosure gate is not composed. Public,
    /// so another in-process reader of the fact tables (the render tools)
    /// takes them as a value from this one resolution rather than resolving
    /// the container itself.
    let factBrowseDeps (ctx: HttpContext) : FactBrowseDeps option =
        match serviceOf<IFactStore> ctx, serviceOf<IFactDisclosureGate> ctx with
        | Some store, Some gate ->
            Some {
                Tables = serviceOf<IFactTableRegistry> ctx |> Option.defaultValue FactTableRegistry.empty
                Writer = serviceOf<IFactTableWriter> ctx
                Store = store
                // The composed held form (`FactsCompose`
                // registers it over the composed gate); a deployment that
                // registered only a gate gets that gate's held form.
                Gate =
                    serviceOf<IHeldFactDisclosureGate> ctx
                    |> Option.defaultWith (fun () -> FactDisclosureGate.held gate)
                Registry = serviceOf<IMetricRegistry> ctx
                Clock = fun () -> DateTime.UtcNow
                Views = serviceOf<IFactViewSeriesReader> ctx
            }
        | _ -> None

    /// The per-request API. The scope is the one the platform's scope
    /// resolution minted for this request (`ScopeResolution.forRequest`),
    /// the principal the request's user.
    let factBrowseApi (ctx: HttpContext) : IFactBrowseApi =
        match factBrowseDeps ctx with
        | Some deps -> api deps (StorageScopeResolver.ScopeResolution.forRequest ctx) (userIdOf ctx)
        | None -> unavailable

    // ── Per-run notification ─────────────────────────────────────

    let private noticeOptions =
        ToolUp.Remoting.Json.SystemTextJson.FableConverters.shared

    /// The notice a committed run publishes — counts only.
    let runNotice (tableId: string) (runId: string) (commit: FactTableCommit) : FactTableRunNotice = {
        TableId = tableId
        RunId = runId
        RowCount = commit.RowCount
        New = commit.Change.New
        Changed = commit.Change.Changed
        Unchanged = commit.Change.Unchanged
        Removed = commit.Change.Removed
    }

    /// Decorate a table writer so each successful `Commit` publishes ONE
    /// `CustomNotification` keyed `FactBrowseLinks.RunCommittedNotificationKey`
    /// to the run's scope. Every other member passes straight through — a
    /// run's provenance and options among them, untouched, and the orphan
    /// sweep. A publish failure
    /// never fails the commit: the run is already durable, and the notice is
    /// a refresh hint, not a record.
    let notifyingWriter (channel: INotificationChannel) (inner: IFactTableWriter) : IFactTableWriter =
        { new FactTableWriterDecorator(inner) with
            override _.Commit(scope: ResolvedScope, runId) = async {
                let scopeId = scope.ScopeId
                let! outcome = inner.Commit(scope, runId)

                match outcome with
                | Ok commit ->
                    let notice = runNotice commit.Watermark.TableId runId commit

                    try
                        let payload = JsonSerializer.Serialize(notice, noticeOptions)

                        do!
                            channel.Publish(
                                scopeId,
                                CustomNotification(FactBrowseLinks.RunCommittedNotificationKey, payload)
                            )
                    with _ ->
                        ()
                | Error _ -> ()

                return outcome
            }
        }
        :> IFactTableWriter

    let private decorateWriter (services: IServiceCollection) : IServiceCollection =
        // The inner writer is taken from the descriptor already in the
        // collection, never from the built provider — by then
        // `IFactTableWriter` resolves to this decorator and the factory
        // would recurse (the coverage-narrative decoration's shape).
        match
            ServiceComposition.captureDescriptor<IFactTableWriter> services
            |> Option.map _.Resolve
        with
        | None -> services
        | Some resolveInner ->
            services.AddSingleton<IFactTableWriter>(
                Func<IServiceProvider, IFactTableWriter>(fun sp ->
                    let writer = resolveInner sp

                    match ServiceComposition.tryService<INotificationChannel> sp with
                    | Some channel -> notifyingWriter channel writer
                    | None -> writer)
            )

    /// The mounted route handler.
    let handler: Giraffe.Core.HttpHandler =
        Api.make (factBrowseApi, routeBuilder = FactBrowseApi.routeBuilder)

    /// Compose the fact browse surface: mount `IFactBrowseApi` at
    /// `/api/_facts/browse/*` and decorate the composed table writer so a
    /// committed run publishes one notification.
    ///
    /// Requires the fact store (`ServerConfig.Stores.FactStore = FeatureMode.Enabled`,
    /// composed with `FactsCompose.withOptions`). Call it AFTER the
    /// `FactsComposeOptions.FactTableWriter` composition, so the writer it decorates is
    /// registered; without a writer the surface still mounts and every
    /// table reads as never refreshed. Under `FeatureMode.Disabled` the app is
    /// returned unchanged — a composition without this call is
    /// byte-for-byte unchanged (GP 11 / GP 13).
    /// **Adds** one handler, and the writer decoration through `ServerApp.addServiceConfig` (a later `withExtensions` keeps it).
    let withFactBrowse (app: ServerApp) : ServerApp =
        match app.Config.Stores.FactStore with
        | FeatureMode.Disabled -> app
        | FeatureMode.Enabled ->
            {
                app with
                    Extensions =
                        ComposeExtensions.addHandlers [ DescribedHandler.api<IFactBrowseApi> handler ] app.Extensions
            }
            |> ServerApp.addServiceConfig decorateWriter