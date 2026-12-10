// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── ReactiveDataChange — react to data arrival ───────────────────────
//
// `RecomputeJobHandler.reactToDataChange` had no caller of its own:
// nothing in a composed deployment told the fact tier
// that a data-object version had landed, so "reactive" recomputation was
// only ever schedule-driven. This file is the seam that closes it.
//
// **The seam is `IDataObjectStore`, and specifically its version-producing
// methods (`Save` / `Recover`).** That is where a data-object version
// *arrives* — the one event the invalidation walk is defined against. The
// two nearby candidates were considered and rejected:
//
//   * `ILineageStore.Record` fires when a *link* is written, and the link
//     names the object that was **produced** (`ToObjectId`) plus the
//     inputs it consumed. A brand-new object is cited by no fact yet, so
//     seeding the walk from a link invalidates nothing; seeding from its
//     `FromObjectId` would invalidate every fact citing an input that did
//     not change. Lineage is still walked — `invalidationSet` unions the
//     changed object's descendants — but it is the *derivation* of the
//     invalidation set, not its trigger.
//   * An `IEventStore` decorator (the `HookedEventStore` idiom) sits one
//     level below and would have to reconstruct "which object version is
//     this" from event payloads, re-deriving what `Save` already returns
//     typed.
//
// **The seed — and why it includes the object's PRIOR versions.** A fact
// cites its inputs by identity, and `Fact.compute` folds those identities
// (not the value) into the content address. So a `Computed` fact citing
// version v1 is invalidated by v2's arrival *because it cites v1*, and the
// recompute that follows produces a new head only by citing v2. The seed
// is therefore the whole identity set the arriving version supersedes or
// introduces: the stable `ObjectId` (the identity `ILineageStore` nodes
// carry), plus the `ContentHash` of **every** version of that object —
// the new one and the earlier ones the facts in the base actually name.
// Seeding only the new version's identities would invalidate nothing,
// because no fact can yet cite a version that has only just landed.
// `invalidationSet` then unions each seed's lineage descendants, so a fact
// computed from an object *derived from* the changed one is invalidated
// too.
//
// **Zero cost when unused (GP 13).** The decorator is registered only by
// a deployment that composes the fact tier, and it self-gates *before* the
// version read: unless a composed `Grounding.IMetricRegistry` declares at
// least one non-`Manual` `RecomputePolicy` *and* an `IJobScheduler` is
// present, a save costs one boolean test over an immutable singleton and
// touches no store. A deployment that declares no recompute policy
// therefore behaves — and pays — exactly as if this decorator were absent; the
// declaration IS the opt-in.
//
// **Never breaks a write.** The reaction runs after the inner store has
// committed and its outcome never changes the `Save` result: a throw is
// caught and logged at `Warn`. A fact base that failed to react is stale,
// which is recoverable; a data write that failed because the fact tier
// threw is not.
//
// **Awaited, not fire-and-forget.** The reaction is part of the same
// `Async` as the save. Firing it detached would make "the data landed" and
// "the facts reacted" unordered, which is untestable through a compose
// root and unobservable in production — the exact shape that lets a wiring
// gap sit unnoticed. The cost is bounded by the gate above.
//
// **The scope rides the change.** `IDataObjectStore.Save` / `Recover` hand
// the decorator a `scopeId: string` and nothing else, and promoting that
// string to a `ResolvedScope` would be precisely the forgery the scope type
// exists to prevent. So the decorator carries the ORIGIN's scope instead,
// through `currentScope`: the scope the platform resolved for the request
// making the write, or the scope the job runner re-minted for the job making
// it (`ScopeResolution.forRequest` on the request path, `JobContext.Scope` on
// the job path). When that scope names the shard the write
// landed in, it rides the change, the recompute is scheduled under it, and
// the job runs under it. The equality test SELECTS the resolved scope; it
// never builds one.
//
// A write with no resolved scope for its shard — one made off every request
// and every job, or into a shard other than the one the writer resolved —
// reacts with nothing and says so (a Warn naming the object and the shard):
// no recompute is ever scheduled under a scope nobody resolved.

/// The reaction a data-object version arrival triggers: given the resolved
/// scope the write was made under and the changed input identities, drive whatever the fact tier does
/// about it. Kept as a function seam (rather than a hard dependency on
/// `RecomputeJobHandler`) so the decorator is directly testable and the
/// DI resolution lives in `FactsCompose`.
type FactDataChangeReaction = ResolvedScope -> string list -> Async<unit>

/// Decorator over the composed `IDataObjectStore` that drives fact
/// invalidation when a version lands. Every non-version-producing member
/// delegates verbatim. `currentScope` yields the scope the platform
/// resolved for the principal making the write, when there is one;
/// the decorator only ever selects it, never builds one.
type ReactiveDataObjectStore
    (
        inner: IDataObjectStore,
        armed: unit -> bool,
        currentScope: unit -> ResolvedScope option,
        react: FactDataChangeReaction,
        logger: ILogger
    ) =

    /// The scope the change rides under: the resolved scope, when it names
    /// the shard the write landed in.
    let changeScope (scopeId: string) : ResolvedScope option =
        match currentScope () with
        | Some scope when scope.ScopeId = scopeId -> Some scope
        | _ -> None

    /// Seed the invalidation walk from a landed version. Failures are
    /// contained — the write has already committed.
    let onVersion (scopeId: string) (dataObject: DataObject) : Async<unit> = async {
        if armed () then
            try
                // Every identity this object has ever had: the facts in
                // the base cite the SUPERSEDED versions, so seeding only
                // the new one would invalidate nothing.
                let! versions = inner.ListVersions(scopeId, dataObject.ObjectId)

                let changedIds =
                    dataObject.ObjectId
                    :: dataObject.ContentHash
                    :: (versions |> List.map _.ContentHash)
                    |> List.filter (String.IsNullOrWhiteSpace >> not)
                    |> List.distinct

                match changeScope scopeId with
                | Some scope -> do! react scope changedIds
                | None ->
                    logger.Warn(
                        sprintf
                            "Fact invalidation skipped for data object %s in scope %s — the write carried no resolved scope for that shard, so no recompute is scheduled under one"
                            dataObject.ObjectId
                            scopeId
                    )
            with ex ->
                logger.Warn(
                    sprintf
                        "[Phase 623] Fact invalidation failed for data object %s in scope %s — the write stands, the fact base may be stale: %s"
                        dataObject.ObjectId
                        scopeId
                        ex.Message
                )
    }

    interface IDataObjectStore with

        member _.Save(scopeId, objectId, content, dataType, createdBy, metadata, policy) = async {
            let! result = inner.Save(scopeId, objectId, content, dataType, createdBy, metadata, policy)

            match result with
            | Ok dataObject -> do! onVersion scopeId dataObject
            | Error _ -> ()

            return result
        }

        member _.Recover(scopeId, objectId, version, createdBy) = async {
            let! result = inner.Recover(scopeId, objectId, version, createdBy)

            match result with
            | Ok dataObject -> do! onVersion scopeId dataObject
            | Error _ -> ()

            return result
        }

        member _.Get(scopeId, objectId) = inner.Get(scopeId, objectId)

        member _.GetVersion(scopeId, objectId, version) =
            inner.GetVersion(scopeId, objectId, version)

        member _.GetContent(scopeId, contentHash) = inner.GetContent(scopeId, contentHash)
        member _.ListVersions(scopeId, objectId) = inner.ListVersions(scopeId, objectId)
        member _.ListObjects scopeId = inner.ListObjects scopeId
        member _.Delete(scopeId, objectId) = inner.Delete(scopeId, objectId)
        member _.Evict(scopeId, objectId) = inner.Evict(scopeId, objectId)
        member _.Purge scopeId = inner.Purge scopeId

        member _.Erase(scopeId, subjectUserId, policy, dryRun) =
            inner.Erase(scopeId, subjectUserId, policy, dryRun)

    // The decorator must not hide the inner store's
    // compare-and-set capability, or every entity store composed over it
    // silently drops to the compare-then-save fallback. Forward through
    // the shared probe (which itself falls back when `inner` lacks the
    // capability), and react to the new version exactly as `Save` does.
    interface IConditionalDataObjectStore with
        member _.SaveIfVersion(scopeId, objectId, content, dataType, createdBy, metadata, policy, expectedVersion) = async {
            let! result =
                ConditionalDataObjectStore.saveIfVersion
                    inner
                    scopeId
                    objectId
                    content
                    dataType
                    createdBy
                    metadata
                    policy
                    expectedVersion

            match result with
            | Ok dataObject -> do! onVersion scopeId dataObject
            | Error _ -> ()

            return result
        }

        // Same forwarding through the shared probe; a delete
        // produces no version, so, like `Delete`, it triggers no reaction.
        member _.DeleteIfVersion(scopeId, objectId, expectedVersion) =
            ConditionalDataObjectStore.deleteIfVersion inner scopeId objectId expectedVersion

/// Construction + the DI-resolved reaction the fact tier composes.
module ReactiveDataChange =

    /// Does this deployment's grounding vocabulary ask for reactive
    /// recomputation at all? True when some registered metric declares a
    /// `RecomputePolicy` other than `Manual` — the declaration is the
    /// opt-in, so a deployment that declares none pays nothing (GP 13).
    let declaresReactivePolicy (registry: Grounding.IMetricRegistry option) : bool =
        match registry with
        | None -> false
        | Some reg ->
            reg.Metrics
            |> List.exists (fun metric ->
                match metric.RecomputePolicy with
                | Some policy -> policy <> RecomputePolicy.Manual
                | None -> false)

    /// The decorator's short-circuit, evaluated before any store read: is
    /// this deployment asking for reactive recomputation at all, and is
    /// there a scheduler for the `Eager` arm to run on? The registry is an
    /// immutable composed singleton, so the policy scan happens once.
    let gate
        (registry: unit -> Grounding.IMetricRegistry option)
        (scheduler: unit -> IJobScheduler option)
        : unit -> bool =
        let declared = lazy (declaresReactivePolicy (registry ()))
        fun () -> declared.Value && (scheduler ()).IsSome

    /// The reaction wired to `RecomputeJobHandler.reactToDataChange` over
    /// the composed substrate, resolved lazily from the built provider
    /// (nothing here is resolvable at compose time). `inner` is the
    /// *undecorated* lineage/fact substrate the decorator wraps, so the
    /// resolution can never re-enter this decorator.
    ///
    /// Re-checks the same `gate` conditions the decorator applied, so the
    /// reaction is safe to call on its own. The change's scope form picks
    /// the walk: typed for a resolved write, string for a carried one.
    let reaction
        (factStore: unit -> IFactStore)
        (lineage: unit -> ILineageStore)
        (scheduler: unit -> IJobScheduler option)
        (registry: unit -> Grounding.IMetricRegistry option)
        : FactDataChangeReaction =
        let armed = gate registry scheduler

        fun changeScope changedIds -> async {
            if not (armed ()) || List.isEmpty changedIds then
                return ()
            else
                match scheduler () with
                | None -> return ()
                | Some jobs ->
                    let! outcomes =
                        RecomputeJobHandler.reactToDataChange
                            (lineage ())
                            (factStore ())
                            jobs
                            (registry ())
                            changeScope
                            changedIds

                    // A recompute that did not start is not
                    // dropped here. The reaction has no failure channel but
                    // the raise, which the decorator logs at Warn beside the
                    // object and scope (the write stands); `combine` still
                    // runs the next reaction first.
                    let failed =
                        outcomes
                        |> List.choose (function
                            | ScheduleFailed(factId, error) -> Some(sprintf "%s: %s" factId error)
                            | _ -> None)

                    if not (List.isEmpty failed) then
                        return
                            raise (
                                InvalidOperationException(
                                    sprintf
                                        "%d Eager recompute(s) did not start — %s"
                                        failed.Length
                                        (String.concat "; " failed)
                                )
                            )
        }

    /// The scope source a composed deployment hands the decorator: the scope
    /// the platform's resolution recorded for the request
    /// being served, read through `ScopeResolution.forRequest`, the doors'
    /// one read. `None` off the request path (no request, or a request that
    /// has already completed), so such a write rides as carried.
    let requestScope (accessor: unit -> IHttpContextAccessor option) : unit -> ResolvedScope option =
        fun () ->
            match accessor () with
            | None -> None
            | Some accessor ->
                match accessor.HttpContext with
                | null -> None
                | ctx ->
                    try
                        Some(StorageScopeResolver.ScopeResolution.forRequest ctx)
                    with :? ObjectDisposedException ->
                        None

    /// Wrap `inner` so a landed version drives `react`, guarded by
    /// `armed` — which is consulted before the decorator reads anything.
    /// `currentScope` is the scope source (`requestScope` in a composed
    /// deployment; `fun () -> None` treats every write as carried).
    let decorate
        (inner: IDataObjectStore)
        (armed: unit -> bool)
        (currentScope: unit -> ResolvedScope option)
        (react: FactDataChangeReaction)
        (logger: ILogger)
        : IDataObjectStore =
        ReactiveDataObjectStore(inner, armed, currentScope, react, logger) :> IDataObjectStore
// ─── Grounded narratives react to data arrival ───────────────────────
//
// A registered grounded narrative names the metrics it is written from
// (`GroundedNarrativeDefinition.DependsOnMetrics`). When a data-object
// version lands and the invalidation walk above finds current facts of one
// of those metrics whose inputs changed, the run is ENQUEUED — never run
// on the writer's thread, because a model call has no business inside a
// data save. Neither the trigger nor its job names a report: the
// deployment's registry says which runs exist and what each depends on.
//
// **The job waits for the recompute it raced.** A metric whose policy is
// `Eager` recomputes in its own job, scheduled by the recompute reaction in
// the same pass; nothing orders the two jobs (GP 12 rule 5). A narrative
// run that won the race would cite the head the recompute is about to
// supersede. So the narrative job re-derives the invalidated heads first
// and, while one it depends on is still an un-recomputed `Eager` head,
// reports a transient failure and lets the retry policy — data, not a
// callback — back it off. On its last attempt it runs regardless: a
// narrative over a superseded fact is caught by the supersession join and
// marked stale, which is honest; one never written is silent. `OnQuery`
// heads recompute when the run's own fact reads reach them, and `Manual`
// heads never recompute, so neither is waited for.
//
// **Only a RESOLVED change enqueues a run.** The run's model reads facts
// through the request-path fact tools, which take only a scope the platform
// resolved; the job is scheduled under the write's resolved
// scope and runs under it re-minted. A CARRIED change — a
// boot seed, an import job's write — has no resolved scope to give it, and
// promoting its string would be the forgery 797 exists to prevent, so it
// enqueues nothing: the run could only fail.
//
// **Zero cost when unused (GP 13).** The reaction does nothing — not even
// the invalidation walk — unless a `GroundedNarrativeRegistry` holding a
// run with a metric dependency AND an `IJobScheduler` are composed, and the
// job handler is registered with the scheduler only when a registry and an
// `IGroundedNarrativeRun` are.

module GroundedNarrativeTrigger =

    open System.Text.Json
    open ToolUp.Remoting.Json.SystemTextJson

    /// The job handler name a grounded run's job is scheduled under: a
    /// data-arrival change's, or a cadence's (a cron job the deployment
    /// registers with `payloadFor run Set.empty`).
    [<Literal>]
    let HandlerName = "_narratives.grounded-run"

    [<Literal>]
    let Actor = "grounded-narrative-trigger"

    /// The `GroundedNarrativeRequest.Trigger` a data-arrival run records.
    [<Literal>]
    let TriggerName = "data-arrival"

    /// The `GroundedNarrativeRequest.Trigger` a run a tolerance enqueued records.
    [<Literal>]
    let ToleranceTriggerName = "tolerance"

    /// The prefix of a change-set entry naming a move beyond a tolerance.
    [<Literal>]
    let MovePrefix = "move:"

    [<Literal>]
    let private PeriodMark = "@"

    [<Literal>]
    let private PeriodFormat = "yyyyMMdd'T'HHmmss.fffffff'Z'"

    /// How a change-set entry names a derived figure's period in place of a fact:
    /// a mark no fact id begins with, and the instant written with no `:`.
    let internal periodMark (period: DateTime) : string =
        PeriodMark
        + period.ToString(PeriodFormat, System.Globalization.CultureInfo.InvariantCulture)

    let private tryPeriod (side: string) : DateTime option =
        match
            DateTime.TryParseExact(
                side.Substring PeriodMark.Length,
                PeriodFormat,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal
                ||| System.Globalization.DateTimeStyles.AdjustToUniversal
            )
        with
        | true, period -> Some period
        | false, _ -> None

    /// A change-set entry naming a move, read back: its table, figure and
    /// subject, and the two facts that say so, or a derived figure's two
    /// periods, as the trigger named them. The fact ids are content addresses
    /// and never hold a `:`, and neither does a period, so they are read from
    /// the right; the table and the figure are the first two segments, and the
    /// subject is the rest. `None` for any other entry.
    let private tryParseMove (entry: string) : (string * string * string * string * string) option =
        if not (entry.StartsWith(MovePrefix, StringComparison.Ordinal)) then
            None
        else
            let rest = entry.Substring MovePrefix.Length
            let idsAt = rest.LastIndexOf ':'

            let ids =
                if idsAt < 0 then
                    [||]
                else
                    rest.Substring(idsAt + 1).Split("->", StringSplitOptions.None)

            let labels =
                if idsAt < 0 then
                    [||]
                else
                    rest.Substring(0, idsAt).Split(':', 3)

            match labels, ids with
            | [| table; metric; subject |], [| from; current |] when
                [ table; metric; subject; from; current ]
                |> List.forall (String.IsNullOrWhiteSpace >> not)
                ->
                Some(table, metric, subject, from, current)
            | _ -> None

    /// What a fact a move names is when the run starts: the head of its
    /// lineage still, superseded by another, or unreadable in `scope`.
    let private standing (store: IFactStore) (scope: ResolvedScope) (factId: string) = async {
        let! chain = store.QuerySupersessionChain(scope, factId) |> FactStoreResult.orRaiseAsync

        match List.tryLast chain with
        | None -> return GroundedNarrativeMoveFact.Withdrawn factId
        | Some head when head.FactId = factId -> return GroundedNarrativeMoveFact.Current factId
        | Some head -> return GroundedNarrativeMoveFact.Restated(factId, head.FactId)
    }

    /// The moves `change` names, each fact read as it stands now and each
    /// derived figure by its period, in the change set's order. A change naming
    /// no move gives none, and a period that does not read is no move.
    let movesOf (store: IFactStore) (scope: ResolvedScope) (change: string list) : Async<GroundedNarrativeMove list> = async {
        let mutable moves: GroundedNarrativeMove list = []

        let side (named: string) = async {
            if named.StartsWith(PeriodMark, StringComparison.Ordinal) then
                return tryPeriod named |> Option.map GroundedNarrativeMoveFact.Derived
            else
                let! fact = standing store scope named
                return Some fact
        }

        for table, metric, subject, from, current in change |> List.choose tryParseMove do
            let! from = side from
            let! current = side current

            match from, current with
            | Some from, Some current ->
                moves <-
                    {
                        Table = table
                        Metric = metric
                        Subject = subject
                        From = from
                        To = current
                    }
                    :: moves
            | _ -> ()

        return List.rev moves
    }

    /// The trigger a run of this handler records, named for what enqueued
    /// its job: a job on a cron trigger is a cadence's (`"cadence"`, however
    /// this attempt was fired — a tick, a retry, or an operator's run-now), a
    /// job whose change names a move is a tolerance's, and every other job
    /// keeps the data-arrival name it always recorded.
    let private triggerNameOf (job: Trigger) (change: string list) : string =
        match job with
        | Trigger.CronTrigger _
        | Trigger.ZonedCronTrigger _ -> "cadence"
        | Trigger.OnEvent _
        | Trigger.Manual ->
            if change |> List.exists _.StartsWith(MovePrefix, StringComparison.Ordinal) then
                ToleranceTriggerName
            else
                TriggerName

    /// What a narrative job carries: the run, and the invalidation set that
    /// caused it (so the job can tell whether a recompute is still pending).
    type GroundedNarrativeJobPayload = {
        RunKey: string
        InvalidatedInputs: string list
    }

    let private jsonOptions = PlatformJson.options

    let payloadFor (runKey: string) (invalidated: Set<string>) : string =
        JsonSerializer.Serialize(
            {
                RunKey = runKey
                InvalidatedInputs = Set.toList invalidated
            },
            jsonOptions
        )

    let tryParsePayload (json: string) : GroundedNarrativeJobPayload option =
        try
            let parsed =
                JsonSerializer.Deserialize<GroundedNarrativeJobPayload>(json, jsonOptions)

            if isNull (box parsed) || String.IsNullOrWhiteSpace parsed.RunKey then
                None
            elif isNull (box parsed.InvalidatedInputs) then
                Some { parsed with InvalidatedInputs = [] }
            else
                Some parsed
        with _ ->
            None

    /// Six attempts, backing off from 30 s to 10 min — about twenty minutes
    /// for a raced recompute to land before the run proceeds regardless.
    let retryPolicy: JobRetryPolicy = {
        JobRetryPolicy.defaults with
            MaxAttempts = 6
            MaxBackoff = TimeSpan.FromMinutes 10.0
    }

    /// The job for one run over one change. Idempotency keys on the run AND
    /// the change, so a replayed change coalesces while a second, different
    /// change is never swallowed by the first's job. `ShardKey` is the run,
    /// so a distributed scheduler serialises one report's runs.
    let registrationFor (scopeId: string) (runKey: string) (invalidated: Set<string>) : JobRegistration =
        let changeDigest =
            (CanonicalFrame.digest ("narrative-trigger-change" :: Set.toList invalidated)).Substring(0, 16)

        {
            ScopeId = scopeId
            Handler = HandlerName
            Payload = payloadFor runKey invalidated
            Trigger = Trigger.Manual
            Idempotency =
                Some {
                    Key = sprintf "grounded-%s-%s" runKey changeDigest
                    TtlSeconds = 3600
                }
            RetryPolicy = retryPolicy
            ShardKey = Some runKey
            Precision = JobPrecision.Minute
            CreatedBy = Actor
            Tags = Map.ofList [ "origin", TriggerName; "run", runKey ]
        }

    /// Does the registry hold any run that reacts to data at all?
    let reacts (registry: GroundedNarrativeRegistry) : bool =
        registry.Definitions
        |> List.exists (fun d -> not (List.isEmpty d.DependsOnMetrics))

    /// The runs a set of invalidated heads touches.
    let affectedRuns (registry: GroundedNarrativeRegistry) (heads: Fact list) : GroundedNarrativeDefinition list =
        registry.DependentOn(heads |> List.map _.Metric.Value |> List.distinct)

    /// What asking the scheduler to run one report over one change came to.
    [<RequireQualifiedAccess>]
    type EnqueueOutcome =
        /// A job this change created, and it was fired.
        | Started
        /// A replayed change inside the idempotency window: it coalesced onto
        /// the job the first one created and fired, so the narrative runs once.
        | Coalesced
        /// The scheduler refused the job.
        | ScheduleRefused of reason: string
        /// The job was scheduled and its trigger refused. A `Manual` job never
        /// fires on its own, so this is a run that did not start; the job stays
        /// scheduled, and an operator can re-run it from the jobs admin.
        | TriggerRefused of jobId: JobId * reason: string

    /// Schedule `registration` and fire it as `actor`. Only a job this call
    /// created is fired; a coalesced one already was.
    let internal scheduleAndFire
        (scheduler: IJobScheduler)
        (resolved: ResolvedScope)
        (actor: string)
        (registration: JobRegistration)
        : Async<EnqueueOutcome> =
        async {
            match! scheduler.Schedule(resolved, registration) with
            | Ok(Scheduled jobId) ->
                match! scheduler.TriggerOnce(resolved.ScopeId, jobId, UserId actor) with
                | Ok() -> return EnqueueOutcome.Started
                | Error refusal -> return EnqueueOutcome.TriggerRefused(jobId, TriggerError.message refusal)
            | Ok(Coalesced _) -> return EnqueueOutcome.Coalesced
            | Error refusal -> return EnqueueOutcome.ScheduleRefused(sprintf "%A" refusal)
        }

    /// Schedule `runKey`'s job over `change` and fire it. Only a job this
    /// change created is fired.
    let enqueueChange
        (scheduler: IJobScheduler)
        (resolved: ResolvedScope)
        (runKey: string)
        (change: Set<string>)
        : Async<EnqueueOutcome> =
        scheduleAndFire scheduler resolved Actor (registrationFor resolved.ScopeId runKey change)

    /// `enqueueFor`, with the runs whose job was scheduled but whose trigger
    /// was refused beside the runs it enqueued.
    let private enqueueOutcomes
        (lineage: ILineageStore)
        (store: IFactStore)
        (scheduler: IJobScheduler)
        (registry: GroundedNarrativeRegistry)
        (resolved: ResolvedScope)
        (changedIds: string list)
        : Async<string list * string list> =
        async {
            if List.isEmpty changedIds || not (reacts registry) then
                return [], []
            else
                let scopeId = resolved.ScopeId
                let! invalidated = FactInvalidation.invalidationSet lineage scopeId changedIds

                let! heads =
                    FactInvalidation.invalidatedHeads store resolved invalidated
                    |> FactStoreResult.orRaiseAsync

                let mutable enqueued = []
                let mutable refused = []

                for definition in affectedRuns registry heads do
                    match! enqueueChange scheduler resolved definition.Key invalidated with
                    | EnqueueOutcome.Started -> enqueued <- definition.Key :: enqueued
                    | EnqueueOutcome.TriggerRefused(jobId, reason) ->
                        refused <- sprintf "%s (job %O: %s)" definition.Key jobId reason :: refused
                    | EnqueueOutcome.Coalesced
                    | EnqueueOutcome.ScheduleRefused _ -> ()

                return List.rev enqueued, List.rev refused
        }

    /// The data-arrival reaction: enqueue (schedule + fire) one job per run
    /// whose metrics the change invalidated. Returns the run keys this change
    /// enqueued; a run whose job it coalesced onto is not among them, and
    /// neither is one whose trigger the scheduler refused.
    let enqueueFor
        (lineage: ILineageStore)
        (store: IFactStore)
        (scheduler: IJobScheduler)
        (registry: GroundedNarrativeRegistry)
        (changeScope: ResolvedScope)
        (changedIds: string list)
        : Async<string list> =
        async {
            let! enqueued, _ = enqueueOutcomes lineage store scheduler registry changeScope changedIds
            return enqueued
        }

    /// The reaction over the composed substrate, resolved lazily — the
    /// shape `ReactiveDataChange.reaction` takes.
    let reaction
        (factStore: unit -> IFactStore)
        (lineage: unit -> ILineageStore)
        (scheduler: unit -> IJobScheduler option)
        (registry: unit -> GroundedNarrativeRegistry option)
        : FactDataChangeReaction =
        fun changeScope changedIds -> async {
            match scheduler (), registry () with
            | Some jobs, Some runs when reacts runs ->
                let! _, refused = enqueueOutcomes (lineage ()) (factStore ()) jobs runs changeScope changedIds

                // Every run was attempted first; a refused trigger
                // then raises, the reaction's one failure channel, which the
                // decorator logs at Warn beside the object and scope.
                if not (List.isEmpty refused) then
                    return
                        raise (
                            InvalidOperationException(
                                sprintf
                                    "%d grounded narrative run(s) were scheduled but not started — the trigger was refused: %s"
                                    refused.Length
                                    (String.concat "; " refused)
                            )
                        )
            | _ -> return ()
        }

    /// Is the reaction armed: a registry with a reacting run, and a
    /// scheduler to enqueue on? Checked before the decorator reads anything.
    let armed
        (scheduler: unit -> IJobScheduler option)
        (registry: unit -> GroundedNarrativeRegistry option)
        : unit -> bool =
        fun () ->
            (scheduler ()).IsSome
            && (match registry () with
                | Some runs -> reacts runs
                | None -> false)

    /// What a job's fact reads gave: recomputes to wait for, the moves to run
    /// with, or the error the store answered with.
    type private JobRead =
        | Racing of recomputes: int
        | Read of moves: GroundedNarrativeMove list
        | Unreadable of fault: FactStoreError

    /// The job: start the run, wait out a raced `Eager` recompute, then run.
    type GroundedNarrativeJobHandler
        (
            store: IFactStore,
            metrics: Grounding.IMetricRegistry option,
            registry: GroundedNarrativeRegistry,
            run: IGroundedNarrativeRun
        ) =
        interface IJobHandler with
            member _.Execute(ctx: JobContext) = async {
                match tryParsePayload ctx.Payload with
                | None -> return PermanentFailure "grounded narrative job: unreadable payload"
                | Some payload ->
                    match registry.TryResolve payload.RunKey with
                    | None ->
                        return PermanentFailure(sprintf "no grounded narrative run '%s' is registered" payload.RunKey)
                    | Some _ when ctx.Scope.IsAnonymous ->
                        return
                            PermanentFailure
                                "a grounded narrative job must run under a resolved scope; this one runs anonymous (its scheduler could not re-mint the scope it was scheduled under)"
                    | Some definition ->
                        let request = {
                            RunKey = definition.Key
                            Scope = ctx.Scope
                            Access = None
                            Trigger = triggerNameOf ctx.Trigger payload.InvalidatedInputs
                            Moves = []
                        }

                        // A storage fault may pass and is retried; an answer the
                        // store gave (a refusal), and a stored fact it cannot
                        // trust, are the same on the next attempt, so they end
                        // the job, naming the fact. A fault the run raises from a
                        // read of its own is judged the same as one read here.
                        let unreadable (fault: FactStoreError) =
                            let reason =
                                sprintf
                                    "grounded narrative run '%s' could not read its facts: %s"
                                    definition.Key
                                    (FactStoreError.describe fault)

                            if FactStoreError.isTransient fault then
                                TransientFailure reason
                            else
                                PermanentFailure reason

                        let guarded (work: Async<'T>) = async {
                            try
                                let! value = work
                                return Ok value
                            with FactStoreFault fault ->
                                return Error fault
                        }

                        // The run is started before any fact is read, so a run
                        // that cannot be funded ends here, once, read nothing.
                        let! started =
                            guarded (
                                match run with
                                | :? IGroundedNarrativeStart as staged -> staged.Start request
                                | _ -> async.Return(Ok(fun moves -> run.Run { request with Moves = moves }))
                            )

                        match started with
                        | Error fault -> return unreadable fault
                        | Ok(Error outcome) -> return GroundedNarrativeOutcome.toJobResult outcome
                        | Ok(Ok finish) ->
                            // Only the run's own metrics are read for a racing
                            // recompute, each on its own, so a run that depends on
                            // none reads nothing.
                            let! read = async {
                                try
                                    let invalidated = Set.ofList payload.InvalidatedInputs

                                    let! heads =
                                        Set.ofList definition.DependsOnMetrics
                                        |> Seq.map (fun metric ->
                                            store.Query(
                                                ctx.Scope,
                                                {
                                                    FactQuery.all with
                                                        Metric = Some(MetricRef metric)
                                                }
                                            )
                                            |> FactStoreResult.orRaiseAsync)
                                        |> Async.Sequential

                                    let racing =
                                        heads
                                        |> List.concat
                                        |> List.filter (fun fact ->
                                            FactInvalidation.isInvalidated invalidated fact
                                            && FactInvalidation.policyFor metrics fact = RecomputePolicy.Eager)

                                    if not (List.isEmpty racing) && ctx.Attempt < retryPolicy.MaxAttempts then
                                        return Racing racing.Length
                                    else
                                        let! moves = movesOf store ctx.Scope payload.InvalidatedInputs
                                        return Read moves
                                with FactStoreFault fault ->
                                    return Unreadable fault
                            }

                            match read with
                            | Unreadable fault -> return unreadable fault
                            | Racing racing ->
                                return
                                    TransientFailure(
                                        sprintf
                                            "waiting for %d fact recompute(s) before running '%s'"
                                            racing
                                            definition.Key
                                    )
                            | Read moves ->
                                match! guarded (finish moves) with
                                | Ok outcome -> return GroundedNarrativeOutcome.toJobResult outcome
                                | Error fault -> return unreadable fault
            }

    /// Register the job handler with the composed scheduler at startup —
    /// only when a registry and a run are composed (GP 13).
    let hostedService (sp: IServiceProvider) : Microsoft.Extensions.Hosting.IHostedService =
        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync(_ct) =
                match
                    sp.GetService(typeof<IJobScheduler>),
                    sp.GetService(typeof<GroundedNarrativeRegistry>),
                    sp.GetService(typeof<IGroundedNarrativeRun>)
                with
                | (:? IJobScheduler as scheduler),
                  (:? GroundedNarrativeRegistry as registry),
                  (:? IGroundedNarrativeRun as run) ->
                    let store = sp.GetService(typeof<IFactStore>) :?> IFactStore

                    let metrics =
                        match sp.GetService(typeof<Grounding.IMetricRegistry>) with
                        | :? Grounding.IMetricRegistry as m -> Some m
                        | _ -> None

                    scheduler.RegisterHandler(HandlerName, GroundedNarrativeJobHandler(store, metrics, registry, run))
                | _ -> ()

                System.Threading.Tasks.Task.CompletedTask

            member _.StopAsync(_ct) =
                System.Threading.Tasks.Task.CompletedTask
        }

module ReactiveDataChangeComposition =
    /// Two reactions as one, run in order — the recompute reaction first,
    /// so an `Eager` recompute is scheduled before a narrative job that
    /// depends on it.
    ///
    /// A reaction that raises (a recompute or run that did not
    /// start) does not stop the other: both run, and the failure is raised
    /// after the second, for the decorator to log.
    let combine (first: FactDataChangeReaction) (second: FactDataChangeReaction) : FactDataChangeReaction =
        fun changeScope changedIds -> async {
            let! firstOutcome = first changeScope changedIds |> Async.Catch
            let! secondOutcome = second changeScope changedIds |> Async.Catch

            match firstOutcome, secondOutcome with
            | Choice1Of2(), Choice1Of2() -> return ()
            | Choice2Of2 ex, Choice1Of2()
            | Choice1Of2(), Choice2Of2 ex -> return raise ex
            | Choice2Of2 a, Choice2Of2 b -> return raise (AggregateException(a.Message + " | " + b.Message, a, b))
        }

    /// Two arming checks as one: armed when either is.
    let either (a: unit -> bool) (b: unit -> bool) : unit -> bool = fun () -> a () || b ()