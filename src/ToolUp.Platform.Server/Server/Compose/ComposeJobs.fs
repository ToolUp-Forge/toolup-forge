module ToolUp.Platform.Compose.ComposeJobs

open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Audit.IDataExporter
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Jobs.WebhookDispatcher
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit

// ─── compose phase: jobs, webhooks, data ingestion, OAuth refresher ──
//
// The "jobs" cluster in compose covers the substrate values whose
// natural shape is "background work scheduled against IJobScheduler":
//
//   - Webhook subsystem (delivery is a job-shaped retry loop). Builds
//     `IWebhookRegistry` / `IWebhookDeliveryLog` / `IWebhookDispatcher`
//     and the event-store decorator (`HookedEventStore`) that flows
//     emitted events into webhook fan-out.
//   - Event-store decorator chain. Wraps the post-webhook event store
//     with `JobNotifyEventStore` when a scheduler is configured so
//     writes trigger `OnEvent` job dispatch.
//   - Job scheduler. Registers `IJobStore` + `IJobScheduler` + the
//     in-process scheduler hosted service when
//     `JobScheduler = InProcessJobScheduler`.
//   - Data ingestion. Registers `IDataSourceConfigStore` +
//     `IDataIngestor` + OAuth state-store substrate +
//     OAuth flow validator + OAuth state-store instance validator.
//   - OAuth token refresher. Registers `IOAuthTokenRefresher` +
//     `OAuthRefreshJobHandler` with the scheduler + a hosted-service
//     `Recover` call at startup.
//
// Each step takes the substrate values compose resolved and returns what
// the rest of compose needs.

/// Build the webhook subsystem. Returns `None` when
/// `Webhooks = FeatureMode.Disabled` — no dispatcher BackgroundService, no
/// `HookedEventStore` decorator, no `IWebhookRegistry` /
/// `IWebhookDeliveryLog` / `IWebhookDispatcher` DI services. The
/// lightweight default carries zero webhook overhead.
///
/// `rateLimiterLookup` is a thunk that reads the eventual
/// `IRateLimiter` from a mutable cell populated later in `compose`
/// (chicken-and-egg break: the dispatcher constructs before the
/// limiter, but only invokes `Wait` at request time, by which point the
/// cell holds the configured limiter).
///
/// `distributedLock` is the deployment's composed lock (resolved by
/// `compose` before any subsystem is built), so the failure-state lease
/// excludes across replicas whenever the deployment composed a shared one.
let buildWebhookSubsystem
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (effectiveInnerEventStore: IEventStore)
    (resolvedLogger: ILogger)
    (resolvedActivitySink: IActivitySink)
    (secretStore: Secrets.ISecretStore)
    (rateLimiterLookup: unit -> IRateLimiter)
    (distributedLock: IDistributedLock)
    : (IWebhookRegistry * IWebhookDeliveryLog * WebhookDispatcher.WebhookDispatcherService * IEventStore) option =
    match config.Webhooks with
    | FeatureMode.Disabled -> None
    | FeatureMode.Enabled ->
        // The CONCRETE registry, so the post-channel wiring
        // step below (`wireWebhookRegistryToNotificationChannel`) can
        // reach `WireToChannel` by type test. The returned tuple still
        // carries it as `IWebhookRegistry`, so nothing downstream sees a
        // signature change. The logger carries the unwired-rotation
        // warning.
        let registry =
            WebhookRegistry.createRegistryInstance resolvedBlobStorage resolvedLogger :> IWebhookRegistry

        let deliveryLog = WebhookRegistry.createDeliveryLog resolvedBlobStorage

        // Opt-in one-shot secret-at-rest migration. Runs
        // synchronously at compose (before preflight) so a deployment
        // upgrading from a version that stored secrets inline can move plaintext secrets
        // into ISecretStore and pass the WebhookSecretAtRestValidator on
        // the same boot. Idempotent — a no-op once every blob is
        // migrated (GP 11/13: default off, byte-for-byte unchanged unless
        // the flag is set).
        if config.MigrateWebhookSecretsAtRest then
            WebhookSecretMigration.migrate resolvedBlobStorage secretStore resolvedLogger
            |> Async.RunSynchronously
            |> ignore

        // Same SSRF allowlist the registration-time guard uses
        // (WebhookApiHandler) — threaded into the dispatcher so delivery-time
        // re-validation honours operator-allowlisted internal hosts too.
        let urlPolicy: WebhookUrlValidator.WebhookUrlPolicy = {
            AllowedHosts = config.SecurityPosture.WebhookUrlAllowedHosts
        }

        // The delivery transport follows no redirect and connects only to an
        // address its own connect step classified, under the same allowlist:
        // the URL check above cannot see what DNS answers the socket.
        let httpClient =
            new System.Net.Http.HttpClient(WebhookUrlValidator.deliveryHandler urlPolicy resolvedLogger)

        let dispatcher =
            WebhookDispatcher.create
                {
                    Registry = registry
                    DeliveryLog = deliveryLog
                    EventStore = effectiveInnerEventStore
                    HttpClient = httpClient
                    RetryPolicy = WebhookRetryPolicy.defaults
                    Logger = resolvedLogger
                    ActivitySink = resolvedActivitySink
                    SecretStore = secretStore
                    GetRateLimiter = rateLimiterLookup
                    UrlPolicy = urlPolicy
                }
                {
                    WebhookDispatcher.WebhookOptions.defaults with
                        DistributedLock = Some distributedLock
                }

        // Wrap the inner event store so every event written through the
        // DI-registered `IEventStore` triggers webhook fan-out. The
        // dispatcher itself holds `effectiveInnerEventStore` (above) so
        // its own audit writes don't re-enter the webhook hook but DO
        // flow through the audit-replication decorator if registered.
        let hookedStore: IEventStore =
            HookedEventStore.HookedEventStore(effectiveInnerEventStore, dispatcher :> IWebhookDispatcher) :> _

        Some(registry, deliveryLog, dispatcher, hookedStore)

/// Stable id for the webhook signing-secret rotation fanout capability
/// in the degraded-capability registry. Referenced by
/// both the `Register` (failure) and `Clear` (success) paths below.
[<Literal>]
let WebhookSecretRotationFanoutCapability = "webhook-secret-rotation-fanout"

/// Wire the webhook registry to the cross-process
/// notification channel so a signing-secret rotation invalidates sibling
/// instances' cached secret material instead of leaving them signing with
/// the superseded value until they restart.
///
/// Runs AFTER the `INotificationChannel` is resolved, which is later in
/// compose than `buildWebhookSubsystem` — hence a separate step rather
/// than a constructor argument, mirroring
/// `ComposeEncryption.wirePerScopeResolverToNotificationChannel`. The
/// registry arrives as `IWebhookRegistry`; the type test recovers the
/// concrete instance the same way the resolver wiring does, so no
/// upstream signature changes.
///
/// Best-effort: a network glitch on subscribe must not crash compose —
/// the registry still functions, single-instance. But the failure is not
/// silent: it logs `Error` and registers a degraded-capability entry
/// naming the consequence, so an operator alerting on a non-empty
/// `/health` degraded set sees it. A successful wire clears any stale
/// entry (idempotent no-op on a clean boot).
let wireWebhookRegistryToNotificationChannel
    (webhookSubsystem:
        (IWebhookRegistry * IWebhookDeliveryLog * WebhookDispatcher.WebhookDispatcherService * IEventStore) option)
    (secretStore: Secrets.ISecretStore)
    (resolvedNotificationChannel: INotificationChannel)
    (degradedCapabilities: DegradedCapabilities.DegradedCapabilityRegistry)
    (logger: ILogger)
    : unit =
    match webhookSubsystem with
    | Some(:? WebhookRegistry.BlobWebhookRegistry as blobRegistry, _, _, _) ->
        try
            blobRegistry.WireToChannel(resolvedNotificationChannel, secretStore)
            |> Async.RunSynchronously

            degradedCapabilities.Clear WebhookSecretRotationFanoutCapability
        with ex ->
            logger.Error(
                "[ComposeJobs] event=webhook_secret_rotation_subscribe_failed "
                + "impact=rotated-signing-secret-not-picked-up-by-other-instances-until-restart",
                Some ex
            )

            degradedCapabilities.Register {
                Capability = WebhookSecretRotationFanoutCapability
                DegradedSince = System.DateTimeOffset.UtcNow
                Reason =
                    sprintf
                        "The webhook registry failed to subscribe to the notification channel at compose: %s"
                        ex.Message
                Impact =
                    "A webhook signing secret rotated on any instance is not picked up by the OTHER instances "
                    + "until their processes restart — a caching ISecretStore has no TTL, so the stale read never "
                    + "expires on its own. Those instances keep signing deliveries with the superseded secret, and "
                    + "a receiver updated to the new secret rejects them as INAUTHENTIC rather than as stale. "
                    + "Single-instance deployments are unaffected."
                Remediation =
                    "Check the distributed notification channel (e.g. Redis) connectivity/auth, then restart this "
                    + "instance to re-subscribe. Verify with a secret rotation on one instance and a delivery from "
                    + "another. Single-instance deployments can ignore this entry."
            }
    | _ -> ()

/// Apply the post-webhook decorator chain to land on the final
/// `IEventStore` registered in DI. Decorator order:
///   - With webhooks + job scheduler: `JobNotify -> WebhookHooked -> Inner`
///   - With webhooks only:            `WebhookHooked -> Inner`
///   - With job scheduler only:       `JobNotify -> Inner`
///   - Lightweight default:           `Inner` (no decorators)
let applyEventStoreDecorators
    (config: ServerConfig)
    (effectiveInnerEventStore: IEventStore)
    (webhookSubsystem:
        (IWebhookRegistry * IWebhookDeliveryLog * WebhookDispatcher.WebhookDispatcherService * IEventStore) option)
    (jobSchedulerLookup: unit -> IJobScheduler option)
    (jobTriggerWatermark: JobTriggerWatermark.JobTriggerWatermark option)
    : IEventStore =
    let eventStoreAfterWebhooks: IEventStore =
        match webhookSubsystem with
        | None -> effectiveInnerEventStore
        | Some(_, _, _, hooked) -> hooked

    match config.JobScheduler with
    | NoJobScheduler -> eventStoreAfterWebhooks
    // Event-triggered jobs need the notify wrapper under
    // every scheduler mode: it is what turns an `IEventStore` write into
    // `IJobScheduler.NotifyEventWritten`, and both implementations
    // consume that call.
    | InProcessJobScheduler
    | QuartzJobScheduler _ ->
        // The same watermark instance the scheduler scans
        // against; the notify-wrapper advances it after each live
        // dispatch. `None` when `EventTriggerCatchUp` is off.
        JobNotifyEventStore.JobNotifyEventStore(
            eventStoreAfterWebhooks,
            jobSchedulerLookup,
            ?watermark = jobTriggerWatermark
        )
        :> _

/// Webhook DI registrations are conditional on
/// `ServerConfig.Webhooks`. `FeatureMode.Disabled` skips all four (registry,
/// delivery log, dispatcher interface, dispatcher hosted-service) so the
/// lightweight default registers zero webhook services.
///
/// When `ServerConfig.ServerlessHost = ServerlessHost`, the
/// dispatcher's `IHostedService` is NOT registered. The DI singletons
/// (registry, delivery log, dispatcher object) still register so a
/// sibling worker silo can resolve them through the same composition
/// or admin routes can list subscriptions. Outbound webhook delivery
/// itself is performed by the sibling worker silo (`ProcessProfile =
/// WorkerOnly`) or skipped entirely for serverless deployments that
/// don't need outbound webhooks.
let registerWebhookSubsystem
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (webhookSubsystem:
        (IWebhookRegistry * IWebhookDeliveryLog * WebhookDispatcher.WebhookDispatcherService * IEventStore) option)
    : unit =
    match webhookSubsystem with
    | None -> ()
    | Some(registry, deliveryLog, dispatcher, _hookedStore) ->
        services
            .AddSingleton<IWebhookRegistry>(registry)
            .AddSingleton<IWebhookDeliveryLog>(deliveryLog)
            .AddSingleton<IWebhookDispatcher>(dispatcher :> IWebhookDispatcher)
        |> ignore

        // Refuse startup if any persisted subscription still
        // carries a plaintext signing secret inline (a half-migrated or
        // tampered deployment). Security-class, scoped to webhooks being
        // active.
        services.AddSingleton<ConfigValidation.IConfigValidator>(
            WebhookSecretValidator.WebhookSecretAtRestValidator(resolvedBlobStorage)
            :> ConfigValidation.IConfigValidator
        )
        |> ignore

        // Shared, outbound work: one of the two dispatchers a DispatcherOnly
        // silo exists to isolate.
        Hosting.register
            services
            (BackgroundUnit.ofInstance "webhook-dispatcher" SharedWork dispatcher
             |> BackgroundUnit.outbound)
        |> ignore

/// Find the deployment's own `IExternalComputeDispatcher` in
/// the service collection, so the job scheduler can reconcile
/// `JobResult.HandedOff` runs against it.
///
/// `None` for `FeatureMode.Disabled` (the default) is the load-bearing case:
/// it leaves the reconciliation pass switched off entirely for every
/// deployment that composes no backend, rather than switched on against a
/// `NoExternalComputeDispatcher` that could only ever report the empty set
/// — one index listing per scope per minute, forever, to learn nothing
/// (GP 13).
///
/// **A factory-registered dispatcher is not introspectable, and is
/// therefore not found.** `ImplementationFactory` cannot be invoked here
/// (the provider is not built yet, and invoking it would construct a
/// second instance), so the same best-effort shape
/// `IdempotencyStoreInstanceValidator` uses applies: instance
/// registrations are seen, factory registrations are not. That would
/// otherwise fail *silently* — the deployment sets
/// `FeatureMode.Enabled`, hands off successfully, and no reconciliation
/// ever runs, so every external run waits forever with nothing reporting
/// why. So the miss is warned about explicitly, naming both remedies.
let private tryResolveExternalDispatcher
    (services: IServiceCollection)
    (config: ServerConfig)
    (logger: ILogger)
    : IExternalComputeDispatcher option =
    match config.ExternalCompute with
    | FeatureMode.Disabled -> None
    | FeatureMode.Enabled ->
        let found =
            services
            |> Seq.tryPick (fun d ->
                if
                    not (isNull d.ServiceType)
                    && d.ServiceType = typeof<IExternalComputeDispatcher>
                    // Reading ImplementationInstance on a keyed descriptor
                    // throws; forge composes none for this seam.
                    && not d.IsKeyedService
                then
                    match d.ImplementationInstance with
                    | :? IExternalComputeDispatcher as instance -> Some instance
                    | _ -> None
                else
                    None)

        match found with
        | Some _ -> found
        | None ->
            logger.Warn
                "[ComposeJobs] event=external_dispatcher_not_introspectable ServerConfig.ExternalCompute = FeatureMode.Enabled but no instance-registered IExternalComputeDispatcher was found in the service collection, so the job scheduler's external hand-off reconciliation is DISABLED — a handler returning JobResult.HandedOff would leave its run AwaitingExternal forever. Register the dispatcher as an instance (services.AddSingleton<IExternalComputeDispatcher>(myDispatcher)) rather than a factory, or construct the scheduler yourself with JobScheduler.create deps { SchedulerOptions.defaults with ExternalDispatcher = Some dispatcher }."

            None

/// The external-handle store behind the completion-callback
/// ingress: handle-to-run routing, the callback secret's hash, and the
/// atomic `MarkTerminal` gate that makes callback-vs-poll exactly-once.
///
/// `None` for `FeatureMode.Disabled` (the default) — nothing can be
/// outstanding, so there is nothing to store and no blob layout to create
/// (GP 13). `None` also when the deployment opted in but its blob backend
/// cannot do conditional writes, and that arm is the interesting one:
///
/// **The fallback is polling, never a racy gate.** The obvious
/// alternative — hand back an `InMemoryExternalHandleStore` so the
/// endpoint at least works — would give a multi-replica deployment a
/// per-replica gate, and a per-replica gate lets a callback on replica A
/// and a poll on replica B both win. That resolves one unit of work twice
/// while reporting itself as protected, which is worse than not having
/// the feature. So a backend without conditional writes gets no handle
/// store, no callback ingress that can authenticate, and the reconciliation
/// poll it already had — with the shortfall named in a warning
/// rather than inferred from a 503 later.
let private tryResolveExternalHandleStore
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (logger: ILogger)
    : IExternalHandleStore option =
    match config.ExternalCompute with
    | FeatureMode.Disabled -> None
    | FeatureMode.Enabled ->
        match BlobExternalHandleStore.TryCreate resolvedBlobStorage with
        | Some store -> Some store
        | None ->
            logger.Warn
                "[ComposeJobs] event=external_handle_store_unavailable ServerConfig.ExternalCompute = FeatureMode.Enabled but the composed IBlobStorage does not implement IConditionalBlobStorage, so no durable external-handle store could be built. Completion callbacks (POST /_platform/external-compute/callback) will answer 503 and every external hand-off will resolve by the reconciliation poll instead — correct, just slower. Compose a blob backend with conditional-write support (the local, Azure, S3 and GCS backends all have it) to enable push resolution."

            None

/// Find an INSTANCE-registered singleton of `'T` in the
/// service collection, before anything is built.
///
/// This is the seam a scheduler companion arrives through. The SDK core
/// takes no dependency on any companion package (GP 1), so
/// `ComposeJobs` cannot construct a Quartz scheduler; the deployment
/// constructs it and registers the instance, and compose ADOPTS it. Same
/// shape, and the same one caveat, as `tryResolveExternalDispatcher`
/// above: a FACTORY registration is invisible here, because a factory
/// cannot be invoked without building the provider. A companion
/// registers an instance.
///
/// The ONE probe for an instance-registered `'T` (multi-registration is
/// how `IOAuthCredentialFlow` is wired). A keyed descriptor is not the
/// unkeyed registration being looked for, so it is skipped for every
/// caller.
let private registeredInstances<'T when 'T: not struct> (services: IServiceCollection) : 'T list =
    services
    |> Seq.choose (fun descriptor ->
        if
            not (isNull descriptor.ServiceType)
            && descriptor.ServiceType = typeof<'T>
            && not descriptor.IsKeyedService
        then
            match descriptor.ImplementationInstance with
            | :? 'T as instance -> Some instance
            | _ -> None
        else
            None)
    |> List.ofSeq

/// The first instance-registered `'T`, per `registeredInstances`.
let private tryRegisteredInstance<'T when 'T: not struct> (services: IServiceCollection) : 'T option =
    registeredInstances<'T> services |> List.tryHead

/// Bind the deployment's `ScopeCarrier` (registered as an instance beside
/// its DataProtection key ring) into an ADOPTED companion scheduler that
/// carries scopes. The in-process scheduler takes the carrier at
/// construction (`SchedulerOptions.ScopeCarrier`); a companion compose did
/// not construct can only be bound after the fact. A scheduler that is not
/// an `IScopeCarrierBinding`, or a composition with no carrier, is left as
/// it was.
let private bindScopeCarrier (services: IServiceCollection) (scheduler: obj) : unit =
    match scheduler, tryRegisteredInstance<ScopeCarrier> services with
    | (:? IScopeCarrierBinding as binding), Some carrier -> binding.BindScopeCarrier carrier
    | _ -> ()

/// The scheduler's unit of background work: shared, because the job store
/// is shared and the cron tick is an election over the composed lock, so a
/// worker silo runs it for every silo. `JobApiHandler` can still schedule
/// jobs through `IJobStore` on a silo that does not run it.
let private schedulerUnit (scheduler: Microsoft.Extensions.Hosting.IHostedService) : BackgroundUnit =
    BackgroundUnit.ofInstance "job-scheduler" SharedWork scheduler

/// Opt-in job scheduler. `NoJobScheduler` (default) skips
/// registration entirely — no `IJobStore`, no `IJobScheduler`, no
/// scheduler tick, no `_platform/jobs/` blob layout. Apps that resolve
/// `IJobScheduler` from DI then receive `null` and must handle absence
/// explicitly.
///
/// `blobJobStore` is the store compose built for the `InProcessJobScheduler`
/// case (the MaintenanceApi and `/dev/inspect` hold the same instance).
/// The scheduler stage binds `jobScheduler`, so writes through the
/// notify-wrapper — dormant until then — see the scheduler and dispatch
/// `OnEvent` triggers.
let registerJobScheduler
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (eventStore: IEventStore)
    (resolvedNotificationChannel: INotificationChannel)
    (resolvedLogger: ILogger)
    (resolvedActivitySink: IActivitySink)
    (blobJobStore: JobStore.BlobJobStore option)
    (jobScheduler: LateBound<IJobScheduler option>)
    (jobTriggerWatermark: JobTriggerWatermark.JobTriggerWatermark option)
    (distributedLock: IDistributedLock)
    : IJobScheduler option =
    match config.JobScheduler with
    | NoJobScheduler -> None
    | InProcessJobScheduler ->
        let blobJobStore =
            blobJobStore
            |> Option.defaultWith (fun () -> JobStore.BlobJobStore(resolvedBlobStorage, eventStore))

        let jobStore = blobJobStore :> IJobStore

        // The deployment's external-compute backend, when it composed one.
        // `None` keeps the reconciliation pass off.
        let externalDispatcher = tryResolveExternalDispatcher services config resolvedLogger

        // The handle store behind the completion-callback ingress,
        // registered in DI (not merely handed to the scheduler) because the
        // ingress handler resolves it per request.
        let externalHandleStore =
            tryResolveExternalHandleStore config resolvedBlobStorage resolvedLogger

        externalHandleStore
        |> Option.iter (fun store -> services.AddSingleton<IExternalHandleStore>(store) |> ignore)

        let deps: JobScheduler.SchedulerDeps = {
            Store = jobStore
            EventStore = eventStore
            NotificationChannel = resolvedNotificationChannel
            Config = config
            Logger = resolvedLogger
            ActivitySink = resolvedActivitySink
        }

        // Each optional collaborator is a field of one options record: the
        // backend, its handle store (meaningful only beside a backend), the
        // shared trigger watermark (catch-up), the progress sink, the
        // composed lock and the deployment's scope carrier.
        let scheduler =
            JobScheduler.create deps {
                TriggerWatermark = jobTriggerWatermark
                DistributedLock = Some distributedLock
                ExternalDispatcher = externalDispatcher
                ExternalHandleStore = externalDispatcher |> Option.bind (fun _ -> externalHandleStore)
                ProgressSink = JobScheduler.progressSinkFor deps
                ScopeCarrier = tryRegisteredInstance<ScopeCarrier> services
            }

        jobScheduler.Bind(Some(scheduler :> IJobScheduler))

        services.AddSingleton<IJobStore>(jobStore) |> ignore
        services.AddSingleton<IJobScheduler>(scheduler :> IJobScheduler) |> ignore
        services.AddSingleton<JobScheduler.InProcessJobScheduler>(scheduler) |> ignore

        // The progress sink, registered ONLY when the deployment opted in
        // (`JobProgress = FeatureMode.Enabled`), and the scheduler's own
        // instance, so DI and the scheduler share one per-job rate-limit
        // window. Nothing is registered under `FeatureMode.Disabled`: a resolvable
        // no-op sink would invite consumer code to report against a
        // deployment that asked for none (GP 13).
        scheduler.ProgressSink
        |> Option.iter (fun sink -> services.AddSingleton<IJobProgressSink>(sink) |> ignore)

        // The seam the completion-callback ingress drives a run through.
        // Registered only when a handle store exists: with none
        // there is no way to authenticate or route a callback, so a
        // registered sink would be a surface nothing can reach (GP 13).
        if externalHandleStore.IsSome then
            services.AddSingleton<IExternalCompletionSink>(scheduler :> IExternalCompletionSink)
            |> ignore

        // The scheduler as the deployment's `IJobSchedulerTelemetry` source,
        // and the `/dev/inspect` Job scheduler panel over it.
        services.AddSingleton<IJobSchedulerTelemetry>(scheduler :> IJobSchedulerTelemetry)
        |> ignore

        services.AddSingleton<IDevDiagnosticsContributor>(
            JobSchedulerDiagnosticsContributor.JobSchedulerDiagnosticsContributor(scheduler :> IJobSchedulerTelemetry)
            :> IDevDiagnosticsContributor
        )
        |> ignore

        Hosting.register services (schedulerUnit scheduler) |> ignore

        Some(scheduler :> IJobScheduler)

    // The Quartz.NET companion.
    //
    // **Compose ADOPTS, it does not construct.** GP 1 keeps every vendor
    // dependency inside its companion package, so `ToolUp.Platform.Server`
    // has no way to build a Quartz scheduler and never will. The
    // deployment builds one (`QuartzJobScheduler.create`) and registers
    // the two instances before `ServerApp.run`; this arm finds them,
    // wires the lifecycle, and reports honestly when they are absent —
    // which is the failure worth naming, because the alternative is a
    // deployment that asked for Quartz, got `None`, and discovers at the
    // first missed cron boundary that nothing was scheduled.
    | QuartzJobScheduler quartzConfig ->
        match tryRegisteredInstance<IJobScheduler> services with
        | None ->
            resolvedLogger.Warn(
                sprintf
                    "[ComposeJobs] event=quartz_scheduler_not_registered ServerConfig.JobScheduler = QuartzJobScheduler(%s) but no instance-registered IJobScheduler was found in the service collection, so NO scheduler is composed and no background job will run. Build the companion before ServerApp.run (QuartzJobScheduler.create inner channel config quartzConfig logger) and register both instances: services.AddSingleton<IJobScheduler>(scheduler) and services.AddSingleton<IJobStore>(scheduler.JobStore)."
                    quartzConfig.SchedulerName
            )

            None
        | Some scheduler ->
            jobScheduler.Bind(Some scheduler)

            // The companion redeems its jobs' scope tokens
            // through the deployment's carrier, as the default does.
            bindScopeCarrier services scheduler

            // A deployment that opted into external compute hands work off,
            // and a companion composed without a dispatcher reconciles none
            // of it: every hand-off would wait forever, and the companion's
            // own warning comes only at the first one. Said here, at compose
            // time, as the in-process arm says it of a missing dispatcher.
            match config.ExternalCompute, box scheduler with
            | FeatureMode.Enabled, (:? IExternalHandOffReconciler as reconciler) when
                not reconciler.ReconcilesExternalHandOffs
                ->
                resolvedLogger.Warn(
                    sprintf
                        "[ComposeJobs] event=quartz_external_handoff_unreconciled ServerConfig.ExternalCompute = FeatureMode.Enabled, but the adopted Quartz scheduler '%s' was composed without an external compute dispatcher, so it reconciles no hand-off: a handler returning JobResult.HandedOff under it leaves its run AwaitingExternal forever. Build the companion with QuartzJobScheduler.createWithExternalCompute dispatcher policy distributedLock configure inner channel config quartzConfig logger."
                        quartzConfig.SchedulerName
                )
            | _ -> ()

            // A companion that accepts a push completion gets what the
            // in-process arm composes: the handle store, bound into the
            // scheduler and registered beside it as the completion sink the
            // callback ingress drives. Only beside a dispatcher, as there.
            match config.ExternalCompute, box scheduler with
            | FeatureMode.Enabled, (:? JobScheduler.IExternalCompletionBinding as binding) when
                (match box scheduler with
                 | :? IExternalHandOffReconciler as reconciler -> reconciler.ReconcilesExternalHandOffs
                 | _ -> true)
                ->
                tryResolveExternalHandleStore config resolvedBlobStorage resolvedLogger
                |> Option.iter (fun store ->
                    binding.BindExternalHandleStore store
                    services.AddSingleton<IExternalHandleStore>(store) |> ignore

                    services.AddSingleton<IExternalCompletionSink>(binding :> IExternalCompletionSink)
                    |> ignore)
            | _ -> ()

            // The store is the companion's projecting decorator, and the
            // Job API, the status board and the maintenance surface all
            // read it. Its absence is recoverable (the scheduler still
            // dispatches) but silently narrows the admin surface, so it
            // is named rather than inferred.
            if (tryRegisteredInstance<IJobStore> services).IsNone then
                resolvedLogger.Warn
                    "[ComposeJobs] event=quartz_job_store_not_registered ServerConfig.JobScheduler = QuartzJobScheduler and an IJobScheduler instance was found, but no IJobStore instance was. The scheduler dispatches, but the Job API, the service status board and the maintenance surface have no store to read. Register it: services.AddSingleton<IJobStore>(scheduler.JobStore)."

            // The same unit the in-process default registers. A companion
            // scheduler that is also an `IHostedService` (the shipped one
            // is — that is how the Quartz scheduler starts and shuts down)
            // is placed here, so a `WebOnly` replica composes the scheduler
            // surface without starting a dispatcher.
            match scheduler with
            | :? Microsoft.Extensions.Hosting.IHostedService as hosted ->
                Hosting.register services (schedulerUnit hosted) |> ignore
            | _ -> ()

            Some scheduler

/// Opt-in data ingestion. `FeatureMode.Disabled` (default) skips
/// registration entirely — no `IDataIngestor`, no
/// `IDataSourceConfigStore`, no `_platform/data-sources/` blob layout,
/// no `IDataIngestionApi` route. Connectors register as `IDataSource`
/// via DI from companion packages; the ingestor's factory below
/// resolves them lazily after `Build()`.
///
/// The OAuth Authorization Code substrate. Always register the
/// state store + cleanup service when data ingestion is enabled —
/// connectors that don't use OAuth (service-account, bearer-token) pay
/// nothing because no `/authorize` traffic flows through. The companion
/// package registering an `IOAuthCredentialFlow` triggers the routes
/// (mounted unconditionally below) to start dispatching.
let registerDataIngestion
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (secretStore: Secrets.ISecretStore)
    (dataObjectStore: IDataObjectStore)
    (eventStore: IEventStore)
    (resolvedLogger: ILogger)
    : unit =
    match config.DataIngestion with
    | FeatureMode.Disabled -> ()
    | FeatureMode.Enabled ->
        let configStoreInstance = DataSourceConfigStore.create resolvedBlobStorage
        services.AddSingleton<IDataSourceConfigStore>(configStoreInstance) |> ignore

        // An ingestion run is platform work scheduled under the tenant's own
        // scope: the job API stops it for a platform administrator only.
        JobApiHandler.declareProtected DataIngestionJobHandler.JobHandlerName services
        |> ignore

        services.AddSingleton<IDataIngestor>(fun sp ->
            let connectors =
                sp.GetServices(typeof<IDataSource>) |> Seq.cast<IDataSource> |> List.ofSeq

            // Native payload readers a companion registered (e.g. the
            // Parquet companion's reader). None registered = every
            // connector's CSV `Query`.
            let payloadReaders =
                sp.GetServices(typeof<IPayloadReader>) |> Seq.cast<IPayloadReader> |> List.ofSeq

            // With a delivery-completed hook registered, every
            // settled run is recorded into the delivery in progress; with
            // none, this is the ingestor unchanged.
            // Every statement the ingestor sends to a source is recorded as
            // a `DataSourceQueried` row in the deployment's audit log; with
            // audit off, or no log registered, it records nothing.
            let ingestor =
                DataIngestor.createAudited
                    configStoreInstance
                    secretStore
                    dataObjectStore
                    eventStore
                    connectors
                    resolvedBlobStorage
                    resolvedLogger
                    payloadReaders
                    (match sp.GetService(typeof<IAuditLog>) with
                     | :? IAuditLog as audit -> audit
                     | _ -> NoOpAuditLog() :> IAuditLog)
                |> DeliveryCompleted.recording
                    (sp.GetServices<DeliveryCompleted.DeliveryCompletedHook>() |> List.ofSeq)
                    sp
                    resolvedLogger
                    (Some eventStore)

            // When the job scheduler is also enabled, register the
            // ingestion handler against it so `IDataIngestionApi.
            // TriggerRefresh` can submit `Manual`-trigger jobs. Done
            // lazily here (inside the ingestor factory) so the scheduler
            // is fully built before we touch it. Each attempt is a
            // delivery.
            match sp.GetService(typeof<IJobScheduler>) with
            | :? IJobScheduler as scheduler ->
                let handler =
                    DataIngestionJobHandler.create ingestor resolvedLogger
                    |> DeliveryCompleted.aroundJob DataIngestionJobHandler.JobHandlerName

                scheduler.RegisterHandler(DataIngestionJobHandler.JobHandlerName, handler)
            | _ -> ()

            ingestor)
        |> ignore

        let oauthStateStore = InMemoryOAuthStateStore() :> IOAuthStateStore
        services.AddSingleton<IOAuthStateStore>(oauthStateStore) |> ignore

        // Shared work on a worker silo. Per-invocation flows expire their
        // own state-store entries; the periodic sweep is a long-running-
        // process convenience, not a correctness gate.
        Hosting.register
            services
            (BackgroundUnit.create "oauth-state-cleanup" SharedWork (fun _ ->
                new OAuthStateCleanupService(oauthStateStore) :> Microsoft.Extensions.Hosting.IHostedService))
        |> ignore

        // The redirect-base validator. Registered
        // unconditionally as an instance with DataIngestion enabled. The
        // prior factory-pattern registration (gating on at-compose-time
        // presence of an `IOAuthCredentialFlow`) fought with
        // `ConfigValidatorAggregator`'s instance-only contract — the
        // aggregator walks every `AddSingleton<IConfigValidator>` and
        // throws on factory descriptors it cannot introspect. The
        // validator is harmless to instantiate without OAuth flows: it
        // just reads `TOOLUP_OAUTH_REDIRECT_BASE` and warns when unset.
        // For deployments that haven't wired a flow yet, that warning is
        // benign (and is desirable for deployments planning to add one).
        // If the no-flow Warning ever becomes problematic, gate by
        // checking registered `IOAuthCredentialFlow`s inside `Validate()`
        // rather than at registration time.
        services.AddSingleton<ConfigValidation.IConfigValidator>(
            OAuthFlowValidator.OAuthFlowValidator(config) :> ConfigValidation.IConfigValidator
        )
        |> ignore

        // Refuse the in-memory OAuth state store under multi-instance.
        // Registered here (not in the generic validator block) so it is
        // scoped to the OAuth substrate being active — `oauthStateStore`
        // is in scope and DataIngestion-gated, so non-ingestion
        // deployments never see a false-positive refusal.
        services.AddSingleton<ConfigValidation.IConfigValidator>(
            OAuthStateStoreInstanceValidator.OAuthStateStoreInstanceValidator(config, oauthStateStore)
            :> ConfigValidation.IConfigValidator
        )
        |> ignore

        // Refuse an authenticated OAuth-connector deployment
        // whose ISecretStore does not encrypt at rest (connector refresh
        // tokens would persist in plaintext). Registered here (not in the
        // generic validator block) so it is scoped to the OAuth substrate
        // being active — same pattern as OAuthStateStoreInstanceValidator
        // above. Store-type-aware, complementing the env-var-only
        // EncryptedSecretStoreModeValidator.
        services.AddSingleton<ConfigValidation.IConfigValidator>(
            OAuthSecretEncryptionModeValidator.OAuthSecretEncryptionModeValidator(config, secretStore)
            :> ConfigValidation.IConfigValidator
        )
        |> ignore

/// Opt-in OAuth token refresher substrate.
/// `FeatureMode.Disabled` (default) skips registration entirely: connectors
/// using OAuth Authorization Code refresh synchronously per
/// API call via `IOAuthCredentialFlow.RefreshAccessToken`.
/// `FeatureMode.Enabled` registers `InProcessOAuthTokenRefresher` as
/// the singleton `IOAuthTokenRefresher` + registers the
/// `OAuthRefreshJobHandler` with the scheduler under
/// `_platform.oauth.refresh` + schedules a startup-time `Recover` to
/// rebuild the in-memory descriptor registry from persisted
/// JobDefinitions.
///
/// Requires `JobScheduler = InProcessJobScheduler` (or a future
/// distributed scheduler companion) — the refresh substrate schedules
/// background jobs and has no way to dispatch them without a scheduler.
/// When the pair is misconfigured we emit a `Warn`-level log at compose
/// and silently skip registration; a future `OAuthRefresherDepsValidator`
/// will gate this at preflight time.
let registerOAuthRefresher
    (services: IServiceCollection)
    (config: ServerConfig)
    (jobSchedulerInstance: IJobScheduler option)
    (secretStore: Secrets.ISecretStore)
    (auditLog: IAuditLog)
    (resolvedMetricsSink: Metrics.IMetricsSink)
    (rateLimiter: IRateLimiter)
    (resolvedLogger: ILogger)
    : unit =
    match config.OAuthRefresher with
    | FeatureMode.Disabled -> ()
    | FeatureMode.Enabled ->
        match jobSchedulerInstance with
        | None ->
            resolvedLogger.Warn(
                "[Phase 10h] OAuthRefresher = FeatureMode.Enabled but JobScheduler = NoJobScheduler — refresher not registered. Pair with JobScheduler = InProcessJobScheduler."
            )
        | Some scheduler ->
            // Dedicated `HttpClient` instance for refresh-token POSTs.
            // Mirrors the `webhookSubsystem` pattern — long-lived
            // singleton owned by the SDK; no per-call construction, no
            // socket-exhaustion risk.
            let refreshHttpClient = new System.Net.Http.HttpClient()

            let refresher =
                InProcessOAuthTokenRefresher.create
                    scheduler
                    secretStore
                    auditLog
                    resolvedMetricsSink
                    rateLimiter
                    refreshHttpClient
                    resolvedLogger

            services.AddSingleton<IOAuthTokenRefresher>(refresher :> IOAuthTokenRefresher)
            |> ignore

            services.AddSingleton<InProcessOAuthTokenRefresher.Impl>(refresher) |> ignore

            let jobHandler =
                OAuthRefreshJobHandler.create refresher secretStore auditLog resolvedLogger

            scheduler.RegisterHandler(InProcessOAuthTokenRefresher.HandlerName, jobHandler)

            // Schedule descriptor recovery at startup via an
            // `IHostedService`. `Recover` walks every persisted
            // `_platform.oauth.refresh` JobDefinition + repopulates the
            // in-memory descriptor cache so admin-UI reads
            // (`GetDescriptor` / `ListDescriptors`) see existing
            // descriptors immediately after process restart.
            //
            // Shared work, placed with the scheduler whose jobs it
            // recovers: serverless invocations are stateless per call, and
            // descriptor-cache rebuilding is a long-running-process
            // optimisation.
            Hosting.register
                services
                (BackgroundUnit.create "oauth-refresher-recover" SharedWork (fun _ ->
                    { new Microsoft.Extensions.Hosting.IHostedService with
                        member _.StartAsync(_ct) =
                            refresher.Recover() |> Async.StartAsTask :> System.Threading.Tasks.Task

                        member _.StopAsync(_ct) =
                            System.Threading.Tasks.Task.CompletedTask
                    }))
            |> ignore

// ─── provider-profile OAuth + status probe ────────────────────────

/// Bind the provider-profile OAuth refresh job and
/// the live-status probe job to the scheduler.
///
/// **Everything here is gated on an `IProviderProfile` being
/// registered** — which is the `NoProviderProfile` state the phase's
/// GP-13 criterion names: a deployment that never calls
/// `ServerApp.withProviderProfile` (nor composes AI, which mirrors it)
/// registers no handler, schedules no job, and constructs neither
/// handler object. The refresh handler additionally needs at least one
/// `IProviderOAuthFlow`, and the probe handler an `IProviderEntryProbe`
/// — each is independently absent-tolerant, because one-click connect
/// and live-status probing are separate opt-ins.
///
/// **Must run AFTER `extensions.ServiceConfig`.** The provider profile,
/// the flows and the probe all arrive through that hook; calling this
/// earlier would silently see none of them and register nothing, which
/// is the failure mode that looks exactly like a correctly-disabled
/// deployment.
let registerProviderOAuth
    (services: IServiceCollection)
    (jobSchedulerInstance: IJobScheduler option)
    (secretStore: Secrets.ISecretStore)
    (auditLog: IAuditLog)
    (resolvedLogger: ILogger)
    : unit =
    match tryRegisteredInstance<Providers.IProviderProfile> services with
    | None -> () // NoProviderProfile — zero footprint (GP 13).
    | Some providerProfile ->
        let providerFlows =
            registeredInstances<IOAuthCredentialFlow> services
            |> List.choose (fun flow ->
                match box flow with
                | :? IProviderOAuthFlow as p -> Some p
                | _ -> None)

        let probeOpt = tryRegisteredInstance<IProviderEntryProbe> services

        if providerFlows.IsEmpty && probeOpt.IsNone then
            () // Provider profile present but neither opt-in wired.
        else
            match jobSchedulerInstance with
            | None ->
                resolvedLogger.Warn(
                    "[Phase 43.B] Provider-profile OAuth flows / status probe are wired but JobScheduler = NoJobScheduler — token auto-refresh and the live-status probe will not run. Pair with JobScheduler = InProcessJobScheduler."
                )
            | Some scheduler ->
                // Both handlers are platform work scheduled under the tenant's
                // own scope, so each is declared protected: the job API stops
                // their jobs for a platform administrator only.
                if not providerFlows.IsEmpty then
                    JobApiHandler.declareProtected ProviderOAuthRefreshJobHandler.HandlerName services
                    |> ignore

                    scheduler.RegisterHandler(
                        ProviderOAuthRefreshJobHandler.HandlerName,
                        ProviderOAuthRefreshJobHandler.create
                            providerFlows
                            providerProfile
                            secretStore
                            (auditLog)
                            resolvedLogger
                    )

                match probeOpt with
                | Some probe ->
                    JobApiHandler.declareProtected ProviderStatusProbeJobHandler.HandlerName services
                    |> ignore

                    scheduler.RegisterHandler(
                        ProviderStatusProbeJobHandler.HandlerName,
                        ProviderStatusProbeJobHandler.create providerProfile probe resolvedLogger
                    )
                | None -> ()

/// Register the model-fit envelope when
/// `ServerConfig.ModelFitting = FeatureMode.Enabled`. Indexes every
/// DI-registered `IModelFitProvider` into a `ModelFitProviderRegistry`
/// (duplicate `Kind` rejected at construction) and binds the
/// `ModelFitJobHandler` to `_platform.modelfit.run`. The provider list is
/// only resolvable from the *built* container, so the registry is
/// constructed + validated and the handler is registered with the
/// scheduler inside a startup `IHostedService` (mirrors the OAuth-refresher
/// `Recover` pattern) — a duplicate-`Kind` deployment fails to start loudly.
/// `FeatureMode.Disabled` (the default) registers nothing — zero runtime cost
/// when unused (GP 13); modelling math never lives in forge (plan D10).
let registerModelFitting
    (services: IServiceCollection)
    (config: ServerConfig)
    (jobSchedulerInstance: IJobScheduler option)
    (auditLog: IAuditLog)
    (resolvedLogger: ILogger)
    : unit =
    match config.ModelFitting with
    | FeatureMode.Disabled -> ()
    | FeatureMode.Enabled ->
        match jobSchedulerInstance with
        | None ->
            resolvedLogger.Warn(
                "[Phase 449] ModelFitting = FeatureMode.Enabled but JobScheduler = NoJobScheduler — fit envelope not registered. Pair with JobScheduler = InProcessJobScheduler."
            )
        | Some scheduler ->
            // Lazy singleton: the registry (and its duplicate-`Kind` guard)
            // is not constructed until first resolved — at StartAsync below.
            services.AddSingleton<ModelFitProviderRegistry>(fun (sp: System.IServiceProvider) ->
                let providers = sp.GetServices<IModelFitProvider>() |> List.ofSeq
                ModelFitProviderRegistry(providers))
            |> ignore

            // Register the handler with the scheduler at startup, once the
            // container (and every IModelFitProvider) is built. Resolving the
            // registry here triggers the duplicate-`Kind` validation, so a
            // misconfigured deployment fails on startup. Once at start: a
            // handler registration, placed by the scheduler's own unit.
            Hosting.register
                services
                (BackgroundUnit.create "model-fit-handler-registration" OnceAtStart (fun sp ->
                    Hosting.atStart (fun () ->
                        let registry = sp.GetRequiredService<ModelFitProviderRegistry>()
                        let handler = ModelFitJobHandler.create registry auditLog resolvedLogger
                        scheduler.RegisterHandler(ModelFitJobHandler.HandlerName, handler)

                        resolvedLogger.Info(
                            sprintf
                                "[Phase 449] ModelFit envelope registered — %d provider(s): %s"
                                registry.Providers.Length
                                (String.concat ", " registry.Kinds)
                        ))))
            |> ignore

/// Register and schedule module-/app-declared
/// `ScheduledJobDeclaration`s against the resolved `IJobScheduler`.
/// Called once at the end of compose, after the scheduler singleton
/// is built — registration is data-driven (no post-`Build` resolution
/// of `IJobScheduler` is required by consumers).
///
/// Two outcomes:
///   * `JobScheduler = NoJobScheduler` AND non-empty declarations →
///     emit one `Warn` summarising the count + handler names skipped
///     and return. A module declaring jobs in an unscheduled
///     deployment is a config mismatch (declarations are dead code),
///     not a crash — the warning is loud enough to be caught at the
///     first startup grep.
///   * `JobScheduler = InProcessJobScheduler` (or any future
///     distributed companion) → for each declaration:
///       1. Call `RegisterHandler(name, handler)` (idempotent at the
///          scheduler — re-registration overwrites the same name).
///       2. Default `Scopes = []` to `["_platform"]` (the reserved
///          scope SDK-internal handlers use).
///       3. Build a `JobRegistration` per scope with a stable
///          idempotency key (`module-{handlerName}-{scopeId}`, one-
///          year TTL) so process restart returns the existing
///          `JobId` rather than creating a duplicate definition.
///       4. `Schedule` synchronously — the in-process scheduler's
///          `Schedule` is fast (blob write + in-memory cache update);
///          any failure is logged at `Warn` (the deployment still
///          boots — a single misconfigured cron should not take down
///          the process).
let registerScheduledJobDeclarations
    (jobSchedulerInstance: IJobScheduler option)
    (declarations: ScheduledJobDeclaration list)
    (resolvedLogger: ILogger)
    : unit =
    if List.isEmpty declarations then
        ()
    else
        match jobSchedulerInstance with
        | None ->
            let handlerNames = declarations |> List.map _.HandlerName |> String.concat ", "

            resolvedLogger.Warn(
                sprintf
                    "[Phase 9b.B] %d scheduled-job declaration(s) skipped — JobScheduler = NoJobScheduler. Handlers: %s. Pair declarations with JobScheduler = InProcessJobScheduler (or a distributed scheduler companion) to schedule them at compose time."
                    declarations.Length
                    handlerNames
            )
        | Some scheduler ->
            // `ScheduledJobDeclaration.registerWith`, the one registration
            // path the DI-deferred declaration variant reaches too.
            for declaration in declarations do
                ScheduledJobDeclaration.registerWith scheduler resolvedLogger declaration

/// Register the background DSR export/erasure substrate.
/// Gated on `DataSubjectRequests = Enabled { Async = true }`:
///   * registers `IBackgroundExportStore` (blob-backed default) as a
///     singleton so the per-request API mount can resolve it;
///   * registers the `DSRExportJobHandler` + `DSRErasureJobHandler` on
///     the scheduler at startup (via an `IHostedService` so the
///     registered `IDataExporter` / `IErasureHandler` lists are
///     resolvable from the built provider). `RegisterHandler` is
///     idempotent and export jobs are only scheduled at request time
///     (post-startup), so startup registration is race-free.
///
/// `DataSubjectRequests = Enabled { Async = true }` with
/// `JobScheduler = NoJobScheduler` is a config mismatch — logged at
/// `Warn`; `RequestExportAsync` then returns `Error` (the synchronous
/// `RequestExport` path is unaffected).
let registerDataSubjectRequestJobs
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (jobSchedulerInstance: IJobScheduler option)
    (auditLog: IAuditLog)
    (notificationChannel: INotificationChannel)
    (resolvedLogger: ILogger)
    : unit =
    match config.DataSubjectRequests with
    | DataSubjectRequestMode.Enabled cfg when cfg.Async ->
        match jobSchedulerInstance with
        | None ->
            resolvedLogger.Warn(
                "[Phase 9h.A] DataSubjectRequests = Enabled { Async = true } but JobScheduler = NoJobScheduler — background export not registered; RequestExportAsync will return Error. Pair with JobScheduler = InProcessJobScheduler (or a distributed scheduler companion)."
            )
        | Some scheduler ->
            let store = BlobBackedBackgroundExportStore.create resolvedBlobStorage
            services.AddSingleton<IBackgroundExportStore>(store) |> ignore

            let audit = DataSubjectRequestApiHandler.auditToLog auditLog

            // An export is platform work the platform owes the data subject,
            // scheduled under the requester's own scope: the job API stops it
            // for a platform administrator only.
            JobApiHandler.declareProtected DataSubjectRequestApiHandler.DsrJobs.ExportHandler services
            |> ignore

            // Once at start: a handler registration, placed by the
            // scheduler's own unit.
            Hosting.register
                services
                (BackgroundUnit.create "dsr-handler-registration" OnceAtStart (fun sp ->
                    Hosting.atStart (fun () ->
                        let exporters =
                            sp.GetServices(typeof<IDataExporter>) |> Seq.cast<IDataExporter> |> List.ofSeq

                        let handlers =
                            sp.GetServices(typeof<IErasureHandler>)
                            |> Seq.cast<IErasureHandler>
                            |> List.ofSeq

                        scheduler.RegisterHandler(
                            DataSubjectRequestApiHandler.DsrJobs.ExportHandler,
                            DSRExportJobHandler.createWithNotifications
                                store
                                exporters
                                audit
                                (Some notificationChannel)
                                resolvedLogger
                        )

                        scheduler.RegisterHandler(
                            DataSubjectRequestApiHandler.DsrJobs.ErasureHandler,
                            DSRErasureJobHandler.create handlers audit resolvedLogger
                        )

                        resolvedLogger.Info(
                            sprintf
                                "[Phase 9h.A] Registered DSR background export/erasure job handlers (%d exporter(s), %d erasure handler(s))."
                                exporters.Length
                                handlers.Length
                        ))))
            |> ignore
    | _ -> ()