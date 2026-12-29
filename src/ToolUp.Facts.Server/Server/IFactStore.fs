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
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── IFactStore ──────────────────────────────────────────────────────
//
// The server-side, team-scoped surface over the bitemporal fact base.
// Append-only: `Assert` never mutates — a changed input supersedes the
// current lineage head with a *derived* edge; an identical tuple is
// idempotent (content-addressed). Reads honour law L4 visibility
// (`AsOf`), and supersession chains are walkable.
//
// **Six portability rules (GP 12).**
//  1. Identity by value — `ResolvedScope` values, `string` fact ids,
//     domain records; no live handles.
//  2. Async at every boundary — every method returns `Async<_>`.
//  3. Retry / failure as data — every member returns
//     `Result<_, FactStoreError>`; no `OnFailure` callbacks.
//  4. Stateless between calls — no per-call state survives on the store;
//     every read recomputes from the backing store.
//  5. No cross-shard ordering — ordering is only meaningful within one
//     `scopeId` (the shard key); the store promises none across scopes.
//  6. Precision at the lower bound — transaction time (`AsOf`) is stamped
//     at second precision from the store's injected clock; callers must
//     not assume sub-second `AsOf` ordering.
//
// **`AssertBatch` is held to the same six**, and two of them
// decided its shape rather than merely permitting it:
//
//  - *Rule 3 (retry / failure as data).* A batch that cannot be asserted
//    returns `Error` naming the offending drafts by position — never a
//    throw, never a partial `Ok` a caller has to diff against its own
//    input to interpret. Malformed drafts are rejected BEFORE any write,
//    so the batch is genuinely the atom a producer retries.
//  - *Rule 5 (no cross-shard ordering).* A batch is scoped to ONE
//    `scopeId`, and its drafts are ordered only relative to each other:
//    the receipt's digest is taken in submission order because two
//    drafts in one lineage supersede in the order they were submitted,
//    but nothing is promised about ordering against a concurrent batch
//    in another scope.
//
// Rule 1 holds (drafts and receipts are values; ids are strings), rule 2
// holds (`Async<_>`), rule 4 holds (a batch carries no state past its
// own call — the lineage heads it derives against are read from the log
// at the start of the call and discarded at the end), and rule 6 is
// unchanged: the batch stamps `AsOf` from the same clock under the same
// strictly-increasing-within-a-lineage rule.

/// A subject branch — every subject instance in one hierarchy, optionally
/// under a path prefix and at one depth. The shape
/// `PopulationQuery` names its subject set in (`Hierarchy`, `PathPrefix`,
/// `Level`), and decided by the same predicate, so a fact read and a
/// population read never disagree on what "under this branch" means.
type SubjectBranch = {
    /// The subject hierarchy id (`SubjectRef.Hierarchy`).
    Hierarchy: string
    /// Admit only subjects whose `Path` starts with these segments. `None`
    /// (or an empty prefix) admits the whole hierarchy.
    PathPrefix: string list option
    /// Admit only subjects with this many `Path` segments (`0` is the
    /// hierarchy root). `None` admits every depth.
    Level: int option
}

/// Construction and the membership predicate of a subject branch.
module SubjectBranch =

    /// The whole of one hierarchy, every depth.
    let ofHierarchy (hierarchy: string) : SubjectBranch = {
        Hierarchy = hierarchy
        PathPrefix = None
        Level = None
    }

    /// Whether `subject` lies in `branch` — `PopulationQuery.matchesSubject`
    /// over the branch's three clauses, so the two reads share one decision.
    /// Partially apply it once per read: the predicate is built once.
    let matches (branch: SubjectBranch) : SubjectRef -> bool =
        let population = {
            PopulationQuery.create (MetricRef String.Empty) branch.Hierarchy with
                Level = branch.Level
                PathPrefix = branch.PathPrefix
        }

        PopulationQuery.matchesSubject population

/// Read filter for `IFactStore.Query`. Every clause is optional and
/// AND-combined; an all-`None` query returns every current fact in scope.
type FactQuery = {
    /// Restrict to one subject instance.
    Subject: SubjectRef option
    /// Restrict to the subject instances in one branch — the
    /// read of one brand, region or store across its members. AND-combined
    /// with `Subject` like every other clause and never exclusive with it:
    /// the two can always both be named, and a query naming a subject
    /// outside the branch matches nothing, as any two disjoint clauses do.
    /// `None` admits every subject.
    SubjectBranch: SubjectBranch option
    /// Restrict to one metric.
    Metric: MetricRef option
    /// Restrict to facts whose `Period` overlaps this extent.
    PeriodOverlaps: TemporalExtent option
    /// Restrict to one method's lineage — the explicit mechanism for
    /// picking one among *competing* facts (plan D19: several methods
    /// computing one metric is normal; the store never merges them).
    /// `None` defaults to the metric's registry-declared canonical method
    /// when one exists (`Fuaran.Facts.MetricDefinition.CanonicalMethod`);
    /// naming a method here always overrides that default, and a metric
    /// with no declaration surfaces every competing head as before.
    Method: MethodRef option
    /// Law L4 visibility instant — the fact base *as of* this transaction
    /// time. `None` = now (the current head of each lineage). `Some t`
    /// reconstructs "what we knew at `t`".
    AsOf: DateTime option
    /// Include superseded facts (full history per lineage). `false` (the
    /// default) returns only the current head visible at `AsOf`.
    IncludeSuperseded: bool
}

/// Construction helpers for the common query shapes.
module FactQuery =

    /// The empty query — every current fact in scope, visible now.
    let all: FactQuery = {
        Subject = None
        SubjectBranch = None
        Metric = None
        PeriodOverlaps = None
        Method = None
        AsOf = None
        IncludeSuperseded = false
    }

    /// Every current fact for one (subject, metric), visible now.
    let forSubjectMetric (subject: SubjectRef) (metric: MetricRef) : FactQuery = {
        all with
            Subject = Some subject
            Metric = Some metric
    }

    /// Reconstruct the fact base as of a transaction time (law L4).
    let asOf (t: DateTime) (q: FactQuery) : FactQuery = { q with AsOf = Some t }

    /// Whether the query's subject clauses — `Subject` and `SubjectBranch`
    /// — both admit `subject`. Every store filters by this, so the two
    /// clauses mean one thing everywhere.
    let admitsSubject (q: FactQuery) : SubjectRef -> bool =
        let inBranch =
            match q.SubjectBranch with
            | Some branch -> SubjectBranch.matches branch
            | None -> fun _ -> true

        fun subject -> (q.Subject |> Option.forall (fun s -> s = subject)) && inBranch subject

/// A queried fact annotated with its derived competition indicator
/// (GP 9 — selection is visible, never silent). Derived per
/// query from the current heads, never stored on any fact.
type FactWithCompetition = {
    Fact: Fact
    /// Method identities (`Fact.methodIdentity` strings) of the *other*
    /// current heads for this fact's (subject, metric, period) — the
    /// competing methods that also computed this quantity. Empty when the
    /// fact is uncontested; non-empty tells an answer surface to disclose
    /// that alternatives were computed (D19: competition is surfaced,
    /// never hidden — canonical selection picks a default, it does not
    /// erase the competitors).
    CompetingMethods: string list
}

/// The bitemporal, append-only, content-addressed fact base. Team-scoped
/// throughout (GP 4): a fact asserted in one scope is structurally
/// unreachable from another.
///
/// **One scope form.** Every member takes a `ResolvedScope` — the value the
/// platform's scope resolution minted, which is the only way to obtain one.
/// A request-path door holds the scope its request resolved to; a
/// platform-carried caller (a job, an import, a recompute, a sweep) carries
/// a `ScopeKey` across its persistence boundary and is handed the scope the
/// resolver re-minted at execution. No member takes a scope as a string, so
/// no caller can address a shard nobody resolved. The anonymous scope is a
/// shard like any other — never a wildcard.
///
/// **One error.** Every member answers `Result<_, FactStoreError>`. A storage
/// fault is `Error(StorageFault …)` on a read as on a write — never a shorter
/// answer, never an absent fact. A stored fact that does not read as its own
/// fact, or that is a fact other than the one its key names, is
/// `Error(IntegrityFault …)`, naming the key. An empty answer is `Ok []` /
/// `Ok None`.
type IFactStore =
    /// Assert a fact (law L1/L2/L3). Content-addressed: asserting an
    /// identical (subject, metric, period, method, inputHashes) returns
    /// the existing fact unchanged (idempotent). A fact with the same
    /// lineage key (subject, metric, period, method id) but changed inputs
    /// supersedes the current head — the `Supersedes` edge is derived and
    /// its `AsOf` strictly exceeds its predecessor's. A different method
    /// yields a *competing* fact (both current, never merged — D19).
    /// Returns the stored fact with `FactId` / `AsOf` / `Supersedes`
    /// populated. Every assert (and supersession) is audited (GP 6).
    abstract Assert: scope: ResolvedScope * draft: FactDraft -> Async<Result<Fact, FactStoreError>>

    /// Assert many drafts as one operation — the write-side twin of
    /// `QueryPopulation`. **Per-fact semantics are exactly `Assert`'s**: each
    /// draft gets its own content-addressed id, is idempotent against an
    /// identical stored tuple (L2), and derives its own supersession edge
    /// within its own lineage (L3) — including against an EARLIER DRAFT OF
    /// THE SAME BATCH, so a batch carrying two versions of one lineage
    /// settles exactly as two sequential `Assert`s would.
    ///
    /// What differs is cost and audit. Storage round trips are amortised
    /// across the batch, and the audit is **one summarised
    /// `FactBatchAsserted` row** carrying the receipt instead of a
    /// `FactAsserted` (plus `FactSuperseded`) pair per fact. GP 6 is
    /// unchanged in meaning: every assertion is still attributable —
    /// through the receipt's digest over the batch's full ordered
    /// disposition rather than through one row each.
    ///
    /// **A malformed batch commits nothing.** Every draft is checked for
    /// structural well-formedness (`FactDraft.defects`) BEFORE the first
    /// write, and one offender refuses the whole batch with
    /// `MalformedDrafts`, naming the offenders by position — the batch is
    /// the atom the producer retries, so it must decide before it starts.
    /// That pre-flight is **specific to this member**: `Assert` accepts any
    /// draft it accepted before batches existed (GP 11).
    ///
    /// A *storage* failure part-way through is a `StorageFault`, honest
    /// about what it leaves behind: facts already written stay written.
    /// There is no rollback in an append-only store, and none is needed,
    /// because re-running the identical batch is exact by content address
    /// (D1): the already-written drafts come back as idempotent skips and
    /// the rest complete.
    ///
    /// An empty draft list is `Ok BatchAssertReceipt.empty` with no
    /// write and no audit row — "nothing to do" is an answer.
    abstract AssertBatch:
        scope: ResolvedScope * drafts: FactDraft list -> Async<Result<BatchAssertReceipt, FactStoreError>>

    /// A fact by its content-addressed id: `Ok None` when the scope holds
    /// no such fact, `Error` when the store could not read it.
    abstract Get: scope: ResolvedScope * factId: string -> Async<Result<Fact option, FactStoreError>>

    /// Query the fact base under `query` (see `FactQuery`). Honours L4
    /// `AsOf` visibility and the competing-fact / supersession rules.
    /// A method-less query against a metric with a registry-declared
    /// canonical method returns the canonical lineage's head among the
    /// competitors; an explicit `Method` clause overrides, an
    /// `IncludeSuperseded` listing is untouched, and a metric with no
    /// declaration behaves exactly as before (GP 11).
    abstract Query: scope: ResolvedScope * query: FactQuery -> Async<Result<Fact list, FactStoreError>>

    /// `Query` with a derived competition annotation per returned fact:
    /// the method identities of the *other* current heads for the same
    /// (subject, metric, period), so an answer surface can disclose that
    /// alternatives were computed (GP 9 — selection is visible, never
    /// silent). Selection semantics are identical to `Query`.
    abstract QueryWithCompetition:
        scope: ResolvedScope * query: FactQuery -> Async<Result<FactWithCompetition list, FactStoreError>>

    /// The supersession chain a fact belongs to — every fact in its
    /// lineage from the earliest to the latest, ordered by `AsOf`
    /// ascending. A single-fact lineage returns just that fact; an unknown
    /// id returns the empty list. A chain whose links do not join is
    /// `IntegrityFault` (`FactIntegrity.chain`).
    abstract QuerySupersessionChain: scope: ResolvedScope * factId: string -> Async<Result<Fact list, FactStoreError>>

    /// The **cross-subject** read: rank one metric across a subject
    /// population and summarise what was ranked over. Resolves over the
    /// current heads visible at `PopulationQuery.AsOf` (law L4 — a
    /// superseded value never ranks), honours the D19 canonical /
    /// all-competing method selection, and clamps the ranking to
    /// `PopulationQuery.MaxTopK`: the answer is a ranking plus a summary,
    /// never the population.
    ///
    /// `Error(Refused …)` is a **typed refusal, not a failure** — the
    /// ordering could not be resolved (a `RegistryDirection` request against
    /// a metric that is unregistered or declared `Neutral`), so the store
    /// declines to invent a sort order (GP 9). An empty population is `Ok`
    /// with an empty ranking and the empty summary; "nothing matched" is an
    /// answer.
    abstract QueryPopulation:
        scope: ResolvedScope * query: PopulationQuery -> Async<Result<PopulationResult, FactStoreError>>

/// One current head as a row: what a fact store can say about a head without
/// reading the whole fact. `Member` is the decidable projection a population
/// step reads; `Disclosure` is carried because a fact's classification travels
/// with it from birth, and the browse's row-form gate judges the row by it;
/// `Label` and `Value` are what a series point needs beyond the member.
type FactSurfaceRow = {
    /// The head's member: its identity, subject, period, instant, method and
    /// magnitude, as `PopulationMember.ofFact` projects them.
    Member: PopulationMember
    /// `Disclosure.toString` of the head's classification.
    Disclosure: string
    /// The head's `Period.Label`.
    Label: string option
    /// The head's value. `Member.Magnitude` is `PopulationValue.comparable`
    /// of it.
    Value: FactValue
}

/// Construction for `FactSurfaceRow`.
module FactSurfaceRow =

    /// The row a fact is: the row a store answers for that fact as a head.
    let ofFact (f: Fact) : FactSurfaceRow = {
        Member = PopulationMember.ofFact f
        Disclosure = Disclosure.toString f.Disclosure
        Label = f.Period.Label
        Value = f.Value
    }

/// A fact store that can answer a fact query as rows, without reading the
/// facts: the browse's series and slice reads take this form when the store
/// offers it and the disclosure gate can judge rows
/// (`IHeldFactRowDisclosureGate`), and read through `IFactStore.Query`
/// otherwise. A decorator over a store that offers it does not, unless it
/// says so itself.
///
/// **The contract.** `Some rows` is exactly `Query`'s answer to the same
/// scope and query, a row for each fact (`FactSurfaceRow.ofFact`), in the same
/// order. `None` is "this store cannot answer this query identically from its
/// rows", and the caller reads facts: a store may decline any query, and the
/// browse asks only for one metric under one method, with no subject and no
/// superseded facts. A store may answer a fault met while reading rows with
/// `None`, so the fault is reported by the `Query` the caller falls back to.
type IFactSeriesRowRead =
    /// The rows `Query` would return as facts for `query`, in the same order;
    /// `None` when the store cannot answer it identically.
    abstract QuerySeriesRows: scope: ResolvedScope * query: FactQuery -> Async<FactSurfaceRow list option>

/// A series row read of several metrics in one call: the browse's slice read
/// takes this form when the store offers it, and asks `QuerySeriesRows` a
/// metric at a time otherwise. A store tells the browse it offers it by
/// implementing it; one that implements only `IFactSeriesRowRead` is read
/// per metric, as before.
///
/// **The contract.** `Some groups` holds one group per entry of `metrics`, in
/// that order, each the metric paired with exactly `QuerySeriesRows`'s answer
/// to `{ query with Metric = Some metric }`: `Query`'s facts for that metric
/// as rows, in `Query`'s order, so the caller splits the answer by metric
/// without sorting it again. `query.Metric` is not read. `None` is "this store
/// cannot answer every one of these queries identically from its rows", and
/// the caller asks per metric; a store may decline any call, and may answer a
/// fault met while reading with `None`.
type IFactSliceRowRead =
    inherit IFactSeriesRowRead

    /// The rows `QuerySeriesRows` would return for each of `metrics` under
    /// `query`, grouped by metric in the order named; `None` when the store
    /// cannot answer them all identically.
    abstract QuerySliceRows:
        scope: ResolvedScope * query: FactQuery * metrics: MetricRef list ->
            Async<(MetricRef * FactSurfaceRow list) list option>

/// How a bucketed row read groups a metric's heads: into the buckets of a
/// period grain, and to a subject level.
type FactBucketGrouping = {
    /// The period grain (`FactPeriodGrain`): `Native` keeps each head's own
    /// period as its bucket; `IsoWeek` and `CalendarMonth` group a head into
    /// the bucket its period starts in.
    Grain: string
    /// The subject depth to group to: a head's path truncated to this many
    /// members. `None` keeps each head's own subject.
    SubjectDepth: int option
}

/// Construction for `FactBucketGrouping`.
module FactBucketGrouping =

    /// Each head its own group: what a bucketed read at the defaults returns.
    let none: FactBucketGrouping = {
        Grain = FactPeriodGrain.Native
        SubjectDepth = None
    }

    /// Whether `grouping` sums any heads together: a coarser grain, or a
    /// subject level.
    let sums (grouping: FactBucketGrouping) : bool =
        grouping.Grain <> FactPeriodGrain.Native || grouping.SubjectDepth.IsSome

/// One head a bucket was summed from, as the disclosure gate judges it.
type FactBucketContributor = {
    /// The head's content-addressed id.
    FactId: string
    /// `Disclosure.toString` of the head's classification.
    Disclosure: string
}

/// One bucket of a bucketed row read: a metric's heads whose subjects share
/// the grouping's subject and whose periods fall in one bucket, summed by
/// the store.
type FactBucketRow = {
    /// The heads' subject, truncated to the grouping's depth.
    Subject: SubjectRef
    /// The bucket's start (inclusive): at the `Native` grain, the heads' own
    /// period start.
    PeriodFrom: DateTime
    /// The bucket's end (exclusive).
    PeriodTo: DateTime
    /// The bucket's label: `FactPeriodGrain.label` at a coarser grain, the
    /// heads' own period label at the `Native` grain.
    Label: string option
    /// The exact sum of the heads' values; `None` when one of them holds no
    /// number (`PopulationValue.comparable` is `None`).
    Sum: decimal option
    /// The oldest of the heads' `AsOf`.
    AsOf: DateTime
    /// Every head summed into the bucket, which the caller judges at the
    /// disclosure gate as it would judge the heads themselves.
    Contributors: FactBucketContributor list
}

/// A row read of a metric's heads summed by the store into the buckets of a
/// grouping: the browse's coarse-grain series and view-input reads take this
/// form when the store offers it and the disclosure gate can judge rows
/// (`IHeldFactRowDisclosureGate`), and sum the heads of the row read
/// themselves otherwise. A decorator over a store that offers it does not,
/// unless it says so itself.
///
/// **The contract.** `Some groups` holds one group per entry of `metrics`, in
/// that order, each the metric paired with its buckets: exactly the heads
/// `IFactSliceRowRead.QuerySliceRows` would return for that metric under
/// `query`, each placed in the bucket of `grouping.Grain` its period starts
/// in and under its path truncated to `grouping.SubjectDepth`, one row per
/// non-empty bucket and subject, ordered by subject path, then bucket start.
/// Each row's sum is exact, and its contributors are every head placed in it.
/// `query.Metric` is not read.
///
/// `None` is "this store cannot answer every one of these reads exactly",
/// and the caller reads rows: a store may decline any call, and declines
/// where the answer could differ from summing the row read's heads — a head
/// whose period straddles a bucket boundary, two heads of one subject whose
/// periods overlap within a bucket, a head whose classification the store
/// holds no column for, a sum a `decimal` cannot hold without rounding, and
/// a grouping that sums heads of a metric its registry does not declare
/// additive. A store may answer a fault met while reading with `None`.
type IFactBucketRowRead =
    /// The buckets of `grouping` each of `metrics`' heads under `query` are
    /// summed into, grouped by metric in the order named; `None` when the
    /// store cannot answer them all exactly.
    abstract QueryBucketRows:
        scope: ResolvedScope * query: FactQuery * metrics: MetricRef list * grouping: FactBucketGrouping ->
            Async<(MetricRef * FactBucketRow list) list option>

/// One bucket of a grouped read by classification: a metric's heads whose
/// subjects share the grouping's subject and whose periods fall in one
/// bucket, summed by the store, without the heads themselves.
type FactBucketTotal = {
    /// The heads' subject, truncated to the grouping's depth.
    Subject: SubjectRef
    /// The least of the heads' own subjects, their paths compared member by
    /// member in ordinal order: the subject the bucket's first head is read
    /// under when the heads are read as rows.
    First: SubjectRef
    /// The bucket's start (inclusive): at the `Native` grain, the heads' own
    /// period start.
    PeriodFrom: DateTime
    /// The bucket's end (exclusive).
    PeriodTo: DateTime
    /// The bucket's label, as `FactBucketRow.Label` gives it.
    Label: string option
    /// The exact sum of the heads that hold a number
    /// (`PopulationValue.comparable`); `None` when none does.
    Sum: decimal option
    /// How many heads the bucket sums.
    Heads: int
    /// How many of them hold a number.
    Numbered: int
    /// The oldest of the heads' `AsOf`.
    AsOf: DateTime
}

/// One classification among a metric's heads in a grouped read by
/// classification: the heads the disclosure gate judges alike wherever it
/// decides a head by its classification alone.
type FactBucketClass = {
    /// `Disclosure.toString` of the classification.
    Disclosure: string
    /// The least content address among the class's heads, in ordinal order:
    /// one head of the class, which the caller judges for the class.
    Representative: string
    /// How many heads the class holds.
    Count: int
}

/// One metric's answer to a grouped read by classification: its buckets, and
/// the classifications of every head summed into them.
type FactBucketClassGroup = {
    /// The metric.
    Metric: MetricRef
    /// Its buckets, ordered by subject path, then bucket start.
    Buckets: FactBucketTotal list
    /// Each distinct classification among its heads, ordered by
    /// classification.
    Classes: FactBucketClass list
}

/// A grouped read that answers what `IFactBucketRowRead` answers with the
/// contributors left out: each bucket's sum, and beside the buckets, for each
/// metric, each distinct classification among the heads summed, with one
/// representative head and the count. What a caller holds is the buckets and
/// one row per metric and classification, however many heads were summed.
/// A decorator over a store that offers it does not, unless it says so
/// itself.
///
/// **The contract.** `Some groups` holds one group per entry of `metrics`, in
/// that order: over exactly the heads `IFactBucketRowRead.QueryBucketRows`
/// would sum for the same call, the same buckets in the same order, each
/// with the sum of its heads that hold a number, and every classification
/// among those heads once, its representative one of them and its count how
/// many; the counts of a metric's classes add up to its buckets' heads.
/// `query.Metric` is not read.
///
/// `None` is "this store cannot answer every one of these reads exactly",
/// and the caller reads otherwise: a store may decline any call, and
/// declines wherever `IFactBucketRowRead` would, and where the order of the
/// heads' subjects it would report as `First` could differ from the
/// caller's ordinal order. A head the store holds no classification for is a
/// decline. A store may answer a fault met while reading with `None`.
type IFactBucketClassRead =
    /// The buckets of `grouping` each of `metrics`' heads under `query` are
    /// summed into, and the classifications of those heads, by metric in the
    /// order named; `None` when the store cannot answer them all exactly.
    abstract QueryBucketClasses:
        scope: ResolvedScope * query: FactQuery * metrics: MetricRef list * grouping: FactBucketGrouping ->
            Async<FactBucketClassGroup list option>

/// The members of a population no store has recorded, while they are judged.
type internal JudgedMembers = {
    ScopeId: string
    /// Each member, by id.
    Facts: Map<string, Fact>
    /// The disclosure-taint nodes a quote of them would have added.
    Nodes: DisclosureTaintDelta
}

/// The population a judgement running here is over: its members resolve to
/// that judgement as though they had been quoted, and to nothing else.
module internal PopulationUnderJudgement =

    // Carried by the judgement's own async work. The cell is emptied when the
    // judgement ends, so work it started and did not wait for resolves no
    // member afterwards.
    let private judging = Threading.AsyncLocal<JudgedMembers option ref option>()

    let private membersIn (scope: ResolvedScope) (running: JudgedMembers option ref option) : JudgedMembers option =
        running
        |> Option.bind _.Value
        |> Option.filter (fun members -> members.ScopeId = scope.ScopeId)

    /// `judgement`, with `members` resolvable while it runs.
    let during (members: JudgedMembers) (judgement: Async<'T>) : Async<'T> = async {
        let outer = judging.Value
        let running = ref (Some members)
        judging.Value <- Some running

        try
            return! judgement
        finally
            running.Value <- None
            judging.Value <- outer
    }

    /// The member of the population judged here with this id.
    let fact (scope: ResolvedScope) (factId: string) : Fact option =
        judging.Value
        |> membersIn scope
        |> Option.bind (fun members -> members.Facts.TryFind factId)

    /// A read of the disclosure-taint index, given a node for each member of
    /// the population judged here that it holds none for. A node it holds is
    /// left as it is, as quoting a fact already held leaves it: one stored
    /// before nodes recorded versions is cleared by no routine that names them,
    /// and joining the member's version to it would clear it.
    ///
    /// The population is bound by this call, not after the read: the read's
    /// completion may carry nothing of the caller's context, and what the
    /// judgement does next is still over that population.
    let indexed (scope: ResolvedScope) : Async<DisclosureTaintIndex> -> Async<DisclosureTaintIndex> =
        let running = judging.Value

        match membersIn scope running with
        | None -> id
        | Some members ->
            fun read -> async {
                let! index = read
                judging.Value <- running

                let unheld =
                    members.Nodes.Entries
                    |> List.filter (fun (factId, _) -> not (index.Nodes.ContainsKey factId))

                return DisclosureTaintIndex.apply { Entries = unheld } index
            }

/// A population read to be judged rather than shown.
type internal PopulationToJudge = {
    /// What `IFactStore.QueryPopulation` answers for the same query.
    Result: PopulationResult
    /// Runs a judgement of the result's members. While it runs, and to it
    /// alone, the store resolves each member, by its id and in the
    /// disclosure-taint index, as though the read had quoted it.
    Judging:
        Async<Map<string, VectorKnowledgeTypes.FactDisclosureVerdict>>
            -> Async<Map<string, VectorKnowledgeTypes.FactDisclosureVerdict>>
}

/// The population read a disclosure check makes. A store whose
/// `QueryPopulation` records the members it answers with offers it, so that
/// judging a population leaves the store as it was; a decorator forwards it to
/// the store it decorates.
///
/// What an unquoted member is, and what it was derived from, reach the
/// platform's gate whatever store that gate was built over, except that asked
/// by id it resolves the member in its own store: one other than the store read
/// finds no fact and withholds. A gate of a host's own learns of the member from
/// the store read, by id (`Get`) and in its taint index
/// (`IDisclosureTaintIndexSource`). One that establishes inheritance any other
/// way, from a listing or from a second store, does not find the member there.
type internal IFactPopulationCheckRead =
    /// `query`'s answer with nothing written for it, or the `Error`
    /// `QueryPopulation` would give.
    abstract ReadToJudge:
        scope: ResolvedScope * query: PopulationQuery -> Async<Result<PopulationToJudge, FactStoreError>>

/// Reading a population to judge it through any store.
module internal FactPopulationCheckRead =

    /// `store`'s own read where it offers one; its `QueryPopulation` where it
    /// does not, which writes nothing in a store that records nothing. A store
    /// offering the read and no taint index is asked `QueryPopulation` too: a
    /// gate rebuilds the index of such a store from a listing, which holds only
    /// what was quoted, so the members have to be.
    let over (store: IFactStore) (scope: ResolvedScope) (query: PopulationQuery) =
        match store with
        | :? IFactPopulationCheckRead as reads when (store :? IDisclosureTaintIndexSource) ->
            reads.ReadToJudge(scope, query)
        | _ -> async {
            let! answered = store.QueryPopulation(scope, query)
            return answered |> Result.map (fun result -> { Result = result; Judging = id })
          }

/// Building a decorator of an `IFactStore` that hides none of what the store
/// offers beside it.
///
/// A caller asks a store for an optional read by type test, so a wrapper has to
/// BE the reads its store offers and no others: one that implements a read its
/// store lacks claims it, and one that implements none sends every caller down
/// the slow path. Which reads those are is known only when the wrapper is
/// built, and a class for each combination doubles with every read added, so
/// the class is derived when it is first needed: the decorator, with each
/// offered read implemented as a direct call to the store it wraps.
module internal FactStoreDecorator =

    open System.Reflection
    open System.Reflection.Emit

    /// The reads passed through: each reads only, so a decorator that acts on
    /// writes has nothing to do in one. A read left out is hidden by every
    /// decorator built here.
    let private passedThrough: Type list = [
        typeof<IFactSeriesRowRead>
        typeof<IFactSliceRowRead>
        typeof<IFactBucketRowRead>
        typeof<IFactBucketClassRead>
        typeof<IDisclosureTaintIndexSource>
        typeof<IDisclosureTaintAncestrySource>
        typeof<IDisclosureTaintFigureSource>
    ]

    let private derivedTypes =
        Collections.Generic.Dictionary<Type * Type list, Type>(HashIdentity.Structural)

    let private derivedModule =
        lazy
            (AssemblyBuilder
                .DefineDynamicAssembly(AssemblyName "ToolUp.Facts.Decorators", AssemblyBuilderAccess.Run)
                .DefineDynamicModule
                "Decorators")

    let private parameterTypes (m: MethodBase) =
        m.GetParameters() |> Array.map _.ParameterType

    /// `decorator` with each of `reads` answered by the store its constructor
    /// takes first.
    let private derive (decorator: Type) (reads: Type list) : Type =
        let derived =
            derivedModule.Value.DefineType(
                sprintf "%s_%d" decorator.Name derivedTypes.Count,
                TypeAttributes.Public ||| TypeAttributes.Sealed,
                decorator
            )

        let inner =
            derived.DefineField("inner", typeof<IFactStore>, FieldAttributes.Private ||| FieldAttributes.InitOnly)

        let loadArguments (il: ILGenerator) (parameters: Type array) =
            for i in 1 .. parameters.Length do
                il.Emit(OpCodes.Ldarg, int16 i)

        for ctor in decorator.GetConstructors() do
            let parameters = parameterTypes ctor

            let il =
                derived
                    .DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, parameters)
                    .GetILGenerator()

            il.Emit OpCodes.Ldarg_0
            loadArguments il parameters
            il.Emit(OpCodes.Call, ctor)
            il.Emit OpCodes.Ldarg_0
            il.Emit OpCodes.Ldarg_1
            il.Emit(OpCodes.Stfld, inner)
            il.Emit OpCodes.Ret

        for read in reads do
            derived.AddInterfaceImplementation read

            for question in read.GetMethods() do
                let parameters = parameterTypes question

                let answer =
                    derived.DefineMethod(
                        read.FullName + "." + question.Name,
                        MethodAttributes.Private
                        ||| MethodAttributes.Virtual
                        ||| MethodAttributes.Final
                        ||| MethodAttributes.HideBySig
                        ||| MethodAttributes.NewSlot,
                        question.ReturnType,
                        parameters
                    )

                let il = answer.GetILGenerator()
                il.Emit OpCodes.Ldarg_0
                il.Emit(OpCodes.Ldfld, inner)
                il.Emit(OpCodes.Castclass, read)
                loadArguments il parameters
                il.Emit(OpCodes.Callvirt, question)
                il.Emit OpCodes.Ret
                derived.DefineMethodOverride(answer, question)

        derived.CreateType()

    /// The decorator `decorator` over `inner`, offering exactly those of the
    /// passed-through reads that `inner` offers. `decorator` is a public class
    /// whose constructor takes the store it decorates first and then
    /// `arguments`; `declared` calls that constructor, so the class and its
    /// constructor are kept by a trimmed build. Where the runtime cannot
    /// generate code the decorator is built as it is declared, and its callers
    /// read the slower way.
    let build (decorator: Type) (declared: unit -> IFactStore) (inner: IFactStore) (arguments: obj list) : IFactStore =
        let offered = passedThrough |> List.filter _.IsInstanceOfType(inner)

        if
            List.isEmpty offered
            || not Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
        then
            declared ()
        else
            let built =
                lock derivedTypes (fun () ->
                    match derivedTypes.TryGetValue((decorator, offered)) with
                    | true, known -> known
                    | _ ->
                        let derived = derive decorator offered
                        derivedTypes[(decorator, offered)] <- derived
                        derived)

            Activator.CreateInstance(
                built,
                BindingFlags.CreateInstance
                ||| BindingFlags.Public
                ||| BindingFlags.Instance
                ||| BindingFlags.DoNotWrapExceptions,
                null,
                Array.ofList (box inner :: arguments),
                null
            )
            :?> IFactStore

/// A fact-store `Error` raised by a caller whose own signature has no
/// failure channel to carry it in. Raised, never swallowed: a fault the
/// caller cannot report is still not an absence.
exception FactStoreFault of error: FactStoreError with
    override this.Message = FactStoreError.describe this.error

/// Reading an `IFactStore` answer where the enclosing surface has no
/// `Result` to return it through.
[<RequireQualifiedAccess>]
module FactStoreResult =

    /// The answer, or `FactStoreFault` raised over the store's `Error`.
    let orRaise (result: Result<'T, FactStoreError>) : 'T =
        match result with
        | Ok value -> value
        | Error error -> raise (FactStoreFault error)

    /// `orRaise` over an asynchronous answer.
    let orRaiseAsync (answer: Async<Result<'T, FactStoreError>>) : Async<'T> = async {
        let! result = answer
        return orRaise result
    }

    /// A store executor's read, answered as the interface types it: the
    /// answer, or the fault the read met as `StorageFault` (a fault already
    /// raised as `FactStoreFault`, an integrity fault among them, keeps its
    /// own error). A fact the store
    /// cannot read is never dropped from an answer.
    let ofRead (operation: string) (read: Async<'T>) : Async<Result<'T, FactStoreError>> = async {
        try
            let! answer = read
            return Ok answer
        with
        | FactStoreFault fault -> return Error fault
        | ex -> return Error(FactStoreError.StorageFault(operation, ex.Message))
    }

/// The integrity checks a store makes on what a read already holds, beside
/// the reader's own verification of each record. Each compares records in
/// hand and reads nothing more, so none grows with the store's history.
[<RequireQualifiedAccess>]
module FactIntegrity =

    /// The refusal of a record held under `heldAs` whose content is the
    /// record `found`: whole and verifiable, and not the one its key names.
    let misplaced (heldAs: string) (found: string) : Refusal =
        Refusal.make
            RefusalClass.FactIdMismatch
            "$.id"
            (sprintf "the record is held under %s and its content is %s" heldAs found)

    /// `fact`, read from under `heldAs`, or the integrity fault naming
    /// `heldAs` when the content is another fact.
    let heldUnder (heldAs: string) (fact: Fact) : Result<Fact, FactStoreError> =
        if String.Equals(fact.FactId, heldAs, StringComparison.Ordinal) then
            Ok fact
        else
            Error(FactStoreError.IntegrityFault(heldAs, misplaced heldAs fact.FactId))

    /// A supersession chain (one lineage's facts, earliest first) held to the
    /// kernel's history law (`History.checkAt`): the first fact supersedes
    /// nothing and each later one exactly the fact before it, at a strictly
    /// later `AsOf`. A chain that breaks it is the integrity fault naming the
    /// first fact whose link breaks, with the kernel's refusal.
    let chain (facts: Fact list) : Result<Fact list, FactStoreError> =
        match History.checkAt "chain" facts with
        | Ok() -> Ok facts
        | Error found ->
            let position =
                let marker = "chain.facts["
                let at = found.At

                let close =
                    if at.StartsWith(marker, StringComparison.Ordinal) then
                        at.IndexOf(']', marker.Length)
                    else
                        -1

                if close > marker.Length then
                    match Int32.TryParse(at.Substring(marker.Length, close - marker.Length)) with
                    | true, i when i >= 0 && i < List.length facts -> Some i
                    | _ -> None
                else
                    None

            let named =
                match position with
                | Some i -> (List.item i facts).FactId
                | None -> (List.last facts).FactId

            Error(FactStoreError.IntegrityFault(named, found))

/// Writing a plan's audit rows — the one serialisation every
/// store executor writes `WritePlan.Audit` through, so a row's type, time
/// and payload are decided by the plan and rendered once.
[<RequireQualifiedAccess>]
module FactAudit =

    let private jsonOptions = PlatformJson.options

    /// The row's JSON payload — the event record the plan built, as is.
    let payload (event: FactAuditEvent) : string =
        match event with
        | FactAuditEvent.AssertedRow e -> JsonSerializer.Serialize(e, jsonOptions)
        | FactAuditEvent.SupersededRow e -> JsonSerializer.Serialize(e, jsonOptions)
        | FactAuditEvent.BatchAssertedRow e -> JsonSerializer.Serialize(e, jsonOptions)

    /// Write a plan's audit rows to the scope's event log, in order, under
    /// the reserved `_facts` source module.
    let write (events: IEventStore) (scopeId: string) (audit: FactAuditEvent list) : Async<unit> = async {
        for event in audit do
            do!
                EventStore.writeOrRaise events {
                    Id = Guid.NewGuid()
                    OccurredAt = FactAuditEvent.occurredAt event
                    ScopeId = scopeId
                    SourceModule = FactEvents.SourceModule
                    EventType = FactAuditEvent.eventType event
                    Payload = payload event
                }
    }

// ─── Moving persisted fact ids onto the canonical frame ──────────────
//
// `Fact.compute` changed recipe once: the fields it digests
// are unchanged, the frame around them is now `CanonicalFrame`. Ids are
// content addresses, so a store written before the change holds facts
// whose stored id is no longer what `Fact.computeFor` says it is. They are
// MIGRATED, not dual-read (H §9 D1): a second id scheme kept alive is a
// second recipe. The plan below is the one decision both stores' migrations
// make — which facts change, and to what — so the blob store and the
// Postgres companion cannot re-key the same scope differently.

/// One re-keyed fact: its id before and after the migration.
type FactIdChange = { From: string; To: string }

/// What one id migration over one scope did — or, on a dry run, would do.
type FactIdMigrationReport = {
    /// The scope migrated.
    ScopeId: string
    /// Nothing was written.
    DryRun: bool
    /// Facts the scope held when the migration read it.
    FactsRead: int
    /// Facts whose stored id was not their recomputed id, and moved.
    Rekeyed: int
    /// Facts whose id was already current but whose `Supersedes` named a
    /// fact that moved, so the link was rewritten.
    Relinked: int
    /// The first fact (in the scope's read order) whose id moves.
    FirstDivergent: FactIdChange option
}

/// The id migration's pure half, shared by every store that persists facts.
[<RequireQualifiedAccess>]
module FactIdMigration =

    /// Each stored fact the migration changes, paired with its migrated
    /// form: `FactId` recomputed by `Fact.computeFor`, and `Supersedes`
    /// mapped through the same recomputation when it names a fact in
    /// `stored`. A fact already current, linked to facts already current,
    /// is absent — so a second run over a migrated scope plans nothing.
    /// Every other field — value, transaction time, disclosure — is the
    /// stored fact's, unchanged.
    let plan (stored: Fact list) : (Fact * Fact) list =
        let recomputed =
            Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)

        for f in stored do
            recomputed[f.FactId] <- Fact.computeFor f

        let mapped (id: string) =
            match recomputed.TryGetValue id with
            | true, current -> current
            | _ -> id

        stored
        |> List.choose (fun f ->
            let migrated = {
                f with
                    FactId = recomputed[f.FactId]
                    Supersedes = f.Supersedes |> Option.map mapped
            }

            if migrated.FactId = f.FactId && migrated.Supersedes = f.Supersedes then
                None
            else
                Some(f, migrated))

    /// The report for a plan over `factsRead` facts.
    let report (scopeId: string) (dryRun: bool) (factsRead: int) (changes: (Fact * Fact) list) : FactIdMigrationReport = {
        ScopeId = scopeId
        DryRun = dryRun
        FactsRead = factsRead
        Rekeyed =
            changes
            |> List.filter (fun (before, after) -> before.FactId <> after.FactId)
            |> List.length
        Relinked =
            changes
            |> List.filter (fun (before, after) -> before.FactId = after.FactId)
            |> List.length
        FirstDivergent =
            changes
            |> List.tryFind (fun (before, after) -> before.FactId <> after.FactId)
            |> Option.map (fun (before, after) -> {
                From = before.FactId
                To = after.FactId
            })
    }

    /// One line per scope, for an operator: the counts and the first id
    /// that moves.
    let render (r: FactIdMigrationReport) : string =
        let verb = if r.DryRun then "would re-key" else "re-keyed"

        let first =
            match r.FirstDivergent with
            | Some c -> sprintf "; first %s -> %s" c.From c.To
            | None -> ""

        sprintf "%s: %d facts read, %s %d, relinked %d%s" r.ScopeId r.FactsRead verb r.Rekeyed r.Relinked first