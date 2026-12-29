// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open ToolUp.Platform

// ─── IFactBrowseApi ──────────────────────────────────────────────────
//
// The client-callable read surface over declared fact tables. A person
// sees what was PUBLISHED — tables and the runs that refreshed them —
// and can look any subject up, but the client never receives a
// population: three levels, summary first.
//
//   1. **Tables** — one row per declared table (tens of rows).
//   2. **Table detail** — the table's run history, one row per refresh,
//      paged on the server, each with its change summary; the largest
//      movers of one run on request.
//   3. **Drill-down** — rows of one table ranked by one metric column,
//      top or bottom, optionally under a subject path prefix, paged on
//      the server; and one fact with its provenance chain.
//
// **One query surface.** The drill-down is answered by the same
// population read and the same disclosure fold the assistant's
// population tool runs, so a user and the model asking one question
// get one ranking. A page is a window onto that ranking.
//
// **Bounded by contract.** `FactBrowseApi.MaxPageSize` is the page
// ceiling and every page reports it; a request over it is clamped, never
// refused. The deepest reachable rank is the population read's own
// ceiling, reported as `RankCeiling`. Bulk extraction is not offered
// here — it is an export through the gated reporting path.
//
// **Its own egress door.** Every served fact passes the disclosure gate
// at the `FactBrowse` surface. A row the viewer may not see is absent;
// the page reports how many were withheld, grouped by policy, and never
// a value, a subject or an id.
//
// **Every view is a projection**, as the composition inspector's are:
// the source types live in tiers the Fable client cannot compile, so the
// records here carry strings, counts and rendered values. A kind that
// may grow (a run's status, a freshness state) travels as a string, so a
// client one release behind renders an unfamiliar value rather than
// failing to decode the page.

/// One declared fact table, as the tables page lists it.
type FactTableListing = {
    /// The table's declared, stable id.
    TableId: string
    /// The module that declared the table.
    Module: string
    /// The metric id of every declared column, in column order.
    Metrics: string list
    /// The subject hierarchy the table's rows sit in.
    Hierarchy: string
    /// The hierarchy level every row sits at.
    Level: string
    /// The declared period grain (`Day` … `Year`, `Snapshot`).
    PeriodGrain: string
    /// The declared history mode (`AppendByRun` / `Replace`).
    HistoryMode: string
    /// Rows the table's current run committed. `None` until the table has
    /// committed a run.
    RowCount: int option
    /// When the current run committed. `None` until the table has
    /// committed a run.
    LastRefreshedAt: DateTime option
    /// `never-refreshed`, `fresh` or `stale`, against the declared
    /// refresh cadence.
    Freshness: string
    /// How far past its cadence a stale table is, in whole seconds.
    /// `None` unless `Freshness` is `stale`.
    OverdueBySeconds: int64 option
    /// The latest run's derived outcome (`in-progress`, `succeeded`,
    /// `failed`, `discarded`). `None` when the table has never run.
    LatestRunOutcome: string option
    /// Why the latest run failed or was discarded, when it was.
    LatestRunReason: string option
    /// The current run's stamp (`<tableId>@<sequence>:<digest
    /// prefix>`), the token a view slice records as the latest run folded
    /// into it. A slice whose stamp differs from the listing's is stale.
    /// `None` until the table has committed a run.
    RunStamp: string option
    /// What the table is for, as its declaring composition describes it:
    /// the detail's own description, under the same rule
    /// (`FactBrowseApi.describedFor`), when it is at most
    /// `FactBrowseApi.MaxListingDescriptionLength` characters. `None` when
    /// the table is undescribed, when the rule withholds it, or when it is
    /// longer than the bound; the detail then carries it whole.
    Description: string option
}

/// One declared column of a table.
type FactTableColumnView = {
    /// The column's metric id.
    Metric: string
    /// The declared value shape (`Scalar`, `Interval`, …).
    Shape: string
    /// The column's effective disclosure classification — the policy a
    /// row's value is judged against, never a value.
    Disclosure: string
    /// What the column holds, as its table's description declares it.
    /// `None` when the column is undescribed.
    Description: string option
}

/// One table's declaration, beside its listing row.
type FactTableDetail = {
    /// The listing row the tables page shows for the table.
    Listing: FactTableListing
    /// The declared columns, in column order.
    Columns: FactTableColumnView list
    /// The operation that produces the table.
    ProducingOperation: string
    /// The declared schema version.
    SchemaVersion: int
    /// The declared refresh cadence, in whole seconds.
    RefreshCadenceSeconds: int64
    /// `Required` or `Optional`.
    Requirement: string
    /// What the table is for and how its rows are derived, as the declaring
    /// composition describes it. `None` when the table is undescribed, or
    /// when `FactBrowseApi.describedFor` withholds it.
    Description: string option
    /// The UTC days on which a run of the table committed, newest first,
    /// each at midnight UTC: the days the detail and the drill-down can be
    /// read as of. Empty for a table that keeps only its latest run
    /// (`Replace`), which cannot be read as of a past day.
    RunDays: DateTime list
    /// The day this detail was read as of. `None` for the current standing.
    AsOfDay: DateTime option
}

/// A run's change counts against the run before it. Counts are
/// existence-level and always ride; the movers are values and are served
/// only through `GetRunMovers`.
type FactRunChangeView = {
    /// Rows the previous run did not carry.
    New: int
    /// Rows whose cells moved.
    Changed: int
    /// Rows whose cells did not move.
    Unchanged: int
    /// Rows the previous run carried and this one does not.
    Removed: int
    /// How many largest-mover entries the run recorded (at most the
    /// writer's cap). Their values are fetched separately.
    MoverCount: int
}

/// One refresh of a table.
type FactTableRunView = {
    /// The run's id.
    RunId: string
    /// When the run was opened.
    OpenedAt: DateTime
    /// The run record's state: `open`, `committed`, `rejected`,
    /// `abandoned`.
    Status: string
    /// The derived outcome: `in-progress`, `succeeded`, `failed`,
    /// `discarded`. For a `Required` table an abandoned run reads as
    /// failed, and an open run past its cadence as failed.
    Outcome: string
    /// Why a run was rejected, abandoned or failed. Names rows and
    /// policies, never a value.
    Reason: string option
    /// Rows staged on the run.
    StagedRows: int
    /// Rows the run committed. `None` unless it committed.
    RowsWritten: int option
    /// Facts the run wrote. `None` unless it committed.
    FactsWritten: int option
    /// The commit sequence. `None` unless it committed.
    Sequence: int64 option
    /// When the run committed. `None` unless it committed.
    CommittedAt: DateTime option
    /// The change against the previous run. `None` unless it committed.
    Change: FactRunChangeView option
}

/// One page of a table's run history, most recently opened first.
type FactRunPage = {
    /// The table the runs belong to.
    TableId: string
    /// The runs on this page.
    Runs: FactTableRunView list
    /// The 0-based page index served.
    Page: int
    /// The page size applied, after the `MaxPageSize` clamp.
    PageSize: int
    /// The page ceiling in force (`FactBrowseApi.MaxPageSize`).
    MaxPageSize: int
    /// How many runs the table has in all.
    TotalRuns: int
}

/// One of a run's largest movers that the viewer may see.
type FactMoverView = {
    /// The column's metric id.
    Metric: string
    /// The readable subject (`hierarchy/member>member`).
    Subject: string
    /// The readable period.
    Period: string
    /// The previous value, rendered.
    Previous: string
    /// The run's value, rendered.
    Current: string
    /// The change, rendered.
    Delta: string
}

/// How many served items were withheld under one policy.
type FactWithheldCount = {
    /// The policy that withheld them — never a value.
    PolicyRef: string
    /// How many.
    Count: int
}

/// One run's largest movers, each passed through the disclosure gate.
type FactRunMovers = {
    /// The table.
    TableId: string
    /// The run.
    RunId: string
    /// The movers the viewer may see, largest first.
    Movers: FactMoverView list
    /// Movers withheld from this viewer, in all.
    WithheldCount: int
    /// The withheld movers grouped by policy.
    Withheld: FactWithheldCount list
}

/// Which end of a metric's ranking a drill-down page is drawn from.
type FactRowDirection =
    /// Largest values first.
    | TopOfRanking
    /// Smallest values first.
    | BottomOfRanking

/// A drill-down request: one table, one of its metric columns, one end of
/// the ranking, an optional subject prefix, one page.
type FactRowQuery = {
    /// The table to read.
    TableId: string
    /// The metric column to rank by. Must be one of the table's columns.
    Metric: string
    /// Which end of the ranking.
    Direction: FactRowDirection
    /// Subject path prefix (member ids from the hierarchy root). Empty
    /// admits every subject of the table.
    SubjectPrefix: string list
    /// The 0-based page index.
    Page: int
    /// Rows per page. Clamped into `[1, FactBrowseApi.MaxPageSize]`.
    PageSize: int
    /// The UTC day the ranking is read as of: the heads as they stood at the
    /// close of that day. Must be one of the table's `RunDays`; any other
    /// day, and any day on a table or store that cannot answer it, is
    /// refused, never answered with the current run. `None` reads the
    /// current heads.
    AsOfDay: DateTime option
}

/// One ranked row the viewer may see.
type FactRowView = {
    /// The row's true rank in the ranking (1-based). A withheld row keeps
    /// its rank, so the row below it is never promoted. `0` for a fact
    /// opened by id rather than from a ranking.
    Rank: int
    /// The fact's id — what opens its provenance.
    FactId: string
    /// The readable subject (`hierarchy/member>member`).
    Subject: string
    /// The subject's member ids from the hierarchy root.
    SubjectPath: string list
    /// The ranked metric's value, rendered with the metric's display
    /// format.
    Rendering: string
    /// Start of the period the value describes (inclusive).
    PeriodFrom: DateTime
    /// End of the period (exclusive).
    PeriodTo: DateTime
    /// The period's label, when it has one.
    PeriodLabel: string option
    /// When the fact was asserted.
    AsOf: DateTime
    /// `fresh` or `stale`, under the metric's staleness policy.
    Freshness: string
}

/// A method identity and how many facts of a population it produced.
type FactMethodCount = {
    /// The method identity.
    Method: string
    /// How many facts.
    FactCount: int
}

/// The population summary of one metric of one table — the population
/// read's statistics after the disclosure fold. Counts and coverage are
/// existence-level and always ride; the magnitudes are withheld whenever
/// any ranked member was, because a minimum or a maximum IS some member's
/// value.
type FactPopulationView = {
    /// Distinct subjects matched.
    SubjectCount: int
    /// Facts matched.
    FactCount: int
    /// Facts with a rankable value.
    ComparableCount: int
    /// Facts without one.
    NonComparableCount: int
    /// Earliest period start seen.
    PeriodFrom: DateTime option
    /// Latest period end seen.
    PeriodTo: DateTime option
    /// Facts fresh under the metric's staleness policy.
    FreshCount: int
    /// Facts stale under it.
    StaleCount: int
    /// The facts per method identity.
    Methods: FactMethodCount list
    /// Rendered minimum. `None` when withheld or absent.
    Minimum: string option
    /// Rendered maximum. `None` when withheld or absent.
    Maximum: string option
    /// Rendered mean. `None` when withheld or absent.
    Mean: string option
    /// Whether the magnitudes were withheld from this viewer.
    ValueStatisticsWithheld: bool
}

/// One page of a drill-down.
type FactRowPage = {
    /// The table read.
    TableId: string
    /// The metric ranked by.
    Metric: string
    /// The end of the ranking read.
    Direction: FactRowDirection
    /// The subject prefix applied.
    SubjectPrefix: string list
    /// The 0-based page index served.
    Page: int
    /// The page size applied, after the `MaxPageSize` clamp.
    PageSize: int
    /// The page ceiling in force (`FactBrowseApi.MaxPageSize`).
    MaxPageSize: int
    /// The deepest rank any page can reach — the population read's own
    /// ceiling. Past it, the ranking is an export's business.
    RankCeiling: int
    /// The rows of this page the viewer may see, in rank order.
    Rows: FactRowView list
    /// Rows of this page withheld from the viewer.
    WithheldCount: int
    /// This page's withheld rows grouped by policy.
    Withheld: FactWithheldCount list
    /// Whether a further page holds ranked rows.
    HasMore: bool
    /// Whether the ranking continues past `RankCeiling`.
    ReachedRankCeiling: bool
    /// The population summary for the same question.
    Population: FactPopulationView
}

/// The periods one metric of one table covers, for the population a
/// drill-down of the same question ranks: exactly the `PeriodFrom` and
/// `PeriodTo` of that page's `Population`, refused where the page is
/// refused. Coverage is existence-level and rides whatever the viewer may
/// see of the members, as it does on the page.
type FactCoverage = {
    /// The table read.
    TableId: string
    /// The metric whose population is covered.
    Metric: string
    /// The subject prefix applied.
    SubjectPrefix: string list
    /// Earliest period start of the population. `None` when it is empty.
    PeriodFrom: DateTime option
    /// Latest period end of the population. `None` when it is empty.
    PeriodTo: DateTime option
}

/// One step of a fact's supersession chain the viewer may see.
type FactChainEntry = {
    /// The fact's id.
    FactId: string
    /// Its value, rendered.
    Rendering: string
    /// When it was asserted.
    AsOf: DateTime
    /// The method identity that produced it.
    Method: string
    /// The fact it superseded, if any.
    Supersedes: string option
}

/// One fact, opened from a row or a citation: the row it belongs to and
/// its provenance chain.
type FactDetailView = {
    /// The fact as a row.
    Row: FactRowView
    /// The metric.
    Metric: string
    /// The fact's disclosure classification.
    Disclosure: string
    /// The method identity that produced it.
    Method: string
    /// The table that produced it, when a declared table's run did.
    TableId: string option
    /// The run that produced it, when a declared table's run did.
    RunId: string option
    /// The analysis-result / watermark reference the fact was computed
    /// from.
    ResultRef: string option
    /// Content hashes of the inputs.
    InputHashes: string list
    /// What caused the fact to be computed.
    TriggerRef: string option
    /// The supersession chain, newest first, restricted to the steps the
    /// viewer may see.
    Chain: FactChainEntry list
    /// Chain steps withheld from the viewer.
    ChainWithheldCount: int
    /// Whether a later fact in the chain supersedes this one: the fact is
    /// not its lineage's head, and its freshness reads accordingly.
    Superseded: bool
}

// ─── The series read ─────────────────────────────────────────────────
//
// A chart needs a shape the ranked drill-down does not serve: one
// metric's value for each subject in a branch at each period across a
// range, as a NUMBER. `FactRowView` carries the value only rendered, and
// `FactRowQuery` has no period range. The series read is that shape and
// nothing more — forge serves the data; the consumer draws the chart in
// whatever UI tier it uses.
//
// **One fact per point.** A point is the fact the store holds as the
// current head for that subject and period — the head for THAT period,
// not the table's latest run's head — so a figure revised by a later run
// shows its revised value, and a period an earlier run wrote and a later
// slice-scoped run left alone keeps the earlier value. A superseded fact
// is never a point: it is reachable through `GetFact` on the head's
// provenance chain, as every superseded fact is.
//
// **Under the same gate.** Every point passes the disclosure gate at
// `FactBrowse` exactly as a drill-down row does. A withheld point keeps
// its subject, its period and its fact id, and carries no value and no
// rendering, marked withheld — so a chart draws a gap rather than a
// silently shorter line. The result says how many were withheld, grouped
// by policy. It carries no aggregate (no minimum, maximum or mean), so
// there is no magnitude to reconstruct from what remains.
//
// **Bounded.** `FactBrowseApi.MaxSeriesPoints` is the most points any
// one response carries, server-enforced; a range that would exceed it is
// refused naming the cap, never silently truncated or paged — the caller
// narrows the range or the prefix.
//
// **At a coarser period grain.** A request may name a grain coarser than
// the table's own periods (`FactPeriodGrain`): Monday-aligned ISO weeks or
// calendar months. The server sums each subject's heads into whole
// `[bucket_start, bucket_end)` buckets BEFORE anything is drawn, so a view
// that divides two summed measures divides the bucket sums, never averages
// daily ratios. A metric whose registry declaration does not say it adds up
// is refused by name rather than summed; a bucket holding one withheld head
// is withheld under that head's policy; a range that does not start and end
// on bucket boundaries is refused, naming the aligned range to ask for.

// **Over a registered view.** A request may name a view
// (`FactSeriesViewSource`) instead of reading its table's metric column
// directly: the view is evaluated over the gated slices of the tables it
// reads, exactly as the view's own tool evaluates it, and the series draws
// one of its result columns. A page's chart and an answer then draw one
// number through one pipeline and one gate. The series carries the view's
// identity (`FactSeriesViewIdentity`), so the two figures can be shown to be
// one evaluation. A view-sourced series is never answered from a table slice.
//
// **Several columns in one read.** A card of five figures over one view, or
// one table, asks for its columns together (`FactSeriesColumnsQuery`), and the
// answer holds each column's own series, or its own refusal, in the order
// named. Every column is what a request naming it alone is answered with: its
// own disclosure decision, its own withheld counts, its own point cap. Their
// inputs are read once and the view is evaluated once where that decides each
// column as its own read does; otherwise the server reads each alone. A column
// the gate withholds withholds no other, and a column refused by name (one
// the view does not answer, one that does not add up at a coarser grain)
// leaves the rest served.

/// One typed argument of a view a series reads.
[<RequireQualifiedAccess>]
type FactViewArgument =
    /// A `string` parameter's value.
    | Text of string
    /// An `integer` parameter's value (also admitted by a `decimal` one).
    | Integer of int
    /// A `decimal` parameter's value.
    | Decimal of decimal
    /// A `boolean` parameter's value.
    | Boolean of bool

/// The view a series reads in place of its table's metric column.
type FactSeriesViewSource = {
    /// The registered view's id.
    ViewId: string
    /// The view's arguments by parameter name. Every required parameter is
    /// named; a name the view does not declare is refused.
    Arguments: Map<string, FactViewArgument>
}

/// The evaluation a view-sourced series was drawn from: what makes a page's
/// figure and an answer's figure comparable.
type FactSeriesViewIdentity = {
    /// The view's id.
    ViewId: string
    /// The view's version.
    Version: string
    /// The view pipeline's canonical hash.
    PipelineHash: string
    /// The hash of the dataset model the view was checked against.
    ModelHash: string
}

/// A series request: one table, one of its metric columns, the subjects
/// under a path prefix at one hierarchy level, across a half-open period
/// range.
type FactSeriesQuery = {
    /// The table to read. For a view-sourced request, the view's own table.
    TableId: string
    /// The metric column to plot. Must be one of the table's columns; for a
    /// view-sourced request, one of the view's result columns.
    Metric: string
    /// Subject path prefix (member ids from the hierarchy root). Empty
    /// admits every subject of the table.
    SubjectPrefix: string list
    /// The hierarchy level the points sit at, by level name. `None` is the
    /// table's declared level. A filter on the subject path's depth, never
    /// an aggregation: a level with no published facts yields no points.
    SubjectLevel: string option
    /// Start of the period range (inclusive). A point is in range when its
    /// period overlaps `[PeriodFrom, PeriodTo)`.
    PeriodFrom: DateTime
    /// End of the period range (exclusive).
    PeriodTo: DateTime
    /// The most points the caller wants. Clamped into
    /// `[1, FactBrowseApi.MaxSeriesPoints]`; a series that would exceed
    /// the clamped value is refused, naming it.
    MaxPoints: int
    /// The view the series reads, in place of the table's metric column.
    /// `None` (and a request with no such member on the wire) reads the
    /// table, unchanged.
    View: FactSeriesViewSource option
    /// The period grain the points are read at, one of `FactPeriodGrain`'s
    /// kinds. `None` (and a request with no such member on the wire) reads
    /// the table's own periods, exactly as `FactPeriodGrain.Native` does. A
    /// coarser grain sums each subject's heads into whole buckets before a
    /// view is evaluated; an unknown grain is refused by name.
    Grain: string option
}

/// A series request for several columns in one read: `FactSeriesQuery` with
/// the columns to draw in place of its one metric. The columns share the
/// table, or the view, the subjects, the period range and the grain, and each
/// is answered exactly as a `FactSeriesQuery` naming it alone is.
type FactSeriesColumnsQuery = {
    /// The table to read. For a view-sourced request, the view's own table.
    TableId: string
    /// The metric columns to plot, each named once, from one to
    /// `FactBrowseApi.MaxSeriesColumns` of them; for a view-sourced request,
    /// the view's result columns.
    Metrics: string list
    /// Subject path prefix (member ids from the hierarchy root). Empty
    /// admits every subject of the table.
    SubjectPrefix: string list
    /// The hierarchy level the points sit at, by level name. `None` is the
    /// table's declared level.
    SubjectLevel: string option
    /// Start of the period range (inclusive).
    PeriodFrom: DateTime
    /// End of the period range (exclusive).
    PeriodTo: DateTime
    /// The most points the caller wants of each column. Clamped into
    /// `[1, FactBrowseApi.MaxSeriesPoints]`; a column whose series would
    /// exceed the clamped value is refused, naming it.
    MaxPoints: int
    /// The view every column is a result column of. `None` reads the table.
    View: FactSeriesViewSource option
    /// The period grain the points are read at, one of `FactPeriodGrain`'s
    /// kinds. `None` reads the table's own periods.
    Grain: string option
}

/// One point of a series: the head fact for one subject and one period.
type FactSeriesPoint = {
    /// The readable subject (`hierarchy/member>member`).
    Subject: string
    /// The subject's member ids from the hierarchy root.
    SubjectPath: string list
    /// Start of the period the value describes (inclusive).
    PeriodFrom: DateTime
    /// End of the period (exclusive).
    PeriodTo: DateTime
    /// The period's label, when it has one.
    PeriodLabel: string option
    /// The numeric value. `None` when the point is withheld, or when the
    /// fact's value is not a scalar (an absence, an interval).
    Value: decimal option
    /// The value rendered with the metric's display format. `None` when
    /// the point is withheld.
    Rendering: string option
    /// The fact's id — what opens its provenance through `GetFact`. `""`
    /// for a view-sourced point, a derived figure whose provenance is the
    /// series' view identity.
    FactId: string
    /// When the fact was asserted; for a view-sourced point, when the
    /// slices were read.
    AsOf: DateTime
    /// `fresh` or `stale`, under the metric's staleness policy. `""` for a
    /// view-sourced point.
    Freshness: string
    /// Whether the disclosure gate withheld this point from the viewer.
    Withheld: bool
}

/// A series: every point of one metric over a subject branch across a
/// period range, ordered by subject then period, so a client can draw
/// lines without sorting.
type FactSeries = {
    /// The table read.
    TableId: string
    /// The metric plotted.
    Metric: string
    /// The subject prefix applied.
    SubjectPrefix: string list
    /// The hierarchy level the points sit at. `""` for a view-sourced
    /// series: the view's result decides its rows.
    SubjectLevel: string
    /// The period range applied (inclusive start).
    PeriodFrom: DateTime
    /// The period range applied (exclusive end).
    PeriodTo: DateTime
    /// The metric's display format, so a client can render a derived
    /// figure the way the facts are rendered. `""` renders verbatim.
    DisplayFormat: string
    /// The metric's declared roll-up, one of `FactRollUp`'s kinds, so a
    /// client totals the points only where the registry says they add up.
    /// `""` (`FactRollUp.Undeclared`) for a metric with no declaration and
    /// for a view-sourced series, whose drawn column is the view's figure.
    RollUp: string
    /// The points, ordered by subject path then period start. A withheld
    /// point keeps its place.
    Points: FactSeriesPoint list
    /// The point cap in force for this call, after the clamp.
    MaxPoints: int
    /// Points withheld from the viewer.
    WithheldCount: int
    /// The withheld points grouped by policy. For a view-sourced series,
    /// the withheld cells the drawn column read, by policy.
    Withheld: FactWithheldCount list
    /// The view evaluation the series was drawn from. `None` for a table
    /// read.
    View: FactSeriesViewIdentity option
    /// The period grain the points sit at (`FactPeriodGrain`):
    /// `FactPeriodGrain.Native` for the table's own periods. A point of a
    /// coarser grain is a bucket sum: it carries no fact id, its `AsOf` is
    /// its oldest head's and it is stale when any of its heads is.
    Grain: string
}

/// One column of a several-column series read: its series, or the reason it
/// alone is refused, in the words a request naming only it is answered with.
type FactSeriesColumn = {
    /// The column, as the request named it.
    Metric: string
    /// The column's series, or its refusal.
    Series: Result<FactSeries, string>
}

// ─── The view slice ──────────────────────────────────────────────────
//
// A view reads ONCE and refines locally. Facts change when a run lands,
// not while a person explores, so a view asks for one bounded slice of a
// table — a period range, an optional subject branch, a metric set — and
// answers every sort, filter, page, regroup and chart inside it on the
// client, as `Fuaran.Compute.DataFrame` pipelines over the slice
// (`FactBrowseSlice`). It reads again only when it leaves the slice or the
// slice's run stamp moves.
//
// **The slice is a `Fuaran.Core.Column` table in its canonical codec**,
// carried as text, so the wire format is the columnar strand's and any
// columnar consumer can bind it without an adapter. Its layout is
// `FactBrowseSlice`'s, stated there column by column.
//
// **Under the same gate.** Every cell passes the disclosure gate at
// `FactBrowse` before the slice is encoded. A withheld cell keeps its
// subject, period, fact id, freshness and ranking position — the
// existence-level facts the series and drill-down reads already serve —
// and carries no value and no rendering. Nothing withheld is encoded.
//
// **Bounded.** `FactBrowseApi.MaxSliceCells` is the most cells (one head
// per subject, period and metric) a slice carries. The count is checked
// before the gate, and a slice over it is refused naming the cap.

/// A slice request: one table, a half-open period range, an optional
/// subject branch, and a metric set.
type FactSliceQuery = {
    /// The table to read.
    TableId: string
    /// Start of the period range (inclusive). A head is in the slice when
    /// its period overlaps `[PeriodFrom, PeriodTo)`.
    PeriodFrom: DateTime
    /// End of the period range (exclusive).
    PeriodTo: DateTime
    /// Subject path prefix (member ids from the hierarchy root). Empty
    /// admits every subject of the table.
    SubjectPrefix: string list
    /// The metric columns to carry. Empty carries every column of the
    /// table; otherwise each must be one of the table's columns.
    Metrics: string list
}

/// One metric a slice carries.
type FactSliceMetric = {
    /// The metric id — also the name of its value column.
    Metric: string
    /// The metric's display format, so a client renders a derived figure
    /// the way the facts are rendered. `""` renders verbatim.
    DisplayFormat: string
    /// The metric's declared roll-up, one of `FactRollUp`'s kinds, so a
    /// client totals the column only where the registry says it adds up.
    RollUp: string
}

/// One slice: the table's heads in the requested range as one columnar
/// table, with what a client needs to refine it locally.
type FactSlice = {
    /// The table read.
    TableId: string
    /// The hierarchy the table's subjects sit in.
    Hierarchy: string
    /// The hierarchy level every row sits at.
    Level: string
    /// The method identity every head carries — the table's own lineage.
    Method: string
    /// The period range applied (inclusive start).
    PeriodFrom: DateTime
    /// The period range applied (exclusive end).
    PeriodTo: DateTime
    /// The subject prefix applied.
    SubjectPrefix: string list
    /// The metrics carried, in the table's column order.
    Metrics: FactSliceMetric list
    /// The slice as a `Fuaran.Core.Column` table in its canonical codec
    /// (`ColumnCodec.encode`); decode with `FactBrowseSlice.decode`.
    Table: string
    /// The stamp of the latest run folded into the slice
    /// (`FactTableListing.RunStamp` when it was read). `None` when the table
    /// had committed no run.
    RunStamp: string option
    /// The cells carried (heads across every metric, withheld included).
    CellCount: int
    /// The cell cap in force (`FactBrowseApi.MaxSliceCells`).
    MaxCells: int
    /// The drill-down's rank ceiling, so a local page answers exactly as
    /// the server's `QueryRows` would.
    RankCeiling: int
    /// Cells withheld from the viewer.
    WithheldCount: int
    /// The withheld cells grouped by policy.
    Withheld: FactWithheldCount list
}

/// The payload of the one notification a committed fact-table run
/// publishes (`FactBrowseLinks.RunCommittedNotificationKey`) to the run's
/// scope. Counts only — never a value, a subject or a fact id — and one
/// per run, never one per fact.
type FactTableRunNotice = {
    /// The table the run refreshed.
    TableId: string
    /// The run.
    RunId: string
    /// Rows the run committed.
    RowCount: int
    /// Rows the previous run did not carry.
    New: int
    /// Rows whose cells moved.
    Changed: int
    /// Rows whose cells did not move.
    Unchanged: int
    /// Rows the previous run carried and this one does not.
    Removed: int
}

/// The fact browse read surface. Read-only by construction:
/// no method writes, and none returns a population — every list is a
/// page under `FactBrowseApi.MaxPageSize`, or the declared tables.
///
/// Scope: the caller's resolved scope, as every request-path door reads
/// it. Every served fact passes the disclosure gate at the `FactBrowse`
/// surface.
type IFactBrowseApi = {
    /// Every declared table, with its standing.
    [<RequiresClaim "scope">]
    ListTables: unit -> Async<Result<FactTableListing list, string>>
    /// One table's declaration and standing.
    [<RequiresClaim "scope">]
    GetTable: string -> Async<Result<FactTableDetail, string>>
    /// One table's declaration and its standing as of the close of a UTC
    /// day. Arguments: table id, the day (one of the detail's `RunDays`).
    /// Any other day is refused.
    [<RequiresClaim "scope">]
    GetTableAsOf: string * DateTime -> Async<Result<FactTableDetail, string>>
    /// One page of a table's run history. Arguments: table id, 0-based
    /// page, page size (clamped).
    [<RequiresClaim "scope">]
    ListRuns: string * int * int -> Async<Result<FactRunPage, string>>
    /// One committed run's largest movers, gated. Arguments: table id,
    /// run id.
    [<RequiresClaim "scope">]
    GetRunMovers: string * string -> Async<Result<FactRunMovers, string>>
    /// One page of a drill-down.
    [<RequiresClaim "scope">]
    QueryRows: FactRowQuery -> Async<Result<FactRowPage, string>>
    /// One fact and its provenance chain, by id.
    [<RequiresClaim "scope">]
    GetFact: string -> Async<Result<FactDetailView, string>>
    /// One metric's series over a subject branch across a period range
    /// — numbers, for a chart drawn elsewhere. Refused, naming
    /// the cap, when the series would exceed `FactBrowseApi.MaxSeriesPoints`.
    [<RequiresClaim "scope">]
    QuerySeries: FactSeriesQuery -> Async<Result<FactSeries, string>>
    /// Several columns of one table, or of one view, over the same subjects
    /// and periods, in one read: each named column's series or its refusal, in
    /// the order named, as `QuerySeries` answers it alone. Refused as a whole,
    /// by name, when it names no column, one twice or more than
    /// `FactBrowseApi.MaxSeriesColumns`, or a grain or a source no column of it
    /// can be read at.
    [<RequiresClaim "scope">]
    QuerySeriesColumns: FactSeriesColumnsQuery -> Async<Result<FactSeriesColumn list, string>>
    /// One view slice — a table's heads over a period range
    /// and subject branch as one columnar table, gated before it is
    /// encoded, which a client refines locally (`FactBrowseSlice`). Refused,
    /// naming the cap, when it would exceed `FactBrowseApi.MaxSliceCells`.
    [<RequiresClaim "scope">]
    QuerySlice: FactSliceQuery -> Async<Result<FactSlice, string>>
    /// The periods the population of a drill-down covers, without the
    /// ranking: the page's `Population.PeriodFrom` and `PeriodTo` for the
    /// same query (its direction and paging aside), refused where the page
    /// is. Over a table that records its coverage, it costs the same however
    /// long the table's history is.
    [<RequiresClaim "scope">]
    QueryCoverage: FactRowQuery -> Async<Result<FactCoverage, string>>
}

/// A several-column series request beside the single-column one.
[<RequireQualifiedAccess>]
module FactSeriesColumnsQuery =

    /// The request naming `metric` alone, over what `query` reads.
    let single (metric: string) (query: FactSeriesColumnsQuery) : FactSeriesQuery = {
        TableId = query.TableId
        Metric = metric
        SubjectPrefix = query.SubjectPrefix
        SubjectLevel = query.SubjectLevel
        PeriodFrom = query.PeriodFrom
        PeriodTo = query.PeriodTo
        MaxPoints = query.MaxPoints
        View = query.View
        Grain = query.Grain
    }

    /// The request naming `metrics` together, over what `query` reads its one
    /// metric from.
    let ofSingle (metrics: string list) (query: FactSeriesQuery) : FactSeriesColumnsQuery = {
        TableId = query.TableId
        Metrics = metrics
        SubjectPrefix = query.SubjectPrefix
        SubjectLevel = query.SubjectLevel
        PeriodFrom = query.PeriodFrom
        PeriodTo = query.PeriodTo
        MaxPoints = query.MaxPoints
        View = query.View
        Grain = query.Grain
    }

/// Constants and helpers of the fact browse contract.
module FactBrowseApi =

    /// The page ceiling — the most rows or runs any one response carries.
    /// Part of the contract: every page reports it.
    [<Literal>]
    let MaxPageSize = 50

    /// The page size a client asks for when it has no preference.
    [<Literal>]
    let DefaultPageSize = 25

    /// A requested page size clamped into `[1, MaxPageSize]`.
    let clampPageSize (requested: int) : int =
        if requested < 1 then 1
        elif requested > MaxPageSize then MaxPageSize
        else requested

    /// A requested page index clamped to be non-negative.
    let clampPage (requested: int) : int = max 0 requested

    /// The most points one series response carries. Part of
    /// the contract: a series that would exceed it is refused by name, and
    /// every series reports the cap in force. Sized for a chart, not an
    /// export — a fortnight by day across a hundred subjects is 1,400
    /// points; a year by day across ten is 3,650.
    [<Literal>]
    let MaxSeriesPoints = 5000

    /// A requested point cap clamped into `[1, MaxSeriesPoints]`.
    let clampSeriesPoints (requested: int) : int =
        if requested < 1 then 1
        elif requested > MaxSeriesPoints then MaxSeriesPoints
        else requested

    /// The refusal of a period range that is not a half-open `[from, to)`
    /// extent, in every series and slice read's words.
    let periodRangeRefusal (from: DateTime) (until: DateTime) : string =
        sprintf
            "The period range %s..%s is not a half-open [from, to) extent: from must be before to."
            (from.ToString "o")
            (until.ToString "o")

    /// The refusal of a series of `points` points over the clamped `cap`.
    let seriesCapRefusal (points: int) (cap: int) : string =
        sprintf
            "The series would hold %d points, over the cap of %d (FactBrowseApi.MaxSeriesPoints is %d). Narrow the period range or the subject prefix."
            points
            cap
            MaxSeriesPoints

    /// The most columns one several-column series read names
    /// (`IFactBrowseApi.QuerySeriesColumns`). Each column is a series held to
    /// `MaxSeriesPoints`, so this bounds the answer: ten columns of one
    /// subject's year by day are 3,650 points, fewer than one series may hold. A card or a table
    /// of more measures than that is asked for in further reads.
    [<Literal>]
    let MaxSeriesColumns = 10

    /// Why a several-column series read cannot name `metrics`: none, more than
    /// `MaxSeriesColumns`, or one twice. `None` when it can; whether each is a
    /// column to draw is the read's to say.
    let seriesColumnsRefusal (metrics: string list) : string option =
        match metrics with
        | [] -> Some "The series read names no column; name at least one."
        | _ when List.length metrics > MaxSeriesColumns ->
            Some(
                sprintf
                    "The series read names %d columns, over the cap of %d (FactBrowseApi.MaxSeriesColumns). Ask for the rest in another read."
                    (List.length metrics)
                    MaxSeriesColumns
            )
        | _ ->
            metrics
            |> List.countBy id
            |> List.tryFind (fun (_, times) -> times > 1)
            |> Option.map (fun (metric, _) ->
                sprintf "The series read names the column '%s' twice; name it once." metric)

    /// The most cells (one head per subject, period and
    /// metric, withheld included) one slice carries. Part of the contract: a
    /// slice that would exceed it is refused by name before the gate, and
    /// every slice reports it. Sized by measurement:
    /// at the cap a single-metric slice encodes to about six megabytes and
    /// decodes and prepares in about 0.3 s on .NET and about 1 s under Fable
    /// (Node), with a page over it about 0.25 s there; a year by day
    /// across sixty-eight subjects at one metric fits (24,820 cells). A larger
    /// table reads page by page instead.
    [<Literal>]
    let MaxSliceCells = 25000

    /// The period range a drill-down slice asks for: every period. The
    /// drill-down ranks a table's heads across all its periods, so only a
    /// slice over this range can answer it.
    let AllPeriodsFrom = DateTime.MinValue

    /// The exclusive end of `AllPeriodsFrom`'s range.
    let AllPeriodsTo = DateTime.MaxValue

    /// The longest description a table listing carries. A longer one is
    /// left off the listing whole, never cut, so every description the
    /// listing carries (and every alias the table select derives from one)
    /// is the declared text.
    [<Literal>]
    let MaxListingDescriptionLength = 120

    /// The description a browse read serves for a table, given its declared
    /// description and the effective disclosure of each of its columns. The
    /// rule is the table's declared classification: a table none of whose
    /// columns is `Surfaceable` serves no description, since nothing it
    /// holds may reach the browse's door unqualified. One rule for the
    /// detail and the listing.
    let describedFor (description: string option) (columnsSurfaceable: bool list) : string option =
        if List.exists id columnsSurfaceable then
            description |> Option.filter (fun d -> d.Trim() <> "")
        else
            None

    /// A listing's description: `describedFor`'s answer when it fits the
    /// bound.
    let listingDescription (described: string option) : string option =
        described |> Option.filter (fun d -> d.Length <= MaxListingDescriptionLength)

    /// The UTC day an instant falls on, at midnight UTC.
    let dayOf (instant: DateTime) : DateTime =
        let utc =
            if instant.Kind = DateTimeKind.Local then
                instant.ToUniversalTime()
            else
                instant

        DateTime(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc)

    /// The last instant of a UTC day: what an as-of read of that day reads
    /// at.
    let closeOfDay (day: DateTime) : DateTime = (dayOf day).AddDays(1.0).AddTicks(-1L)

    /// A day as the contract writes it (`yyyy-MM-dd`).
    let dayText (day: DateTime) : string = (dayOf day).ToString "yyyy-MM-dd"

    /// ToolUp.Remoting route builder: `/api/_facts/browse/<method>`.
    let routeBuilder (_typeName: string) (methodName: string) =
        sprintf "/api/_facts/browse/%s" methodName

    /// Where bulk extraction lives, stated once so the drill-down's empty
    /// state and the documentation say the same thing.
    [<Literal>]
    let BulkExtractionNote =
        "Browsing shows one page at a time. To take a whole table out of the deployment, export it through the reporting path, where the same disclosure gate applies."

/// The roll-up kinds a series or slice metric carries: what the metric's
/// registry declaration says of a parent's value against its children's,
/// spelled as the fact definition wire spells it. A kind that may grow
/// travels as a string, so an unfamiliar one reads as not additive.
module FactRollUp =

    /// A parent's value is the sum of its children's: a client may total it.
    [<Literal>]
    let Additive = "additive"

    /// A parent is not the sum of its children (a ratio, an average, a
    /// share): a client must not total it.
    [<Literal>]
    let NonAdditive = "nonAdditive"

    /// The registry declares no roll-up for the metric: no total is implied.
    [<Literal>]
    let Undeclared = ""

    /// Whether a client may total values of a metric carrying `rollUp`.
    let isAdditive (rollUp: string) : bool = rollUp = Additive

/// The period grains a series may be read at (`FactSeriesQuery.Grain`): the
/// table's own periods, or a coarser calendar bucket each subject's heads are
/// summed into before anything is drawn. A kind that may grow travels as a
/// string, so a grain a server does not offer is refused by name rather than
/// failing to decode. Pure: a client aligns a range with the arithmetic the
/// server checks it with.
module FactPeriodGrain =

    /// The table's own periods, one head per point: what a request naming no
    /// grain reads.
    [<Literal>]
    let Native = "native"

    /// Monday-aligned ISO weeks: `[Monday 00:00, the next Monday 00:00)`.
    [<Literal>]
    let IsoWeek = "isoWeek"

    /// Calendar months: `[the 1st 00:00, the next month's 1st 00:00)`.
    [<Literal>]
    let CalendarMonth = "calendarMonth"

    /// Every grain offered, `Native` first.
    let all: string list = [ Native; IsoWeek; CalendarMonth ]

    /// The grain a request reads at: the one it names, or `Native`.
    let ofRequest (grain: string option) : string = grain |> Option.defaultValue Native

    /// The bucket `[start, end)` of the coarser `grain` that holds `instant`;
    /// `None` for `Native` and for a grain not offered.
    let bucketOf (grain: string) (instant: DateTime) : (DateTime * DateTime) option =
        let day = instant.Date

        match grain with
        | IsoWeek ->
            let start = day.AddDays(-(float ((int day.DayOfWeek + 6) % 7)))
            Some(start, start.AddDays 7.0)
        | CalendarMonth ->
            let start = DateTime(day.Year, day.Month, 1, 0, 0, 0, instant.Kind)
            Some(start, start.AddMonths 1)
        | _ -> None

    /// The label of the bucket starting at `start`: `2026-W41` for an ISO week
    /// (numbered in the year its Thursday falls in), `2026-10` for a month;
    /// `None` for `Native`.
    let label (grain: string) (start: DateTime) : string option =
        let two (n: int) = (string n).PadLeft(2, '0')

        match grain with
        | IsoWeek ->
            let thursday = start.AddDays 3.0
            Some(sprintf "%d-W%s" thursday.Year (two ((thursday.DayOfYear - 1) / 7 + 1)))
        | CalendarMonth -> Some(sprintf "%d-%s" start.Year (two start.Month))
        | _ -> None

    /// The grain `grain` names over `[from, until)`, or the refusal naming what
    /// to repair: a grain not offered, or a range that does not start and end
    /// on the grain's bucket boundaries, with the aligned range to ask for. A
    /// partial bucket is never summed: it would read as a dip that is only a
    /// shorter week.
    let check (grain: string option) (from: DateTime) (until: DateTime) : Result<string, string> =
        let named = ofRequest grain

        if not (List.contains named all) then
            Error(
                sprintf
                    "The series names the period grain '%s'; the grains offered are %s."
                    named
                    (all |> List.map (sprintf "'%s'") |> String.concat ", ")
            )
        else
            match bucketOf named from, bucketOf named until with
            | Some(fromStart, _), Some(untilStart, untilEnd) when fromStart <> from || untilStart <> until ->
                Error(
                    sprintf
                        "A series at the period grain '%s' reads whole buckets, and %s..%s does not start and end on its bucket boundaries: ask for %s..%s."
                        named
                        (from.ToString "o")
                        (until.ToString "o")
                        (fromStart.ToString "o")
                        ((if untilStart = until then until else untilEnd).ToString "o")
                )
            | _ -> Ok named

/// One head a slice carries, as the server hands it to the encoder after
/// the gate: the cell's identity and position always, its value only when
/// the gate admitted it.
type FactSliceCell = {
    /// The metric the head is a fact of.
    Metric: string
    /// The fact's id.
    FactId: string
    /// The readable subject (`hierarchy/member>member`).
    Subject: string
    /// The subject's member ids from the hierarchy root.
    SubjectPath: string list
    /// Start of the period (inclusive).
    PeriodFrom: DateTime
    /// End of the period (exclusive).
    PeriodTo: DateTime
    /// The period's label, when it has one.
    PeriodLabel: string option
    /// The scalar value. `None` when withheld, or when the value is not a
    /// scalar.
    Value: decimal option
    /// The value rendered with the metric's display format. `None` when
    /// withheld.
    Rendering: string option
    /// When the fact was asserted.
    AsOf: DateTime
    /// `fresh` or `stale`.
    Freshness: string
    /// The policy that withheld the cell, when the gate did.
    WithheldPolicy: string option
    /// The head's 1-based position in its metric's ranking, largest first
    /// (ties by fact id) — the drill-down's `TopOfRanking` order over the
    /// whole slice. `None` when the value is not comparable. Existence-
    /// level, like a drill-down row's rank: a withheld head keeps it.
    RankDescending: int option
    /// The same, smallest first — the `BottomOfRanking` order.
    RankAscending: int option
}

/// What a subject level's column would collide with in a slice. A level
/// column is named by its level and never renamed, so a collision refuses
/// the declaration (`FactBrowseSlice.levelCollisions`).
[<RequireQualifiedAccess>]
type FactSliceLevelCollision =
    /// A column every slice carries (`row`, `subject`, `subject_path`, the
    /// period columns).
    | FixedColumn of level: string
    /// A metric's value column, or a column under it (`m/…`).
    | MetricColumn of level: string * metric: string
    /// An earlier level of the same name.
    | RepeatedLevel of level: string

/// The view slice's layout, its codec, and the local reads
/// over it: the drill-down page and the series as `Fuaran.Compute`
/// `Transform` pipelines evaluated over the prepared slice. Fable-safe, so
/// the client and a .NET test evaluate the same pipelines.
///
/// **Layout.** One row per (subject, period), in subject-path then period
/// order; the fixed columns with one column per subject level after
/// `subject_path`, then eight per metric `m`:
///
/// | Column | Type | Holds |
/// |---|---|---|
/// | `row` | int | the row's position in that order |
/// | `subject` | string | the readable subject |
/// | `subject_path` | string | the member ids joined by `>` |
/// | one per level `l`, root first | string | the subject's member id at `l`, or null when the row sits above `l` |
/// | `period_from` / `period_to` | timestamp (ns) | the period |
/// | `period_label` | string | its label, or null |
/// | `m` | decimal | the value, or null (withheld, non-scalar, absent) |
/// | `m/fact_id` | string | the head's fact id, or null when the row has no `m` head |
/// | `m/as_of` | timestamp (ns) | when it was asserted |
/// | `m/freshness` | string | `fresh` or `stale` |
/// | `m/rendering` | string | the rendered value, or null when withheld |
/// | `m/withheld` | string | the withholding policy, or null |
/// | `m/rank_desc` / `m/rank_asc` | int | the ranking positions, or null |
module FactBrowseSlice =

    open Fuaran.Core
    open Fuaran.Compute

    /// The row-position column.
    [<Literal>]
    let RowColumn = "row"

    /// The readable-subject column.
    [<Literal>]
    let SubjectColumn = "subject"

    /// The joined subject-path column.
    [<Literal>]
    let PathColumn = "subject_path"

    /// The period-start column.
    [<Literal>]
    let FromColumn = "period_from"

    /// The period-end column.
    [<Literal>]
    let ToColumn = "period_to"

    /// The period-label column.
    [<Literal>]
    let LabelColumn = "period_label"

    /// The name of one of metric `metric`'s columns (`""` is the value).
    let metricColumn (metric: string) (part: string) : string =
        if part = "" then metric else metric + "/" + part

    /// The columns every slice carries, in layout order.
    let fixedColumns: string list = [ RowColumn; SubjectColumn; PathColumn; FromColumn; ToColumn; LabelColumn ]

    /// The subject levels a table's slice carries as columns: its
    /// hierarchy's levels (`hierarchyLevels`, root first) down to and
    /// including the table's own `level`. Each column is named by its level.
    /// None when `level` is not one of the hierarchy's.
    let tableLevels (hierarchyLevels: string list) (level: string) : string list =
        match List.tryFindIndex (fun l -> l = level) hierarchyLevels with
        | Some i -> List.truncate (i + 1) hierarchyLevels
        | None -> []

    /// Each level in `levels` whose column would take a name the slice gives
    /// another column, in level order: a fixed column, a metric's value or a
    /// column under it (`m/…`, which every read of the slice attributes to
    /// metric `m`), or an earlier level of the same name.
    let levelCollisions (levels: string list) (metrics: string list) : FactSliceLevelCollision list =
        levels
        |> List.mapi (fun i level ->
            if List.contains level fixedColumns then
                Some(FactSliceLevelCollision.FixedColumn level)
            elif List.contains level (List.truncate i levels) then
                Some(FactSliceLevelCollision.RepeatedLevel level)
            else
                metrics
                |> List.tryFind (fun m -> level = m || level.StartsWith(m + "/", System.StringComparison.Ordinal))
                |> Option.map (fun m -> FactSliceLevelCollision.MetricColumn(level, m)))
        |> List.choose id

    /// One sentence naming a collision.
    let describeCollision (collision: FactSliceLevelCollision) : string =
        match collision with
        | FactSliceLevelCollision.FixedColumn level ->
            sprintf "subject level '%s' would name a column every slice already carries" level
        | FactSliceLevelCollision.MetricColumn(level, metric) ->
            sprintf "subject level '%s' would name a column of metric '%s'" level metric
        | FactSliceLevelCollision.RepeatedLevel level -> sprintf "subject level '%s' is declared twice" level

    let private instantType = TimestampType TimeUnit.Nanoseconds

    // ── Instants ─────────────────────────────────────────────────

    /// An instant as the columnar strand's canonical timestamp text. The
    /// value's ticks are written as they stand, whatever its `Kind`, so the
    /// instant read back has the same ticks the server's views carry.
    let timestampText (t: DateTime) : string =
        let ticksPerSecond = 10000000L
        let fraction = t.Ticks % ticksPerSecond
        let whole = DateTime(t.Ticks - fraction)

        let head =
            sprintf
                "%04d-%02d-%02dT%02d:%02d:%02d"
                whole.Year
                whole.Month
                whole.Day
                whole.Hour
                whole.Minute
                whole.Second

        if fraction = 0L then
            head + "Z"
        else
            head + "." + (sprintf "%07d" fraction).TrimEnd '0' + "Z"

    /// The instant a canonical timestamp text names.
    let parseTimestamp (text: string) : DateTime =
        let part (start: int) (length: int) = int (text.Substring(start, length))

        let whole =
            DateTime(part 0 4, part 5 2, part 8 2, part 11 2, part 14 2, part 17 2, DateTimeKind.Utc)

        if text.Length > 20 && text.[19] = '.' then
            let digits = text.Substring(20, text.Length - 21)
            let ticks = (digits + "0000000").Substring(0, 7)
            whole.AddTicks(int64 ticks)
        else
            whole

    // ── Decimals ─────────────────────────────────────────────────

    let private decimalCell (d: decimal) : Cell =
#if FABLE_COMPILER
        let text = string d
#else
        let text = d.ToString(System.Globalization.CultureInfo.InvariantCulture)
#endif
        Cell.decimal text |> Option.defaultValue Null

    /// A decimal cell's text as a number, the way the slice's reads parse it.
    let parseDecimal (text: string) : decimal =
#if FABLE_COMPILER
        System.Decimal.Parse text
#else
        System.Decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture)
#endif

    /// Whether `spec` is a standard numeric specifier: one letter, then
    /// nothing or ASCII digits alone (`C`, `C0`, `n2`; never `C 2`, `C+2` or
    /// `CHF #,##0`, which are custom formats).
    let private isStandardSpecifier (spec: string) : bool =
        not (isNull spec)
        && spec.Length >= 1
        && System.Char.IsLetter spec.[0]
        && spec.Substring 1 |> Seq.forall (fun c -> c >= '0' && c <= '9')

    /// A figure the slice derives (the population mean) rendered with a
    /// metric's display format, which names no unit. On .NET it is
    /// `d.ToString(format, InvariantCulture)`, the format passed exactly as
    /// given, except that the standard currency specifier (`C` or `c`, then
    /// nothing or digits alone) reads as `N` with the same digits: with no
    /// currency to read, a currency format shows the number and no symbol,
    /// never the invariant culture's `¤`. A custom format that opens with a
    /// `C` (`CHF #,##0`) is a custom format, passed unchanged. Under Fable,
    /// whose decimal has no format support, the standard specifiers `N<k>`,
    /// `F<k>`, `C<k>` and `P<k>` (and the blank format) are rendered to the
    /// same text, rounding half away from zero as .NET does; any other
    /// format, a custom one included, renders the decimal verbatim.
    let renderDerived (format: string) (d: decimal) : string =
#if FABLE_COMPILER
        let precision (spec: string) =
            if not (isStandardSpecifier spec) then
                None
            elif spec.Length = 1 then
                Some 2
            else
                match System.Int32.TryParse(spec.Substring 1) with
                | true, k when k >= 0 && k <= 20 -> Some k
                | _ -> None

        let groupThousands (digits: string) : string =
            let n = digits.Length

            digits
            |> Seq.mapi (fun i c ->
                if i > 0 && (n - i) % 3 = 0 then
                    "," + string c
                else
                    string c)
            |> String.concat ""

        let fixedPoint (grouped: bool) (k: int) (value: decimal) =
            // Half away from zero, by hand: Fable's decimal rounding ignores the
            // MidpointRounding argument and always rounds half to even.
            let scale = pown 10m k
            let scaled = abs value * scale
            let whole = System.Math.Floor scaled
            let magnitude = (if scaled - whole >= 0.5m then whole + 1m else whole) / scale

            let text = string magnitude

            let integral, fraction =
                match text.IndexOf '.' with
                | -1 -> text, ""
                | i -> text.Substring(0, i), text.Substring(i + 1)

            let integral = if grouped then groupThousands integral else integral
            let fraction = (fraction + String.replicate k "0").Substring(0, k)
            let body = if k = 0 then integral else integral + "." + fraction
            if value < 0m && magnitude <> 0m then "-" + body else body

        let spec = if isNull format then "" else format.Trim()

        if spec = "" then
            string d
        else
            match spec.[0], precision spec with
            | ('N' | 'n' | 'C' | 'c'), Some k -> fixedPoint true k d
            | ('F' | 'f'), Some k -> fixedPoint false k d
            | ('P' | 'p'), Some k -> fixedPoint true k (d * 100m) + " %"
            | _ -> string d
#else
        if System.String.IsNullOrWhiteSpace format then
            d.ToString System.Globalization.CultureInfo.InvariantCulture
        else
            let spec =
                if isStandardSpecifier format && (format.[0] = 'C' || format.[0] = 'c') then
                    "N" + format.Substring 1
                else
                    format

            d.ToString(spec, System.Globalization.CultureInfo.InvariantCulture)
#endif

    // ── The codec ────────────────────────────────────────────────

    let private columnError (e: ColumnError) : string =
        "The slice could not be encoded: " + ColumnCodec.errorString e

    let private optStr (v: string option) : Cell =
        match v with
        | Some s -> Str s
        | None -> Null

    let private optInt (v: int option) : Cell =
        match v with
        | Some i -> Int i
        | None -> Null

    /// Build the slice's table from the gated heads: one row per (subject,
    /// period), in subject-path then period order, one column per subject
    /// level in `levels` (root first, `tableLevels`), and one column group per
    /// metric in `metrics`' order. A head whose metric is not in `metrics`
    /// is ignored; two heads of one metric on one row keep the later
    /// `AsOf`. A level whose column collides with another
    /// (`levelCollisions`) is refused, never renamed.
    let buildWithLevels
        (levels: string list)
        (metrics: string list)
        (cells: FactSliceCell list)
        : Result<Table, string> =
        let rows =
            cells
            |> List.filter (fun c -> List.contains c.Metric metrics)
            |> List.groupBy (fun c -> c.SubjectPath, c.PeriodFrom, c.PeriodTo)
            |> List.sortBy fst
            |> List.map (fun (_, group) ->
                let byMetric =
                    group
                    |> List.groupBy _.Metric
                    |> List.map (fun (m, heads) -> m, heads |> List.maxBy _.AsOf)
                    |> Map.ofList

                List.head group, byMetric)

        let column (name: string) (ty: ColumnType) (cells: Cell list) =
            Column.ofCells name ty cells |> Result.map (fun c -> Field.create name ty, c)

        let fixedColumn (name: string) (ty: ColumnType) (cellOf: FactSliceCell -> Cell) =
            column name ty (rows |> List.map (fst >> cellOf))

        let metricColumns (m: string) =
            let head (name: string) (ty: ColumnType) (cellOf: FactSliceCell -> Cell) =
                rows
                |> List.map (fun (_, byMetric: Map<string, FactSliceCell>) ->
                    match byMetric.TryFind m with
                    | Some c -> cellOf c
                    | None -> Null)
                |> column (metricColumn m name) ty

            [
                head "" DecimalType (fun c -> c.Value |> Option.map decimalCell |> Option.defaultValue Null)
                head "fact_id" StringType (fun c -> Str c.FactId)
                head "as_of" instantType (fun c -> Timestamp(timestampText c.AsOf))
                head "freshness" StringType (fun c -> Str c.Freshness)
                head "rendering" StringType (fun c -> optStr c.Rendering)
                head "withheld" StringType (fun c -> optStr c.WithheldPolicy)
                head "rank_desc" IntType (fun c -> optInt c.RankDescending)
                head "rank_asc" IntType (fun c -> optInt c.RankAscending)
            ]

        let all =
            [
                column RowColumn IntType (rows |> List.mapi (fun i _ -> Int i))
                fixedColumn SubjectColumn StringType (fun c -> Str c.Subject)
                fixedColumn PathColumn StringType (fun c -> Str(String.concat ">" c.SubjectPath))
                yield!
                    levels
                    |> List.mapi (fun depth level ->
                        fixedColumn level StringType (fun c ->
                            List.tryItem depth c.SubjectPath |> Option.map Str |> Option.defaultValue Null))
                fixedColumn FromColumn instantType (fun c -> Timestamp(timestampText c.PeriodFrom))
                fixedColumn ToColumn instantType (fun c -> Timestamp(timestampText c.PeriodTo))
                fixedColumn LabelColumn StringType (fun c -> optStr c.PeriodLabel)
            ]
            @ List.collect metricColumns metrics

        match
            levelCollisions levels metrics,
            all
            |> List.tryPick (fun r ->
                match r with
                | Error e -> Some e
                | Ok _ -> None)
        with
        | collision :: _, _ -> Error("The slice could not be built: " + describeCollision collision + ".")
        | [], Some e -> Error(columnError e)
        | [], None ->
            let pairs =
                all
                |> List.choose (fun r ->
                    match r with
                    | Ok p -> Some p
                    | Error _ -> None)

            let table = {
                Schema = pairs |> List.map fst
                Columns = pairs |> List.map snd
            }

            match Table.validate table with
            | Error e -> Error(columnError e)
            | Ok() -> Ok table

    /// `buildWithLevels` with no subject level columns: the layout of a
    /// table whose hierarchy is not known to the reader.
    let build (metrics: string list) (cells: FactSliceCell list) : Result<Table, string> =
        buildWithLevels [] metrics cells

    /// A built table in the canonical codec.
    let encode (table: Table) : Result<string, string> =
        ColumnCodec.tryEncode (Embedded table) |> Result.mapError columnError

    /// The table a slice carries.
    let decode (slice: FactSlice) : Result<Table, string> =
        match ColumnCodec.decode slice.Table with
        | Ok(Embedded table) -> Ok table
        | Ok(Ref name) -> Error(sprintf "The slice names a source '%s' rather than carrying its rows." name)
        | Error e -> Error("The slice could not be decoded: " + ColumnCodec.errorString e)

    /// A slice decoded and prepared once, for every local read over it.
    type Held = {
        /// The slice as served.
        Slice: FactSlice
        /// Its table, prepared (`DataFrame.prepare`).
        Prepared: Prepared
    }

    /// Decode and prepare a slice.
    let hold (slice: FactSlice) : Result<Held, string> =
        decode slice
        |> Result.map (fun table -> {
            Slice = slice
            Prepared = DataFrame.prepare table
        })

    // ── Coverage: when a request can be answered locally ─────────

    let private isPrefixOf (prefix: string list) (path: string list) =
        List.length path >= List.length prefix
        && List.forall2 (=) prefix (List.truncate (List.length prefix) path)

    let private carries (slice: FactSlice) (metric: string) =
        slice.Metrics |> List.exists (fun m -> m.Metric = metric)

    /// Whether a drill-down request is answerable from the slice: same
    /// table, a metric it carries, a prefix inside its branch, and a slice
    /// over every period (the drill-down has no period range). A slice holds
    /// current heads, so a request read as of a day is never answerable
    /// from one.
    let coversRows (slice: FactSlice) (query: FactRowQuery) : bool =
        query.AsOfDay.IsNone
        && slice.TableId = query.TableId
        && carries slice query.Metric
        && isPrefixOf slice.SubjectPrefix query.SubjectPrefix
        && slice.PeriodFrom = FactBrowseApi.AllPeriodsFrom
        && slice.PeriodTo = FactBrowseApi.AllPeriodsTo

    /// Whether a series request is answerable from the slice: same table, a
    /// metric it carries, a prefix inside its branch, a period range inside
    /// its own, and the table's own level and periods. A view-sourced request,
    /// and one at a coarser period grain, are never answerable from a slice.
    let coversSeries (slice: FactSlice) (query: FactSeriesQuery) : bool =
        query.View.IsNone
        && FactPeriodGrain.ofRequest query.Grain = FactPeriodGrain.Native
        && slice.TableId = query.TableId
        && carries slice query.Metric
        && isPrefixOf slice.SubjectPrefix query.SubjectPrefix
        && query.PeriodFrom >= slice.PeriodFrom
        && query.PeriodTo <= slice.PeriodTo
        && query.SubjectLevel |> Option.forall (fun level -> level = slice.Level)

    // ── The pipelines ────────────────────────────────────────────

    let private notNull (column: string) = Not(IsNull(Col column))

    /// The rows under a subject prefix — the branch filter.
    let branchFilter (prefix: string list) : Transform list =
        match prefix with
        | [] -> []
        | _ ->
            let joined = String.concat ">" prefix

            [
                Filter(
                    Binary(
                        Or,
                        Binary(Eq, Col PathColumn, Lit(Str joined)),
                        Binary(StartsWith, Col PathColumn, Lit(Str(joined + ">")))
                    )
                )
            ]

    /// The population a drill-down ranks: the rows holding a head of the
    /// metric, under the prefix.
    let population (metric: string) (prefix: string list) : Transform list =
        Filter(notNull (metricColumn metric "fact_id")) :: branchFilter prefix

    let private rankColumnOf (metric: string) (direction: FactRowDirection) =
        match direction with
        | TopOfRanking -> metricColumn metric "rank_desc"
        | BottomOfRanking -> metricColumn metric "rank_asc"

    /// The column the ranking window numbers its rows in.
    [<Literal>]
    let RankColumn = "rank"

    /// The drill-down's ranking window: the population's comparable heads
    /// ordered by the slice's ranking position, numbered 1… under the
    /// prefix, and cut to ranks `(fromRank, toRank]`.
    let rankingWindow (query: FactRowQuery) (fromRank: int) (toRank: int) : Transform list =
        let rankBy = rankColumnOf query.Metric query.Direction

        population query.Metric query.SubjectPrefix
        @ [
            Filter(notNull rankBy)
            Window {
                PartitionBy = []
                OrderBy = [ rankBy, Asc ]
                Fn = RowNumber
                Of = rankBy
                As = RankColumn
            }
            Filter(
                Binary(And, Binary(Gt, Col RankColumn, Lit(Int fromRank)), Binary(Le, Col RankColumn, Lit(Int toRank)))
            )
            Sort [ Slot.Lit RankColumn, Asc ]
        ]

    /// The series' points: the rows holding a head of the metric, under
    /// the prefix, whose period overlaps the range, in subject-path then
    /// period order.
    let seriesPoints (query: FactSeriesQuery) : Transform list =
        population query.Metric query.SubjectPrefix
        @ [
            Filter(
                Binary(
                    And,
                    Binary(Lt, Col FromColumn, Lit(Timestamp(timestampText query.PeriodTo))),
                    Binary(Gt, Col ToColumn, Lit(Timestamp(timestampText query.PeriodFrom)))
                )
            )
            Sort [ Slot.Lit RowColumn, Asc ]
        ]

    let private evaluate (held: Held) (pipeline: Transform list) : Result<Table, string> =
        DataFrame.evalPrepared (fun name -> Error(UnresolvedSource name)) Map.empty pipeline held.Prepared
        |> Result.mapError (fun e -> sprintf "A local read over the slice failed: %A" e)

    /// One answered table's rows, as a cell reader per column name.
    let private rowsOf (table: Table) : (string -> Cell) list =
        let columns =
            table.Columns
            |> List.map (fun c -> c.Name, Array.ofList (Column.toCells c))
            |> Map.ofList

        List.init (Table.rowCount table) (fun i -> fun name -> columns.[name].[i])

    let private str (cell: Cell) : string option =
        match cell with
        | Str s -> Some s
        | Null
        | Int _
        | Int64 _
        | Float _
        | Decimal _
        | Bool _
        | Date _
        | Timestamp _ -> None

    let private instant (cell: Cell) : DateTime =
        match cell with
        | Timestamp t -> parseTimestamp t
        | Null
        | Int _
        | Int64 _
        | Float _
        | Decimal _
        | Bool _
        | Str _
        | Date _ -> DateTime.MinValue

    let private pathOf (cell: Cell) : string list =
        match str cell with
        | None
        | Some "" -> []
        | Some text -> text.Split '>' |> List.ofArray

    let private withheldCounts (policies: string list) : FactWithheldCount list =
        policies
        |> List.countBy id
        |> List.sortBy fst
        |> List.map (fun (policyRef, count) -> { PolicyRef = policyRef; Count = count })

    let private sliceMetricOf (slice: FactSlice) (metric: string) : FactSliceMetric option =
        slice.Metrics |> List.tryFind (fun m -> m.Metric = metric)

    let private displayFormatOf (slice: FactSlice) (metric: string) : string =
        sliceMetricOf slice metric
        |> Option.map _.DisplayFormat
        |> Option.defaultValue ""

    let private rollUpOf (slice: FactSlice) (metric: string) : string =
        sliceMetricOf slice metric
        |> Option.map _.RollUp
        |> Option.defaultValue FactRollUp.Undeclared

    /// The whole number `column`'s cell states: a count or a rank, which the
    /// page carries in 32 bits. One outside them is refused by its column's
    /// name, never truncated; a cell that states none is 0.
    let private wholeOf (column: string) (cell: Cell) : Result<int, string> =
        match cell with
        | Int i -> Ok i
        | Int64 i when i >= int64 System.Int32.MinValue && i <= int64 System.Int32.MaxValue -> Ok(int i)
        | Int64 i -> Error(sprintf "The slice's '%s' is %s, which a 32-bit count cannot carry." column (string i))
        | Float f -> Ok(int f)
        | Decimal text -> Ok(int (parseDecimal text))
        | Null
        | Bool _
        | Str _
        | Date _
        | Timestamp _ -> Ok 0

    /// A metric column's figure, exactly. A slice holds its figures as
    /// decimals; an integer column a slice carries is read at either width,
    /// and no figure is read from a float.
    let private figureOf (cell: Cell) : decimal option =
        match cell with
        | Decimal text -> Some(parseDecimal text)
        | Int i -> Some(decimal i)
        | Int64 i -> Some(decimal i)
        | Null
        | Float _
        | Bool _
        | Str _
        | Date _
        | Timestamp _ -> None

    let private traverse (f: 'a -> Result<'b, string>) (items: 'a list) : Result<'b list, string> =
        let folder item acc =
            acc |> Result.bind (fun rest -> f item |> Result.map (fun b -> b :: rest))

        List.foldBack folder items (Ok [])

    /// The population summary's aggregate: one row of counts, coverage and
    /// the value total over a drill-down's population, so a page never
    /// materialises the population it summarises.
    let summaryAggregate (metric: string) (prefix: string list) : Transform list =
        let col part = metricColumn metric part

        population metric prefix
        @ [
            Derive("is_fresh", Case([ Binary(Eq, Col(col "freshness"), Lit(Str "fresh")), Lit(Int 1) ], Lit(Int 0)))
            GroupBy(
                [],
                [
                    {
                        Name = "facts"
                        Fn = Count
                        Of = col "fact_id"
                        Weight = None
                    }
                    {
                        Name = "subjects"
                        Fn = CountDistinct
                        Of = SubjectColumn
                        Weight = None
                    }
                    {
                        Name = "comparable"
                        Fn = Count
                        Of = col "rank_asc"
                        Weight = None
                    }
                    {
                        Name = "withheld"
                        Fn = Count
                        Of = col "withheld"
                        Weight = None
                    }
                    {
                        Name = "fresh"
                        Fn = Sum
                        Of = "is_fresh"
                        Weight = None
                    }
                    {
                        Name = "from"
                        Fn = Min
                        Of = FromColumn
                        Weight = None
                    }
                    {
                        Name = "to"
                        Fn = Max
                        Of = ToColumn
                        Weight = None
                    }
                    {
                        Name = "total"
                        Fn = Sum
                        Of = col ""
                        Weight = None
                    }
                ]
            )
        ]

    /// The head at one end of a drill-down's ranking (its rendering is the
    /// summary's minimum or maximum).
    let rankingEnd (metric: string) (prefix: string list) (rankPart: string) : Transform list =
        let rankBy = metricColumn metric rankPart

        population metric prefix
        @ [
            Filter(notNull rankBy)
            Sort [ Slot.Lit rankBy, Asc ]
            Limit(Slot.Lit 1, Slot.Lit 0)
        ]

    /// The population summary over the slice's matched heads. Counts,
    /// coverage and freshness are existence-level and always ride. The
    /// magnitudes ride only when no matched head is withheld — stricter
    /// than the server read, which withholds them only when a head in the
    /// ranking up to the page's end is: the slice never holds a withheld
    /// value to fold in.
    let private summary (held: Held) (metric: string) (prefix: string list) : Result<int * FactPopulationView, string> =
        let slice = held.Slice

        evaluate held (summaryAggregate metric prefix)
        |> Result.bind (fun aggregate ->
            let row = rowsOf aggregate |> List.tryHead

            let read name =
                row |> Option.map (fun r -> r name) |> Option.defaultValue Null

            [ "facts"; "comparable"; "withheld"; "fresh"; "subjects" ]
            |> traverse (fun name -> read name |> wholeOf name |> Result.map (fun count -> name, count))
            |> Result.map Map.ofList
            |> Result.bind (fun counts ->
                let facts = counts.["facts"]
                let comparable = counts.["comparable"]
                let withheld = counts.["withheld"] > 0
                let fresh = counts.["fresh"]

                let extreme (rankPart: string) =
                    if withheld || comparable = 0 then
                        Ok None
                    else
                        evaluate held (rankingEnd metric prefix rankPart)
                        |> Result.map (fun t ->
                            rowsOf t
                            |> List.tryHead
                            |> Option.bind (fun r -> str (r (metricColumn metric "rendering"))))

                extreme "rank_asc"
                |> Result.bind (fun minimum ->
                    extreme "rank_desc"
                    |> Result.map (fun maximum ->
                        let mean =
                            if withheld || comparable = 0 then
                                None
                            else
                                figureOf (read "total")
                                |> Option.map (fun total ->
                                    renderDerived (displayFormatOf slice metric) (total / decimal comparable))

                        comparable,
                        {
                            SubjectCount = if facts = 0 then 0 else counts.["subjects"]
                            FactCount = facts
                            ComparableCount = comparable
                            NonComparableCount = facts - comparable
                            PeriodFrom = if facts = 0 then None else Some(instant (read "from"))
                            PeriodTo = if facts = 0 then None else Some(instant (read "to"))
                            FreshCount = fresh
                            StaleCount = facts - fresh
                            Methods =
                                if facts = 0 then
                                    []
                                else
                                    [
                                        {
                                            Method = slice.Method
                                            FactCount = facts
                                        }
                                    ]
                            Minimum = minimum
                            Maximum = maximum
                            Mean = mean
                            ValueStatisticsWithheld = withheld
                        }))))

    /// One drill-down page answered from the slice: the same rows, order,
    /// ranks, withheld counts and paging flags `QueryRows` serves for the
    /// request (with the page clamps applied the same way). Its population
    /// summary is the slice's own (see `summary`).
    let rowPage (held: Held) (request: FactRowQuery) : Result<FactRowPage, string> =
        let slice = held.Slice
        let size = FactBrowseApi.clampPageSize request.PageSize
        let index = FactBrowseApi.clampPage request.Page
        let windowStart = index * size
        let windowEnd = windowStart + size
        let ceiling = slice.RankCeiling
        let topK = max 1 (min windowEnd ceiling)
        let col part = metricColumn request.Metric part

        summary held request.Metric request.SubjectPrefix
        |> Result.bind (fun (rankedCount, population) ->
            evaluate held (rankingWindow request windowStart topK)
            |> Result.bind (fun window ->
                let windowRows = rowsOf window

                windowRows
                |> List.filter (fun r -> (str (r (col "withheld"))).IsNone)
                |> traverse (fun r -> wholeOf RankColumn (r RankColumn) |> Result.map (fun rank -> rank, r))
                |> Result.map (fun ranked ->
                    let truncated = rankedCount > topK
                    let withheld = windowRows |> List.choose (fun r -> str (r (col "withheld")))

                    {
                        TableId = slice.TableId
                        Metric = request.Metric
                        Direction = request.Direction
                        SubjectPrefix = request.SubjectPrefix
                        Page = index
                        PageSize = size
                        MaxPageSize = FactBrowseApi.MaxPageSize
                        RankCeiling = ceiling
                        Rows =
                            ranked
                            |> List.map (fun (rank, r) -> {
                                Rank = rank
                                FactId = str (r (col "fact_id")) |> Option.defaultValue ""
                                Subject = str (r SubjectColumn) |> Option.defaultValue ""
                                SubjectPath = pathOf (r PathColumn)
                                Rendering = str (r (col "rendering")) |> Option.defaultValue ""
                                PeriodFrom = instant (r FromColumn)
                                PeriodTo = instant (r ToColumn)
                                PeriodLabel = str (r LabelColumn)
                                AsOf = instant (r (col "as_of"))
                                Freshness = str (r (col "freshness")) |> Option.defaultValue ""
                            })
                        WithheldCount = List.length withheld
                        Withheld = withheldCounts withheld
                        HasMore = truncated && windowEnd < ceiling
                        ReachedRankCeiling = truncated && windowEnd >= ceiling
                        Population = population
                    })))

    /// One series answered from the slice: the same points, order, withheld
    /// marks and cap refusal `QuerySeries` serves for the request. A
    /// view-sourced request is refused: only `QuerySeries` evaluates a view.
    /// So is one at a coarser period grain: only `QuerySeries` sums buckets.
    let series (held: Held) (request: FactSeriesQuery) : Result<FactSeries, string> =
        let slice = held.Slice
        let cap = FactBrowseApi.clampSeriesPoints request.MaxPoints
        let col part = metricColumn request.Metric part

        match request.View with
        | Some view ->
            Error(
                sprintf
                    "The series reads view '%s', which a table slice cannot answer: read it through QuerySeries."
                    view.ViewId
            )
        | None when FactPeriodGrain.ofRequest request.Grain <> FactPeriodGrain.Native ->
            Error(
                sprintf
                    "The series asks for the period grain '%s', which a slice of the table's own periods cannot answer: read it through QuerySeries."
                    (FactPeriodGrain.ofRequest request.Grain)
            )
        | None when request.PeriodFrom >= request.PeriodTo ->
            Error(FactBrowseApi.periodRangeRefusal request.PeriodFrom request.PeriodTo)
        | None ->
            evaluate held (seriesPoints request)
            |> Result.bind (fun table ->
                let rows = rowsOf table

                if List.length rows > cap then
                    Error(FactBrowseApi.seriesCapRefusal (List.length rows) cap)
                else
                    let withheld = rows |> List.choose (fun r -> str (r (col "withheld")))

                    Ok {
                        TableId = slice.TableId
                        Metric = request.Metric
                        SubjectPrefix = request.SubjectPrefix
                        SubjectLevel = slice.Level
                        PeriodFrom = request.PeriodFrom
                        PeriodTo = request.PeriodTo
                        DisplayFormat = displayFormatOf slice request.Metric
                        RollUp = rollUpOf slice request.Metric
                        Points =
                            rows
                            |> List.map (fun r ->
                                let isWithheld = (str (r (col "withheld"))).IsSome

                                {
                                    Subject = str (r SubjectColumn) |> Option.defaultValue ""
                                    SubjectPath = pathOf (r PathColumn)
                                    PeriodFrom = instant (r FromColumn)
                                    PeriodTo = instant (r ToColumn)
                                    PeriodLabel = str (r LabelColumn)
                                    Value = if isWithheld then None else figureOf (r (col ""))
                                    Rendering = if isWithheld then None else str (r (col "rendering"))
                                    FactId = str (r (col "fact_id")) |> Option.defaultValue ""
                                    AsOf = instant (r (col "as_of"))
                                    Freshness = str (r (col "freshness")) |> Option.defaultValue ""
                                    Withheld = isWithheld
                                })
                        MaxPoints = cap
                        WithheldCount = List.length withheld
                        Withheld = withheldCounts withheld
                        View = None
                        Grain = FactPeriodGrain.Native
                    })