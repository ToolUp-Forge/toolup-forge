module ToolUp.Reporting.ReportSubscriptionApiHandler

open System
open ToolUp.Platform
open ToolUp.Reporting
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── The management handler ──────────────────────────────────────────
//
// Builds an `IReportSubscriptionApi` scoped to one caller. The scope is
// resolved upstream and closed over here, so no method takes one and
// none can be talked into another scope's data (GP 4).
//
// **The subscription record and the scheduler job are two halves of one
// fact, and this handler is the only place that keeps them together.**
// A subscription with no job never fires; a job with no subscription
// dispatches into a handler that finds nothing and returns `Success`
// forever. So every mutation here writes the store and then reconciles
// the scheduler: create schedules, update re-schedules, pause disables,
// resume enables, delete cancels.
//
// The order is deliberate — **store first, scheduler second**. Both
// orders can fail in the middle; this one fails towards a subscription
// that exists and is visible but has not fired yet, which an operator
// can see and re-save. The other fails towards a job firing for a
// subscription nobody can see or stop, which they cannot.
//
// **A missing scheduler is a real posture, not an error to hide.** A
// deployment may compose Reporting with no `IJobScheduler` at all —
// `ReportingCompose` emits a compose-time diagnostic naming the missing
// seam rather than leaving the feature silently dead (GP 13). When that
// is the case, this handler is not composed either, so there is no
// half-alive surface offering to create subscriptions that can never
// run.
//
// **Who a subscription reaches.** A caller who may write here names
// either user ids (`RecipientUserIds`) or an audience role, never an
// address. `ReportSubscriptionStore.validate` checks the shape — one or
// the other, blanks and duplicates dropped, an audience the composed
// `SubscriptionAudiences` maps to a directory group — and does not check
// that a named user belongs to the scope. What bounds delivery is the
// send: each user id is resolved to an address by the deployment's
// `INotificationAddressBook` AT THE SUBSCRIPTION'S SCOPE (the default
// book reads the contacts registered under that scope; the no-op book
// resolves nobody), an audience is read from the directory at each send,
// and a subscription never addresses an external contact. So a report
// reaches only a user the deployment gave an address in that scope, or a
// member of a role the deployment mapped. The email carries a pointer to
// the stored run behind the scope's own read path, and the digest when the
// subscription names one; never the artefact itself.

/// Predicate answering "may the current caller manage subscriptions at
/// this scope?". Resolved per call rather than snapshotted at
/// construction, so revoking a caller's management rights takes effect
/// on their next write rather than at the next restart. (The
/// build-once / read-per-call seam mismatch is a live defect class in
/// this codebase; this seam is read-per-call by construction.)
type CanManageSubscriptions = unit -> Async<bool>

/// The refusal a management-gated call returns. One constant so the six
/// call sites cannot drift, and so a consumer can match on it. Names
/// the requirement, never the caller or the policy internals.
[<Literal>]
let SubscriptionManagementDenied =
    "report-subscription management requires an Owner / Admin caller at this scope"

/// What the handler needs beyond the store and the registry: the
/// scheduler it registers jobs against, and the retry policy those jobs
/// carry.
type ReportSubscriptionApiDeps = {
    Subscriptions: IReportSubscriptionStore
    Producers: ReportProducerRegistry
    Scheduler: IJobScheduler
    /// The policy every subscription job is registered with. The SAME
    /// value the job handler is built with — see the terminal-failure
    /// note in `ReportSubscriptionJobHandler` for why they must be one
    /// value rather than two that happen to agree.
    RetryPolicy: JobRetryPolicy
    /// Job precision. `Minute` is what the in-process scheduler
    /// supports and what a cron-scheduled report needs; a deployment on
    /// a distributed scheduler may raise it.
    Precision: JobPrecision
    /// How an audience is read — the SAME value the job handler is built
    /// with, so a subscription is accepted only for an audience its runs can
    /// read. `None`: a subscription naming an audience is refused.
    Audiences: SubscriptionAudiences option
}

/// The scheduler job id for a subscription is derived, not stored: the
/// idempotency key is a pure function of the subscription id and its
/// cadence, so re-scheduling an existing subscription returns the existing
/// job rather than accumulating one job per save. This is the same
/// mechanism `ScheduledJobDeclaration.registerWith` uses for
/// compose-time declarations, applied to a runtime-created job.
///
/// The cadence is part of the key because a scheduled job's trigger never
/// changes: a scheduler answers an idempotency hit with the job it already
/// holds, cron and all. A new cadence is therefore a new job, and
/// `syncJob` cancels the one with the old cadence. A time zone is part of
/// the cadence: a subscription naming one appends `@{zone}`, and one
/// naming none keeps the key it always had.
let private idempotencyFor (id: SubscriptionId) (schedule: string) (timeZone: string option) : IdempotencyKey = {
    Key =
        match timeZone with
        | None -> $"report-subscription-{id}@{schedule}"
        | Some zone -> $"report-subscription-{id}@{schedule}@{zone}"
    TtlSeconds = 60 * 60 * 24 * 365
}

let private registrationFor (deps: ReportSubscriptionApiDeps) (subscription: ReportSubscription) : JobRegistration = {
    ScopeId = subscription.ScopeId
    Handler = ReportSubscription.JobHandlerName
    Payload = ReportSubscriptionJobHandler.encodePayload subscription.Id
    Trigger = Trigger.cron subscription.TimeZone subscription.Schedule
    Idempotency = Some(idempotencyFor subscription.Id subscription.Schedule subscription.TimeZone)
    RetryPolicy = deps.RetryPolicy
    ShardKey = Some subscription.Id
    Precision = deps.Precision
    CreatedBy = subscription.CreatedBy
    Tags =
        Map [
            "source", "report-subscription"
            "subscriptionId", subscription.Id
            "producerKey", subscription.ProducerKey
        ]
}

/// Find the scheduler job backing a subscription. Derived by scanning
/// the scope's jobs for the subscription tag rather than by persisting
/// a `JobId` on the record: a `JobId` on the subscription would be a
/// second copy of a fact the scheduler already owns, and the two would
/// disagree the first time a job was recreated after a store wipe.
/// A cancelled job backs nothing — a cadence change or a retirement left
/// it behind — so it is never the answer.
let private findJob
    (deps: ReportSubscriptionApiDeps)
    (scopeId: string)
    (id: SubscriptionId)
    : Async<JobDefinition option> =
    async {
        let! jobs = deps.Scheduler.ListJobs scopeId

        return
            jobs
            |> List.tryFind (fun job ->
                job.Handler = ReportSubscription.JobHandlerName
                && job.Status <> JobStatus.Cancelled
                && job.Tags.TryFind "subscriptionId" = Some id)
    }

/// The refusal a re-save returns when the job it would re-stamp carries no
/// scope and the scheduler cannot re-issue one. One constant so a consumer
/// can match on it.
[<Literal>]
let SubscriptionScopeNotReissued =
    "this subscription's job was scheduled without a carried scope, and this deployment's scheduler cannot re-issue one (IJobScopeReissue) — delete and re-create the subscription, or compose a scheduler that re-issues"

/// Re-issue the carried scope of a subscription's job under the
/// saving request's scope. A scheduler that cannot re-issue is a refusal only
/// when the job carries no token at all — the one case where the save would
/// otherwise leave it running anonymous without saying so; a job that already
/// carries one (scheduled through the typed overload) keeps it.
let private restampJob
    (deps: ReportSubscriptionApiDeps)
    (requestScope: ResolvedScope)
    (scopeId: string)
    (jobId: JobId)
    : Async<Result<unit, SubscriptionError>> =
    async {
        match! JobScopeReissue.reissue deps.Scheduler requestScope scopeId jobId with
        | Result.Ok() -> return Ok()
        | Result.Error ScopeReissueError.Unsupported ->
            let! job = deps.Scheduler.Get(scopeId, jobId)

            let carriesToken =
                job
                |> Option.exists (fun definition ->
                    not (isNull (box definition.Tags))
                    && definition.Tags.ContainsKey CarriedJobScope.TokenTag)

            return
                if carriesToken then
                    Ok()
                else
                    Error(SchedulerUnavailable SubscriptionScopeNotReissued)
        | Result.Error refusal -> return Error(SchedulerUnavailable(sprintf "%A" refusal))
    }

/// Register (or re-register) the job for a subscription and align its
/// enabled state. Idempotent: the stable idempotency key means a second
/// call returns the existing job rather than creating a duplicate — and a
/// job recovered by its key keeps the scope it was first scheduled under.
///
/// The job is scheduled through the typed overload, under the
/// scope the platform resolved for the creating request, when that scope
/// names the shard the subscription is written to; the scheduler then
/// carries it and hands it back on `JobContext.Scope` when the
/// job runs. Anything else — the anonymous scope, or a resolved scope for
/// another shard — keeps the string overload, whose job runs anonymous: a
/// subscription is never scheduled under a scope it is not stored in.
///
/// With `restamp`, a job recovered by its key under a scope that
/// owns the subscription's shard has its carried scope RE-ISSUED under that
/// scope (`JobScopeReissue`), so a subscription scheduled anonymously —
/// or whose token a restarted ephemeral carrier no longer
/// redeems — moves onto the saving request's scope by being saved.
let private syncJob
    (deps: ReportSubscriptionApiDeps)
    (requestScope: ResolvedScope)
    (restamp: bool)
    (subscription: ReportSubscription)
    : Async<Result<unit, SubscriptionError>> =
    async {
        let registration = registrationFor deps subscription
        let carried = CarriedJobScope.owns requestScope subscription.ScopeId

        // The subscription's live job is kept when it is on the subscription's
        // cadence and zone, whatever key it was scheduled under. One on another
        // cadence or zone cannot be re-pointed (a scheduler keeps a job's
        // trigger), so it is cancelled and the cadence's own job scheduled.
        let! live = findJob deps subscription.ScopeId subscription.Id

        let! scheduled =
            match live with
            | Some job when job.Trigger = registration.Trigger -> async { return Result.Ok(Coalesced job.JobId) }
            | _ -> async {
                // A stale job that did not cancel would fire beside its
                // replacement, so its refusal is the sync's.
                let! staleCancelled =
                    match live with
                    | Some stale -> deps.Scheduler.Cancel(subscription.ScopeId, stale.JobId)
                    | None -> async { return Result.Ok() }

                match staleCancelled with
                | Result.Error refusal ->
                    return Result.Error(ScheduleError.StorageFailure(JobTransitionError.message refusal))
                | Result.Ok() ->
                    if carried then
                        return! deps.Scheduler.Schedule(requestScope, registration)
                    else
                        return! deps.Scheduler.Schedule registration
              }

        let! restamped =
            match scheduled with
            | Result.Ok outcome when carried && restamp ->
                restampJob deps requestScope subscription.ScopeId (ScheduleOutcome.jobId outcome)
            | _ -> async { return Ok() }

        match scheduled, restamped with
        | Result.Error(InvalidCron(expr, reason)), _ -> return Error(InvalidSchedule(expr, reason))
        | Result.Error err, _ -> return Error(SchedulerUnavailable(sprintf "%A" err))
        | Result.Ok _, Error e -> return Error e
        | Result.Ok outcome, Ok() ->
            let jobId = ScheduleOutcome.jobId outcome

            let! toggled =
                if subscription.Enabled then
                    deps.Scheduler.Enable(subscription.ScopeId, jobId)
                else
                    deps.Scheduler.Disable(subscription.ScopeId, jobId)

            match toggled with
            | Result.Ok() -> return Ok()
            | Result.Error refusal -> return Error(SchedulerUnavailable(JobTransitionError.message refusal))
    }

/// Validate, store, then reconcile the job — the one write path every save
/// takes, request-created or standing (store first, scheduler second).
let private saveUnder
    (deps: ReportSubscriptionApiDeps)
    (requestScope: ResolvedScope)
    (scopeId: string)
    (restamp: bool)
    (id: SubscriptionId)
    (createdBy: string)
    (createdAt: DateTimeOffset)
    (lastRun: SubscriptionRunOutcome)
    (request: NewReportSubscription)
    : Async<Result<ReportSubscription, SubscriptionError>> =
    async {
        match
            ReportSubscriptionStore.validate
                deps.Producers
                deps.Audiences
                scopeId
                id
                createdBy
                createdAt
                lastRun
                request
        with
        | Error e -> return Error e
        | Ok subscription ->
            let! stored = deps.Subscriptions.Save(scopeId, subscription)

            match stored with
            | Result.Error e -> return Error(SubscriptionStorageFailure e)
            | Result.Ok persisted ->
                let! synced = syncJob deps requestScope restamp persisted

                return
                    match synced with
                    | Ok() -> Ok persisted
                    | Error e -> Error e
    }

/// The handler, under `requestScope` (see `createUnder`).
let private build
    (deps: ReportSubscriptionApiDeps)
    (principal: string)
    (requestScope: ResolvedScope)
    (scopeId: string)
    : IReportSubscriptionApi =
    let save = saveUnder deps requestScope scopeId

    {
        ListProducers = fun () -> async { return deps.Producers.Descriptors }

        ListSubscriptions = fun () -> deps.Subscriptions.List scopeId

        CreateSubscription =
            fun request -> save false (Guid.NewGuid().ToString "N") principal DateTimeOffset.UtcNow NeverRun request

        UpdateSubscription =
            fun (id, request) -> async {
                let! existing = deps.Subscriptions.Get(scopeId, id)

                match existing with
                | None -> return Error(SubscriptionNotFound id)
                // The stored provenance and run history win over
                // anything the caller sends: an update edits what the
                // owner authored, never who created it or what it has
                // already done.
                | Some current -> return! save true id current.CreatedBy current.CreatedAt current.LastRun request
            }

        SetSubscriptionEnabled =
            fun (id, enabled) -> async {
                let! existing = deps.Subscriptions.Get(scopeId, id)

                match existing with
                | None -> return Error(SubscriptionNotFound id)
                | Some current ->
                    let updated = { current with Enabled = enabled }
                    let! stored = deps.Subscriptions.Save(scopeId, updated)

                    match stored with
                    | Result.Error e -> return Error(SubscriptionStorageFailure e)
                    | Result.Ok persisted ->
                        let! job = findJob deps scopeId id

                        match job with
                        | Some definition ->
                            let! toggled =
                                if enabled then
                                    deps.Scheduler.Enable(scopeId, definition.JobId)
                                else
                                    deps.Scheduler.Disable(scopeId, definition.JobId)

                            match toggled with
                            | Result.Ok() -> return Ok persisted
                            | Result.Error refusal ->
                                return Error(SchedulerUnavailable(JobTransitionError.message refusal))
                        // No job — the subscription was created while no
                        // scheduler was reachable, or the store outlived
                        // the scheduler's state. Re-registering is the
                        // repair, and it is what an operator expects
                        // "resume" to do.
                        | None ->
                            let! synced = syncJob deps requestScope false persisted

                            return
                                match synced with
                                | Ok() -> Ok persisted
                                | Error e -> Error e
            }

        DeleteSubscription =
            fun id -> async {
                let! existing = deps.Subscriptions.Get(scopeId, id)

                match existing with
                | None -> return Error(SubscriptionNotFound id)
                | Some _ ->
                    // Cancel first here, unlike every other mutation:
                    // the failure this order risks is a cancelled job
                    // whose subscription still exists — visible, and
                    // repaired by re-saving. The other order risks a
                    // job firing for a subscription nobody can see.
                    let! job = findJob deps scopeId id

                    let! cancelled =
                        match job with
                        | Some definition -> deps.Scheduler.Cancel(scopeId, definition.JobId)
                        | None -> async { return Result.Ok() }

                    // A job that did not cancel keeps its subscription: the
                    // delete is refused rather than leave a job firing for
                    // a subscription nobody can see.
                    match cancelled with
                    | Result.Error refusal -> return Error(SchedulerUnavailable(JobTransitionError.message refusal))
                    | Result.Ok() ->
                        // The store raises when storage refuses the
                        // delete; answer it as a refused save is answered. The
                        // job is already cancelled, which is the visible,
                        // re-runnable side of the order chosen above.
                        match! Async.Catch(deps.Subscriptions.Delete(scopeId, id)) with
                        | Choice1Of2() -> return Ok()
                        | Choice2Of2 ex -> return Error(SubscriptionStorageFailure ex.Message)
            }

        RunSubscriptionNow =
            fun id -> async {
                let! existing = deps.Subscriptions.Get(scopeId, id)

                match existing with
                | None -> return Error(SubscriptionNotFound id)
                | Some _ ->
                    let! job = findJob deps scopeId id

                    match job with
                    | None ->
                        return
                            Error(
                                SchedulerUnavailable
                                    "this subscription has no registered job — save it again to re-register"
                            )
                    | Some definition ->
                        let! fired = deps.Scheduler.TriggerOnce(scopeId, definition.JobId, UserId principal)

                        return
                            match fired with
                            | Result.Ok() -> Ok()
                            | Result.Error refusal -> Error(SchedulerUnavailable(TriggerError.message refusal))
            }
    }

/// Build a per-scope `IReportSubscriptionApi` whose subscriptions' jobs run
/// under the scope the platform resolved for the request.
///
/// `requestScope` is that scope — what `ScopeResolution.forRequest` returns
/// for the managing request — and `scopeId` the shard the subscriptions
/// are stored in. A job is scheduled under `requestScope` only when it
/// names that same shard; otherwise, and for the anonymous scope, the job
/// runs anonymous, exactly as `create`'s do. A producer that reads through
/// the request-path fact tools (`GroundedNarrativeProducer`) needs the
/// resolved scope and refuses without it, so a deployment composing one
/// mounts this rather than `create` — and `ReportingCompose.withReportSubscriptions`
/// hands out exactly this factory:
///
/// ```fsharp
/// ReportSubscriptionApiHandler.createUnder deps principal (ScopeResolution.forRequest ctx) scopeId
/// ```
///
/// An UPDATE through it re-issues the job's carried scope under
/// `requestScope` (`JobScopeReissue`), so a subscription whose job
/// was scheduled anonymously — through `create`, or before jobs carried a
/// scope — is
/// brought onto the saving request's scope by being saved, not re-created.
let createUnder
    (deps: ReportSubscriptionApiDeps)
    (principal: string)
    (requestScope: ResolvedScope)
    (scopeId: string)
    : IReportSubscriptionApi =
    build deps principal requestScope scopeId

/// Build a per-scope `IReportSubscriptionApi` whose subscriptions' jobs are
/// scheduled under NO resolved scope and run anonymous on `JobContext.Scope`
/// — the explicit opt-out from `createUnder`, the factory
/// `ReportingCompose.withReportSubscriptions` mounts; it never hands this
/// one out. Use it only
/// for subscriptions whose producers read nothing scoped; a grounded
/// narrative scheduled through it refuses on every run (`ScopeNotReMinted`).
/// Saving through it never re-stamps a job's carried scope.
///
/// `principal` is the resolved caller stamped into `CreatedBy` — the
/// same value the audit trail attributes the subscription's runs to.
let create (deps: ReportSubscriptionApiDeps) (principal: string) (scopeId: string) : IReportSubscriptionApi =
    build deps principal ResolvedScope.anonymous scopeId

/// Seed the row a standing declaration stores under, as the
/// declared principal and under the scope the deployment's resolver resolved
/// that principal to (`principalScope`). The row is the one keyed `id` at that
/// scope: absent, it is created and its job scheduled under `principalScope`;
/// present, it is updated in place; either way its job's carried scope is re-issued
/// under `principalScope` — as it is for a job a retirement
/// cancelled and a re-declaration revives — so a re-deploy re-seals the
/// scope a restarted ephemeral carrier no longer redeems. An existing row keeps its
/// creation time, run history and enabled state — a pause is the operator's,
/// and outlives a re-deploy.
///
/// Refused, with nothing written, unless `principalScope` is a resolved
/// scope: a standing subscription never runs anonymous.
let seedStanding
    (deps: ReportSubscriptionApiDeps)
    (principal: string)
    (principalScope: ResolvedScope)
    (id: SubscriptionId)
    (request: NewReportSubscription)
    : Async<Result<ReportSubscription, SubscriptionError>> =
    async {
        if principalScope.IsAnonymous then
            return
                Error(
                    SubscriptionNotAuthorised
                        "a standing subscription runs only under the scope its declared principal resolves to, never anonymous"
                )
        else
            let scopeId = principalScope.ScopeId
            let save = saveUnder deps principalScope scopeId
            let! existing = deps.Subscriptions.Get(scopeId, id)

            // Always re-issued: the job a row's key recovers — a live one, or
            // one a retirement cancelled — is sealed afresh under this scope.
            match existing with
            | None -> return! save true id principal DateTimeOffset.UtcNow NeverRun request
            | Some current ->
                return!
                    save true id principal current.CreatedAt current.LastRun {
                        request with
                            Enabled = current.Enabled
                    }
    }

/// Wrap an `IReportSubscriptionApi` so every mutating method also
/// consults the deployment's management predicate. Reads
/// (`ListProducers`, `ListSubscriptions`) are untouched: seeing which
/// reports exist and whether they are working is the ordinary operator
/// question, and the attribute gate already refuses anonymous callers.
///
/// A decorator rather than a constructor parameter: the deployment's answer to "may this caller manage
/// subscriptions?" is its own role model, which forge cannot express,
/// and a decorator composes without a combinatorial set of factories.
///
/// ```fsharp
/// ReportSubscriptionApiHandler.create deps principal scopeId
/// |> ReportSubscriptionApiHandler.withManagementGate canManage
/// ```
let withManagementGate (canManage: CanManageSubscriptions) (api: IReportSubscriptionApi) : IReportSubscriptionApi =
    let gated (denied: 'e) (body: unit -> Async<Result<'a, 'e>>) = async {
        let! permitted = canManage ()

        if permitted then return! body () else return Error denied
    }

    let denial = SubscriptionNotAuthorised SubscriptionManagementDenied

    {
        api with
            CreateSubscription = fun request -> gated denial (fun () -> api.CreateSubscription request)
            UpdateSubscription = fun args -> gated denial (fun () -> api.UpdateSubscription args)
            SetSubscriptionEnabled = fun args -> gated denial (fun () -> api.SetSubscriptionEnabled args)
            DeleteSubscription = fun id -> gated denial (fun () -> api.DeleteSubscription id)
            RunSubscriptionNow = fun id -> gated denial (fun () -> api.RunSubscriptionNow id)
    }