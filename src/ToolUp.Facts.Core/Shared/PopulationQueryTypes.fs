// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts

open System
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes

// ─── Population query ────────────────────────────────────
//
// The **cross-subject** read over the fact base. `FactQuery` is a point
// read: it names a subject (or leaves it open) and hands back an
// unordered, unbounded `Fact list`. That is the right shape for "what is
// revenue for the UK in Q2" and structurally the wrong shape for "which
// of these 300,000 subjects is the most elastic" — a question that needs
// an *ordering*, a *bound*, and a *summary of the population it ranked
// over*.
//
// A `PopulationQuery` therefore carries three things a `FactQuery` does
// not:
//
//   - **A subject SET rather than a subject.** A hierarchy id, plus an
//     optional depth (`Level`) and an optional `PathPrefix`, describe a
//     population without enumerating it.
//   - **An ordering that is DECLARED, never guessed (GP 9).**
//     `RegistryDirection` resolves through the metric registry's
//     `DirectionOfBetter` — "most elastic" on a negatively-signed metric
//     is a registry fact, not a model judgment — and refuses when the
//     registry cannot answer. `Ascending` / `Descending` are the caller's
//     own explicit choice and work registry-free.
//   - **A hard ceiling.** A population read returns a *ranking and a
//     summary*, never the population. `PopulationQuery.MaxTopK` is the
//     ceiling every implementation clamps to, so the size of the answer
//     is bounded by the contract rather than by the caller's manners.
//
// **Bitemporal, current-heads-only.** The read resolves over the current
// heads visible at `AsOf` (law L4): a superseded value never ranks, and
// an `AsOf` dated before a supersession ranks the head that was current
// then. There is deliberately **no `IncludeSuperseded`** — a ranking that
// mixes a value with the value that replaced it is not a population.
//
// **Generic + OSS-safe.** No domain vocabulary; a metric is a registry
// id string and a subject a hierarchy id + path, exactly as in
// `FactTypes`.
//
// Fable-safe: records / DUs over primitives and `FactTypes`, no
// reflection, no crypto, no BCL surface beyond `System.DateTime`.

/// How a population ranking is ordered.
type PopulationOrdering =
    /// Order by the metric registry's declared `DirectionOfBetter`, best
    /// first: `HigherIsBetter` ranks descending, `LowerIsBetter` ranks
    /// ascending. A metric that is unregistered — or registered
    /// `Neutral`, which is a *declaration that there is no better
    /// direction* — is a typed refusal naming the gap (GP 9), never a
    /// guessed sort order.
    | RegistryDirection
    /// Smallest value first. The caller's own explicit choice; needs no
    /// registry.
    | Ascending
    /// Largest value first. The caller's own explicit choice; needs no
    /// registry.
    | Descending

/// The concrete sort direction a ranking applies, once
/// `PopulationOrdering` has been resolved against the registry. Distinct
/// from `PopulationOrdering` on purpose: the *request* may defer to the
/// registry, the *resolution* never can.
type RankDirection =
    /// Smallest comparable value first.
    | LowestFirst
    /// Largest comparable value first.
    | HighestFirst

/// An optional numeric filter over a population's values — "how many
/// subjects exceed T", "the members between A and B". Bounds are
/// **inclusive**, and a value whose shape carries no single magnitude
/// (see `PopulationValue.comparable`) satisfies no threshold: it cannot
/// be tested, so it is not in the filtered population.
type ValueThreshold =
    /// Value ≥ bound.
    | AtLeast of decimal
    /// Value ≤ bound.
    | AtMost of decimal
    /// `low` ≤ value ≤ `high`.
    | Between of low: decimal * high: decimal

/// Which of several *competing* methods (plan D19) a population read
/// ranks over. Competing facts are never merged, so a population that
/// admitted every method would rank one subject more than once.
type PopulationMethodSelection =
    /// The metric's registry-declared canonical method where one exists;
    /// every competing head where none is declared (the D19 default, and
    /// byte-for-byte the `FactQuery.Method = None` semantics).
    | CanonicalMethodOnly
    /// Every competing current head, even where a canonical method is
    /// declared — the "all on request" half of D19: competition is
    /// surfaced, never hidden.
    | AllCompetingMethods
    /// One named method's lineage.
    | OneMethod of MethodRef

/// A typed cross-subject read: rank one metric across a subject
/// population and summarise what was ranked over.
type PopulationQuery = {
    /// The metric every ranked fact carries. A population is one metric
    /// across many subjects — never many metrics.
    Metric: MetricRef
    /// The subject hierarchy id (`SubjectRef.Hierarchy`) the population
    /// is drawn from.
    Hierarchy: string
    /// Optional depth filter — the number of `SubjectRef.Path` segments,
    /// so `0` is the hierarchy root and `2` the second level down. `None`
    /// admits every depth. Ranking a mixed-depth population is legal but
    /// rarely meaningful (a parent and its children are not peers), which
    /// is why the filter exists.
    Level: int option
    /// Optional path-prefix filter — admit only subjects whose `Path`
    /// starts with these segments ("every SKU under this brand"). `None`
    /// admits the whole hierarchy.
    PathPrefix: string list option
    /// Optional any-of filter — admit only subjects whose
    /// `Path` starts with at least one of these prefixes ("these three
    /// sites"). AND-combined with `PathPrefix`, so the two together admit
    /// the listed branches that lie under the prefix. `Some []` lists no
    /// prefix and therefore admits no subject: an empty disjunction is
    /// never read as "every subject". `None` applies no any-of clause.
    PathAnyOf: string list list option
    /// Optional exclusion filter — drop every subject whose
    /// `Path` starts with any of these prefixes ("outside the UK").
    /// Applied after the inclusion clauses (`PathPrefix`, `PathAnyOf`) and,
    /// like them, by the store before ranking and before the statistics,
    /// so a member's rank, the `TopK` ceiling and `PopulationStats` all
    /// describe the population that matched. An empty prefix `[]` in the
    /// list excludes every subject; `None` or `Some []` excludes nothing.
    PathExclude: string list list option
    /// Optional valid-time filter — admit only facts whose `Period`
    /// overlaps this extent. `None` admits every period, and the result's
    /// `PopulationStats` then reports the period coverage it actually saw.
    PeriodOverlaps: TemporalExtent option
    /// Optional value filter (see `ValueThreshold`). Applied *before*
    /// ranking and before the statistics, so the stats describe the
    /// population the query matched.
    Threshold: ValueThreshold option
    /// How the ranking is ordered.
    Ordering: PopulationOrdering
    /// How many ranked facts to return. Clamped into
    /// `[1, PopulationQuery.MaxTopK]` by every implementation — a caller
    /// asking for the population gets the ceiling, not the population.
    TopK: int
    /// Law L4 visibility instant. `None` = now (the current head of each
    /// lineage). `Some t` ranks the heads that were current at `t`.
    AsOf: DateTime option
    /// Which competing method's heads to rank (plan D19).
    Methods: PopulationMethodSelection
}

/// Distribution of derived freshness across a ranked population —
/// **counts, never members**. A population's freshness is a property of
/// the population; naming which members are stale at population scale is
/// a second listing, not a summary.
type FreshnessHistogram = {
    /// Members whose derived freshness is `Fresh` at the query instant.
    FreshCount: int
    /// Members whose derived freshness is `Stale` at the query instant.
    StaleCount: int
}

/// What a population *looks like* — the summary a caller reads instead
/// of materialising the population. Every field is derived per query
/// from the matched members; nothing here is stored on any fact.
type PopulationStats = {
    /// Distinct subject instances in the matched population.
    SubjectCount: int
    /// Matched current heads. Exceeds `SubjectCount` when one subject
    /// contributes several periods, or several competing methods under
    /// `AllCompetingMethods`.
    FactCount: int
    /// Matched heads carrying a rankable value shape (see
    /// `PopulationValue.comparable`).
    ComparableCount: int
    /// Matched heads counted but never ranked — a `Categorical`,
    /// `Absent`, `Series`, `Distribution` or `Interval` value asserts no
    /// single magnitude, so it is part of the population and outside the
    /// ranking (GP 9). `Absent` members in particular are the queryable
    /// data gaps the closed loop reads.
    NonComparableCount: int
    /// Earliest `Period.From` across the matched population; `None` when
    /// the population is empty.
    PeriodFrom: DateTime option
    /// Latest `Period.To` across the matched population; `None` when the
    /// population is empty.
    PeriodTo: DateTime option
    /// Smallest comparable value; `None` when nothing was comparable.
    Minimum: decimal option
    /// Largest comparable value; `None` when nothing was comparable.
    Maximum: decimal option
    /// Arithmetic mean of the comparable values; `None` when nothing was
    /// comparable. A mean over a population of mixed *units* would be
    /// meaningless, which is exactly why a population is one metric.
    Mean: decimal option
    /// Derived freshness distribution at the query instant.
    Freshness: FreshnessHistogram
    /// **How the population was computed**: `(methodIdentity,
    /// count)` over the matched heads, ordered by identity (ordinal) so
    /// two implementations of the same read report the same list rather
    /// than the same set.
    ///
    /// Counts, never members — the `FreshnessHistogram` posture, for the
    /// same reason: naming which subjects a given method produced is a
    /// second listing of the population wearing a summary's clothes. What
    /// the mix answers is the question a discovery surface must answer
    /// before a value means anything — is this one estimator over the
    /// whole population, or three, and how much of the population does
    /// each account for. A single-entry mix says the population is
    /// methodologically uniform; several entries under
    /// `AllCompetingMethods` are the D19 competitors, made countable.
    ///
    /// Method identity is `Fact.methodIdentity` (`computed:op:ver:hash` /
    /// `asserted:principal` / `imported:cert`) — a wire token, not a
    /// value: it names how a number was produced and discloses nothing
    /// about what the number is.
    MethodMix: (string * int) list
}

/// The answer to a population question: a bounded ranking, plus the
/// summary of everything it ranked over.
type PopulationResult = {
    /// The top-k current heads, best first under `Direction`. Members
    /// with a non-comparable value shape are counted in `Stats` and never
    /// appear here.
    Ranked: Fact list
    /// The resolved sort direction the ranking applied — reported so a
    /// caller (or an answer surface) can say *why* this order, rather
    /// than restating the request.
    Direction: RankDirection
    /// The top-k actually applied, after the `MaxTopK` clamp. A caller
    /// that asked for more sees the ceiling here rather than inferring it.
    EffectiveTopK: int
    /// Whether comparable members were dropped by the ceiling — i.e.
    /// `ComparableCount > EffectiveTopK`.
    Truncated: bool
    /// What the ranked population looks like.
    Stats: PopulationStats
}

/// The **decidable projection** of one current head: every
/// field the population pipeline reads, and deliberately nothing else.
///
/// A population read decides five things — is this subject in the set,
/// does its value clear the threshold, which of several competing methods
/// counts, where does it rank, and what does the population look like —
/// and *none* of them touch the fact's evidence, confidence, supersession
/// edge, or the value's shape beyond its magnitude. Naming that projection
/// is what lets an **indexed read model** hold a compact columnar snapshot
/// of the current heads instead of the heads themselves, and still produce
/// a byte-identical answer: both paths run the functions below over
/// `PopulationMember` values, so equivalence is a property of the code
/// rather than a claim a test has to keep re-establishing.
///
/// `Magnitude` is already `PopulationValue.comparable` of the head's value
/// — the projection is lossy on purpose, and lossy exactly where the
/// ranking is blind. A non-comparable shape projects to `None` and is
/// counted, never ordered (GP 9), the same as it is on the fact.
type PopulationMember = {
    /// The head's content-addressed `FactId` — the ranking's deterministic
    /// tiebreak, and the key an indexed implementation re-reads the full
    /// fact by once the top-k is known.
    FactId: string
    /// The head's subject instance, for the subject-set predicate and the
    /// distinct-subject count.
    Subject: SubjectRef
    /// `PopulationValue.comparable` of the head's value: `Some d` for a
    /// rankable magnitude, `None` for a shape that asserts none.
    Magnitude: decimal option
    /// `Period.From` — the valid-time lower bound (the `Label` is cosmetic
    /// and no decidable step reads it, so it is not projected).
    PeriodFrom: DateTime
    /// `Period.To` — the valid-time upper bound.
    PeriodTo: DateTime
    /// Transaction time — the whole of what freshness derivation reads
    /// (`Freshness.deriveAt`).
    AsOf: DateTime
    /// `Fact.methodIdentity` of the head's method — the D19 competing-
    /// method discriminator, and what a canonical-method selector matches
    /// against.
    MethodIdentity: string
}

/// Which `FactValue` shapes carry a single magnitude and can therefore be
/// ranked, and which are counted but never ordered.
module PopulationValue =

    /// The rankable magnitude of a value, or `None` when the shape
    /// asserts none.
    ///
    /// **Only `Scalar` is comparable, and that is a decision rather than
    /// an omission (GP 9).** `Categorical`, `Absent` and `Series` plainly
    /// carry no magnitude. `Distribution` is a bucket map — collapsing it
    /// to one number picks a statistic the fact never asserted. And
    /// `Interval` asserts *bounds*: ranking it by its low bound, its high
    /// bound, or its midpoint each encodes an optimism the assertion does
    /// not contain. Ordering is declared, never guessed — so an interval
    /// is part of the population, is counted in the statistics, and is
    /// not placed in a ranking that would silently invent its position.
    let comparable (value: FactValue) : decimal option =
        match value with
        | Scalar d -> Some(DecimalText.toDecimal d)
        | Interval _
        | Series _
        | Distribution _
        | Categorical _
        | Absent _ -> None

/// Projection of a `Fact` into the decidable population shape.
module PopulationMember =

    /// Project a fact. Total and pure — the same fact always projects to
    /// the same member, which is what makes a persisted projection
    /// verifiable against the fact it came from.
    let ofFact (f: Fact) : PopulationMember = {
        FactId = f.FactId
        Subject = f.Subject
        Magnitude = PopulationValue.comparable f.Value
        PeriodFrom = Instant.toDateTime f.Period.From
        PeriodTo = Instant.toDateTime f.Period.To
        AsOf = Instant.toDateTime f.AsOf
        MethodIdentity = Fact.methodIdentity f.Method
    }

    /// The **competition key** (plan D19): two current heads compete when
    /// they share (subject, period) within one metric but were produced by
    /// different methods. A member set is always one metric, so the metric
    /// is constant and out of the key; the period `Label` is cosmetic and
    /// excluded, mirroring the lineage key's canonical period.
    let competitionKey (m: PopulationMember) = m.Subject, m.PeriodFrom, m.PeriodTo

/// Inclusive-bound threshold evaluation.
module ValueThreshold =

    /// Whether a magnitude satisfies a threshold. `None` — a value shape
    /// asserting no single magnitude — satisfies no threshold: it cannot
    /// be tested, so it is not in the filtered population (and its absence
    /// is visible in the difference between an unfiltered and a filtered
    /// `FactCount`).
    let satisfiesMagnitude (threshold: ValueThreshold) (magnitude: decimal option) : bool =
        match magnitude with
        | None -> false
        | Some d ->
            match threshold with
            | AtLeast bound -> d >= bound
            | AtMost bound -> d <= bound
            | Between(low, high) -> d >= low && d <= high

    /// Whether a value satisfies a threshold — `satisfiesMagnitude` over
    /// the value's comparable magnitude.
    let satisfies (threshold: ValueThreshold) (value: FactValue) : bool =
        satisfiesMagnitude threshold (PopulationValue.comparable value)

/// Resolution of a requested ordering into a concrete rank direction.
module PopulationOrdering =

    /// Resolve `ordering` for `metricId`, given the metric's
    /// registry-declared `DirectionOfBetter` (`None` when the metric is
    /// unregistered, or no registry is composed).
    ///
    /// An explicit `Ascending` / `Descending` always resolves and never
    /// consults the registry. `RegistryDirection` resolves only from a
    /// declaration that names a direction; the two ways it cannot —
    /// unregistered, and declared `Neutral` — are **separate refusals
    /// with separate remedies**, because "I have never heard of this
    /// metric" and "this metric has no better direction" are different
    /// facts and lead the caller different places.
    let resolve
        (metricId: string)
        (ordering: PopulationOrdering)
        (declared: DirectionOfBetter option)
        : Result<RankDirection, string> =
        match ordering with
        | Ascending -> Ok LowestFirst
        | Descending -> Ok HighestFirst
        | RegistryDirection ->
            match declared with
            | Some HigherIsBetter -> Ok HighestFirst
            | Some LowerIsBetter -> Ok LowestFirst
            | Some Neutral ->
                Error(
                    sprintf
                        "population ordering: metric '%s' declares DirectionOfBetter = Neutral, so it has no best-first order. Rank it with an explicit Ascending or Descending ordering, or declare a direction on the metric."
                        metricId
                )
            | None ->
                Error(
                    sprintf
                        "population ordering: metric '%s' is not registered, so its DirectionOfBetter is unknown and RegistryDirection cannot be resolved. Register the metric (Grounding.MetricDefinition), or rank with an explicit Ascending or Descending ordering."
                        metricId
                )

/// What a population query's path clauses come to for a reader that can
/// apply exactly ONE path prefix — a delegated table's declared query, say.
/// See `PopulationQuery.asOnePrefix`.
type OnePrefixPath =
    /// The clauses admit exactly the subjects under this prefix (`[]` is
    /// the whole hierarchy).
    | UnderPrefix of prefix: string list
    /// The clauses admit no subject at all.
    | NoSubject
    /// The clauses cannot be stated as one prefix. Carries the name of the
    /// clause that cannot (`PathAnyOf` or `PathExclude`), so a reader that
    /// refuses can say which filter it was asked for.
    | NotOnePrefix of filter: string

/// Construction, the ceiling, and the subject-set predicate. The
/// predicate lives here rather than inside a store so that every
/// implementation — enumerating or indexed — admits exactly the same
/// population.
module PopulationQuery =

    /// The hard ceiling on a population read's ranking. A population read
    /// answers "which are the best/worst k" and "what does this look
    /// like"; it is never the transport for the population itself, so the
    /// bound is part of the contract rather than a caller's courtesy.
    [<Literal>]
    let MaxTopK = 1000

    /// The default population read for a metric across a hierarchy:
    /// registry-directed ordering, top 10, current heads, canonical
    /// method, no filters.
    let create (metric: MetricRef) (hierarchy: string) : PopulationQuery = {
        Metric = metric
        Hierarchy = hierarchy
        Level = None
        PathPrefix = None
        PathAnyOf = None
        PathExclude = None
        PeriodOverlaps = None
        Threshold = None
        Ordering = RegistryDirection
        TopK = 10
        AsOf = None
        Methods = CanonicalMethodOnly
    }

    /// The top-k a store actually applies: the request clamped into
    /// `[1, MaxTopK]`. A non-positive request is a caller error that
    /// would otherwise silently return nothing, so it clamps *up* to one.
    let effectiveTopK (query: PopulationQuery) : int =
        if query.TopK < 1 then 1
        elif query.TopK > MaxTopK then MaxTopK
        else query.TopK

    /// Reconstruct the fact base as of a transaction time (law L4).
    let asOf (t: DateTime) (query: PopulationQuery) : PopulationQuery = { query with AsOf = Some t }

    /// Whether `path` starts with `prefix`, segment by segment. The empty
    /// prefix starts every path.
    let pathStartsWith (prefix: string list) (path: string list) : bool =
        List.length path >= List.length prefix
        && List.forall2 (=) prefix (path |> List.truncate (List.length prefix))

    /// Whether a subject instance is in the query's subject set —
    /// hierarchy, then depth, then the inclusion clauses (`PathPrefix`,
    /// `PathAnyOf`), then the exclusion clause (`PathExclude`).
    let matchesSubject (query: PopulationQuery) (subject: SubjectRef) : bool =
        subject.Hierarchy = query.Hierarchy
        && (query.Level |> Option.forall (fun level -> List.length subject.Path = level))
        && (query.PathPrefix
            |> Option.forall (fun prefix -> pathStartsWith prefix subject.Path))
        && (query.PathAnyOf
            |> Option.forall (List.exists (fun prefix -> pathStartsWith prefix subject.Path)))
        && not (
            query.PathExclude
            |> Option.exists (List.exists (fun prefix -> pathStartsWith prefix subject.Path))
        )

    /// The query's three path clauses (`PathPrefix`, `PathAnyOf`,
    /// `PathExclude`) restated as one prefix, where they can be. Exact, never
    /// approximate: `UnderPrefix p` admits precisely the subjects
    /// `matchesSubject` admits on path, so a reader applying it is never
    /// silently wider or narrower. An any-of list reduces when, once each
    /// entry is narrowed to `PathPrefix`, one surviving entry lies above all
    /// the others; an exclusion reduces when it covers the whole included
    /// branch (`NoSubject`) or lies outside it (it removes nothing). Anything
    /// else — two disjoint branches, or a hole cut inside one — is
    /// `NotOnePrefix`, naming the clause.
    let asOnePrefix (query: PopulationQuery) : OnePrefixPath =
        let prefix = query.PathPrefix |> Option.defaultValue []

        let included =
            match query.PathAnyOf with
            | None -> UnderPrefix prefix
            | Some anyOf ->
                let narrowed =
                    anyOf
                    |> List.choose (fun branch ->
                        if pathStartsWith prefix branch then Some branch
                        elif pathStartsWith branch prefix then Some prefix
                        else None)
                    |> List.distinct

                match narrowed with
                | [] -> NoSubject
                | _ ->
                    match
                        narrowed
                        |> List.tryFind (fun top -> narrowed |> List.forall (pathStartsWith top))
                    with
                    | Some top -> UnderPrefix top
                    | None -> NotOnePrefix "PathAnyOf"

        match included, query.PathExclude with
        | UnderPrefix branch, Some excluded when not (List.isEmpty excluded) ->
            if excluded |> List.exists (fun e -> pathStartsWith e branch) then
                NoSubject
            elif excluded |> List.exists (pathStartsWith branch) then
                NotOnePrefix "PathExclude"
            else
                included
        | _ -> included

/// Canonical-method selection over competing current heads (plan D19).
module PopulationSelection =

    /// Resolve competing heads to a metric's registry-declared canonical
    /// method, where one is declared. Per competing group: no declaration
    /// → every head (the pre-566 behaviour, GP 11); a declaration with at
    /// least one matching head → only the matching head(s); a declaration
    /// no head matches → every head (an empty canonical lineage must
    /// surface the competitors, never hide the metric entirely — GP 9).
    ///
    /// Generic over the element on purpose. The fact-enumerating store and
    /// the indexed read model select over different shapes — `Fact` and
    /// `PopulationMember` — and a second implementation of a three-branch
    /// rule is exactly the kind of thing that agrees for a year and then
    /// quietly does not.
    let canonicalHeads
        (keyOf: 'a -> 'k)
        (methodOf: 'a -> string)
        (selectorOf: 'a -> string option)
        (heads: 'a list)
        : 'a list =
        // Competition needs two heads under DIFFERENT method identities
        // sharing a key, so a population under a single method throughout
        // cannot contain a contested group and the grouping is a no-op on
        // it. Worth checking first because the grouping key contains a
        // subject — a record carrying a string list — and structurally
        // hashing one per member is a large fraction of a population read
        // at scale, paid to discover that nothing competes. One method per
        // metric is the ordinary case; competition is the interesting one.
        match heads with
        | []
        | [ _ ] -> heads
        | first :: rest when rest |> List.forall (fun x -> methodOf x = methodOf first) -> heads
        | _ ->

            heads
            |> List.groupBy keyOf
            |> List.collect (fun (_, group) ->
                match group with
                | []
                | [ _ ] -> group
                | contested ->
                    match selectorOf (List.head contested) with
                    | None -> contested
                    | Some selector ->
                        match
                            contested
                            |> List.filter (fun x -> CanonicalMethod.matches selector (methodOf x))
                        with
                        | [] -> contested
                        | matching -> matching)

/// Deterministic ranking over a matched population.
module PopulationRanking =

    /// Order the comparable items best-first under `direction`, ties
    /// broken by content-addressed id (ordinal). The tiebreak is
    /// load-bearing rather than tidy: a population read must return the
    /// same ranking from an enumerating store and from an indexed
    /// projection over the same heads, and equal values are common at
    /// population scale — so the two paths share this comparator rather
    /// than each writing one.
    let rankBy
        (direction: RankDirection)
        (magnitudeOf: 'a -> decimal option)
        (idOf: 'a -> string)
        (items: 'a list)
        : 'a list =
        let keyed =
            items |> List.choose (fun x -> magnitudeOf x |> Option.map (fun d -> d, x))

        // Spelled out rather than `compare (dx, idOf x) (dy, idOf y)`.
        // Lexicographic order on a pair IS "first key, then tiebreak", so
        // the relation is identical — but the tuple form allocates two
        // tuples per comparison and routes through F#'s generic structural
        // comparer, and at population scale that is most of what a ranking
        // costs. `compare` on `string` is ordinal, hence
        // `String.CompareOrdinal`.
        let ordered =
            match direction with
            | LowestFirst ->
                keyed
                |> List.sortWith (fun (dx, x) (dy, y) ->
                    let byValue = compare dx dy

                    if byValue <> 0 then
                        byValue
                    else
                        String.CompareOrdinal(idOf x, idOf y))
            | HighestFirst ->
                keyed
                |> List.sortWith (fun (dx, x) (dy, y) ->
                    let byValue = compare dy dx

                    if byValue <> 0 then
                        byValue
                    else
                        String.CompareOrdinal(idOf x, idOf y))

        ordered |> List.map snd

    /// Order the comparable facts best-first under `direction`.
    let rank (direction: RankDirection) (facts: Fact list) : Fact list =
        rankBy direction (fun f -> PopulationValue.comparable f.Value) (fun f -> f.FactId) facts

    /// Order the comparable projected members best-first under
    /// `direction` — the same comparator `rank` applies, over the
    /// projection.
    let rankMembers (direction: RankDirection) (members: PopulationMember list) : PopulationMember list =
        rankBy direction _.Magnitude _.FactId members

/// Derivation of the population summary.
/// The running state of the population fold: one value per summary field
/// the fold derives in its single traversal.
type internal StatsAccumulator = {
    FactCount: int
    ComparableCount: int
    FreshCount: int
    PeriodFrom: DateTime
    PeriodTo: DateTime
    Minimum: decimal
    Maximum: decimal
    Total: decimal
}

module PopulationStats =

    /// The summary of an empty population.
    let empty: PopulationStats = {
        SubjectCount = 0
        FactCount = 0
        ComparableCount = 0
        NonComparableCount = 0
        PeriodFrom = None
        PeriodTo = None
        Minimum = None
        Maximum = None
        Mean = None
        Freshness = { FreshCount = 0; StaleCount = 0 }
        MethodMix = []
    }

    /// **The** population fold — over projected members already paired
    /// with their derived freshness. Every other entry point in this
    /// module reduces to this one, so an enumerating store and an indexed
    /// read model cannot compute two different summaries of the same
    /// population: there is one summary function and they both call it.
    ///
    /// Freshness arrives paired rather than as a callback because the two
    /// callers derive it from different things — a fact, and a row in a
    /// projection — and pairing keeps the fold blind to which.
    let ofMembersWithFreshness (members: (PopulationMember * FactFreshness) list) : PopulationStats =
        // One traversal rather than ten. Each accumulator below reproduces
        // its list-combinator exactly, including the tie behaviour that is
        // easy to lose: `List.min` / `List.max` keep the FIRST extreme
        // they meet, and `List.sum` folds left to right — which matters for
        // `decimal`, where 1.0 and 1.00 are equal but not identical, and
        // where a caller comparing two implementations' summaries would
        // see the difference.
        match members with
        | [] -> empty
        | (firstMember, _) :: _ ->
            let start = {
                FactCount = 0
                ComparableCount = 0
                FreshCount = 0
                PeriodFrom = firstMember.PeriodFrom
                PeriodTo = firstMember.PeriodTo
                Minimum = 0m
                Maximum = 0m
                Total = 0m
            }

            let step (acc: StatsAccumulator) (m: PopulationMember, freshness: FactFreshness) = {
                FactCount = acc.FactCount + 1
                ComparableCount =
                    acc.ComparableCount
                    + (match m.Magnitude with
                       | Some _ -> 1
                       | None -> 0)
                FreshCount =
                    acc.FreshCount
                    + (match freshness with
                       | Fresh -> 1
                       | Stale _ -> 0)
                PeriodFrom =
                    if m.PeriodFrom < acc.PeriodFrom then
                        m.PeriodFrom
                    else
                        acc.PeriodFrom
                PeriodTo =
                    if m.PeriodTo > acc.PeriodTo then
                        m.PeriodTo
                    else
                        acc.PeriodTo
                Minimum =
                    match m.Magnitude with
                    | Some d when acc.ComparableCount = 0 || d < acc.Minimum -> d
                    | _ -> acc.Minimum
                Maximum =
                    match m.Magnitude with
                    | Some d when acc.ComparableCount = 0 || d > acc.Maximum -> d
                    | _ -> acc.Maximum
                Total =
                    match m.Magnitude with
                    | Some d when acc.ComparableCount = 0 -> d
                    | Some d -> acc.Total + d
                    | None -> acc.Total
            }

            let acc = members |> List.fold step start

            {
                // The two derivations left as their own passes:
                // `List.distinct` / `List.countBy` are already hash-backed
                // and linear, and hand-rolling a set or a dictionary here
                // would mean reaching for a BCL collection this Fable-safe
                // module deliberately does without.
                SubjectCount = members |> List.map (fun (m, _) -> m.Subject) |> List.distinct |> List.length
                FactCount = acc.FactCount
                ComparableCount = acc.ComparableCount
                NonComparableCount = acc.FactCount - acc.ComparableCount
                PeriodFrom = Some acc.PeriodFrom
                PeriodTo = Some acc.PeriodTo
                Minimum = if acc.ComparableCount = 0 then None else Some acc.Minimum
                Maximum = if acc.ComparableCount = 0 then None else Some acc.Maximum
                Mean =
                    if acc.ComparableCount = 0 then
                        None
                    else
                        Some(acc.Total / decimal acc.ComparableCount)
                Freshness = {
                    FreshCount = acc.FreshCount
                    StaleCount = acc.FactCount - acc.FreshCount
                }
                MethodMix =
                    members
                    |> List.countBy (fun (m, _) -> m.MethodIdentity)
                    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
            }

    /// Fold projected members into their summary, deriving freshness per
    /// member.
    let ofMembers (freshnessOf: PopulationMember -> FactFreshness) (members: PopulationMember list) : PopulationStats =
        members |> List.map (fun m -> m, freshnessOf m) |> ofMembersWithFreshness

    /// Fold a matched population into its summary. `freshnessOf` is
    /// supplied by the caller rather than derived here because a metric's
    /// `StalenessPolicy` is a *registry* fact and this module sits below
    /// the registry — the same split `Freshness.derive` already makes.
    let ofPopulation (freshnessOf: Fact -> FactFreshness) (facts: Fact list) : PopulationStats =
        facts
        |> List.map (fun f -> PopulationMember.ofFact f, freshnessOf f)
        |> ofMembersWithFreshness

/// What the disclosure gate left of a population ranking.
///
/// **There is one population door's worth of disclosure logic, and every
/// door calls it.** A population read reaches an answer surface through the
/// `query_metric_population` AI tool, the answer planner's `UseAggregate`
/// step and the fact browse's drill-down, and each faces the identical
/// problem: per-member gating at population scale, plus the magnitude-
/// statistics leak. Several implementations of that would agree for a while
/// and then quietly not, which at this seam means one store disclosing
/// differently through two doors. So the fold lives here, once, above them.
type PopulationDisclosure = {
    /// The disclosable members paired with their **true** rank — the
    /// position in the store's ranking, kept through the gate so a
    /// withheld member leaves a visible gap rather than silently promoting
    /// the member below it. A contiguous renumbering would have a caller
    /// report the third-best as the second-best: a correctness defect
    /// dressed as tidiness.
    Disclosable: (int * Fact) list
    /// How many members the gate withheld: of the ranking `fold` was
    /// given, or, through `ofJudgement`, of the whole matched population.
    WithheldCount: int
    /// Withheld members as a **count grouped by policy ref**, ordered by
    /// ref. Existence disclosed, identity and value never: at population
    /// scale a per-member refusal marker would be a listing of the
    /// restricted population wearing a refusal's clothes.
    WithheldByPolicy: (string * int) list
}

/// What the disclosure gate established about a whole matched population:
/// every member a ranking can hold, not only the top-k a caller is shown.
///
/// **Why the whole population.** A minimum, a maximum or a mean is computed
/// over every matched member, and a value threshold decides which members
/// are counted at all. So a restricted member ranked below the ceiling still
/// reaches an answer through its magnitudes, and through any count taken
/// over a threshold: filter the population to one restricted subject and a
/// count over `value ≥ T` says whether its value clears `T`, which a binary
/// search turns into the value. Judging only the returned ranking cannot see
/// either channel. The members judged are the ones with a rankable
/// magnitude, because those are the only ones a magnitude or a threshold
/// reads; a value with no single magnitude is counted and never compared.
type PopulationJudgement =
    /// Every rankable member of the matched population was judged. The ones
    /// the gate withheld, counted by policy ref and ordered by ref; empty
    /// when the caller may see every member.
    | WholePopulation of withheldByPolicy: (string * int) list
    /// The matched population has more rankable members than one read
    /// returns (`PopulationQuery.MaxTopK`), so not every member could be
    /// judged. Treated as a population that may hold a member the caller
    /// may not see: the door never fails open.
    | BeyondOneRead

/// What an answer over a judged population may report: the ranking's
/// disclosure, the population summary with its magnitudes gated, and why
/// they were withheld when they were.
type DisclosedPopulation = {
    /// The ranking's disclosable members at their true ranks, with the
    /// withheld count of the whole matched population when it was judged
    /// whole (`PopulationDisclosure.ofJudgement`).
    Disclosure: PopulationDisclosure
    /// The population summary a caller may report: the store's, with the
    /// magnitude block (minimum, maximum, mean) removed whenever
    /// `ValuesWithheld`.
    Stats: PopulationStats
    /// Whether the magnitude block was removed.
    ValuesWithheld: bool
    /// Why it was removed, in the canonical wording; `None` when it rides.
    ValuesWithheldReason: string option
}

module PopulationDisclosure =

    /// Canonical wording for the suppressed magnitude block over a
    /// population holding a member the caller may not see. One string, so
    /// the doors cannot explain the same suppression differently.
    [<Literal>]
    let MagnitudesWithheldReason =
        "The population's minimum, maximum and mean are withheld because it contains members you are not permitted to see — a minimum or maximum is a member's own value, and a mean narrows the rest. The counts, period coverage and freshness above describe the whole matched population."

    /// Canonical wording for the suppressed magnitude block over a
    /// population too large to judge member by member.
    [<Literal>]
    let MagnitudesNotJudgedReason =
        "The population's minimum, maximum and mean are withheld because it has more rankable members than one disclosure check covers, so it cannot be shown to hold none you are not permitted to see. Narrow the population to see them. The counts, period coverage and freshness above describe the whole matched population."

    /// Partition a ranking by the gate's verdicts. `verdictFor` is total —
    /// a caller supplies the conservative deny for an id the gate returned
    /// nothing for, so the door never fails open.
    let fold (verdictFor: string -> FactDisclosureVerdict) (ranked: Fact list) : PopulationDisclosure =
        let judged = ranked |> List.mapi (fun i fact -> i + 1, fact, verdictFor fact.FactId)

        let disclosable =
            judged
            |> List.filter (fun (_, _, verdict) -> verdict = FactDisclosable)
            |> List.map (fun (rank, fact, _) -> rank, fact)

        let withheldPolicies =
            judged
            |> List.choose (fun (_, _, verdict) ->
                match verdict with
                | FactDisclosable -> None
                | FactNotDisclosable policyRef -> Some policyRef)

        {
            Disclosable = disclosable
            WithheldCount = List.length withheldPolicies
            WithheldByPolicy = withheldPolicies |> List.countBy id |> List.sortBy fst
        }

    /// Whether the magnitude block must be suppressed — i.e. whether
    /// anything was withheld.
    let valuesWithheld (disclosure: PopulationDisclosure) : bool = disclosure.WithheldCount > 0

    /// A summary with its magnitude block removed: the counts, the period
    /// coverage, the freshness histogram and the method mix, which are
    /// existence-level and describe no member's value.
    let existenceOnly (stats: PopulationStats) : PopulationStats = {
        stats with
            Minimum = None
            Maximum = None
            Mean = None
    }

    /// The summary a caller may report, given what the gate withheld.
    ///
    /// `Minimum` and `Maximum` are individual members' values wearing an
    /// aggregate's clothes: over a partly-restricted population they can
    /// round-trip exactly the value the gate refused, and `Mean` narrows it
    /// further. So the magnitude block is gated *with* the members, while
    /// the counts, the period coverage, the freshness histogram and the
    /// method mix ride regardless. Sound only when `disclosure` counts the
    /// whole population's withheld members, which is what `ofJudgement`
    /// gives it.
    let disclosedStats (disclosure: PopulationDisclosure) (stats: PopulationStats) : PopulationStats =
        if valuesWithheld disclosure then
            existenceOnly stats
        else
            stats

    /// Judge a matched population. `members` are its rankable members, all
    /// of them when `complete`; `verdictFor` is total, as for `fold`.
    let judge
        (verdictFor: string -> FactDisclosureVerdict)
        (members: Fact list)
        (complete: bool)
        : PopulationJudgement =
        if complete then
            WholePopulation (fold verdictFor members).WithheldByPolicy
        else
            BeyondOneRead

    /// Whether the population's values are closed to the caller: some
    /// member is withheld, or the population could not be judged whole.
    /// When they are, magnitudes are suppressed and a value threshold is
    /// refused, because both read every member's value.
    let closesValues (judgement: PopulationJudgement) : bool =
        match judgement with
        | WholePopulation [] -> false
        | WholePopulation _
        | BeyondOneRead -> true

    /// The disclosure an answer reports: the returned ranking's partition,
    /// true ranks kept, with the withheld count and policy groups of the
    /// whole matched population when it was judged whole. A population too
    /// large to judge reports what was withheld from the ranking returned.
    ///
    /// The population count is the one a caller may see because it does
    /// not move with a value filter: a threshold over a population holding
    /// a withheld member is refused, so a count of withheld members is only
    /// ever reported over the population the non-value filters match.
    let ofJudgement
        (verdictFor: string -> FactDisclosureVerdict)
        (ranked: Fact list)
        (judgement: PopulationJudgement)
        : PopulationDisclosure =
        let ranking = fold verdictFor ranked

        match judgement with
        | WholePopulation byPolicy -> {
            ranking with
                WithheldCount = List.sumBy snd byPolicy
                WithheldByPolicy = byPolicy
          }
        | BeyondOneRead -> ranking

    /// What an answer over a judged population may report.
    let disclose
        (verdictFor: string -> FactDisclosureVerdict)
        (ranked: Fact list)
        (judgement: PopulationJudgement)
        (stats: PopulationStats)
        : DisclosedPopulation =
        let disclosure = ofJudgement verdictFor ranked judgement

        match judgement with
        | WholePopulation _ ->
            let withheld = valuesWithheld disclosure

            {
                Disclosure = disclosure
                Stats = disclosedStats disclosure stats
                ValuesWithheld = withheld
                ValuesWithheldReason = if withheld then Some MagnitudesWithheldReason else None
            }
        | BeyondOneRead -> {
            Disclosure = disclosure
            Stats = existenceOnly stats
            ValuesWithheld = true
            ValuesWithheldReason = Some MagnitudesNotJudgedReason
          }

    /// The refusal a value threshold takes over a population whose values
    /// are closed (`closesValues`). It names why and the remedy, never a
    /// member or a value.
    let valueFilterRefusal (judgement: PopulationJudgement) : string =
        match judgement with
        | BeyondOneRead ->
            sprintf
                "A value threshold cannot be applied to this population: it has more than %d rankable members, more than one disclosure check covers, so it cannot be shown to hold no member you are not permitted to see, and a count over a threshold would reveal where such a member's value lies. Narrow the population, or ask without the threshold."
                PopulationQuery.MaxTopK
        | WholePopulation _ ->
            "A value threshold cannot be applied to this population: it contains members you are not permitted to see, and a count over a threshold would reveal where their values lie. Ask without the threshold, or narrow the population to members you may see."