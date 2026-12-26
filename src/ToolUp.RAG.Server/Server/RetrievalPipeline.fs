module ToolUp.RAG.RetrievalPipeline

open System.Collections.Generic
open System.Text.RegularExpressions
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IReranker
open ToolUp.Platform.Infra.IQueryRewriter
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IRetrievalTracer
open ToolUp.Platform.Infra.IRagTelemetry
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative

// ─── Query-size guard ─────────────────────────────────

/// Reserved event-type literal for the `KnowledgeQueryRejected` audit
/// emitted when a retrieval query exceeds the pipeline's configured
/// `MaxQueryChars` cap. Wire-format constant — ops dashboards / admin
/// UIs match on this string alongside the other RAG `Document*` audit
/// events (`DocumentRejected`, `DocumentVectorisationSkipped`, …).
[<Literal>]
let KnowledgeQueryRejectedEventType = "KnowledgeQueryRejected"

/// Raised by `RetrievalPipeline.Retrieve` when the query length exceeds
/// the pipeline's configured `MaxQueryChars` cap. A hard refusal: a query
/// this long is almost always a programming bug (an entire document pasted
/// into the query slot) — embedding it wastes provider spend and can trip
/// the provider's own token limit with an opaque error, so the pipeline
/// refuses at the contract boundary before any embedding call. Carries the
/// offending length and the cap (both as inspectable properties) so the
/// message names `MaxQueryChars` explicitly.
type KnowledgeQueryTooLargeException(queryChars: int, maxQueryChars: int) =
    inherit
        exn(
            sprintf
                "Retrieval query of %d characters exceeds the configured MaxQueryChars cap of %d. A query this long is almost always a programming bug (an entire document pasted into the query slot) — split it, or raise the cap via RagOptions.withMaxQueryChars."
                queryChars
                maxQueryChars
        )

    /// Character length of the query that was refused.
    member _.QueryChars = queryChars
    /// The configured `MaxQueryChars` cap the query exceeded.
    member _.MaxQueryChars = maxQueryChars

/// STJ options carrying the full F# converter set, for the
/// `KnowledgeQueryRejected` audit payload. Constructed once at module
/// level (the payload is a plain anonymous record, but Option / list
/// fields still need the converters).
let private queryRejectedJsonOptions =
    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options

// ─── Access validation ────────────────────────────────────────────

/// Returns the subset of requested scopes the caller is permitted to read.
///
/// Rules:
/// - `Platform` is readable when `ServerConfig.PlatformKnowledgeBase = Enabled`
///   AND the caller is authenticated. When `Disabled`, this scope is filtered
///   out regardless of caller — Platform chunks stay on disk but are invisible
///   to retrieval. The toggle is the read-side gate;
///   write-side is gated by `canModifyPlatformConfig` and structurally
///   restricted to `IPlatformKnowledgeApi`.
/// - `Deployment` is readable by all authenticated users.
/// - `Team teamId` is readable only when `ctx.TeamId = Some teamId`.
/// - `User userId` is readable only by that user — `ctx.UserId = userId`.
///   This is the structural enforcement of per-user KB isolation (GAP-1
///   fix): one non-team caller can never read another's uploaded chunks,
///   mirroring the `user-{id}` blob-container boundary at the vector layer.
/// - Anonymous users (userId = "anonymous") may read Platform / Deployment
///   only; team scopes are filtered out. A session with a stable id reads
///   its own `User` scope (its `ctx.UserId`).
let private authorisedScopes (platformKnowledgeBase: FeatureMode) (ctx: AccessContext) (scopes: VectorScope list) =
    scopes
    |> List.filter (fun scope ->
        match scope with
        | Platform ->
            match platformKnowledgeBase with
            | FeatureMode.Enabled -> true
            | FeatureMode.Disabled -> false
        | Deployment -> true
        | Team teamId ->
            match ctx.TeamId with
            | Some id -> id = teamId
            | None -> false
        | User userId -> ctx.UserId = userId)

// ─── Reciprocal Rank Fusion & pure retrieval algebra kernel ────────

/// Pure retrieval algebra kernel: exact rational scoring, permutation-
/// invariant RRF fusion, slice/disclosure eligibility, widening control,
/// exact min-max normalisation, boost, adaptive-K, truncation, and merge.
/// Free of ASP.NET, Npgsql, and I/O dependencies; mirrored by
/// `proofs/RetrievalAlgebra.fst`.
module internal RetrievalAlgebraKernel =
    let rrfKInt = 60I

    /// Exact rational score with strictly positive denominator (`Den > 0I`).
    type ExactRat = { Num: bigint; Den: bigint }

    let private gcd (a: bigint) (b: bigint) : bigint =
        let mutable x = if a < 0I then -a else a
        let mutable y = if b < 0I then -b else b

        while y <> 0I do
            let t = x % y
            x <- y
            y <- t

        if x = 0I then 1I else x

    let ratReduce (r: ExactRat) : ExactRat =
        if r.Den = 0I then
            invalidArg (nameof r) "ExactRat denominator must be strictly positive."

        let n, d = if r.Den < 0I then -r.Num, -r.Den else r.Num, r.Den
        let g = gcd n d
        { Num = n / g; Den = d / g }

    let ratZero = { Num = 0I; Den = 1I }
    let ratOne = { Num = 1I; Den = 1I }

    let ratInvPos (d: bigint) : ExactRat =
        if d <= 0I then
            invalidArg (nameof d) "Expected strictly positive denominator."

        { Num = 1I; Den = d }

    let ratAdd (a: ExactRat) (b: ExactRat) : ExactRat =
        ratReduce {
            Num = a.Num * b.Den + b.Num * a.Den
            Den = a.Den * b.Den
        }

    let ratSub (a: ExactRat) (b: ExactRat) : ExactRat =
        ratReduce {
            Num = a.Num * b.Den - b.Num * a.Den
            Den = a.Den * b.Den
        }

    let ratCmp (a: ExactRat) (b: ExactRat) : int = compare (a.Num * b.Den) (b.Num * a.Den)

    let ratEq (a: ExactRat) (b: ExactRat) : bool = a.Num * b.Den = b.Num * a.Den

    let ratDiv (a: ExactRat) (b: ExactRat) : ExactRat =
        let n = a.Num * b.Den
        let d = a.Den * b.Num

        if d > 0I then ratReduce { Num = n; Den = d }
        elif d < 0I then ratReduce { Num = -n; Den = -d }
        else ratZero

    let ratToFloat (r: ExactRat) : float = float r.Num / float r.Den

    let compareScope (a: VectorScope) (b: VectorScope) : int =
        match a, b with
        | Platform, Platform -> 0
        | Platform, _ -> -1
        | _, Platform -> 1
        | Deployment, Deployment -> 0
        | Deployment, _ -> -1
        | _, Deployment -> 1
        | Team ta, Team tb -> System.String.CompareOrdinal(ta, tb)
        | Team _, User _ -> -1
        | User _, Team _ -> 1
        | User ua, User ub -> System.String.CompareOrdinal(ua, ub)

    let compareKey (sa: VectorScope, ida: string) (sb: VectorScope, idb: string) : int =
        let sc = compareScope sa sb

        if sc <> 0 then
            sc
        else
            System.String.CompareOrdinal(ida, idb)

    let resort (matches: VectorMatch list) : VectorMatch list =
        matches
        |> List.sortWith (fun a b ->
            let sc = compare b.Score a.Score

            if sc <> 0 then
                sc
            else
                compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))

    /// A rank-tagged candidate hit from one retrieval leg (`LegOrder = 0` for
    /// dense, `1` for sparse; `Rank` is 1-based position within that leg).
    type RankedHit = {
        LegOrder: int
        Rank: int
        Match: VectorMatch
    }

    let private hitPreferred (a: RankedHit) (b: RankedHit) : bool =
        if a.Match.Score > b.Match.Score then true
        elif a.Match.Score < b.Match.Score then false
        elif a.LegOrder < b.LegOrder then true
        elif a.LegOrder > b.LegOrder then false
        else a.Rank <= b.Rank

    let tagLeg (legOrder: int) (matches: VectorMatch list) : RankedHit list =
        matches
        |> List.mapi (fun i m -> {
            LegOrder = legOrder
            Rank = i + 1
            Match = m
        })

    /// Fuse rank-tagged hits in any enumeration order using exact rational RRF
    /// contributions `1 / (rrfK + rank)`, deterministic payload selection
    /// `(raw score desc, leg order asc, rank asc)`, and total-order sort
    /// `(-rrf score, Scope, ChunkId)`.
    let fuseRankedHitsExact (rrfK: bigint) (hits: RankedHit list) : (VectorMatch * ExactRat) list =
        let scores = Dictionary<VectorScope * string, ExactRat * RankedHit>()

        for h in hits do
            let key = (h.Match.Scope, h.Match.ChunkId)
            let contribution = ratInvPos (rrfK + bigint h.Rank)

            match scores.TryGetValue key with
            | true, (existing, prev) ->
                let preferred = if hitPreferred h prev then h else prev
                scores[key] <- (ratAdd existing contribution, preferred)
            | false, _ -> scores[key] <- (contribution, h)

        [
            for KeyValue(_, (rrf, best)) in scores do
                {
                    best.Match with
                        Score = ratToFloat rrf
                },
                rrf
        ]
        |> List.sortWith (fun (ma, ra) (mb, rb) ->
            let sc = ratCmp rb ra

            if sc <> 0 then
                sc
            else
                compareKey (ma.Scope, ma.ChunkId) (mb.Scope, mb.ChunkId))

    /// Fuse dense and sparse ranked lists using exact rational RRF scores.
    let fuseRRFExact
        (rrfK: bigint)
        (dense: VectorMatch list)
        (sparse: VectorMatch list)
        : (VectorMatch * ExactRat) list =
        fuseRankedHitsExact rrfK (tagLeg 0 dense @ tagLeg 1 sparse)

    let fuseRRF (dense: VectorMatch list) (sparse: VectorMatch list) : VectorMatch list =
        fuseRRFExact rrfKInt dense sparse |> List.map fst

    /// Min-max normalisation over exact rational scores: maps equal-score
    /// pools to `1/1` and otherwise `(s - minS) / (maxS - minS)`.
    let minMaxNormaliserExact (scores: ExactRat list) : ExactRat -> ExactRat =
        match scores with
        | [] -> id
        | s0 :: rest ->
            let minS = rest |> List.fold (fun cur x -> if ratCmp x cur < 0 then x else cur) s0
            let maxS = rest |> List.fold (fun cur x -> if ratCmp cur x < 0 then x else cur) s0
            let range = ratSub maxS minS

            if ratCmp range ratZero = 0 then
                (fun _ -> ratOne)
            else
                (fun s -> ratDiv (ratSub s minS) range)

    let normaliseWithinPoolExact (pool: (VectorMatch * ExactRat) list) : (VectorMatch * ExactRat) list =
        let normalise = minMaxNormaliserExact (pool |> List.map snd)

        pool
        |> List.map (fun (m, r) ->
            let nr = normalise r

            { m with Score = ratToFloat nr }, nr)

    /// Min-max normalisation over float scores onto `[0, 1]`: best candidate
    /// maps to `1.0`, weakest to `0.0`, equal-score pools map every score to
    /// `1.0`. Shared by fallback normalisation and MMR's relevance term.
    let minMaxNormaliser (scores: float list) : float -> float =
        match scores with
        | [] -> id
        | _ ->
            let minS = List.min scores
            let range = List.max scores - minS

            if range = 0.0 then
                (fun _ -> 1.0)
            else
                (fun s -> (s - minS) / range)

    let normaliseWithinPool (pool: VectorMatch list) : VectorMatch list =
        let normalise = minMaxNormaliser (pool |> List.map _.Score)
        pool |> List.map (fun m -> { m with Score = normalise m.Score })

    /// Whether a leg asked for `asked` candidates should widen its page size.
    let needsWidening (target: int) (asked: int) (returned: int) (eligible: int) : bool =
        eligible < target && returned >= asked && asked < System.Int32.MaxValue / 2

    /// Keep the first `poolSize` eligible candidates from `raw`, in leg order.
    let eligibleOf (poolSize: int) (isEligible: VectorMatch -> bool) (raw: VectorMatch list) : VectorMatch list =
        raw |> List.filter isEligible |> List.truncate poolSize

    /// The citations a chunk carries in `_factRefs`.
    let citationsOf (m: VectorMatch) : Result<NarrativeFacts.CitationRef, string> list =
        match m.Metadata.TryFind ChunkMetadata.FactRefsKey with
        | Some value -> NarrativeFacts.CitationRef.decodeMetadata value
        | None -> []

    /// Whether a chunk survives derived-citation disclosure (empty passes;
    /// every decoded citation must be affirmatively `Disclosable`; malformed
    /// entries fail closed).
    let derivedChunkDisclosed (verdicts: Map<NarrativeFacts.CitationRef, CitationVerdict>) (m: VectorMatch) : bool =
        citationsOf m
        |> List.forall (function
            | Ok citation -> CitationDisclosure.verdictFor verdicts citation = CitationVerdict.Disclosable
            | Error _ -> false)

    /// Combined pure pre-filter predicate: slice filter, derived-citation
    /// disclosure, and per-candidate audience admission.
    let candidateEligible
        (filter: RetrievalFilter)
        (verdicts: Map<NarrativeFacts.CitationRef, CitationVerdict>)
        (isAdmitted: VectorMatch -> bool)
        (m: VectorMatch)
        : bool =
        RetrievalFilter.admits filter m
        && derivedChunkDisclosed verdicts m
        && isAdmitted m

    /// Pure additive boost step; returns `(anyLifted, updatedPool)`.
    let boostMatches (delta: float) (lifts: VectorMatch -> bool) (matches: VectorMatch list) : bool * VectorMatch list =
        let lifted =
            matches
            |> List.map (fun m ->
                if lifts m then
                    true, { m with Score = m.Score + delta }
                else
                    false, m)

        List.exists fst lifted, lifted |> List.map snd |> resort

    /// Adaptive-K cutoff over descending relevance scores, bounded to `[MinK, MaxK]`.
    let adaptiveCount (hint: AdaptiveKHint) (relevance: VectorMatch list) : int =
        let scores = relevance |> List.map _.Score |> List.toArray

        let cliff =
            [ 0 .. scores.Length - 2 ]
            |> List.tryFind (fun i -> scores[i] - scores[i + 1] >= hint.ScoreFloor && i + 1 >= hint.MinK)
            |> Option.map (fun i -> i + 1)

        let cut =
            match cliff with
            | Some at -> min at hint.MaxK
            | None -> min scores.Length hint.MaxK

        max hint.MinK cut |> min scores.Length

    /// Truncate `matches` via `AdaptiveK` (reading `relevance` when present) or fixed `TopK`.
    let truncateMatches
        (adaptiveK: AdaptiveKHint option)
        (topK: int)
        (relevance: VectorMatch list option)
        (matches: VectorMatch list)
        : VectorMatch list =
        match adaptiveK with
        | Some hint ->
            let kept = adaptiveCount hint (relevance |> Option.defaultValue matches)
            List.truncate kept matches
        | None -> List.truncate topK matches

    /// Group matches stably by the request's scope list order.
    let groupByScope (scopes: VectorScope list) (matches: VectorMatch list) : VectorMatch list =
        let rank (scope: VectorScope) =
            scopes |> List.tryFindIndex ((=) scope) |> Option.defaultValue scopes.Length

        matches |> List.sortBy (fun m -> rank m.Scope)

    /// Pure merge step over `Interleaved` or `Separate` strategies.
    let mergeMatches
        (strategy: MergeStrategy)
        (mmrEnabled: bool)
        (scopes: VectorScope list)
        (topK: int)
        (matches: VectorMatch list)
        : VectorMatch list * bool =
        match strategy with
        | Interleaved when not mmrEnabled -> resort matches |> List.truncate topK, true
        | Interleaved -> List.truncate topK matches, false
        | Separate ->
            let grouped = groupByScope scopes (List.truncate topK matches)
            let spansScopes = grouped |> List.map _.Scope |> List.distinct |> List.length > 1
            grouped, spansScopes

// ─── Score space ──────────────────────────────────────────────────

/// Which scale a retrieved match's `Score` is in — the seam's
/// `ToolUp.Platform.Infra.IRetrievalPipeline.RetrievalScoreSpace`, named here
/// so a caller that opens only this module keeps compiling.
type RetrievalScoreSpace = ToolUp.Platform.Infra.IRetrievalPipeline.RetrievalScoreSpace

module RetrievalScoreSpace =
    /// The stage mark recorded on the trace when the fused pool is
    /// normalised — the trace states the normalisation it applied.
    [<Literal>]
    let NormaliseStage = "Normalise:MinMax"

    /// Stable name of the space, as it appears in the trace stage mark.
    let label (space: RetrievalScoreSpace) : string =
        match space with
        | RetrievalScoreSpace.Cosine -> "Cosine"
        | RetrievalScoreSpace.Fused -> "Fused"
        | RetrievalScoreSpace.Reranked -> "Reranked"

    /// The `ScoreSpace:<space>` stage mark the pipeline appends to
    /// `RetrievalTrace.Stages`, naming the space of the returned scores.
    let stageMark (space: RetrievalScoreSpace) : string = "ScoreSpace:" + label space

    /// The space a composition's scores reach a reader in: a reranker
    /// rescores whatever it is given, otherwise a keyword index means fusion.
    let ofComposition (keywordIndex: bool) (reranker: bool) : RetrievalScoreSpace =
        if reranker then RetrievalScoreSpace.Reranked
        elif keywordIndex then RetrievalScoreSpace.Fused
        else RetrievalScoreSpace.Cosine

    /// The highest unboosted score the space can produce, when the SDK
    /// knows it. `Cosine` and `Fused` both top out at `1.0` (the fused
    /// pool's best candidate is exactly `1.0`); `Reranked` is uncalibrated.
    let upperBound (space: RetrievalScoreSpace) : float option =
        match space with
        | RetrievalScoreSpace.Cosine
        | RetrievalScoreSpace.Fused -> Some 1.0
        | RetrievalScoreSpace.Reranked -> None

    /// Whether a `MinScore` threshold can be met in `space`, as the message
    /// a startup validator should warn with — `None` when it can. `space`
    /// is `None` when a supplied `IRetrievalPipeline` owns retrieval and
    /// its space is not the SDK's to see. The gate keeps only scores
    /// strictly ABOVE the threshold, so a threshold at the space's upper
    /// bound drops every unboosted match.
    let thresholdFinding (space: RetrievalScoreSpace option) (threshold: float option) : string option =
        match threshold with
        | None -> None
        | Some t ->
            match space with
            | None ->
                Some(
                    sprintf
                        "MinScore = %g is applied to the scores of a supplied IRetrievalPipeline (RagOptions.withRetrievalPipeline), whose score space the SDK cannot see. Confirm that pipeline's scores can exceed %g; if they cannot, the gate drops every chunk and the assistant answers with no retrieved context."
                        t
                        t
                )
            | Some space ->
                match upperBound space with
                | None ->
                    Some(
                        sprintf
                            "MinScore = %g is applied in the %s score space: the composed reranker's own scores (RagOptions.withReranker). IReranker promises an ordering, not a calibrated scale, so the SDK cannot confirm %g is reachable. Check it against that reranker's documented score range; a threshold above it drops every chunk and the assistant answers with no retrieved context."
                            t
                            (label space)
                            t
                    )
                | Some bound when not (RetrievalScoreSpace.admits space threshold bound) ->
                    Some(
                        sprintf
                            "MinScore = %g cannot be met in the %s score space, which tops out at %g: the gate keeps only scores strictly above the threshold, so it drops every unboosted chunk and the assistant answers with no retrieved context. Lower it (RagOptions.withMinScore)."
                            t
                            (label space)
                            bound
                    )
                | Some _ -> None

// ─── Stage marks ──────────────────────────────────────────────────

/// How a bounded stage ended without its result.
[<RequireQualifiedAccess>]
type BoundedFault =
    /// The stage overran its budget and was abandoned.
    | TimedOut
    /// The stage raised.
    | Failed

/// Naming a `BoundedFault`.
module BoundedFault =
    /// The fault's name, as it appears in a `…Degraded:<fault>` mark.
    let label (fault: BoundedFault) : string =
        match fault with
        | BoundedFault.TimedOut -> "TimedOut"
        | BoundedFault.Failed -> "Failed"

/// The three additive nudges the pipeline applies after the reranker.
[<RequireQualifiedAccess>]
type BoostKind =
    /// A chunk whose `_originModule` is the request's `ActiveModule`.
    | ActiveModule
    /// A chunk stamped `_isSummary = "true"`.
    | Summary
    /// A chunk whose `_factRefs` cite a fact resolved this turn.
    | FactNarrativeJoin

/// The step that ordered the pool, named on the trace as `FinalOrder:<step>`.
[<RequireQualifiedAccess>]
type OrderingStep =
    /// The dense store's ranking (no keyword index composed).
    | Dense
    /// The fused dense and keyword ranking.
    | RRF
    /// The reranker's ranking.
    | Rerank
    /// A boost's re-sort.
    | Boost of
        /// The boost that re-sorted.
        kind: BoostKind
    /// MMR's diversity order.
    | MMR
    /// The `Interleaved` merge's re-sort by score.
    | Interleaved
    /// The `Separate` merge's grouping by scope.
    | Separate

/// One mark a retrieval stage records on `RetrievalTrace.Stages`. The
/// trace carries the marks rendered by `RetrievalStage.mark`; the strings
/// are a shipped grammar, so a case is added rather than a string renamed.
[<RequireQualifiedAccess>]
type RetrievalStage =
    /// The requested scopes were narrowed to the readable ones.
    | AuthoriseScopes
    /// The request's fact clause was resolved.
    | FactResolve
    /// The disclosure gate withheld at least one resolved fact.
    | DisclosureFilter
    /// The fact stage ended without its result; no fact is admitted.
    | FactsDegraded of
        /// How it ended.
        fault: BoundedFault
    /// The query was resolved against the conversation's history.
    | QueryRewrite
    /// The dense candidates were retrieved.
    | Dense
    /// The bounded query embed produced no vector, so the dense branch is empty.
    | DenseDegraded of
        /// What the embed answered (never `Embedded`).
        outcome: QueryEmbedOutcome
    /// The keyword candidates were retrieved.
    | Sparse
    /// The dense and keyword rankings were fused.
    | RRF
    /// The request's metadata filter was applied.
    | MetadataFilter
    /// The request's origin filter was applied.
    | OriginFilter
    /// The derived-disclosure check ended without its result; every chunk carrying citations is dropped.
    | DerivedDisclosureDegraded of
        /// How it ended.
        fault: BoundedFault
    /// The derived-disclosure check dropped at least one chunk.
    | DerivedDisclosure
    /// How many chunks the derived-disclosure check dropped.
    | DerivedDisclosureDropped of
        /// The chunks dropped.
        dropped: int *
        /// The pool it read.
        pool: int
    /// The fused pool was normalised onto `[0, 1]`.
    | Normalise
    /// The reranker scored the pool.
    | Rerank
    /// The pool was larger than the reranker's batch and was capped at it.
    | RerankCapped of
        /// The candidates the reranker scored.
        reranked: int *
        /// The pool it was handed.
        pool: int
    /// A boost was applied.
    | Boost of
        /// Which boost.
        kind: BoostKind
    /// MMR reordered the pool.
    | MMR
    /// The request's adaptive-K hint truncated the pool.
    | AdaptiveK
    /// The request's `TopK` truncated the pool.
    | TopK
    /// The merge bounded the result.
    | Merge of
        /// The step, when the merge itself ordered the pool.
        ordered: OrderingStep option
    /// The step whose order the caller receives.
    | FinalOrder of
        /// The step.
        step: OrderingStep
    /// The space the returned scores are in.
    | ScoreSpace of
        /// The space.
        space: RetrievalScoreSpace

/// Rendering a `RetrievalStage`, and the order it leaves.
module RetrievalStage =
    let private boostMark (kind: BoostKind) =
        match kind with
        | BoostKind.ActiveModule -> "ActiveModuleBoost"
        | BoostKind.Summary -> "SummaryBoost"
        | BoostKind.FactNarrativeJoin -> "FactNarrativeJoin"

    let private orderingMark (step: OrderingStep) =
        match step with
        | OrderingStep.Dense -> "Dense"
        | OrderingStep.RRF -> "RRF"
        | OrderingStep.Rerank -> "Rerank"
        | OrderingStep.Boost kind -> boostMark kind
        | OrderingStep.MMR -> "MMR"
        | OrderingStep.Interleaved -> "Interleaved"
        | OrderingStep.Separate -> "Separate"

    /// The mark's string on the trace.
    let mark (stage: RetrievalStage) : string =
        match stage with
        | RetrievalStage.AuthoriseScopes -> "AuthoriseScopes"
        | RetrievalStage.FactResolve -> "FactResolve"
        | RetrievalStage.DisclosureFilter -> "DisclosureFilter"
        | RetrievalStage.FactsDegraded fault -> "FactsDegraded:" + BoundedFault.label fault
        | RetrievalStage.QueryRewrite -> "QueryRewrite"
        | RetrievalStage.Dense -> "Dense"
        | RetrievalStage.DenseDegraded outcome -> "DenseDegraded:" + QueryEmbedOutcome.label outcome
        | RetrievalStage.Sparse -> "Sparse"
        | RetrievalStage.RRF -> "RRF"
        | RetrievalStage.MetadataFilter -> "MetadataFilter"
        | RetrievalStage.OriginFilter -> "OriginFilter"
        | RetrievalStage.DerivedDisclosureDegraded fault -> "DerivedDisclosureDegraded:" + BoundedFault.label fault
        | RetrievalStage.DerivedDisclosure -> "DerivedDisclosure"
        | RetrievalStage.DerivedDisclosureDropped(dropped, pool) -> sprintf "DerivedDisclosure:%d/%d" dropped pool
        | RetrievalStage.Normalise -> RetrievalScoreSpace.NormaliseStage
        | RetrievalStage.Rerank -> "Rerank"
        | RetrievalStage.RerankCapped(reranked, pool) -> sprintf "Rerank:%d/%d" reranked pool
        | RetrievalStage.Boost kind -> boostMark kind
        | RetrievalStage.MMR -> "MMR"
        | RetrievalStage.AdaptiveK -> "AdaptiveK"
        | RetrievalStage.TopK -> "TopK"
        | RetrievalStage.Merge _ -> "Merge"
        | RetrievalStage.FinalOrder step -> "FinalOrder:" + orderingMark step
        | RetrievalStage.ScoreSpace space -> RetrievalScoreSpace.stageMark space

    /// The order a stage leaves the pool in, when the stage orders it.
    let ordering (stage: RetrievalStage) : OrderingStep option =
        match stage with
        | RetrievalStage.Dense -> Some OrderingStep.Dense
        | RetrievalStage.RRF -> Some OrderingStep.RRF
        | RetrievalStage.Rerank -> Some OrderingStep.Rerank
        | RetrievalStage.Boost kind -> Some(OrderingStep.Boost kind)
        | RetrievalStage.MMR -> Some OrderingStep.MMR
        | RetrievalStage.Merge ordered -> ordered
        | _ -> None

/// A bounded stage: the work runs under a wall-clock budget, and an overrun
/// or a fault is returned as data for the stage to mark.
module internal Bounded =
    /// Run `work` within `budgetMs`. `None` leaves it unbounded, and a fault
    /// raises. `StartChild` bounds the wait, not the work: an overrunning
    /// child is abandoned and finishes on its own, so `work` must touch no
    /// state the caller reads afterwards.
    let run (budgetMs: int option) (work: Async<'T>) : Async<Result<'T, BoundedFault>> =
        match budgetMs with
        | None -> async {
            let! value = work
            return Ok value
          }
        | Some budget -> async {
            let bounded = async {
                let! child = Async.StartChild(work, max 1 budget)
                return! child
            }

            match! Async.Catch bounded with
            | Choice1Of2 value -> return Ok value
            | Choice2Of2(:? System.TimeoutException) -> return Error BoundedFault.TimedOut
            | Choice2Of2 _ -> return Error BoundedFault.Failed
          }

/// Min-max normalisation of a pool's scores onto `[0, 1]`: the
/// best candidate maps to `1.0`, the weakest to `0.0`, and a pool whose
/// scores are all equal (a single candidate included) maps every score to
/// `1.0`. Affine and increasing, so it never changes the pool's order.
/// Shared by the fused-pool normalisation and MMR's relevance term.
let private minMaxNormaliser (scores: float list) : float -> float =
    RetrievalAlgebraKernel.minMaxNormaliser scores

/// Normalise a fused pool onto `[0, 1]` (see `Fused`).
let private normaliseWithinPool (pool: VectorMatch list) : VectorMatch list =
    RetrievalAlgebraKernel.normaliseWithinPool pool

// ─── Tokenisation for MMR similarity ──────────────────────────────

let private tokenPattern = Regex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)

let private tokeniseSet (text: string) : Set<string> =
    if System.String.IsNullOrEmpty text then
        Set.empty
    else
        [
            for m in tokenPattern.Matches(text) do
                m.Value.ToLowerInvariant()
        ]
        |> Set.ofList

let private jaccard (a: Set<string>) (b: Set<string>) =
    if a.IsEmpty && b.IsEmpty then
        0.0
    else
        let inter = Set.intersect a b |> Set.count |> float
        let union = Set.union a b |> Set.count |> float
        if union = 0.0 then 0.0 else inter / union

// ─── Maximal Marginal Relevance ───────────────────────────────────

/// MMR rerank: greedily pick the next candidate that maximises a balance
/// between its retrieval score and its dissimilarity from the already-
/// picked set. Token-level Jaccard is the similarity proxy — exact for
/// near-duplicates, cheap, and produces no extra embedder calls.
///
/// `lambda` ∈ [0, 1]. λ = 1 is pure relevance (no MMR effect); λ = 0 is
/// pure diversity. The default `0.5` balances the two — typical of the
/// literature for first-pass diversification.
///
/// Score scales between MMR-out and the input may differ; callers that
/// truncate by absolute score should not chain MMR with another scoring
/// stage. The pipeline applies MMR after the rerank and the boosts, and its
/// order is the order the caller receives — nothing re-sorts after it
/// .
let private applyMmr (lambda: float) (candidates: VectorMatch list) : VectorMatch list =
    if candidates.Length <= 1 then
        candidates
    else
        // Cache token sets — we'll touch each candidate O(N) times during
        // the picking loop.
        let tokens =
            candidates |> List.map (fun c -> (c, tokeniseSet c.Content)) |> List.toArray

        let remaining = ResizeArray(tokens)
        let picked = ResizeArray<VectorMatch * Set<string>>()
        let result = ResizeArray<VectorMatch>()

        // Normalise relevance scores to [0, 1] within the pool so the
        // λ * relevance term and the (1 - λ) * diversity term are on the
        // same scale. A reranker's scores are otherwise on an uncalibrated
        // range, and a boosted pool can exceed 1.0.
        let normalised = minMaxNormaliser (candidates |> List.map _.Score)

        while remaining.Count > 0 do
            let mutable bestIdx = 0
            let mutable bestScore = System.Double.NegativeInfinity

            for i in 0 .. remaining.Count - 1 do
                let (cand, candTokens) = remaining[i]
                let relevance = normalised cand.Score

                let maxSim =
                    if picked.Count = 0 then
                        0.0
                    else
                        picked
                        |> Seq.map (fun (_, pickedTokens) -> jaccard candTokens pickedTokens)
                        |> Seq.max

                let mmrScore = lambda * relevance - (1.0 - lambda) * maxSim

                if mmrScore > bestScore then
                    bestScore <- mmrScore
                    bestIdx <- i

            let (chosen, chosenTokens) = remaining[bestIdx]
            picked.Add((chosen, chosenTokens))
            result.Add(chosen)
            remaining.RemoveAt(bestIdx)

        result |> List.ofSeq

// ─── Adaptive top-K & Merge ───────────────────────────────────────
// Implemented in `RetrievalAlgebraKernel.adaptiveCount` and `groupByScope`.

// ─── Pipeline options ─────────────────────────────────────────────

/// Backend-tuning knobs for `RetrievalPipeline`. Exposed at construction
/// time, not per-request, because they affect the wiring shape rather than
/// the query intent — a deployment that wants per-call control wraps the
/// pipeline.
type RetrievalPipelineOptions = {
    /// Optional cross-encoder reranker. Applied after RRF fusion and its
    /// normalisation, before the boosts, MMR and adaptive-K / topK
    /// truncation. `None` skips rerank. The candidate pool is inflated when
    /// a reranker is present so the reranker sees a meaningful working set.
    ///
    /// The reranker scores every candidate the pipeline returns:
    /// a pool larger than `MaxBatchSize` is capped at it (the trace records
    /// `Rerank:<n>/<pool>`), so a reranker whose `MaxBatchSize` is below the
    /// request's `TopK` returns at most `MaxBatchSize` matches. The pool is
    /// not split across calls, because `IReranker` promises no scale shared
    /// between calls.
    Reranker: IReranker option
    /// Enable MMR diversity reranking. Off by default — MMR helps for
    /// duplicate-heavy corpora (long documents chunked many times) and
    /// hurts for fact-extraction queries where the user expects the most
    /// relevant chunk on top.
    EnableMmr: bool
    /// MMR `λ` parameter ∈ [0, 1]. Higher values favour relevance; lower
    /// values favour diversity. 0.5 is the literature default and generally
    /// balanced. Ignored when `EnableMmr = false`.
    MmrLambda: float
    /// Score boost applied to chunks whose `_originModule` metadata
    /// matches the request's `ActiveModule`. Defaults to `+0.05` — small
    /// enough that strongly-relevant content from another module still
    /// outranks a weak module-match, large enough to break ties when
    /// multiple chunks score similarly. Set to `0.0` to disable.
    ///
    /// Every boost is an additive NUDGE within the pool's
    /// score space (`RetrievalScoreSpace`), applied after the fused pool is
    /// normalised onto `[0, 1]`: a boost of `b` lifts a match over one at
    /// most `b` better and never over one further ahead. The three defaults
    /// were re-derived against that unit range (5 %, 10 % and 15 % of it)
    /// and against cosine similarity on the dense-only path, where the same
    /// magnitudes are the same kind of nudge.
    ///
    /// The boosts apply AFTER the reranker, when one is
    /// composed, and there `b` is measured in units of the reranked pool's
    /// range: the same share of the pool it is on the normalised fused
    /// scale.
    ActiveModuleBoost: float
    /// Score boost applied to chunks marked with `_isSummary = "true"`.
    /// Defaults to `+0.10` — larger than `ActiveModuleBoost`
    /// because summary chunks are *intentionally* the document-level
    /// entry point: "what is this document about?" should land on the
    /// summary first. Set to `0.0` to disable.
    SummaryBoost: float
    /// Score boost applied to a chunk whose `_factRefs` metadata cites a
    /// fact the pre-vector stage resolved for this request — the
    /// fact→narrative join. A fact's own narrative
    /// context should outrank generic similarity, so the default `+0.15`
    /// is larger than `SummaryBoost`. Set to `0.0` to disable, or when no
    /// fact clause / resolver is present it simply never fires.
    FactNarrativeJoinBoost: float
    /// Wall-clock bound, in milliseconds, on a single `IQueryRewriter`
    /// call. The rewrite sits in front of retrieval, which
    /// sits in front of the answering call, so a wedged rewriter would
    /// stall the whole turn; on overrun the pipeline abandons the rewrite
    /// and searches the raw query, recording `Failed` on the trace. Bounds
    /// the seam generically — an implementation may of course impose its
    /// own tighter budget as well. Ignored when no rewriter is wired.
    QueryRewriteTimeoutMs: int
}

module RetrievalPipelineOptions =
    let defaults: RetrievalPipelineOptions = {
        Reranker = None
        EnableMmr = false
        MmrLambda = 0.5
        ActiveModuleBoost = 0.05
        SummaryBoost = 0.10
        FactNarrativeJoinBoost = 0.15
        QueryRewriteTimeoutMs = 2_000
    }

/// The wall-clock budgets a chat turn's retrieval runs under.
/// A slow embedding provider or a slow fact store degrades the turn's
/// retrieval and never stalls the turn: each bounded stage that overruns
/// or faults contributes nothing, and says so with a stage mark (GP 9 —
/// a degraded retrieval is marked, never silent).
///
/// Supplied to `RetrievalPipeline` as the optional `budgets` argument.
/// Omitting it leaves every stage unbounded, a provider failure raising
/// out of `Retrieve` (GP 11). `RagOptions` supplies `defaults` unless a
/// deployment sets its own.
type RetrievalBudgets = {
    /// Policy for the query embed (the dense branch). On any outcome but
    /// `Embedded`, the dense branch returns nothing and the sparse branch,
    /// when one is composed, answers alone; the trace carries a
    /// `DenseDegraded:<TimedOut|Refused|Failed>` stage mark.
    QueryEmbed: QueryEmbedPolicy
    /// Budget for fact resolution and the disclosure check TOGETHER. On
    /// overrun or fault the turn proceeds without pushed facts and the
    /// trace carries `FactsDegraded:<TimedOut|Failed>`. Fail-closed by
    /// construction: a fact whose disclosure check did not complete is
    /// absent, never admitted. The same bound applies, separately, to the
    /// derived-disclosure check: on overrun or fault every
    /// chunk carrying citations is dropped and the trace carries
    /// `DerivedDisclosureDegraded:<TimedOut|Failed>`.
    FactStage: System.TimeSpan
}

module RetrievalBudgets =
    /// SDK default: `QueryEmbedPolicy.defaults` (one attempt, 5 s, no
    /// concurrency ceiling) and a 3 s fact stage.
    let defaults: RetrievalBudgets = {
        QueryEmbed = QueryEmbedPolicy.defaults
        FactStage = System.TimeSpan.FromSeconds 3.0
    }

/// An optional batched write path beside
/// `IRetrievalPipeline.Index`. The ingestion drainer probes for it and,
/// when `SupportsBatch` holds, indexes a whole document in one call —
/// one batched embed and one `IVectorStoreBatch.UpsertBatch` round-trip
/// instead of one upsert per chunk. A pipeline without it, or whose store
/// cannot batch, keeps the per-chunk path unchanged (GP 11).
type IBatchIndexer =
    /// `true` when `IndexBatch` is cheaper than per-chunk `Index` — i.e.
    /// the underlying vector store implements `IVectorStoreBatch`.
    abstract SupportsBatch: bool

    /// Index every `(chunkId, chunk)` of one document into `scope`, with
    /// the per-chunk semantics of `Index` (the same embedding-version
    /// stamp, the same sparse-index upsert). All-or-nothing from the
    /// caller's view: on an exception the caller falls back to per-chunk
    /// `Index`, which is idempotent over whatever the batch wrote.
    abstract IndexBatch: chunks: (string * TextChunk) list -> scope: VectorScope -> Async<unit>

// ─── Pipeline implementation ──────────────────────────────────────

/// Default candidate-pool inflation when hybrid retrieval or rerank is
/// active. We ask each retriever for `max(topK × 4, 32)` so RRF and any
/// downstream cross-encoder have a useful working set — a top-1 query
/// with a single dense and single sparse hit produces no signal for either.
let private inflateForHybridOrRerank (topK: int) = max (topK * 4) 32

// ─── Metadata-equality filter ─────────────────────────

/// Normalise `RetrievalRequest.Filters` to "is there an actual narrowing
/// intent here?". `None` and `Some (empty map)` both mean "no filter" —
/// an empty map constrains nothing, so treating it as a live filter would
/// inflate the candidate pool and add a trace stage for a no-op (GP 11:
/// a filter-less request stays byte-identical).
let private activeFilters (filters: Map<string, string> option) : Map<string, string> option =
    filters |> Option.filter (Map.isEmpty >> not)

/// Candidate-pool inflation for a metadata-filtered query. A store without
/// `IFilteredRetrievalStore` ranks the whole scope, so a filtered pool is
/// asked for this many at once rather than widened from `TopK` one
/// doubling at a time. The metadata filter is strict equality on every
/// pair (`RetrievalFilter.admits`): a chunk that cannot prove it belongs to
/// the requested slice must not reach the model (GP 4).
let private inflateForMetadataFilter (topK: int) = max (topK * 8) 64

/// Whether a leg asked for `asked` candidates should be asked for more: it
/// returned a full page, so the scope may hold more, and fewer than
/// `target` of them are eligible.
let private needsWidening (target: int) (asked: int) (returned: int) (eligible: int) =
    RetrievalAlgebraKernel.needsWidening target asked returned eligible

// ─── Fact-first stage ─────────────────────────────────

/// Score stamped on a resolved-fact match. Facts are exact hits, not
/// similarity matches — they are prepended ahead of the similarity chunks
/// after every ranking stage, so the value only needs to read as
/// "maximally relevant" for any downstream consumer that inspects it (the
/// Sources-panel badge). It never competes in rerank / MMR / topK.
let private factMatchScore = 1.0

/// Project a resolved fact into a `VectorMatch` carrying its id /
/// rendering / freshness / supersession pointer in metadata under the
/// `ChunkMetadata.Fact*` keys, stamped `_origin = "Fact"`.
/// `RAGPromptBuilder.toRetrievedSource` reads these back onto the fact
/// fields of `RetrievedSource`.
let private factToMatch (scope: VectorScope) (rf: ResolvedFact) : VectorMatch =
    let freshnessMeta =
        match rf.Freshness with
        | FactFresh -> "Fresh"
        | FactStale sinceIso -> sprintf "Stale:%s" sinceIso

    let metadata =
        [
            ChunkMetadata.OriginKey, ChunkOrigin.toMetadataValue Fact
            ChunkMetadata.FactIdKey, rf.FactId
            ChunkMetadata.FactRenderingKey, rf.Rendering
            ChunkMetadata.FactFreshnessKey, freshnessMeta
            ChunkMetadata.FactMetricKey, rf.Metric
        ]
        @ (match rf.SupersededBy with
           | Some s -> [ ChunkMetadata.FactSupersededByKey, s ]
           | None -> [])
        |> Map.ofList

    {
        // A synthetic, collision-free chunk id: facts are content-addressed
        // and never share an id namespace with vector chunks.
        ChunkId = "fact:" + rf.FactId
        Content = rf.Rendering
        Score = factMatchScore
        Scope = scope
        Metadata = metadata
    }

/// The scope a resolved fact rides on — the narrowest team/user scope the
/// request is asking for (facts are team-scoped like KB content), else
/// `Deployment` as a coherent default for the Sources-panel authority
/// badge. Purely cosmetic — fact tenant isolation is enforced by the
/// resolver's scope-filtered store read, not by this label.
let private factScopeFor (scopes: VectorScope list) : VectorScope =
    scopes
    |> List.tryFind (fun s ->
        match s with
        | Team _
        | User _ -> true
        | _ -> false)
    |> Option.defaultValue Deployment

// ─── Derived-corpus disclosure ────────────────────────

/// The citations a chunk carries in its `_factRefs` metadata — what
/// narrative-commit stamps (`CitationRef.encodeMetadata`), and the bare
/// comma-separated Fact ids a chunk indexed before it carried other kinds.
/// An entry that reads as no citation is an `Error`. Empty for a chunk with
/// no refs.
let private citationsOf (m: VectorMatch) : Result<NarrativeFacts.CitationRef, string> list =
    RetrievalAlgebraKernel.citationsOf m

/// The fact ids among a chunk's citations, read by the fact→narrative join
/// boost (which prefers the chunks citing a fact resolved this turn).
let private factRefsOf (m: VectorMatch) : string list =
    citationsOf m
    |> List.choose (function
        | Ok(NarrativeFacts.CitationRef.Fact id) -> Some id
        | _ -> None)

/// Whether a chunk survives the derived-disclosure stage: a chunk with no
/// citations always does; a chunk with citations does only when EVERY one
/// has an affirmative `Disclosable` verdict. A withheld citation, one
/// missing from the verdict map, or an entry that reads as no citation drops
/// the chunk (default-deny).
let private derivedChunkDisclosed (verdicts: Map<NarrativeFacts.CitationRef, CitationVerdict>) (m: VectorMatch) : bool =
    RetrievalAlgebraKernel.derivedChunkDisclosed verdicts m

// ─── The stages' working value ────────────────────────────────────

/// One request as it moves through the stages: the pool so far, and what
/// the stages before decided that a later stage or the trace reads.
type private Turn = {
    Request: RetrievalRequest
    Temporal: RetrievalTemporalBounds
    Access: AccessContext
    Clock: System.Diagnostics.Stopwatch
    Permitted: VectorScope list
    /// The query the stages search: the request's, or its rewrite.
    Query: string
    /// The resolved facts, merged ahead of the chunks at the end.
    Facts: VectorMatch list
    Pool: ScoredPool
    /// Exact rational fused RRF scores kept between `candidates` and `normalise`
    /// so fused-pool min-max normalisation uses exact arithmetic without
    /// intermediate float rounding.
    FusedScores: Map<VectorScope * string, RetrievalAlgebraKernel.ExactRat> option
    PoolSize: int
    DenseUsed: bool
    SparseUsed: bool
    /// Each dense candidate's similarity, before fusion.
    DenseSimilarity: Map<VectorScope * string, float>
    RewriteDecision: string option
    RewrittenQueryHash: string option
    Timings: (string * float) list
}

module private Turn =
    let start (request: RetrievalRequest) (access: AccessContext) (space: RetrievalScoreSpace) : Turn = {
        Request = request
        Temporal = RetrievalTemporal.ofRequest request
        Access = access
        Clock = System.Diagnostics.Stopwatch.StartNew()
        Permitted = []
        Query = request.Query
        Facts = []
        Pool = ScoredPool.ofMatches space []
        FusedScores = None
        PoolSize = 0
        DenseUsed = true
        SparseUsed = false
        DenseSimilarity = Map.empty
        RewriteDecision = None
        RewrittenQueryHash = None
        Timings = []
    }

/// A stage reads the turn and returns the next one with the marks it
/// records. Stages return their marks rather than write them anywhere, so
/// a bounded stage abandoned under its budget leaves nothing behind.
type private Stage = Turn -> Async<Turn * RetrievalStage list>

module private Stage =
    /// The stages run in order, their marks in the same order.
    let rec compose (stages: Stage list) : Stage =
        fun turn ->
            match stages with
            | [] -> async.Return(turn, [])
            | stage :: rest -> async {
                let! next, marks = stage turn
                let! last, later = compose rest next
                return last, marks @ later
              }

type RetrievalPipeline
    (
        store: IVectorStore,
        embedder: IEmbeddingProvider,
        // The retrieval admission: which candidates the caller may read,
        // decided before any stage ranks the pool, so a candidate the caller
        // may not read neither takes a result slot nor moves the score of
        // one it may. `None` admits every candidate; the constructor
        // without this argument is this one with `None` (GP 11).
        admission: RetrievalAdmission.IRetrievalAdmission option,
        ?sparseIndex: ISparseIndex,
        ?options: RetrievalPipelineOptions,
        ?tracer: IRetrievalTracer,
        ?platformKnowledgeBase: FeatureMode,
        ?platformKnowledgeBaseSnapshot: unit -> FeatureMode,
        // When supplied, each `Retrieve` reports its per-stage
        // timing breakdown via `RecordRetrievalStages` so `/health/rag`
        // can expose per-stage P50/P95. `None` costs nothing (GP 13).
        ?telemetry: IRagTelemetry,
        // Hard cap on query length. A query longer than this is
        // refused at the top of `Retrieve` (before any embedding call) with a
        // `KnowledgeQueryTooLargeException`. `None` disables the guard.
        ?maxQueryChars: int,
        // Audit sink for the `KnowledgeQueryRejected` event a
        // refusal emits. `None` ⇒ the refusal still raises, just without the
        // audit row (GP 13 — zero cost when unwired, e.g. eval / benchmark).
        ?eventStore: IEventStore,
        // Optional fact resolver. When supplied AND the request
        // carries a `FactClause`, the pipeline resolves the (subject,
        // metric, period) query against the fact store BEFORE vector search
        // and merges the exact fact hits ahead of the similarity chunks as
        // a distinct `ChunkOrigin.Fact` origin. `None` (or a clause-less
        // request) ⇒ no fact stage, byte-identical retrieval (GP 11 / GP 13).
        ?factResolver: IFactResolver,
        // The retrieval egress door. When supplied, every
        // resolved fact is checked against the disclosure gate at the
        // `FactRetrieval` surface BEFORE merge: a denied fact is simply
        // absent from the results and the prompt block — never annotated
        // ("see but don't say" is not a mode). Wire this whenever a
        // resolver is wired: the fact companion's compose registers the
        // gate in DI alongside the store, so the pairing is structural.
        // `None` ⇒ pass-through (GP 11; a resolver-less or fact-less
        // deployment is byte-identical either way).
        ?disclosureGate: IFactDisclosureGate,
        // Conversation-aware query rewrite. When supplied AND
        // the request carries non-empty `History`, a follow-up query
        // ("what about it?", "and the second one?") is resolved against the
        // recent turns before anything embeds it. `None` (or a
        // history-less request) ⇒ the stage never runs: same pool, same
        // stage list, same results (GP 11 / GP 13). The call is bounded by
        // `RetrievalPipelineOptions.QueryRewriteTimeoutMs` and degrades to
        // the raw query on any failure — retrieval never fails because a
        // rewrite did.
        ?queryRewriter: IQueryRewriter,
        // The per-turn budgets (query embed, fact stage). `None`
        // ⇒ every stage unbounded (GP 11); `RagOptions` passes `RetrievalBudgets.defaults` unless
        // configured otherwise.
        ?budgets: RetrievalBudgets,
        // The derived-corpus door for every citation kind: the fact tier's
        // `ICitationDisclosureGate`, which judges each citation a narrative
        // chunk carries by its own authority. `None` ⇒ the disclosure gate
        // above judges the Facts a chunk cites and every other kind fails
        // closed; with neither, a chunk citing only Facts passes (GP 11) and
        // one citing any other kind is dropped.
        ?citationDisclosure: ICitationDisclosureGate
    ) =

    let sparse = sparseIndex
    let opts = defaultArg options RetrievalPipelineOptions.defaults
    let mutable expandParentSections = true

    let fallbackParentContainers =
        System.Collections.Concurrent.ConcurrentDictionary<VectorScope * string, TextChunk>()

    // The derived-corpus door: the citation gate composed, else the
    // disclosure gate judging Facts alone.
    let citationGate =
        citationDisclosure
        |> Option.orElse (disclosureGate |> Option.map CitationDisclosure.ofFactGate)
    // Read the toggle via a thunk so runtime mutation
    //
    // takes effect immediately on the next request without rebuilding
    // the pipeline. When supplied, the snapshot thunk wins; otherwise
    // fall back to the static `platformKnowledgeBase` constructor
    // parameter (test-harness compat) or `FeatureMode.Disabled`
    // (safe default matching `ServerConfig.PlatformKnowledgeBase`).
    let staticMode = defaultArg platformKnowledgeBase FeatureMode.Disabled

    let readPlatformKbMode () =
        match platformKnowledgeBaseSnapshot with
        | Some snap -> snap ()
        | None -> staticMode

    let needsHybridPool = sparse.IsSome || opts.Reranker.IsSome

    // ─── Scope-keyed dense retrieval ──────────────────────────────
    //
    // A TF-IDF-class embedder whose state is keyed per `VectorScope`
    // produces a DIFFERENT vector space per scope: dimension `i` denotes
    // `vocab[i]`, and a per-scope vocabulary makes `vocab[i]` a different
    // term in each scope. One query vector searched across every
    // authorised scope is therefore comparing coordinates that do not
    // denote the same thing, so a team-KB document and a Platform-KB
    // document about the same topic could not both surface, ranked.
    //
    // **Option 1, the operator's resolution.** Embed the query once per
    // authorised scope, search each scope with its own vector, and merge
    // the per-scope results before the filter / rerank / MMR / topK
    // stages — which then operate on the merged pool exactly as they
    // operated on the multi-scope pool before.
    //
    // The N embeds are affordable only because the probe below fails on
    // every stateless provider: OpenAI / Cohere / Anthropic embedders are
    // not scope-keyed and cannot be, so they take the single-vector
    // branch (GP 11), and the per-scope
    // cost lands on the in-process dev embedder alone.
    let scopedEmbedderFactory = ScopedEmbedding.tryFactory embedder

    // One gate per pipeline, so the concurrency ceiling spans
    // every request it serves. `None` when no budgets were supplied.
    let embedGate = budgets |> Option.map (fun b -> QueryEmbedGate(b.QueryEmbed))

    /// Embed the query. With a gate: bounded, and every non-vector outcome
    /// is returned as `Error` for the caller to degrade on. Without one:
    /// the direct call, which raises on a provider failure.
    let embedQuery (provider: IEmbeddingProvider) (query: string) : Async<Result<float32 array, QueryEmbedOutcome>> =
        match embedGate with
        | None -> async {
            let! vector = provider.GenerateEmbedding query
            return Ok vector
          }
        | Some gate -> async {
            match! gate.Embed provider query with
            | QueryEmbedOutcome.Embedded vector -> return Ok vector
            | other -> return Error other
          }

    /// The per-chunk write shared by `Index` and `IndexBatch`: the chunk
    /// stamped with the embedding version of the scope's embedder.
    let stampFor (scopeEmbedder: IEmbeddingProvider) (chunk: TextChunk) = {
        chunk with
            Metadata =
                chunk.Metadata
                |> Map.add EmbeddingVersion.MetadataProviderKey scopeEmbedder.ProviderId
                |> Map.add EmbeddingVersion.MetadataModelKey scopeEmbedder.ModelId
                |> Map.add EmbeddingVersion.MetadataDimensionsKey (string scopeEmbedder.Dimensions)
    }

    /// One search of `scopes` for `count` candidates by `vector`, inside
    /// `filter`'s slice when the store evaluates filters itself.
    let searchDense (filter: RetrievalFilter) (scopes: VectorScope list) (vector: float32 array) (count: int) =
        let temporal = RetrievalTemporal.ofFilter filter

        let scopedFilter =
            RetrievalTemporal.withFilterBounds temporal { filter with SearchScopes = scopes }

        match box store with
        | :? IBitemporalFilteredRetrievalStore as bitemporal -> async {
            match! bitemporal.SearchFilteredTemporal scopedFilter temporal (FilteredQuery.Dense vector) count with
            | Some matches -> return matches
            | None -> return! store.Search scopes vector count
          }
        | :? IFilteredRetrievalStore as filtered -> async {
            match! filtered.SearchFiltered scopedFilter (FilteredQuery.Dense vector) count with
            | Some matches -> return matches
            | None -> return! store.Search scopes vector count
          }
        | _ -> store.Search scopes vector count

    /// One keyword search for `count` candidates, inside `filter`'s slice
    /// when the index evaluates filters itself.
    let searchSparse (index: ISparseIndex) (filter: RetrievalFilter) (query: string) (count: int) =
        let temporal = RetrievalTemporal.ofFilter filter

        match box index with
        | :? IBitemporalFilteredRetrievalStore as bitemporal -> async {
            match! bitemporal.SearchFilteredTemporal filter temporal (FilteredQuery.Keyword query) count with
            | Some matches -> return matches
            | None -> return! index.Search filter.SearchScopes query count
          }
        | :? IFilteredRetrievalStore as filtered -> async {
            match! filtered.SearchFiltered filter (FilteredQuery.Keyword query) count with
            | Some matches -> return matches
            | None -> return! index.Search filter.SearchScopes query count
          }
        | _ -> index.Search filter.SearchScopes query count

    /// Dense candidate retrieval over `filter`'s scopes: the query embedded,
    /// and a search over a candidate count. Single-vector when the embedder
    /// is not scope-keyed; one embed + one search per authorised scope,
    /// merged, when it is.
    ///
    /// **Merge order, and the caveat it carries.** Per-scope results are
    /// merged by descending score with the pipeline's standard
    /// `(Scope, ChunkId)` tie-break, so the merge is a pure function of
    /// the data. Scores from two scopes are NOT strictly comparable —
    /// each is a cosine in its own scope's space, and a small scope's
    /// IDF weights differ from a large one's — so cross-scope ordering is
    /// approximate. That is accepted deliberately rather than papered
    /// over with a rank-fusion framework: the only provider that can take
    /// this branch is the documented dev-only embedder, and a
    /// deployment that needs defensible cross-tenant ranking wants a
    /// stateless embedder, which takes the other branch and has no
    /// incomparability to fuse. (RRF already fuses dense against sparse
    /// downstream, and it is the right tool for genuinely incomparable
    /// *retrievers*; applying it here would flatten the score signal the
    /// boosts and MMR stages read.)
    ///
    /// Returns the degradation alongside the search: `Some`
    /// when a bounded query embed produced no vector (for any authorised
    /// scope, on the scope-keyed branch), in which case that scope
    /// contributes nothing. Always `None` when no budgets were supplied.
    let denseSearcher
        (query: string)
        (filter: RetrievalFilter)
        : Async<(int -> Async<VectorMatch list>) * QueryEmbedOutcome option> =
        match scopedEmbedderFactory with
        | None -> async {
            match! embedQuery embedder query with
            | Ok queryVector -> return searchDense filter filter.SearchScopes queryVector, None
            | Error degraded -> return (fun _ -> async.Return []), Some degraded
          }
        | Some factory -> async {
            let! perScope =
                filter.SearchScopes
                |> List.map (fun scope -> async {
                    match! embedQuery (factory.For scope) query with
                    | Ok queryVector -> return Some(scope, queryVector), None
                    | Error degraded -> return None, Some degraded
                })
                |> Async.Parallel

            let vectors = perScope |> Array.choose fst |> Array.toList

            let search (count: int) = async {
                let! results =
                    vectors
                    |> List.map (fun (scope, vector) -> searchDense filter [ scope ] vector count)
                    |> Async.Parallel

                return
                    results
                    |> Array.toList
                    |> List.concat
                    |> List.sortBy (fun m -> -m.Score, m.Scope, m.ChunkId)
                    |> List.truncate count
            }

            return search, perScope |> Array.tryPick snd
          }

    // Emit the `KnowledgeQueryRejected` audit for an over-length
    // query. Privacy contract matches `RetrievalTrace`: the plaintext query
    // is NEVER persisted — only its SHA256 hash + character count. Best-
    // effort (try/with): a failed audit write must never mask the primary
    // refusal exception. `None` event store ⇒ no-op.
    let emitQueryRejected
        (query: string)
        (queryChars: int)
        (limit: int)
        (scopes: VectorScope list)
        (teamId: string option)
        : Async<unit> =
        async {
            match eventStore with
            | None -> ()
            | Some es ->
                try
                    let payload = {|
                        QueryHash = ToolUp.RAG.RetrievalTracers.hashQuery query
                        QueryChars = queryChars
                        MaxQueryChars = limit
                        Scopes = scopes
                    |}

                    let json =
                        System.Text.Json.JsonSerializer.Serialize(payload, queryRejectedJsonOptions)

                    let scopeId =
                        match teamId with
                        | Some id -> VectorScope.auditScopeId (Team id)
                        | None -> VectorScope.auditScopeId Platform

                    do!
                        EventStore.writeOrRaise
                            es
                            (Events.create scopeId "ToolUp.RAG" KnowledgeQueryRejectedEventType json)
                with _ ->
                    ()
        }

    /// The space this pipeline's returned scores are in: a reranker replaces
    /// every score it is handed with its own, otherwise the keyword index
    /// means fusion. The boosts nudge within it and the caller reads it.
    let composedSpace =
        RetrievalScoreSpace.ofComposition sparse.IsSome opts.Reranker.IsSome

    let factBudgetMs =
        budgets |> Option.map (fun b -> int b.FactStage.TotalMilliseconds)

    let timed (name: string) (work: Async<'T>) : Async<'T * (string * float)> = async {
        let sw = System.Diagnostics.Stopwatch.StartNew()
        let! value = work
        sw.Stop()
        return value, (name, sw.Elapsed.TotalMilliseconds)
    }

    let withMatches (turn: Turn) (matches: VectorMatch list) = {
        turn with
            Pool = { turn.Pool with Matches = matches }
    }

    // ─── The stages, in the order `retrieveScored` composes them ──────

    /// The scopes the caller may read.
    let authorise: Stage =
        fun turn ->
            let permitted =
                authorisedScopes (readPlatformKbMode ()) turn.Access turn.Request.Scopes

            async.Return({ turn with Permitted = permitted }, [ RetrievalStage.AuthoriseScopes ])

    /// Resolve the request's fact clause against the fact store, scope-
    /// filtered to `request.FactScope` (GP 4) and gated for disclosure
    /// BEFORE merge: a fact the gate does not affirmatively disclose is
    /// absent, not annotated. Independent of the vector-scope
    /// authorisation. Clause-less or resolver-less ⇒ no facts and no mark.
    /// Bounded by the fact budget and fail-closed: a fact whose disclosure
    /// check did not complete is absent.
    let facts: Stage =
        fun turn ->
            match factResolver, turn.Request.FactClause with
            | Some resolver, Some clause -> async {
                let request, ctx = turn.Request, turn.Access
                let factScope = request.FactScope

                let resolveAndDisclose = async {
                    let! resolved = resolver.Resolve(factScope, clause)

                    let! disclosed =
                        match disclosureGate, resolved with
                        | Some gate, _ :: _ -> async {
                            let ids = resolved |> List.map _.FactId
                            let! verdicts = gate.Check(factScope, ctx.UserId, FactRetrieval, ids)

                            let permitted =
                                resolved
                                |> List.filter (fun rf ->
                                    match verdicts.TryFind rf.FactId with
                                    | Some FactDisclosable -> true
                                    | Some(FactNotDisclosable _)
                                    | None -> false)

                            let marks =
                                if permitted.Length < resolved.Length then
                                    [ RetrievalStage.DisclosureFilter ]
                                else
                                    []

                            return permitted, marks
                          }
                        | _ -> async.Return(resolved, [])

                    let disclosed, marks = disclosed
                    let scope = factScopeFor request.Scopes
                    return disclosed |> List.map (factToMatch scope), marks
                }

                match! Bounded.run factBudgetMs resolveAndDisclose with
                | Ok(matches, marks) -> return { turn with Facts = matches }, RetrievalStage.FactResolve :: marks
                | Error fault -> return turn, [ RetrievalStage.FactResolve; RetrievalStage.FactsDegraded fault ]
              }
            | _ -> async.Return(turn, [])

    /// Conversation-aware query rewrite: a follow-up whose subject lives
    /// only in an earlier turn is resolved before anything embeds it.
    /// Nothing wired, or no history, ⇒ no mark and the raw query. Bounded by
    /// `QueryRewriteTimeoutMs`, and it degrades to the raw query on any
    /// fault, recording `Failed` — retrieval never fails because a rewrite did.
    let rewrite: Stage =
        fun turn ->
            let request = turn.Request

            match queryRewriter, request.History with
            | Some rewriter, Some(_ :: _ as history) when not (System.String.IsNullOrWhiteSpace request.Query) -> async {
                let! outcome, timing =
                    timed
                        "QueryRewrite"
                        (Bounded.run (Some opts.QueryRewriteTimeoutMs) (rewriter.Rewrite request.Query history))

                let decision, query, hash =
                    match outcome with
                    | Ok(QueryRewritten rewritten) when not (System.String.IsNullOrWhiteSpace rewritten) ->
                        QueryRewriteDecision.Rewritten, rewritten, Some(ToolUp.RAG.RetrievalTracers.hashQuery rewritten)
                    // A blank rewrite is not a rewrite: searching it would
                    // replace a usable query with an empty embedding.
                    | Ok _ -> QueryRewriteDecision.SelfContained, request.Query, None
                    | Error _ -> QueryRewriteDecision.Failed, request.Query, None

                return
                    {
                        turn with
                            Query = query
                            RewriteDecision = Some decision
                            RewrittenQueryHash = hash
                            Timings = turn.Timings @ [ timing ]
                    },
                    [ RetrievalStage.QueryRewrite ]
              }
            | _ -> async.Return(turn, [])

    /// Candidate retrieval: dense, and with a keyword index sparse beside it
    /// fused by RRF, each leg holding only the candidates the caller may
    /// read before anything ranks the pool.
    ///
    /// A candidate is eligible when it is inside the request's slice (its
    /// authorised scopes, metadata filter and origin filter:
    /// `RetrievalFilter.admits`; the metadata filter is strict equality, the
    /// origin filter keeps a chunk with no `_origin` stamp), when every
    /// citation its `_factRefs` carry has an affirmative disclosure verdict
    /// (one gate call per round for the distinct citations, each kind judged
    /// by its own authority, bounded by the fact budget and fail-closed: an
    /// overrun drops every chunk carrying refs), and when the composed
    /// admission admits it.
    ///
    /// Each leg is asked for the pool size and keeps its first that-many
    /// eligible candidates in the leg's own order. A leg that returned a full
    /// page with fewer eligible is asked again for twice as many, until it
    /// holds enough or the scope is exhausted. The pool is therefore the
    /// same whatever ineligible chunks the scope holds: they take no slot,
    /// and since fusion, normalisation, the reranker, the boosts, MMR and
    /// the truncation see only eligible candidates, they move no score. A
    /// store or index implementing `IFilteredRetrievalStore` evaluates the
    /// slice itself, so the first page is usually enough; what it returns is
    /// judged all the same.
    ///
    /// A bounded query embed that produced no vector leaves the dense leg
    /// empty and says so. Each candidate's dense similarity is kept beside
    /// the pool: it is the absolute reading a fused order no longer carries.
    /// Facts merge separately and carry no chunk metadata, so none of this
    /// reads them.
    let candidates: Stage =
        fun turn -> async {
            let request = turn.Request
            let metadataFilter = activeFilters request.Filters

            let hasInProcessTemporalFilter =
                not (RetrievalTemporalBounds.isUnbounded turn.Temporal)
                && not (box store :? IBitemporalFilteredRetrievalStore)

            let poolSize =
                match needsHybridPool, (metadataFilter.IsSome || hasInProcessTemporalFilter) with
                | false, false -> request.TopK
                | true, false -> inflateForHybridOrRerank request.TopK
                | false, true -> inflateForMetadataFilter request.TopK
                | true, true -> max (inflateForHybridOrRerank request.TopK) (inflateForMetadataFilter request.TopK)

            let filter =
                {
                    RetrievalFilter.ofScopes turn.Permitted with
                        RequiredMetadata = defaultArg metadataFilter Map.empty
                        AllowedOrigins = request.OriginFilter
                }
                |> RetrievalTemporal.withFilterBounds turn.Temporal

            // What the rounds decided, read once they are done. One round
            // runs at a time, so nothing here is written from two threads.
            let eligible = Dictionary<VectorScope * string, bool>()

            let restatements =
                Dictionary<VectorScope * string, NarrativeFacts.RestatementNotice list>()

            let inSlice = HashSet<VectorScope * string>()
            let withheld = ref 0
            let disclosureFault = ref None
            let disclosureMs = ref None

            let key (m: VectorMatch) = m.Scope, m.ChunkId
            let asOfTicks = RetrievalTemporalBounds.asOfTicks turn.Temporal

            let fallbackNoticeForSuperseded (c: NarrativeFacts.CitationRef) : NarrativeFacts.RestatementNotice =
                let rendered = NarrativeFacts.CitationRef.render c

                match c with
                | NarrativeFacts.CitationRef.Fact _ -> NarrativeFacts.RestatementNotice.FactRestatementWithheld 1
                | NarrativeFacts.CitationRef.Knowledge _ ->
                    NarrativeFacts.RestatementNotice.KnowledgeSuperseded(rendered, None)
                | NarrativeFacts.CitationRef.View _
                | NarrativeFacts.CitationRef.Calc _
                | NarrativeFacts.CitationRef.Forecast _ -> NarrativeFacts.RestatementNotice.ViewMoved(rendered, None)
                | NarrativeFacts.CitationRef.ModelledFact _
                | NarrativeFacts.CitationRef.Session _ -> NarrativeFacts.RestatementNotice.ViewMoved(rendered, None)

            let judgedPlain (verdicts: Map<NarrativeFacts.CitationRef, CitationVerdict>) (batch: VectorMatch list) =
                batch
                |> List.filter (fun m ->
                    let decoded = citationsOf m

                    let ok =
                        decoded
                        |> List.forall (function
                            | Ok citation ->
                                match CitationDisclosure.verdictFor verdicts citation with
                                | CitationVerdict.Disclosable
                                | CitationVerdict.Superseded -> true
                                | _ -> false
                            | Error _ -> false)

                    if ok then
                        let supNotices =
                            decoded
                            |> List.choose (function
                                | Ok citation when
                                    CitationDisclosure.verdictFor verdicts citation = CitationVerdict.Superseded
                                    ->
                                    Some(fallbackNoticeForSuperseded citation)
                                | _ -> None)

                        if not supNotices.IsEmpty then
                            restatements[key m] <- supNotices

                    ok)

            /// The candidates of `batch` that carry no citation, or whose
            /// every citation is disclosable (or superseded-and-annotated per D5/Q2).
            let disclose (batch: VectorMatch list) = async {
                let carrying = batch |> List.filter (citationsOf >> List.isEmpty >> not)

                let cited =
                    carrying
                    |> List.collect (citationsOf >> List.choose Result.toOption)
                    |> List.distinct

                match carrying, citationGate with
                | [], _ -> return batch
                | _, None ->
                    let! verdicts = CitationDisclosure.judge None turn.Access.UserId FactRetrieval cited
                    return judgedPlain verdicts batch
                | _, Some(:? NarrativeSupersession.IBitemporalCitationInspector as inspector) ->
                    let check =
                        inspector.Inspect(
                            request.FactScope,
                            turn.Access.UserId,
                            FactRetrieval,
                            turn.Temporal.AsOf,
                            cited
                        )

                    let! outcome, (_, ms) = timed "DerivedDisclosure" (Bounded.run factBudgetMs check)
                    disclosureMs.Value <- Some(defaultArg disclosureMs.Value 0.0 + ms)

                    match outcome with
                    | Ok inspection ->
                        return
                            batch
                            |> List.filter (fun m ->
                                let decoded = citationsOf m

                                let ok =
                                    decoded
                                    |> List.forall (function
                                        | Ok citation ->
                                            inspection.Verdicts.TryFind citation = Some
                                                NarrativeSupersession.BitemporalCitationVerdict.Admitted
                                        | Error _ -> false)

                                if ok && not decoded.IsEmpty then
                                    let validCitations = decoded |> List.choose Result.toOption

                                    let notices =
                                        NarrativeFacts.CitationStaleness.evaluateCitations
                                            asOfTicks
                                            inspection.Snapshot
                                            validCitations

                                    if not notices.IsEmpty then
                                        restatements[key m] <- notices

                                ok)
                    | Error fault ->
                        if disclosureFault.Value.IsNone then
                            disclosureFault.Value <- Some fault

                        return batch |> List.filter (citationsOf >> List.isEmpty)
                | _, Some gate ->
                    let check =
                        CitationDisclosure.judge (Some(gate, request.FactScope)) turn.Access.UserId FactRetrieval cited

                    let! verdicts, (_, ms) = timed "DerivedDisclosure" (Bounded.run factBudgetMs check)
                    disclosureMs.Value <- Some(defaultArg disclosureMs.Value 0.0 + ms)

                    match verdicts with
                    | Ok v -> return judgedPlain v batch
                    | Error fault ->
                        // Nothing judged: every chunk carrying a citation
                        // is dropped (default-deny).
                        if disclosureFault.Value.IsNone then
                            disclosureFault.Value <- Some fault

                        return judgedPlain Map.empty batch
            }

            /// Judge every candidate of `batch` not judged before.
            let judge (batch: VectorMatch list) = async {
                let fresh =
                    batch
                    |> List.filter (fun m -> not (eligible.ContainsKey(key m)))
                    |> List.distinctBy key

                let structurallyInside, outside =
                    fresh
                    |> List.partition (fun m ->
                        ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchableMetadata m.Metadata
                        && RetrievalFilter.admits filter m)

                for m in outside do
                    eligible[key m] <- false

                let! temporalDecisions =
                    structurallyInside
                    |> List.map (fun m -> async {
                        let! vis =
                            BitemporalVersionRegistry.isChunkVisible (VectorScope.key m.Scope) turn.Temporal m.Metadata

                        return m, vis
                    })
                    |> Async.Sequential

                let inside = ResizeArray<VectorMatch>()

                for m, vis in temporalDecisions do
                    if vis then inside.Add m else eligible[key m] <- false

                let inside = List.ofSeq inside
                let! disclosed = disclose inside

                let! admitted =
                    match admission, disclosed with
                    | Some a, _ :: _ -> a.Admit turn.Access disclosed
                    | _ -> async.Return disclosed

                let admittedKeys = admitted |> List.map key |> HashSet

                for m in inside do
                    inSlice.Add(key m) |> ignore
                    eligible[key m] <- admittedKeys.Contains(key m)

                withheld.Value <- withheld.Value + inside.Length - disclosed.Length
            }

            let withAttachedRestatements (m: VectorMatch) : VectorMatch =
                match restatements.TryGetValue(key m) with
                | true, computed when not computed.IsEmpty ->
                    let existing = RetrievalRestatements.ofMatch m
                    RetrievalRestatements.attach (List.distinct (existing @ computed)) m
                | _ -> m

            let eligibleOf (raw: VectorMatch list) =
                RetrievalAlgebraKernel.eligibleOf poolSize (fun m -> eligible[key m]) raw
                |> List.map withAttachedRestatements

            /// Widen every leg that needs it, one round at a time. Each leg
            /// is its search, the count it last asked for and what came back.
            let rec widen (legs: ((int -> Async<VectorMatch list>) * int * VectorMatch list * float) list) = async {
                let pending =
                    legs
                    |> List.exists (fun (_, asked, raw, _) ->
                        needsWidening poolSize asked raw.Length (raw |> List.filter (fun m -> eligible[key m])).Length)

                if not pending then
                    return legs
                else
                    let! next =
                        legs
                        |> List.map (fun (search, asked, raw, ms) -> async {
                            if
                                needsWidening
                                    poolSize
                                    asked
                                    raw.Length
                                    (raw |> List.filter (fun m -> eligible[key m])).Length
                            then
                                let wider = asked * 2
                                let! more, (_, spent) = timed "Widen" (search wider)
                                return search, wider, more, ms + spent
                            else
                                return search, asked, raw, ms
                        })
                        |> Async.Parallel

                    let next = List.ofArray next
                    do! judge (next |> List.collect (fun (_, _, raw, _) -> raw))
                    return! widen next
            }

            let degradedMark (degraded: QueryEmbedOutcome option) =
                degraded |> Option.map RetrievalStage.DenseDegraded |> Option.toList

            let similarity (dense: VectorMatch list) =
                dense |> List.map (fun m -> (m.Scope, m.ChunkId), m.Score) |> Map.ofList

            let! searches, retrievalMarks, degraded =
                match sparse with
                | None -> async {
                    let! (search, degraded), (_, embedMs) = timed "Dense" (denseSearcher turn.Query filter)
                    let! raw, (_, searchMs) = timed "Dense" (search poolSize)

                    return
                        [ "Dense", (search, poolSize, raw, embedMs + searchMs) ],
                        RetrievalStage.Dense :: degradedMark degraded,
                        degraded
                  }
                | Some sparseIdx -> async {
                    // The two legs run concurrently and each returns its own
                    // timing, so nothing they share is written from two threads.
                    let denseLeg = async {
                        let! (search, degraded), (_, embedMs) = timed "Dense" (denseSearcher turn.Query filter)
                        let! raw, (_, searchMs) = timed "Dense" (search poolSize)
                        return search, raw, embedMs + searchMs, degraded
                    }

                    let sparseSearch = searchSparse sparseIdx filter turn.Query
                    let! denseChild = Async.StartChild denseLeg
                    let! sparseRaw, (_, sparseMs) = timed "Sparse" (sparseSearch poolSize)
                    let! denseSearch, denseRaw, denseMs, degraded = denseChild

                    return
                        [
                            "Dense", (denseSearch, poolSize, denseRaw, denseMs)
                            "Sparse", (sparseSearch, poolSize, sparseRaw, sparseMs)
                        ],
                        [ RetrievalStage.Dense; RetrievalStage.Sparse ] @ degradedMark degraded,
                        degraded
                  }

            do! judge (searches |> List.collect (fun (_, (_, _, raw, _)) -> raw))
            let! widened = widen (searches |> List.map snd)
            let legs = List.zip (searches |> List.map fst) widened

            let legTimings = legs |> List.map (fun (name, (_, _, _, ms)) -> name, ms)

            let legOf name =
                legs
                |> List.tryFind (fst >> (=) name)
                |> Option.map (fun (_, (_, _, raw, _)) -> eligibleOf raw)
                |> Option.defaultValue []

            let dense = legOf "Dense"

            let! pool, fusedScores, fusion =
                match sparse with
                | None -> async.Return(dense, None, [])
                | Some _ -> async {
                    let! fusedExact, fuseTiming =
                        timed
                            "RRF"
                            (async {
                                return
                                    RetrievalAlgebraKernel.fuseRRFExact
                                        RetrievalAlgebraKernel.rrfKInt
                                        dense
                                        (legOf "Sparse")
                            })

                    let scoreMap =
                        fusedExact |> List.map (fun (m, r) -> (m.Scope, m.ChunkId), r) |> Map.ofList

                    return fusedExact |> List.map fst, Some scoreMap, [ fuseTiming ]
                  }

            let filterMarks =
                (if metadataFilter.IsSome then
                     [ RetrievalStage.MetadataFilter ]
                 else
                     [])
                @ (if request.OriginFilter.IsSome then
                       [ RetrievalStage.OriginFilter ]
                   else
                       [])

            let disclosureMarks =
                (disclosureFault.Value
                 |> Option.map RetrievalStage.DerivedDisclosureDegraded
                 |> Option.toList)
                @ (if withheld.Value > 0 then
                       [
                           RetrievalStage.DerivedDisclosure
                           RetrievalStage.DerivedDisclosureDropped(withheld.Value, inSlice.Count)
                       ]
                   else
                       [])

            let disclosureTiming =
                disclosureMs.Value
                |> Option.map (fun ms -> "DerivedDisclosure", ms)
                |> Option.toList

            return
                {
                    withMatches turn pool with
                        FusedScores = fusedScores
                        PoolSize = poolSize
                        DenseUsed = degraded.IsNone
                        SparseUsed = sparse.IsSome
                        DenseSimilarity = similarity dense
                        Timings = turn.Timings @ legTimings @ fusion @ disclosureTiming
                },
                retrievalMarks
                @ (if sparse.IsSome then [ RetrievalStage.RRF ] else [])
                @ filterMarks
                @ disclosureMarks
        }

    /// A raw fused score tops out at 2/61, so the fused pool is min-max
    /// normalised onto [0, 1] after the scoping filters and before the
    /// boosts. Affine and increasing: the order is unchanged. The cosine
    /// path is left as the store scored it.
    let normalise: Stage =
        fun turn ->
            match turn.Pool.Space, turn.Pool.Matches with
            | RetrievalScoreSpace.Fused, _ :: _ ->
                let normalised =
                    match turn.FusedScores with
                    | Some exactMap when
                        turn.Pool.Matches
                        |> List.forall (fun m -> exactMap.ContainsKey(m.Scope, m.ChunkId))
                        ->
                        turn.Pool.Matches
                        |> List.map (fun m -> m, exactMap[m.Scope, m.ChunkId])
                        |> RetrievalAlgebraKernel.normaliseWithinPoolExact
                        |> List.map fst
                    | _ -> normaliseWithinPool turn.Pool.Matches

                async.Return(withMatches turn normalised, [ RetrievalStage.Normalise ])
            | _ -> async.Return(turn, [])

    /// The composed reranker scores the whole pool the pipeline goes on to
    /// return, capped at its `MaxBatchSize`. The pool is not split across
    /// calls (`IReranker` promises an ordering within a call, not a scale
    /// shared across calls) and no unreranked tail is kept. The boost unit
    /// is read off the pool this stage leaves.
    let rerank: Stage =
        fun turn -> async {
            let! turn, marks =
                match opts.Reranker with
                | None -> async.Return(turn, [])
                | Some r -> async {
                    let pool = turn.Pool.Matches
                    let cap = max 0 (min pool.Length r.MaxBatchSize)

                    let! reordered, timing = timed "Rerank" (r.Rerank turn.Query (List.truncate cap pool))

                    return
                        {
                            turn with
                                Pool = {
                                    turn.Pool with
                                        Matches = reordered
                                        Space = RetrievalScoreSpace.Reranked
                                }
                                Timings = turn.Timings @ [ timing ]
                        },
                        RetrievalStage.Rerank
                        :: (if cap < pool.Length then
                                [ RetrievalStage.RerankCapped(cap, pool.Length) ]
                            else
                                [])
                  }

            return
                {
                    turn with
                        Pool = {
                            turn.Pool with
                                Unit = ScoredPool.unitOf composedSpace turn.Pool.Matches
                        }
                },
                marks
        }

    /// One additive nudge of `magnitude` × the pool's unit to every match
    /// `trigger` selects, then a re-sort. `None` (the boost does not apply
    /// to this request) or a non-positive magnitude is no stage at all. The
    /// active-module boost is announced whenever the request names a
    /// module; the other two only when they lifted a chunk.
    let boost (kind: BoostKind, magnitude: float) (trigger: (VectorMatch -> bool) option) : Stage =
        fun turn ->
            match trigger with
            | Some lifts when magnitude > 0.0 ->
                let anyLifted, boosted =
                    RetrievalAlgebraKernel.boostMatches (magnitude * turn.Pool.Unit) lifts turn.Pool.Matches

                if kind = BoostKind.ActiveModule || anyLifted then
                    async.Return(withMatches turn boosted, [ RetrievalStage.Boost kind ])
                else
                    async.Return(turn, [])
            | _ -> async.Return(turn, [])

    /// The three boosts, after the reranker and on its scale.
    let boosts: Stage =
        fun turn ->
            let resolvedFactIds =
                turn.Facts
                |> List.choose (fun m -> m.Metadata.TryFind ChunkMetadata.FactIdKey)
                |> Set.ofList

            let activeModule =
                turn.Request.ActiveModule
                |> Option.map (fun moduleName m -> m.Metadata.TryFind ChunkMetadata.OriginModuleKey = Some moduleName)

            let summary =
                Some(fun (m: VectorMatch) -> m.Metadata.TryFind ChunkMetadata.IsSummaryKey = Some "true")

            let factNarrativeJoin =
                if Set.isEmpty resolvedFactIds then
                    None
                else
                    Some(fun m -> factRefsOf m |> List.exists resolvedFactIds.Contains)

            Stage.compose
                [
                    boost (BoostKind.ActiveModule, opts.ActiveModuleBoost) activeModule
                    boost (BoostKind.Summary, opts.SummaryBoost) summary
                    boost (BoostKind.FactNarrativeJoin, opts.FactNarrativeJoinBoost) factNarrativeJoin
                ]
                turn

    /// MMR diversification, the last step that orders the pool. The order it
    /// diversified is kept as the pool's `Relevance`.
    let mmr: Stage =
        fun turn ->
            if opts.EnableMmr then
                async {
                    let! diversified, timing = timed "MMR" (async { return applyMmr opts.MmrLambda turn.Pool.Matches })

                    return
                        {
                            turn with
                                Pool = {
                                    turn.Pool with
                                        Matches = diversified
                                        Relevance = Some turn.Pool.Matches
                                }
                                Timings = turn.Timings @ [ timing ]
                        },
                        [ RetrievalStage.MMR ]
                }
            else
                async.Return(turn, [])

    /// Adaptive-K when the request carries a hint, else its fixed `TopK`.
    /// Adaptive-K reads the score gaps of the relevance order, never MMR's
    /// diversity order, and keeps that many of the pool in the pool's order.
    let truncate: Stage =
        fun turn ->
            let pool = turn.Pool

            let kept =
                RetrievalAlgebraKernel.truncateMatches
                    turn.Request.AdaptiveK
                    turn.Request.TopK
                    pool.Relevance
                    pool.Matches

            let mark =
                if turn.Request.AdaptiveK.IsSome then
                    RetrievalStage.AdaptiveK
                else
                    RetrievalStage.TopK

            async.Return(withMatches turn kept, [ mark ])

    /// The merge bounds the result to `TopK`. `Interleaved` re-sorts by score
    /// unless MMR ordered the pool (MMR's order is final); `Separate` groups
    /// the result by scope in the order the request listed the scopes, each
    /// group in the order it arrived.
    let merge: Stage =
        fun turn -> async {
            let request = turn.Request
            let pool = turn.Pool.Matches

            let! (merged, ordered), timing =
                timed
                    "Merge"
                    (async {
                        let merged, reordered =
                            RetrievalAlgebraKernel.mergeMatches
                                request.Merge
                                opts.EnableMmr
                                request.Scopes
                                request.TopK
                                pool

                        let ordering =
                            match request.Merge, reordered with
                            | Interleaved, true -> Some OrderingStep.Interleaved
                            | Separate, true -> Some OrderingStep.Separate
                            | _ -> None

                        return merged, ordering
                    })

            return
                {
                    withMatches turn merged with
                        Timings = turn.Timings @ [ timing ]
                },
                [ RetrievalStage.Merge ordered ]
        }

    /// Emit the turn's trace. The plaintext query is never persisted: the
    /// trace carries its hash and length (the `RetrievalTrace` contract).
    let emitTrace (turn: Turn) (results: VectorMatch list) (marks: RetrievalStage list) (rerankerName: string option) = async {
        match tracer with
        | None -> ()
        | Some t ->
            turn.Clock.Stop()
            let request = turn.Request

            let trace: RetrievalTrace = {
                QueryHash = ToolUp.RAG.RetrievalTracers.hashQuery request.Query
                QueryLength = if isNull request.Query then 0 else request.Query.Length
                RequestedScopes = request.Scopes
                PermittedScopes = turn.Permitted
                TopK = request.TopK
                AdaptiveK = request.AdaptiveK.IsSome
                CandidatePoolSize = turn.PoolSize
                TopScore =
                    match results with
                    | top :: _ -> top.Score
                    | [] -> 0.0
                DenseUsed = turn.DenseUsed
                SparseUsed = turn.SparseUsed
                RerankerName = rerankerName
                LatencyMs = turn.Clock.ElapsedMilliseconds
                Stages = marks |> List.map RetrievalStage.mark
                ResultCount = results.Length
                StageTimings = turn.Timings
                RewriteDecision = turn.RewriteDecision
                RewrittenQueryHash = turn.RewrittenQueryHash
            }

            do! t.Trace trace turn.Access
    }

    /// Before the vector scopes are read: who may read what, and the facts.
    let front = Stage.compose [ authorise; facts ]

    let expandAndDeduplicateMatches (turn: Turn) (matches: VectorMatch list) : Async<VectorMatch list> = async {
        if matches.IsEmpty then
            return matches
        elif not expandParentSections then
            return
                matches
                |> List.map (fun m -> {
                    m with
                        Metadata =
                            m.Metadata
                            |> ToolUp.RAG.IngestionTypes.ChunkStructure.stripTransientJoinKeys
                            |> Map.remove ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey
                })
        else
            let needsStoreLookup =
                matches
                |> List.choose (fun m ->
                    if m.Metadata.ContainsKey ToolUp.RAG.IngestionTypes.ChunkStructure.JoinedParentContentKey then
                        None
                    else
                        match
                            ToolUp.RAG.IngestionTypes.ChunkStructure.tryParentOrdinal m.Metadata,
                            ChunkId.tryParse m.ChunkId
                        with
                        | Some _, Some _ -> Some m.Scope
                        | _ -> None)
                |> List.distinct

            let! scopeMaps =
                needsStoreLookup
                |> List.map (fun sc -> async {
                    let! listed = store.ListChunks sc false
                    return sc, Map.ofList listed
                })
                |> Async.Sequential

            let storeLookup = Map.ofArray scopeMaps

            let tryResolveParent (m: VectorMatch) : (string * string * string option * string list option) option =
                match
                    m.Metadata.TryFind ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey,
                    m.Metadata.TryFind ToolUp.RAG.IngestionTypes.ChunkStructure.JoinedParentContentKey
                with
                | Some pId, Some pContent ->
                    let pRefs =
                        m.Metadata.TryFind ToolUp.RAG.IngestionTypes.ChunkStructure.JoinedParentFactRefsKey

                    let pHeadings = ToolUp.RAG.IngestionTypes.ChunkStructure.tryHeadingPath m.Metadata
                    Some(pId, pContent, pRefs, pHeadings)
                | _ ->
                    match
                        ToolUp.RAG.IngestionTypes.ChunkStructure.tryParentOrdinal m.Metadata, ChunkId.tryParse m.ChunkId
                    with
                    | Some pOrd, Some parsed ->
                        let pId =
                            ChunkId.render {
                                DocumentId = parsed.DocumentId
                                Ordinal = pOrd
                            }

                        let found =
                            storeLookup.TryFind m.Scope
                            |> Option.bind (Map.tryFind pId)
                            |> Option.orElseWith (fun () ->
                                match fallbackParentContainers.TryGetValue((m.Scope, pId)) with
                                | true, c -> Some c
                                | false, _ -> None)

                        found
                        |> Option.map (fun parentChunk ->
                            pId,
                            parentChunk.Content,
                            parentChunk.Metadata.TryFind ChunkMetadata.FactRefsKey,
                            ToolUp.RAG.IngestionTypes.ChunkStructure.tryHeadingPath parentChunk.Metadata)
                    | _ -> None

            let resolved = matches |> List.map (fun m -> m, tryResolveParent m)

            let extraParentRefs =
                resolved
                |> List.choose (fun (m, pOpt) ->
                    match pOpt with
                    | Some(_, _, Some pRefs, _) when m.Metadata.TryFind ChunkMetadata.FactRefsKey <> Some pRefs ->
                        Some pRefs
                    | _ -> None)
                |> List.collect (fun raw ->
                    NarrativeFacts.CitationRef.decodeMetadata raw |> List.choose Result.toOption)
                |> List.distinct

            let! extraAdmitted, extraSnapshotOpt =
                match extraParentRefs, citationGate with
                | [], _ -> async.Return(Set.empty, None)
                | refs, None -> async {
                    let! v = CitationDisclosure.judge None turn.Access.UserId FactRetrieval refs

                    let ok =
                        refs
                        |> List.filter (fun r ->
                            match CitationDisclosure.verdictFor v r with
                            | CitationVerdict.Disclosable
                            | CitationVerdict.Superseded -> true
                            | _ -> false)
                        |> Set.ofList

                    return ok, None
                  }
                | refs, Some(:? NarrativeSupersession.IBitemporalCitationInspector as inspector) -> async {
                    let check =
                        inspector.Inspect(
                            turn.Request.FactScope,
                            turn.Access.UserId,
                            FactRetrieval,
                            turn.Temporal.AsOf,
                            refs
                        )

                    let! res = Bounded.run factBudgetMs check

                    match res with
                    | Ok inspection ->
                        let ok =
                            refs
                            |> List.filter (fun r ->
                                inspection.Verdicts.TryFind r = Some
                                    NarrativeSupersession.BitemporalCitationVerdict.Admitted)
                            |> Set.ofList

                        return ok, Some inspection.Snapshot
                    | Error _ -> return Set.empty, None
                  }
                | refs, Some gate -> async {
                    let check =
                        CitationDisclosure.judge
                            (Some(gate, turn.Request.FactScope))
                            turn.Access.UserId
                            FactRetrieval
                            refs

                    let! res = Bounded.run factBudgetMs check

                    match res with
                    | Ok v ->
                        let ok =
                            refs
                            |> List.filter (fun r ->
                                match CitationDisclosure.verdictFor v r with
                                | CitationVerdict.Disclosable
                                | CitationVerdict.Superseded -> true
                                | _ -> false)
                            |> Set.ofList

                        return ok, None
                    | Error _ -> return Set.empty, None
                  }

            let parentDisclosed (childMeta: Map<string, string>) (pRefsOpt: string option) : bool =
                match pRefsOpt with
                | None -> true
                | Some pRefs when childMeta.TryFind ChunkMetadata.FactRefsKey = Some pRefs -> true
                | Some pRefs ->
                    NarrativeFacts.CitationRef.decodeMetadata pRefs
                    |> List.forall (function
                        | Ok c -> extraAdmitted.Contains c
                        | Error _ -> false)

            let parentExtraNotices (childMeta: Map<string, string>) (pRefsOpt: string option) =
                match pRefsOpt, extraSnapshotOpt with
                | Some pRefs, Some snapshot when childMeta.TryFind ChunkMetadata.FactRefsKey <> Some pRefs ->
                    let cits =
                        NarrativeFacts.CitationRef.decodeMetadata pRefs |> List.choose Result.toOption

                    NarrativeFacts.CitationStaleness.evaluateCitations
                        (RetrievalTemporalBounds.asOfTicks turn.Temporal)
                        snapshot
                        cits
                | _ -> []

            let grouped =
                System.Collections.Generic.Dictionary<VectorScope * string, ResizeArray<VectorMatch>>()

            let ordered =
                ResizeArray<Choice<VectorMatch, VectorScope * string * string * string option * string list option>>()

            for (m, pOpt) in resolved do
                let cleanedMeta =
                    ToolUp.RAG.IngestionTypes.ChunkStructure.stripTransientJoinKeys m.Metadata

                let cleaned = { m with Metadata = cleanedMeta }

                match pOpt with
                | Some(pId, pContent, pRefsOpt, pHeadings) when parentDisclosed cleanedMeta pRefsOpt ->
                    let key = cleaned.Scope, pId

                    match grouped.TryGetValue key with
                    | true, list -> list.Add cleaned
                    | false, _ ->
                        let list = ResizeArray<VectorMatch>()
                        list.Add cleaned
                        grouped[key] <- list
                        ordered.Add(Choice2Of2(cleaned.Scope, pId, pContent, pRefsOpt, pHeadings))
                | _ ->
                    ordered.Add(
                        Choice1Of2 {
                            cleaned with
                                Metadata =
                                    cleaned.Metadata
                                    |> Map.remove ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey
                        }
                    )

            return [
                for item in ordered do
                    match item with
                    | Choice1Of2 flat -> yield flat
                    | Choice2Of2(sc, pId, pContent, pRefsOpt, pHeadings) ->
                        let siblings = grouped[sc, pId] |> Seq.toList
                        let primary = siblings.Head

                        let mergedNotices =
                            (siblings |> List.collect RetrievalRestatements.ofMatch)
                            @ (parentExtraNotices primary.Metadata pRefsOpt)
                            |> List.distinct

                        let allSpans =
                            siblings
                            |> List.collect (fun s -> ToolUp.RAG.IngestionTypes.ChunkStructure.childSpans s.Metadata)
                            |> List.distinct

                        let childIds = siblings |> List.map _.ChunkId

                        let meta =
                            primary.Metadata
                            |> Map.add ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey pId
                            |> Map.add
                                ToolUp.RAG.IngestionTypes.ChunkStructure.MatchedChildIdsKey
                                (ToolUp.RAG.IngestionTypes.ChunkStructure.encodeStringList childIds)

                        let meta =
                            match mergedNotices with
                            | [] -> meta.Remove NarrativeFacts.RestatementNotice.MetadataKey
                            | notices ->
                                meta.Add(
                                    NarrativeFacts.RestatementNotice.MetadataKey,
                                    NarrativeFacts.RestatementNotice.encodeMetadata notices
                                )

                        let meta =
                            match pHeadings with
                            | Some hp when
                                not hp.IsEmpty
                                && not (meta.ContainsKey ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey)
                                ->
                                meta.Add(
                                    ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey,
                                    ToolUp.RAG.IngestionTypes.ChunkStructure.encodeHeadingPath hp
                                )
                            | _ -> meta

                        let meta =
                            if allSpans.IsEmpty then
                                meta
                            else
                                let withMulti =
                                    meta.Add(
                                        ToolUp.RAG.IngestionTypes.ChunkStructure.ChildSpansKey,
                                        ToolUp.RAG.IngestionTypes.ChunkStructure.encodeChildSpans allSpans
                                    )

                                if withMulti.ContainsKey ChunkMetadata.SpanKey then
                                    withMulti
                                else
                                    withMulti.Add(
                                        ChunkMetadata.SpanKey,
                                        ToolUp.RAG.IngestionTypes.ChunkStructure.encodeSpan allSpans.Head
                                    )

                        yield {
                            primary with
                                Content = pContent
                                Metadata = meta
                        }
            ]
    }

    /// `Retrieve` over the readable scopes: the stages composed once.
    let ranked =
        Stage.compose [ rewrite; candidates; normalise; rerank; boosts; mmr; truncate; merge ]

    let retrieveScored (request: RetrievalRequest) (ctx: AccessContext) : Async<ScoredPool> = async {
        // Query-size guard. Refuse an over-length query at the contract
        // boundary, before any embedding call: it is almost always a
        // programming bug (an entire document pasted into the query slot).
        // Emit a `KnowledgeQueryRejected` audit (hash + length only) then
        // raise a structured exception naming `MaxQueryChars`.
        let queryChars = if isNull request.Query then 0 else request.Query.Length

        match maxQueryChars with
        | Some limit when queryChars > limit ->
            do! emitQueryRejected request.Query queryChars limit request.Scopes ctx.TeamId
            raise (KnowledgeQueryTooLargeException(queryChars, limit))
        | _ -> ()

        let start =
            Turn.start request ctx (RetrievalScoreSpace.ofComposition sparse.IsSome false)

        let! turn, frontMarks = front start

        // Resolved facts are read through the same admission as the
        // chunks, before any stage reads them.
        let! admittedFacts =
            match admission, turn.Facts with
            | Some a, _ :: _ -> a.Admit ctx turn.Facts
            | _ -> async.Return turn.Facts

        let turn = { turn with Facts = admittedFacts }

        if turn.Permitted.IsEmpty then
            // No readable vector scope: resolved facts still surface (fact
            // resolution is independent of KB-scope authorisation).
            do! emitTrace turn turn.Facts frontMarks None
            return ScoredPool.ofMatches composedSpace turn.Facts
        else
            let! turn, rankedMarks = ranked turn
            let marks = frontMarks @ rankedMarks
            let finalOrder = marks |> List.choose RetrievalStage.ordering |> List.last

            let marks =
                marks
                @ [
                    RetrievalStage.FinalOrder finalOrder
                    RetrievalStage.ScoreSpace composedSpace
                ]

            match telemetry with
            | Some t -> t.RecordRetrievalStages turn.Timings
            | None -> ()

            let! final = expandAndDeduplicateMatches turn turn.Pool.Matches
            do! emitTrace turn final marks (opts.Reranker |> Option.map _.Name)

            // Resolved facts merge AHEAD of the similarity chunks: they are
            // exact hits, not similarity matches, and bypass every ranking
            // stage. Clause-less ⇒ no facts, so this is the chunks unchanged.
            return {
                turn.Pool with
                    Matches = turn.Facts @ final
                    DenseSimilarity =
                        if turn.DenseUsed then
                            match final |> List.choose (fun m -> turn.DenseSimilarity.TryFind(m.Scope, m.ChunkId)) with
                            | [] -> None
                            | similarities -> Some(List.max similarities)
                        else
                            None
            }
    }

    /// The pipeline with no retrieval admission.
    new
        (
            store: IVectorStore,
            embedder: IEmbeddingProvider,
            ?sparseIndex: ISparseIndex,
            ?options: RetrievalPipelineOptions,
            ?tracer: IRetrievalTracer,
            ?platformKnowledgeBase: FeatureMode,
            ?platformKnowledgeBaseSnapshot: unit -> FeatureMode,
            ?telemetry: IRagTelemetry,
            ?maxQueryChars: int,
            ?eventStore: IEventStore,
            ?factResolver: IFactResolver,
            ?disclosureGate: IFactDisclosureGate,
            ?queryRewriter: IQueryRewriter,
            ?budgets: RetrievalBudgets,
            ?citationDisclosure: ICitationDisclosureGate
        ) =
        RetrievalPipeline(
            store,
            embedder,
            None,
            ?sparseIndex = sparseIndex,
            ?options = options,
            ?tracer = tracer,
            ?platformKnowledgeBase = platformKnowledgeBase,
            ?platformKnowledgeBaseSnapshot = platformKnowledgeBaseSnapshot,
            ?telemetry = telemetry,
            ?maxQueryChars = maxQueryChars,
            ?eventStore = eventStore,
            ?factResolver = factResolver,
            ?disclosureGate = disclosureGate,
            ?queryRewriter = queryRewriter,
            ?budgets = budgets,
            ?citationDisclosure = citationDisclosure
        )

    /// Controls whether matched child leaf chunks carrying `_parentOrdinal`
    /// expand to their enclosing parent section context and deduplicate
    /// sibling hits at retrieval (`true` by default).
    member _.ExpandParentSections
        with get () = expandParentSections
        and set value = expandParentSections <- value

    /// Fluent opt-in / opt-out toggle for Small-to-Big parent section expansion.
    member this.WithParentSectionExpansion(enabled: bool) : RetrievalPipeline =
        expandParentSections <- enabled
        this

    interface IScoredRetrievalPipeline with
        member _.RetrieveScored request ctx = retrieveScored request ctx

    interface IRetrievalPipeline with

        member _.Retrieve request ctx = async {
            let! pool = retrieveScored request ctx
            return pool.Matches
        }

        member _.Index chunkId chunk scope = async {
            if not (ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable chunk) then
                fallbackParentContainers[(scope, chunkId)] <- chunk

                try
                    do! store.Upsert scope chunkId [||] chunk
                with :? System.ArgumentException ->
                    ()
            else
                // The write side of the same geometry. A chunk
                // must be embedded under the vocabulary the queries for its
                // scope will be embedded under; indexing everything through
                // one global embedder while retrieval queried per scope would
                // put the two in different sparse spaces and break retrieval
                // outright. `ScopedEmbedding.forScope` is the identity
                // function on every stateless provider, so the byte-identical
                // path is preserved here too (GP 11).
                let scopeEmbedder = ScopedEmbedding.forScope embedder scope
                let! vector = scopeEmbedder.GenerateEmbedding chunk.Content

                let stamped = stampFor scopeEmbedder chunk

                do! store.Upsert scope chunkId vector stamped

                match sparse with
                | Some idx -> do! idx.Upsert scope chunkId stamped
                | None -> ()
        }

        member _.DeleteByScope scope = async {
            for key in fallbackParentContainers.Keys do
                if fst key = scope then
                    fallbackParentContainers.TryRemove key |> ignore

            do! store.DeleteByScope scope

            match sparse with
            | Some idx -> do! idx.DeleteByScope scope
            | None -> ()
        }

    // The batched write path. Same stamp and same sparse indexing as `Index`;
    // the difference is one batched embed (a cache hit after the drainer's
    // warm-up), one `upsertBatch` reaching `IVectorStoreBatch.UpsertBatch`,
    // and one `SparseIndexBatch.upsertBatch` reaching
    // `ISparseIndexBatch.UpsertBatch` when implemented (falling back to
    // per-chunk `Upsert` for custom `ISparseIndex` implementations).
    interface IBatchIndexer with
        member _.SupportsBatch =
            store :? IVectorStoreBatch
            || (sparse |> Option.exists SparseIndexBatch.supportsBatch)

        member _.IndexBatch chunks scope = async {
            match chunks with
            | [] -> ()
            | _ ->
                let searchable, parentContainers =
                    chunks
                    |> List.partition (fun (_, c) -> ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable c)

                for (pId, pChunk) in parentContainers do
                    fallbackParentContainers[(scope, pId)] <- pChunk

                let stampedParents =
                    parentContainers |> List.map (fun (chunkId, chunk) -> chunkId, [||], chunk)

                let! stampedSearchable =
                    if searchable.IsEmpty then
                        async.Return []
                    else
                        async {
                            let scopeEmbedder = ScopedEmbedding.forScope embedder scope

                            let! vectors =
                                scopeEmbedder.GenerateEmbeddings(searchable |> List.map (fun (_, c) -> c.Content))

                            if vectors.Length <> searchable.Length then
                                failwithf
                                    "Embedding provider '%s/%s' returned %d embeddings for %d chunks; refusing the batched write."
                                    scopeEmbedder.ProviderId
                                    scopeEmbedder.ModelId
                                    vectors.Length
                                    searchable.Length

                            return
                                searchable
                                |> List.mapi (fun i (chunkId, chunk) ->
                                    chunkId, vectors[i], stampFor scopeEmbedder chunk)
                        }

                if not stampedParents.IsEmpty then
                    try
                        do! upsertBatch store scope (stampedParents @ stampedSearchable)
                    with :? System.ArgumentException ->
                        if not stampedSearchable.IsEmpty then
                            do! upsertBatch store scope stampedSearchable
                elif not stampedSearchable.IsEmpty then
                    do! upsertBatch store scope stampedSearchable

                match sparse with
                | Some idx when not stampedSearchable.IsEmpty ->
                    // Skip redundant second SQL write when dense and sparse are the same unified store instance.
                    if not (System.Object.ReferenceEquals(box store, box idx)) then
                        let sparseChunks =
                            stampedSearchable |> List.map (fun (chunkId, _, chunk) -> chunkId, chunk)

                        do! SparseIndexBatch.upsertBatch idx scope sparseChunks
                | _ -> ()
        }