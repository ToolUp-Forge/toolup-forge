// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.JobSchedulers.QuartzScheduler

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Quartz
open ToolUp.Platform
open ToolUp.Platform.JobSchedulers.QuartzStore
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Jobs.JobScheduler
open ToolUp.Platform.Compose

// ─── IJobScheduler over Quartz.NET ───────────────────────────────────
//
// The second implementation of `IJobScheduler` / `IJobStore`, and the first
// written by someone holding a framework the interfaces were not designed
// around. The split of responsibilities is what keeps each side doing what it
// is good at:
//
//   * POLICY is the platform's `SchedulerPolicy` — the `Schedule` validation
//     chain and its idempotency, status transitions, the synthesis of a
//     `JobDefinition` from a `JobRegistration`, and which jobs a manual fire or
//     an event may dispatch — the same module the in-process default runs, so
//     `ScheduleError.InvalidCron` (and every other answer) means exactly what
//     it means there. How a fired run ends is `JobLifecycle.transition`, also
//     shared (`QuartzJobStore`'s dispatch job).
//   * PROJECTION lives in `QuartzJobStore` — every definition written becomes
//     a Quartz job detail and, for an active cron job, a Quartz trigger.
//   * EVALUATION AND DISPATCH live in Quartz — trigger firing, thread pool,
//     misfire handling and retry backoff are the backend's, not re-implemented
//     here.
//
// **Licence posture (GP 1 / GP 2).** Quartz.NET is Apache-2.0 with no
// commercial tier, which is why this companion exists at all: the obvious
// alternative was rejected on licensing, not on capability. See the companion
// README.

/// The system user id a scheduler-driven run is attributed to.
[<Literal>]
let private SchedulerUserId = "_system"

/// The largest run-history page this scheduler will answer with,
/// whatever a caller asks for. Mirrors the in-process default's cap.
[<Literal>]
let private MaxRunsPerJob = 100

/// The Quartz group the companion's own internal jobs live in. Under the
/// platform's reserved `_platform.` prefix, so no deployment's scope (a
/// deployment job's group is its scope id) can collide with it, and never read
/// by `ListJobs`, which answers from the canonical store, not from Quartz.
[<Literal>]
let ReservedGroup = "_platform.jobs"

/// The key of the internal job that runs the external hand-off
/// reconciliation pass.
let reconciliationJobKey = JobKey("external-reconciliation", ReservedGroup)

/// What the internal reconciliation job runs: the companion's pass, bound once
/// the companion exists. Held as a singleton in the Quartz scheduler's own
/// service container, as the dispatch context is.
type internal QuartzReconciliationPass() =
    let mutable run: unit -> Async<unit> = fun () -> async.Return()

    member _.Bind(pass: unit -> Async<unit>) = run <- pass
    member _.Run() = run ()

/// The internal repeating job that drives the external hand-off reconciliation
/// pass. Never two at once: a pass still running when the next interval comes
/// would hand the same awaiting runs out twice. Under a clustered persistent
/// Quartz store the trigger fires on one node per interval.
[<DisallowConcurrentExecution>]
type internal QuartzReconciliationJob(pass: QuartzReconciliationPass) =
    interface IJob with
        member _.Execute(_: IJobExecutionContext, cancellationToken: CancellationToken) : ValueTask =
            ValueTask(Async.StartAsTask(pass.Run(), cancellationToken = cancellationToken) :> Task)

/// `IJobScheduler` over a Quartz `IScheduler`, with the deployment's own
/// `IJobStore` as the canonical record of definitions and run history.
///
/// Also an `IHostedService`: the composing application's host starts the
/// Quartz scheduler (or leaves it in standby, per
/// `QuartzConfig.StartScheduler`) and shuts it down on stop. Construct
/// via `QuartzJobScheduler.create`, or `QuartzJobScheduler.createWith`
/// when the deployment needs more of Quartz than the defaults (an
/// ADO-backed, clustered store, for instance: in Quartz that is
/// configuration, not code, so it needs no second companion).
type QuartzJobScheduler
    internal
    (
        quartz: IScheduler,
        store: QuartzJobStore,
        handlers: QuartzHandlerRegistry,
        quartzConfig: QuartzConfig,
        config: ServerConfig,
        logger: ILogger,
        scopeCarrier: ScopeCarrier ref,
        claim: IDistributedLock,
        effects: JobLifecycle.LifecycleEffects,
        dispatcher: IExternalComputeDispatcher option,
        policy: ReconciliationPolicy,
        handleStore: IExternalHandleStore option ref
    ) =

    let jobStore = store :> IJobStore

    /// Set when the host begins stopping this companion. A manual fire offered
    /// after it is refused as `SchedulerStopping`, as the in-process default
    /// refuses one, rather than reaching a Quartz scheduler mid-shutdown.
    let mutable stopping = false

    /// Both `Schedule` overloads, once each has settled the registration's
    /// scope and how its tags are persisted. An idempotency key is claimed on
    /// `claim`, so a lock shared between replicas makes one key one job across
    /// them. This companion has no event store, so a new job is announced to
    /// nobody.
    let scheduleValidated (tagsFor: JobId -> Result<Map<string, string>, string>) (registration: JobRegistration) =
        SchedulerPolicy.scheduleClaimed
            claim
            jobStore
            handlers.IsRegistered
            (fun _ -> async.Return())
            tagsFor
            registration

    /// Fire a job now, whatever its trigger says, its next dispatch being
    /// `attempt`. Re-projects the definition first when Quartz has no job
    /// to fire — which is what a restart of an in-memory Quartz store
    /// leaves behind, and the one case where an otherwise-correct
    /// `TriggerOnce` would silently do nothing.
    ///
    /// The fire is a one-off trigger carrying the job's retry policy from
    /// `attempt` on, so a transient failure of a manual, event or
    /// continuation fire is retried as a cron fire's is. Quartz's own
    /// `TriggerJob` builds its one-off trigger with no retry policy.
    let fireNow (job: JobDefinition) (data: JobDataMap) (attempt: int) = async {
        let jobKey = QuartzMapping.jobKey job.ScopeId job.JobId
        let! exists = await (quartz.Exists jobKey)

        if not exists then
            do! store.Project job

        data.Add(QuartzDataKeys.JobId, job.JobId.ToString("N"))
        data.Add(QuartzDataKeys.ScopeId, job.ScopeId)

        let builder = TriggerBuilder.Create().ForJob(jobKey).UsingJobData(data).StartNow()

        let trigger =
            match QuartzMapping.retryPolicyAfter job.RetryPolicy attempt with
            | Some policy -> builder.WithRetryPolicy(policy).Build()
            | None -> builder.Build()

        let! _ = await (quartz.ScheduleJob trigger)
        ()
    }

    /// The external hand-off reconciliation pass and the push completion, the
    /// platform's own (`ExternalReconciliation`), over this companion's store,
    /// lock, effects and bound handle store, whose terminal claim makes a run
    /// that both a completion and a pass see resolve once. Read at each use,
    /// so a store bound after construction is the one claimed through. A
    /// retriable external failure continues its retry sequence by firing the
    /// job at the next attempt, as the in-process scheduler dispatches it there.
    let reconciliation () : ReconciliationDeps = {
        Store = jobStore
        Lock = claim
        Leases = JobLifecycle.LeasePolicy.defaults
        Effects = effects
        HandleStore = handleStore.Value
        ProgressSink = None
        Logger = logger
        Retry =
            fun job run next _ ->
                let data = JobDataMap()
                data.Add(QuartzDataKeys.TriggerSource, "event")
                data.Add(QuartzDataKeys.EventType, "_external-retry")
                data.Add(QuartzDataKeys.EventId, run.RunId.ToString())
                data.Add(QuartzDataKeys.Attempt, string next)

                Async.Start(
                    async {
                        try
                            do! fireNow job data next
                        with ex ->
                            logger.Warn
                                $"[QuartzJobScheduler] event=external_retry_fire_failed jobId={job.JobId} runId={run.RunId} attempt=%d{next}: {ex.Message}"
                    }
                )
    }

    let reconcile (perScopeCap: int) = async {
        match dispatcher with
        | None -> ()
        | Some dispatcher -> do! ExternalReconciliation.pass (reconciliation ()) dispatcher perScopeCap DateTime.UtcNow
    }

    /// The Quartz scheduler this companion drives. Read by the
    /// companion's health check and config validator; a deployment can
    /// also use it to inspect trigger state directly.
    member _.QuartzScheduler: IScheduler = quartz

    /// The projecting `IJobStore` this scheduler writes through. Register
    /// this — not the store it wraps — as the deployment's `IJobStore`,
    /// so a definition written by the Job API is projected onto Quartz
    /// exactly as one written by `Schedule`.
    member _.JobStore: QuartzJobStore = store

    /// The deployment settings this scheduler was composed with.
    member _.Config: QuartzConfig = quartzConfig

    /// Run one external hand-off reconciliation pass now, as the internal
    /// job does at each interval: poll every `AwaitingExternal` run's handle
    /// and drive the terminal ones to their status. A no-op when the
    /// companion was composed with no external compute dispatcher.
    member _.ReconcileAwaitingExternal() : Async<unit> = reconcile policy.PerScopeCap

    /// `ReconcileAwaitingExternal()`, resolving at most `perScopeCap` runs in
    /// each scope: the rest stay awaiting for the next pass.
    member _.ReconcileAwaitingExternal(perScopeCap: int) : Async<unit> = reconcile perScopeCap

    interface IJobScheduler with
        member _.RegisterHandler(name, handler) = handlers.Register(name, handler)

        /// Registration is a local dictionary write for this companion
        /// too — Quartz resolves handlers in-process through the
        /// registry, never over the network — so the async overload
        /// performs the same mutation and reports success.
        member _.RegisterHandlerAsync(name, handler) = async {
            handlers.Register(name, handler)
            return Ok()
        }

        // The typed overload registers under
        // `scope.ScopeId` and persists, as an opaque string on the
        // definition's tags, the token the platform's carrier issued for
        // the job. At a fire the dispatch asks the platform to redeem it
        // (`CarriedJobScope.ofDefinition`), so the handler runs under the
        // scope the scheduling request resolved to, across a restart when
        // composition has bound the deployment's carrier. This companion
        // never mints: it holds a string and the platform re-mints.
        member _.Schedule(scope: ResolvedScope, registration: JobRegistration) =
            let carrier = scopeCarrier.Value

            scheduleValidated (fun jobId -> CarriedJobScope.stamp carrier scope jobId registration.Tags) {
                registration with
                    ScopeId = scope.ScopeId
            }

        // The string overload strips the reserved prefix, so a registration
        // (which may have arrived over the wire) cannot present a token.
        member _.Schedule(registration: JobRegistration) =
            let stripped = CarriedJobScope.strip registration.Tags
            scheduleValidated (fun _ -> Ok stripped) registration

        // Written through the projecting store, which is what removes the
        // Quartz trigger on `Disable` / `Cancel` and restores it on `Enable`,
        // so the schedule and the record never disagree about whether a job
        // should fire.
        member _.Cancel(scopeId, jobId) = async {
            let! written = SchedulerPolicy.setStatus jobStore scopeId jobId Cancelled
            return Result.mapError JobTransitionError.StoreFailed written
        }

        member _.Disable(scopeId, jobId) = async {
            let! written = SchedulerPolicy.setStatus jobStore scopeId jobId Disabled
            return Result.mapError JobTransitionError.StoreFailed written
        }

        member _.Enable(scopeId, jobId) = async {
            let! written = SchedulerPolicy.setStatus jobStore scopeId jobId Active
            return Result.mapError JobTransitionError.StoreFailed written
        }

        member _.Get(scopeId, jobId) = jobStore.Get(scopeId, jobId)

        member _.ListJobs(scopeId) = jobStore.ListJobs scopeId

        member _.ListJobsUnderKey(scopeId, handler, shardKey) =
            jobStore.ListJobsUnderKey(scopeId, handler, shardKey)

        member _.GetRecentRuns(scopeId, jobId, count) =
            jobStore.GetRecentRuns(scopeId, jobId, min count MaxRunsPerJob)

        member _.TriggerOnce(scopeId, jobId, byUserId) = async {
            match! SchedulerPolicy.triggerable jobStore scopeId jobId with
            | Error refusal -> return Error refusal
            | Ok _ when stopping -> return Error TriggerError.SchedulerStopping
            | Ok job ->
                try
                    let data = JobDataMap()
                    data.Add(QuartzDataKeys.TriggerSource, "manual")

                    data.Add(
                        QuartzDataKeys.UserId,
                        (if String.IsNullOrWhiteSpace byUserId.Value then
                             SchedulerUserId
                         else
                             byUserId.Value)
                    )

                    do! fireNow job data 1
                    return Ok()
                with ex ->
                    return Error(TriggerError.DispatchRefused $"Quartz refused the manual fire: {ex.Message}")
        }

        member _.NotifyEventWritten(scopeId, eventType, eventId) = async {
            let! matches = SchedulerPolicy.eventTriggered jobStore scopeId eventType

            for job in matches do
                try
                    let data = JobDataMap()
                    data.Add(QuartzDataKeys.TriggerSource, "event")
                    data.Add(QuartzDataKeys.EventType, eventType)
                    data.Add(QuartzDataKeys.EventId, eventId.ToString())
                    do! fireNow job data 1
                with ex ->
                    logger.Warn
                        $"[QuartzJobScheduler] event=event_fire_failed jobId={job.JobId} eventType=%s{eventType}: {ex.Message}"
        }

    // Composition binds the deployment's carrier; the dispatch
    // context holds the same cell, so a fire redeems through it.
    interface IScopeCarrierBinding with
        member _.BindScopeCarrier(carrier) = scopeCarrier.Value <- carrier

    // Composition asks, because it adopts this companion rather than
    // building it: only `createWithExternalCompute` reconciles.
    interface IExternalHandOffReconciler with
        member _.ReconcilesExternalHandOffs = dispatcher.IsSome

    // A push completion takes the in-process scheduler's path: the job's
    // lease, the re-read under it, and the one terminal claim the
    // reconciliation pass also goes through.
    interface IExternalCompletionSink with
        member _.ResolveExternal(handle: ExternalHandle, jobRunId: Guid, outcome: ExternalOutcome) =
            ExternalReconciliation.resolve (reconciliation ()) handle jobRunId outcome

    // Composition binds the deployment's handle store before the host starts
    // the companion; the dispatch context holds the same cell, so every
    // hand-off after it is registered and can be completed by push.
    interface IExternalCompletionBinding with
        member _.BindExternalHandleStore(store) = handleStore.Value <- Some store

    // Re-issue a job's token through the platform's one re-issue
    // (`CarriedJobScope.reissue`), written through the projecting store like
    // every other definition change. The Quartz trigger is untouched: the
    // token rides the definition, and a fire redeems whatever it carries.
    interface IJobScopeReissue with
        member _.ReissueScope(scope, scopeId, jobId) = async {
            if not (CarriedJobScope.owns scope scopeId) then
                return Error(ScopeReissueError.ScopeDoesNotOwnJob(scope.ScopeId, scopeId))
            else
                match! jobStore.Get(scopeId, jobId) with
                | None -> return Error(ScopeReissueError.JobNotFound(scopeId, jobId))
                | Some job ->
                    match CarriedJobScope.reissue scopeCarrier.Value scope job with
                    | Error e -> return Error e
                    | Ok updated ->
                        match! Async.Catch(jobStore.Update updated) with
                        | Choice1Of2(Ok()) -> return Ok()
                        | Choice1Of2(Error error) ->
                            return Error(ScopeReissueError.Failed(JobStoreError.describe error))
                        | Choice2Of2 ex -> return Error(ScopeReissueError.Failed ex.Message)
        }

    interface IHostedService with
        member _.StartAsync(cancellationToken) =
            let work = async {
                if quartzConfig.StartScheduler then
                    do! awaitVoid (quartz.Start cancellationToken)

                    logger.Info
                        $"[QuartzJobScheduler] event=started scheduler=%s{quartzConfig.SchedulerName} maxConcurrency={quartzConfig.MaxConcurrency}"
                else
                    do! awaitVoid (quartz.Standby cancellationToken)

                    logger.Info
                        $"[QuartzJobScheduler] event=standby scheduler=%s{quartzConfig.SchedulerName} — QuartzConfig.StartScheduler is false, so this process schedules and queries jobs but fires none."
            }

            Async.StartAsTask(work, cancellationToken = cancellationToken) :> Task

        member _.StopAsync(cancellationToken) =
            stopping <- true

            let work = async {
                try
                    do! awaitVoid (quartz.Shutdown(false, cancellationToken))
                with ex ->
                    logger.Warn $"[QuartzJobScheduler] event=shutdown_failed: {ex.Message}"
            }

            Async.StartAsTask(work, cancellationToken = cancellationToken) :> Task

[<RequireQualifiedAccess>]
module QuartzJobScheduler =

    /// Build the Quartz scheduler this companion drives: Quartz's own
    /// in-memory store, the configured thread pool and misfire
    /// threshold, the dispatch adapter registered in the scheduler's own
    /// service container so every fire resolves it by type, and whatever
    /// else `configure` asks for. Not started — the `IHostedService`
    /// start does that, honouring `QuartzConfig.StartScheduler`.
    let private buildSchedulerWith
        (context: QuartzDispatchContext)
        (pass: QuartzReconciliationPass)
        (quartzConfig: QuartzConfig)
        (configure: IQuartzBuilder -> unit)
        : Async<IScheduler> =
        async {
            let builder =
                QuartzSchedulerBuilder.Create(fun (b: IQuartzBuilder) ->
                    b.ConfigureScheduler(fun options -> options.InstanceName <- quartzConfig.SchedulerName)
                    |> ignore

                    b.UseInMemoryStore(fun options -> options.MisfireThreshold <- quartzConfig.MisfireThreshold)
                    |> ignore

                    b.UseDefaultThreadPool(max 1 quartzConfig.MaxConcurrency) |> ignore

                    // The adapter is resolved from the scheduler's own
                    // container on every fire, which is what makes it a
                    // thin per-invocation instance over a singleton
                    // context rather than captured state.
                    b.Services.AddSingleton<QuartzDispatchContext>(context) |> ignore
                    b.Services.AddTransient<QuartzDispatchJob>() |> ignore
                    b.Services.AddSingleton<QuartzReconciliationPass>(pass) |> ignore
                    b.Services.AddTransient<QuartzReconciliationJob>() |> ignore

                    configure b)

            return! await (builder.BuildScheduler())
        }

    /// Register the internal job that runs the reconciliation pass every
    /// `cadence`, its first run one interval after now. Replacing, so a node of
    /// a clustered persistent store that starts again does not add a second.
    let private scheduleReconciliation (quartz: IScheduler) (cadence: TimeSpan) = async {
        let detail =
            JobBuilder
                .Create<QuartzReconciliationJob>()
                .WithIdentity(reconciliationJobKey)
                .WithDescription("external compute hand-off reconciliation")
                .StoreDurably(true)
                .Build()

        let trigger =
            TriggerBuilder
                .Create()
                .WithIdentity(reconciliationJobKey.Name, ReservedGroup)
                .ForJob(reconciliationJobKey)
                .StartAt(DateTimeOffset.UtcNow + cadence)
                .WithSimpleSchedule(fun schedule ->
                    schedule
                        .WithInterval(cadence)
                        .RepeatForever()
                        .WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount)
                    |> ignore)
                .Build()

        let! _ = await (quartz.ScheduleJob(detail, trigger, ScheduleJobOptions.Replacing))
        ()
    }

    /// Every factory below: the companion, and the internal reconciliation job
    /// only when a dispatcher is composed (GP 13).
    let private build
        (external: (IExternalComputeDispatcher * ReconciliationPolicy) option)
        (distributedLock: IDistributedLock)
        (configure: IQuartzBuilder -> unit)
        (inner: IJobStore)
        (notificationChannel: INotificationChannel)
        (config: ServerConfig)
        (quartzConfig: QuartzConfig)
        (logger: ILogger)
        : Async<QuartzJobScheduler> =
        async {
            let handlers = QuartzHandlerRegistry()

            // This companion's own carrier until composition
            // binds the deployment's (`IScopeCarrierBinding`).
            let scopeCarrier = ref (ScopeCarrier.ephemeral ())

            // No handle store until composition binds one
            // (`IExternalCompletionBinding`): until then a hand-off resolves
            // by the reconciliation poll alone.
            let handleStore = ref None

            let context: QuartzDispatchContext = {
                Store = inner
                Handlers = handlers
                NotificationChannel = notificationChannel
                Config = config
                Logger = logger
                ScopeCarrier = scopeCarrier
                Dispatcher = external |> Option.map fst
                HandleStore = handleStore
            }

            let pass = QuartzReconciliationPass()
            let! quartz = buildSchedulerWith context pass quartzConfig configure
            let store = QuartzJobStore.create inner quartz logger

            let policy =
                external |> Option.map snd |> Option.defaultValue ReconciliationPolicy.defaults

            let scheduler =
                QuartzJobScheduler(
                    quartz,
                    store,
                    handlers,
                    quartzConfig,
                    config,
                    logger,
                    scopeCarrier,
                    distributedLock,
                    dispatchEffects context,
                    external |> Option.map fst,
                    policy,
                    handleStore
                )

            match external with
            | None -> ()
            | Some _ ->
                pass.Bind(fun () -> scheduler.ReconcileAwaitingExternal())
                do! scheduleReconciliation quartz policy.Cadence

            return scheduler
        }

    /// `createWithLock`, with the deployment's external compute backend: a
    /// handler's `JobResult.HandedOff` is reconciled by the platform's own pass,
    /// which an internal Quartz job runs every `policy.Cadence`, resolving at
    /// most `policy.PerScopeCap` runs per scope each time. The job sits in
    /// `ReservedGroup` and never appears in `ListJobs`.
    let createWithExternalCompute
        (dispatcher: IExternalComputeDispatcher)
        (policy: ReconciliationPolicy)
        (distributedLock: IDistributedLock)
        (configure: IQuartzBuilder -> unit)
        (inner: IJobStore)
        (notificationChannel: INotificationChannel)
        (config: ServerConfig)
        (quartzConfig: QuartzConfig)
        (logger: ILogger)
        : Async<QuartzJobScheduler> =
        build (Some(dispatcher, policy)) distributedLock configure inner notificationChannel config quartzConfig logger

    /// `createWith`, claiming each idempotency key `Schedule` is handed on
    /// `distributedLock`. A deployment running replicas over a shared job
    /// store passes its shared lock (the one `ServerApp.withDistributedLock`
    /// composes), so two replicas presenting one key at once leave one job.
    let createWithLock
        (distributedLock: IDistributedLock)
        (configure: IQuartzBuilder -> unit)
        (inner: IJobStore)
        (notificationChannel: INotificationChannel)
        (config: ServerConfig)
        (quartzConfig: QuartzConfig)
        (logger: ILogger)
        : Async<QuartzJobScheduler> =
        build None distributedLock configure inner notificationChannel config quartzConfig logger

    /// Compose the whole companion over a Quartz scheduler this function
    /// builds: the projecting store over `inner`, and the
    /// `IJobScheduler` that drives both. An idempotency key is claimed on the
    /// process-wide in-process lock, which excludes nothing across replicas;
    /// `createWithLock` takes a shared one.
    ///
    /// `configure` is the seam for a deployment that needs more of
    /// Quartz than the defaults — a persistent or clustered ADO store
    /// (`UsePersistentStore`), listeners, plugins. In Quartz those are
    /// CONFIGURATION, not a second implementation, which is why this
    /// companion ships one scheduler type rather than one per store.
    let createWith
        (configure: IQuartzBuilder -> unit)
        (inner: IJobStore)
        (notificationChannel: INotificationChannel)
        (config: ServerConfig)
        (quartzConfig: QuartzConfig)
        (logger: ILogger)
        : Async<QuartzJobScheduler> =
        createWithLock InProcessDistributedLock.shared configure inner notificationChannel config quartzConfig logger

    /// Compose the companion with Quartz's defaults — the in-memory job
    /// store, the configured thread pool, nothing else. The call a
    /// deployment makes before `ServerApp.run`, registering the result
    /// as the `IJobScheduler` instance `ComposeJobs` adopts when
    /// `ServerConfig.JobScheduler = QuartzJobScheduler`.
    let create
        (inner: IJobStore)
        (notificationChannel: INotificationChannel)
        (config: ServerConfig)
        (quartzConfig: QuartzConfig)
        (logger: ILogger)
        : Async<QuartzJobScheduler> =
        createWith ignore inner notificationChannel config quartzConfig logger