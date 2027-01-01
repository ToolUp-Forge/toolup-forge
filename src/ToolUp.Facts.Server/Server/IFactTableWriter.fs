// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Text
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── IFactTableWriter ────────────────────────────────────────────────
//
// The seam a module writes a declared fact table through: open a run,
// write rows in batches, commit. The module names the table's LOGICAL
// identity (its declared id); the composition binds where it physically
// lives. No connection string, physical table name or storage type
// crosses this seam — a row is subject path + period + one value per
// declared metric column, and everything else is the writer's business.
//
// The commit is the one act a refresh is: it validates every row against
// the declaration (the subject path sits at the declared level, no
// subject-and-period key twice, every value the column's shape) and on
// ANY failure rejects the whole run and writes nothing, naming the rows —
// the `AssertBatch` all-or-nothing posture. On success it
// swaps the table's current run, mints the run's watermark, computes the
// change summary against the previous run, and writes ONE audit record
// for the run.
//
// **Six portability rules (GP 12), audited.**
//  1. Identity by value — scope, table and run ids are strings; rows,
//     records, watermarks and summaries are values. No handle, cursor or
//     connection is ever returned.
//  2. Async at every boundary — every member returns `Async<Result<_, _>>`.
//  3. Failure as data — every refusal is a `FactTableWriteError` case
//     naming what failed (the rejected rows by position); nothing throws
//     across the seam and no callback is taken.
//  4. Stateless between calls — a run's staged rows and its record live in
//     the backing store, keyed by run id; any instance (or replica) can
//     take the next call of a run another one opened.
//  5. No cross-shard ordering — the shard key is (scope, table). A table's
//     commit sequence is strictly increasing within its scope and nothing
//     is promised across tables or scopes. Within one run, batches are
//     ordered by the offset they were staged at; a run has one producer.
//  6. Precision at the lower bound — run and commit times are stamped at
//     second precision from the injected clock; staleness is measured
//     against the declared cadence at that precision, never finer.

/// One row of a declared fact table: a subject at the table's level, the
/// period the values describe, and one value per declared metric column.
type FactTableRow = {
    /// Member ids from the hierarchy's root level down to the table's
    /// level — exactly as many as the level's depth.
    Subject: string list
    /// The valid-time extent the values describe (half-open).
    Period: TemporalExtent
    /// One value per declared column, keyed by metric id. `Absent` records
    /// a queryable gap in any column.
    Values: Map<string, FactValue>
}

/// Why one row of a run cannot be committed.
type FactTableRowDefect = {
    /// The row's position in the run (0-based, in staging order).
    Position: int
    /// The row's readable subject (`hierarchy/member>member`).
    Subject: string
    /// What is wrong with it.
    Problem: string
}

/// A writer refusal. Every case names what it refused.
type FactTableWriteError =
    /// The table id is not declared in this composition.
    | FactTableUndeclared of tableId: string
    /// The table is declared but bound to a different store (or to none),
    /// so this writer does not write it.
    | FactTableNotBoundHere of tableId: string * boundTo: string option * writer: string
    /// No run with this id exists in the scope.
    | FactTableRunUnknown of runId: string
    /// The run is no longer open (committed, rejected or abandoned).
    | FactTableRunClosed of runId: string * status: string
    /// The commit validated the run and refused it; nothing was written.
    | FactTableRowsRejected of runId: string * defects: FactTableRowDefect list
    /// Another run of the table committed after this one was opened; this
    /// run's change summary would be computed against the wrong base.
    | FactTableCommitConflict of runId: string * openedAgainst: int64 * current: int64
    /// The backing store failed. The run is left open and the commit may
    /// be retried: facts are content-addressed, so a retry is exact.
    | FactTableStorageFailure of detail: string
    /// Another run of the table is open in the scope: a table
    /// takes one run at a time per scope. End that run (commit or abandon
    /// it) or let it pass the table's refresh cadence, then open again.
    | FactTableRunInProgress of tableId: string * openRunId: string
    /// The options a run was opened with cannot be honoured: an
    /// input hash not in the content-hash form, a slice that is not a
    /// half-open extent or that splits a committed row, or an option the
    /// writer does not support. Nothing was written.
    | FactTableRunOptionsRefused of tableId: string * reason: string

/// Rendering for a `FactTableWriteError`.
module FactTableWriteError =

    /// How many rejected rows a rendered refusal names before summarising.
    [<Literal>]
    let RenderedDefectCap = 20

    let private renderDefects (defects: FactTableRowDefect list) : string =
        let shown =
            defects
            |> List.truncate RenderedDefectCap
            |> List.map (fun d -> sprintf "row %d (%s): %s" d.Position d.Subject d.Problem)
            |> String.concat "; "

        if defects.Length > RenderedDefectCap then
            sprintf "%s; and %d more" shown (defects.Length - RenderedDefectCap)
        else
            shown

    /// A one-line, operator-readable account of the refusal.
    /// A refused run transition (`FactTableRun.tryOpen`) as the writer's
    /// error: the run is no longer open.
    let ofTransition (refused: FactTableRunTransitionError) : FactTableWriteError =
        FactTableRunClosed(refused.RunId, refused.Status)

    let describe (error: FactTableWriteError) : string =
        match error with
        | FactTableUndeclared tableId -> sprintf "fact table '%s' is not declared in this composition" tableId
        | FactTableNotBoundHere(tableId, boundTo, writer) ->
            sprintf
                "fact table '%s' is bound to %s, not to this writer ('%s')"
                tableId
                (boundTo |> Option.map (sprintf "'%s'") |> Option.defaultValue "no store")
                writer
        | FactTableRunUnknown runId -> sprintf "no fact-table run '%s' exists in this scope" runId
        | FactTableRunClosed(runId, status) -> sprintf "fact-table run '%s' is %s, not open" runId status
        | FactTableRowsRejected(runId, defects) ->
            sprintf
                "fact-table run '%s' was rejected and nothing was written — %d invalid row(s): %s"
                runId
                defects.Length
                (renderDefects defects)
        | FactTableCommitConflict(runId, openedAgainst, current) ->
            sprintf
                "fact-table run '%s' was opened against commit %d but the table is now at commit %d; open a new run"
                runId
                openedAgainst
                current
        | FactTableStorageFailure detail -> sprintf "fact-table storage failed: %s" detail
        | FactTableRunInProgress(tableId, openRunId) ->
            sprintf
                "fact table '%s' already has an open run '%s' in this scope; commit or abandon it before opening another"
                tableId
                openRunId
        | FactTableRunOptionsRefused(tableId, reason) ->
            sprintf "a run of fact table '%s' cannot be opened with these options: %s" tableId reason

// ─── Run provenance ──────────────────────────────────────────────────
//
// A run's facts are `Computed` by the table's producing operation — the
// table's own lineage — unless the run was OPENED with an imported
// provenance (`IFactTableWriter.OpenRun`'s `provenance`). An
// importing producer therefore writes through the COMPOSED writer, whatever
// store the table is bound to, and every decoration of it (the per-run
// browse notice, audit, budgets) reaches imported runs exactly as it
// reaches computed ones. A run opened with no provenance, or with
// `ComputedRun`, writes byte-for-byte what it wrote before (GP 11).

/// One imported cell's disclosure as its origin published it.
type FactTableImportedCell = {
    /// The row's subject path in the importing table.
    Subject: string list
    /// The column's metric id.
    Metric: string
    /// The row's period start.
    From: DateTime
    /// The row's period end.
    To: DateTime
    /// What the origin published the cell at.
    Disclosure: Disclosure
}

/// One origin of an imported run: the rows under one root subject member.
type FactTableImportOrigin = {
    /// The root member the origin's rows sit under.
    RootMember: string
    /// The certificate the origin's facts name (`Imported certificateRef`).
    CertificateRef: string
    /// The evidence trigger the origin's facts carry.
    TriggerRef: string
    /// When set, the origin is withdrawn: the absences the run mints for
    /// its rows name this reason rather than the run.
    Withdrawal: string option
    /// The cells the origin published, with their disclosures.
    Cells: FactTableImportedCell list
}

/// Where a run's facts come from. Part of the `IFactTableWriter` contract:
/// every writer, and every decorator of one, honours it.
type FactTableRunProvenance =
    /// Computed by the table's producing operation — the default.
    | ComputedRun
    /// Imported: a row under an origin's root member is written with
    /// `Imported` provenance naming the origin's certificate, evidence naming
    /// the origin, and a disclosure no wider than the origin published it —
    /// the floor of the two (`Disclosure.floor`), and `Internal` for a cell
    /// the origin did not place. A row under no origin stays `Computed`.
    | ImportedRun of origins: FactTableImportOrigin list

// ─── Run options: inputs, the period slice, method and history ───────
//
// A daily producer publishes one day per run. Two declarations make that
// cheap and auditable, and both are made when the run is OPENED, so any
// instance can commit the run (rule 4):
//
//  - **Inputs** — the content hashes of the files or objects the run was
//    computed from. Every fact the run commits names them in its evidence
//    (`Evidence.InputHashes`, in the `InputHash` form), so a number reaches
//    the upload it came from in one hop.
//  - **Period slice** — the half-open extent the run replaces. Its rows
//    must sit inside it, and the commit withdraws only the table's rows
//    inside it: every committed row outside the slice stands, unrewritten.
//    No slice replaces the whole table, as before (GP 11).
//
// A run opened with no options, or with `FactTableRunOptions.none`, writes
// byte-for-byte what it wrote before.
//
// **Method.** A third declaration names the derivation that
// produced the run — its id and version (`DeclaredMethod`). Every fact the run
// writes carries it in its evidence (`DeclaredMethod.ofEvidence`), so a fact
// names the method as well as the inputs. The method enters each fact's
// content address but not its lineage: the facts of a table stay ONE lineage
// whatever method wrote them (still `Computed(producingOperation,
// "v<schemaVersion>", tableId)`), so a run by method M2 supersedes the facts M1
// wrote for the same subject and period exactly as a same-method run does.
//
// **History.** A fourth declaration says the run loads past periods rather
// than delivering news (`FactTableRunOptions.asHistory`). The writer commits it
// exactly as it would any other run and keeps the mark on the run's record, so
// the triggers that read the record enqueue nothing for its commit and say why.
// Loaded in date order, each past period would otherwise be the newest the table
// holds when it arrives, and fire as a delivery does.
//
// **Delivery.** A fifth declaration names the delivery the run belongs to
// (`FactTableRunOptions.withDelivery`). The writer keeps it on the run's record
// and writes nothing else differently: it enters no fact. The delivery trigger
// groups a unit of work's commits by it, so a delivery whose runs each declare
// their own period's input is still one delivery. Without it the declared
// inputs name the delivery, as before.

/// What a run declares beyond its table and provenance. Part of
/// the `IFactTableWriter` contract: every writer honours it or refuses the
/// run with `FactTableRunOptionsRefused`, and every decorator passes it on
/// untouched.
type FactTableRunOptions = {
    /// The content hashes of the inputs the run was computed from, each in
    /// the `InputHash` form (`sha256:<64 lowercase hex>`). Every fact the run
    /// commits, absences included, carries them among its input hashes.
    /// Empty declares nothing.
    Inputs: string list
    /// The period slice the run replaces — usually one period at the
    /// table's `PeriodGrain`. `None` replaces the whole table.
    Slice: TemporalExtent option
    /// The method that produced the run. Every fact the run
    /// commits, absences included, names it in its evidence. `None`
    /// declares nothing.
    Method: DeclaredMethod option
    /// Whether the run loads past periods rather than delivering news. It
    /// commits as any other run, and its commit enqueues no triggered run:
    /// neither the delivery trigger nor a tolerance trigger fires for it, and
    /// each says so. `false` declares nothing.
    History: bool
    /// The delivery the run belongs to. Within a unit of work the delivery
    /// trigger fires once per delivery, and runs that declare one identity
    /// are one delivery whatever inputs each declares, so a delivery that
    /// declares one input per period fires once, over its newest period. It
    /// enters no fact. `None` declares none: the declared inputs name the
    /// delivery.
    Delivery: string option
}

/// Construction and validation of `FactTableRunOptions`.
module FactTableRunOptions =

    /// No options: the run replaces the whole table and names no inputs.
    let none: FactTableRunOptions = {
        Inputs = []
        Slice = None
        Method = None
        History = false
        Delivery = None
    }

    /// Name the inputs the run was computed from.
    let withInputs (inputs: string list) (options: FactTableRunOptions) : FactTableRunOptions = {
        options with
            Inputs = inputs
    }

    /// Replace only the given period slice.
    let forSlice (slice: TemporalExtent) (options: FactTableRunOptions) : FactTableRunOptions = {
        options with
            Slice = Some slice
    }

    /// Name the method that produced the run.
    let withMethod (method: DeclaredMethod) (options: FactTableRunOptions) : FactTableRunOptions = {
        options with
            Method = Some method
    }

    /// Mark the run as a history load: its commit enqueues no triggered run.
    let asHistory (options: FactTableRunOptions) : FactTableRunOptions = { options with History = true }

    /// Name the delivery the run belongs to: the delivery trigger fires once
    /// per delivery in a unit of work, whatever inputs its runs declare.
    let withDelivery (delivery: string) (options: FactTableRunOptions) : FactTableRunOptions = {
        options with
            Delivery = Some delivery
    }

    /// Whether the options declare nothing (`none`, or an omitted argument).
    let isNone (options: FactTableRunOptions) : bool =
        List.isEmpty options.Inputs
        && options.Slice.IsNone
        && options.Method.IsNone
        && not options.History
        && options.Delivery.IsNone

    /// Why a declared delivery cannot be honoured, if it cannot: it must
    /// name something, and carry no control character.
    let private deliveryProblem (delivery: string) : string option =
        if String.IsNullOrWhiteSpace delivery then
            Some "the delivery is blank"
        elif delivery |> Seq.exists Char.IsControl then
            Some "the delivery carries a control character"
        else
            None

    /// The options as a writer keeps them: each input once, in ordinal
    /// order — or the reason they cannot be honoured.
    let normalise (options: FactTableRunOptions) : Result<FactTableRunOptions, string> =
        let inputs = if isNull (box options.Inputs) then [] else options.Inputs

        match inputs |> List.filter (InputHash.isContentHash >> not) with
        | bad :: _ ->
            Error(
                sprintf
                    "input '%s' is not a content hash in the <algorithm>:<lowercase hex> form (at least %d hex digits)"
                    bad
                    InputHash.MinimumDigits
            )
        | [] ->
            match
                options.Slice,
                options.Method |> Option.bind DeclaredMethod.problem,
                options.Delivery |> Option.bind deliveryProblem
            with
            | Some slice, _, _ when slice.From >= slice.To ->
                Error(
                    sprintf
                        "the slice %s..%s is not a half-open extent"
                        ((Instant.toDateTime slice.From).ToString "o")
                        ((Instant.toDateTime slice.To).ToString "o")
                )
            | _, Some problem, _
            | _, None, Some problem -> Error problem
            | slice, None, None ->
                Ok {
                    Inputs =
                        inputs
                        |> List.distinct
                        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                    Slice = slice
                    Method = options.Method
                    History = options.History
                    Delivery = options.Delivery
                }

    /// The options as the run record keeps them.
    let toRun (options: FactTableRunOptions) : RunOptions = {
        RunOptions.Inputs = options.Inputs
        RunOptions.Slice =
            options.Slice
            |> Option.map (fun slice -> {
                RunSlice.From = Instant.toDateTime slice.From
                RunSlice.To = Instant.toDateTime slice.To
                RunSlice.Label = slice.Label
            })
        RunOptions.Method =
            options.Method
            |> Option.map (fun m -> {
                RunMethod.MethodId = m.MethodId
                RunMethod.MethodVersion = m.MethodVersion
            })
        RunOptions.History = options.History
        RunOptions.Delivery = options.Delivery
    }

    /// The options a run record keeps, as a writer honours them.
    let ofRun (options: RunOptions) : FactTableRunOptions = {
        Inputs = options.Inputs
        Slice =
            options.Slice
            |> Option.map (fun slice -> {
                From = Instant.ofDateTime slice.From
                To = Instant.ofDateTime slice.To
                Label = slice.Label
            })
        Method =
            options.Method
            |> Option.map (fun m -> {
                MethodId = m.MethodId
                MethodVersion = m.MethodVersion
            })
        History = options.History
        Delivery = options.Delivery
    }

    /// Whether a period lies inside a slice.
    let contains (slice: TemporalExtent) (from: Instant) (``to``: Instant) : bool =
        from >= slice.From && ``to`` <= slice.To

    /// Whether a period overlaps a slice without lying inside it — a
    /// committed row such a slice would split.
    let splits (slice: TemporalExtent) (from: Instant) (``to``: Instant) : bool =
        from < slice.To && ``to`` > slice.From && not (contains slice from ``to``)

    /// The draft rewrite the options imply: the inputs, then the declared
    /// method's token, join every draft's input hashes. Identity when the
    /// options name neither.
    let rewrite (options: FactTableRunOptions) : FactDraft -> FactDraft =
        match
            options.Inputs
            @ (options.Method |> Option.map DeclaredMethod.token |> Option.toList)
        with
        | [] -> id
        | inputs ->
            fun (draft: FactDraft) -> {
                draft with
                    Evidence = {
                        draft.Evidence with
                            InputHashes = draft.Evidence.InputHashes @ inputs
                    }
            }

/// The seam a producer writes a declared fact table through.
type IFactTableWriter =
    /// Open a run of a declared table in a scope. The run stages rows and
    /// makes nothing visible until it commits.
    ///
    /// `provenance` says where the run's facts come from, and the
    /// writer keeps it with the run until the run ends: omitted, or
    /// `ComputedRun`, the run writes the table's own lineage exactly as
    /// before; `ImportedRun` writes each origin's rows `Imported`, per
    /// `FactTableRunProvenance.rewrite`. A decorator hands it to the writer
    /// it decorates untouched — an omitted provenance stays omitted.
    ///
    /// `options` names the inputs the run was computed from, the
    /// period slice it replaces, its method and whether it loads history
    /// (`FactTableRunOptions`); omitted, or
    /// `FactTableRunOptions.none`, the run replaces the whole table as
    /// before. A writer that cannot honour them refuses the run with
    /// `FactTableRunOptionsRefused`; a decorator passes them on untouched.
    ///
    /// A table takes ONE open run per scope: while another run
    /// of it is open, and within the table's refresh cadence, the open is
    /// refused with `FactTableRunInProgress` naming that run.
    abstract OpenRun:
        scope: ResolvedScope * tableId: string * ?provenance: FactTableRunProvenance * ?options: FactTableRunOptions ->
            Async<Result<FactTableRunRecord, FactTableWriteError>>

    /// Stage a batch of rows on an open run. Rows are validated at commit,
    /// not here, so a producer streams without a round trip per defect.
    /// Returns the run's record with its updated staged-row count.
    abstract WriteRows:
        scope: ResolvedScope * runId: string * rows: FactTableRow list ->
            Async<Result<FactTableRunRecord, FactTableWriteError>>

    /// Commit an open run: validate every staged row against the
    /// declaration and either reject the whole run (writing nothing, naming
    /// the rows) or swap it in as the table's current content, minting its
    /// watermark, its change summary and ONE audit record.
    abstract Commit: scope: ResolvedScope * runId: string -> Async<Result<FactTableCommit, FactTableWriteError>>

    /// End an open run without committing it. For a `Required` table the
    /// run then reads as a failed run.
    abstract Abandon:
        scope: ResolvedScope * runId: string * reason: string -> Async<Result<FactTableRunRecord, FactTableWriteError>>

    /// Every run of a table in a scope, most recently opened first.
    abstract Runs: scope: ResolvedScope * tableId: string -> Async<Result<FactTableRunRecord list, FactTableWriteError>>

    /// A table's standing: freshness against its cadence, its last commit,
    /// and its latest run's derived outcome.
    abstract Status: scope: ResolvedScope * tableId: string -> Async<Result<FactTableStatus, FactTableWriteError>>

/// Pure row validation against a declaration — shared by every writer so
/// "what a valid run is" has one definition.
module FactTableValidation =

    /// The readable subject of a row (`hierarchy/member>member`).
    let subjectText (table: FactTableDefinition) (row: FactTableRow) : string =
        let subject: SubjectRef = {
            Hierarchy = table.Hierarchy
            Path = row.Subject
        }

        Fact.subjectRendering subject

    let private shapeOf (value: FactValue) : FactTableValueShape option =
        match value with
        | Scalar _ -> Some FactTableValueShape.Scalar
        | Interval _ -> Some FactTableValueShape.Interval
        | Distribution _ -> Some FactTableValueShape.Distribution
        | Categorical _ -> Some FactTableValueShape.Categorical
        | Series _ -> Some FactTableValueShape.Series
        | Absent _ -> None

    /// Every defect in a run's rows, given the table's declaration and its
    /// registered hierarchy (`None` when the hierarchy is not registered,
    /// which makes every row unplaceable). Rows are `(position, row)`.
    let defects
        (table: FactTableDefinition)
        (hierarchy: SubjectDefinition option)
        (rows: (int * FactTableRow) list)
        : FactTableRowDefect list =
        let depth =
            hierarchy |> Option.bind (fun h -> FactTableDefinition.levelDepth h table.Level)

        let declared = table.Columns |> List.map (fun c -> c.Metric, c.Shape) |> Map.ofList

        let perRow =
            rows
            |> List.collect (fun (position, row) ->
                let problem text : FactTableRowDefect = {
                    Position = position
                    Subject = subjectText table row
                    Problem = text
                }

                [
                    match depth with
                    | None ->
                        problem (
                            sprintf
                                "level '%s' of hierarchy '%s' is not registered, so no subject can sit at it"
                                table.Level
                                table.Hierarchy
                        )
                    | Some d when row.Subject.Length <> d ->
                        problem (
                            sprintf
                                "subject path has %d member(s) but level '%s' sits at depth %d"
                                row.Subject.Length
                                table.Level
                                d
                        )
                    | Some _ -> ()

                    if row.Subject |> List.exists String.IsNullOrWhiteSpace then
                        problem "subject path has an empty member id"

                    if row.Period.From >= row.Period.To then
                        problem "period is not a half-open [From, To) extent"

                    for column in table.Columns do
                        match row.Values |> Map.tryFind column.Metric with
                        | None -> problem (sprintf "no value for column '%s'" column.Metric)
                        | Some value ->
                            match shapeOf value with
                            | Some shape when shape <> column.Shape ->
                                problem (
                                    sprintf
                                        "column '%s' is declared %A but the value is %A"
                                        column.Metric
                                        column.Shape
                                        shape
                                )
                            | _ -> ()

                    for metricId in row.Values |> Map.keys do
                        if not (declared.ContainsKey metricId) then
                            problem (sprintf "'%s' is not a column of this table" metricId)
                ])

        let duplicateKeys =
            rows
            |> List.groupBy (fun (_, row) -> row.Subject, row.Period.From, row.Period.To)
            |> List.collect (fun (_, group) ->
                match group with
                | []
                | [ _ ] -> []
                | (first, _) :: rest ->
                    rest
                    |> List.map (fun (position, row) -> {
                        FactTableRowDefect.Position = position
                        Subject = subjectText table row
                        Problem = sprintf "duplicates the subject-and-period key of row %d" first
                    }))

        perRow @ duplicateKeys |> List.sortBy _.Position

    /// The rows of a run whose period lies outside the slice it was opened
    /// to replace. Empty when the run replaces the whole table.
    let outsideSlice
        (table: FactTableDefinition)
        (slice: TemporalExtent option)
        (rows: (int * FactTableRow) list)
        : FactTableRowDefect list =
        match slice with
        | None -> []
        | Some slice ->
            rows
            |> List.filter (fun (_, row) -> not (FactTableRunOptions.contains slice row.Period.From row.Period.To))
            |> List.map (fun (position, row) -> {
                Position = position
                Subject = subjectText table row
                Problem =
                    sprintf
                        "the period %s..%s lies outside the run's slice %s..%s"
                        ((Instant.toDateTime row.Period.From).ToString "o")
                        ((Instant.toDateTime row.Period.To).ToString "o")
                        ((Instant.toDateTime slice.From).ToString "o")
                        ((Instant.toDateTime slice.To).ToString "o")
            })

// ─── Snapshots, digests and change summaries ─────────────────────────

/// One cell of a committed run, as the next commit compares against it.
type FactTableSnapshotCell = {
    /// The column's metric id.
    Metric: string
    /// `Fact.valueHash` of the cell's value.
    ValueHash: string
    /// The scalar value, when the cell is a `Scalar` — the movers read it.
    ScalarValue: decimal option
}

/// One row of a committed run.
type FactTableSnapshotRow = {
    /// Member ids from the hierarchy's root down to the table's level.
    Subject: string list
    /// Start of the row's period (inclusive).
    From: DateTime
    /// End of the row's period (exclusive).
    To: DateTime
    /// The period's optional human label.
    Label: string option
    /// One cell per declared column, in column order.
    Cells: FactTableSnapshotCell list
}

/// The rows a run committed — what the next run's change summary and its
/// removed-row handling are computed against.
type FactTableSnapshot = {
    /// The table the snapshot belongs to.
    TableId: string
    /// The commit sequence that produced it.
    Sequence: int64
    /// The committed rows, in canonical order.
    Rows: FactTableSnapshotRow list
}

/// Pure snapshot construction, digests and change summaries.
module FactTableSnapshot =

    let private scalarOf (value: FactValue) : decimal option =
        match value with
        | Scalar d -> Some(DecimalText.toDecimal d)
        | _ -> None

    /// The snapshot of a validated run's rows, in canonical order (subject,
    /// then period), each row's cells in column order.
    let ofRows (table: FactTableDefinition) (sequence: int64) (rows: FactTableRow list) : FactTableSnapshot = {
        TableId = table.Id
        Sequence = sequence
        Rows =
            rows
            |> List.map (fun row -> {
                FactTableSnapshotRow.Subject = row.Subject
                From = Instant.toDateTime row.Period.From
                To = Instant.toDateTime row.Period.To
                Label = row.Period.Label
                Cells =
                    table.Columns
                    |> List.map (fun column ->
                        let value = row.Values |> Map.find column.Metric

                        {
                            FactTableSnapshotCell.Metric = column.Metric
                            ValueHash = Fact.valueHash value
                            ScalarValue = scalarOf value
                        })
            })
            |> List.sortBy (fun r -> r.Subject, r.From, r.To)
    }

    let private key (row: FactTableSnapshotRow) = row.Subject, row.From, row.To

    /// The digest of one period's rows, framed by `CanonicalFrame`: the
    /// label, then per row in subject order its subject path (count first)
    /// and its cells (count first, each metric and value hash).
    let internal periodDigest (rows: FactTableSnapshotRow list) : string =
        CanonicalFrame.digest [
            "fact-table-period"
            for r in rows |> List.sortBy _.Subject do
                string r.Subject.Length
                yield! r.Subject
                string r.Cells.Length

                for c in r.Cells do
                    c.Metric
                    c.ValueHash
        ]

    /// The days of one range of a table's period index: a period belongs to
    /// the range that holds its start. The same for every table and grain,
    /// so the digest is a function of the periods alone.
    [<Literal>]
    let internal PeriodRangeDays = 64

    let private rangeEpoch = DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    /// The range of the period index a period starting at `from` belongs to:
    /// whole ranges of `PeriodRangeDays` since 1970-01-01, counted down for a
    /// start before it.
    let internal periodRange (from: DateTime) : int64 =
        let span = int64 PeriodRangeDays * TimeSpan.TicksPerDay
        let offset = (Instant.toDateTime (Instant.ofDateTime from)).Ticks - rangeEpoch.Ticks
        let range = offset / span
        if offset % span < 0L then range - 1L else range

    /// The digest of one range's periods: the range, then each period's
    /// endpoints, row count and `periodDigest` in period order.
    let internal ofRangeDigests (range: int64) (periods: (DateTime * DateTime * int * string) list) : string =
        CanonicalFrame.digest [
            "fact-table-period-range"
            string range
            for from, ``to``, rows, digest in periods |> List.sortBy (fun (from, ``to``, _, _) -> from, ``to``) do
                (Instant.toDateTime (Instant.ofDateTime from)).ToString("o")
                (Instant.toDateTime (Instant.ofDateTime ``to``)).ToString("o")
                string rows
                digest
        ]

    /// A table's digest from its ranges' digests (`ofRangeDigests`): the
    /// table, the range's length, then each range and its digest in range
    /// order. A commit that rewrites one range digests the table from the
    /// other ranges' digests, never folding over every period.
    let internal ofRanges (tableId: string) (ranges: (int64 * string) list) : string =
        CanonicalFrame.digest [
            "fact-table-period-index"
            tableId
            string PeriodRangeDays
            for range, digest in ranges |> List.sortBy fst do
                string range
                digest
        ]

    /// A table's digest from its periods' — each period's endpoints, row
    /// count and `periodDigest` — so a writer that keeps its rows by period
    /// digests the table without reading them.
    let internal ofPeriodDigests (tableId: string) (periods: (DateTime * DateTime * int * string) list) : string =
        periods
        |> List.groupBy (fun (from, _, _, _) -> periodRange from)
        |> List.map (fun (range, held) -> range, ofRangeDigests range held)
        |> ofRanges tableId

    /// SHA-256 over the snapshot's canonical content — the watermark's
    /// content digest. Two runs committing the same rows digest the same.
    ///
    /// A two-level `CanonicalFrame` tree: the periods are grouped into fixed
    /// ranges of `PeriodRangeDays` days by their start; each range digests its
    /// periods' endpoints, row counts and row digests (`periodDigest`), and the table
    /// digests its id, the range's length and each range's digest.
    let digest (snapshot: FactTableSnapshot) : string =
        snapshot.Rows
        |> List.groupBy (fun r -> r.From, r.To)
        |> List.map (fun ((from, ``to``), rows) -> from, ``to``, rows.Length, periodDigest rows)
        |> ofPeriodDigests snapshot.TableId

    /// The readable period of a snapshot row.
    let periodText (row: FactTableSnapshotRow) : string =
        match row.Label with
        | Some label -> label
        | None -> sprintf "%s..%s" (row.From.ToString("o")) (row.To.ToString("o"))

    /// The change from `previous` (the last committed run, if any) to
    /// `current`: rows new / changed / unchanged / removed, and the scalar
    /// cells that moved most.
    let changes
        (hierarchy: string)
        (previous: FactTableSnapshot option)
        (current: FactTableSnapshot)
        : FactTableChangeSummary =
        let before =
            previous
            |> Option.map (fun p -> p.Rows |> List.map (fun r -> key r, r) |> Map.ofList)
            |> Option.defaultValue Map.empty

        let now = current.Rows |> List.map (fun r -> key r, r) |> Map.ofList

        // Per current row: `None` when new, else the cells that moved.
        let compared =
            current.Rows
            |> List.map (fun (row: FactTableSnapshotRow) ->
                match before |> Map.tryFind (key row) with
                | None -> row, None
                | Some old ->
                    let oldCells = old.Cells |> List.map (fun c -> c.Metric, c) |> Map.ofList

                    let moved =
                        row.Cells
                        |> List.choose (fun c ->
                            match oldCells |> Map.tryFind c.Metric with
                            | Some o when o.ValueHash = c.ValueHash -> None
                            | o -> Some(c, o))

                    row, Some moved)

        let movers =
            compared
            |> List.collect (fun (row, moved) ->
                moved
                |> Option.defaultValue []
                |> List.choose (fun (c, old) ->
                    match old |> Option.bind _.ScalarValue, c.ScalarValue with
                    | Some previousValue, Some currentValue ->
                        let subject: SubjectRef = {
                            Hierarchy = hierarchy
                            Path = row.Subject
                        }

                        let mover: FactTableMover = {
                            Metric = c.Metric
                            Subject = Fact.subjectRendering subject
                            Period = periodText row
                            Previous = previousValue
                            Current = currentValue
                            Delta = currentValue - previousValue
                        }

                        Some mover
                    | _ -> None))

        let count predicate =
            compared |> List.filter (fun (_, moved) -> predicate moved) |> List.length

        let summary: FactTableChangeSummary = {
            New = count Option.isNone
            Changed = count (fun moved -> moved |> Option.exists (List.isEmpty >> not))
            Unchanged = count (fun moved -> moved |> Option.exists List.isEmpty)
            Removed = before |> Map.filter (fun k _ -> not (now.ContainsKey k)) |> Map.count
            LargestMovers =
                movers
                |> List.sortBy (fun m -> -(abs m.Delta), m.Metric, m.Subject)
                |> List.truncate FactTableChangeSummary.MoverCap
        }

        summary

    /// Rows of `previous` that `current` no longer carries.
    let removedRows (previous: FactTableSnapshot option) (current: FactTableSnapshot) : FactTableSnapshotRow list =
        match previous with
        | None -> []
        | Some p ->
            let now = current.Rows |> List.map key |> Set.ofList
            p.Rows |> List.filter (fun r -> not (now.Contains(key r)))

// ─── Audit (GP 6) ────────────────────────────────────────────────────

/// Event types the fact-table writer audits under the fact tier's reserved
/// `_facts` source module — one record per run, never per row.
module FactTableEvents =

    /// A run committed.
    [<Literal>]
    let RunCommittedType = "FactTableRunCommitted"

    /// A run was refused at commit; nothing was written.
    [<Literal>]
    let RunRejectedType = "FactTableRunRejected"

    /// A run was ended without a commit.
    [<Literal>]
    let RunAbandonedType = "FactTableRunAbandoned"

/// Payload of every fact-table run audit record.
type FactTableRunEvent = {
    /// The table the run refreshed.
    TableId: string
    /// The run's identity.
    RunId: string
    /// The declaration's schema version the run was opened under.
    SchemaVersion: int
    /// The table's requirement, so a reader can tell a failed required run
    /// from a discarded optional one without the declaration.
    Required: bool
    /// `Committed` / `Rejected` / `Abandoned`.
    Outcome: string
    /// The commit, for a committed run.
    Commit: FactTableCommit option
    /// The refusal or the producer's reason, for a run that did not commit.
    Reason: string option
    /// Rows staged when the run ended.
    StagedRows: int
}

// ─── The default writer ──────────────────────────────────────────────

/// Blob I/O shared by the default writer (JSON through the platform's F#
/// converter set, with a fact's period and value in their stored shapes:
/// `FactStorageJson`).
module internal FactTableBlobIo =

    let private jsonOptions = FactStorageJson.options

    let serialize (value: 'T) : string =
        JsonSerializer.Serialize(value, jsonOptions)

    let deserialize<'T> (name: string) (bytes: byte[]) : Result<'T, FactTableWriteError> =
        try
            Ok(JsonSerializer.Deserialize<'T>(Encoding.UTF8.GetString bytes, jsonOptions))
        with ex ->
            Error(FactTableStorageFailure(sprintf "'%s' is unreadable: %s" name ex.Message))

    let put
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (value: 'T)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match! storage.Upload(scopeId, name, Encoding.UTF8.GetBytes(serialize value)) with
            | Ok _ -> return Ok()
            | Error e -> return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
        }

    /// A blob's bytes, or `None` when it does not exist: one round trip for a
    /// blob that is there. `IBlobStorage.Download` answers a missing blob and
    /// a failed read with the same untyped `Error`, so only a download that
    /// fails pays a second call, the existence probe that tells them apart.
    /// A blob the probe finds may have been created between the two calls, so
    /// it is downloaded once more; when that download fails too the read is a
    /// failure, never absent.
    let tryDownload
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<byte[] option, FactTableWriteError>> =
        async {
            match! storage.Download(scopeId, name) with
            | Ok bytes -> return Ok(Some bytes)
            | Error _ ->
                let! exists = storage.Exists(scopeId, name)

                if exists then
                    match! storage.Download(scopeId, name) with
                    | Ok bytes -> return Ok(Some bytes)
                    | Error e -> return Error(FactTableStorageFailure(sprintf "read of '%s' failed: %s" name e))
                else
                    return Ok None
        }

    let tryGet<'T>
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<'T option, FactTableWriteError>> =
        async {
            match! tryDownload storage scopeId name with
            | Ok(Some bytes) -> return deserialize<'T> name bytes |> Result.map Some
            | Ok None -> return Ok None
            | Error e -> return Error e
        }

/// Run-record reads: every reader of a stored run record goes
/// through here, so a record written before the options were kept reads with
/// `Options = RunOptions.empty` wherever it is read.
module internal FactTableRunRecordIo =

    let tryGet
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<FactTableRunRecord option, FactTableWriteError>> =
        async {
            let! read = FactTableBlobIo.tryGet<FactTableRunRecord> storage scopeId name
            return read |> Result.map (Option.map FactTableRunRecord.ofStored)
        }

/// The pointer a committed run swaps in: the table's current commit.
type FactTableHead = {
    /// The table's current commit sequence.
    Sequence: int64
    /// The run that committed it.
    RunId: string
    /// What that run committed.
    Commit: FactTableCommit
}

/// One period of a table's committed rows, as the table's head records it.
type internal FactTablePeriodEntry = {
    /// Start of the period (inclusive).
    From: DateTime
    /// End of the period (exclusive).
    To: DateTime
    /// How many committed rows the period holds.
    Rows: int
    /// `FactTableSnapshot.periodDigest` of those rows.
    Digest: string
    /// The chunk that keeps them, which may keep other periods' rows too.
    Chunk: string
}

/// The stored form of the default writer's head: `FactTableHead`'s members,
/// so a reader of the public head reads it, and where the table's committed
/// rows are kept. A head this release writes over conditional writes names
/// the table's period index in `IndexRoot`, a member no earlier release
/// reads; one written without them names it in `Index`. Neither holds a
/// period. A head of the release before the period index holds every period
/// itself; one of the release before that holds neither, and its rows are one
/// whole-table snapshot. A release that does not read the member a head names
/// its rows in finds neither and refuses the table's commits for the missing
/// snapshot, never reading the table as empty.
type internal FactTableStoredHead = {
    /// The table's current commit sequence.
    Sequence: int64
    /// The run that committed it.
    RunId: string
    /// What that run committed. A head written over conditional writes
    /// (`RootDigest` set) is written before the commit's facts are asserted:
    /// its receipt is a placeholder (`FactsWritten` 0, `BatchDigest` empty),
    /// and the commit with its receipt is the run's record's once the run
    /// reads `Committed`. A head written without them carries the receipt.
    Commit: FactTableCommit
    /// The committed rows by period, in period order: a head of the release
    /// before the period index.
    Periods: FactTablePeriodEntry list option
    /// The root of the table's period index (`FactTablePeriodIndex`), on a
    /// head written without conditional writes or by an earlier release.
    Index: string option
    /// The root of the table's period index, on a head written over
    /// conditional writes: kept out of `Index` so that no earlier release,
    /// which cannot settle the head's commit, commits over it.
    IndexRoot: string option
    /// Unique to each write, so every write of the head mints a new etag on
    /// a store that mints etags from the content. `null` in a head written
    /// without conditional writes, or by an earlier release.
    Stamp: string
    /// The sequence from which every head write settled the run of the head
    /// it replaced before replacing it; `None` where no head write proves it.
    SettledFrom: int64 option
    /// SHA-256 of the index root's bytes as written, which carry the commit's
    /// settlement: set on a head written over conditional writes, whose
    /// commit is settled (its facts asserted and its run recorded) after the
    /// head moves.
    RootDigest: string option
}

/// Where a stored head names the table's committed rows.
module internal FactTableStoredHead =

    /// The root of the head's period index: `IndexRoot`, else `Index`. Every
    /// reader of a stored head's index reads it here.
    let indexOf (head: FactTableStoredHead) =
        match head.IndexRoot with
        | Some root -> Some root
        | None -> head.Index

/// One column's drafting inputs, as the committing call declared them.
type internal FactTableSettledColumn = {
    Metric: string
    Disclosure: FactTableDisclosure
}

/// The drafting inputs of a table as the committing call declared it: what
/// a settle drafts from, whatever the settling host declares.
type internal FactTableSettledDeclaration = {
    TableId: string
    ProducingOperation: string
    SchemaVersion: int
    Hierarchy: string
    HistoryMode: FactTableHistoryMode
    Columns: FactTableSettledColumn list
}

/// What recreating a run's record needs.
type internal FactTableSettledRecord = {
    OpenedAt: DateTime
    BaseSequence: int64
    SchemaVersion: int
    RecordVersion: int
}

/// The head a commit replaced, as stored, and its run's receipt.
type internal FactTableSettledBase = {
    Head: FactTableStoredHead
    FactsWritten: int
    BatchDigest: string
}

/// Everything a call that did not make a commit needs to settle it that the
/// head and the run's own staged blobs do not hold. Kept in the commit's
/// index root, which the head binds by `RootDigest`.
type internal FactTableSettlement = {
    /// The release's way of deriving facts from rows: a settler of another
    /// version asserts nothing.
    DerivationVersion: int
    /// `FactTableSettlement.draftsDigest` over the commit's drafts, in order.
    Drafts: string
    Declaration: FactTableSettledDeclaration
    /// The run's options, as the commit honoured them.
    Options: FactTableRunOptions
    /// SHA-256 of the run's kept provenance as the commit read it; `None` for
    /// a computed run, which keeps none.
    Provenance: string option
    /// The staged batches the commit read, by offset, in order.
    Batches: int list
    /// The rows the commit read.
    Rows: int
    Record: FactTableSettledRecord
    /// The head the commit replaced; `None` for a table's first commit.
    Base: FactTableSettledBase option
}

/// How a settlement is made and checked.
module internal FactTableSettlement =

    /// The version of the derivation of facts from rows this release makes.
    /// Raise it with any change to what a commit's drafts are for given rows:
    /// a commit left unsettled is then refused by a release of another
    /// version, never settled with other facts.
    [<Literal>]
    let DerivationVersion = 1

    /// SHA-256 of bytes, as lowercase hex.
    let sha256 (bytes: byte[]) : string =
        Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant()

    /// The digest over drafts in order: each draft's content address, and
    /// what the address leaves out that the stored fact keeps.
    let draftsDigest (drafts: FactDraft list) : string =
        CanonicalFrame.digest [
            "fact-table-drafts"
            for draft in drafts do
                (FactWrite.address draft).FactId
                FactTableBlobIo.serialize draft.Disclosure
                defaultArg draft.Evidence.ResultRef ""
                defaultArg draft.Evidence.TriggerRef ""
                Fact.valueHash draft.Value
        ]

    /// The declaration of `table`, as a settlement keeps it.
    let declare (table: FactTableDefinition) : FactTableSettledDeclaration = {
        TableId = table.Id
        ProducingOperation = table.ProducingOperation
        SchemaVersion = table.SchemaVersion
        Hierarchy = table.Hierarchy
        HistoryMode = table.HistoryMode
        Columns =
            table.Columns
            |> List.map (fun c -> {
                Metric = c.Metric
                Disclosure = FactTableDefinition.columnDisclosure table c
            })
    }

    /// `host`'s table with the drafting inputs of the declaration: what a
    /// settle drafts and reads rows by.
    let asTable (host: FactTableDefinition) (declared: FactTableSettledDeclaration) : FactTableDefinition =
        let shapes = host.Columns |> List.map (fun c -> c.Metric, c.Shape) |> Map.ofList

        {
            host with
                Id = declared.TableId
                ProducingOperation = declared.ProducingOperation
                SchemaVersion = declared.SchemaVersion
                Hierarchy = declared.Hierarchy
                HistoryMode = declared.HistoryMode
                Columns =
                    declared.Columns
                    |> List.map (fun c -> {
                        Metric = c.Metric
                        Shape = shapes |> Map.tryFind c.Metric |> Option.defaultValue FactTableValueShape.Scalar
                        Disclosure = Some c.Disclosure
                    })
        }

/// A table's committed rows kept by period. Each commit keeps the rows it
/// writes in chunks named for its sequence, a period never split across two
/// and a chunk never across two ranges of the period index, which records
/// each period's row count, digest and chunk. A commit replacing a slice
/// reads only the chunks of the periods inside it, answers a split from the
/// index alone, and digests the table from the index, so its cost follows the
/// slice and never the table's history.
module internal FactTablePeriodLayout =

    /// The most rows a chunk keeps, unless one period holds more.
    [<Literal>]
    let ChunkRows = 1000

    /// How many chunks a read fetches at once.
    [<Literal>]
    let ReadParallelism = 8

    /// Whether a period lies inside the slice; every period lies inside no
    /// slice at all (a whole-table run).
    let inSlice (slice: TemporalExtent option) (entry: FactTablePeriodEntry) : bool =
        slice
        |> Option.forall (fun s ->
            FactTableRunOptions.contains s (Instant.ofDateTime entry.From) (Instant.ofDateTime entry.To))

    /// Whether the slice would split the period's rows.
    let splits (slice: TemporalExtent option) (entry: FactTablePeriodEntry) : bool =
        slice
        |> Option.exists (fun s ->
            FactTableRunOptions.splits s (Instant.ofDateTime entry.From) (Instant.ofDateTime entry.To))

    /// The readable period of an entry.
    let periodText (entry: FactTablePeriodEntry) : string =
        sprintf "%s..%s" (entry.From.ToString "o") (entry.To.ToString "o")

    /// The chunks a commit at `sequence` keeps `rows` in: grouped by period in
    /// period order, consecutive periods of one range of the period index
    /// packed up to `ChunkRows` rows. Each chunk is its name, its rows and the
    /// entries naming it.
    let chunk
        (sequence: int64)
        (periodOf: 'Row -> DateTime * DateTime)
        (digestOf: 'Row list -> string)
        (rows: 'Row list)
        : (string * 'Row list * FactTablePeriodEntry list) list =
        let periods = rows |> List.groupBy periodOf |> List.sortBy fst

        let rangeOf (((from: DateTime), _), _) = FactTableSnapshot.periodRange from

        let packed =
            (([], 0, []), periods)
            ||> List.fold (fun (full, count, current) (period, held) ->
                match current with
                | last :: _ when count + held.Length > ChunkRows || rangeOf last <> rangeOf (period, held) ->
                    List.rev current :: full, held.Length, [ period, held ]
                | _ -> full, count + held.Length, (period, held) :: current)
            |> fun (full, _, current) ->
                if List.isEmpty current then
                    full
                else
                    List.rev current :: full
            |> List.rev

        packed
        |> List.mapi (fun index group ->
            let name = sprintf "%d-%d" sequence index

            let entries =
                group
                |> List.map (fun ((from, ``to``), held) -> {
                    From = from
                    To = ``to``
                    Rows = held.Length
                    Digest = digestOf held
                    Chunk = name
                })

            name, List.collect snd group, entries)

    /// The rows the periods of `entries` hold: each chunk read once, keeping
    /// only the rows of the periods its entries name. A chunk a head names
    /// is never read as empty.
    let read
        (storage: IBlobStorage)
        (scopeId: string)
        (blobOf: string -> string)
        (periodOf: 'Row -> DateTime * DateTime)
        (entries: FactTablePeriodEntry list)
        : Async<Result<'Row list, FactTableWriteError>> =
        async {
            let one (chunk: string, named: FactTablePeriodEntry list) = async {
                let wanted = named |> List.map (fun e -> e.From, e.To) |> Set.ofList
                let name = blobOf chunk

                match! FactTableBlobIo.tryGet<'Row list> storage scopeId name with
                | Ok(Some rows) -> return Ok(rows |> List.filter (periodOf >> wanted.Contains))
                | Ok None ->
                    return Error(FactTableStorageFailure(sprintf "the table's committed rows '%s' are missing" name))
                | Error e -> return Error e
            }

            let! read = Async.Parallel(entries |> List.groupBy _.Chunk |> List.map one, ReadParallelism)

            match
                read
                |> Array.tryPick (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some e -> return Error e
            | None -> return Ok(read |> List.ofArray |> List.collect (Result.defaultValue []))
        }

/// One range of a table's period index, as the index root records it.
type internal FactTableRangeRef = {
    /// The range (`FactTableSnapshot.periodRange` of its periods' starts).
    Key: int64
    /// The sequence of the commit that wrote the range's part.
    Generation: int64
    /// How many periods the range holds.
    Count: int
    /// How many committed rows they hold.
    RowCount: int
    /// The earliest start of its periods.
    Earliest: DateTime
    /// The latest end of its periods.
    Latest: DateTime
    /// `FactTableSnapshot.ofRangeDigests` of its periods.
    RangeDigest: string
    /// The chunks its periods share with another range's: only chunks a
    /// release before the period index wrote across a range's end.
    Shared: string list
}

/// The root of a table's period index: one reference a range, and what the
/// commit that wrote it stopped naming.
type internal FactTableIndexRoot = {
    /// The table's ranges, in range order.
    Ranges: FactTableRangeRef list
    /// The index blobs the writing commit stopped naming: the next commit
    /// deletes them, so a reader of the head before it can still finish.
    Retired: string list
    /// What settles the writing commit, where its head moved before its
    /// facts were asserted; `None` otherwise.
    Settlement: FactTableSettlement option
}

/// One range's part of a table's period index.
type internal FactTableIndexPart = {
    Key: int64
    /// The range's periods, in period order.
    Entries: FactTablePeriodEntry list
}

/// What a commit builds its period index from.
type internal FactTableIndexHeld = {
    /// The periods of every range the commit touches (every period of a
    /// table not yet indexed).
    Entries: FactTablePeriodEntry list
    /// The ranges read.
    Touched: Set<int64>
    /// The index the commit builds on, by name: `None` for a table not yet
    /// indexed, every range of which the commit rewrites.
    Root: (string * FactTableIndexRoot) option
}

/// The index a commit writes before its head swap.
type internal FactTableIndexWrite = {
    RootName: string
    Root: FactTableIndexRoot
    /// The parts of the ranges the commit rewrote, by name.
    Parts: (string * FactTableIndexPart) list
    /// The table's content digest.
    Digest: string
    /// The chunks the commit's ranges stopped naming that no other range
    /// names.
    Unnamed: string list
}

/// A table's committed periods kept out of its head: one part a fixed range
/// of `FactTableSnapshot.PeriodRangeDays` days, each written once under a name
/// carrying the sequence of the commit that wrote it, and a root that records
/// each part's digest. The head names the root, and its content digest is the
/// root's (`FactTableSnapshot.ofRanges`): a root is checked against the head,
/// a part against the root, so a changed, dropped or added period is a
/// failure and never a smaller table. A commit reads and rewrites the root and
/// the parts of the ranges its slice and its periods meet, writes them under
/// new names before it swaps the head, and deletes what the commit before it
/// retired: a commit that fails before its swap leaves the table as it was.
module internal FactTablePeriodIndex =

    /// Where the root written by the commit at `sequence` sits under `prefix`.
    let rootName (prefix: string) (sequence: int64) = sprintf "%s%020d.json" prefix sequence

    /// Where a range's part written by the commit at `generation` sits.
    let partName (prefix: string) (generation: int64) (key: int64) =
        sprintf "%s%020d/%d.json" prefix generation key

    /// The part a range reference names.
    let partOf (prefix: string) (range: FactTableRangeRef) =
        partName prefix range.Generation range.Key

    let private failure (detail: string) = Error(FactTableStorageFailure detail)

    /// The table's content digest, from its root.
    let digestOf (tableId: string) (ranges: FactTableRangeRef list) : string =
        ranges
        |> List.map (fun r -> r.Key, r.RangeDigest)
        |> FactTableSnapshot.ofRanges tableId

    let private rangeDigest (key: int64) (entries: FactTablePeriodEntry list) =
        entries
        |> List.map (fun e -> e.From, e.To, e.Rows, e.Digest)
        |> FactTableSnapshot.ofRangeDigests key

    /// Whether periods from `from` to `to` meet the slice: everything meets
    /// no slice at all (a whole-table run, or a read of every period).
    let meets (slice: TemporalExtent option) (from: DateTime) (``to``: DateTime) : bool =
        slice
        |> Option.forall (fun s ->
            let f, t = Instant.ofDateTime from, Instant.ofDateTime ``to``
            FactTableRunOptions.contains s f t || (f < s.To && t > s.From))

    /// The root a head names, checked against the digest the head commits
    /// to. A root a head names is never read as an empty table.
    let readRoot
        (storage: IBlobStorage)
        (scopeId: string)
        (tableId: string)
        (name: string)
        (digest: string)
        : Async<Result<FactTableIndexRoot, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.tryGet<FactTableIndexRoot> storage scopeId name with
            | Error e -> return Error e
            | Ok None -> return failure (sprintf "the table's period index '%s' is missing" name)
            | Ok(Some root) when digestOf tableId root.Ranges = digest -> return Ok root
            | Ok(Some _) ->
                return failure (sprintf "the table's period index '%s' is not the one its head commits to" name)
        }

    /// A range's periods, checked against the root's reference.
    let readPart
        (storage: IBlobStorage)
        (scopeId: string)
        (prefix: string)
        (range: FactTableRangeRef)
        : Async<Result<FactTablePeriodEntry list, FactTableWriteError>> =
        async {
            let name = partOf prefix range

            match! FactTableBlobIo.tryGet<FactTableIndexPart> storage scopeId name with
            | Error e -> return Error e
            | Ok None -> return failure (sprintf "the table's period index part '%s' is missing" name)
            | Ok(Some part) when
                part.Key = range.Key
                && part.Entries.Length = range.Count
                && rangeDigest range.Key part.Entries = range.RangeDigest
                ->
                return Ok part.Entries
            | Ok(Some _) ->
                return failure (sprintf "the table's period index part '%s' is not the one its root commits to" name)
        }

    /// The periods of `ranges`, each part read once and checked, in period
    /// order.
    let readParts
        (read: FactTableRangeRef -> Async<Result<FactTablePeriodEntry list, 'Error>>)
        (ranges: FactTableRangeRef list)
        : Async<Result<FactTablePeriodEntry list, 'Error>> =
        async {
            let! parts = Async.Parallel(ranges |> List.map read, FactTablePeriodLayout.ReadParallelism)

            match
                parts
                |> Array.tryPick (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some e -> return Error e
            | None ->
                return
                    Ok(
                        parts
                        |> List.ofArray
                        |> List.collect (Result.defaultValue [])
                        |> List.sortBy (fun e -> e.From, e.To)
                    )
        }

    /// The ranges a commit touches: every range its slice meets, and the
    /// range of every period it writes (`starts`).
    let touched
        (root: FactTableIndexRoot)
        (slice: TemporalExtent option)
        (starts: DateTime list)
        : FactTableRangeRef list =
        let written = starts |> List.map FactTableSnapshot.periodRange |> Set.ofList

        root.Ranges
        |> List.filter (fun r -> written.Contains r.Key || meets slice r.Earliest r.Latest)

    /// What a commit over the index `name` builds from: the root, and the
    /// periods of the ranges it touches.
    let held
        (storage: IBlobStorage)
        (scopeId: string)
        (tableId: string)
        (prefix: string)
        (name: string)
        (digest: string)
        (slice: TemporalExtent option)
        (starts: DateTime list)
        : Async<Result<FactTableIndexHeld, FactTableWriteError>> =
        async {
            match! readRoot storage scopeId tableId name digest with
            | Error e -> return Error e
            | Ok root ->
                let ranges = touched root slice starts

                match! readParts (readPart storage scopeId prefix) ranges with
                | Error e -> return Error e
                | Ok entries ->
                    return
                        Ok {
                            Entries = entries
                            Touched = ranges |> List.map _.Key |> Set.ofList
                            Root = Some(name, root)
                        }
        }

    /// What a commit builds from a table not yet indexed: every period.
    let unindexed (entries: FactTablePeriodEntry list) : FactTableIndexHeld = {
        Entries = entries
        Touched = Set.empty
        Root = None
    }

    /// The index the commit at `sequence` writes: the ranges it touched
    /// rebuilt from `committed` (their periods after the commit), every other
    /// range as the root before it recorded it.
    let build
        (tableId: string)
        (prefix: string)
        (sequence: int64)
        (held: FactTableIndexHeld)
        (committed: FactTablePeriodEntry list)
        : Result<FactTableIndexWrite, FactTableWriteError> =
        let before =
            held.Root
            |> Option.map (fun (_, root: FactTableIndexRoot) -> root.Ranges)
            |> Option.defaultValue []

        let untouched =
            match held.Root with
            | Some _ -> before |> List.filter (fun r -> not (held.Touched.Contains r.Key))
            | None -> []

        let byRange =
            committed
            |> List.groupBy (fun e -> FactTableSnapshot.periodRange e.From)
            |> List.sortBy fst

        let untouchedKeys = untouched |> List.map _.Key |> Set.ofList

        match byRange |> List.tryFind (fst >> untouchedKeys.Contains) with
        | Some(key, _) -> failure (sprintf "the commit wrote range %d of the period index without reading it" key)
        | None ->
            // A chunk two ranges name: one an earlier commit recorded, or one
            // of a layout before the index whose periods cross a range's end.
            let shared =
                committed
                |> List.map (fun e -> e.Chunk, FactTableSnapshot.periodRange e.From)
                |> List.distinct
                |> List.countBy fst
                |> List.filter (fun (_, ranges) -> ranges > 1)
                |> List.map fst
                |> Set.ofList
                |> Set.union (before |> List.collect _.Shared |> Set.ofList)

            let parts = [
                for key, entries in byRange do
                    let entries = entries |> List.sortBy (fun e -> e.From, e.To)

                    let range: FactTableRangeRef = {
                        Key = key
                        Generation = sequence
                        Count = entries.Length
                        RowCount = entries |> List.sumBy _.Rows
                        Earliest = entries |> List.map _.From |> List.min
                        Latest = entries |> List.map _.To |> List.max
                        RangeDigest = rangeDigest key entries
                        Shared = entries |> List.map _.Chunk |> List.distinct |> List.filter shared.Contains
                    }

                    range, (partOf prefix range, ({ Key = key; Entries = entries }: FactTableIndexPart))
            ]

            let ranges = untouched @ List.map fst parts |> List.sortBy _.Key

            let retired =
                match held.Root with
                | Some(name, root) ->
                    name
                    :: (root.Ranges
                        |> List.filter (fun r -> held.Touched.Contains r.Key)
                        |> List.map (partOf prefix))
                | None -> []

            let named = committed |> List.map _.Chunk |> Set.ofList
            let stillShared = untouched |> List.collect _.Shared |> Set.ofList

            Ok {
                RootName = rootName prefix sequence
                Root = {
                    Ranges = ranges
                    Retired = retired
                    Settlement = None
                }
                Parts = List.map snd parts
                Digest = digestOf tableId ranges
                Unnamed =
                    held.Entries
                    |> List.map _.Chunk
                    |> List.distinct
                    |> List.filter (fun c -> not (named.Contains c || stillShared.Contains c))
            }

    /// Write the index's parts, then its root: what the head swap names.
    let write
        (storage: IBlobStorage)
        (scopeId: string)
        (index: FactTableIndexWrite)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            let rec put (remaining: (string * FactTableIndexPart) list) = async {
                match remaining with
                | [] -> return! FactTableBlobIo.put storage scopeId index.RootName index.Root
                | (name, part) :: rest ->
                    match! FactTableBlobIo.put storage scopeId name part with
                    | Error e -> return Error e
                    | Ok() -> return! put rest
            }

            return! put index.Parts
        }

    /// The index blobs a failed commit wrote: read by nothing.
    let written (index: FactTableIndexWrite) : string list =
        index.RootName :: List.map fst index.Parts

/// The claim a table's open run holds in its scope.
type internal FactTableRunClaimRecord = {
    /// The run that claimed the table.
    RunId: string
    /// When it claimed it (second precision, UTC).
    ClaimedAt: DateTime
}

/// One open run per table and scope, shared by both platform
/// writers. A run claims its table by writing a claim blob naming it BEFORE
/// its record exists; the claim is live while the run it names is open and
/// within the table's refresh cadence (the window `FactTableRun.outcome`
/// reads as in progress), and for `Grace` after the claim when the run's
/// record is not written yet. A claim is never released: the run's terminal
/// record ends it, so ending a run needs no second write that could race a
/// new claim.
///
/// On an `IConditionalBlobStorage` the claim is a create-only or
/// `IfMatch`-guarded write, so two concurrent opens of one table admit
/// exactly one. On a store without conditional writes it holds within the
/// precision of the store's read-then-write — the posture the commit's
/// base-sequence check already documents — and that check still refuses
/// the second of two commits.
module internal FactTableRunClaim =

    /// How long a claim whose run record is not yet written stays live: the
    /// opening instance writes the record straight after the claim.
    let Grace = TimeSpan.FromMinutes 1.0

    /// Attempts a conditional claim makes before reporting the winner.
    [<Literal>]
    let private Attempts = 4

    /// Whether the run a claim names still holds the table at `now`.
    let private holds
        (table: FactTableDefinition)
        (now: DateTime)
        (loadRun: string -> Async<Result<FactTableRunRecord option, FactTableWriteError>>)
        (claim: FactTableRunClaimRecord)
        : Async<Result<bool, FactTableWriteError>> =
        async {
            match! loadRun claim.RunId with
            | Error e -> return Error e
            | Ok(Some run) ->
                return
                    Ok(
                        run.Status = FactTableRunStatus.Open
                        && now - run.OpenedAt <= table.RefreshCadence
                    )
            | Ok None -> return Ok(now - claim.ClaimedAt <= Grace)
        }

    /// Claim `table` in `scopeId` for `runId` at blob `name`, or refuse with
    /// `FactTableRunInProgress` naming the run that holds it.
    let acquire
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (table: FactTableDefinition)
        (now: DateTime)
        (loadRun: string -> Async<Result<FactTableRunRecord option, FactTableWriteError>>)
        (runId: string)
        : Async<Result<unit, FactTableWriteError>> =
        let mine: FactTableRunClaimRecord = { RunId = runId; ClaimedAt = now }
        let bytes = Encoding.UTF8.GetBytes(FactTableBlobIo.serialize mine)

        let inProgress (holder: FactTableRunClaimRecord) =
            Error(FactTableRunInProgress(table.Id, holder.RunId))

        match ConditionalBlobStorage.tryOf storage with
        | Some cas ->
            let rec attempt (remaining: int) = async {
                let! current = async {
                    match! cas.DownloadWithETag(scopeId, name) with
                    | Ok(content, etag) ->
                        return
                            FactTableBlobIo.deserialize<FactTableRunClaimRecord> name content
                            |> Result.map (fun claim -> Some(claim, etag))
                    // Absent, or a read that failed: the seam answers both
                    // alike, and no probe is needed to tell them apart,
                    // because the claim is then written `IfAbsent`. Over a
                    // claim that is there that write loses, and the next
                    // attempt reads again; the last attempt probes before
                    // it reports a failure.
                    | Error _ when remaining > 1 -> return Ok None
                    | Error e ->
                        let! exists = storage.Exists(scopeId, name)

                        if exists then
                            return Error(FactTableStorageFailure(sprintf "read of '%s' failed: %s" name e))
                        else
                            return Ok None
                }

                match current with
                | Error e -> return Error e
                | Ok current ->
                    let! live = async {
                        match current with
                        | None -> return Ok None
                        | Some(claim, etag) ->
                            match! holds table now loadRun claim with
                            | Error e -> return Error e
                            | Ok true -> return Ok(Some(Choice1Of2 claim))
                            | Ok false -> return Ok(Some(Choice2Of2 etag))
                    }

                    match live with
                    | Error e -> return Error e
                    | Ok(Some(Choice1Of2 holder)) -> return inProgress holder
                    | Ok decision ->
                        let condition =
                            match decision with
                            | Some(Choice2Of2 etag) -> IfMatch etag
                            | _ -> IfAbsent

                        match! cas.UploadWithETag(scopeId, name, bytes, condition) with
                        | Ok _ -> return Ok()
                        | Error(ETagMismatch _) when remaining > 1 -> return! attempt (remaining - 1)
                        | Error(ETagMismatch _) ->
                            // Lost every race: name whoever holds it now.
                            match! FactTableBlobIo.tryGet<FactTableRunClaimRecord> storage scopeId name with
                            | Ok(Some holder) -> return inProgress holder
                            | Ok None ->
                                return Error(FactTableStorageFailure(sprintf "the claim '%s' kept moving" name))
                            | Error e -> return Error e
                        | Error(ConditionalWriteFailure e) ->
                            return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
            }

            attempt Attempts
        | _ -> async {
            match! FactTableBlobIo.tryGet<FactTableRunClaimRecord> storage scopeId name with
            | Error e -> return Error e
            | Ok current ->
                let! live = async {
                    match current with
                    | None -> return Ok None
                    | Some claim ->
                        match! holds table now loadRun claim with
                        | Error e -> return Error e
                        | Ok true -> return Ok(Some claim)
                        | Ok false -> return Ok None
                }

                match live with
                | Error e -> return Error e
                | Ok(Some holder) -> return inProgress holder
                | Ok None ->
                    match! storage.Upload(scopeId, name, bytes) with
                    | Ok _ -> return Ok()
                    | Error e -> return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
          }

    /// Give up a claim a failed open made, when it still names `runId`, so
    /// the table is not held for `Grace` by a run that never existed.
    let release (storage: IBlobStorage) (scopeId: string) (name: string) (runId: string) : Async<unit> = async {
        match! FactTableBlobIo.tryGet<FactTableRunClaimRecord> storage scopeId name with
        | Ok(Some claim) when claim.RunId = runId ->
            let! _ = storage.Delete(scopeId, name) // best-effort-write: a claim left behind names a run with no record, which holds the table only for Grace
            ()
        | _ -> ()
    }

/// A table's latest run, kept as a pointer beside its head, so a table's
/// standing costs a fixed number of reads whatever the length of the run
/// ledger. The ledger names a record by its run id alone, so without the
/// pointer the latest run of one table is found only by reading every run
/// record in the scope. Shared by both platform writers, each over its own
/// layout root.
///
/// **The pointer names the run the ledger's own order puts first** (opened
/// at, then base sequence, then run id, the order `Runs` answers in) and only
/// ever moves forward. A writer records a run when it opens it, and again
/// when it commits or abandons it, so a run an earlier release opened is
/// indexed by the replica that ends it. The record is read through the
/// pointer, so the standing is always the record's own.
///
/// **A scope written before the pointer existed is indexed once**, by the
/// first standing read that finds neither a pointer nor the scope's index
/// marker: it reads the ledger once (what every standing read cost before),
/// records each table's latest run and writes the marker. From then on an
/// absent pointer is a table that has never run, which costs no ledger read.
/// This holds within the precision of the backing store's read-then-write,
/// as the run claim and the base-sequence check do: no compare-and-swap is
/// assumed of it.
module internal FactTableLatestRun =

    /// The pointer: the latest run's id and the keys that order it.
    type Pointer = {
        LatestRunId: string
        OpenedAt: DateTime
        BaseSequence: int64
    }

    /// The scope's index marker: every table's pointer is recorded.
    type Marker = { Version: int }

    let private orderOf (run: FactTableRunRecord) =
        run.OpenedAt, run.BaseSequence, run.RunId

    let private pointerName (root: string) (tableId: string) = sprintf "%slatest/%s.json" root tableId

    let private markerName (root: string) = sprintf "%slatest-index.json" root

    /// Every run record under `recordsPrefix`, whichever table it is of.
    let ledger
        (storage: IBlobStorage)
        (scopeId: string)
        (recordsPrefix: string)
        : Async<Result<FactTableRunRecord list, FactTableWriteError>> =
        async {
            let! names = storage.List(scopeId, recordsPrefix)

            let rec load (remaining: string list) (acc: FactTableRunRecord list) = async {
                match remaining with
                | [] -> return Ok acc
                | name :: rest ->
                    match! FactTableRunRecordIo.tryGet storage scopeId name with
                    | Ok(Some run) -> return! load rest (run :: acc)
                    | Ok None -> return! load rest acc
                    | Error e -> return Error e
            }

            return! load names []
        }

    /// Runs, newest first, in the ledger's order.
    let newestFirst (runs: FactTableRunRecord list) : FactTableRunRecord list = runs |> List.sortByDescending orderOf

    /// Record `run` as its table's latest when it orders after the run the
    /// pointer names; otherwise nothing is written.
    let record
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (run: FactTableRunRecord)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            let name = pointerName root run.TableId

            match! FactTableBlobIo.tryGet<Pointer> storage scopeId name with
            | Error e -> return Error e
            | Ok(Some p) when (p.OpenedAt, p.BaseSequence, p.LatestRunId) >= orderOf run -> return Ok()
            | Ok _ ->
                return!
                    FactTableBlobIo.put storage scopeId name {
                        LatestRunId = run.RunId
                        OpenedAt = run.OpenedAt
                        BaseSequence = run.BaseSequence
                    }
        }

    /// Index a scope written before the pointer existed: one ledger read,
    /// every table's latest run recorded, then the marker, written only once
    /// every pointer is. Answers the ledger it read.
    let private index
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        : Async<Result<FactTableRunRecord list, FactTableWriteError>> =
        async {
            match! ledger storage scopeId recordsPrefix with
            | Error e -> return Error e
            | Ok runs ->
                let latest =
                    runs |> List.groupBy _.TableId |> List.map (snd >> newestFirst >> List.head)

                let rec recordAll (remaining: FactTableRunRecord list) = async {
                    match remaining with
                    | [] -> return! FactTableBlobIo.put storage scopeId (markerName root) { Version = 1 }
                    | run :: rest ->
                        match! record storage scopeId root run with
                        | Error e -> return Error e
                        | Ok() -> return! recordAll rest
                }

                // The read answers from the ledger it read either way; an index
                // that could not be written (no marker) is attempted again by
                // the next read that needs it.
                let! _ = recordAll latest // best-effort-write: the answer is the ledger's; an unwritten index is retried by the next standing read
                return Ok runs
        }

    /// The latest run of `tableId`: the record the pointer names; `None` for
    /// a table that has never run in an indexed scope; and, in a scope not yet
    /// indexed, the ledger's answer after indexing it.
    let read
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        (recordName: string -> string)
        (tableId: string)
        : Async<Result<FactTableRunRecord option, FactTableWriteError>> =
        async {
            let ofTable (runs: FactTableRunRecord list) =
                runs
                |> List.filter (fun r -> r.TableId = tableId)
                |> newestFirst
                |> List.tryHead

            match! FactTableBlobIo.tryGet<Pointer> storage scopeId (pointerName root tableId) with
            | Error e -> return Error e
            | Ok(Some pointer) ->
                match! FactTableRunRecordIo.tryGet storage scopeId (recordName pointer.LatestRunId) with
                | Error e -> return Error e
                | Ok(Some run) -> return Ok(Some run)
                | Ok None ->
                    // A pointer naming no record: the ledger answers.
                    let! runs = ledger storage scopeId recordsPrefix
                    return runs |> Result.map ofTable
            | Ok None ->
                match! FactTableBlobIo.tryGet<Marker> storage scopeId (markerName root) with
                | Error e -> return Error e
                | Ok(Some _) -> return Ok None
                | Ok None ->
                    let! runs = index storage scopeId root recordsPrefix
                    return runs |> Result.map ofTable
        }

/// The newest period a committed, sliced run of a table stated, kept beside
/// the table's latest-run pointer, so observing a commit for its triggers costs
/// a fixed number of reads whatever the length of the run ledger. Shared by
/// both platform writers, each over its own layout root.
///
/// **What it keeps.** The newest period, the run that stated it, and the
/// newest period any other committed, sliced run stated beside it. A run's
/// standing is the newest period another run stated: the kept newest, or, for
/// the run that stated it, the period beside it. So a re-delivery of the newest
/// period stands on the period the run it re-delivers stated, as the ledger
/// says. It moves forward only, and is written with a run's committed record.
///
/// **A scope written before it existed is indexed once**, by the first read
/// that finds no index marker, as the latest-run pointer's is: one ledger read
/// keeps every table's record and writes the marker. A write that fails takes
/// the marker away, so the next read indexes the scope again rather than answer
/// from a record that missed a run. A release that predates the record reads
/// the ledger and never this, so a rollback reads as it did before. A run
/// committed by a replica of that release during a rolling upgrade is not
/// taken in until a newer period moves the record past it, within the same
/// precision as the pointer: no compare-and-swap is assumed of the store.
module internal FactTableStanding =

    /// A period a run states: half-open `[From, To)` in UTC.
    type Period = { From: DateTime; To: DateTime }

    /// What a table keeps.
    type Kept = {
        /// The newest period a committed, sliced run of the table stated.
        Newest: Period
        /// The run that stated it.
        StatedBy: string
        /// The newest period any other committed, sliced run stated.
        Beside: Period option
    }

    /// The scope's index marker: every table's record is kept.
    type Marker = { Version: int }

    /// The order `DeliveryTrigger.period` puts periods in, newest last.
    let private order (p: Period) = p.To, p.From

    let private keptName (root: string) (tableId: string) =
        sprintf "%sstanding/%s.json" root tableId

    let private markerName (root: string) = sprintf "%sstanding-index.json" root

    /// The period a committed, sliced run stated; `None` for any other run.
    let stated (run: FactTableRunRecord) : Period option =
        match run.Status, run.Options.Slice with
        | FactTableRunStatus.Committed _, Some slice -> Some { From = slice.From; To = slice.To }
        | _ -> None

    /// `kept` with the period `runId` stated taken in. Taking a run in twice
    /// changes nothing, and the standings it answers do not depend on the
    /// order runs are taken in.
    let merge (runId: string) (stated: Period) (kept: Kept option) : Kept =
        match kept with
        | None -> {
            Newest = stated
            StatedBy = runId
            Beside = None
          }
        | Some k when k.StatedBy = runId -> k
        | Some k when order stated > order k.Newest -> {
            Newest = stated
            StatedBy = runId
            Beside = Some k.Newest
          }
        | Some k when order stated = order k.Newest -> { k with Beside = Some stated }
        | Some k ->
            match k.Beside with
            | Some beside when order beside >= order stated -> k
            | _ -> { k with Beside = Some stated }

    /// The standing of `runId`: the newest period another committed, sliced
    /// run of the table stated, as `(To, From)`.
    let standingOf (runId: string) (kept: Kept option) : (DateTime * DateTime) option =
        kept
        |> Option.bind (fun k -> if k.StatedBy = runId then k.Beside else Some k.Newest)
        |> Option.map order

    /// Take a run's record in when it is a committed, sliced run's.
    let record (storage: IBlobStorage) (scopeId: string) (root: string) (run: FactTableRunRecord) : Async<unit> = async {
        match stated run with
        | None -> ()
        | Some period ->
            let name = keptName root run.TableId

            let! written = async {
                match! FactTableBlobIo.tryGet<Kept> storage scopeId name with
                | Error e -> return Error e
                | Ok kept ->
                    let merged = merge run.RunId period kept

                    if Some merged = kept then
                        return Ok()
                    else
                        return! FactTableBlobIo.put storage scopeId name merged
            }

            match written with
            | Ok() -> ()
            | Error _ ->
                let! _ = storage.Delete(scopeId, markerName root) // best-effort-write: with the marker gone the next read indexes the scope from the ledger; left, the record misses this run until a newer period passes it
                ()
    }

    /// Index a scope written before the record existed: one ledger read,
    /// each table's record kept, then the marker, written only once every
    /// record is. Answers the records it computed.
    let private index
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        : Async<Result<Map<string, Kept>, FactTableWriteError>> =
        async {
            match! FactTableLatestRun.ledger storage scopeId recordsPrefix with
            | Error e -> return Error e
            | Ok runs ->
                let byTable =
                    runs
                    |> List.choose (fun run ->
                        stated run |> Option.map (fun period -> run.TableId, (run.RunId, period)))
                    |> List.groupBy fst
                    |> List.map (fun (tableId, stated) -> tableId, List.map snd stated)

                // Each table's record: what it already keeps (a commit since the
                // upgrade may have written one) with every run the ledger holds.
                let rec keepAll (remaining: (string * (string * Period) list) list) (acc: (string * Kept) list) = async {
                    match remaining with
                    | [] -> return acc
                    | (tableId, stated) :: rest ->
                        let! existing = FactTableBlobIo.tryGet<Kept> storage scopeId (keptName root tableId)

                        let kept =
                            stated
                            |> List.fold
                                (fun kept (runId, period) -> Some(merge runId period kept))
                                (existing |> Result.defaultValue None)

                        match kept with
                        | Some kept -> return! keepAll rest ((tableId, kept) :: acc)
                        | None -> return! keepAll rest acc
                }

                let rec writeAll (remaining: (string * Kept) list) = async {
                    match remaining with
                    | [] -> return! FactTableBlobIo.put storage scopeId (markerName root) { Version = 1 }
                    | (tableId, kept) :: rest ->
                        match! FactTableBlobIo.put storage scopeId (keptName root tableId) kept with
                        | Error e -> return Error e
                        | Ok() -> return! writeAll rest
                }

                let! kept = keepAll byTable []

                // The read answers from the ledger it read either way; an index
                // that could not be written (no marker) is attempted again by
                // the next read that needs it.
                let! _ = writeAll kept // best-effort-write: the answer is the ledger's; an unwritten index is retried by the next read
                return Ok(Map.ofList kept)
        }

    /// What `tableId` keeps: the record, or, in a scope not yet indexed, the
    /// ledger's answer after indexing it. `None` for a table no committed,
    /// sliced run has stated a period of.
    let read
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        (tableId: string)
        : Async<Result<Kept option, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.tryGet<Marker> storage scopeId (markerName root) with
            | Error e -> return Error e
            | Ok(Some _) -> return! FactTableBlobIo.tryGet<Kept> storage scopeId (keptName root tableId)
            | Ok None ->
                let! indexed = index storage scopeId root recordsPrefix
                return indexed |> Result.map (Map.tryFind tableId)
        }

/// What a table's run history is ordered and read by, without the run's
/// record: its id, when it was opened, the committed sequence it was opened
/// against, and, for a committed run, when it committed and at what sequence.
type internal FactTableRunKey = {
    RunId: string
    OpenedAt: DateTime
    BaseSequence: int64
    /// `(CommittedAt, Sequence)` of a committed run's watermark.
    Committed: (DateTime * int64) option
}

/// A table's run history as keys, kept beside the run ledger, so a page of a
/// table's runs, the days it committed on and its standing at an instant cost
/// one listing of that table's own keys and a read of each record the answer
/// names, whatever the length of the scope's run ledger. The ledger names a
/// record by its run id alone, so without the keys one table's runs are found
/// only by reading every run record in the scope. Shared by both platform
/// writers, each over its own layout root.
///
/// **A key is an empty blob whose name carries it**: `open/<opened>.<base>.<run>`
/// for a run's record written open or ended without a commit, and
/// `committed/<committed at>.<sequence>.<opened>.<base>.<run>` once it commits,
/// each number in ticks or as a sequence, zero-padded. A writer records a
/// run's key with every record it writes of the run, so a run an earlier
/// release opened is keyed by the replica that ends it, and a run read with
/// both keys reads as committed.
///
/// **A scope written before the keys existed is indexed once**, by the first
/// read that finds no index marker: it reads the ledger once (what every read
/// of a table's runs cost before), records each run's key and writes the
/// marker, as the latest-run pointer's index does. From then on the keys are
/// the history, within the same precision as the pointer: a run whose whole
/// life a replica of an earlier release wrote after the scope was indexed is
/// not keyed, since no compare-and-swap is assumed of the store.
module internal FactTableRunIndex =

    let private prefixOf (root: string) (tableId: string) = sprintf "%srun-index/%s/" root tableId

    let private markerName (root: string) = sprintf "%srun-index.json" root

    /// The scope's index marker: every run's key is recorded.
    type Marker = { Version: int }

    /// The key a run's record gives.
    let keyOf (run: FactTableRunRecord) : FactTableRunKey = {
        RunId = run.RunId
        OpenedAt = run.OpenedAt
        BaseSequence = run.BaseSequence
        Committed =
            match run.Status with
            | FactTableRunStatus.Committed c -> Some(c.Watermark.CommittedAt, c.Watermark.Sequence)
            | _ -> None
    }

    let private nameOf (root: string) (tableId: string) (key: FactTableRunKey) =
        let opened = sprintf "%019d.%019d.%s" key.OpenedAt.Ticks key.BaseSequence key.RunId

        match key.Committed with
        | Some(at, sequence) -> sprintf "%scommitted/%019d.%019d.%s" (prefixOf root tableId) at.Ticks sequence opened
        | None -> sprintf "%sopen/%s" (prefixOf root tableId) opened

    let private utc (ticks: int64) = DateTime(ticks, DateTimeKind.Utc)

    let private parse (prefix: string) (name: string) : FactTableRunKey option =
        let numbers (parts: string[]) =
            parts
            |> Array.map (fun (part: string) ->
                match Int64.TryParse part with
                | true, n when n >= 0L -> Some n
                | _ -> None)

        let rest = name.Substring prefix.Length

        let opened (fields: string[]) (committed: (DateTime * int64) option) =
            match numbers fields[0..1] with
            | [| Some opened; Some baseSequence |] when fields[2] <> "" ->
                Some {
                    RunId = fields[2]
                    OpenedAt = utc opened
                    BaseSequence = baseSequence
                    Committed = committed
                }
            | _ -> None

        match rest.Split '/' with
        | [| "open"; entry |] ->
            match entry.Split '.' with
            | [| _; _; _ |] as fields -> opened fields None
            | _ -> None
        | [| "committed"; entry |] ->
            match entry.Split '.' with
            | [| at; sequence; o; b; run |] ->
                match numbers [| at; sequence |] with
                | [| Some at; Some sequence |] -> opened [| o; b; run |] (Some(utc at, sequence))
                | _ -> None
            | _ -> None
        | _ -> None

    /// Keys, newest first, in the ledger's order (opened at, then base
    /// sequence, then run id): the order `Runs` answers in.
    let newestFirst (keys: FactTableRunKey list) : FactTableRunKey list =
        keys |> List.sortByDescending (fun k -> k.OpenedAt, k.BaseSequence, k.RunId)

    /// Record `run`'s key. Best effort for the caller: the record is the run.
    let record
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (run: FactTableRunRecord)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            let name = nameOf root run.TableId (keyOf run)

            match! storage.Upload(scopeId, name, [||]) with
            | Ok _ -> return Ok()
            | Error e -> return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
        }

    /// Index a scope written before the keys existed: one ledger read, every
    /// run's key recorded, then the marker, written only once every key is.
    /// Answers the ledger it read.
    let private index
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        : Async<Result<FactTableRunRecord list, FactTableWriteError>> =
        async {
            match! FactTableLatestRun.ledger storage scopeId recordsPrefix with
            | Error e -> return Error e
            | Ok runs ->
                let rec recordAll (remaining: FactTableRunRecord list) = async {
                    match remaining with
                    | [] -> return! FactTableBlobIo.put storage scopeId (markerName root) { Version = 1 }
                    | run :: rest ->
                        match! record storage scopeId root run with
                        | Error e -> return Error e
                        | Ok() -> return! recordAll rest
                }

                let! _ = recordAll runs // best-effort-write: the answer is the ledger's; an index that could not be written (no marker) is attempted again by the next read that needs it
                return Ok runs
        }

    /// `tableId`'s run keys, newest first: the keys recorded under it in an
    /// indexed scope, and, in a scope not yet indexed, the ledger's after
    /// indexing it. A run keyed both open and committed reads as committed.
    let keys
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        (tableId: string)
        : Async<Result<FactTableRunKey list, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.tryGet<Marker> storage scopeId (markerName root) with
            | Error e -> return Error e
            | Ok(Some _) ->
                let prefix = prefixOf root tableId
                let! names = storage.List(scopeId, prefix)

                return
                    names
                    |> List.choose (parse prefix)
                    |> List.groupBy _.RunId
                    |> List.map (fun (_, keys) ->
                        keys |> List.tryFind _.Committed.IsSome |> Option.defaultValue (List.head keys))
                    |> newestFirst
                    |> Ok
            | Ok None ->
                let! runs = index storage scopeId root recordsPrefix

                return
                    runs
                    |> Result.map (List.filter (fun r -> r.TableId = tableId) >> List.map keyOf >> newestFirst)
        }

    /// The records of `runIds` of `tableId`, in the order named, each read by
    /// its id; a run with no record, or one of another table, is left out.
    let records
        (storage: IBlobStorage)
        (scopeId: string)
        (recordName: string -> string)
        (tableId: string)
        (runIds: string list)
        : Async<Result<FactTableRunRecord list, FactTableWriteError>> =
        async {
            let rec load (remaining: string list) (acc: FactTableRunRecord list) = async {
                match remaining with
                | [] -> return Ok(List.rev acc)
                | runId :: rest ->
                    match! FactTableRunRecordIo.tryGet storage scopeId (recordName runId) with
                    | Error e -> return Error e
                    | Ok(Some run) when run.TableId = tableId -> return! load rest (run :: acc)
                    | Ok _ -> return! load rest acc
            }

            return! load runIds []
        }

/// A run's record as both platform writers write it, each under its own
/// layout root.
module internal FactTableRunRecordWrite =

    /// What follows a durable record: the table's latest-run pointer moved to
    /// it when it is the newest (`FactTableLatestRun`), the run's key recorded
    /// (`FactTableRunIndex`) and a committed, sliced run's period taken into
    /// the table's standing (`FactTableStanding`). Failing an open or a commit
    /// whose record is already durable would misreport it, so a pointer write
    /// that fails leaves the pointer on an earlier run until the table's next
    /// record write moves it.
    let follow (storage: IBlobStorage) (scopeId: string) (root: string) (run: FactTableRunRecord) : Async<unit> = async {
        let! _ = FactTableLatestRun.record storage scopeId root run // best-effort-write: the record is durable; a missed pointer write is made good by the table's next record write
        let! _ = FactTableRunIndex.record storage scopeId root run // best-effort-write: the record is durable; a run's key missed here is written by its next record write
        do! FactTableStanding.record storage scopeId root run
    }

    /// Write a record that opens or ends a run, then what follows it
    /// (`follow`).
    let put
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordName: string -> string)
        (run: FactTableRunRecord)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.put storage scopeId (recordName run.RunId) run with
            | Error e -> return Error e
            | Ok() ->
                do! follow storage scopeId root run
                return Ok()
        }

/// What observing a committed run for its triggers reads: the run's own
/// record, and its standing, the newest period another committed, sliced run
/// of its table stated, as `(To, From)`.
type internal FactTableRunObservation = {
    Record: FactTableRunRecord
    Standing: (DateTime * DateTime) option
}

/// The reads a writer offers narrower than `Runs`: observing one committed
/// run, and a table's run history by its keys. A writer that keeps its runs
/// implements them; a decorator built on `FactTableWriterDecorator` carries
/// them, as it carries the orphan sweep.
type internal IFactTableRunObservation =
    /// The run `runId` of `tableId` and its standing; `None` when the run is
    /// not on the table's record.
    abstract Observe:
        scope: ResolvedScope * tableId: string * runId: string ->
            Async<Result<FactTableRunObservation option, FactTableWriteError>>

    /// The keys of every run of `tableId`, newest first, in the order `Runs`
    /// answers in.
    abstract RunKeys: scope: ResolvedScope * tableId: string -> Async<Result<FactTableRunKey list, FactTableWriteError>>

    /// The records of the named runs of `tableId`, in the order named; a run
    /// not on the table's record is left out.
    abstract RunRecords:
        scope: ResolvedScope * tableId: string * runIds: string list ->
            Async<Result<FactTableRunRecord list, FactTableWriteError>>

/// Observing one committed run through a composed writer.
module internal FactTableRunObservation =

    /// From a table's runs, as `Runs` answers them.
    let ofRuns (runId: string) (runs: FactTableRunRecord list) : FactTableRunObservation option =
        runs
        |> List.tryFind (fun r -> r.RunId = runId)
        |> Option.map (fun record -> {
            Record = record
            Standing =
                match
                    runs
                    |> List.filter (fun r -> r.RunId <> runId)
                    |> List.choose FactTableStanding.stated
                with
                | [] -> None
                | held -> held |> List.map (fun p -> p.To, p.From) |> List.max |> Some
        })

    /// The writer types the fallback below has warned about.
    let private warned = Collections.Concurrent.ConcurrentDictionary<Type, unit>()

    /// Where the fallback's warning goes: the platform's default console
    /// logger. The fallback runs inside a decorator's forwarding, below any
    /// composed logger, and "once a process" is a process-wide fact, so the
    /// sink is process-wide too. Mutable only so a test can read the warning.
    // (a) — process-lifetime warn-once fallback sink; tests that replace it
    // restore it, no Expecto reset hazard.
    let mutable warn: string -> unit =
        (ToolUp.Platform.Config.ConsoleLogger.ConsoleLogger() :> ILogger).Warn

    /// Reading `writer`'s runs through `Runs`, which lists the table's whole
    /// run ledger and reads every run record: one warning a process for each
    /// writer type that hid the narrower read.
    let private throughLedger (writer: IFactTableWriter) =
        let hiding = writer.GetType()

        if warned.TryAdd(hiding, ()) then
            warn (
                sprintf
                    "[FactTableRunObservation] the fact-table writer '%s' does not carry the narrow run reads, so observing a commit lists the table's whole run ledger and reads every run record. Build a decorator on FactTableWriterDecorator and it carries them. Logged once per process for this type."
                    hiding.FullName
            )

    /// `Observe` when the writer implements `IFactTableRunObservation`,
    /// otherwise the table's runs, read through `Runs`.
    let observe
        (writer: IFactTableWriter)
        (scope: ResolvedScope)
        (tableId: string)
        (runId: string)
        : Async<Result<FactTableRunObservation option, FactTableWriteError>> =
        match box writer with
        | :? IFactTableRunObservation as observation -> observation.Observe(scope, tableId, runId)
        | _ -> async {
            throughLedger writer
            let! runs = writer.Runs(scope, tableId)
            return runs |> Result.map (ofRuns runId)
          }

    /// `RunKeys` when the writer implements `IFactTableRunObservation`,
    /// otherwise the keys of the table's runs, read through `Runs`.
    let keys
        (writer: IFactTableWriter)
        (scope: ResolvedScope)
        (tableId: string)
        : Async<Result<FactTableRunKey list, FactTableWriteError>> =
        match box writer with
        | :? IFactTableRunObservation as observation -> observation.RunKeys(scope, tableId)
        | _ -> async {
            throughLedger writer
            let! runs = writer.Runs(scope, tableId)
            return runs |> Result.map (List.map FactTableRunIndex.keyOf)
          }

    /// `RunRecords` when the writer implements `IFactTableRunObservation`,
    /// otherwise the named runs among the table's, read through `Runs`.
    let records
        (writer: IFactTableWriter)
        (scope: ResolvedScope)
        (tableId: string)
        (runIds: string list)
        : Async<Result<FactTableRunRecord list, FactTableWriteError>> =
        match box writer with
        | :? IFactTableRunObservation as observation -> observation.RunRecords(scope, tableId, runIds)
        | _ -> async {
            throughLedger writer
            let! runs = writer.Runs(scope, tableId)

            return
                runs
                |> Result.map (fun runs ->
                    runIds |> List.choose (fun id -> runs |> List.tryFind (fun r -> r.RunId = id)))
          }

    /// A platform writer's read: the run's record by its id, never the
    /// ledger, and the table's kept standing (`FactTableStanding`).
    let read
        (storage: IBlobStorage)
        (scopeId: string)
        (root: string)
        (recordsPrefix: string)
        (recordName: string -> string)
        (tableId: string)
        (runId: string)
        : Async<Result<FactTableRunObservation option, FactTableWriteError>> =
        async {
            match! FactTableRunRecordIo.tryGet storage scopeId (recordName runId) with
            | Error e -> return Error e
            | Ok(Some record) when record.TableId = tableId ->
                let! kept = FactTableStanding.read storage scopeId root recordsPrefix tableId

                return
                    kept
                    |> Result.map (fun kept ->
                        Some {
                            Record = record
                            Standing = FactTableStanding.standingOf runId kept
                        })
            | Ok _ -> return Ok None
        }

/// Keeping and applying a run's provenance.
module FactTableRunProvenance =

    /// The provenance as the plane's one run envelope records it: `Computed`,
    /// or `Imported` under each certificate the run's origins name.
    let toRun (provenance: FactTableRunProvenance) : RunProvenance =
        match provenance with
        | ComputedRun -> RunProvenance.Computed
        | ImportedRun origins -> RunProvenance.Imported(origins |> List.map _.CertificateRef |> List.distinct)

    /// The prefix the default writer keeps every run's provenance under.
    [<Literal>]
    let internal Root = "_fact-tables/provenance/"

    /// The blob the default writer keeps an imported run's provenance in,
    /// beside the run's staged rows, in the run's scope (rule 4: any
    /// instance can commit a run another opened). Nothing is kept for a
    /// computed run.
    let internal blobName (runId: string) = sprintf "%s%s.json" Root runId

    /// Keep a run's provenance at open: an imported one is written, a
    /// computed one writes nothing (GP 11).
    let internal keep
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (provenance: FactTableRunProvenance)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match provenance with
            | ComputedRun -> return Ok()
            | ImportedRun _ -> return! FactTableBlobIo.put storage scopeId name provenance
        }

    /// A run's kept provenance: `ComputedRun` when none is kept.
    let internal read
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<FactTableRunProvenance, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.tryGet<FactTableRunProvenance> storage scopeId name with
            | Ok(Some provenance) -> return Ok provenance
            | Ok None -> return Ok ComputedRun
            | Error e -> return Error e
        }

    /// The draft rewrite a provenance implies: identity for `ComputedRun`.
    /// ONE definition of what an imported row is, shared by every writer —
    /// apply it to each draft a run of the provenance mints.
    let rewrite (provenance: FactTableRunProvenance) : FactDraft -> FactDraft =
        match provenance with
        | ComputedRun -> id
        | ImportedRun origins ->
            let byRoot = origins |> List.map (fun o -> o.RootMember, o) |> Map.ofList

            let cells =
                origins
                |> Seq.collect (fun o ->
                    o.Cells |> Seq.map (fun c -> (c.Subject, c.Metric, c.From, c.To), c.Disclosure))
                |> Map.ofSeq

            fun (draft: FactDraft) ->
                match draft.Subject.Path with
                | root :: _ ->
                    match byRoot.TryFind root with
                    | None -> draft
                    | Some origin ->
                        let value =
                            match draft.Value, origin.Withdrawal with
                            | Absent _, Some reason -> Absent reason
                            | value, _ -> value

                        let disclosure =
                            match draft.Value with
                            | Absent _ -> draft.Disclosure
                            | _ ->
                                match
                                    cells.TryFind(
                                        draft.Subject.Path,
                                        draft.Metric.Value,
                                        Instant.toDateTime draft.Period.From,
                                        Instant.toDateTime draft.Period.To
                                    )
                                with
                                | Some published -> Disclosure.floor published draft.Disclosure
                                // A cell the origin did not place is narrowed
                                // to the bottom rather than trusted.
                                | None -> Disclosure.Internal

                        {
                            draft with
                                Value = value
                                Method = Imported origin.CertificateRef
                                Disclosure = disclosure
                                Evidence = {
                                    draft.Evidence with
                                        TriggerRef = Some origin.TriggerRef
                                }
                        }
                | [] -> draft

/// How a commit of the default writer derives its facts from its rows. A
/// commit left unsettled is settled by another call from the same inputs,
/// so the derivation is one function both calls make.
module internal FactTableDerivation =

    let private disclosureOf (d: FactTableDisclosure) : Disclosure =
        match d with
        | FactTableDisclosure.Surfaceable -> Disclosure.Surfaceable
        | FactTableDisclosure.Internal -> Disclosure.Internal
        | FactTableDisclosure.Restricted policy -> Disclosure.Restricted policy

    /// The drafts a commit of `rows` asserts, under `watermark`: a fact for
    /// each column of each row, and an absence for each column of each row
    /// the commit removes. Raise `FactTableSettlement.DerivationVersion` with
    /// any change to what this answers for given inputs.
    let drafts
        (table: FactTableDefinition)
        (runId: string)
        (provenance: FactTableRunProvenance)
        (options: FactTableRunOptions)
        (watermark: FactTableWatermark)
        (rows: FactTableRow list)
        (removed: FactTableSnapshotRow list)
        : FactDraft list =
        let token = FactTableWatermark.render watermark

        let method =
            Computed(table.ProducingOperation, sprintf "v%d" table.SchemaVersion, table.Id)

        let inputHashes (value: FactValue) =
            match table.HistoryMode with
            | FactTableHistoryMode.AppendByRun -> [ Fact.valueHash value; token ]
            | FactTableHistoryMode.Replace -> [ Fact.valueHash value ]

        let draft
            (subject: string list)
            (period: TemporalExtent)
            (column: FactTableColumn)
            (value: FactValue)
            : FactDraft =
            {
                Subject = {
                    SubjectRef.Hierarchy = table.Hierarchy
                    Path = subject
                }
                Metric = MetricRef column.Metric
                Value = value
                Period = period
                Method = method
                Evidence = {
                    ResultRef = Some token
                    InputHashes = inputHashes value
                    TriggerRef = Some(sprintf "fact-table-run:%s/%s" table.Id runId)
                }
                Confidence = None
                Disclosure = disclosureOf (FactTableDefinition.columnDisclosure table column)
            }

        let present =
            rows
            |> List.collect (fun row ->
                table.Columns
                |> List.map (fun column -> draft row.Subject row.Period column (row.Values |> Map.find column.Metric)))

        let absences =
            removed
            |> List.collect (fun row ->
                let period: TemporalExtent = {
                    From = Instant.ofDateTime row.From
                    To = Instant.ofDateTime row.To
                    Label = row.Label
                }

                table.Columns
                |> List.map (fun column ->
                    draft row.Subject period column (Absent(sprintf "removed by fact-table run %s" token))))

        present @ absences
        |> List.map (FactTableRunOptions.rewrite options >> FactTableRunProvenance.rewrite provenance)

/// What one orphan sweep reclaimed: the leftovers of runs the
/// run ledger records as ended — staged rows, and kept provenance the
/// writer does not keep past the run's end.
type FactTableOrphanSweepReport = {
    /// Ended runs the sweep found leftovers of.
    RunsSwept: int
    /// Staged-row blobs deleted.
    StagedBlobsDeleted: int
    /// Kept-provenance blobs deleted.
    ProvenanceBlobsDeleted: int
    /// Blobs whose delete the store refused, each with the refusal. They are
    /// still at rest and still listed, so the next sweep retries them.
    Refused: string list
    /// Runs left untouched because their record could not be read, each
    /// with the reason: a run not PROVEN ended is never swept.
    Unreadable: string list
}

/// Combining sweep reports.
module FactTableOrphanSweepReport =

    /// A sweep that found nothing to reclaim.
    let empty: FactTableOrphanSweepReport = {
        RunsSwept = 0
        StagedBlobsDeleted = 0
        ProvenanceBlobsDeleted = 0
        Refused = []
        Unreadable = []
    }

    /// Two sweeps' reports as one — a writer and the writer it decorates.
    let combine (a: FactTableOrphanSweepReport) (b: FactTableOrphanSweepReport) : FactTableOrphanSweepReport = {
        RunsSwept = a.RunsSwept + b.RunsSwept
        StagedBlobsDeleted = a.StagedBlobsDeleted + b.StagedBlobsDeleted
        ProvenanceBlobsDeleted = a.ProvenanceBlobsDeleted + b.ProvenanceBlobsDeleted
        Refused = a.Refused @ b.Refused
        Unreadable = a.Unreadable @ b.Unreadable
    }

/// A fact-table writer that reclaims the leftovers of its ended runs.
/// A writer stages a run's rows, and keeps an imported run's
/// provenance, as blobs it deletes when the run ends; a refused delete
/// there leaves bytes nothing reads again. The sweep finds them by the
/// record that proves them leftovers — the run's terminal record — so a run
/// that is open, or whose record does not exist yet, is never touched, and a
/// sweep is safe beside a live run. Idempotent: a second sweep over the same
/// state reclaims nothing.
///
/// Both platform writers implement it and run it over the run's scope at
/// the end of every run they end (commit, rejection, abandonment), so a
/// refused delete is retried by the scope's next run. A decorator built on
/// `FactTableWriterDecorator` forwards it to the writer it decorates.
type IFactTableOrphanSweep =
    /// Sweep a scope: delete the staged rows, and the provenance the writer
    /// does not keep, of every run its ledger records as ended, and report
    /// what went and what the store refused.
    abstract SweepOrphans: scope: ResolvedScope -> Async<Result<FactTableOrphanSweepReport, FactTableWriteError>>

/// Running the orphan sweep, and the sweep the platform writers share.
module FactTableOrphanSweep =

    /// Sweep a scope through a composed writer: `SweepOrphans` when the
    /// writer implements `IFactTableOrphanSweep`, otherwise an empty report
    /// (a writer that keeps no leftovers has none to reclaim).
    let sweep
        (writer: IFactTableWriter)
        (scope: ResolvedScope)
        : Async<Result<FactTableOrphanSweepReport, FactTableWriteError>> =
        match box writer with
        | :? IFactTableOrphanSweep as sweeper -> sweeper.SweepOrphans scope
        | _ -> async { return Ok FactTableOrphanSweepReport.empty }

    /// Where a writer keeps a run's leftovers.
    type internal Layout = {
        /// The prefix every run's staged rows sit under, as `<root><runId>/…`.
        StagedRoot: string
        /// The prefixes a run's kept provenance sits under, each as
        /// `<root><runId>.json` — its provenance, and (the delegate writer)
        /// the method it declared.
        ProvenanceRoots: string list
        /// The blob a run's record is kept in.
        RecordName: string -> string
        /// Whether an ended run's provenance is kept past its end (the
        /// delegate writer keeps a committed run's: its rows are minted
        /// under it for as long as they are read).
        KeepsProvenance: FactTableRunStatus -> bool
    }

    let private runOfStaged (layout: Layout) (name: string) : string option =
        if name.StartsWith layout.StagedRoot then
            let rest = name.Substring layout.StagedRoot.Length

            match rest.IndexOf '/' with
            | slash when slash > 0 -> Some(rest.Substring(0, slash))
            | _ -> None
        else
            None

    let private runOfProvenance (root: string) (name: string) : string option =
        if name.StartsWith root then
            let rest = name.Substring root.Length

            if rest.EndsWith ".json" && rest.Length > 5 && not (rest.Contains '/') then
                Some(rest.Substring(0, rest.Length - 5))
            else
                None
        else
            None

    let private deleteAll (storage: IBlobStorage) (scopeId: string) (names: string list) : Async<int * string list> =
        let rec go (remaining: string list) (deleted: int) (refused: string list) = async {
            match remaining with
            | [] -> return deleted, List.rev refused
            | name :: rest ->
                match! storage.Delete(scopeId, name) with
                | Ok() -> return! go rest (deleted + 1) refused
                | Error e -> return! go rest deleted (sprintf "%s (%s)" name e :: refused)
        }

        go names 0 []

    /// Sweep one scope's leftovers under `layout`. `spared` names runs whose
    /// provenance is known kept, so the sweep need not read their records.
    let internal run
        (storage: IBlobStorage)
        (scopeId: string)
        (layout: Layout)
        (spared: Set<string>)
        : Async<FactTableOrphanSweepReport> =
        async {
            let! staged = storage.List(scopeId, layout.StagedRoot)

            let! kept = async {
                let! perRoot =
                    layout.ProvenanceRoots
                    |> List.map (fun root -> async {
                        let! names = storage.List(scopeId, root)
                        return names |> List.map (fun name -> root, name)
                    })
                    |> Async.Sequential

                return List.concat perRoot
            }

            let stagedByRun =
                staged
                |> List.choose (fun name -> runOfStaged layout name |> Option.map (fun runId -> runId, name))
                |> List.groupBy fst
                |> List.map (fun (runId, names) -> runId, names |> List.map snd |> List.sort)
                |> Map.ofList

            let provenanceByRun =
                kept
                |> List.choose (fun (root, name) -> runOfProvenance root name |> Option.map (fun runId -> runId, name))
                |> List.filter (fun (runId, _) -> not (spared.Contains runId))
                |> List.groupBy fst
                |> List.map (fun (runId, names) -> runId, names |> List.map snd)
                |> Map.ofList

            let candidates =
                Set.union (stagedByRun |> Map.keys |> Set.ofSeq) (provenanceByRun |> Map.keys |> Set.ofSeq)
                |> Set.toList

            let rec go (remaining: string list) (report: FactTableOrphanSweepReport) = async {
                match remaining with
                | [] -> return report
                | runId :: rest ->
                    match! FactTableRunRecordIo.tryGet storage scopeId (layout.RecordName runId) with
                    | Error e ->
                        let why = sprintf "%s (%s)" runId (FactTableWriteError.describe e)

                        return!
                            go rest {
                                report with
                                    Unreadable = report.Unreadable @ [ why ]
                            }
                    // No record yet: a run is being opened (its provenance is
                    // kept before its record) — never touched.
                    | Ok None -> return! go rest report
                    | Ok(Some run) ->
                        match run.Status with
                        | FactTableRunStatus.Open -> return! go rest report
                        | status ->
                            let stagedNames = stagedByRun.TryFind runId |> Option.defaultValue []

                            let provenanceNames =
                                match provenanceByRun.TryFind runId with
                                | Some names when not (layout.KeepsProvenance status) -> names
                                | _ -> []

                            if List.isEmpty stagedNames && List.isEmpty provenanceNames then
                                return! go rest report
                            else
                                let! stagedDeleted, stagedRefused = deleteAll storage scopeId stagedNames
                                let! provenanceDeleted, provenanceRefused = deleteAll storage scopeId provenanceNames

                                return!
                                    go rest {
                                        report with
                                            RunsSwept = report.RunsSwept + 1
                                            StagedBlobsDeleted = report.StagedBlobsDeleted + stagedDeleted
                                            ProvenanceBlobsDeleted = report.ProvenanceBlobsDeleted + provenanceDeleted
                                            Refused = report.Refused @ stagedRefused @ provenanceRefused
                                    }
            }

            return! go candidates FactTableOrphanSweepReport.empty
        }

// ─── The steps of a commit safe under two writers ───────────────────
//
// What a writer that keeps a table's head as one blob needs so that two
// writers commit one table safely: guarded reads and writes of one blob, the
// sequence a commit holds before it writes anything (the commit intent), the
// fence one call of a run holds while it may write the head, the proof that
// ends a run no call of which can still move the head, and a run's terminal
// record with what follows it. A writer supplies its names, how its head
// reads, and how a commit that landed is settled.

/// Reads and writes of one blob guarded by its etag, on a store with
/// conditional writes, so a write over a blob as it was read is refused when
/// another write came between them. On a store without them the same calls
/// are a plain read and a plain write.
module internal TaggedBlob =

    /// The condition a write over a blob as it was read carries: `None` on a
    /// store without conditional writes.
    type Read<'T> = {
        Value: 'T option
        Over: ETagCondition option
    }

    /// What a guarded write did.
    type Written =
        /// Written; a write over it as written carries `Over`.
        | Landed of Over: ETagCondition option
        /// Another write came between the read and this one; nothing written.
        | Moved

    /// Unique to each call: a write that carries it mints a new etag on a
    /// store that mints etags from the content.
    let nonce () = Guid.NewGuid().ToString("N")

    let private encode (value: 'T) =
        Text.Encoding.UTF8.GetBytes(FactTableBlobIo.serialize value)

    /// The blob and the condition a write over it carries. One round trip for
    /// a blob that is there; a failed download is told from a missing blob by
    /// one existence check and one more download, as `FactTableBlobIo.tryGet`
    /// tells them apart.
    let tryGet<'T>
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<Read<'T>, FactTableWriteError>> =
        match ConditionalBlobStorage.tryOf storage with
        | Some cas ->
            let found (bytes: byte[], etag: string) =
                FactTableBlobIo.deserialize<'T> name bytes
                |> Result.map (fun value -> {
                    Value = Some value
                    Over = Some(IfMatch etag)
                })

            async {
                match! cas.DownloadWithETag(scopeId, name) with
                | Ok read -> return found read
                | Error _ ->
                    let! exists = storage.Exists(scopeId, name)

                    if exists then
                        match! cas.DownloadWithETag(scopeId, name) with
                        | Ok read -> return found read
                        | Error e -> return Error(FactTableStorageFailure(sprintf "read of '%s' failed: %s" name e))
                    else
                        return Ok { Value = None; Over = Some IfAbsent }
            }
        | _ -> async {
            match! FactTableBlobIo.tryGet<'T> storage scopeId name with
            | Ok value -> return Ok { Value = value; Over = None }
            | Error e -> return Error e
          }

    /// Write `value` over the blob as it was read (`over`), or plainly.
    let put
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (value: 'T)
        (over: ETagCondition option)
        : Async<Result<Written, FactTableWriteError>> =
        async {
            match ConditionalBlobStorage.tryOf storage, over with
            | Some cas, Some condition ->
                match! cas.UploadWithETag(scopeId, name, encode value, condition) with
                | Ok etag -> return Ok(Landed(Some(IfMatch etag)))
                | Error(ETagMismatch _) -> return Ok Moved
                | Error(ConditionalWriteFailure e) ->
                    return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
            | _ ->
                match! FactTableBlobIo.put storage scopeId name value with
                | Ok() -> return Ok(Landed None)
                | Error e -> return Error e
        }

    /// Attempts a read-modify-write makes before it reports the blob moving.
    [<Literal>]
    let Attempts = 4

    /// Change and write back one blob from `read`, read again and changed
    /// again when another write came between: `change` answers the value to
    /// write, or `None` when nothing need be written.
    let updateFrom
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (change: 'T option -> 'T option)
        (read: Read<'T>)
        : Async<Result<unit, FactTableWriteError>> =
        let rec attempt (remaining: int) (read: Read<'T>) = async {
            match change read.Value with
            | None -> return Ok()
            | Some value ->
                match! put storage scopeId name value read.Over with
                | Error e -> return Error e
                | Ok(Landed _) -> return Ok()
                | Ok Moved when remaining > 1 ->
                    match! tryGet<'T> storage scopeId name with
                    | Error e -> return Error e
                    | Ok again -> return! attempt (remaining - 1) again
                | Ok Moved -> return Error(FactTableStorageFailure(sprintf "'%s' kept moving" name))
        }

        attempt Attempts read

    /// Read, change and write back one blob, as `updateFrom`.
    let update
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (change: 'T option -> 'T option)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match! tryGet<'T> storage scopeId name with
            | Error e -> return Error e
            | Ok read -> return! updateFrom storage scopeId name change read
        }

/// The sequence a commit of a table is writing under, taken before it writes
/// anything there: on a store with conditional writes, one commit at a time
/// holds a sequence, and no sequence is ever taken twice, so two attempts
/// never write or delete under the same names.
type internal FactTableCommitIntent = {
    /// The run committing.
    Run: string
    /// The sequence its blobs are written under.
    Sequence: int64
    /// Its commit is known not to have moved the head, and what it wrote
    /// under the sequence is deleted: the sequence is burned, and the next
    /// commit takes the one after it.
    Released: bool
    /// Unique to each write, so every write of the intent mints a new etag
    /// on a store that mints etags from the content.
    Nonce: string
    /// A refresh of the fact tier was missed: the next commit to land
    /// refreshes every period, not only its slice.
    Missed: bool
}

/// Which call of a run may write its table's head, or that the run has
/// ended, so no call of it writes the head again. Written only by
/// conditional writes and never deleted. Every write carries the writing
/// call and a count, so its bytes, and its etag, are new each time.
type internal FactTableRunFence = {
    /// The call that wrote it.
    Call: string
    /// How many times that call has written it.
    Count: int
    /// The sequence a commit call holds while it may write the head.
    Committing: int64 option
    /// The run's end, once proved: `Rejected` or `Abandoned`.
    Ended: string option
    /// Why it ended.
    Reason: string option
}

/// What a commit call's write of its run's fence found.
[<RequireQualifiedAccess>]
type internal FactTableFenceHold =
    /// The call holds the fence; a renewal is written over this.
    | Holding of ETagCondition option
    /// The run has ended, as the fence records: its status, and why.
    | Ended of status: string * reason: string
    /// The call does not hold the fence, or cannot tell; it has issued nothing.
    | NotHeld of string

/// What an end of a run found.
[<RequireQualifiedAccess>]
type internal FactTableRunEnd =
    /// The run's record, ended, by this call or an earlier one.
    | Ended of FactTableRunRecord
    /// The run committed.
    | Committed of FactTableCommit
    /// Whether a call of the run can still move the head is not known, and
    /// nothing was written.
    | Unknown of string

/// How the shared steps read a writer's head, whatever its shape.
type internal FactTableHeadSight<'H> = {
    /// The run of the commit the head names.
    RunOf: 'H -> string
    /// The sequence of the commit the head names.
    SequenceOf: 'H -> int64
    /// Whether every head write from a run's base sequence on settled the
    /// run of the head it replaced: a proof that rests on the settling holds
    /// only then.
    Covers: 'H -> int64 -> bool
    /// The same head in new bytes, so a write of it retires every condition
    /// read before it.
    Restamp: 'H -> 'H
}

/// Where a writer keeps what the shared steps read and write.
type internal FactTableCommitLayout = {
    /// The root a writer's run records, and the pointers kept beside them,
    /// are under.
    Root: string
    /// A run's record, by run.
    RecordName: string -> string
    /// Where a run's staged batches are listed, by run.
    StagedPrefix: string -> string
    /// A table's commit intent, by table.
    IntentName: string -> string
    /// A run's fence, by run.
    FenceName: string -> string
}

/// One attempt of a commit call to write its table's head, as the reading of
/// a head write answered as refused or failed sees it.
type internal FactTableHeadAttempt<'H> = {
    ScopeId: string
    TableId: string
    /// The head's name.
    HeadName: string
    Sight: FactTableHeadSight<'H>
    RunId: string
    /// The sequence of the head the run was opened over.
    BaseSequence: int64
    /// The sequence the attempt writes under.
    Sequence: int64
    /// The condition the head write is made over.
    HeadOver: ETagCondition option
    /// The commit call.
    Call: string
    /// The attempt landed: settle it.
    Landed: unit -> Async<Result<FactTableCommit, FactTableWriteError>>
    /// Another attempt of the run landed, and the head names it: settle that.
    LandedOther: 'H -> Async<Result<FactTableCommit, FactTableWriteError>>
    /// The attempt is proved never to land: what it wrote goes, and its
    /// sequence is burned.
    Dead: unit -> Async<unit>
    /// Refuse the run, which is proved never to land.
    Refuse: FactTableWriteError -> Async<Result<FactTableCommit, FactTableWriteError>>
}

/// The refusals of a head that names a commit this host cannot settle.
/// Nothing is written: the commit is settled from a host that can.
module internal FactTableUnsettledHead =

    // `why` this host cannot settle it, and `finish`, where it is settled from.
    let private cannotSettle (tableId: string) (runId: string) (sequence: int64) (why: string) (finish: string) =
        Error(
            FactTableStorageFailure(
                sprintf
                    "fact table '%s': its head names the commit of run %s at sequence %d, not yet settled; %s and cannot settle it. %s"
                    tableId
                    runId
                    sequence
                    why
                    finish
            )
        )

    /// A head written under conditional writes, met by a host that sees the
    /// store without them.
    let unsettledHere (tableId: string) (runId: string) (sequence: int64) =
        cannotSettle
            tableId
            runId
            sequence
            "it was written under conditional writes, and this host sees the store without them"
            "Settle it from a host whose store honours conditional writes"

    /// A head that names a run of a table this host does not declare.
    let undeclaredHere (tableId: string) (runId: string) (sequence: int64) =
        cannotSettle
            tableId
            runId
            sequence
            "this host does not declare the table"
            "A host that declares the table must finish the commit"

/// The shared steps of a commit over one writer's storage and names.
/// `loadRun` reads a run's record, `audit` writes the audit of a run's end,
/// and `endRun` reclaims what an ended run left.
type internal FactTableCommitSteps
    (
        storage: IBlobStorage,
        layout: FactTableCommitLayout,
        loadRun: string -> string -> Async<Result<FactTableRunRecord option, FactTableWriteError>>,
        now: unit -> DateTime,
        events: IEventStore,
        audit:
            string
                -> FactTableDefinition
                -> FactTableRunRecord
                -> string
                -> string
                -> FactTableCommit option
                -> string option
                -> Async<unit>,
        endRun: string -> FactTableRunRecord -> Async<unit>
    ) =

    let nonce = TaggedBlob.nonce

    // A run's record, and the condition a write over it carries.
    let recordOver (scopeId: string) (runId: string) = async {
        match! TaggedBlob.tryGet<FactTableRunRecord> storage scopeId (layout.RecordName runId) with
        | Error e -> return Error e
        | Ok read ->
            return
                Ok {
                    read with
                        Value = read.Value |> Option.map FactTableRunRecord.ofStored
                }
    }

    // Move a run's record from what was read to `next`, over the record as it
    // was read where the store can guard it. Answers whether this call's
    // write moved it; what follows the move is `ended`'s.
    let moveRecord (scopeId: string) (read: TaggedBlob.Read<FactTableRunRecord>) (next: FactTableRunRecord) = async {
        match! TaggedBlob.put storage scopeId (layout.RecordName next.RunId) next read.Over with
        | Error e -> return Error e
        | Ok(TaggedBlob.Landed _) -> return Ok true
        | Ok TaggedBlob.Moved -> return Ok false
    }

    // The terminal audit of a run, as its record reads.
    let auditEnd (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) =
        match record.Status with
        | FactTableRunStatus.Committed c ->
            audit scopeId table record FactTableEvents.RunCommittedType "Committed" (Some c) reason
        | FactTableRunStatus.Rejected why ->
            audit scopeId table record FactTableEvents.RunRejectedType "Rejected" None (Some why)
        | FactTableRunStatus.Abandoned why ->
            audit scopeId table record FactTableEvents.RunAbandonedType "Abandoned" None (Some why)
        | FactTableRunStatus.Open -> async.Return()

    // What follows a run's terminal record, each part best-effort and safe to
    // do twice: the pointers and standing kept beside the record, and the
    // reclaim of what the run left.
    let followEnd (scopeId: string) (record: FactTableRunRecord) = async {
        try
            do! FactTableRunRecordWrite.follow storage scopeId layout.Root record
        with _ ->
            ()

        try
            do! endRun scopeId record
        with _ ->
            ()
    }

    // The audit, written first; an audit that cannot be written is answered
    // once what follows the record is done, so it loses nothing else.
    let audited (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) = async {
        try
            do! auditEnd scopeId table record reason
            return None
        with failure ->
            return Some failure
    }

    // Raise an audit failure kept until the work after it was done.
    let raiseKept (failure: exn option) =
        match failure with
        | Some failure -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure
        | None -> ()

    // A run whose record this call moved to its end: the audit first, then
    // what follows the record whether or not the audit was written. The
    // audit failure, if any, is the answer, for the caller to raise once
    // its own work is done.
    let ended (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) = async {
        let! failure = audited scopeId table record reason
        do! followEnd scopeId record
        return failure
    }

    // A run found ended by a call that did not end it: what the call that
    // moved its record may not have finished is done here. The audit is
    // written unless the log holds it already, so a run some later call
    // touches is audited at least once. Answers an audit failure as `ended`
    // does.
    let completing (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) = async {
        let eventType =
            match record.Status with
            | FactTableRunStatus.Committed _ -> Some FactTableEvents.RunCommittedType
            | FactTableRunStatus.Rejected _ -> Some FactTableEvents.RunRejectedType
            | FactTableRunStatus.Abandoned _ -> Some FactTableEvents.RunAbandonedType
            | FactTableRunStatus.Open -> None

        match eventType with
        | None -> return None
        | Some eventType ->
            let! logged = events.ReadByType(scopeId, eventType)

            let found =
                logged
                |> List.exists (fun ev ->
                    ev.SourceModule = FactEvents.SourceModule
                    && (match
                            FactTableBlobIo.deserialize<FactTableRunEvent>
                                eventType
                                (Text.Encoding.UTF8.GetBytes ev.Payload)
                        with
                        | Ok payload -> payload.RunId = record.RunId && payload.TableId = table.Id
                        | Error _ -> false))

            let! failure =
                if found then
                    async.Return None
                else
                    audited scopeId table record None

            do! followEnd scopeId record
            return failure
    }

    // The same, raising an audit failure once the rest is done.
    let complete (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) = async {
        let! failure = completing scopeId table record
        raiseKept failure
    }

    // A commit whose outcome cannot be proved: nothing is deleted, and the
    // commit is run again.
    let unknown (runId: string) (sequence: int64) (why: string) =
        Error(
            FactTableStorageFailure(
                sprintf
                    "the outcome of the commit of run %s at sequence %d is not known (%s); nothing was deleted: run the commit again, or abandon the run and read the answer"
                    runId
                    sequence
                    why
            )
        )

    let fenceOf (call: string) (count: int) (committing: int64 option) (ended: (string * string) option) = {
        Call = call
        Count = count
        Committing = committing
        Ended = ended |> Option.map fst
        Reason = ended |> Option.map snd
    }

    // Take the run's fence for a commit call at `sequence`, before anything is
    // written under the sequence: over no fence, or over another call's.
    let holdFence (scopeId: string) (runId: string) (call: string) (sequence: int64) = async {
        match ConditionalBlobStorage.tryOf storage with
        | Some _ ->
            let name = layout.FenceName runId
            let mine = fenceOf call 1 (Some sequence) None

            match! TaggedBlob.put storage scopeId name mine (Some IfAbsent) with
            | Ok(TaggedBlob.Landed over) -> return FactTableFenceHold.Holding over
            | Error e -> return FactTableFenceHold.NotHeld(FactTableWriteError.describe e)
            | Ok TaggedBlob.Moved ->
                match! TaggedBlob.tryGet<FactTableRunFence> storage scopeId name with
                | Error e -> return FactTableFenceHold.NotHeld(FactTableWriteError.describe e)
                | Ok read ->
                    match read.Value with
                    | None -> return FactTableFenceHold.NotHeld "the run's fence could not be read"
                    | Some fence ->
                        match fence.Ended with
                        | Some status -> return FactTableFenceHold.Ended(status, defaultArg fence.Reason "")
                        | None ->
                            match! TaggedBlob.put storage scopeId name mine read.Over with
                            | Ok(TaggedBlob.Landed over) -> return FactTableFenceHold.Holding over
                            | Ok TaggedBlob.Moved ->
                                return FactTableFenceHold.NotHeld "another call of the run took its fence"
                            | Error e -> return FactTableFenceHold.NotHeld(FactTableWriteError.describe e)
        | _ -> return FactTableFenceHold.Holding None
    }

    // Renew a held fence before a head write is issued again: the new hold
    // only when the renewal landed.
    let renewFence
        (scopeId: string)
        (runId: string)
        (call: string)
        (count: int)
        (sequence: int64)
        (held: ETagCondition option)
        =
        async {
            match held with
            | None -> return Some None
            | Some _ ->
                match!
                    TaggedBlob.put
                        storage
                        scopeId
                        (layout.FenceName runId)
                        (fenceOf call count (Some sequence) None)
                        held
                with
                | Ok(TaggedBlob.Landed over) -> return Some over
                | _ -> return None
        }

    // The sequence a commit over the head at `head` writes under, held by the
    // table's commit intent before anything is written there; the condition a
    // later write of the intent carries; whether a refresh of the fact tier
    // was missed; and whether that was read from the mark of a missed refresh
    // a writer kept before the intent held it (`marker`, where the writer has
    // one). The sequence after the head's, or after the intent's when that is
    // later: a sequence once taken is never taken again, whether its commit
    // landed, was given back (burned), or was left by a run that holds the
    // table no more (passed over). One held by a run still committing, or by
    // one that has committed since the head was read, refuses this commit. On
    // a store without conditional writes, the sequence after the head's, held
    // by nothing.
    let intend (scopeId: string) (table: FactTableDefinition) (runId: string) (head: int64) (marker: string option) =
        let name = layout.IntentName table.Id

        let conflict (sequence: int64) =
            Error(FactTableCommitConflict(runId, head, sequence))

        let rec attempt (cas: IConditionalBlobStorage) (remaining: int) = async {
            let! downloaded = async {
                match! cas.DownloadWithETag(scopeId, name) with
                | Ok read -> return Ok(Some read)
                | Error _ ->
                    let! exists = storage.Exists(scopeId, name)

                    // Absent, or an existence check that failed: the intent is
                    // then written `IfAbsent`, which loses over one that is there.
                    if not exists then
                        return Ok None
                    else
                        match! cas.DownloadWithETag(scopeId, name) with
                        | Ok read -> return Ok(Some read)
                        | Error e ->
                            return
                                Error(
                                    FactTableStorageFailure(
                                        sprintf
                                            "the commit intent '%s' could not be read (%s); run the commit again. A read that fails on every retry (an intent the store cannot decrypt reads so) is a damaged intent: remove it only once every writer of table '%s' has stopped and every write a stopped commit issued has drained"
                                            name
                                            e
                                            table.Id
                                    )
                                )
            }

            let current =
                downloaded
                |> Result.bind (fun found ->
                    match found with
                    | None -> Ok None
                    | Some(bytes, etag) ->
                        match FactTableBlobIo.deserialize<FactTableCommitIntent> name bytes with
                        | Ok intent -> Ok(Some(intent, etag))
                        | Error e ->
                            Error(
                                FactTableStorageFailure(
                                    sprintf
                                        "the commit intent '%s' is corrupt (%s); remove it only once every writer of table '%s' has stopped, since a commit running meanwhile could share a sequence with the next"
                                        name
                                        (FactTableWriteError.describe e)
                                        table.Id
                                )
                            ))

            let! decided = async {
                match current with
                | Error e -> return Error e
                | Ok None -> return Ok(head + 1L)
                | Ok(Some(intent, _)) when intent.Sequence <= head -> return Ok(head + 1L)
                | Ok(Some(intent, _)) when intent.Released || intent.Run = runId -> return Ok(intent.Sequence + 1L)
                | Ok(Some(intent, _)) ->
                    match! loadRun scopeId intent.Run with
                    | Error e -> return Error e
                    | Ok(Some holder) ->
                        match holder.Status with
                        | FactTableRunStatus.Open when now () - holder.OpenedAt <= table.RefreshCadence ->
                            return conflict intent.Sequence
                        // Its run committed past the head this commit read.
                        | FactTableRunStatus.Committed c when c.Watermark.Sequence > head ->
                            return conflict c.Watermark.Sequence
                        | FactTableRunStatus.Committed _ -> return Ok(intent.Sequence + 1L)
                        | status ->
                            Diagnostics.Trace.TraceWarning(
                                sprintf
                                    "fact table '%s': the commit of run %s passes over sequence %d, held by run %s, which reads %s and holds the table no more"
                                    table.Id
                                    runId
                                    intent.Sequence
                                    intent.Run
                                    (FactTableRun.statusName status)
                            )

                            return Ok(intent.Sequence + 1L)
                    // A record that reads as absent may be a read that failed:
                    // the holder is never passed over on it. One that is gone
                    // for good is cleared by a host.
                    | Ok None ->
                        return
                            Error(
                                FactTableStorageFailure(
                                    sprintf
                                        "the record of run %s, which holds sequence %d of table '%s', could not be read; run the commit again. If every retry answers this, the record is gone: remove '%s' once every writer of table '%s' has stopped and every write a stopped commit issued has drained"
                                        intent.Run
                                        intent.Sequence
                                        table.Id
                                        name
                                        table.Id
                                )
                            )
            }

            // The mark a missed refresh left: the intent's, or, on a table
            // with no intent, the writer's earlier mark.
            let! missed, marked = async {
                match current, marker with
                | Ok(Some(intent, _)), _ -> return intent.Missed, false
                | _, Some marker ->
                    let! found = storage.Exists(scopeId, marker)
                    return found, found
                | _, None -> return false, false
            }

            match decided with
            | Error e -> return Error e
            | Ok next ->
                let mine: FactTableCommitIntent = {
                    Run = runId
                    Sequence = next
                    Released = false
                    Nonce = nonce ()
                    Missed = missed
                }

                let over =
                    match current with
                    | Ok(Some(_, etag)) -> IfMatch etag
                    | _ -> IfAbsent

                match! TaggedBlob.put storage scopeId name mine (Some over) with
                | Error e -> return Error e
                | Ok(TaggedBlob.Landed held) -> return Ok(next, held, missed, marked)
                | Ok TaggedBlob.Moved when remaining > 1 -> return! attempt cas (remaining - 1)
                | Ok TaggedBlob.Moved -> return Error(FactTableStorageFailure(sprintf "'%s' kept moving" name))
        }

        match ConditionalBlobStorage.tryOf storage with
        | Some cas -> attempt cas TaggedBlob.Attempts
        | _ -> async {
            match marker with
            | Some marker ->
                let! missed = storage.Exists(scopeId, marker)
                return Ok(head + 1L, None, missed, missed)
            | None -> return Ok(head + 1L, None, false, false)
          }

    // Burn the sequence an attempt held, once the attempt is proved never to
    // move the head: the next commit takes the sequence after it.
    let burn
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (sequence: int64)
        (missed: bool)
        (held: ETagCondition option)
        =
        async {
            match held with
            | Some _ ->
                let burned: FactTableCommitIntent = {
                    Run = runId
                    Sequence = sequence
                    Released = true
                    Nonce = nonce ()
                    Missed = missed
                }

                let! _ = TaggedBlob.put storage scopeId (layout.IntentName table.Id) burned held // best-effort-write: an intent not burned is passed over by the next commit once its run holds the table no more, and a retry of the run takes the sequence after it
                ()
            | None -> ()
        }

    let stagedRows (scopeId: string) (runId: string) = async {
        let! names = storage.List(scopeId, layout.StagedPrefix runId)

        let rec load (remaining: string list) (acc: FactTableRow list list) = async {
            match remaining with
            | [] -> return Ok(acc |> List.rev |> List.concat)
            | name :: rest ->
                match! FactTableBlobIo.tryGet<FactTableRow list> storage scopeId name with
                | Ok(Some rows) -> return! load rest (rows :: acc)
                // Listed, so staged: a batch that reads as absent is a read that
                // failed, never a batch to leave out of the commit.
                | Ok None ->
                    return
                        Error(
                            FactTableStorageFailure(
                                sprintf
                                    "the staged rows '%s' of run %s were listed but could not be read; commit the run again"
                                    name
                                    runId
                            )
                        )
                | Error e -> return Error e
        }

        return! load (names |> List.sort) []
    }

    /// A run's record, and the condition a write over it carries.
    member _.RecordOver (scopeId: string) (runId: string) = recordOver scopeId runId

    /// Move a run's record from what was read to `next`: whether this call's
    /// write moved it.
    member _.MoveRecord (scopeId: string) (read: TaggedBlob.Read<FactTableRunRecord>) (next: FactTableRunRecord) =
        moveRecord scopeId read next

    /// Raise an audit failure kept until the work after it was done.
    member _.RaiseKept(failure: exn option) = raiseKept failure

    /// A run whose record this call moved to its end: the audit, then what
    /// follows the record. Answers the audit failure, if any.
    member _.Ended (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) =
        ended scopeId table record reason

    /// A run found ended by a call that did not end it: what is undone is
    /// done. Answers the audit failure, if any.
    member _.Completing (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) =
        completing scopeId table record

    /// As `Completing`, raising an audit failure once the rest is done.
    member _.Complete (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) =
        complete scopeId table record

    /// Take the run's fence for a commit call at `sequence`.
    member _.HoldFence (scopeId: string) (runId: string) (call: string) (sequence: int64) =
        holdFence scopeId runId call sequence

    /// The sequence a commit over the head at `head` writes under, held by
    /// the table's commit intent: the sequence, the condition a later write
    /// of the intent carries, whether a refresh was missed, and whether that
    /// was read from the writer's earlier mark (`marker`).
    member _.Intend
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (head: int64)
        (marker: string option)
        =
        intend scopeId table runId head marker

    /// Burn the sequence an attempt held, once the attempt is proved never
    /// to move the head.
    member _.Burn
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (sequence: int64)
        (missed: bool)
        (held: ETagCondition option)
        =
        burn scopeId table runId sequence missed held

    /// The rows a run staged, in the order staged.
    member _.StagedRows (scopeId: string) (runId: string) = stagedRows scopeId runId

    /// End a run that has not committed, as `status` (`Rejected` or
    /// `Abandoned`), once it is proved that no call of it can move the head:
    /// its fence moves to the end over every call that could still issue, and
    /// every head write such a call could land is retired, by a head past the
    /// run's base or by a re-stamp of the head at it. Then its record, and from
    /// the call whose record write moved it, the audit and the reclaim; a run
    /// found ended is completed. What cannot be proved is answered as not
    /// known, and nothing is written. A head that names the run is settled by
    /// `settle`. A run of a table this host does not declare (`table` is
    /// `None`) ends under the same proof, with no audit and no completion:
    /// its reclaim alone follows its record.
    member _.EndWithProof
        (scopeId: string)
        (table: FactTableDefinition option)
        (runId: string)
        (status: string)
        (reason: string)
        (headName: string)
        (sight: FactTableHeadSight<'H>)
        (settle: 'H -> Async<Result<FactTableCommit, FactTableWriteError>>)
        : Async<Result<FactTableRunEnd, FactTableWriteError>> =
        async {
            let call = nonce ()
            let fenceName = layout.FenceName runId

            let close (status: string) (reason: string) (opened: OpenFactTableRun) =
                if status = "Abandoned" then
                    FactTableRun.abandon reason opened
                else
                    FactTableRun.reject reason opened

            // A record found ended: completed, and answered as it reads.
            let found (record: FactTableRunRecord) = async {
                match table with
                | Some table -> do! complete scopeId table record
                | None -> ()

                match record.Status with
                | FactTableRunStatus.Committed c -> return Ok(FactTableRunEnd.Committed c)
                | _ -> return Ok(FactTableRunEnd.Ended record)
            }

            let rec writeEnd (status: string) (reason: string) (remaining: int) = async {
                match! recordOver scopeId runId with
                | Error e -> return Error e
                | Ok read ->
                    match read.Value with
                    | None -> return Ok(FactTableRunEnd.Unknown "the run's record could not be read")
                    | Some record ->
                        match FactTableRun.tryOpen record with
                        | Error _ -> return! found record
                        | Ok opened ->
                            let closed = close status reason opened

                            match! moveRecord scopeId read closed with
                            | Error e -> return Error e
                            | Ok true ->
                                match table with
                                | Some table ->
                                    let! failure = ended scopeId table closed None
                                    raiseKept failure
                                | None -> do! followEnd scopeId closed

                                return Ok(FactTableRunEnd.Ended closed)
                            | Ok false when remaining > 1 -> return! writeEnd status reason (remaining - 1)
                            | Ok false ->
                                return Error(FactTableStorageFailure(sprintf "the record of run %s kept moving" runId))
            }

            let ended = fenceOf call 1 None (Some(status, reason))

            // The fence moved to the end over `over`, the fence as read.
            let endOver
                (over: ETagCondition option)
                (again: unit -> Async<Result<FactTableRunEnd, FactTableWriteError>>)
                =
                async {
                    match! TaggedBlob.put storage scopeId fenceName ended over with
                    | Ok(TaggedBlob.Landed _) -> return! writeEnd status reason TaggedBlob.Attempts
                    | Ok TaggedBlob.Moved -> return! again ()
                    | Error e ->
                        return
                            Ok(
                                FactTableRunEnd.Unknown(
                                    sprintf
                                        "the end's fence write was not answered (%s)"
                                        (FactTableWriteError.describe e)
                                )
                            )
                }

            let rec prove (round: int) : Async<Result<FactTableRunEnd, FactTableWriteError>> = async {
                if round > TaggedBlob.Attempts then
                    return Ok(FactTableRunEnd.Unknown "the run's fence kept moving")
                else
                    match! TaggedBlob.put storage scopeId fenceName ended (Some IfAbsent) with
                    | Ok(TaggedBlob.Landed _) -> return! writeEnd status reason TaggedBlob.Attempts
                    | Error e ->
                        return
                            Ok(
                                FactTableRunEnd.Unknown(
                                    sprintf
                                        "the end's fence write was not answered (%s)"
                                        (FactTableWriteError.describe e)
                                )
                            )
                    | Ok TaggedBlob.Moved ->
                        match! TaggedBlob.tryGet<FactTableRunFence> storage scopeId fenceName with
                        | Error e -> return Ok(FactTableRunEnd.Unknown(FactTableWriteError.describe e))
                        | Ok fread ->
                            match fread.Value with
                            | None -> return! prove (round + 1)
                            | Some fence when fence.Ended.IsSome ->
                                return! writeEnd fence.Ended.Value (defaultArg fence.Reason reason) TaggedBlob.Attempts
                            | Some _ ->
                                // A call of the run holds the fence: what could it
                                // still land?
                                match! TaggedBlob.tryGet<'H> storage scopeId headName with
                                | Error e -> return Ok(FactTableRunEnd.Unknown(FactTableWriteError.describe e))
                                | Ok hread ->
                                    match hread.Value with
                                    | None ->
                                        return
                                            Ok(
                                                FactTableRunEnd.Unknown
                                                    "the table's head could not be read, or the run is the table's first: a commit of another run proves it"
                                            )
                                    | Some head when sight.RunOf head = runId ->
                                        let! settled = settle head
                                        return settled |> Result.map FactTableRunEnd.Committed
                                    | Some head ->
                                        match! recordOver scopeId runId with
                                        | Error e -> return Ok(FactTableRunEnd.Unknown(FactTableWriteError.describe e))
                                        | Ok read ->
                                            match read.Value with
                                            | None ->
                                                return Ok(FactTableRunEnd.Unknown "the run's record could not be read")
                                            | Some record ->
                                                let at = sight.SequenceOf head

                                                match record.Status with
                                                | FactTableRunStatus.Committed _
                                                | FactTableRunStatus.Rejected _
                                                | FactTableRunStatus.Abandoned _ -> return! found record
                                                | FactTableRunStatus.Open when at > record.BaseSequence ->
                                                    if sight.Covers head record.BaseSequence then
                                                        return! endOver fread.Over (fun () -> prove (round + 1))
                                                    else
                                                        return
                                                            Ok(
                                                                FactTableRunEnd.Unknown
                                                                    "a head that keeps no settlement was written since the run's base, by a host of an earlier release or one without conditional writes"
                                                            )
                                                | FactTableRunStatus.Open ->
                                                    // At its base: every condition a call of the
                                                    // run read is retired by a write of new bytes.
                                                    let restamped = sight.Restamp head

                                                    match!
                                                        TaggedBlob.put storage scopeId headName restamped hread.Over
                                                    with
                                                    | Ok(TaggedBlob.Landed _) ->
                                                        return! endOver fread.Over (fun () -> prove (round + 1))
                                                    | Ok TaggedBlob.Moved -> return! prove (round + 1)
                                                    | Error e ->
                                                        return
                                                            Ok(
                                                                FactTableRunEnd.Unknown(
                                                                    sprintf
                                                                        "the head's re-stamp was not answered (%s)"
                                                                        (FactTableWriteError.describe e)
                                                                )
                                                            )
            }

            match! recordOver scopeId runId with
            | Error e -> return Ok(FactTableRunEnd.Unknown(FactTableWriteError.describe e))
            | Ok read ->
                match read.Value with
                | None -> return Ok(FactTableRunEnd.Unknown "the run's record could not be read")
                | Some record ->
                    match record.Status with
                    | FactTableRunStatus.Committed _
                    | FactTableRunStatus.Rejected _
                    | FactTableRunStatus.Abandoned _ -> return! found record
                    | FactTableRunStatus.Open ->
                        match ConditionalBlobStorage.tryOf storage with
                        | Some _ -> return! prove 1
                        | _ -> return! writeEnd status reason TaggedBlob.Attempts
        }

    /// Read what a head write answered as refused or failed did: it may still
    /// have been applied, or may be applied later, so the head is read, and
    /// only a proof that the attempt can never land deletes anything. The
    /// write is issued again (`issue`) only over the head it read, and only
    /// once the fence renewal that says so has landed.
    member _.Classify
        (attempt: FactTableHeadAttempt<'H>)
        (issue: int -> ETagCondition option -> Async<Result<FactTableCommit, FactTableWriteError>>)
        (count: int)
        (fence: ETagCondition option)
        : Async<Result<FactTableCommit, FactTableWriteError>> =
        let scopeId = attempt.ScopeId
        let runId = attempt.RunId
        let next = attempt.Sequence
        let headOver = attempt.HeadOver
        let sight = attempt.Sight

        async {
            // Issued again only over the head it read, and only once the
            // fence renewal that says so has landed.
            let again () = async {
                if headOver.IsNone then
                    return
                        unknown runId next "a store without conditional writes cannot guard the head write issued again"
                elif count >= TaggedBlob.Attempts then
                    return unknown runId next "the head did not move"
                else
                    match! renewFence scopeId runId attempt.Call (count + 1) next fence with
                    | Some renewed -> return! issue (count + 1) renewed
                    | None -> return unknown runId next "the run's fence could not be renewed"
            }

            let! found = async {
                try
                    return! TaggedBlob.tryGet<'H> storage scopeId attempt.HeadName
                with ex ->
                    return Error(FactTableStorageFailure ex.Message)
            }

            match found with
            | Error e -> return unknown runId next (FactTableWriteError.describe e)
            | Ok read ->
                match read.Value with
                | None ->
                    match headOver with
                    | Some IfAbsent -> return! again ()
                    | _ -> return unknown runId next "the table's head could not be read"
                | Some head ->
                    let at = sight.SequenceOf head

                    if sight.RunOf head = runId && at = next then
                        return! attempt.Landed()
                    elif sight.RunOf head = runId then
                        // Another call of the run landed: of one run's
                        // attempts, one lands.
                        do! attempt.Dead()
                        return! attempt.LandedOther head
                    elif at <= attempt.BaseSequence then
                        if read.Over = headOver then
                            return! again ()
                        else
                            // Written again at the base, by the re-stamp of
                            // an end: this attempt never landed, and is not
                            // issued again over the end.
                            do! attempt.Dead()

                            return
                                Error(
                                    FactTableStorageFailure(
                                        sprintf
                                            "the head of table '%s' was written again at sequence %d, the base of run %s, while the run committed (an end re-stamps it); nothing landed: run the commit again, or read the run's end"
                                            attempt.TableId
                                            at
                                            runId
                                    )
                                )
                    else
                        let! stored = async {
                            try
                                return! recordOver scopeId runId
                            with ex ->
                                return Error(FactTableStorageFailure ex.Message)
                        }

                        match stored with
                        | Error e -> return unknown runId next (FactTableWriteError.describe e)
                        | Ok recorded ->
                            match recorded.Value with
                            | None -> return unknown runId next "the run's record could not be read"
                            | Some record ->
                                match record.Status with
                                // This attempt landed, and was settled and
                                // superseded since.
                                | FactTableRunStatus.Committed c when c.Watermark.Sequence = next -> return Ok c
                                // Another attempt of the run landed.
                                | FactTableRunStatus.Committed c ->
                                    do! attempt.Dead()
                                    return Ok c
                                | FactTableRunStatus.Open when sight.Covers head attempt.BaseSequence ->
                                    do! attempt.Dead()

                                    return! attempt.Refuse(FactTableCommitConflict(runId, attempt.BaseSequence, at))
                                | FactTableRunStatus.Rejected _
                                | FactTableRunStatus.Abandoned _ when sight.Covers head attempt.BaseSequence ->
                                    do! attempt.Dead()

                                    return
                                        Error(
                                            FactTableWriteError.ofTransition {
                                                FactTableRunTransitionError.RunId = runId
                                                Status = FactTableRun.statusName record.Status
                                            }
                                        )
                                | _ ->
                                    return
                                        unknown
                                            runId
                                            next
                                            "a head that keeps no settlement was written since the run's base, by a host of an earlier release or one without conditional writes"
        }

/// A decorator over a fact-table writer: every member is `inner`'s until
/// overridden, and every optional capability `inner` has — the orphan sweep
/// and the narrow run reads a trigger observes a commit through — is carried,
/// by construction. Write a decorator as an object expression over it that
/// overrides only what it changes:
///
///     { new FactTableWriterDecorator(inner) with
///         override _.Commit(scope, runId) = async { ... inner.Commit(scope, runId) ... } }
///
/// A decorator written directly over `IFactTableWriter` carries none of them:
/// its sweep reclaims nothing, and observing its commits reads the table's
/// whole run ledger, with one warning a process naming its type.
///
/// The sweep and the run reads go to `inner`, not through the overrides: a
/// decorator that changes what `Runs` or `Status` answers changes those
/// members only.
type FactTableWriterDecorator(inner: IFactTableWriter) =

    /// `inner.OpenRun`, unless overridden. A decorator hands the provenance
    /// and the options on untouched; an omitted one stays omitted.
    abstract OpenRun:
        scope: ResolvedScope * tableId: string * ?provenance: FactTableRunProvenance * ?options: FactTableRunOptions ->
            Async<Result<FactTableRunRecord, FactTableWriteError>>

    default _.OpenRun(scope, tableId, ?provenance, ?options) =
        inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

    /// `inner.WriteRows`, unless overridden.
    abstract WriteRows:
        scope: ResolvedScope * runId: string * rows: FactTableRow list ->
            Async<Result<FactTableRunRecord, FactTableWriteError>>

    default _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)

    /// `inner.Commit`, unless overridden.
    abstract Commit: scope: ResolvedScope * runId: string -> Async<Result<FactTableCommit, FactTableWriteError>>
    default _.Commit(scope, runId) = inner.Commit(scope, runId)

    /// `inner.Abandon`, unless overridden.
    abstract Abandon:
        scope: ResolvedScope * runId: string * reason: string -> Async<Result<FactTableRunRecord, FactTableWriteError>>

    default _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)

    /// `inner.Runs`, unless overridden.
    abstract Runs: scope: ResolvedScope * tableId: string -> Async<Result<FactTableRunRecord list, FactTableWriteError>>
    default _.Runs(scope, tableId) = inner.Runs(scope, tableId)

    /// `inner.Status`, unless overridden.
    abstract Status: scope: ResolvedScope * tableId: string -> Async<Result<FactTableStatus, FactTableWriteError>>
    default _.Status(scope, tableId) = inner.Status(scope, tableId)

    interface IFactTableWriter with
        member this.OpenRun(scope, tableId, ?provenance, ?options) =
            this.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

        member this.WriteRows(scope, runId, rows) = this.WriteRows(scope, runId, rows)
        member this.Commit(scope, runId) = this.Commit(scope, runId)
        member this.Abandon(scope, runId, reason) = this.Abandon(scope, runId, reason)
        member this.Runs(scope, tableId) = this.Runs(scope, tableId)
        member this.Status(scope, tableId) = this.Status(scope, tableId)

    interface IFactTableOrphanSweep with
        member _.SweepOrphans(scope) = FactTableOrphanSweep.sweep inner scope

    interface IFactTableRunObservation with
        member _.Observe(scope, tableId, runId) =
            FactTableRunObservation.observe inner scope tableId runId

        member _.RunKeys(scope, tableId) =
            FactTableRunObservation.keys inner scope tableId

        member _.RunRecords(scope, tableId, runIds) =
            FactTableRunObservation.records inner scope tableId runIds

/// What a commit of the default writer writes at its sequence, and the facts
/// it asserts: worked out from the rows, the run's options and provenance,
/// and the rows of the head it replaces, with no read of its own.
type internal FactTableCommitPlan = {
    Written: FactTableSnapshot
    /// Each chunk's name, its rows and the entries naming it.
    Chunks: (string * FactTableSnapshotRow list * FactTablePeriodEntry list) list
    Index: FactTableIndexWrite
    Watermark: FactTableWatermark
    Change: FactTableChangeSummary
    Drafts: FactDraft list
    /// What the head no longer names once the commit is settled: the chunks
    /// of the periods it replaced (or a carried whole-table snapshot), and
    /// the index blobs the commit before it retired.
    Gone: string list
}

/// The default `IFactTableWriter`, over the composed `IFactStore` — so a
/// declared table is usable before any dedicated table store is composed,
/// and its rows are ordinary facts every population and point read already
/// answers over.
///
/// **What it writes.** Each cell is one fact: the row's subject at the
/// table's level, the column's metric, the row's period, method
/// `Computed(producingOperation, "v<schemaVersion>", tableId)` — so the
/// table's facts are their own lineage and never merge with another
/// producer's — evidence naming the run's watermark, and the column's
/// disclosure — unless the run was opened with an imported provenance
/// (`FactTableRunProvenance`), when the rows under each
/// origin are written `Imported`. `AppendByRun` puts the watermark in each fact's content
/// address, so every run is a complete attributable snapshot; `Replace`
/// leaves it out, so an unchanged cell is an idempotent skip. A row the new
/// run no longer carries is superseded by an `Absent` fact per cell, so the
/// table's current population is exactly the latest run — or, for a run
/// opened with a period slice, the latest run inside the slice
/// and every committed row outside it, unrewritten. A run's declared inputs
/// join every fact's input hashes.
///
/// **What "atomic" means here.** Validation is all-or-nothing and runs
/// before the first write: a rejected run writes no fact. The facts of an
/// accepted run go through one `AssertBatch`. On a store whose conditional
/// writes are honoured, the table's current run — its head, which names its
/// committed rows by period and binds the commit's settlement — moves in one
/// write over the head the commit read, and the batch follows: the commit is
/// settled (its facts asserted, its run recorded `Committed`) by the
/// committing call, or by the next call that meets the head, which rebuilds
/// the batch from the settlement and checks it against the drafts digest
/// before asserting it. No head moves past a commit that is not settled. On
/// a store without them, the batch is asserted first and the head moves
/// after it succeeds; a storage failure part-way through the batch leaves the
/// head where it was and the run open. The facts already written are
/// content-addressed, so re-committing is exact (the batch write's posture).
/// A deployment wanting a single physical transaction composes a table store
/// behind this seam.
///
/// **Size.** Correct at any size. The committed rows are kept by period
/// (`FactTablePeriodLayout`), so a run that declares a period slice reads and
/// writes only the committed rows inside it, plus a head whose size follows
/// the periods the table holds; a whole-table run costs the table. A head
/// an earlier release wrote names a whole-table snapshot, which the table's
/// next commit reads once and carries into periods, re-stamping no fact.
/// Rolled back to that release after such a commit, a table reads as it is
/// (its head, its facts), and the release's commit is refused naming the
/// snapshot it cannot find. Runs are staged and rows kept as blobs beside the
/// scope's facts (container = scope, GP 4), under `_fact-tables/`.
///
/// **Distributed-ready**, single producer per table: all state lives in the
/// backing stores (rule 4). A table takes one open run per scope
/// (`FactTableRunClaim`). Two runs of one table committing
/// concurrently — possible only once one has outlived the table's cadence —
/// are serialised, on a store with conditional writes, by the table's commit
/// intent and the head write made over the head each read: one lands, and
/// the other is refused as `FactTableCommitConflict` once it is proved never
/// to land. On a store without them, by the base-sequence check, within the
/// precision of the store's read-then-write.
type DefaultFactTableWriter
    (
        facts: IFactStore,
        storage: IBlobStorage,
        events: IEventStore,
        tables: IFactTableRegistry,
        registry: IMetricRegistry option,
        clock: unit -> DateTime,
        destination: string
    ) =

    let root = "_fact-tables/"
    let recordName (runId: string) = sprintf "%sruns/%s.json" root runId
    let recordsPrefix = sprintf "%sruns/" root
    let rowsPrefix (runId: string) = sprintf "%srows/%s/" root runId

    let batchName (runId: string) (offset: int) =
        sprintf "%s%010d.json" (rowsPrefix runId) offset

    let headName (tableId: string) = sprintf "%shead/%s.json" root tableId

    // Where a head an earlier release wrote keeps its whole-table snapshot:
    // read once, by the commit that carries the table into its periods.
    let snapshotName (tableId: string) (sequence: int64) =
        sprintf "%ssnapshots/%s/%020d.json" root tableId sequence

    let chunkName (tableId: string) (chunk: string) =
        sprintf "%speriods/%s/%s.json" root tableId chunk

    let indexPrefix (tableId: string) = sprintf "%sindex/%s/" root tableId

    let periodOf (row: FactTableSnapshotRow) = row.From, row.To

    // The claim a table's open run holds, and the options a run
    // was opened with. The options are staged with the run's rows: only the
    // commit reads them, and the orphan sweep reclaims them with the rows.
    let claimName (tableId: string) = sprintf "%sopen/%s.json" root tableId

    let optionsName (runId: string) =
        sprintf "%soptions.json" (rowsPrefix runId)

    let now () =
        let t = clock().ToUniversalTime()
        DateTime(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc)

    let hierarchyOf (table: FactTableDefinition) : SubjectDefinition option =
        registry |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy)

    let declared (tableId: string) : Result<FactTableDefinition, FactTableWriteError> =
        match tables.TryGetTable tableId with
        | None -> Error(FactTableUndeclared tableId)
        | Some table ->
            match tables.DestinationOf tableId with
            | Some bound when bound = destination -> Ok table
            | boundTo -> Error(FactTableNotBoundHere(tableId, boundTo, destination))

    let putRecord (scopeId: string) (run: FactTableRunRecord) =
        FactTableRunRecordWrite.put storage scopeId root recordName run

    // What a run declared, from its record. A run opened by a replica of an
    // earlier release (`RecordVersion` 0, during a rolling upgrade) has none on
    // its record and kept them beside its staged rows.
    let optionsOf
        (scopeId: string)
        (run: FactTableRunRecord)
        : Async<Result<FactTableRunOptions, FactTableWriteError>> =
        async {
            if run.RecordVersion >= FactTableRunRecord.CurrentVersion then
                return Ok(FactTableRunOptions.ofRun run.Options)
            else
                match! FactTableBlobIo.tryGet<FactTableRunOptions> storage scopeId (optionsName run.RunId) with
                | Error e -> return Error e
                | Ok options -> return Ok(options |> Option.defaultValue FactTableRunOptions.none)
        }

    let currentSequence
        (scopeId: string)
        (tableId: string)
        : Async<Result<int64 * FactTableStoredHead option, FactTableWriteError>> =
        async {
            match! FactTableBlobIo.tryGet<FactTableStoredHead> storage scopeId (headName tableId) with
            | Ok(Some head) -> return Ok(head.Sequence, Some head)
            | Ok None -> return Ok(0L, None)
            | Error e -> return Error e
        }

    let audit
        (scopeId: string)
        (table: FactTableDefinition)
        (run: FactTableRunRecord)
        (eventType: string)
        (outcome: string)
        (commit: FactTableCommit option)
        (reason: string option)
        : Async<unit> =
        let payload: FactTableRunEvent = {
            TableId = table.Id
            RunId = run.RunId
            SchemaVersion = run.SchemaVersion
            Required = (table.Requirement = FactTableRequirement.Required)
            Outcome = outcome
            Commit = commit
            Reason = reason
            StagedRows = run.StagedRows
        }

        EventStore.writeOrRaise events {
            Id = Guid.NewGuid()
            OccurredAt = now ()
            ScopeId = scopeId
            SourceModule = FactEvents.SourceModule
            EventType = eventType
            Payload = FactTableBlobIo.serialize payload
        }

    // The orphan sweep over this writer's layout. A run's staged
    // rows and its kept provenance are read by nothing once its record is
    // terminal (`stagedRows` reads an open run only, and the facts a commit
    // writes carry their provenance), so an ended run keeps neither.
    let orphanLayout: FactTableOrphanSweep.Layout = {
        StagedRoot = sprintf "%srows/" root
        ProvenanceRoots = [ FactTableRunProvenance.Root ]
        RecordName = recordName
        KeepsProvenance = fun _ -> false
    }

    let sweepOrphans (scopeId: string) : Async<FactTableOrphanSweepReport> =
        FactTableOrphanSweep.run storage scopeId orphanLayout Set.empty

    // The end of every run: its terminal record is persisted, so the sweep
    // reclaims its staged rows and provenance, and retries any earlier run's
    // the store refused. The report is the sweep's own: what a refused delete
    // leaves stays listed, and the scope's next run (or a host's
    // `SweepOrphans`) sweeps it again.
    let endRun (scopeId: string) : Async<unit> = async {
        let! _ = sweepOrphans scopeId
        ()
    }

    // The batches a run's record counts (`count` rows), in staging order. A
    // listed batch at or past the count belongs to a call that failed or was
    // refused before it recorded it, and is left to the sweep. The batches
    // read must tile the count exactly; a listed batch that reads as absent is
    // a read that failed.
    let stagedRows (scopeId: string) (runId: string) (count: int) = async {
        let prefix = rowsPrefix runId
        let! names = storage.List(scopeId, prefix)

        let rec load (remaining: (int * string) list) (acc: (int * FactTableRow list) list) = async {
            let next =
                match acc with
                | (offset, rows) :: _ -> offset + rows.Length
                | [] -> 0

            match remaining with
            | [] when next = count -> return Ok(List.rev acc)
            | [] when next > count ->
                return
                    Error(
                        FactTableStorageFailure(
                            sprintf
                                "the staged rows of run %s hold %d row(s) up to its record's count, and its record counts %d: more rows were read than the record counts; abandon the run"
                                runId
                                next
                                count
                        )
                    )
            | (offset, name) :: _ when offset <> next ->
                return
                    Error(
                        FactTableStorageFailure(
                            sprintf
                                "the staged rows of run %s do not follow on at '%s': %d row(s) were staged before it; commit the run again, and if it answers this again, abandon the run"
                                runId
                                name
                                next
                        )
                    )
            | [] ->
                return
                    Error(
                        FactTableStorageFailure(
                            sprintf
                                "the staged rows of run %s end at row %d, and its record counts %d: the batch '%s' was not read; commit the run again"
                                runId
                                next
                                count
                                (batchName runId next)
                        )
                    )
            | (offset, name) :: rest ->
                match! FactTableBlobIo.tryGet<FactTableRow list> storage scopeId name with
                | Ok(Some rows) -> return! load rest ((offset, rows) :: acc)
                | Ok None ->
                    return
                        Error(
                            FactTableStorageFailure(
                                sprintf
                                    "the staged rows '%s' of run %s were listed but could not be read; commit the run again"
                                    name
                                    runId
                            )
                        )
                | Error e -> return Error e
        }

        // Offsets are zero-padded, so name order is staging order; the run's
        // options sit beside its batches and are not rows.
        let recorded =
            names
            |> List.filter (fun n -> n <> optionsName runId)
            |> List.sort
            |> List.map (fun n -> int (n.Substring(prefix.Length, 10)), n)
            |> List.filter (fun (offset, _) -> offset < count)

        return! load recorded []
    }

    // Where a commit holds its table's next sequence, and where a run's
    // fence says which call of it may write the head.
    let intentName (tableId: string) =
        sprintf "%scommitting/%s.json" root tableId

    let fenceName (runId: string) = sprintf "%sfences/%s.json" root runId

    let steps =
        FactTableCommitSteps(
            storage,
            {
                Root = root
                RecordName = recordName
                StagedPrefix = rowsPrefix
                IntentName = intentName
                FenceName = fenceName
            },
            (fun scopeId runId -> FactTableRunRecordIo.tryGet storage scopeId (recordName runId)),
            now,
            events,
            audit,
            (fun scopeId _ -> endRun scopeId)
        )

    // How the shared commit steps read the head. A head covers a run's base
    // when every head write from that base on settled the run of the head it
    // replaced.
    let headSight: FactTableHeadSight<FactTableStoredHead> = {
        RunOf = _.RunId
        SequenceOf = _.Sequence
        Covers =
            fun head baseSequence ->
                match head.SettledFrom with
                | Some from -> from <= baseSequence
                | None -> false
        Restamp =
            fun head -> {
                head with
                    Stamp = TaggedBlob.nonce ()
            }
    }

    let failed (detail: string) = Error(FactTableStorageFailure detail)

    let handUndo =
        "write the table's head back by hand, as 'A commit the fact store refuses' in the fact-table documentation describes"

    // The fact store refuses the facts of a commit whose head has landed.
    let storeRefusal (tableId: string) (runId: string) (sequence: int64) (refusal: string) =
        failed (
            sprintf
                "fact table '%s': the commit of run %s at sequence %d has landed, but the fact store refuses its facts (%s); repair what it names. Every commit to the table is refused until the fact store accepts them, so open no run of the table until then; the next call then finishes the commit. An earlier release cannot finish this commit: it refuses the table's commits, and its commit or abandon of this run ends the run and removes its staged rows, after which only the hand undo clears the table. A host that cannot repair the store may %s"
                tableId
                runId
                sequence
                refusal
                handUndo
        )

    // A landed commit made by a release that derives its facts differently.
    let derivationRefusal (tableId: string) (runId: string) (sequence: int64) (version: int) =
        failed (
            sprintf
                "fact table '%s': the commit of run %s at sequence %d was made by a release that derives facts differently (derivation %d; this release derives %d), and is not settled; nothing was asserted. Finish it from that release, or %s"
                tableId
                runId
                sequence
                version
                FactTableSettlement.DerivationVersion
                handUndo
        )

    // The repair of a blob a landed commit is settled from. The hand undo
    // reads the head it writes back from the commit's index root, so it is
    // no repair of the root itself.
    let rootRepair =
        "restore the index root as the commit wrote it. The hand undo reads the head it writes back from that root, so it cannot be performed without it"

    let inputRepair = sprintf "restore the blob as the commit wrote it, or %s" handUndo

    // What a landed commit is settled from does not match what it keeps.
    let digestRefusal (tableId: string) (runId: string) (sequence: int64) (repair: string) (what: string) =
        failed (
            sprintf
                "fact table '%s': %s, so the commit of run %s at sequence %d is not settled; nothing was asserted: %s"
                tableId
                what
                runId
                sequence
                repair
        )

    // A blob a landed commit is settled from could not be read.
    let absentInput (tableId: string) (runId: string) (sequence: int64) (repair: string) (name: string) =
        failed (
            sprintf
                "fact table '%s': '%s', which the commit of run %s at sequence %d is settled from, could not be read; nothing was asserted: run the commit again. If every retry answers this, the blob is gone: %s"
                tableId
                name
                runId
                sequence
                repair
        )

    // A head of this release whose run reads ended: only a host of an
    // earlier release, or a hand edit, ends a run whose head landed.
    let endedUnderHead (tableId: string) (runId: string) (sequence: int64) (status: FactTableRunStatus) =
        failed (
            sprintf
                "fact table '%s': its head names the commit of run %s at sequence %d, whose record reads %s; a host of an earlier release or a hand edit ended it after the commit landed. Repair, if its facts were not asserted: %s, without the fence step and without the abandon step"
                tableId
                runId
                sequence
                (FactTableRun.statusName status)
                handUndo
        )

    // The periods a commit over `head` builds on: the ranges of its period
    // index the slice and the rows starting at `starts` meet. A head of the
    // release before the index holds every period itself; one an earlier
    // release wrote names a whole-table snapshot instead, read once, which
    // the commit carries into periods.
    let heldOver
        (scopeId: string)
        (table: FactTableDefinition)
        (head: FactTableStoredHead option)
        (slice: TemporalExtent option)
        (starts: DateTime list)
        =
        async {
            match head with
            | None -> return Ok(FactTablePeriodIndex.unindexed [], None)
            | Some h ->
                match FactTableStoredHead.indexOf h, h.Periods with
                | Some index, _ ->
                    let! held =
                        FactTablePeriodIndex.held
                            storage
                            scopeId
                            table.Id
                            (indexPrefix table.Id)
                            index
                            h.Commit.Watermark.ContentDigest
                            slice
                            starts

                    return held |> Result.map (fun held -> held, None)
                | None, Some periods -> return Ok(FactTablePeriodIndex.unindexed periods, None)
                | None, None ->
                    let name = snapshotName table.Id h.Sequence

                    match! FactTableBlobIo.tryGet<FactTableSnapshot> storage scopeId name with
                    | Ok(Some snapshot) ->
                        let periods =
                            FactTablePeriodLayout.chunk h.Sequence periodOf FactTableSnapshot.periodDigest snapshot.Rows
                            |> List.collect (fun (_, _, entries) -> entries)

                        return Ok(FactTablePeriodIndex.unindexed periods, Some snapshot)
                    // A head names its snapshot: a missing one is never read
                    // as an empty table, which would withdraw nothing and drop
                    // every carried row.
                    | Ok None -> return failed (sprintf "the table's current snapshot '%s' is missing" name)
                    | Error e -> return Error e
        }

    // Where the rows of a commit at `sequence` start.
    let startsOf (table: FactTableDefinition) (sequence: int64) (rows: FactTableRow list) =
        (FactTableSnapshot.ofRows table sequence rows).Rows |> List.map _.From

    // What a commit at `next` over `head` writes and asserts, from the
    // periods `held` it builds on: the rows it replaces are read from their
    // chunks (or the carried snapshot), and its facts are drafted under the
    // watermark `watermarkOf` gives for its index's digest.
    let planOver
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (provenance: FactTableRunProvenance)
        (options: FactTableRunOptions)
        (rows: FactTableRow list)
        (head: FactTableStoredHead option)
        (held: FactTableIndexHeld, legacy: FactTableSnapshot option)
        (next: int64)
        (watermarkOf: string -> FactTableWatermark)
        : Async<Result<FactTableCommitPlan, FactTableWriteError>> =
        async {
            let written = FactTableSnapshot.ofRows table next rows

            // The rows the run replaces: the whole table, or the committed
            // rows inside its slice. Only their periods are read.
            let replacing, carried =
                held.Entries |> List.partition (FactTablePeriodLayout.inSlice options.Slice)

            let replacingPeriods = replacing |> List.map (fun e -> e.From, e.To) |> Set.ofList
            let inSlice = periodOf >> replacingPeriods.Contains

            let! replacedRows =
                match legacy with
                | Some snapshot -> async { return Ok(snapshot.Rows |> List.filter inSlice) }
                | None -> FactTablePeriodLayout.read storage scopeId (chunkName table.Id) periodOf replacing

            match replacedRows with
            | Error e -> return Error e
            | Ok replacedRows ->
                // The chunks the commit keeps: the run's rows, and the carried
                // rows of a whole-table snapshot. Every other carried period
                // keeps its chunk.
                let carriedRows, kept =
                    match legacy with
                    | Some snapshot -> snapshot.Rows |> List.filter (inSlice >> not), []
                    | None -> [], carried

                let chunks =
                    FactTablePeriodLayout.chunk
                        next
                        periodOf
                        FactTableSnapshot.periodDigest
                        (carriedRows @ written.Rows)

                let committedPeriods =
                    kept @ (chunks |> List.collect (fun (_, _, entries) -> entries))
                    |> List.sortBy (fun e -> e.From, e.To)

                match FactTablePeriodIndex.build table.Id (indexPrefix table.Id) next held committedPeriods with
                | Error e -> return Error e
                | Ok index ->
                    let replaced =
                        head
                        |> Option.map (fun h -> {
                            TableId = table.Id
                            Sequence = h.Sequence
                            Rows = replacedRows
                        })

                    let watermark = watermarkOf index.Digest
                    let removed = FactTableSnapshot.removedRows replaced written

                    let retired =
                        held.Root
                        |> Option.map (fun (_, root) -> root.Retired)
                        |> Option.defaultValue []

                    return
                        Ok {
                            Written = written
                            Chunks = chunks
                            Index = index
                            Watermark = watermark
                            Change = FactTableSnapshot.changes table.Hierarchy replaced written
                            Drafts = FactTableDerivation.drafts table runId provenance options watermark rows removed
                            Gone =
                                match legacy, head with
                                | Some _, Some h -> snapshotName table.Id h.Sequence :: retired
                                | _ -> (index.Unnamed |> List.map (chunkName table.Id)) @ retired
                        }
        }

    // What the mover of a settled commit at `sequence` over `baseSequence`
    // deletes: what the head no longer names (`gone`), and what every attempt
    // at a sequence the commit passed over wrote. Such an attempt wrote over
    // a head that has since moved, so it can never land. A refused delete
    // leaves bytes nothing reads, and nothing here fails the commit.
    let tidy (scopeId: string) (tableId: string) (gone: string list) (baseSequence: int64) (sequence: int64) = async {
        try
            let! skipped =
                [ baseSequence + 1L .. sequence - 1L ]
                |> List.map (fun skipped -> async {
                    let! chunks = storage.List(scopeId, sprintf "%speriods/%s/%d-" root tableId skipped)
                    let! parts = storage.List(scopeId, sprintf "%s%020d/" (indexPrefix tableId) skipped)
                    return chunks @ parts @ [ FactTablePeriodIndex.rootName (indexPrefix tableId) skipped ]
                })
                |> Async.Sequential

            for name in gone @ List.concat skipped do
                let! _ = storage.Delete(scopeId, name) // best-effort-write: what the head no longer names is read by nothing
                ()
        with _ ->
            ()
    }

    // The provenance a settlement keeps the digest of: none for a computed
    // run, which keeps nothing a settle needs.
    let provenanceDigest (provenance: FactTableRunProvenance) =
        match provenance with
        | ComputedRun -> None
        | imported -> Some(FactTableSettlement.sha256 (Text.Encoding.UTF8.GetBytes(FactTableBlobIo.serialize imported)))

    // Settle the landed commit `head` names, whose head moved before its
    // facts were asserted: its facts asserted, its run recorded `Committed`,
    // and, by the call whose record write moved the run, what the head no
    // longer names deleted and the run's end followed. The committing call
    // hands its plan, its settlement and the record it read (`own`); any other
    // call rebuilds the plan from the settlement the head binds, the run's
    // staged rows and the base the settlement keeps, and asserts it only when
    // its digest is the one the settlement keeps. Every failure before the
    // record moves, a raise included, is an answer: nothing is deleted, no
    // record is written, and the run stays open.
    let settle
        (scope: ResolvedScope)
        (host: FactTableDefinition)
        (head: FactTableStoredHead)
        (own: (FactTableCommitPlan * FactTableSettlement * TaggedBlob.Read<FactTableRunRecord>) option)
        : Async<Result<FactTableCommit, FactTableWriteError>> =
        let scopeId = scope.ScopeId
        let runId = head.RunId
        let sequence = head.Sequence

        // A record found ended: a committed run is completed and answers its
        // commit.
        let answered (record: FactTableRunRecord) = async {
            match record.Status with
            | FactTableRunStatus.Committed c ->
                do! steps.Complete scopeId host record
                return Ok c
            | status -> return endedUnderHead host.Id runId sequence status
        }

        // What could not be read is answered by the record when another call
        // settled the commit meanwhile: its mover, or the sweep, may have
        // removed it.
        let unread (failure: Result<FactTableCommit, FactTableWriteError>) = async {
            match! steps.RecordOver scopeId runId with
            | Ok({
                     Value = Some({
                                      Status = FactTableRunStatus.Committed _
                                  } as record)
                 }) -> return! answered record
            | _ -> return failure
        }

        // The plan, settlement and record read of a call that did not make
        // the commit, or the answer that stops it.
        let rebuild () = async {
            match! steps.RecordOver scopeId runId with
            | Error e -> return Error(Error e)
            | Ok first ->
                match first.Value with
                | Some record when record.Status <> FactTableRunStatus.Open ->
                    let! answer = answered record
                    return Error answer
                | _ ->
                    // A staged input of the commit that could not be read. With
                    // the run's record there, a failure the next call retries.
                    // With the record gone too, the run's record had read
                    // `Committed`: only the sweep removes a run's staged inputs,
                    // only once its record is ended, and a run whose head
                    // landed ends only as `Committed`. Its commit was settled.
                    // The record is recreated as committed, with the receipt
                    // the head carries, and nothing is asserted; this call is
                    // not the mover, so nothing is deleted.
                    let swept (settlement: FactTableSettlement) (name: string) = async {
                        match first.Value with
                        | Some _ -> return! unread (absentInput host.Id runId sequence inputRepair name)
                        | None ->
                            let recreated = {
                                FactTableRun.opened
                                    settlement.Declaration.TableId
                                    runId
                                    settlement.Record.SchemaVersion
                                    settlement.Record.OpenedAt
                                    settlement.Record.BaseSequence
                                    (FactTableRunOptions.toRun settlement.Options) with
                                    Status = FactTableRunStatus.Committed head.Commit
                                    RecordVersion = FactTableRunRecord.CurrentVersion
                                    StagedRows = settlement.Rows
                            }

                            match! steps.MoveRecord scopeId first recreated with
                            | Error e -> return Error e
                            | Ok true ->
                                Diagnostics.Trace.TraceWarning(
                                    sprintf
                                        "fact table '%s': the record of run %s, whose commit at sequence %d the head names, was missing, and the run's staged input '%s' had been swept, as it is only once the run's record reads committed; the record was recreated as committed and no fact was asserted"
                                        host.Id
                                        runId
                                        sequence
                                        name
                                )

                                return Ok head.Commit
                            | Ok false -> return! unread (absentInput host.Id runId sequence inputRepair name)
                    }

                    match FactTableStoredHead.indexOf head with
                    | None ->
                        return
                            Error(
                                digestRefusal host.Id runId sequence inputRepair "the table's head names no index root"
                            )
                    | Some rootName ->
                        match! FactTableBlobIo.tryDownload storage scopeId rootName with
                        | Error e -> return Error(Error e)
                        | Ok None ->
                            let! answer = unread (absentInput host.Id runId sequence rootRepair rootName)
                            return Error answer
                        | Ok(Some bytes) when Some(FactTableSettlement.sha256 bytes) <> head.RootDigest ->
                            return
                                Error(
                                    digestRefusal
                                        host.Id
                                        runId
                                        sequence
                                        rootRepair
                                        (sprintf "the index root '%s' is not the one its head commits to" rootName)
                                )
                        | Ok(Some bytes) ->
                            match FactTableBlobIo.deserialize<FactTableIndexRoot> rootName bytes with
                            | Error e -> return Error(Error e)
                            | Ok root ->
                                match root.Settlement with
                                | None ->
                                    return
                                        Error(
                                            digestRefusal
                                                host.Id
                                                runId
                                                sequence
                                                rootRepair
                                                (sprintf "the index root '%s' keeps no settlement" rootName)
                                        )
                                | Some settlement when
                                    settlement.DerivationVersion <> FactTableSettlement.DerivationVersion
                                    ->
                                    return Error(derivationRefusal host.Id runId sequence settlement.DerivationVersion)
                                | Some settlement ->
                                    // Exactly the batches the commit read.
                                    let rec batches (remaining: int list) acc = async {
                                        match remaining with
                                        | [] -> return Ok(acc |> List.rev |> List.concat)
                                        | offset :: rest ->
                                            let name = batchName runId offset

                                            match! FactTableBlobIo.tryGet<FactTableRow list> storage scopeId name with
                                            | Error e -> return Error(Error e)
                                            | Ok None ->
                                                let! answer = swept settlement name
                                                return Error answer
                                            | Ok(Some rows) -> return! batches rest (rows :: acc)
                                    }

                                    let provenanceName = FactTableRunProvenance.blobName runId

                                    let! provenance = async {
                                        match settlement.Provenance with
                                        | None -> return Ok ComputedRun
                                        | Some digest ->
                                            match!
                                                FactTableBlobIo.tryGet<FactTableRunProvenance>
                                                    storage
                                                    scopeId
                                                    provenanceName
                                            with
                                            | Error e -> return Error(Error e)
                                            | Ok None ->
                                                let! answer = swept settlement provenanceName
                                                return Error answer
                                            | Ok(Some kept) when provenanceDigest kept = Some digest -> return Ok kept
                                            | Ok(Some _) ->
                                                return
                                                    Error(
                                                        digestRefusal
                                                            host.Id
                                                            runId
                                                            sequence
                                                            inputRepair
                                                            (sprintf
                                                                "the run's provenance '%s' is not the one its commit read"
                                                                provenanceName)
                                                    )
                                    }

                                    match! batches settlement.Batches [] with
                                    | Error answer -> return Error answer
                                    | Ok rows when rows.Length <> settlement.Rows ->
                                        return
                                            Error(
                                                digestRefusal
                                                    host.Id
                                                    runId
                                                    sequence
                                                    inputRepair
                                                    (sprintf
                                                        "the run's staged rows hold %d row(s) where its commit read %d"
                                                        rows.Length
                                                        settlement.Rows)
                                            )
                                    | Ok rows ->
                                        match provenance with
                                        | Error answer -> return Error answer
                                        | Ok provenance ->
                                            let table = FactTableSettlement.asTable host settlement.Declaration
                                            let baseHead = settlement.Base |> Option.map _.Head

                                            let! held =
                                                heldOver
                                                    scopeId
                                                    table
                                                    baseHead
                                                    settlement.Options.Slice
                                                    (startsOf table sequence rows)

                                            let! planned = async {
                                                match held with
                                                | Error e -> return Error e
                                                | Ok held ->
                                                    return!
                                                        planOver
                                                            scopeId
                                                            table
                                                            runId
                                                            provenance
                                                            settlement.Options
                                                            rows
                                                            baseHead
                                                            held
                                                            sequence
                                                            (fun _ -> head.Commit.Watermark)
                                            }

                                            match planned with
                                            | Error e ->
                                                let! answer = unread (Error e)
                                                return Error answer
                                            | Ok plan ->
                                                // Diagnostic only: the drafts digest decides.
                                                if plan.Index.Digest <> head.Commit.Watermark.ContentDigest then
                                                    Diagnostics.Trace.TraceWarning(
                                                        sprintf
                                                            "fact table '%s': the period index rebuilt for the commit of run %s at sequence %d differs from the one its head names"
                                                            host.Id
                                                            runId
                                                            sequence
                                                    )

                                                if
                                                    FactTableSettlement.draftsDigest plan.Drafts <> settlement.Drafts
                                                then
                                                    return
                                                        Error(
                                                            digestRefusal
                                                                host.Id
                                                                runId
                                                                sequence
                                                                inputRepair
                                                                "the facts rebuilt for the commit do not match the digest its settlement keeps"
                                                        )
                                                else
                                                    // The inputs were read while the record
                                                    // stood as first read: no sweep of the run
                                                    // had started.
                                                    match! steps.RecordOver scopeId runId with
                                                    | Error e -> return Error(Error e)
                                                    | Ok second when
                                                        second.Over = first.Over
                                                        && second.Value.IsSome = first.Value.IsSome
                                                        ->
                                                        return Ok(plan, settlement, second)
                                                    | Ok({ Value = Some record }) when
                                                        record.Status <> FactTableRunStatus.Open
                                                        ->
                                                        let! answer = answered record
                                                        return Error answer
                                                    | Ok _ ->
                                                        return
                                                            Error(
                                                                failed (
                                                                    sprintf
                                                                        "fact table '%s': the record of run %s moved while its commit at sequence %d was settled, as it does while rows are staged into the run; run the commit again once the run's staging has stopped"
                                                                        host.Id
                                                                        runId
                                                                        sequence
                                                                )
                                                            )
        }

        // Assert, then move the record to `Committed` over the record read.
        let assertAndRecord (plan: FactTableCommitPlan, settlement: FactTableSettlement, read) = async {
            match! facts.AssertBatch(scope, plan.Drafts) with
            | Error(StorageFault _ as e) ->
                return
                    Error(
                        failed (
                            sprintf
                                "fact table '%s': the facts of the commit of run %s at sequence %d could not be written (%s); the commit has landed: run the commit again, and the next call finishes it"
                                host.Id
                                runId
                                sequence
                                (FactStoreError.describe e)
                        )
                    )
            | Error e -> return Error(storeRefusal host.Id runId sequence (FactStoreError.describe e))
            | Ok receipt ->
                let commit = {
                    head.Commit with
                        FactsWritten = receipt.AssertedCount + receipt.SupersedingCount
                        BatchDigest = receipt.Digest
                }

                // The record as committed: with the options the commit
                // honoured, and the rows it read.
                let committedFrom (record: FactTableRunRecord) = {
                    record with
                        Status = FactTableRunStatus.Committed commit
                        Options = FactTableRunOptions.toRun settlement.Options
                        RecordVersion = FactTableRunRecord.CurrentVersion
                        StagedRows = settlement.Rows
                }

                // A record that is gone, recreated from the settlement.
                let recreated () =
                    FactTableRun.opened
                        settlement.Declaration.TableId
                        runId
                        settlement.Record.SchemaVersion
                        settlement.Record.OpenedAt
                        settlement.Record.BaseSequence
                        (FactTableRunOptions.toRun settlement.Options)

                let rec move (read: TaggedBlob.Read<FactTableRunRecord>) (remaining: int) = async {
                    match read.Value with
                    | Some record when record.Status <> FactTableRunStatus.Open -> return Ok(record, None)
                    | value ->
                        let next = committedFrom (defaultArg value (recreated ()))

                        match! steps.MoveRecord scopeId read next with
                        | Error e -> return Error e
                        | Ok true ->
                            match value with
                            | Some record when record.StagedRows > settlement.Rows ->
                                Diagnostics.Trace.TraceWarning(
                                    sprintf
                                        "fact table '%s': run %s had staged %d row(s) when its commit at sequence %d was recorded, and the commit holds the %d it read; the rows staged after the commit read the run's record are not part of it"
                                        host.Id
                                        runId
                                        record.StagedRows
                                        sequence
                                        settlement.Rows
                                )
                            | _ -> ()

                            return Ok(next, Some commit)
                        | Ok false when remaining > 1 ->
                            match! steps.RecordOver scopeId runId with
                            | Error e -> return Error e
                            | Ok again -> return! move again (remaining - 1)
                        | Ok false -> return failed (sprintf "the record of run %s kept moving" runId)
                }

                match! move read TaggedBlob.Attempts with
                | Error e -> return Error(Error e)
                | Ok(record, moved) -> return Ok(plan, settlement, record, moved)
        }

        async {
            let! outcome = async {
                try
                    let! planned = async {
                        match own with
                        | Some own -> return Ok own
                        | None -> return! rebuild ()
                    }

                    match planned with
                    | Error answer -> return Error answer
                    | Ok planned -> return! assertAndRecord planned
                with ex ->
                    return
                        Error(
                            failed (
                                sprintf
                                    "fact table '%s': the settle of the commit of run %s at sequence %d failed (%s); nothing was deleted: run the commit again"
                                    host.Id
                                    runId
                                    sequence
                                    ex.Message
                            )
                        )
            }

            match outcome with
            | Error answer -> return answer
            // This call's write moved the record: it is the mover.
            | Ok(plan, settlement, record, Some commit) ->
                do! tidy scopeId host.Id plan.Gone settlement.Record.BaseSequence sequence
                let! failure = steps.Ended scopeId host record None
                steps.RaiseKept failure
                return Ok commit
            | Ok(_, _, record, None) -> return! answered record
        }

    // A head an earlier release wrote names this run, whose record reads
    // open: that release asserted the run's facts before it swapped the head,
    // and its record write failed after. The record is written `Committed`
    // from the head's commit, which holds the commit's receipt.
    let settleEarlier (scope: ResolvedScope) (host: FactTableDefinition) (head: FactTableStoredHead) = async {
        let scopeId = scope.ScopeId

        match! steps.RecordOver scopeId head.RunId with
        | Error e -> return Error e
        | Ok read ->
            match read.Value with
            | None -> return failed (sprintf "the record of run %s could not be read; run the commit again" head.RunId)
            | Some record ->
                match FactTableRun.tryOpen record with
                | Error _ ->
                    match record.Status with
                    | FactTableRunStatus.Committed c ->
                        do! steps.Complete scopeId host record
                        return Ok c
                    | _ -> return Error(FactTableRunUnknown head.RunId)
                | Ok opened ->
                    match! optionsOf scopeId record with
                    | Error e -> return Error e
                    | Ok options ->
                        let committed = {
                            FactTableRun.commit head.Commit opened with
                                Options = FactTableRunOptions.toRun options
                                RecordVersion = FactTableRunRecord.CurrentVersion
                        }

                        match! steps.MoveRecord scopeId read committed with
                        | Error e -> return Error e
                        | Ok true ->
                            let! failure = steps.Ended scopeId host committed None
                            steps.RaiseKept failure
                            return Ok head.Commit
                        | Ok false ->
                            return
                                failed (
                                    sprintf
                                        "the record of run %s moved while its commit was recorded; run the commit again"
                                        head.RunId
                                )
    }

    // Settle the landed commit a head names, of whichever release.
    let settleHead (scope: ResolvedScope) (host: FactTableDefinition) (head: FactTableStoredHead) =
        match head.RootDigest with
        | Some _ -> settle scope host head None
        | None -> settleEarlier scope host head

    // End a run that has not committed, once it is proved that no call of it
    // can move the head; a head that names the run settles it. A run of a
    // table this host does not declare (`table` is `None`) ends under the same
    // proof, and a head that names it is refused: only a host that declares
    // the table settles its commit.
    let endWithProof
        (scope: ResolvedScope)
        (tableId: string)
        (table: FactTableDefinition option)
        (runId: string)
        (status: string)
        (reason: string)
        =
        steps.EndWithProof scope.ScopeId table runId status reason (headName tableId) headSight (fun head ->
            match table with
            | Some table -> settleHead scope table head
            | None -> async { return FactTableUnsettledHead.undeclaredHere tableId head.RunId head.Sequence })

    // Refuse a run at its commit, once it is proved never to land: a run that
    // has committed answers its commit, and one whose end cannot be proved is
    // left open and answers the refusal.
    let reject
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        (run: OpenFactTableRun)
        (error: FactTableWriteError)
        =
        async {
            match!
                endWithProof
                    scope
                    table.Id
                    (Some table)
                    run.Record.RunId
                    "Rejected"
                    (FactTableWriteError.describe error)
            with
            | Error e -> return Error e
            | Ok(FactTableRunEnd.Committed commit) -> return Ok commit
            | Ok _ -> return Error error
        }

    // The run of a head written under conditional writes must read
    // `Committed` before anything is built over the head: a head this host
    // cannot settle (it sees the store without conditional writes) is refused.
    let settledHere (scopeId: string) (tableId: string) (head: FactTableStoredHead option) = async {
        match head with
        | Some h when h.RootDigest.IsSome ->
            match! FactTableRunRecordIo.tryGet storage scopeId (recordName h.RunId) with
            | Error e -> return Error e
            | Ok(Some({
                          Status = FactTableRunStatus.Committed _
                      })) -> return Ok()
            | Ok _ -> return FactTableUnsettledHead.unsettledHere tableId h.RunId h.Sequence
        | _ -> return Ok()
    }

    // The base a commit over `head` replaces, its commit settled first: a
    // head of this release whose run does not read `Committed` is settled
    // here, so no head moves past a commit that is not settled. A head an
    // earlier release wrote, or one written without conditional writes, was
    // settled before it moved.
    let settledBase (scope: ResolvedScope) (table: FactTableDefinition) (head: FactTableStoredHead option) = async {
        let baseOf (h: FactTableStoredHead) (c: FactTableCommit) =
            Some {
                Head = h
                FactsWritten = c.FactsWritten
                BatchDigest = c.BatchDigest
            }

        match head with
        | None -> return Ok None
        | Some h when h.RootDigest.IsNone -> return Ok(baseOf h h.Commit)
        | Some h ->
            match! FactTableRunRecordIo.tryGet storage scope.ScopeId (recordName h.RunId) with
            | Error e -> return Error e
            | Ok(Some({
                          Status = FactTableRunStatus.Committed c
                      })) -> return Ok(baseOf h c)
            | Ok(Some({
                          Status = FactTableRunStatus.Rejected _ | FactTableRunStatus.Abandoned _
                      } as ended)) -> return endedUnderHead table.Id h.RunId h.Sequence ended.Status
            | Ok _ ->
                match! settle scope table h None with
                | Error e -> return Error e
                | Ok c -> return Ok(baseOf h c)
    }

    // The run's staged rows, its provenance and its options, as a commit
    // reads them.
    let inputsOf (scopeId: string) (run: FactTableRunRecord) = async {
        match! stagedRows scopeId run.RunId run.StagedRows with
        | Error e -> return Error e
        | Ok batches ->
            match! FactTableRunProvenance.read storage scopeId (FactTableRunProvenance.blobName run.RunId) with
            | Error e -> return Error e
            | Ok provenance ->
                match! optionsOf scopeId run with
                | Error e -> return Error e
                | Ok options -> return Ok(batches, provenance, options)
    }

    // The refusal of a run whose committed rows its slice would split, or
    // none, answered from the index.
    let splitBy (options: FactTableRunOptions) (held: FactTableIndexHeld) =
        match held.Entries |> List.filter (FactTablePeriodLayout.splits options.Slice) with
        | first :: _ as split ->
            sprintf
                "the slice splits %d committed row(s) in %d period(s), the first %s; a slice must contain each committed row it overlaps"
                (split |> List.sumBy _.Rows)
                split.Length
                (FactTablePeriodLayout.periodText first)
            |> Some
        | [] -> None

    let factsRefused (e: FactStoreError) =
        Error(FactTableStorageFailure(sprintf "the fact store refused the run's facts: %s" (FactStoreError.describe e)))

    interface IFactTableWriter with

        member _.OpenRun(scope: ResolvedScope, tableId, ?provenance, ?options) = async {
            let scopeId = scope.ScopeId

            match declared tableId with
            | Error e -> return Error e
            | Ok table ->
                match FactTableRunOptions.normalise (defaultArg options FactTableRunOptions.none) with
                | Error reason -> return Error(FactTableRunOptionsRefused(table.Id, reason))
                | Ok options ->
                    let runId = Guid.NewGuid().ToString("N")
                    let openedAt = now ()

                    // The claim first: one open run per table and
                    // scope, and the base sequence is read once it is held.
                    match!
                        FactTableRunClaim.acquire
                            storage
                            scopeId
                            (claimName table.Id)
                            table
                            openedAt
                            (fun id -> FactTableRunRecordIo.tryGet storage scopeId (recordName id))
                            runId
                    with
                    | Error e -> return Error e
                    | Ok() ->
                        let! opened = async {
                            match! currentSequence scopeId tableId with
                            | Error e -> return Error e
                            | Ok(sequence, _) ->
                                // The run's options ride its record.
                                let run =
                                    FactTableRun.opened
                                        table.Id
                                        runId
                                        table.SchemaVersion
                                        openedAt
                                        sequence
                                        (FactTableRunOptions.toRun options)

                                // The provenance first: a run whose record
                                // exists is a run, so it is never visible
                                // without what it was opened with. The
                                // options are also kept beside the staged
                                // rows, where a replica of an earlier release
                                // (one that reads no options from the record)
                                // looks for them when it commits the run
                                // during a rolling upgrade. No options,
                                // nothing kept.
                                match!
                                    FactTableRunProvenance.keep
                                        storage
                                        scopeId
                                        (FactTableRunProvenance.blobName run.RunId)
                                        (defaultArg provenance ComputedRun)
                                with
                                | Error e -> return Error e
                                | Ok() ->
                                    let! kept =
                                        if FactTableRunOptions.isNone options then
                                            async { return Ok() }
                                        else
                                            FactTableBlobIo.put storage scopeId (optionsName run.RunId) options

                                    match kept with
                                    | Error e -> return Error e
                                    | Ok() ->
                                        match! putRecord scopeId run with
                                        | Error e -> return Error e
                                        | Ok() -> return Ok run
                        }

                        match opened with
                        | Ok run -> return Ok run
                        | Error e ->
                            do! FactTableRunClaim.release storage scopeId (claimName table.Id) runId
                            return Error e
        }

        member _.WriteRows(scope: ResolvedScope, runId, rows) = async {
            let scopeId = scope.ScopeId

            let closed (record: FactTableRunRecord) =
                Error(
                    FactTableWriteError.ofTransition {
                        FactTableRunTransitionError.RunId = runId
                        Status = FactTableRun.statusName record.Status
                    }
                )

            // Whether batch `offset` holds these rows, byte for byte: this
            // call's own earlier attempt, or an equal call's.
            let holds (offset: int) = async {
                match! FactTableBlobIo.tryDownload storage scopeId (batchName runId offset) with
                | Error e -> return Error e
                | Ok stored ->
                    let bytes = Text.Encoding.UTF8.GetBytes(FactTableBlobIo.serialize rows)
                    return Ok(stored = Some bytes)
            }

            // The record moved past this call's batch at `offset`, over the
            // record as read: a record that moved is read again, and one that
            // has ended, or already counts the batch, answers as it reads.
            let rec record (read: TaggedBlob.Read<FactTableRunRecord>) (offset: int) (remaining: int) = async {
                match read.Value with
                | None -> return Error(FactTableRunUnknown runId)
                | Some current ->
                    match FactTableRun.tryOpen current with
                    | Error _ -> return closed current
                    | Ok _ when current.StagedRows > offset -> return Ok current
                    | Ok opened ->
                        let staged = FactTableRun.stage rows.Length opened

                        match! steps.MoveRecord scopeId read staged with
                        | Error e -> return Error e
                        | Ok true -> return Ok staged
                        | Ok false when remaining > 1 ->
                            match! steps.RecordOver scopeId runId with
                            | Error e -> return Error e
                            | Ok again -> return! record again offset (remaining - 1)
                        | Ok false ->
                            return failed (sprintf "the record of run %s kept moving; stage the rows again" runId)
            }

            // The batch at the record's count, written only where none is.
            let rec stage (remaining: int) = async {
                match! steps.RecordOver scopeId runId with
                | Error e -> return Error e
                | Ok read ->
                    match read.Value with
                    | None -> return Error(FactTableRunUnknown runId)
                    | Some current ->
                        match FactTableRun.tryOpen current with
                        | Error _ -> return closed current
                        | Ok _ when List.isEmpty rows -> return Ok current
                        | Ok _ ->
                            let offset = current.StagedRows

                            match! TaggedBlob.put storage scopeId (batchName runId offset) rows (Some IfAbsent) with
                            | Error e -> return Error e
                            | Ok(TaggedBlob.Landed _) -> return! record read offset TaggedBlob.Attempts
                            | Ok TaggedBlob.Moved ->
                                match! holds offset with
                                | Error e -> return Error e
                                | Ok same ->
                                    match! steps.RecordOver scopeId runId with
                                    | Error e -> return Error e
                                    | Ok again when same -> return! record again offset TaggedBlob.Attempts
                                    | Ok again ->
                                        match again.Value with
                                        | None -> return Error(FactTableRunUnknown runId)
                                        | Some r when (FactTableRun.tryOpen r |> Result.isError) -> return closed r
                                        | Some r when r.StagedRows > offset && remaining > 1 ->
                                            return! stage (remaining - 1)
                                        | Some _ ->
                                            return
                                                failed (
                                                    sprintf
                                                        "batch %d of run %s was written by another call of WriteRows, still in flight or failed before it recorded it; stage the rows again. If every attempt answers this, a failed call left it: abandon the run, or, with every writer of the table stopped, delete '%s'"
                                                        offset
                                                        runId
                                                        (batchName runId offset)
                                                )
            }

            return! stage TaggedBlob.Attempts
        }

        member _.Commit(scope: ResolvedScope, runId) = async {
            let scopeId = scope.ScopeId

            // Read with its etag: the record write that settles the commit is
            // made over this read.
            match! steps.RecordOver scopeId runId with
            | Error e -> return Error e
            | Ok({ Value = None }) -> return Error(FactTableRunUnknown runId)
            | Ok({ Value = Some run } as known) ->
                match FactTableRun.tryOpen run, declared run.TableId with
                // Ended: completed, and a committed run answers its commit.
                | Error refused, Ok table ->
                    do! steps.Complete scopeId table run

                    match run.Status with
                    | FactTableRunStatus.Committed c -> return Ok c
                    | _ -> return Error(FactTableWriteError.ofTransition refused)
                | Error refused, Error _ -> return Error(FactTableWriteError.ofTransition refused)
                | Ok _, Error e -> return Error e
                | Ok opened, Ok table ->
                    let name = headName table.Id

                    match ConditionalBlobStorage.tryOf storage with
                    | None ->
                        // Without conditional writes: the base-sequence check,
                        // the facts, then the head, as before them.
                        match! currentSequence scopeId table.Id with
                        | Error e -> return Error e
                        | Ok(sequence, head) ->
                            match! settledHere scopeId table.Id head with
                            | Error e -> return Error e
                            | Ok() when sequence <> run.BaseSequence ->
                                return!
                                    reject
                                        scope
                                        table
                                        opened
                                        (FactTableCommitConflict(runId, run.BaseSequence, sequence))
                            | Ok() ->
                                match! inputsOf scopeId run with
                                | Error e -> return Error e
                                | Ok(batches, provenance, options) ->
                                    let rows = batches |> List.collect snd

                                    let defects =
                                        FactTableValidation.defects table (hierarchyOf table) (List.indexed rows)
                                        @ FactTableValidation.outsideSlice table options.Slice (List.indexed rows)
                                        |> List.sortBy _.Position

                                    match defects with
                                    | _ :: _ as defects ->
                                        return! reject scope table opened (FactTableRowsRejected(runId, defects))
                                    | [] ->
                                        let next = sequence + 1L

                                        match! heldOver scopeId table head options.Slice (startsOf table next rows) with
                                        | Error e -> return Error e
                                        | Ok held ->
                                            match splitBy options (fst held) with
                                            | Some reason ->
                                                return!
                                                    reject
                                                        scope
                                                        table
                                                        opened
                                                        (FactTableRunOptionsRefused(table.Id, reason))
                                            | None ->
                                                let committedAt = now ()

                                                let! planned =
                                                    planOver
                                                        scopeId
                                                        table
                                                        runId
                                                        provenance
                                                        options
                                                        rows
                                                        head
                                                        held
                                                        next
                                                        (fun digest -> {
                                                            TableId = table.Id
                                                            Sequence = next
                                                            CommittedAt = committedAt
                                                            ContentDigest = digest
                                                        })

                                                match planned with
                                                | Error e -> return Error e
                                                | Ok plan ->
                                                    // A chunk or index blob this commit wrote is
                                                    // read by nothing once the commit has failed,
                                                    // and neither is one the head no longer names.
                                                    let discard (names: string list) = async {
                                                        for name in names do
                                                            let! _ = storage.Delete(scopeId, name) // best-effort-write: an unnamed blob is read by nothing; the head still names the table's index
                                                            ()
                                                    }

                                                    match! facts.AssertBatch(scope, plan.Drafts) with
                                                    | Error e -> return factsRefused e
                                                    | Ok receipt ->
                                                        let commit: FactTableCommit = {
                                                            Watermark = plan.Watermark
                                                            RowCount = rows.Length
                                                            FactsWritten =
                                                                receipt.AssertedCount + receipt.SupersedingCount
                                                            Change = plan.Change
                                                            BatchDigest = receipt.Digest
                                                        }

                                                        // Committed with the options the commit
                                                        // honoured: a run an earlier release opened
                                                        // kept them beside its rows, and every reader
                                                        // of the record reads them from it.
                                                        let committed = {
                                                            FactTableRun.commit commit opened with
                                                                Options = FactTableRunOptions.toRun options
                                                                RecordVersion = FactTableRunRecord.CurrentVersion
                                                        }

                                                        let newHead: FactTableStoredHead = {
                                                            Sequence = next
                                                            RunId = runId
                                                            Commit = commit
                                                            Periods = None
                                                            Index = Some plan.Index.RootName
                                                            IndexRoot = None
                                                            Stamp = null
                                                            SettledFrom = None
                                                            RootDigest = None
                                                        }

                                                        let rec writeChunks remaining = async {
                                                            match remaining with
                                                            | [] -> return Ok()
                                                            | (chunk, chunkRows: FactTableSnapshotRow list, _) :: rest ->
                                                                match!
                                                                    FactTableBlobIo.put
                                                                        storage
                                                                        scopeId
                                                                        (chunkName table.Id chunk)
                                                                        chunkRows
                                                                with
                                                                | Error e -> return Error e
                                                                | Ok() -> return! writeChunks rest
                                                        }

                                                        let wrote =
                                                            (plan.Chunks
                                                             |> List.map (fun (chunk, _, _) -> chunkName table.Id chunk))
                                                            @ FactTablePeriodIndex.written plan.Index

                                                        // The swap: the table's current run moves here,
                                                        // its index with it, in one write.
                                                        let! swapped = async {
                                                            match! writeChunks plan.Chunks with
                                                            | Error e -> return Error e
                                                            | Ok() ->
                                                                match!
                                                                    FactTablePeriodIndex.write
                                                                        storage
                                                                        scopeId
                                                                        plan.Index
                                                                with
                                                                | Error e -> return Error e
                                                                | Ok() ->
                                                                    return!
                                                                        FactTableBlobIo.put storage scopeId name newHead
                                                        }

                                                        match swapped with
                                                        | Error e ->
                                                            do! discard wrote
                                                            return Error e
                                                        | Ok() ->
                                                            match! putRecord scopeId committed with
                                                            | Error e -> return Error e
                                                            | Ok() ->
                                                                // What the head no longer names is read by
                                                                // nothing. A refused delete leaves bytes
                                                                // nothing reads; the commit stands.
                                                                do! discard plan.Gone
                                                                do! endRun scopeId

                                                                do!
                                                                    audit
                                                                        scopeId
                                                                        table
                                                                        committed
                                                                        FactTableEvents.RunCommittedType
                                                                        "Committed"
                                                                        (Some commit)
                                                                        None

                                                                return Ok commit
                    | Some _ ->
                        let call = TaggedBlob.nonce ()

                        // Read again, not taken from the open: this read is
                        // what detects a concurrent writer, and what the head
                        // write is made over. A table that had a head when the
                        // run opened and reads as having none proves nothing:
                        // it is read once more.
                        let! based = async {
                            match! TaggedBlob.tryGet<FactTableStoredHead> storage scopeId name with
                            | Ok({ Value = None }) when run.BaseSequence > 0L ->
                                return! TaggedBlob.tryGet<FactTableStoredHead> storage scopeId name
                            | read -> return read
                        }

                        match based with
                        | Error e -> return Error e
                        | Ok based ->
                            let head = based.Value
                            let sequence = head |> Option.map _.Sequence |> Option.defaultValue 0L

                            match head with
                            // The head is this run's: a call of it landed and
                            // stopped before the commit was settled.
                            | Some h when h.RunId = runId -> return! settleHead scope table h
                            // A head read before the run's base was read wrong,
                            // or removed by a host: it proves nothing.
                            | _ when sequence < run.BaseSequence ->
                                return
                                    failed (
                                        sprintf
                                            "the head of table '%s' reads at commit %d, before run %s's base %d: the read failed, or the head was removed; nothing was changed: run the commit again"
                                            table.Id
                                            sequence
                                            runId
                                            run.BaseSequence
                                    )
                            | _ when sequence <> run.BaseSequence ->
                                return!
                                    reject
                                        scope
                                        table
                                        opened
                                        (FactTableCommitConflict(runId, run.BaseSequence, sequence))
                            | _ ->
                                match! settledBase scope table head with
                                | Error e -> return Error e
                                | Ok replacedBase ->
                                    match! inputsOf scopeId run with
                                    | Error e -> return Error e
                                    | Ok(batches, provenance, options) ->
                                        let rows = batches |> List.collect snd

                                        let defects =
                                            FactTableValidation.defects table (hierarchyOf table) (List.indexed rows)
                                            @ FactTableValidation.outsideSlice table options.Slice (List.indexed rows)
                                            |> List.sortBy _.Position

                                        match defects with
                                        | _ :: _ as defects ->
                                            return! reject scope table opened (FactTableRowsRejected(runId, defects))
                                        | [] ->
                                            match!
                                                heldOver
                                                    scopeId
                                                    table
                                                    head
                                                    options.Slice
                                                    (startsOf table (sequence + 1L) rows)
                                            with
                                            | Error e -> return Error e
                                            | Ok held ->
                                                match splitBy options (fst held) with
                                                | Some reason ->
                                                    return!
                                                        reject
                                                            scope
                                                            table
                                                            opened
                                                            (FactTableRunOptionsRefused(table.Id, reason))
                                                | None ->
                                                    let committedAt = now ()

                                                    let planAt (next: int64) =
                                                        planOver
                                                            scopeId
                                                            table
                                                            runId
                                                            provenance
                                                            options
                                                            rows
                                                            head
                                                            held
                                                            next
                                                            (fun digest -> {
                                                                TableId = table.Id
                                                                Sequence = next
                                                                CommittedAt = committedAt
                                                                ContentDigest = digest
                                                            })

                                                    // Drafted over the sequence after the head,
                                                    // and refused before anything is taken when
                                                    // the fact store would refuse them whatever
                                                    // it holds.
                                                    match! planAt (sequence + 1L) with
                                                    | Error e -> return Error e
                                                    | Ok provisional ->
                                                        match
                                                            FactWrite.prepare WriteShape.BatchAssert provisional.Drafts
                                                        with
                                                        | Error e -> return factsRefused e
                                                        | Ok _ ->
                                                            match! steps.Intend scopeId table runId sequence None with
                                                            | Error(FactTableCommitConflict _ as conflict) ->
                                                                return! reject scope table opened conflict
                                                            | Error e -> return Error e
                                                            | Ok(next, holding, missed, _) ->
                                                                // Drafted again where the intent took a
                                                                // later sequence, and refused again before
                                                                // anything is written under it.
                                                                let! planned = async {
                                                                    if next = provisional.Watermark.Sequence then
                                                                        return Ok provisional
                                                                    else
                                                                        match! planAt next with
                                                                        | Error e -> return Error e
                                                                        | Ok plan ->
                                                                            match
                                                                                FactWrite.prepare
                                                                                    WriteShape.BatchAssert
                                                                                    plan.Drafts
                                                                            with
                                                                            | Error e -> return factsRefused e
                                                                            | Ok _ -> return Ok plan
                                                                }

                                                                match planned with
                                                                | Error e ->
                                                                    do!
                                                                        steps.Burn
                                                                            scopeId
                                                                            table
                                                                            runId
                                                                            next
                                                                            missed
                                                                            holding

                                                                    return Error e
                                                                | Ok plan ->
                                                                    match! steps.HoldFence scopeId runId call next with
                                                                    // Nothing is written under the sequence, and
                                                                    // no head write was issued: it is burned.
                                                                    | FactTableFenceHold.NotHeld why ->
                                                                        do!
                                                                            steps.Burn
                                                                                scopeId
                                                                                table
                                                                                runId
                                                                                next
                                                                                missed
                                                                                holding

                                                                        return
                                                                            failed (
                                                                                sprintf
                                                                                    "the commit of run %s could not hold the run's fence (%s); nothing was written: run the commit again"
                                                                                    runId
                                                                                    why
                                                                            )
                                                                    | FactTableFenceHold.Ended(status, reason) ->
                                                                        do!
                                                                            steps.Burn
                                                                                scopeId
                                                                                table
                                                                                runId
                                                                                next
                                                                                missed
                                                                                holding

                                                                        let! _ =
                                                                            endWithProof
                                                                                scope
                                                                                table.Id
                                                                                (Some table)
                                                                                runId
                                                                                status
                                                                                reason

                                                                        return
                                                                            Error(
                                                                                FactTableWriteError.ofTransition {
                                                                                    FactTableRunTransitionError.RunId =
                                                                                        runId
                                                                                    Status = status
                                                                                }
                                                                            )
                                                                    | FactTableFenceHold.Holding fenced ->
                                                                        let settlement: FactTableSettlement = {
                                                                            DerivationVersion =
                                                                                FactTableSettlement.DerivationVersion
                                                                            Drafts =
                                                                                FactTableSettlement.draftsDigest
                                                                                    plan.Drafts
                                                                            Declaration =
                                                                                FactTableSettlement.declare table
                                                                            Options = options
                                                                            Provenance = provenanceDigest provenance
                                                                            Batches = batches |> List.map fst
                                                                            Rows = rows.Length
                                                                            Record = {
                                                                                OpenedAt = run.OpenedAt
                                                                                BaseSequence = run.BaseSequence
                                                                                SchemaVersion = run.SchemaVersion
                                                                                RecordVersion = run.RecordVersion
                                                                            }
                                                                            Base = replacedBase
                                                                        }

                                                                        // The root carries the settlement, and the
                                                                        // head binds the root's bytes.
                                                                        let rootBytes =
                                                                            Text.Encoding.UTF8.GetBytes(
                                                                                FactTableBlobIo.serialize {
                                                                                    plan.Index.Root with
                                                                                        Settlement = Some settlement
                                                                                }
                                                                            )

                                                                        // Every head write over this one settled the
                                                                        // head it replaced, from the sequence the head
                                                                        // it replaces says, or from here.
                                                                        let settledFrom =
                                                                            match head with
                                                                            | None -> Some run.BaseSequence
                                                                            | Some h ->
                                                                                match h.SettledFrom with
                                                                                | Some from -> Some from
                                                                                | None -> Some h.Sequence

                                                                        // Written before the facts are asserted:
                                                                        // the receipt is the run record's, once
                                                                        // the commit is settled.
                                                                        let landed: FactTableStoredHead = {
                                                                            Sequence = next
                                                                            RunId = runId
                                                                            Commit = {
                                                                                Watermark = plan.Watermark
                                                                                RowCount = rows.Length
                                                                                FactsWritten = 0
                                                                                Change = plan.Change
                                                                                BatchDigest = ""
                                                                            }
                                                                            Periods = None
                                                                            Index = None
                                                                            IndexRoot = Some plan.Index.RootName
                                                                            Stamp = TaggedBlob.nonce ()
                                                                            SettledFrom = settledFrom
                                                                            RootDigest =
                                                                                Some(
                                                                                    FactTableSettlement.sha256 rootBytes
                                                                                )
                                                                        }

                                                                        // What this attempt writes under its
                                                                        // sequence: deleted only once it is proved
                                                                        // never to land.
                                                                        let wrote =
                                                                            (plan.Chunks
                                                                             |> List.map (fun (chunk, _, _) ->
                                                                                 chunkName table.Id chunk))
                                                                            @ FactTablePeriodIndex.written plan.Index

                                                                        let dead () = async {
                                                                            try
                                                                                for blob in wrote do
                                                                                    let! _ =
                                                                                        storage.Delete(scopeId, blob) // best-effort-write: a blob of an attempt that never lands is read by nothing

                                                                                    ()

                                                                                do!
                                                                                    steps.Burn
                                                                                        scopeId
                                                                                        table
                                                                                        runId
                                                                                        next
                                                                                        missed
                                                                                        holding
                                                                            with _ ->
                                                                                ()
                                                                        }

                                                                        let settleLanding () =
                                                                            settle
                                                                                scope
                                                                                table
                                                                                landed
                                                                                (Some(plan, settlement, known))

                                                                        let attempt
                                                                            : FactTableHeadAttempt<FactTableStoredHead> = {
                                                                            ScopeId = scopeId
                                                                            TableId = table.Id
                                                                            HeadName = name
                                                                            Sight = headSight
                                                                            RunId = runId
                                                                            BaseSequence = run.BaseSequence
                                                                            Sequence = next
                                                                            HeadOver = based.Over
                                                                            Call = call
                                                                            Landed = settleLanding
                                                                            LandedOther = settleHead scope table
                                                                            Dead = dead
                                                                            Refuse = reject scope table opened
                                                                        }

                                                                        let rec issue
                                                                            (count: int)
                                                                            (fence: ETagCondition option)
                                                                            =
                                                                            async {
                                                                                let! swapped = async {
                                                                                    try
                                                                                        return!
                                                                                            TaggedBlob.put
                                                                                                storage
                                                                                                scopeId
                                                                                                name
                                                                                                {
                                                                                                    landed with
                                                                                                        Stamp =
                                                                                                            TaggedBlob
                                                                                                                .nonce ()
                                                                                                }
                                                                                                based.Over
                                                                                    with ex ->
                                                                                        return
                                                                                            Error(
                                                                                                FactTableStorageFailure
                                                                                                    ex.Message
                                                                                            )
                                                                                }

                                                                                match swapped with
                                                                                | Ok(TaggedBlob.Landed _) ->
                                                                                    return! settleLanding ()
                                                                                | _ ->
                                                                                    return!
                                                                                        steps.Classify
                                                                                            attempt
                                                                                            issue
                                                                                            count
                                                                                            fence
                                                                            }

                                                                        let rec writeAll
                                                                            (remaining: (string * byte[]) list)
                                                                            =
                                                                            async {
                                                                                match remaining with
                                                                                | [] -> return Ok()
                                                                                | (blob, bytes) :: rest ->
                                                                                    match!
                                                                                        storage.Upload(
                                                                                            scopeId,
                                                                                            blob,
                                                                                            bytes
                                                                                        )
                                                                                    with
                                                                                    | Error e ->
                                                                                        return
                                                                                            failed (
                                                                                                sprintf
                                                                                                    "write of '%s' failed: %s"
                                                                                                    blob
                                                                                                    e
                                                                                            )
                                                                                    | Ok _ -> return! writeAll rest
                                                                            }

                                                                        let encoded (value: 'T) =
                                                                            Text.Encoding.UTF8.GetBytes(
                                                                                FactTableBlobIo.serialize value
                                                                            )

                                                                        // The chunks, the index's parts, then its
                                                                        // root: what the head write names.
                                                                        let writes = [
                                                                            for chunk, chunkRows, _ in plan.Chunks do
                                                                                chunkName table.Id chunk,
                                                                                encoded chunkRows
                                                                            for part, value in plan.Index.Parts do
                                                                                part, encoded value
                                                                            plan.Index.RootName, rootBytes
                                                                        ]

                                                                        // Over a head an earlier release wrote
                                                                        // whole, that release may have left its
                                                                        // snapshot at this sequence when its own
                                                                        // head write failed. A head that names
                                                                        // neither an index nor periods is read
                                                                        // from that snapshot, so none is left
                                                                        // under the head this one writes.
                                                                        let cleared = async {
                                                                            match snd held with
                                                                            | None -> return Ok()
                                                                            | Some _ ->
                                                                                let blob = snapshotName table.Id next

                                                                                match!
                                                                                    storage.Delete(scopeId, blob)
                                                                                with
                                                                                | Ok() -> return Ok()
                                                                                | Error e ->
                                                                                    return
                                                                                        failed (
                                                                                            sprintf
                                                                                                "delete of '%s' failed: %s"
                                                                                                blob
                                                                                                e
                                                                                        )
                                                                        }

                                                                        let! uploaded = async {
                                                                            try
                                                                                match! cleared with
                                                                                | Error e -> return Error e
                                                                                | Ok() -> return! writeAll writes
                                                                            with ex ->
                                                                                return
                                                                                    Error(
                                                                                        FactTableStorageFailure
                                                                                            ex.Message
                                                                                    )
                                                                        }

                                                                        match uploaded with
                                                                        // Written before any head write was issued:
                                                                        // the attempt can never land.
                                                                        | Error e ->
                                                                            do! dead ()
                                                                            return Error e
                                                                        | Ok() -> return! issue 1 fenced
        }

        member _.Abandon(scope: ResolvedScope, runId, reason) = async {
            let scopeId = scope.ScopeId

            match! steps.RecordOver scopeId runId with
            | Error e -> return Error e
            | Ok({ Value = None }) -> return Error(FactTableRunUnknown runId)
            | Ok({ Value = Some run }) ->
                let refusal (record: FactTableRunRecord) =
                    Error(
                        FactTableWriteError.ofTransition {
                            FactTableRunTransitionError.RunId = runId
                            Status = FactTableRun.statusName record.Status
                        }
                    )

                match FactTableRun.tryOpen run, tables.TryGetTable run.TableId with
                | Error _, Some table ->
                    do! steps.Complete scopeId table run
                    return refusal run
                | Error _, None -> return refusal run
                | Ok _, table ->
                    // A head that names the run is its landed commit, of
                    // whichever release: it is settled, and the abandon is
                    // refused. A head written without a fence is read here,
                    // before the proof, since the proof alone would not see it.
                    let! here = async {
                        match ConditionalBlobStorage.tryOf storage with
                        | Some _ ->
                            match! TaggedBlob.tryGet<FactTableStoredHead> storage scopeId (headName run.TableId) with
                            | Error e -> return Error e
                            | Ok({ Value = Some h }) when h.RunId = runId ->
                                match table with
                                | Some table ->
                                    let! settled = settleHead scope table h
                                    return settled |> Result.map Some
                                | None ->
                                    return
                                        FactTableUnsettledHead.undeclaredHere run.TableId h.RunId h.Sequence
                                        |> Result.map Some
                            | Ok _ -> return Ok None
                        | None ->
                            match! currentSequence scopeId run.TableId with
                            | Error e -> return Error e
                            | Ok(_, head) ->
                                let! settled = settledHere scopeId run.TableId head
                                return settled |> Result.map (fun () -> None)
                    }

                    match here with
                    | Error e -> return Error e
                    | Ok(Some commit) ->
                        return
                            refusal {
                                run with
                                    Status = FactTableRunStatus.Committed commit
                            }
                    | Ok None ->
                        // Ended only once no call of the run can move the head,
                        // whether or not this host declares the table.
                        match! endWithProof scope run.TableId table runId "Abandoned" reason with
                        | Error e -> return Error e
                        | Ok(FactTableRunEnd.Ended({
                                                       Status = FactTableRunStatus.Abandoned _
                                                   } as closed)) -> return Ok closed
                        | Ok(FactTableRunEnd.Ended other) -> return refusal other
                        | Ok(FactTableRunEnd.Committed commit) ->
                            return
                                refusal {
                                    run with
                                        Status = FactTableRunStatus.Committed commit
                                }
                        | Ok(FactTableRunEnd.Unknown why) ->
                            return
                                failed (
                                    sprintf
                                        "run %s is not abandoned: whether a commit of it can still land is not known (%s); abandon it again, or commit it, and read the answer"
                                        runId
                                        why
                                )
        }

        member _.Runs(scope: ResolvedScope, tableId) = async {
            let scopeId = scope.ScopeId

            match declared tableId with
            | Error e -> return Error e
            | Ok table ->
                let! runs = FactTableLatestRun.ledger storage scopeId recordsPrefix

                return
                    runs
                    |> Result.map (List.filter (fun r -> r.TableId = table.Id) >> FactTableLatestRun.newestFirst)
        }

        member _.Status(scope: ResolvedScope, tableId) = async {
            let scopeId = scope.ScopeId

            match declared tableId with
            | Error e -> return Error e
            | Ok table ->
                match! currentSequence scopeId tableId with
                | Error e -> return Error e
                | Ok(_, head) ->
                    match! FactTableLatestRun.read storage scopeId root recordsPrefix recordName table.Id with
                    | Error e -> return Error e
                    | Ok latest ->
                        let at = now ()

                        // A head written before its facts were asserted
                        // carries a placeholder receipt, and its facts are
                        // not all in the fact tier until its run reads
                        // `Committed`. Until then the table's last commit is
                        // the one the head replaced, which the commit's
                        // settlement keeps with its receipt: none for a
                        // table's first commit.
                        let settledBefore (h: FactTableStoredHead) = async {
                            let unreadable (why: string) =
                                failed (
                                    sprintf
                                        "fact table '%s': its head at sequence %d is not settled, and %s; the table's last settled commit cannot be read"
                                        table.Id
                                        h.Sequence
                                        why
                                )

                            match FactTableStoredHead.indexOf h with
                            | None -> return unreadable "it names no index root"
                            | Some rootName ->
                                match! FactTableBlobIo.tryDownload storage scopeId rootName with
                                | Error e -> return Error e
                                | Ok None ->
                                    return unreadable (sprintf "the index root '%s' it names is missing" rootName)
                                | Ok(Some bytes) when Some(FactTableSettlement.sha256 bytes) <> h.RootDigest ->
                                    return
                                        unreadable (sprintf "the index root '%s' is not the one it commits to" rootName)
                                | Ok(Some bytes) ->
                                    match FactTableBlobIo.deserialize<FactTableIndexRoot> rootName bytes with
                                    | Error e -> return Error e
                                    | Ok({ Settlement = Some settlement }) ->
                                        return
                                            Ok(
                                                settlement.Base
                                                |> Option.map (fun b -> {
                                                    b.Head.Commit with
                                                        FactsWritten = b.FactsWritten
                                                        BatchDigest = b.BatchDigest
                                                })
                                            )
                                    | Ok _ ->
                                        return unreadable (sprintf "the index root '%s' keeps no settlement" rootName)
                        }

                        // A head that moves while its root is read can
                        // retire that root: a root that cannot answer is read
                        // once more over the head as it then stands, and a
                        // head that moves again fails, retryably, saying so.
                        let rec lastCommitOver (head: FactTableStoredHead option) (again: bool) = async {
                            match head with
                            | Some h when h.RootDigest.IsSome ->
                                let! record = async {
                                    match latest with
                                    | Some r when r.RunId = h.RunId && not again -> return Ok(Some r)
                                    | _ -> return! FactTableRunRecordIo.tryGet storage scopeId (recordName h.RunId)
                                }

                                match record with
                                | Error e -> return Error e
                                | Ok(Some({
                                              Status = FactTableRunStatus.Committed c
                                          })) -> return Ok(Some c)
                                | Ok _ ->
                                    match! settledBefore h with
                                    | Ok settled -> return Ok settled
                                    | Error e ->
                                        match! currentSequence scopeId tableId with
                                        | Ok(_, moved) when
                                            moved |> Option.map (fun m -> m.Sequence, m.Stamp)
                                            <> Some(h.Sequence, h.Stamp)
                                            ->
                                            if again then
                                                return
                                                    failed (
                                                        sprintf
                                                            "fact table '%s': its head moved while its status was read; read it again"
                                                            table.Id
                                                    )
                                            else
                                                return! lastCommitOver moved true
                                        | _ -> return Error e
                            | _ -> return Ok(head |> Option.map _.Commit)
                        }

                        match! lastCommitOver head false with
                        | Error e -> return Error e
                        | Ok lastCommit ->
                            let status: FactTableStatus = {
                                TableId = table.Id
                                Freshness =
                                    FactTableFreshness.derive
                                        table.RefreshCadence
                                        at
                                        (lastCommit |> Option.map _.Watermark.CommittedAt)
                                LastCommit = lastCommit
                                LatestRun = latest
                                LatestRunOutcome = latest |> Option.map (FactTableRun.outcome table at)
                            }

                            return Ok status
        }

    interface IFactTableOrphanSweep with

        member _.SweepOrphans(scope: ResolvedScope) = async {
            let scopeId = scope.ScopeId
            let! report = sweepOrphans scopeId
            return Ok report
        }

    interface IFactTableRunObservation with

        member _.Observe(scope: ResolvedScope, tableId, runId) = async {
            match declared tableId with
            | Error e -> return Error e
            | Ok table ->
                return! FactTableRunObservation.read storage scope.ScopeId root recordsPrefix recordName table.Id runId
        }

        member _.RunKeys(scope: ResolvedScope, tableId) = async {
            match declared tableId with
            | Error e -> return Error e
            | Ok table -> return! FactTableRunIndex.keys storage scope.ScopeId root recordsPrefix table.Id
        }

        member _.RunRecords(scope: ResolvedScope, tableId, runIds) = async {
            match declared tableId with
            | Error e -> return Error e
            | Ok table -> return! FactTableRunIndex.records storage scope.ScopeId recordName table.Id runIds
        }

/// Construction for the default writer.
module DefaultFactTableWriter =

    /// The destination label the default writer serves — what
    /// `FactsComposeOptions.FactTableWriter` binds every declared table to.
    [<Literal>]
    let Destination = "fact-store"

    /// The default writer over a fact store, with the system clock.
    let create
        (facts: IFactStore)
        (storage: IBlobStorage)
        (events: IEventStore)
        (tables: IFactTableRegistry)
        (registry: IMetricRegistry option)
        : IFactTableWriter =
        DefaultFactTableWriter(facts, storage, events, tables, registry, (fun () -> DateTime.UtcNow), Destination)
        :> IFactTableWriter

    /// `create` with an explicit clock (test seam / deterministic replay).
    let createWithClock
        (facts: IFactStore)
        (storage: IBlobStorage)
        (events: IEventStore)
        (tables: IFactTableRegistry)
        (registry: IMetricRegistry option)
        (clock: unit -> DateTime)
        : IFactTableWriter =
        DefaultFactTableWriter(facts, storage, events, tables, registry, clock, Destination) :> IFactTableWriter


// ─── The once-per-delivery narrative trigger ───────────────────────────
//
// A narrative that reads a daily table is regenerated once per delivery, over
// the newest period, however many tables that delivery carries. A delivery is
// the runs one unit of work opens naming the same inputs. The rule is pure
// (`firing`), and `decorate` holds each commit of a watched table until the unit
// completes, when every table of the delivery has landed.
//
// The unit is the platform's delivery (`DeliveryCompleted`) where one is in
// progress: every ingestion job attempt, and a request where a completed-delivery
// hook mounted the seam. Otherwise it is the request itself. Off both there is no
// scope the platform resolved, so nothing fires and the log says why.

/// What a trigger over committed tables shares: the unit of work its commits are
/// held on until they have all landed, and the enqueue that logs what it refused.
module internal CommitUnit =

    /// What one unit of work has committed, each item under the commit's scope.
    type Pending<'T>() =
        let gate = obj ()
        let items = ResizeArray<string * 'T>()

        member _.Add(scopeId: string, item: 'T) =
            lock gate (fun () -> items.Add((scopeId, item)))

        member _.Items() = lock gate (fun () -> List.ofSeq items)

    /// The items of the scope the unit resolved, and the rest under their scopes.
    let split (pending: Pending<'T>) (resolved: ResolvedScope) : 'T list * (string * 'T) list =
        let mine, foreign =
            pending.Items()
            |> List.partition (fun (scopeId, _) -> not resolved.IsAnonymous && scopeId = resolved.ScopeId)

        List.map snd mine, foreign

    /// Why a commit outside the scope the unit resolved enqueues nothing.
    let foreignReason (resolved: ResolvedScope) (scopeId: string) : string =
        if resolved.IsAnonymous then
            sprintf "the delivery resolved no scope, so the commit in scope '%s' enqueued nothing" scopeId
        else
            sprintf
                "the commit is in scope '%s' and the delivery resolved '%s', so it enqueued nothing"
                scopeId
                resolved.ScopeId

    /// The request in progress, if any.
    let httpContext
        (accessor: unit -> Microsoft.AspNetCore.Http.IHttpContextAccessor option)
        : Microsoft.AspNetCore.Http.HttpContext option =
        accessor () |> Option.bind (fun a -> Option.ofObj a.HttpContext)

    /// Enqueue `runKey` over `change`, telling `refused` the reason when it does
    /// not start. Nothing here reaches the caller.
    let enqueue
        (scheduler: unit -> ToolUp.Platform.Jobs.IJobScheduler option)
        (refused: string -> string -> string -> unit)
        (resolved: ResolvedScope)
        (runKey: string)
        (table: string)
        (change: Set<string>)
        : Async<unit> =
        async {
            match scheduler () with
            | None -> refused runKey table "no IJobScheduler is composed, so the run was not enqueued"
            | Some jobs ->
                match! Async.Catch(GroundedNarrativeTrigger.enqueueChange jobs resolved runKey change) with
                | Choice1Of2 GroundedNarrativeTrigger.EnqueueOutcome.Started
                | Choice1Of2 GroundedNarrativeTrigger.EnqueueOutcome.Coalesced -> ()
                | Choice1Of2(GroundedNarrativeTrigger.EnqueueOutcome.ScheduleRefused reason) ->
                    refused runKey table (sprintf "the scheduler refused the job (%s)" reason)
                | Choice1Of2(GroundedNarrativeTrigger.EnqueueOutcome.TriggerRefused(jobId, reason)) ->
                    refused runKey table (sprintf "job %O was scheduled and its trigger refused (%s)" jobId reason)
                | Choice2Of2 ex -> refused runKey table (sprintf "scheduling threw (%s)" ex.Message)
        }

    /// The unit of work's pending items: the platform's delivery in progress, else
    /// the request. `None` off both. `flush` runs when the unit completes, under the
    /// scope the platform resolved for it.
    let pendingOfUnit
        (accessor: unit -> Microsoft.AspNetCore.Http.IHttpContextAccessor option)
        (logger: ILogger)
        (flush: Pending<'T> -> ResolvedScope -> Async<unit>)
        : unit -> Pending<'T> option =
        let stateKey = RequestItems.createUnique<Pending<'T>> ()

        fun () ->
            let create () =
                let pending = Pending<'T>()
                pending, flush pending

            match ToolUp.Platform.Jobs.DeliveryCompleted.tryDeliveryState stateKey.RawKey logger create with
            | Some pending -> Some pending
            | None ->
                match httpContext accessor with
                | None -> None
                | Some ctx ->
                    match RequestItems.tryGet ctx stateKey with
                    | Some pending -> Some pending
                    | None ->
                        let pending = Pending<'T>()
                        RequestItems.set ctx stateKey pending

                        ctx.Response.OnCompleted(fun () ->
                            Async.StartAsTask(
                                flush
                                    pending
                                    (ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.forRequest ctx)
                            )
                            :> System.Threading.Tasks.Task)

                        Some pending

/// How a trigger logs the commits of a history load (Phase 1539): one Warning when
/// a load of a table begins, and one Information line per commit the load brings.
/// A load of a table runs from the first commit a history load brought to the next
/// commit of the table that was not one, which ends it. A load of years of daily
/// periods therefore warns once, not once per day and run.
type internal HistoryLoadLog(logger: ILogger, source: string) =
    let loads =
        System.Collections.Concurrent.ConcurrentDictionary<struct (string * string), int>()

    /// A commit of `table` in scope `scopeId` that a history load brought, for
    /// which `runKeys` enqueue nothing; `reason` says why.
    member _.Loaded(scopeId: string, table: string, runKeys: string list, reason: string) =
        let keys = runKeys |> List.map (sprintf "'%s'") |> String.concat ", "
        let commits = loads.AddOrUpdate(struct (scopeId, table), 1, (fun _ n -> n + 1))

        if commits = 1 then
            logger.Warn(
                sprintf
                    "[%s] a history load of table '%s' began: run %s enqueue nothing for its commits until a commit of the table that is not a history load, and each of its commits is logged at Information"
                    source
                    table
                    keys
            )

        logger.Info(
            sprintf
                "[%s] run %s on a commit of table '%s': %s, so nothing fired (commit %d of the load)"
                source
                keys
                table
                reason
                commits
        )

    /// A commit of `table` in scope `scopeId` that no history load brought: it
    /// ends the table's load, if one was under way.
    member _.Delivered(scopeId: string, table: string) =
        match loads.TryRemove(struct (scopeId, table)) with
        | true, commits ->
            logger.Info(
                sprintf
                    "[%s] a delivery of table '%s' ended the load before it, which brought %d commit(s)"
                    source
                    table
                    commits
            )
        | _ -> ()

/// The firing rule of `FactsComposeOptions.DeliveryTrigger`, and the decoration.
module DeliveryTrigger =

    /// One commit of a watched table, under what its run declared.
    type DeliveredCommit = {
        /// What the run declared when it was opened.
        Options: FactTableRunOptions
        /// What the commit recorded.
        Commit: FactTableCommit
        /// The newest period an earlier committed run of the table stated, as
        /// `period` orders them. `None` when no earlier run stated one: a
        /// whole-table run's record says nothing of the periods it held.
        Standing: (DateTime * DateTime) option
    }

    /// A delivery's identity: the delivery the run declared, after an `@`, or
    /// when it declared none, its declared inputs, each once, in ordinal order.
    /// No content hash carries an `@`, so a declared delivery never shares an
    /// identity with a delivery its inputs name, whatever it is called.
    let key (options: FactTableRunOptions) : string =
        match options.Delivery with
        | Some delivery -> "@" + delivery
        | None ->
            options.Inputs
            |> List.distinct
            |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> String.concat ","

    /// The period a run states, ordered newest-last: a whole-table run states
    /// every period.
    let period (options: FactTableRunOptions) : DateTime * DateTime =
        match options.Slice with
        | Some slice -> Instant.toDateTime slice.To, Instant.toDateTime slice.From
        | None -> DateTime.MaxValue, DateTime.MinValue

    /// Whether a commit brought its period to the table or changed it.
    let moved (commit: FactTableCommit) : bool =
        commit.Change.New + commit.Change.Changed + commit.Change.Removed > 0

    /// Of one delivery's commits of a run's tables, those of the newest period
    /// when the run fires: that period is not older than one the tables already
    /// held, and one of its commits moved. So a re-delivery that changed nothing
    /// fires nothing, a correction of the newest period fires, and a restatement of
    /// an earlier period fires nothing, whether it arrives alone or beside a newer
    /// period that did not move.
    let firing (commits: DeliveredCommit list) : DeliveredCommit list =
        match commits with
        | [] -> []
        | _ ->
            let newest = commits |> List.map (_.Options >> period) |> List.max

            let superseded =
                commits |> List.choose _.Standing |> List.exists (fun held -> held > newest)

            let ofNewest = commits |> List.filter (fun c -> period c.Options = newest)

            if not superseded && ofNewest |> List.exists (_.Commit >> moved) then
                ofNewest
            else
                []

    /// The change a firing is enqueued over, which the job's idempotency keys on:
    /// the delivery and its period, and what else tells one delivery of them from
    /// another. Two runs over the same inputs differ only by method. A delivery
    /// that declared its identity is told from its correction by the inputs its
    /// firing commits declared, since the identity is the same; one that declared
    /// no inputs has only its content to tell a correction from the delivery it
    /// corrects, and would otherwise coalesce onto that job.
    let change (firing: DeliveredCommit list) : Set<string> =
        let options = firing |> List.map _.Options

        let stated =
            match (List.head options).Slice with
            | Some slice ->
                sprintf
                    "%s..%s"
                    ((Instant.toDateTime slice.From).ToString "o")
                    ((Instant.toDateTime slice.To).ToString "o")
            | None -> "whole-table"

        let methods =
            options
            |> List.choose _.Method
            |> List.map (fun m -> "method:" + DeclaredMethod.token m)

        let told =
            match options |> List.collect _.Inputs with
            | [] -> firing |> List.map (fun c -> "content:" + c.Commit.Watermark.ContentDigest)
            | inputs when (List.head options).Delivery.IsSome -> inputs |> List.map (fun input -> "input:" + input)
            | _ -> []

        Set.ofList (
            ("delivery:" + key (List.head options)) :: ("period:" + stated) :: methods
            @ told
        )

    /// The change a run with no options is enqueued over: its own commit.
    let private commitChange (commit: FactTableCommit) : Set<string> =
        Set.singleton (sprintf "fact-table:%s@%d" commit.Watermark.TableId commit.Watermark.Sequence)

    /// `inner`, enqueueing the runs `runsFor` names for a committed table. A run
    /// opened with options fires once per delivery, per `firing`, when its unit
    /// completes; one opened with none fires per commit; one opened as a history
    /// load fires nothing, and says so once at Warning when the load begins and at
    /// Information per commit (`HistoryLoadLog`). Every refusal on the path is
    /// logged at Warning with the run key and the table, and none of them reaches
    /// the commit, whose result is `inner`'s.
    let decorate
        (runsFor: string -> string list)
        (scheduler: unit -> ToolUp.Platform.Jobs.IJobScheduler option)
        (accessor: unit -> Microsoft.AspNetCore.Http.IHttpContextAccessor option)
        (logger: ILogger)
        (inner: IFactTableWriter)
        : IFactTableWriter =

        let refused (runKey: string) (table: string) (reason: string) =
            logger.Warn(sprintf "[DeliveryTrigger] run '%s' on a commit of table '%s': %s" runKey table reason)

        let enqueue = CommitUnit.enqueue scheduler refused
        let history = HistoryLoadLog(logger, "DeliveryTrigger")

        /// The unit of work has completed, under the scope the platform resolved
        /// for it: each run fires at most once per delivery.
        let flush (pending: CommitUnit.Pending<DeliveredCommit>) (resolved: ResolvedScope) = async {
            let mine, foreign = CommitUnit.split pending resolved

            for scopeId, commit in foreign do
                let table = commit.Commit.Watermark.TableId

                for runKey in runsFor table do
                    refused runKey table (CommitUnit.foreignReason resolved scopeId)

            for _, delivered in mine |> List.groupBy (_.Options >> key) do
                let runs =
                    delivered
                    |> List.collect (fun c -> runsFor c.Commit.Watermark.TableId)
                    |> List.distinct

                for runKey in runs do
                    let firingCommits =
                        delivered
                        |> List.filter (fun c -> List.contains runKey (runsFor c.Commit.Watermark.TableId))
                        |> firing

                    match firingCommits with
                    | [] -> ()
                    | first :: _ -> do! enqueue resolved runKey first.Commit.Watermark.TableId (change firingCommits)
        }

        let pendingOfUnit = CommitUnit.pendingOfUnit accessor logger flush

        /// What a commit means for its runs. Everything the trigger reads is read
        /// here: the run's own record, for its options, and the newest period an
        /// earlier run of the table stated. A writer that offers the narrower read
        /// answers both without its run ledger (`FactTableRunObservation`).
        let observe (scope: ResolvedScope) (runId: string) (commit: FactTableCommit) (runs: string list) = async {
            let table = commit.Watermark.TableId

            let refusedAll (reason: string) =
                for runKey in runs do
                    refused runKey table reason

            match! FactTableRunObservation.observe inner scope table runId with
            | Error error ->
                refusedAll (
                    sprintf "its run could not be read (%s), so nothing fired" (FactTableWriteError.describe error)
                )
            | Ok observed ->
                match observed with
                | None -> refusedAll (sprintf "run '%s' is not on the table's record, so nothing fired" runId)
                | Some({ Record = record; Standing = standing }: FactTableRunObservation) ->
                    let options = FactTableRunOptions.ofRun record.Options

                    if not options.History then
                        history.Delivered(scope.ScopeId, table)

                    if options.History then
                        history.Loaded(
                            scope.ScopeId,
                            table,
                            runs,
                            sprintf "run '%s' was opened as a history load" runId
                        )
                    elif FactTableRunOptions.isNone options then
                        match
                            CommitUnit.httpContext accessor
                            |> Option.map ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.forRequest
                        with
                        | Some resolved when not resolved.IsAnonymous && resolved.ScopeId = scope.ScopeId ->
                            for runKey in runs do
                                do! enqueue resolved runKey table (commitChange commit)
                        | Some _ ->
                            refusedAll (
                                sprintf
                                    "the request did not resolve the commit's scope '%s', so nothing fired"
                                    scope.ScopeId
                            )
                        | None ->
                            refusedAll "the commit is off the request path, so no resolved scope can carry the run"
                    else
                        match pendingOfUnit () with
                        | Some pending ->
                            pending.Add(
                                scope.ScopeId,
                                {
                                    Options = options
                                    Commit = commit
                                    Standing = standing
                                }
                            )
                        | None ->
                            refusedAll
                                "the commit is off the request path and outside any delivery, so no resolved scope can carry the run"
        }

        { new FactTableWriterDecorator(inner) with
            override _.Commit(scope, runId) = async {
                let! result = inner.Commit(scope, runId)

                match result with
                | Error _ -> ()
                | Ok commit ->
                    let table = commit.Watermark.TableId

                    match!
                        Async.Catch(
                            async {
                                match runsFor table with
                                | [] -> ()
                                | runs -> do! observe scope runId commit runs
                            }
                        )
                    with
                    | Choice1Of2() -> ()
                    | Choice2Of2 ex ->
                        logger.Warn(
                            sprintf
                                "[DeliveryTrigger] a commit of table '%s' enqueued nothing: %s: %s"
                                table
                                (ex.GetType().Name)
                                ex.Message
                        )

                return result
            }
        }
        :> IFactTableWriter