// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Jobs

open ToolUp.Platform
open ToolUp.Platform.Infra

open System
open System.Text

// ─── Phase 645 — registry promotion policies ────────────────────────────
//
// Governed always-on modelling needs "auto-promote only within declared
// tolerances, otherwise queue for human curation" as substrate, not as app
// code. This file is that substrate: a **declared promotion policy** whose
// tolerance predicates over score / comparison output decide, per newly
// registered artifact, whether it is promoted without a human, held for
// one, or refused outright.
//
// **It adds no second state machine.** Every verdict that moves an artifact
// is executed through the Phase 644 author-agnostic seam
// (`ModelTransition.invoke`) with `ModelTransitionAuthor.PolicyVerdict` —
// the case 644 cut for exactly this. The lifecycle graph, the declared-grant
// check and the attributed audit row are therefore written once and judged
// identically whether a human, a peer, or a policy authored the call. What
// this phase adds is the *judgment upstream of* that seam and the durable
// evidence behind it.
//
// **Three things are separated deliberately.**
//
//   1. `PromotionJudge.judge` is **pure and total** — declared tolerances,
//      an observed metric map and an optional incumbent map in, a verdict +
//      per-tolerance evidence out. No store, no clock, nothing ambient, for
//      the reason `ModelTransition.judge` is pure: a fail-safe claim about a
//      policy is only worth making against the SHIPPED function.
//   2. `ModelPromotionPolicyEvaluator` resolves what the pure judge needs
//      (the artifact, the incumbent, the metrics) and executes the verdict.
//      Every resolution failure it meets becomes a *queued* decision, never
//      a promoted one.
//   3. The `PromotionDecision` is stored, so the evidence a verdict rested
//      on outlives the process that computed it — and so the curation queue
//      is a query rather than an operator's memory.
//
// **Fail-safe is structural, not a default value.** No declared policy
// queues. An unevaluable tolerance queues. A raising metric source queues.
// An empty `PromoteWhen` queues — an empty conjunction is *vacuously true*
// in ordinary logic, and reading it that way here would mean a policy
// declaring no promotion tolerances promoted everything. That is the one
// place where the mathematically-natural reading is the dangerous one, so
// it is refused explicitly rather than inherited.
//
// **Supersession is never silent.** An auto-promotion that displaces a
// currently-`Approved` artifact retires the incumbent through the same seam
// and records both the superseded key and the per-metric deltas that
// justified it. Without that, a refresh would change what a consumer
// resolves with nothing anywhere saying so.
//
// **Generic vocabulary throughout (GP 1).** "Promotion policy", "tolerance",
// "metric", "incumbent" — any governed-artifact consumer can declare one;
// nothing here knows what is being modelled.
//
// **Six portability rules (GP 12).**
// 1. *Identity by value* — policies, tolerances, decisions and artifacts are
//    value records keyed by hash strings; no live handle crosses a seam.
// 2. *Async at every boundary* — every evaluator method returns `Async<_>`.
// 3. *Behaviour as data* — the tolerances, their comparators, the metric
//    source and the policy's transition grant are all declared values; a
//    refusal is a typed `PromotionPolicyError`, never an exception.
// 4. *Stateless between calls* — every call carries its scope + artifact
//    key; the evaluator caches nothing across calls.
// 5. *No cross-shard ordering* — decisions are independent per artifact.
// 6. *Precision at the lower bound* — timestamps are `DateTimeOffset`
//    supplied by the caller; identity is an exact SHA-256 key.

/// How one declared tolerance compares an observed metric — the typed
/// comparator half of a tolerance predicate (GP 12 rule 3).
///
/// **Incumbent-relative comparators are first-class, not a special case of
/// the absolute ones.** "Is this fit stable against the one it would
/// replace" is the question a standing refit actually asks, and expressing
/// it as an absolute threshold requires the operator to re-derive the
/// threshold every time the incumbent moves — which is precisely the manual
/// step this phase exists to remove.
///
/// Every case carries exactly one float (`PromotionComparator.bound`), so
/// the evidence record stays flat and an operator surface can render any
/// tolerance without matching on its case.
[<RequireQualifiedAccess>]
type PromotionComparator =
    /// Absolute floor: the observed metric must be `>= threshold`.
    /// Direction-independent — the operator states the inequality directly.
    | AtLeast of threshold: float
    /// Absolute ceiling: the observed metric must be `<= threshold`.
    | AtMost of threshold: float
    /// The observed metric must beat the incumbent's, **in the tolerance's
    /// declared direction**, by more than `margin` (`0.0` = any strict
    /// improvement). The champion-challenger comparison (Phase 456) as a
    /// declared predicate.
    | ImprovesOnIncumbentBy of margin: float
    /// Stability: the observed metric may be worse than the incumbent's, in
    /// the declared direction, by at most `tolerance` — the "a refit is
    /// allowed to drift a little, not a lot" predicate. An improvement
    /// always satisfies it.
    | NoWorseThanIncumbentBy of tolerance: float
    /// Two-sided stability band: `|observed - incumbent|` must be at most
    /// `|incumbent| * fraction`. Direction-independent, because a parameter
    /// that moved sharply in the *favourable* direction is as much a reason
    /// to look as one that moved against — which is what a stability
    /// tolerance is for. An incumbent of exactly `0.0` therefore demands an
    /// exact match, which is the honest reading of a proportional band
    /// around zero rather than a special case worth inventing.
    | WithinFractionOfIncumbent of fraction: float

[<RequireQualifiedAccess>]
module PromotionComparator =

    /// The stable lowercase label recorded on the stored evidence and the
    /// audit trail. Do not rename without a wire-format bump — a decision
    /// record is read long after the code that wrote it.
    let label (comparator: PromotionComparator) : string =
        match comparator with
        | PromotionComparator.AtLeast _ -> "at-least"
        | PromotionComparator.AtMost _ -> "at-most"
        | PromotionComparator.ImprovesOnIncumbentBy _ -> "improves-on-incumbent-by"
        | PromotionComparator.NoWorseThanIncumbentBy _ -> "no-worse-than-incumbent-by"
        | PromotionComparator.WithinFractionOfIncumbent _ -> "within-fraction-of-incumbent"

    /// The single declared number the comparator carries.
    let bound (comparator: PromotionComparator) : float =
        match comparator with
        | PromotionComparator.AtLeast threshold -> threshold
        | PromotionComparator.AtMost threshold -> threshold
        | PromotionComparator.ImprovesOnIncumbentBy margin -> margin
        | PromotionComparator.NoWorseThanIncumbentBy tolerance -> tolerance
        | PromotionComparator.WithinFractionOfIncumbent fraction -> fraction

    /// Does this comparator need an incumbent value to be evaluable at all?
    /// A tolerance that needs one and has none is *unevaluable*, which
    /// queues — it is never quietly treated as satisfied.
    let requiresIncumbent (comparator: PromotionComparator) : bool =
        match comparator with
        | PromotionComparator.AtLeast _
        | PromotionComparator.AtMost _ -> false
        | PromotionComparator.ImprovesOnIncumbentBy _
        | PromotionComparator.NoWorseThanIncumbentBy _
        | PromotionComparator.WithinFractionOfIncumbent _ -> true

/// One declared tolerance predicate: a named metric, which way it improves,
/// and the comparator applied to it.
///
/// `Direction` is carried per tolerance rather than per policy because one
/// policy routinely mixes an error measure with a fit score, and a single
/// policy-level direction would force an operator to declare two policies
/// for one decision.
type PromotionTolerance = {
    /// The metric name to look up in the observed (and incumbent) map. A
    /// name forge looks up — never a statistic forge computes (plan D10).
    Metric: string
    /// Which way this metric improves (Phase 456's `MetricDirection`, reused
    /// rather than re-declared so a comparison and a policy cannot disagree
    /// about what "better" means).
    Direction: MetricDirection
    /// How the observed value is judged.
    Comparator: PromotionComparator
}

/// Where a policy reads the metrics it judges.
///
/// Two cases, both resolvable from already-composed substrate. A third
/// "whatever the caller passes in" case is deliberately absent: a policy
/// whose evidence source is the caller's choice is not a declared policy.
[<RequireQualifiedAccess>]
type PromotionMetricSource =
    /// The artifact's fit-reported diagnostics (Phase 453), carried verbatim
    /// from the fit. Available on every registered artifact with no further
    /// substrate composed.
    | Diagnostics
    /// The most recent stored holdout-evaluation run's provider-computed
    /// metrics (Phase 456) — i.e. score / comparison output. Requires an
    /// `IModelEvaluationRunner` to be composed; a policy declaring it
    /// without one queues rather than promoting on nothing.
    | LatestEvaluation
    /// The most recent stored shadow comparison of the artifact against the
    /// incumbent (`ShadowComparisons`): the candidate's holdout metrics, its
    /// diagnostics as `diagnostic.<name>` and the stability report as
    /// `stability.*`, judged against the incumbent's metrics and diagnostics
    /// on the same holdout. A comparison against an artifact other than the
    /// incumbent is stale, and queues.
    | ShadowComparison

[<RequireQualifiedAccess>]
module PromotionMetricSource =

    /// Stable label for the stored decision + audit row.
    let label (source: PromotionMetricSource) : string =
        match source with
        | PromotionMetricSource.Diagnostics -> "diagnostics"
        | PromotionMetricSource.LatestEvaluation -> "latest-evaluation"
        | PromotionMetricSource.ShadowComparison -> "shadow-comparison"

/// A declared promotion policy — versioned like any other declared config.
///
/// **`Version` is the operator's, not the store's.** A tolerance change that
/// keeps the same `PolicyId` and does not advance `Version` produces
/// decisions indistinguishable from those made under the previous rules, so
/// the recorded evidence stops being able to explain itself. The field
/// exists to make that a visible omission rather than an invisible one.
///
/// **The grant is declared here because a policy's authority is the
/// deployment's statement, not the policy's own claim.** Phase 644 takes the
/// grant as a parameter precisely so an author cannot carry one it controls;
/// a policy record IS a deployment declaration, so this is where the
/// deployment says what its policy may do. `ModelTransitionAuthority.none`
/// (the default) admits nothing — a policy declared without a grant can
/// still judge, and every verdict it reaches is recorded, but it moves
/// nothing. That is a legitimate and useful shape: a dry run.
type PromotionPolicy = {
    /// Stable id recorded as the transition's author (`PolicyVerdict`) and
    /// on every decision. "The policy decided" is only auditable if the
    /// trail names WHICH policy.
    PolicyId: string
    /// The operator's version of the declared rules.
    Version: int
    /// The spec hashes this policy governs. **Empty = every artifact in the
    /// scope** — the deployment-wide default policy.
    SpecHashes: string list
    /// Where the judged metrics come from.
    Source: PromotionMetricSource
    /// A declared floor: every tolerance here must hold, and one that is
    /// evaluable and *unsatisfied* is a `Reject`, not a queue. Empty (the
    /// default) means no floor — nothing is ever auto-rejected.
    RejectUnless: PromotionTolerance list
    /// Every tolerance here must hold for `AutoPromote`. **Empty means
    /// nothing is ever auto-promoted** — see the file header on why the
    /// vacuous-truth reading is refused.
    PromoteWhen: PromotionTolerance list
    /// What this policy is permitted to drive an artifact into (Phase 644).
    /// `Approved` for auto-promotion; `Retired` for rejection AND for
    /// retiring a superseded incumbent.
    Grant: ModelTransitionAuthority
    /// The model line the policy promotes onto. `None` (the default) is the
    /// spec-hash rule: the incumbent is the most recently registered approved
    /// artifact of the same spec, and a promotion retires it. `Some line`
    /// governs only the artifacts registered as that line's candidates
    /// (`PromotionPolicy.LineAnnotation`): the incumbent is the line's current
    /// artifact, a promotion is a line promotion that retires nothing, a
    /// candidate of another spec than the incumbent's is queued, and a line
    /// with no current artifact is queued.
    Line: string option
    /// The person who declared the rules, recorded on every promotion the
    /// policy makes onto a line. A line policy that names nobody queues.
    DeclaredBy: string option
}

[<RequireQualifiedAccess>]
module PromotionPolicy =

    /// The annotation naming the model line an artifact is a candidate for.
    [<Literal>]
    let LineAnnotation = "modelLine.candidate"

    /// The line `artifact` is registered as a candidate for, if any.
    let candidateLine (artifact: ModelArtifact) : string option =
        Map.tryFind LineAnnotation artifact.Annotations

    /// The grant a policy that both promotes and supersedes needs:
    /// `Approved` (the promotion) plus `Retired` (the incumbent it
    /// displaces, and any artifact it rejects).
    let promotionGrant: ModelTransitionAuthority =
        ModelTransitionAuthority.ofTargets [
            ModelArtifactStatus.name ModelArtifactStatus.Approved
            ModelArtifactStatus.name ModelArtifactStatus.Retired
        ]

    /// A policy that judges and records but moves nothing — every field at
    /// its safest value: no floor, no promotion tolerances, no grant. Build
    /// a real policy from this so a field added later defaults safe.
    let create (policyId: string) : PromotionPolicy = {
        PolicyId = policyId
        Version = 1
        SpecHashes = []
        Source = PromotionMetricSource.Diagnostics
        RejectUnless = []
        PromoteWhen = []
        Grant = ModelTransitionAuthority.none
        Line = None
        DeclaredBy = None
    }

    /// Does this policy govern `artifact`? A line policy governs only its
    /// line's candidates, and a spec-hash policy only artifacts that are no
    /// line's candidate.
    let governs (artifact: ModelArtifact) (policy: PromotionPolicy) : bool =
        policy.Line = candidateLine artifact
        && (List.isEmpty policy.SpecHashes
            || List.contains artifact.CompositeKey.SpecHash policy.SpecHashes)

    /// Resolve the policy governing `artifact` from the declared set.
    ///
    /// **One rule per artifact.** A line's candidate is governed only by a
    /// policy of that line, so a candidate no line policy governs queues
    /// rather than falling through to the spec-hash rule, whose incumbent
    /// and supersession are another rule's. Among the policies that may
    /// govern, **specific beats general, then declaration order**: a policy
    /// naming the artifact's spec hash wins over one naming none; among
    /// equals the first declared wins. `None` — no policy at all — queues
    /// (the fail-safe default).
    let resolve (policies: PromotionPolicy list) (artifact: ModelArtifact) : PromotionPolicy option =
        let eligible = policies |> List.filter (governs artifact)

        match eligible |> List.tryFind (fun p -> not (List.isEmpty p.SpecHashes)) with
        | Some policy -> Some policy
        | None -> eligible |> List.tryHead

/// The verdict a policy reached for one artifact.
///
/// Three values, closed. `QueueForCuration` is not a failure case — it is
/// the ordinary outcome of a policy that declines to decide, and it is what
/// every uncertainty in the pipeline collapses to.
[<RequireQualifiedAccess>]
type PromotionPolicyVerdict =
    /// Within every declared promotion tolerance — promote without a human.
    | AutoPromote
    /// Held for human curation. The artifact stays where Phase 453's
    /// lifecycle already puts an unpromoted fit (`Fitted`); nothing moves.
    | QueueForCuration
    /// A declared floor was proven breached — the artifact is retired
    /// rather than left in a queue nobody will clear.
    | Reject

[<RequireQualifiedAccess>]
module PromotionPolicyVerdict =

    /// Stable label recorded on the decision + audit row. Round-trips
    /// through `parse`; do not rename without a wire-format bump.
    let name (verdict: PromotionPolicyVerdict) : string =
        match verdict with
        | PromotionPolicyVerdict.AutoPromote -> "AutoPromote"
        | PromotionPolicyVerdict.QueueForCuration -> "QueueForCuration"
        | PromotionPolicyVerdict.Reject -> "Reject"

    /// Inverse of `name`. `None` for an unknown tag.
    let parse (tag: string) : PromotionPolicyVerdict option =
        match tag with
        | "AutoPromote" -> Some PromotionPolicyVerdict.AutoPromote
        | "QueueForCuration" -> Some PromotionPolicyVerdict.QueueForCuration
        | "Reject" -> Some PromotionPolicyVerdict.Reject
        | _ -> None

    /// The lifecycle status this verdict drives the artifact into, when it
    /// drives one. `QueueForCuration` moves nothing — the artifact stays in
    /// the status the lifecycle already holds an uncurated fit in.
    let target (verdict: PromotionPolicyVerdict) : ModelArtifactStatus option =
        match verdict with
        | PromotionPolicyVerdict.AutoPromote -> Some ModelArtifactStatus.Approved
        | PromotionPolicyVerdict.Reject -> Some ModelArtifactStatus.Retired
        | PromotionPolicyVerdict.QueueForCuration -> None

/// One tolerance's evaluated evidence — the row an operator reads when
/// asking why a verdict was reached.
///
/// `Evaluable` and `Satisfied` are two fields rather than one tri-state
/// because they answer different questions and drive different outcomes:
/// unsatisfied-and-evaluable is a finding, unevaluable is an absence of
/// evidence, and collapsing them would make "we proved this is bad" and "we
/// could not tell" the same row.
type PromotionToleranceCheck = {
    Metric: string
    /// `MetricDirection.name` of the declared direction.
    Direction: string
    /// `PromotionComparator.label`.
    Comparator: string
    /// `PromotionComparator.bound` — the declared number.
    Bound: float
    /// The candidate's metric value. `None` when the metric was absent from
    /// the source map.
    Observed: float option
    /// The incumbent's value for the same metric. `None` when there is no
    /// incumbent, its metrics were unreadable, or the comparator does not
    /// use one.
    Incumbent: float option
    /// Could this tolerance be judged at all?
    Evaluable: bool
    /// Did it hold? Always `false` when `Evaluable` is `false` — an
    /// unjudged tolerance is never counted as met.
    Satisfied: bool
    /// Human-readable one-line detail (logs + operator surfaces).
    Detail: string
}

/// The stored record of one policy evaluation: the verdict, the policy that
/// reached it, the evidence it rested on, and what it moved.
///
/// **This is the durable half of the phase.** A verdict that promoted
/// something leaves an attributed transition row (Phase 644); a verdict that
/// queued leaves no transition at all, so without this record the queue
/// would be an operator's memory and the evidence would be gone the moment
/// the process exited.
type PromotionDecision = {
    /// Deterministic identity over `(scope, artifact)` — one decision record
    /// per artifact, versioned on re-evaluation, so the latest is the one
    /// that stands. See `PromotionDecision.id`.
    DecisionId: string
    /// Scope the decision was made under (GP 4).
    ScopeId: string
    /// Composite-key hash of the judged artifact (Phase 453, plan D5).
    ArtifactKeyHash: string
    /// The policy that judged. `""` when no policy governed the artifact —
    /// the fail-safe queue still records a decision, and pretending a policy
    /// id it does not have would be worse than an empty one.
    PolicyId: string
    /// The judging policy's declared version. `0` when no policy governed.
    PolicyVersion: int
    /// `PromotionMetricSource.label` of the source the metrics came from.
    MetricSource: string
    /// `PromotionPolicyVerdict.name`.
    Verdict: string
    /// Why — one line, always populated.
    Reason: string
    /// The currently-`Approved` artifact this candidate was judged against.
    /// `None` when nothing was approved for the same spec.
    IncumbentKeyHash: string option
    /// Per-tolerance evidence, in declared order: floor tolerances first,
    /// then promotion tolerances.
    Checks: PromotionToleranceCheck list
    /// Did the verdict's transition land? `false` for a queue (which drives
    /// none) and for a transition the seam refused.
    TransitionApplied: bool
    /// The seam's refusal, described. `""` when nothing was refused.
    TransitionRefusal: string
    /// The artifact this promotion superseded — recorded on the promotion
    /// itself, so "what did this displace" never needs reconstructing from
    /// two trails.
    SupersededKeyHash: string option
    /// Why a supersession did not complete. `""` when it did, or when there
    /// was nothing to supersede.
    SupersessionRefusal: string
    /// When the decision was recorded.
    DecidedAt: DateTimeOffset
    /// The model line the judging policy promotes onto; `None` for the
    /// spec-hash rule (and on every decision recorded before lines).
    Line: string option
    /// Who declared the judging policy's rules, where it says.
    DeclaredBy: string option
}

[<RequireQualifiedAccess>]
module PromotionDecision =

    /// Canonical, order-fixed identity string — one decision per
    /// `(scope, artifact)`. Stable; do not reorder.
    let canonical (scopeId: string) (artifactKeyHash: string) : string =
        sprintf "promotion|scope=%s|artifact=%s" scopeId artifactKeyHash

    /// Deterministic decision id — lowercase SHA-256 hex of `canonical`.
    let id (scopeId: string) (artifactKeyHash: string) : string =
        Sha256.hexOfUtf8 (canonical scopeId artifactKeyHash)

    /// The decision as the plane's one run envelope, in the scope the reader
    /// resolved — refused unless that scope is the shard it is stored under.
    /// Its id is `RunRecord.id PromotionDecision [decisionId]`; its result is
    /// the verdict.
    let toRunRecord (scope: ResolvedScope) (decision: PromotionDecision) : Result<RunRecord, string> =
        RunRecord.inScope scope decision.ScopeId
        |> Result.map (fun scope -> {
            Id = RunRecord.id RunKind.PromotionDecision [ decision.DecisionId ]
            Kind = RunKind.PromotionDecision
            Scope = scope
            Subject = decision.ArtifactKeyHash
            StartedAt = decision.DecidedAt.UtcDateTime
            Options = RunOptions.empty
            Provenance = RunProvenance.Computed
            Outcome = RunOutcome.Succeeded decision.Verdict
        })

    /// The per-metric deltas that justified a supersession: every check that
    /// had both an observed and an incumbent value, as
    /// `(metric, observed, incumbent, observed - incumbent)`.
    ///
    /// Derived rather than stored, because a stored delta is a third copy of
    /// two numbers already on the record and the only way for it to be wrong.
    let supersessionDeltas (decision: PromotionDecision) : (string * float * float * float) list =
        decision.Checks
        |> List.choose (fun check ->
            match check.Observed, check.Incumbent with
            | Some observed, Some incumbent -> Some(check.Metric, observed, incumbent, observed - incumbent)
            | _ -> None)

    /// One-line description of the deltas — the rationale a supersession's
    /// transition carries and an operator reads first.
    let describeDeltas (decision: PromotionDecision) : string =
        match supersessionDeltas decision with
        | [] -> "no comparable metric deltas"
        | deltas ->
            deltas
            |> List.map (fun (metric, observed, incumbent, delta) ->
                sprintf "%s %g vs %g (%+g)" metric observed incumbent delta)
            |> String.concat "; "

/// The pure judgment — the whole of this phase's decision logic.
[<RequireQualifiedAccess>]
module PromotionJudge =

    /// A metric value that is present and not NaN. NaN fails closed here
    /// exactly as it does in `MetricDirection.beats`: a comparison against
    /// NaN is false in both directions, so treating it as "present" would
    /// silently mark a tolerance unsatisfied when the honest answer is that
    /// it could not be judged.
    let private usable (metrics: Map<string, float>) (metric: string) : float option =
        match Map.tryFind metric metrics with
        | Some value when not (Double.IsNaN value) -> Some value
        | _ -> None

    /// Judge one tolerance against an observed map and an optional incumbent
    /// map. Pure and total.
    let check
        (observed: Map<string, float>)
        (incumbent: Map<string, float> option)
        (tolerance: PromotionTolerance)
        : PromotionToleranceCheck =
        let observedValue = usable observed tolerance.Metric

        let incumbentValue =
            if PromotionComparator.requiresIncumbent tolerance.Comparator then
                incumbent |> Option.bind (fun m -> usable m tolerance.Metric)
            else
                None

        let baseCheck = {
            Metric = tolerance.Metric
            Direction = MetricDirection.name tolerance.Direction
            Comparator = PromotionComparator.label tolerance.Comparator
            Bound = PromotionComparator.bound tolerance.Comparator
            Observed = observedValue
            Incumbent = incumbentValue
            Evaluable = false
            Satisfied = false
            Detail = ""
        }

        match observedValue with
        | None -> {
            baseCheck with
                Detail = sprintf "metric '%s' is absent or NaN in the observed metrics" tolerance.Metric
          }
        | Some value ->
            let needsIncumbent = PromotionComparator.requiresIncumbent tolerance.Comparator

            match needsIncumbent, incumbentValue with
            | true, None -> {
                baseCheck with
                    Detail =
                        sprintf
                            "comparator '%s' needs an incumbent value for metric '%s' and none is available"
                            (PromotionComparator.label tolerance.Comparator)
                            tolerance.Metric
              }
            | _ ->
                let satisfied =
                    match tolerance.Comparator with
                    | PromotionComparator.AtLeast threshold -> value >= threshold
                    | PromotionComparator.AtMost threshold -> value <= threshold
                    | PromotionComparator.ImprovesOnIncumbentBy margin ->
                        // Phase 456's comparison, reused verbatim so a
                        // policy and a champion-challenger verdict cannot
                        // disagree about the same two numbers.
                        MetricDirection.beats tolerance.Direction margin value (Option.get incumbentValue)
                    | PromotionComparator.NoWorseThanIncumbentBy allowed ->
                        let reference = Option.get incumbentValue

                        match tolerance.Direction with
                        | MetricDirection.HigherIsBetter -> value >= reference - allowed
                        | MetricDirection.LowerIsBetter -> value <= reference + allowed
                    | PromotionComparator.WithinFractionOfIncumbent fraction ->
                        let reference = Option.get incumbentValue
                        abs (value - reference) <= abs reference * fraction

                {
                    baseCheck with
                        Evaluable = true
                        Satisfied = satisfied
                        Detail =
                            sprintf
                                "%s = %g, %s %g%s — %s"
                                tolerance.Metric
                                value
                                (PromotionComparator.label tolerance.Comparator)
                                (PromotionComparator.bound tolerance.Comparator)
                                (match incumbentValue with
                                 | Some reference -> sprintf " (incumbent %g)" reference
                                 | None -> "")
                                (if satisfied then "satisfied" else "not satisfied")
                }

    /// Judge a whole policy. **Pure and total over its inputs** — no store,
    /// no clock, nothing ambient.
    ///
    /// The order is load-bearing and mirrors the seam's:
    ///
    ///   1. *A proven floor breach rejects.* Only an **evaluable and
    ///      unsatisfied** floor tolerance counts — a floor that could not be
    ///      judged never rejects, because `Reject` retires an artifact and
    ///      `Retired` is terminal. Proving something is bad and failing to
    ///      measure it are not the same finding.
    ///   2. *Any unevaluable tolerance queues.* Missing evidence is the
    ///      human's business, in either list.
    ///   3. *A non-empty, fully-satisfied `PromoteWhen` promotes.* Empty
    ///      never promotes — see the file header.
    ///   4. *Everything else queues.*
    let judge
        (policy: PromotionPolicy)
        (observed: Map<string, float>)
        (incumbent: Map<string, float> option)
        : PromotionPolicyVerdict * PromotionToleranceCheck list * string =
        let floorChecks = policy.RejectUnless |> List.map (check observed incumbent)
        let promoteChecks = policy.PromoteWhen |> List.map (check observed incumbent)
        let allChecks = floorChecks @ promoteChecks

        let breached = floorChecks |> List.filter (fun c -> c.Evaluable && not c.Satisfied)

        let unevaluable = allChecks |> List.filter (fun c -> not c.Evaluable)

        if not (List.isEmpty breached) then
            let reason =
                breached
                |> List.map _.Detail
                |> String.concat "; "
                |> sprintf "declared floor breached: %s"

            PromotionPolicyVerdict.Reject, allChecks, reason
        elif not (List.isEmpty unevaluable) then
            let reason =
                unevaluable
                |> List.map _.Detail
                |> String.concat "; "
                |> sprintf "queued — a declared tolerance could not be evaluated: %s"

            PromotionPolicyVerdict.QueueForCuration, allChecks, reason
        elif List.isEmpty policy.PromoteWhen then
            PromotionPolicyVerdict.QueueForCuration,
            allChecks,
            sprintf "queued — policy '%s' declares no promotion tolerances" policy.PolicyId
        elif promoteChecks |> List.forall _.Satisfied then
            let reason =
                promoteChecks
                |> List.map _.Detail
                |> String.concat "; "
                |> sprintf "within every declared tolerance: %s"

            PromotionPolicyVerdict.AutoPromote, allChecks, reason
        else
            let reason =
                promoteChecks
                |> List.filter (fun c -> not c.Satisfied)
                |> List.map _.Detail
                |> String.concat "; "
                |> sprintf "queued — outside declared tolerance: %s"

            PromotionPolicyVerdict.QueueForCuration, allChecks, reason

/// Typed failure of the evaluation *envelope*.
///
/// Deliberately short. Everything that could plausibly be "we could not
/// decide" is a queued decision rather than an error, per the phase's
/// fail-safe rule; these three are the cases where there is no decision to
/// record at all.
[<RequireQualifiedAccess>]
type PromotionPolicyError =
    /// No artifact with that composite-key hash exists in the scope — there
    /// is nothing to judge.
    | ArtifactNotFound
    /// The subject artifact could not be read for a non-`NotFound` reason.
    | RegistryFailure of reason: string
    /// Persisting the decision failed. The verdict is not returned, because
    /// a verdict nobody can read later is not a governed decision.
    | StorageFailure of reason: string

[<RequireQualifiedAccess>]
module PromotionPolicyError =

    /// Human-readable one-line description for logs + job-result messages.
    let describe (error: PromotionPolicyError) : string =
        match error with
        | PromotionPolicyError.ArtifactNotFound -> "model artifact not found"
        | PromotionPolicyError.RegistryFailure reason -> sprintf "model registry read failed: %s" reason
        | PromotionPolicyError.StorageFailure reason -> sprintf "promotion decision storage failure: %s" reason

/// One entry of the curation queue: the artifact awaiting a human, beside
/// the decision that put it there.
type PromotionQueueEntry = {
    Artifact: ModelArtifact
    Decision: PromotionDecision
}

/// The substrate the evaluator runs over.
///
/// `Evaluations` is optional because a policy sourcing `Diagnostics` needs
/// no evaluation runner at all, and requiring one would make the cheapest
/// useful policy the most expensive to compose (GP 13). A policy that
/// declares `LatestEvaluation` without one queues, with the reason saying so.
type PromotionPolicyDeps = {
    Registry: IModelRegistry
    /// Phase 456 runner — the source of holdout metrics. `None` when the
    /// deployment composes none.
    Evaluations: IModelEvaluationRunner option
    /// Where decision records live (the `BlobModelRegistry` idiom — no new
    /// storage concept).
    DataObjects: IDataObjectStore
    Audit: IAuditLog
    /// Supplied rather than read from the clock, so a test can assert a
    /// recorded instant without freezing one globally (GP 12 rule 6).
    Now: unit -> DateTimeOffset
    /// The model lines a line policy promotes onto. `None` when the
    /// deployment composes none; a line policy then queues.
    Lines: IModelLineStore option
}

/// Storage plumbing for decision records: one `SidecarStore` over
/// `IDataObjectStore`, indexed by the artifact a decision is about.
module private ModelPromotionStorage =

    [<Literal>]
    let DecisionDataType = "toolup.modelpromotiondecision"

    [<Literal>]
    let ArtifactKey = "promotion.artifact"

    [<Literal>]
    let VerdictKey = "promotion.verdict"

    [<Literal>]
    let PolicyKey = "promotion.policy"

    let mapDataObjectError (e: DataObjectError) : PromotionPolicyError =
        match e with
        | DataObjectError.NotFound -> PromotionPolicyError.StorageFailure "decision record not found"
        | DataObjectError.VersionNotFound v -> PromotionPolicyError.StorageFailure $"record version {v} not found"
        | DataObjectError.DeleteForbidden -> PromotionPolicyError.StorageFailure "record delete forbidden"
        | DataObjectError.PolicyMismatch _ -> PromotionPolicyError.StorageFailure "record versioning policy mismatch"
        | DataObjectError.StorageFailure m -> PromotionPolicyError.StorageFailure m

    /// The decision records. `Versioned` — a re-evaluation of the same
    /// artifact appends a fresh version under the same deterministic id, and
    /// reads return the latest, so the queue reflects the standing verdict
    /// rather than every verdict ever reached. A decision nobody can read is
    /// skipped by every multi-record read rather than blocking a queue read.
    let decisions (dataObjects: IDataObjectStore) =
        SidecarStore<PromotionDecision>(
            dataObjects,
            SidecarStore.json<PromotionDecision> DecisionDataType Versioned [ ArtifactKey ]
        )

    /// Persist a decision.
    let save
        (store: SidecarStore<PromotionDecision>)
        (decision: PromotionDecision)
        : Async<Result<unit, PromotionPolicyError>> =
        async {
            let metadata =
                Map [
                    ArtifactKey, decision.ArtifactKeyHash
                    VerdictKey, decision.Verdict
                    PolicyKey, decision.PolicyId
                ]

            match!
                store.Save(
                    decision.ScopeId,
                    decision.DecisionId,
                    SidecarStore.encode decision,
                    decision.PolicyId,
                    metadata
                )
            with
            | Ok _ -> return Ok()
            | Error e -> return Error(mapDataObjectError e)
        }

/// The policy evaluator: judge a newly registered artifact against the
/// declared policies and execute the verdict through the Phase 644 seam.
///
/// **Composed explicitly or not at all (GP 13).** Nothing in forge calls
/// this; a deployment wires it to whatever its "a new artifact exists"
/// moment is — the Phase 599 batch-item registration, a Phase 601
/// re-vintage-triggered refit, or the job handler below. A deployment that
/// never constructs it is byte-for-byte unchanged (GP 11), and Phase 453
/// transitions stay exactly as they were.
type ModelPromotionPolicyEvaluator(policies: PromotionPolicy list, deps: PromotionPolicyDeps) =

    let decisionStore = ModelPromotionStorage.decisions deps.DataObjects

    let transitionDeps: ModelTransitionDeps = {
        Registry = deps.Registry
        Audit = deps.Audit
        Now = deps.Now
    }

    let lineDeps (lines: IModelLineStore) : ModelLineDeps = {
        Registry = deps.Registry
        Lines = lines
        Audit = deps.Audit
        Now = deps.Now
    }

    /// The metrics a policy judges, for one artifact, from the artifact's
    /// own record or its evaluation track record. `Error` is a reason string
    /// that becomes a queued decision — never a promotion.
    let metricsFor
        (policy: PromotionPolicy)
        (scopeId: string)
        (artifact: ModelArtifact)
        : Async<Result<Map<string, float>, string>> =
        async {
            match policy.Source with
            | PromotionMetricSource.Diagnostics -> return Ok artifact.Diagnostics
            | PromotionMetricSource.LatestEvaluation ->
                match deps.Evaluations with
                | None -> return Error "policy sources 'latest-evaluation' and no IModelEvaluationRunner is composed"
                | Some runner ->
                    let! runs = runner.GetTrackRecord(scopeId, artifact.CompositeKey.Hash)

                    match runs with
                    | [] -> return Error "no stored evaluation run for this artifact"
                    | _ -> return Ok (runs |> List.maxBy _.EvaluatedAt).Metrics
            | PromotionMetricSource.ShadowComparison ->
                return Error "a shadow comparison is read with the incumbent it compared against"
        }

    /// The observed metrics and the incumbent's, for one artifact judged
    /// against `incumbent`.
    let evidenceFor
        (policy: PromotionPolicy)
        (scopeId: string)
        (artifact: ModelArtifact)
        (incumbent: ModelArtifact option)
        : Async<Result<Map<string, float> * Map<string, float> option, string>> =
        async {
            match policy.Source with
            | PromotionMetricSource.ShadowComparison ->
                match! ShadowComparisons.latestFor deps.DataObjects scopeId artifact.CompositeKey.Hash with
                | None -> return Error "no stored shadow comparison for this artifact"
                | Some comparison ->
                    match incumbent with
                    | Some champion when champion.CompositeKey.Hash <> comparison.IncumbentKeyHash ->
                        return
                            Error(
                                sprintf
                                    "the stored shadow comparison is against %s, not the incumbent %s"
                                    comparison.IncumbentKeyHash
                                    champion.CompositeKey.Hash
                            )
                    | Some _ -> return Ok(ShadowComparison.observed comparison, Some comparison.Incumbent)
                    | None -> return Ok(ShadowComparison.observed comparison, None)
            | PromotionMetricSource.Diagnostics
            | PromotionMetricSource.LatestEvaluation ->
                match! metricsFor policy scopeId artifact with
                | Error reason -> return Error reason
                | Ok observed ->
                    let! incumbentMetrics = async {
                        match incumbent with
                        | None -> return None
                        | Some champion ->
                            match! metricsFor policy scopeId champion with
                            | Ok metrics -> return Some metrics
                            | Error _ -> return None
                    }

                    return Ok(observed, incumbentMetrics)
        }

    /// The incumbent a policy judges `artifact` against.
    ///
    /// **The spec-hash rule** (a policy with no line): the currently-`Approved`
    /// artifact fit from the same opaque spec — Phase 453's "all vintages of
    /// one modelling decision" — most recently registered first, tie-broken
    /// by ordinal composite-key hash, so two clones resolve the same
    /// incumbent from the same store. **The line rule** (a policy with a
    /// line): the artifact the line names now. A line with no current
    /// artifact has no incumbent.
    let incumbentFor
        (policy: PromotionPolicy)
        (scopeId: string)
        (artifact: ModelArtifact)
        : Async<Result<ModelArtifact option, string>> =
        async {
            match policy.Line with
            | None ->
                let! sameSpec = deps.Registry.QueryBySpecHash(scopeId, artifact.CompositeKey.SpecHash)

                return
                    sameSpec
                    |> List.filter (fun a ->
                        a.Status = ModelArtifactStatus.Approved
                        && a.CompositeKey.Hash <> artifact.CompositeKey.Hash)
                    |> List.sortWith (fun a b ->
                        match compare b.RegisteredAt a.RegisteredAt with
                        | 0 -> String.CompareOrdinal(a.CompositeKey.Hash, b.CompositeKey.Hash)
                        | ordering -> ordering)
                    |> List.tryHead
                    |> Ok
            | Some line ->
                match deps.Lines with
                | None ->
                    return
                        Error(
                            sprintf
                                "policy '%s' promotes onto line '%s' and no IModelLineStore is composed"
                                policy.PolicyId
                                line
                        )
                | Some lines ->
                    match! ModelLines.resolve (lineDeps lines) scopeId line (deps.Now()) with
                    | Ok(ModelLineResolution.Resolved(_, _, key, _)) ->
                        match! deps.Registry.Get(scopeId, key) with
                        | Ok current -> return Ok(Some current)
                        | Error e ->
                            return
                                Error(
                                    sprintf
                                        "line '%s' names %s, which could not be read: %s"
                                        line
                                        key
                                        (ModelRegistryError.describe e)
                                )
                    | Ok(ModelLineResolution.NoCurrentArtifact _)
                    | Error(ModelLineRefusal.UnknownLine _) -> return Ok None
                    | Error refusal -> return Error(ModelLineRefusal.describe refusal)
        }

    /// Why a line policy may not decide about `artifact` at all, if it may
    /// not: the first promotion onto a line, a candidate of another spec,
    /// and a rule nobody is named as declaring are each a person's call.
    let lineObjection
        (policy: PromotionPolicy)
        (artifact: ModelArtifact)
        (incumbent: ModelArtifact option)
        : string option =
        let declaredBy =
            policy.DeclaredBy |> Option.filter (String.IsNullOrWhiteSpace >> not)

        match policy.Line, incumbent, declaredBy with
        | None, _, _ -> None
        | Some line, None, _ ->
            Some(sprintf "line '%s' has no current artifact, and the first promotion onto a line is a person's" line)
        | Some line, _, None ->
            Some(sprintf "policy '%s' promotes onto line '%s' and names nobody who declared it" policy.PolicyId line)
        | Some line, Some current, Some _ when current.CompositeKey.SpecHash <> artifact.CompositeKey.SpecHash ->
            Some(
                sprintf
                    "the candidate's spec %s is not the spec %s of line '%s''s current artifact, and a re-specification is promoted by a person"
                    artifact.CompositeKey.SpecHash
                    current.CompositeKey.SpecHash
                    line
            )
        | Some _, Some _, Some _ -> None

    /// Drive one transition through the Phase 644 seam as the policy.
    let transition
        (scopeId: string)
        (policy: PromotionPolicy)
        (keyHash: string)
        (target: ModelArtifactStatus)
        (rationale: string)
        : Async<Result<ModelTransitionRecord, ModelTransitionRefusal>> =
        ModelTransition.invoke transitionDeps scopeId policy.Grant {
            ArtifactKey = keyHash
            Target = target
            Author = ModelTransitionAuthor.PolicyVerdict policy.PolicyId
            Rationale = Some rationale
        }

    /// The decision a queue produces — and, with its verdict replaced, every
    /// other decision. A resolution failure is always a queue, never a
    /// promotion, and always recorded.
    let queuedDecision
        (scopeId: string)
        (artifactKeyHash: string)
        (policy: PromotionPolicy option)
        (incumbent: string option)
        (checks: PromotionToleranceCheck list)
        (reason: string)
        : PromotionDecision =
        {
            DecisionId = PromotionDecision.id scopeId artifactKeyHash
            ScopeId = scopeId
            ArtifactKeyHash = artifactKeyHash
            PolicyId = policy |> Option.map _.PolicyId |> Option.defaultValue ""
            PolicyVersion = policy |> Option.map _.Version |> Option.defaultValue 0
            MetricSource =
                policy
                |> Option.map (fun p -> PromotionMetricSource.label p.Source)
                |> Option.defaultValue ""
            Verdict = PromotionPolicyVerdict.name PromotionPolicyVerdict.QueueForCuration
            Reason = reason
            IncumbentKeyHash = incumbent
            Checks = checks
            TransitionApplied = false
            TransitionRefusal = ""
            SupersededKeyHash = None
            SupersessionRefusal = ""
            DecidedAt = deps.Now()
            Line = policy |> Option.bind _.Line
            DeclaredBy = policy |> Option.bind _.DeclaredBy
        }

    /// Persist the decision and emit its audit row, then hand it back.
    ///
    /// The audit row is the **subscription surface** (GP 6): a consumer that
    /// wants to react to promotions attaches an `IAuditSink`, exactly as it
    /// would for any other platform event. No new pub/sub is invented for
    /// this, because one would be a second thing to configure, secure and
    /// replicate for a stream the audit substrate already carries.
    let recordDecision (decision: PromotionDecision) : Async<Result<PromotionDecision, PromotionPolicyError>> = async {
        match! ModelPromotionStorage.save decisionStore decision with
        | Error e -> return Error e
        | Ok() ->
            do!
                deps.Audit.Record(
                    AuditScope.shard decision.ScopeId,
                    AuditSubject.system "ModelPromotion",
                    ModelPromotionPolicyEvaluated {
                        CompositeKeyHash = decision.ArtifactKeyHash
                        PolicyId = decision.PolicyId
                        PolicyVersion = decision.PolicyVersion
                        MetricSource = decision.MetricSource
                        Verdict = decision.Verdict
                        Reason = decision.Reason
                        IncumbentKeyHash = decision.IncumbentKeyHash |> Option.defaultValue ""
                        ToleranceCount = List.length decision.Checks
                        TransitionApplied = decision.TransitionApplied
                        ScopeId = decision.ScopeId
                    }
                )
                |> AuditRow.orRefuse

            match decision.SupersededKeyHash with
            | Some superseded when decision.TransitionApplied ->
                do!
                    deps.Audit.Record(
                        AuditScope.shard decision.ScopeId,
                        AuditSubject.system "ModelPromotion",
                        ModelArtifactSuperseded {
                            SupersedingKeyHash = decision.ArtifactKeyHash
                            SupersededKeyHash = superseded
                            PolicyId = decision.PolicyId
                            MetricCount = List.length (PromotionDecision.supersessionDeltas decision)
                            // A line promotion displaces without retiring.
                            Retired = decision.Line.IsNone && decision.SupersessionRefusal = ""
                            ScopeId = decision.ScopeId
                        }
                    )
                    |> AuditRow.orRefuse
            | _ -> ()

            return Ok decision
    }

    /// Promote an approved candidate onto the policy's line, as the policy.
    /// The entry's reason names the rule, its version and who declared it.
    let promoteOntoLine
        (scopeId: string)
        (policy: PromotionPolicy)
        (line: string)
        (lines: IModelLineStore)
        (artifact: ModelArtifact)
        (reason: string)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        ModelLines.promote (lineDeps lines) scopeId policy.Grant {
            Line = line
            ArtifactKey = artifact.CompositeKey.Hash
            Author = ModelTransitionAuthor.PolicyVerdict policy.PolicyId
            Reason =
                Some(
                    sprintf
                        "policy '%s' v%d, declared by %s: %s"
                        policy.PolicyId
                        policy.Version
                        (policy.DeclaredBy |> Option.defaultValue "")
                        reason
                )
        }

    /// Evaluate the declared policies against one artifact and execute the
    /// verdict — the "a new artifact exists, decide what happens to it"
    /// entry point.
    ///
    /// Called on registration or refit completion by whatever produced the
    /// artifact. Idempotent in the sense that matters: the decision id is
    /// deterministic per artifact, so a re-evaluation appends a version
    /// rather than accumulating rows, and a verdict whose transition already
    /// landed is refused by the lifecycle graph rather than applied twice.
    member _.Evaluate
        (scopeId: string, artifactKeyHash: string)
        : Async<Result<PromotionDecision, PromotionPolicyError>> =
        async {
            match! deps.Registry.Get(scopeId, artifactKeyHash) with
            | Error ModelRegistryError.NotFound -> return Error PromotionPolicyError.ArtifactNotFound
            | Error e -> return Error(PromotionPolicyError.RegistryFailure(ModelRegistryError.describe e))
            | Ok artifact ->
                match PromotionPolicy.resolve policies artifact with
                | None ->
                    // Fail-safe default: nothing declared, so nothing is
                    // promoted. The decision is still recorded, because "no
                    // policy governed this" is an answer an operator needs and
                    // an absent record is not one.
                    let reason =
                        match PromotionPolicy.candidateLine artifact with
                        | Some line -> sprintf "queued — no promotion policy is declared for line '%s'" line
                        | None -> "queued — no promotion policy is declared for this artifact"

                    return! recordDecision (queuedDecision scopeId artifactKeyHash None None [] reason)
                | Some policy ->
                    // Every resolution step is inside the guard: a metric source
                    // that raises is a policy evaluation error, and a policy
                    // evaluation error queues (it must never promote).
                    let! resolved = async {
                        try
                            match! incumbentFor policy scopeId artifact with
                            | Error reason -> return Error(reason, None)
                            | Ok incumbent ->
                                match lineObjection policy artifact incumbent with
                                | Some objection -> return Error(objection, incumbent)
                                | None ->
                                    match! evidenceFor policy scopeId artifact incumbent with
                                    | Error reason -> return Error(reason, incumbent)
                                    | Ok(observed, incumbentMetrics) -> return Ok(observed, incumbent, incumbentMetrics)
                        with ex ->
                            return Error(sprintf "policy evaluation failed: %s" ex.Message, None)
                    }

                    match resolved with
                    | Error(reason, incumbent) ->
                        return!
                            recordDecision (
                                queuedDecision
                                    scopeId
                                    artifactKeyHash
                                    (Some policy)
                                    (incumbent |> Option.map (fun a -> a.CompositeKey.Hash))
                                    []
                                    (sprintf "queued — %s" reason)
                            )
                    | Ok(observed, incumbent, incumbentMetrics) ->
                        let incumbentKey = incumbent |> Option.map (fun a -> a.CompositeKey.Hash)
                        let verdict, checks, reason = PromotionJudge.judge policy observed incumbentMetrics

                        let decision = {
                            queuedDecision scopeId artifactKeyHash (Some policy) incumbentKey checks reason with
                                Verdict = PromotionPolicyVerdict.name verdict
                        }

                        match PromotionPolicyVerdict.target verdict with
                        | None ->
                            // A queue moves nothing. The artifact stays in the
                            // status Phase 453's lifecycle already holds an
                            // uncurated fit in, which is what makes the queue a
                            // registry query rather than a new status.
                            return! recordDecision decision
                        | Some target ->
                            match! transition scopeId policy artifact.CompositeKey.Hash target reason with
                            | Error refusal ->
                                return!
                                    recordDecision {
                                        decision with
                                            TransitionRefusal = ModelTransitionRefusal.describe refusal
                                    }
                            | Ok _ ->
                                let applied = {
                                    decision with
                                        TransitionApplied = true
                                }

                                match verdict, policy.Line, deps.Lines, incumbent with
                                | PromotionPolicyVerdict.AutoPromote, Some line, Some lines, _ ->
                                    // A line promotion retires nothing: the
                                    // displaced artifact stays approved, so a
                                    // rollback is a promotion of it.
                                    match! promoteOntoLine scopeId policy line lines artifact reason with
                                    | Ok _ ->
                                        return!
                                            recordDecision {
                                                applied with
                                                    SupersededKeyHash = incumbentKey
                                            }
                                    | Error refusal ->
                                        return!
                                            recordDecision {
                                                decision with
                                                    TransitionRefusal =
                                                        sprintf
                                                            "approved, and the promotion onto line '%s' was refused: %s"
                                                            line
                                                            (ModelLineRefusal.describe refusal)
                                            }
                                | PromotionPolicyVerdict.AutoPromote, None, _, Some champion ->
                                    // Supersession is explicit, always. The
                                    // promotion happens first: if retiring the
                                    // incumbent then fails, the deployment has
                                    // two approved artifacts and a record
                                    // saying so, which an operator can fix —
                                    // whereas retiring first and failing to
                                    // promote would leave a consumer resolving
                                    // nothing at all.
                                    let rationale =
                                        sprintf
                                            "superseded by %s under policy '%s': %s"
                                            artifact.CompositeKey.Hash
                                            policy.PolicyId
                                            (PromotionDecision.describeDeltas applied)

                                    match!
                                        transition
                                            scopeId
                                            policy
                                            champion.CompositeKey.Hash
                                            ModelArtifactStatus.Retired
                                            rationale
                                    with
                                    | Ok _ ->
                                        return!
                                            recordDecision {
                                                applied with
                                                    SupersededKeyHash = Some champion.CompositeKey.Hash
                                            }
                                    | Error refusal ->
                                        return!
                                            recordDecision {
                                                applied with
                                                    SupersededKeyHash = Some champion.CompositeKey.Hash
                                                    SupersessionRefusal = ModelTransitionRefusal.describe refusal
                                            }
                                | _ -> return! recordDecision applied
        }

    /// The standing decision for one artifact, when it has been judged.
    member _.GetDecision(scopeId: string, artifactKeyHash: string) : Async<PromotionDecision option> = async {
        let! decisions = decisionStore.QueryBy(scopeId, ModelPromotionStorage.ArtifactKey, artifactKeyHash)

        return decisions |> List.sortByDescending _.DecidedAt |> List.tryHead
    }

    /// The curation queue: artifacts a policy declined to promote and that
    /// no human has moved since.
    ///
    /// **A registry query, narrowed by the standing decision.** The status
    /// half is `QueryByStatus(scope, Fitted)` — Phase 453 already models
    /// "registered, not yet promoted" as `Fitted`, so an artifact awaiting
    /// curation is one the lifecycle already holds there. Ordered by
    /// decision time, oldest first, so a queue is worked in the order it
    /// formed.
    member _.ListQueuedForCuration(scopeId: string) : Async<PromotionQueueEntry list> = async {
        let queuedLabel =
            PromotionPolicyVerdict.name PromotionPolicyVerdict.QueueForCuration

        let! decisions =
            decisionStore.Where(
                scopeId,
                (fun sidecar -> Map.tryFind ModelPromotionStorage.VerdictKey sidecar = Some queuedLabel)
            )

        let! pending = deps.Registry.QueryByStatus(scopeId, ModelArtifactStatus.Fitted)

        let byKey =
            decisions
            |> List.filter (fun d -> d.Verdict = queuedLabel)
            |> List.groupBy _.ArtifactKeyHash
            |> List.map (fun (key, group) -> key, group |> List.maxBy _.DecidedAt)
            |> Map.ofList

        return
            pending
            |> List.choose (fun artifact ->
                Map.tryFind artifact.CompositeKey.Hash byKey
                |> Option.map (fun decision -> {
                    Artifact = artifact
                    Decision = decision
                }))
            |> List.sortBy _.Decision.DecidedAt
    }

[<RequireQualifiedAccess>]
module ModelPromotionPolicyEvaluator =

    /// Construct the evaluator over the declared policies. Nothing is
    /// registered by default — a deployment composes this explicitly, like
    /// every other member of this family (GP 13).
    let create (policies: PromotionPolicy list) (deps: PromotionPolicyDeps) : ModelPromotionPolicyEvaluator =
        ModelPromotionPolicyEvaluator(policies, deps)

// ─── Phase 651 — the policy as a registration observer ──────────────────
//
// The evaluator above answers "a new artifact exists, decide what happens
// to it", and until Phase 651 the *first half of that sentence* was the
// consumer's job to notice. This binding closes it: composing promotion
// policies over a registry means every successful, non-replay registration
// is evaluated and its verdict executed, with no per-deployment glue.

/// Phase 651 — the promotion evaluator, as an observer of registration.
///
/// **What "fails" here, and what does not.** Every uncertainty INSIDE a
/// judgment — an unevaluable tolerance, an absent incumbent, a metric
/// source that raised, no declared policy at all — is already a recorded
/// `QueueForCuration` decision rather than an error (Phase 645's fail-safe
/// rule), so it never reaches this observer as a failure and the artifact
/// is left exactly where the lifecycle holds an uncurated fit. What DOES
/// raise is the envelope failing outright: no artifact, an unreadable
/// registry, or a decision that could not be persisted — cases where there
/// is no decision recorded anywhere. Raising surfaces those on the
/// isolation audit row instead of dropping them, and the registration still
/// stands.
type ModelPromotionPolicyObserver(evaluator: ModelPromotionPolicyEvaluator) =
    /// Stable observer name, recorded on the isolation audit row. Reserved
    /// `_platform.` prefix, like every other platform-owned registration.
    static member ObserverName = "_platform.modelpromotion.observer"

    interface IModelRegistrationObserver with
        member _.Name = ModelPromotionPolicyObserver.ObserverName

        member _.OnRegistered(scopeId: string, artifact: ModelArtifact) : Async<unit> = async {
            match! evaluator.Evaluate(scopeId, artifact.CompositeKey.Hash) with
            | Ok _ -> ()
            | Error error -> return failwith (PromotionPolicyError.describe error)
        }

[<RequireQualifiedAccess>]
module ModelPromotionPolicyObserver =

    /// The evaluator as an observer, for a deployment assembling its own
    /// observer list.
    let create (evaluator: ModelPromotionPolicyEvaluator) : IModelRegistrationObserver =
        ModelPromotionPolicyObserver(evaluator) :> IModelRegistrationObserver

    /// Phase 651 — compose declared promotion policies over a registry in
    /// one call: register → evaluate → verdict-as-transition, end to end.
    ///
    /// Returns the registry a deployment should hand out **and** the
    /// evaluator, because the evaluator is also the read surface — a
    /// curation queue is `ListQueuedForCuration`, and a deployment that got
    /// back only a registry would have to construct a second evaluator over
    /// the same policies to ask.
    ///
    /// `deps.Registry` is the registry BENEATH the decoration and stays
    /// that way: the evaluator reads and transitions, never registers, so
    /// pointing it at the decorated registry would buy nothing and would
    /// put a decorator in the path of every read the judgment makes.
    ///
    /// Declaring no policies is still a legitimate composition — every
    /// artifact is recorded as queued, which is the fail-safe answer and an
    /// honest one. A deployment that wants NO observation composes nothing
    /// and calls `BlobModelRegistry.create` as before (GP 11).
    let compose
        (policies: PromotionPolicy list)
        (deps: PromotionPolicyDeps)
        (logger: ILogger)
        : IModelRegistry * ModelPromotionPolicyEvaluator =
        let evaluator = ModelPromotionPolicyEvaluator.create policies deps

        let observed =
            ModelRegistrationObservers.decorate
                { Audit = deps.Audit; Logger = logger }
                [ create evaluator ]
                deps.Registry

        observed, evaluator

/// The persisted payload of a `_platform.modelpromotion.evaluate` job — the
/// schedulable form of "a new artifact exists, apply the policy".
///
/// The artifact is referenced by composite-key hash, never by value, so a
/// queued evaluation always judges the artifact's *current* record (the
/// `EvaluationRequest` idiom).
type PromotionEvaluationRequest = {
    ScopeId: string
    ArtifactKeyHash: string
}

/// The promotion-evaluation job, bound to `_platform.modelpromotion.evaluate`:
/// fuses the evaluator onto `IJobScheduler` so a refit pipeline can enqueue
/// "decide about this artifact" rather than call it inline. Consumer-wired,
/// like the scoring and batch-item jobs.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ModelPromotionJobHandler =

    /// The scheduler handler name a promotion-evaluation job is enqueued
    /// against.
    [<Literal>]
    let HandlerName = "_platform.modelpromotion.evaluate"

    /// A policy-evaluation failure as the scheduler acts on it. A missing
    /// artifact will not appear on retry; a registry or storage fault may
    /// clear.
    let failureOf (error: PromotionPolicyError) : RunFailure =
        match error with
        | PromotionPolicyError.ArtifactNotFound -> RunFailure.Terminal(PromotionPolicyError.describe error)
        | PromotionPolicyError.RegistryFailure _
        | PromotionPolicyError.StorageFailure _ -> RunFailure.Retryable(PromotionPolicyError.describe error)

    /// The promotion-evaluation job.
    let job (evaluator: ModelPromotionPolicyEvaluator) (logger: ILogger) : RunJob<PromotionEvaluationRequest> =
        RunJob.ofPayload HandlerName (fun _ request -> async {
            match! evaluator.Evaluate(request.ScopeId, request.ArtifactKeyHash) with
            | Ok decision ->
                logger.Info
                    $"promotion policy '{decision.PolicyId}' judged {decision.ArtifactKeyHash}: {decision.Verdict}"

                return Ok()
            | Error error -> return Error(failureOf error)
        })

    /// Construct the handler. Consumer-wired — nothing in forge registers it.
    let create (evaluator: ModelPromotionPolicyEvaluator) (logger: ILogger) : IJobHandler =
        RunJob.handler logger (job evaluator logger)