module ToolUp.Platform.Compose.ComposeRuntimeServices

open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.RateLimiting
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Files.FileManagement
open ToolUp.Platform.FileProcessor
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Usage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Usage
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Files

// ─── compose phase: runtime services ─────────────────────────────────
//
// Usage metering, metrics sink, activity sink, locale resolver,
// outbound rate limiter, health-state tracker, inbound rate-limit
// substrate, FileManagement runtime. Extracted from `compose` for the
// per-concern subdivision (Phase 15e follow-up tail). Each helper
// takes the substrate values its inline definition captured and
// returns either `unit` or the constructed substrate value when
// downstream code needs it. Zero behaviour change.

/// Register the ASP.NET Core caches + response compression + Phase 9j
/// DataProtection key ring. The cache pair (memory + distributed-
/// memory) is what `AddSession()` later depends on (Saturn's
/// `memory_cache` registered both shapes; raw ASP.NET Core needs the
/// distributed-cache registration explicitly). The DataProtection ring
/// is persisted through the resolved `IBlobStorage` with a stable
/// application name — the stateless CSRF token (`CsrfMiddleware`) is a
/// DataProtection seal, so persisting + sharing the ring is what
/// makes the hardened CSRF posture correct multi-instance (cloud blob
/// = shared across replicas) and restart-safe (local file blob) with
/// no session store / sticky LB. Harmless under `NoSecurityHardening`
/// (nothing seals anything). The resolved logger rides into
/// `BlobXmlRepository` (Phase 329) so a key-ring read failure emits a
/// `Warn` instead of being silently indistinguishable from an empty
/// first-boot ring.
let registerCachingAndDataProtection
    (services: IServiceCollection)
    (resolvedBlobStorage: IBlobStorage)
    (resolvedLogger: ILogger)
    : unit =
    services.AddMemoryCache() |> ignore
    services.AddDistributedMemoryCache() |> ignore
    services.AddResponseCompression() |> ignore

    services.AddDataProtection().SetApplicationName "ToolUp.Platform" |> ignore

    services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>
        (fun (o: Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions) ->
            o.XmlRepository <-
                (BlobXmlRepository(resolvedBlobStorage, resolvedLogger)
                :> Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository))
    |> ignore

    // Phase 935 — the platform's scope carrier, over the same key ring. An
    // instance, so compose can bind it into the job scheduler it builds or
    // adopts before the service provider exists; the key manager opens at
    // first use.
    services.AddSingleton<ScopeCarrier>(
        ScopeCarrier.ofKeyRepository (BlobXmlRepository(resolvedBlobStorage, resolvedLogger))
    )
    |> ignore

/// Phase 6h follow-up — Workstream B. `IDevDiagnosticsContributor`
/// for SSE broadcast / registered-scope visibility. Gated on
/// `EnableDevEndpoints` so production deployments don't pay the
/// (negligible) ring-buffer write cost on every broadcast for a panel
/// they never read. Registering against the same DI shape as
/// `IHealthCheck` / `IConfigValidator` aggregators.
let registerSseDevDiagnosticsContributor
    (services: IServiceCollection)
    (config: ServerConfig)
    (sseConnectionManager: SSEConnectionManager)
    : unit =
    if config.EnableDevEndpoints then
        let sseContrib =
            SseTraceContributor.SseTraceContributor sseConnectionManager :> IDevDiagnosticsContributor

        services.AddSingleton<IDevDiagnosticsContributor>(sseContrib) |> ignore

/// Phase 9m.C. `IDevDiagnosticsContributor` for the composed
/// trace-category registry — which categories emission sites declared,
/// and which of them this deployment's `TOOLUP_TRACE_CATEGORIES`
/// currently selects. Gated on `EnableDevEndpoints` on the same terms as
/// the SSE panel above, and registered separately so a deployment that
/// composes no SSE manager still gets the panel.
///
/// The preflight validator (`TraceCategoriesValidator`, registered in
/// `ComposeConfigValidators`) states a typo once at boot; this panel is
/// what an operator reads afterwards to see what is available to enable.
let registerTraceCategoryDevDiagnosticsContributor (services: IServiceCollection) (config: ServerConfig) : unit =
    if config.EnableDevEndpoints then
        services.AddSingleton<IDevDiagnosticsContributor>(TraceCategoriesValidator.contributor config)
        |> ignore

/// Phase 9u. `IDevDiagnosticsContributor` for the composed `IEventStore`
/// decorator chain — which decorators wrap the resolved store, in what
/// order, what each does to a write, and how that measures against the
/// canonical position table. Gated on `EnableDevEndpoints` on the same
/// terms as the two panels above, and registered separately so a
/// deployment that composes neither SSE nor trace categories still gets it.
///
/// The preflight guard (`EventStoreChainValidator`, registered in
/// `ComposeConfigValidators`) speaks once at boot and only when the chain
/// is wrong; this panel is what an operator reads when the chain is
/// *right* and something else is suspected — the question "is the hook I
/// think is running actually in the chain?" has had no answer until now.
///
/// Takes the fully-decorated store `compose` registers as `IEventStore`,
/// which is the outermost link: the walk goes inward from there.
let registerEventStoreChainDevDiagnosticsContributor
    (services: IServiceCollection)
    (config: ServerConfig)
    (eventStore: IEventStore)
    : unit =
    if config.EnableDevEndpoints then
        services.AddSingleton<IDevDiagnosticsContributor>(EventStoreChainValidator.contributor eventStore)
        |> ignore

/// Phase 827 — wrap `channel` in `WhatsAppSendPolicyFilter` when the
/// composed `TransactionalDispatcher` routes `SinkKind.WhatsApp`, over the
/// registered `IWhatsAppTemplateRegistry` (the no-op, which refuses every
/// template, when none is registered). With no WhatsApp sink the channel
/// is returned as-is: no decorator, no allocation (GP 13).
let internal composeWhatsAppSendPolicy
    (sp: System.IServiceProvider)
    (channel: INotificationChannel)
    (auditLog: IAuditLog)
    (logger: ILogger)
    : INotificationChannel =
    let whatsAppKind =
        NotificationKind.SinkKind.toWireString NotificationKind.SinkKind.WhatsApp

    match sp.GetService(typeof<TransactionalDispatcher.TransactionalDispatcher>) with
    | :? TransactionalDispatcher.TransactionalDispatcher as dispatcher when dispatcher.HasSinkForKind whatsAppKind ->
        let templates =
            match sp.GetService(typeof<IWhatsAppTemplateRegistry>) with
            | :? IWhatsAppTemplateRegistry as registry -> registry
            | _ -> WhatsAppTemplateRegistry.NoOpWhatsAppTemplateRegistry() :> IWhatsAppTemplateRegistry

        let contacts =
            match sp.GetService(typeof<IExternalContactStore>) with
            | :? IExternalContactStore as store -> Some store
            | _ -> None

        WhatsAppSendPolicyFilter(channel, templates, contacts, auditLog, logger) :> INotificationChannel
    | _ -> channel

/// Register the core SDK singletons that every consumer resolves
/// from DI: logger, dataTypes, blob storage, data-object store, data
/// catalog, event store, audit log, auth provider, secret store, SSE
/// connection manager, notification channel, narrative store, and the
/// (Phase 6f) `INotificationAddressBook`. The chain is kept
/// fluent-style so the inline body remains a single side-effect on
/// `services`. `INotificationAddressBook` defaults to
/// `BlobBackedNotificationAddressBook` over the resolved
/// `IBlobStorage`; deployments with a directory-driven backend
/// (LDAP / Okta) register their own post-`compose` and override this.
let registerCoreSdkSingletons
    (services: IServiceCollection)
    (resolvedLogger: ILogger)
    (dataTypes: DataType list)
    (resolvedBlobStorage: IBlobStorage)
    (dataObjectStore: IDataObjectStore)
    (dataCatalog: IDataCatalog)
    (eventStore: IEventStore)
    (auditLog: IAuditLog)
    (auth: IAuthProvider)
    (secretStore: Secrets.ISecretStore)
    (sseConnectionManager: SSEConnectionManager)
    (resolvedNotificationChannel: INotificationChannel)
    (narrativeStore: INarrativeStore)
    : unit =
    services
        .AddSingleton<ILogger>(resolvedLogger)
        .AddSingleton<DataType list>(dataTypes)
        .AddSingleton<IBlobStorage>(resolvedBlobStorage)
        .AddSingleton<IDataObjectStore>(dataObjectStore)
        .AddSingleton<IDataCatalog>(dataCatalog)
        .AddSingleton<IEventStore>(eventStore)
        .AddSingleton<IAuditLog>(auditLog)
        .AddSingleton<IAuthProvider>(auth)
        .AddSingleton<Secrets.ISecretStore>(secretStore)
        .AddSingleton<SSEConnectionManager>(sseConnectionManager)
        // Phase 6f.A — the OUTER consent gate. When an external address
        // book is composed, every DI consumer of `INotificationChannel`
        // publishes through `ExternalContactConsentFilter`, which sits
        // OUTSIDE the Phase 441 preference filter already inside
        // `resolvedNotificationChannel` — so consent is answered before
        // preference, which is the order the phase requires. Resolved
        // through a factory rather than wrapped eagerly because the
        // contact store is itself a DI registration (it needs the
        // composed `IEntityStore`), and the notification stack is built
        // before the provider exists.
        //
        // With no address book composed the channel is registered
        // EXACTLY as before: same instance, no decorator, no allocation
        // (GP 11 + GP 13).
        .AddSingleton<INotificationChannel>(fun (sp: System.IServiceProvider) ->
            // Phase 827 — the WhatsApp send policy, composed directly
            // INSIDE the consent gate: consent is answered first, and
            // only a consented recipient is asked the 24-hour-window
            // question. Present only when a WhatsApp sink is registered;
            // otherwise `beneathConsent` IS `resolvedNotificationChannel`.
            let beneathConsent =
                composeWhatsAppSendPolicy sp resolvedNotificationChannel auditLog resolvedLogger

            match sp.GetService(typeof<IExternalContactStore>) with
            | :? IExternalContactStore as contacts ->
                ExternalContactConsentFilter(beneathConsent, Some contacts, auditLog, resolvedLogger)
                :> INotificationChannel
            | _ -> beneathConsent)
        .AddSingleton<INarrativeStore>(narrativeStore)
        // Phase 6f.A — the address book resolves the `External` recipient
        // arm through the same optionally-composed contact store, and
        // gates it on a live per-channel consent. Same factory argument
        // as the channel above; `None` reproduces the pre-6f.A
        // constructor exactly.
        .AddSingleton<INotificationAddressBook>(fun (sp: System.IServiceProvider) ->
            let contacts =
                match sp.GetService(typeof<IExternalContactStore>) with
                | :? IExternalContactStore as s -> Some s
                | _ -> None

            NotificationAddressBook.BlobBackedNotificationAddressBook(
                resolvedBlobStorage,
                Some resolvedLogger,
                contacts
            )
            :> INotificationAddressBook)
    |> ignore

/// Phase 462 — refuse the `AllowCredentials = true` + wildcard-origins
/// combination BEFORE `registerCors` registers a policy. `CorsConfigValidator`
/// reports the same conflict at preflight, but preflight runs at the compose
/// tail: until this landed the policy was already registered and credentials
/// had already been silently dropped behind a single `Warn`, so operators met
/// the misconfiguration as runtime 401s on credentialed cross-origin / SSE
/// flows instead of a clean boot refusal.
///
/// Raises `ConfigPreflightFailedException` — the same exception preflight
/// throws, so every consumer that already catches a config refusal keeps
/// working. `SkipPreflight` deliberately does not bypass it: the validator is
/// security-class, and this is the same refusal moved earlier.
///
/// No-op for every legal configuration (including `Cors = None`), so a valid
/// deployment is byte-for-byte unchanged (GP 11).
let assertCorsCredentialsCompatible (config: ServerConfig) (resolvedLogger: ILogger) : unit =
    match CorsConfigValidator.credentialsWildcardConflict config with
    | None -> ()
    | Some message ->
        resolvedLogger.Error(message, None)
        raise (ConfigValidatorAggregator.ConfigPreflightFailedException message)

/// Phase 1f — CORS service registration. `None` (default) skips both
/// the service and the middleware so deployments without
/// cross-origin needs carry zero CORS overhead. The supplied
/// `CorsConfig` becomes the default policy; consumers wanting
/// per-route policies or dynamic-origin validation use
/// `ServerApp.withPreMiddleware` instead.
///
/// `AllowCredentials = true` combined with a wildcard origin is refused at
/// boot by `assertCorsCredentialsCompatible` (Phase 462), which the
/// composition root calls immediately before this — there is no
/// warn-and-downgrade path here any more.
let registerCors (services: IServiceCollection) (config: ServerConfig) (resolvedLogger: ILogger) : unit =
    match config.SecurityPosture.Cors with
    | None -> ()
    | Some cors ->
        services.AddCors(fun options ->
            options.AddDefaultPolicy(fun (policy: Microsoft.AspNetCore.Cors.Infrastructure.CorsPolicyBuilder) ->
                let isWildcardList xs =
                    xs |> List.exists (fun (s: string) -> s = "*")

                let wildcardOrigins = isWildcardList cors.Origins

                if wildcardOrigins then
                    policy.AllowAnyOrigin() |> ignore
                else
                    policy.WithOrigins(List.toArray cors.Origins) |> ignore

                if isWildcardList cors.Methods then
                    policy.AllowAnyMethod() |> ignore
                else
                    policy.WithMethods(List.toArray cors.Methods) |> ignore

                if isWildcardList cors.Headers then
                    policy.AllowAnyHeader() |> ignore
                else
                    policy.WithHeaders(List.toArray cors.Headers) |> ignore

                // Phase 462 — state the credentials posture explicitly on both
                // branches rather than leaning on ASP.NET's implicit
                // `SupportsCredentials = false` default. `DisallowCredentials()`
                // is the builder's spelling of `AllowCredentials(false)`.
                // Wildcard origins can never carry credentials (CORS spec § 7.2)
                // and that shape is already refused at boot, so this branch is
                // reachable only for a legal wildcard-without-credentials policy.
                if wildcardOrigins || not cors.AllowCredentials then
                    policy.DisallowCredentials() |> ignore
                else
                    policy.AllowCredentials() |> ignore))
        |> ignore

/// Phase 772 — the platform HTTP client factory. Registers the named
/// `IHttpClientFactory` client (`PlatformHttpClient.Name`) with the
/// `EgressPolicyHandler` in its chain, so a DI consumer — a module's
/// handler asking `factory.CreateClient PlatformHttpClient.Name` — runs
/// under the same installed egress policy as every statically-built
/// in-tree client; binds the composition's `IAuditLog` to the handler so
/// a denial leaves an `EgressDenied` row; and logs the posture in force
/// so a verified composition that declared no destinations says at boot
/// that it will refuse every outbound call.
///
/// Zero behaviour change under the default: nothing installed means
/// `EgressPolicy.permitAllBinding`, every call is forwarded untouched,
/// and the only new thing in the process is a pass-through hop (GP 11).
/// A deployment installs its own binding with `EgressEnforcement.install
/// (EgressPolicy.bind mandatory grants)` before composing, where
/// `mandatory` is `CompositionProfile.requiresSeamGrants profile` — the
/// verified profile's stance.
let registerPlatformHttpClient (services: IServiceCollection) (auditLog: IAuditLog) (resolvedLogger: ILogger) : unit =
    EgressEnforcement.bindAudit auditLog

    services
        .AddHttpClient(PlatformHttpClient.Name)
        .AddHttpMessageHandler(fun () ->
            new EgressPolicyHandler(EgressSurface.ModuleHandler) :> System.Net.Http.DelegatingHandler)
    |> ignore

    resolvedLogger.Info(EgressPosture.describe (EgressEnforcement.current ()).Posture)

/// Phase 9d — usage metering substrate. `FeatureMode.Disabled` (default)
/// resolves `IUsageLog` / `ITeamQuotaPolicy` to no-ops and skips the
/// flusher BackgroundService + the `IUsageQueryApi` route.
/// `FeatureMode.Enabled` registers the blob-backed defaults; the
/// policy is registered as a factory because
/// `BlobBackedTeamQuotaPolicy` needs both `IUsageLog` and
/// `IConfigStore` (the latter is registered later in `compose`, so
/// factory-resolution defers to post-Build).
///
/// Also registers the live `ServerConfig` singleton (Gap audit pass-2
/// #1 — handlers like `WebhookApiHandler` need it for runtime
/// `WebhookUrlAllowedHosts` checks) and the Phase 62 `IUserClaims`
/// no-op default (deployments wiring a real provider-specific claim
/// store replace it via the `ComposeExtensions.ServiceConfig`
/// callback).
///
/// Returns the resolved `IUsageLog` instance so the
/// `FileManagementRuntime` consumer downstream picks up the same
/// instance DI hands out.
let registerUsageMetering
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (eventStore: IEventStore)
    (resolvedLogger: ILogger)
    (quotaPolicyOverride: ITeamQuotaPolicy option)
    : IUsageLog =

    let (usageLogInstance: IUsageLog), (usageBatchFlusher: UsageLog.UsageBatchFlusher option) =
        match config.UsageMetering with
        | FeatureMode.Disabled -> NoOpUsageLog() :> IUsageLog, None
        | FeatureMode.Enabled ->
            let flusher =
                new UsageLog.UsageBatchFlusher(
                    resolvedBlobStorage,
                    BatchFlushPolicy.defaults,
                    resolvedLogger,
                    Some eventStore
                )

            let log = UsageLog.BlobUsageLog(resolvedBlobStorage, flusher) :> IUsageLog
            log, Some flusher

    services.AddSingleton<IUsageLog>(usageLogInstance) |> ignore

    // Gap audit pass-2 #1 — register the live ServerConfig so handlers
    // can resolve it for runtime checks.
    services.AddSingleton<ServerConfig>(config) |> ignore

    // Phase 62 — IUserClaims substrate. Default `NoOpUserClaims`
    // returns `NotPremium` for every user and short-circuits grant /
    // revoke without writing through to any provider.
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<
        IUserClaims
     >(
        services,
        NoOpUserClaims() :> IUserClaims
    )

    match quotaPolicyOverride with
    | Some explicit -> services.AddSingleton<ITeamQuotaPolicy>(explicit) |> ignore
    | None ->
        match config.UsageMetering with
        | FeatureMode.Disabled ->
            services.AddSingleton<ITeamQuotaPolicy>(NoOpTeamQuotaPolicy() :> ITeamQuotaPolicy)
            |> ignore
        | FeatureMode.Enabled ->
            services.AddSingleton<ITeamQuotaPolicy>(
                System.Func<System.IServiceProvider, ITeamQuotaPolicy>(fun sp ->
                    let cs = sp.GetService(typeof<IConfigStore>) :?> IConfigStore
                    let ul = sp.GetService(typeof<IUsageLog>) :?> IUsageLog
                    TeamQuotaPolicy.BlobBackedTeamQuotaPolicy(cs, ul) :> ITeamQuotaPolicy)
            )
            |> ignore

    match usageBatchFlusher with
    | None -> ()
    | Some flusher ->
        services.AddSingleton<UsageLog.UsageBatchFlusher>(flusher) |> ignore

        // Shared work on a worker silo. Usage records still emit into the
        // in-process queue (the `IUsageLog` singleton stays registered).
        Hosting.register services (BackgroundUnit.ofInstance "usage-batch-flusher" SharedWork flusher)
        |> ignore

    usageLogInstance

/// Phase 9e — `IMetricsSink`. `FeatureMode.Disabled` (default) registers
/// `NoOpMetricsSink` so emission sites in middleware / scheduler / SSE
/// manager / FileManagement never get `null` when they resolve the
/// service. `FeatureMode.Enabled` registers `PrometheusMetricsSink`
/// pre-loaded with the SDK standard metrics. Companion sinks
/// (OpenTelemetry exporter etc.) self-register an additional
/// `IMetricsSink` alongside this default; multiple sinks compose
/// through fan-out — see `FanOutMetricsSink`.
///
/// Also registers `IActivitySink` (Phase 9l — `NoOpActivitySink`
/// default) and the default `ILocaleResolver` (Phase 12a — bespoke
/// resolvers register their own post-`compose`; `TryAddSingleton`
/// cedes to the override when one is supplied).
///
/// Returns the resolved `IMetricsSink` instance so the outbound
/// `IRateLimiter` constructor downstream picks up the same instance.
/// The deployment's metrics sink, built before the audit log that counts
/// its write failures through it: the Prometheus default when the
/// endpoint is enabled (fanned out to any companion sinks), `NoOpMetricsSink`
/// otherwise. Builds; registers nothing (`registerMetricsAndObservability`).
let buildMetricsSink
    (config: ServerConfig)
    (companionMetricsSinks: Metrics.IMetricsSink list)
    (moduleMetricRegistrations: Metrics.MetricRegistration list)
    (resolvedLogger: ILogger)
    : Metrics.IMetricsSink * Metrics.PrometheusMetricsSink option =
    match config.Observability.MetricsEndpoint with
    | FeatureMode.Disabled -> Metrics.NoOpMetricsSink() :> Metrics.IMetricsSink, None
    | FeatureMode.Enabled ->
        let promSink =
            Metrics.PrometheusMetricsSink(
                config.Observability.MetricsSink,
                Metrics.StandardMetrics.registrations @ moduleMetricRegistrations,
                resolvedLogger
            )

        // Companion sinks (e.g. OtelMetricsSink) fold into a
        // FanOutMetricsSink alongside the in-process default so a
        // single emission dispatches to every sink. The Prometheus
        // sink is always at the head of the list so /metrics keeps
        // returning current values even if a companion sink fails.
        let consumerSink: Metrics.IMetricsSink =
            if List.isEmpty companionMetricsSinks then
                promSink :> Metrics.IMetricsSink
            else
                let sinks = (promSink :> Metrics.IMetricsSink) :: companionMetricsSinks
                Metrics.FanOutMetricsSink(sinks, resolvedLogger) :> Metrics.IMetricsSink

        consumerSink, Some promSink


let registerMetricsAndObservability
    (services: IServiceCollection)
    (resolvedMetricsSink: Metrics.IMetricsSink, prometheusSink: Metrics.PrometheusMetricsSink option)
    (resolvedActivitySink: IActivitySink)
    : Metrics.IMetricsSink =

    services.AddSingleton<Metrics.IMetricsSink>(resolvedMetricsSink) |> ignore

    // Phase 9l — register IActivitySink. NoOpActivitySink is the
    // default (zero overhead); deployments wire OtelActivitySink (or
    // any custom companion) via `ServerApp.withActivitySink`.
    services.AddSingleton<IActivitySink>(resolvedActivitySink) |> ignore

    // Phase 12a — register the default `ILocaleResolver`. Deployments
    // that want bespoke locale resolution register their own
    // implementation post-`compose`; `TryAddSingleton` cedes to the
    // override when one was supplied.
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<
        ILocaleResolver
     >(
        services,
        LocaleResolver.create ()
    )

    match prometheusSink with
    | Some sink -> services.AddSingleton<Metrics.PrometheusMetricsSink>(sink) |> ignore
    | None -> ()

    resolvedMetricsSink

/// Phase 9v — outbound `IRateLimiter` registration. Mirrors the
/// `NoOpUsageLog` / `NoOpAuditLog` / `NoOpMetricsSink` pattern so
/// emission sites resolve the service unconditionally and the call
/// elides at zero cost when the deployment hasn't opted in.
/// `FeatureMode.Disabled` (the default) registers `NoOpRateLimiter`;
/// `FeatureMode.Enabled` registers the SDK-shipped sliding-window
/// default fed with the compose-time `rateLimitDescriptors`,
/// `auditLog`, `resolvedMetricsSink`, and the configured
/// `SlowRateLimitThreshold`.
///
/// Binds `rateLimiterSlot`, so the webhook dispatcher's per-attempt
/// `Wait` calls (built at an earlier stage, holding the slot) see the
/// configured limiter instead of the dormant pass-through.
///
/// Returns the resolved `IRateLimiter` so downstream registrations
/// (e.g. the OAuth refresher in `ComposeJobs`) can capture it.
let registerOutboundRateLimiter
    (services: IServiceCollection)
    (config: ServerConfig)
    (rateLimitDescriptors: RateLimitDescriptor list)
    (resolvedMetricsSink: Metrics.IMetricsSink)
    (auditLog: IAuditLog)
    (resolvedLogger: ILogger)
    (rateLimiterSlot: LateBound<IRateLimiter>)
    : IRateLimiter =

    let rateLimiter: IRateLimiter =
        match config.RateLimiter with
        | FeatureMode.Disabled -> NoOpRateLimiter() :> IRateLimiter
        | FeatureMode.Enabled ->
            InProcessRateLimiter(
                rateLimitDescriptors,
                resolvedMetricsSink,
                auditLog,
                config.SlowRateLimitThreshold,
                resolvedLogger
            )
            :> IRateLimiter

    rateLimiterSlot.Bind rateLimiter

    services.AddSingleton<IRateLimiter>(rateLimiter) |> ignore

    rateLimiter

/// Phase 9p — opt-in `HealthStateTracker` BackgroundService. When
/// `HealthStateTracking = FeatureMode.Enabled`, polls every registered IHealthCheck
/// once per minute (wall-clock-aligned, mirroring JobScheduler) and
/// emits a `HealthStateChanged` audit event when a probe's stable
/// state changes (3 consecutive observations of a new status).
/// Default `FeatureMode.Disabled` (GP 13) — deployments that don't enable it
/// register no service and pay no tick cost.
///
/// Registered as a factory so the captured `IServiceProvider` can
/// resolve `IHealthCheck`s lazily after `Build()` (companion probes
/// self-register up to end-of-compose). The factory closes over
/// `auditLog` and `resolvedLogger` (both local instances above) so
/// the tracker uses the same audit-log impl wired through DI.
///
/// Shared work: AllInOne / WorkerOnly run the tracker; ServerlessHost /
/// WebOnly / DispatcherOnly skip it. The `/health` + `/ready` HTTP
/// endpoints still aggregate registered `IHealthCheck` instances
/// on-demand; only the periodic-poll + audit-emit BackgroundService
/// is gated.
let registerHealthStateTracker
    (services: IServiceCollection)
    (config: ServerConfig)
    (auditLog: IAuditLog)
    (resolvedLogger: ILogger)
    : unit =
    if config.Observability.HealthStateTracking = FeatureMode.Enabled then
        Hosting.register
            services
            (BackgroundUnit.create "health-state-tracker" SharedWork (fun sp ->
                new HealthStateTracker.HealthStateTrackerService(sp, auditLog, resolvedLogger)
                :> Microsoft.Extensions.Hosting.IHostedService))
        |> ignore

/// Phase 856.C — the remoting audit queue and its drain, which take the
/// default remoting audit write off the response path (`RemotingAuditQueue`
/// in Api.fs says what that changes and what it never loses).
///
/// Process-local: the queue is in-memory and fed by THIS process's HTTP
/// requests, so it must drain wherever HTTP is served — `WebOnly` included,
/// where a sibling worker could never reach it. Composed when an audit log is (nothing to
/// write otherwise, GP 13), when the failure policy is not `RefuseAction`
/// (whose caller must see the failure, which a write after the response
/// cannot give), on a `KestrelHost` (a serverless host keeps no drain
/// alive), and where the HTTP pipeline is mounted. Absent, the default
/// emitter writes inline exactly as before.
let internal registerRemotingAuditQueue
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedLogger: ILogger)
    : unit =
    let composed =
        config.AuditLog = FeatureMode.Enabled
        && config.AuditFailurePolicy <> RefuseAction
        && Hosting.admitsPlacement config ProcessLocal false
        && ProcessProfileGate.shouldRegisterHttpPipeline config

    if composed then
        let queue = RemotingAuditQueue(RemotingAuditQueue.DefaultCapacity)
        services.AddSingleton<RemotingAuditQueue>(queue) |> ignore

        Hosting.register
            services
            (BackgroundUnit.create "remoting-audit-drain" ProcessLocal (fun sp ->
                let metrics () =
                    match sp.GetService(typeof<Metrics.IMetricsSink>) with
                    | :? Metrics.IMetricsSink as sink -> sink
                    | _ -> Metrics.NoOpMetricsSink() :> Metrics.IMetricsSink

                new RemotingAuditDrainService.RemotingAuditDrainService(queue, resolvedLogger, metrics)
                :> Microsoft.Extensions.Hosting.IHostedService))
        |> ignore

/// Phase 178 — opt-in alert-rule / threshold engine BackgroundService.
/// Hosted only when `config.Observability.AlertRules` is non-empty (GP 13 — an empty
/// set registers no service and pays no tick cost); shared work, so
/// `AllInOne` / `WorkerOnly` run it and `WebOnly` / `DispatcherOnly` /
/// `ServerlessHost` skip it. The `notificationChannel`
/// passed here is the compose-resolved (decorated) channel, so `ViaSink`
/// deliveries route through `DispatchingNotificationChannel` to the
/// registered `INotificationSink`. Registered as a factory so the
/// captured `IServiceProvider` resolves the metric-read tap
/// (`PrometheusMetricsSink`) + `IHealthCheck` set lazily per tick.
let registerAlertRuleEngine
    (services: IServiceCollection)
    (config: ServerConfig)
    (notificationChannel: INotificationChannel)
    (resolvedLogger: ILogger)
    : unit =
    if not (List.isEmpty config.Observability.AlertRules) then
        Hosting.register
            services
            (BackgroundUnit.create "alert-rule-engine" SharedWork (fun sp ->
                new AlertRuleEngine.AlertRuleEngineService(
                    sp,
                    notificationChannel,
                    config.Observability.AlertRules,
                    resolvedLogger
                )
                :> Microsoft.Extensions.Hosting.IHostedService))
        |> ignore

/// Phase 9 + Phase 56 — rate-limit middleware substrates. Phase 9 is a
/// single fixed-window team-keyed policy (opt-in via
/// `ServerConfig.RateLimit`); Phase 56 is a portable per-route-policy
/// substrate with pluggable storage (opt-in via
/// `ServerConfig.Stores.RateLimitStore`). The two can coexist — Phase 56
/// middleware runs FIRST so a route-specific cap short-circuits before
/// the Phase 9 limiter consumes a token.
let registerRateLimitMiddleware (services: IServiceCollection) (config: ServerConfig) : unit =
    // Phase 9 rate limiting. Opt-in via `ServerConfig.RateLimit`.
    // `RateLimitConfig.none` (default) registers no limiter and the
    // middleware won't run, preserving backward-compatibility for
    // deployments that don't want a per-scope cap (GP 11). Phase 66
    // Stream C.3: any default or per-shape policy enables it.
    if RateLimitConfig.isEnabled config.RateLimit then
        services.AddRateLimiter(fun options -> RateLimiting.configure config.RateLimit options)
        |> ignore

    // Phase 56 — inbound rate-limit substrate. Distinct from the
    // Phase 9 fixed-window team-keyed `RateLimit` above:
    //   - `RateLimit` (Phase 9) is a single fixed-window policy on
    //     every authenticated request, partitioned by team/user/IP.
    //   - `RateLimitStore` + `RateLimits` (Phase 56) is a portable
    //     per-route-policy substrate supporting per-IP / per-user /
    //     composite keys, multiple windows, and pluggable storage
    //     (in-memory / Redis / Azure Table Storage / Cosmos).
    //
    // Registration is opt-in via `RateLimitStore`. `NoRateLimitStore`
    // (default) strips the entire substrate — no `IRateLimitStore` in
    // DI, no middleware mount. `InMemoryRateLimitStore` activates the
    // single-instance default: ONE in-memory store (Phase 1068), resolved
    // as the remoting `IRemotingRateLimitStore` and adapted as the Phase 56
    // `IRateLimitStore`: one implementation and one bucket cap behind both
    // (their keys never collide). `ExternalRateLimitStore` is the
    // companion-driven branch — the operator's
    // `ComposeExtensions.ServiceConfig` (or a sub-companion's
    // composition extension) registers the external impl as the
    // `IRateLimitStore` singleton.
    match config.Stores.RateLimitStore with
    | NoRateLimitStore -> ()
    | ToolUp.Platform.RateLimitStoreMode.InMemoryRateLimitStore ->
        let store = ToolUp.Remoting.Server.InMemoryRateLimitStore()

        services.AddSingleton<ToolUp.Remoting.Server.IRemotingRateLimitStore>(store)
        |> ignore

        services.AddSingleton<IRateLimitStore>(InMemoryRateLimitStore.over store)
        |> ignore
    | ExternalRateLimitStore ->
        // Companion package wires its own
        // `services.AddSingleton<IRateLimitStore>(...)` via
        // `ComposeExtensions.ServiceConfig`. Compose doesn't register
        // anything here — the companion's `IConfigValidator` refuses
        // startup if `RateLimitStore = ExternalRateLimitStore` but no
        // `IRateLimitStore` is in DI by the time `app.Build()` runs.
        ()

/// Build the immutable `FileManagementRuntime` consumed by every
/// `SessionFileStore` instance. Folds in every `PostSaveHook` registered
/// in DI (RAG vectorisation in particular), the
/// compose-resolved logger / quota / usage-log, and registers the
/// record as a DI singleton. Replaces the prior pattern of four
/// module-level mutables that `compose` set via `configure*` setters.
///
/// Phase 1f extension (gap #10) — also propagates the
/// deployment-configured ephemeral-store eviction TTL to
/// FileManagement's mutable global. Runtime eviction picks up the new
/// value on the next 10-minute timer tick.
let registerFileManagementRuntime
    (services: IServiceCollection)
    (config: ServerConfig)
    (usageLogInstance: IUsageLog)
    (resolvedLogger: ILogger)
    (notificationChannel: INotificationChannel)
    (auditLog: IAuditLog)
    : unit =

    // Phase 9 storage quota resolver. Reads the deployment-wide
    // default from `ServerConfig.DefaultTeamStorageQuotaBytes`. A
    // future per-team override can plug into this same hook by calling
    // `IConfigStore` from the resolver — the signature is
    // `scopeId -> Async<int64 option>` so no public change.
    let quotaResolver: (string -> Async<int64 option>) option =
        match config.DefaultTeamStorageQuotaBytes with
        | Some _ as limit -> Some(fun _scopeId -> async { return limit })
        | None -> None

    // Per-file upload ceiling: `TOOLUP_MAX_FILE_BYTES` (positive int64) overrides
    // the generous default; `0` / negative disables the ceiling; unset/garbage
    // falls back to the default. Operators raising the limit for large uploads no
    // longer need a code change + repack.
    let maxFileBytes: int64 option =
        // Phase 698 — through the Phase-696 `ConfigResolution` seam.
        match ConfigResolution.tryValue ConfigKeys.Names.maxFileBytes with
        | None -> FileManagement.FileManagementRuntime.empty.MaxFileBytes
        | Some raw ->
            match System.Int64.TryParse raw with
            | true, n when n > 0L -> Some n
            | true, _ -> None // 0 / negative disables the ceiling
            | false, _ -> FileManagement.FileManagementRuntime.empty.MaxFileBytes

    let fileManagementRuntime: FileManagement.FileManagementRuntime = {
        PostSaveHooks = []
        PostSaveHooksLogger = Some resolvedLogger
        QuotaResolver = quotaResolver
        UsageLog = Some usageLogInstance
        MaxFileBytes = maxFileBytes
        // Phase 6p — GP 13. Opting out clears the channel rather than
        // carrying a second boolean down to the publish site: one place
        // decides, and `announceStoreReset`'s `None` arm is the same
        // no-op a deployment with no channel composed already took.
        NotificationChannel =
            if config.NotifyOnSessionStoreReset then
                Some notificationChannel
            else
                None
        AuditLog = auditLog
    }

    // The post-save hooks are the `PostSaveHook`s registered in DI, which a
    // companion builds from the running app's services, so the runtime is
    // completed by the container.
    services.AddSingleton<FileManagement.FileManagementRuntime>(
        System.Func<System.IServiceProvider, FileManagement.FileManagementRuntime>(fun sp -> {
            fileManagementRuntime with
                PostSaveHooks = sp.GetServices<FileManagement.PostSaveHook>() |> Seq.map _.Run |> List.ofSeq
        })
    )
    |> ignore

    // The process's one set of session file stores, which the container
    // owns and disposes (its eviction timer with it).
    services.AddSingleton<FileManagement.ISessionFileStores>(
        System.Func<System.IServiceProvider, FileManagement.ISessionFileStores>(fun _ ->
            new SessionFileStores.SessionFileStores(config.EphemeralStoreEvictionMinutes))
    )
    |> ignore