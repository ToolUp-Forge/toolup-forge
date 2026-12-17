module ToolUp.Platform.Compose.Server

open Giraffe
open System
open System.Globalization
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.FileProviders
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.Providers
open ToolUp.Platform.FileProcessor
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.BlobEncryption
open ToolUp.Platform.Files.FileManagement
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Scope.PermissionStore
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorisationTypes
open ToolUp.Platform.Jobs.WebhookDispatcher
open ToolUp.Platform.Usage
open ToolUp.Platform.Compose.Middleware
open ToolUp.Platform.Scope.SurfaceEnforcement
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Compose.RemotingHelpers
open ToolUp.Platform.Compose.PlatformSchema
open ToolUp.Platform.Compose.PlatformApiHandler
open ToolUp.Platform.Audit.IDataExporter
open Microsoft.Extensions.Caching.Memory

open ToolUp.Platform.Compose.ConfigurePipeline
open ToolUp.Platform.Compose.BuildRouteHandlers
open ToolUp.Platform.Compose.ComposeAudit
open ToolUp.Platform.Compose.ComposeEncryption
open ToolUp.Platform.Infra.TransientFault
open ToolUp.Platform.Infra.ResilientBlobStorage
open ToolUp.Platform.Infra.ResilientSecretStore
open ToolUp.Platform.Compose.ComposeAuth
open ToolUp.Platform.Compose.ComposeNotifications
open ToolUp.Platform.Compose.ComposeJobs
open ToolUp.Platform.Compose.ComposeDevDiagnostics
open ToolUp.Platform.Compose.ComposeConfigValidators
open ToolUp.Platform.Compose.ComposeRuntimeServices
open ToolUp.Platform.Compose.ComposeStores
open ToolUp.Platform.Compose.ComposeTeamRuntime
open ToolUp.Platform.Compose.ComposeHealthSmoke
open ToolUp.Platform.Compose.ComposeScopeResolver
open ToolUp.Platform.Compose.ComposeBootstrap
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Usage
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit

/// The secret store a composition runs on, in one place.
///
/// `supplied` is the application's own store (`ServerApp.withSecretStore`);
/// `None` keeps the SDK default, a raw `FileSecretStore`, constructed exactly
/// as it was before the seam existed. The resilience decorator applies to
/// either, and it forwards the inner store's `ISecretStoreAtRestPosture`, so
/// the at-rest preflight reads what the SUPPLIED store declares rather than
/// what the wrapper is.
///
/// `compose` binds this value once and hands that one instance to every
/// consumer — the preflight validators, the webhook / notification /
/// OAuth / provider-OAuth / data-ingestion stores and the DI-registered
/// `ISecretStore` — so the selected store cannot diverge from the store
/// that is checked.
let composeSecretStore
    (supplied: Secrets.ISecretStore option)
    (secretResilience: ResilienceMode)
    : Secrets.ISecretStore =
    supplied
    |> Option.defaultWith (fun () -> FileSecretStore.FileSecretStore() :> Secrets.ISecretStore)
    |> applySecretResilience secretResilience

/// What `compose` builds a deployment from: the plan `ServerApp.run`
/// resolves — the deployment's final configuration (every override folded),
/// its accumulated registrations, and its contributions in plan order
/// (`Contributions`, already folded into `Extensions` and
/// `ConfigValidators`, carried so the manifest and `/dev/inspect` can
/// project them).
[<NoEquality; NoComparison>]
type CompositionPlan = {
    Handlers: HttpHandler list
    DataTypes: DataType list
    Config: ServerConfig
    AuthProvider: IAuthProvider option
    Extensions: ComposeExtensions
    Logger: ILogger option
    BlobStorage: IBlobStorage option
    NotificationChannel: INotificationChannel option
    QueryHandlers: (string * ModuleQueryHandler) list
    DataTypeRegistrations: (string * DataType) list
    TransactionalSinks: INotificationSink list
    HealthChecks: HealthChecks.IHealthCheck list
    ConfigValidators: ConfigValidation.IConfigValidator list
    EncryptionKeyResolver: IBlobEncryptionKeyResolver option
    EntityRegistrations: (EntityStore.EntityRegistry -> unit) list
    QuotaPolicyOverride: ITeamQuotaPolicy option
    CompanionMetricsSinks: Metrics.IMetricsSink list
    AuditSinks: IAuditSink list
    AuditReplicatorOptions: AuditReplicatorOptions option
    ModuleMetricRegistrations: Metrics.MetricRegistration list
    ActivitySinkOverride: IActivitySink option
    RateLimitDescriptors: RateLimitDescriptor list
    SmokeTests: SmokeTests.ISmokeTest list
    PendingInviteStoreOverride: IPendingInviteStore option
    SubjectMigratorOverride: IAnonymousSessionMigrator option
    ShareTokenStoreDecorators: (IShareTokenStore -> IShareTokenStore) list
    ModuleSurfaceDefaults: (string * SurfaceRequirement) list
    RouteSurfaceOverrides: ((string * string) * SurfaceRequirement) list
    ModuleRoutePrefixes: (string * string) list
    ScheduledJobDeclarations: ScheduledJobDeclaration list
    StorageResilience: ResilienceMode
    SecretResilience: ResilienceMode
    SecretStore: Secrets.ISecretStore option
    SecretStorePreflightTimeout: TimeSpan option
    DistributedLockOverride: IDistributedLock option
    Contributions: Contribution list
}

[<RequireQualifiedAccess>]
module CompositionPlan =

    /// A plan composing `config` and nothing else: no handlers, no
    /// registrations, no contributions, the default substrate choices.
    let ofConfig (config: ServerConfig) : CompositionPlan = {
        Handlers = []
        DataTypes = []
        Config = config
        AuthProvider = None
        Extensions = ComposeExtensions.empty
        Logger = None
        BlobStorage = None
        NotificationChannel = None
        QueryHandlers = []
        DataTypeRegistrations = []
        TransactionalSinks = []
        HealthChecks = []
        ConfigValidators = []
        EncryptionKeyResolver = None
        EntityRegistrations = []
        QuotaPolicyOverride = None
        CompanionMetricsSinks = []
        AuditSinks = []
        AuditReplicatorOptions = None
        ModuleMetricRegistrations = []
        ActivitySinkOverride = None
        RateLimitDescriptors = []
        SmokeTests = []
        PendingInviteStoreOverride = None
        SubjectMigratorOverride = None
        ShareTokenStoreDecorators = []
        ModuleSurfaceDefaults = []
        RouteSurfaceOverrides = []
        ModuleRoutePrefixes = []
        ScheduledJobDeclarations = []
        StorageResilience = NoResilience
        SecretResilience = NoResilience
        SecretStore = None
        SecretStorePreflightTimeout = None
        DistributedLockOverride = None
        Contributions = []
    }

/// Compose a list of pre-built Giraffe HttpHandlers into a Saturn application.
/// When dataTypes is non-empty, the file management API is auto-injected.
/// PlatformApi is always auto-injected (provides mode info and team management).
///
/// `extensions` is a hook for companion packages (e.g. ToolUp.AI) to
/// contribute their own handlers and DI registrations without the SDK
/// having to know about them. Applications that don't use companions
/// pass `ComposeExtensions.empty`.
///
/// `logger` lets the application supply its own `ILogger` instance (e.g.
/// a structured logger, or a `ConsoleLogger` the app also uses to emit
/// pre-compose startup diagnostics). When `None`, a fresh `ConsoleLogger`
/// is constructed here. The supplied instance is what DI hands out for
/// every `ILogger` resolution — this is the single-substitution-point
/// contract for logging.
///
/// `secretStore` lets the application supply its `ISecretStore`
/// (`ServerApp.withSecretStore`): a KMS-backed companion such as
/// Azure Key Vault, or whatever `SecretStore.fromEnv` selected. When
/// `None`, the raw `FileSecretStore` is used, exactly as before. Either
/// way the result passes through the `secretResilience` decorator and
/// is the ONE store every preflight validator, internal store and DI
/// resolution of `ISecretStore` receives (see `composeSecretStore`).
///
/// `blobStorage` lets the application supply a cloud-backed
/// `IBlobStorage` (Azure / S3 / GCS via the `src/Storage/*` sub-
/// companions) or any other custom implementation. When `None`,
/// `LocalFileStorage` rooted at `./data` is used — the dev default.
/// Apps that construct their own storage should use the same instance
/// wherever they need blob access (e.g. a co-located `IUserAIConfigStore`);
/// passing it here also makes it the DI-registered singleton for
/// request handlers that resolve `IBlobStorage`.
///
/// `notificationChannel` lets the application supply a distributed
/// `INotificationChannel` (Redis pub/sub via
/// `src/NotificationChannels/Redis`, future NATS / Orleans streams).
/// When `None`, the in-process `InMemoryNotificationChannel` is used —
/// single-process dev default. The supplied instance becomes the
/// DI-registered singleton for every handler that resolves
/// `INotificationChannel`, including the auto-injected
/// `/api/notifications` SSE endpoint.
///
/// Reads SERVER_PORT from environment, falling back to config.Port, and
/// SERVER_BIND_ADDRESS, falling back to config.BindAddress, then loopback
/// 127.0.0.1 (Kestrel endpoints and ASPNETCORE_URLS override).
/// Optional authProvider overrides the default (HeaderAuthProvider —
/// spoofable; safe only because the security-class
/// `HeaderAuthProviderModeValidator` refuses startup in any
/// auth-requiring Mode, and `SkipPreflight` cannot bypass it).
///
/// **Advanced.** Apps should use the `ServerApp` record-based fluent API (with
/// `AICompose.withAI` / `RAGCompose.withRAG` for the companions) instead — `compose` is the
/// low-level entry point and its positional signature changes whenever
/// new SDK features land. Hidden from IntelliSense via
/// `[<EditorBrowsable>]`.
[<System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)>]
let compose (plan: CompositionPlan) =
    let handlers = plan.Handlers
    let dataTypes = plan.DataTypes
    let config = plan.Config
    let authProvider = plan.AuthProvider
    let extensions = plan.Extensions
    let logger = plan.Logger
    let blobStorage = plan.BlobStorage
    let notificationChannel = plan.NotificationChannel
    let queryHandlers = plan.QueryHandlers
    let dataTypeRegistrations = plan.DataTypeRegistrations
    let transactionalSinks = plan.TransactionalSinks
    let healthChecks = plan.HealthChecks
    let configValidators = plan.ConfigValidators
    let encryptionKeyResolver = plan.EncryptionKeyResolver
    let entityRegistrations = plan.EntityRegistrations
    let quotaPolicyOverride = plan.QuotaPolicyOverride
    let companionMetricsSinks = plan.CompanionMetricsSinks
    let auditSinks = plan.AuditSinks
    let auditReplicatorOptions = plan.AuditReplicatorOptions
    let moduleMetricRegistrations = plan.ModuleMetricRegistrations
    let activitySinkOverride = plan.ActivitySinkOverride
    let rateLimitDescriptors = plan.RateLimitDescriptors
    let smokeTests = plan.SmokeTests
    let pendingInviteStoreOverride = plan.PendingInviteStoreOverride
    let subjectMigratorOverride = plan.SubjectMigratorOverride
    let shareTokenStoreDecorators = plan.ShareTokenStoreDecorators
    let moduleSurfaceDefaults = plan.ModuleSurfaceDefaults
    let routeSurfaceOverrides = plan.RouteSurfaceOverrides
    let moduleRoutePrefixes = plan.ModuleRoutePrefixes
    let scheduledJobDeclarations = plan.ScheduledJobDeclarations
    let storageResilience = plan.StorageResilience
    let secretResilience = plan.SecretResilience
    let secretStore = plan.SecretStore
    let secretStorePreflightTimeout = plan.SecretStorePreflightTimeout
    let distributedLockOverride = plan.DistributedLockOverride

    // The deployment's cross-instance lease primitive, resolved FIRST so
    // every subsystem constructed eagerly below takes the same instance:
    // the job scheduler's dispatch mutex and cron-tick election, the
    // webhook dispatcher's failure-state lease and the platform-admin
    // store's write lock. Registered in DI further down, so a module
    // resolving `IDistributedLock` gets the same one. The in-process default
    // is a correct answer for a single instance and excludes nothing across
    // replicas; a shared one (`RedisDistributedLock`, or any implementation
    // over a store every replica reaches) is what lets the scheduler run on
    // more than one replica.
    let distributedLock =
        distributedLockOverride |> Option.defaultValue InProcessDistributedLock.shared

    // Resolve the deployment's distributed-tracing sink.
    // Wrap of `OtelActivitySink` (or any custom companion) is opt-in
    // via `ServerApp.withActivitySink`; the unset default is
    // `NoOpActivitySink` so every seam that resolves `IActivitySink`
    // from DI gets a non-null reference and the call elides at zero
    // cost. Stored locally so the `WebhookDispatcher.create`,
    // `JobScheduler.create`, `TransactionalDispatcher` constructor,
    // and `InMemoryModuleQueryBus` constructor below can capture it
    // (each takes `IActivitySink` as a constructor parameter rather
    // than reaching into DI on every call).
    let resolvedActivitySink: IActivitySink =
        activitySinkOverride
        |> Option.defaultWith (fun () -> NoOpActivitySink() :> IActivitySink)

    // Resolve `ServerConfig.Notifications`. `NotificationsAuto`
    // (the default) flips to `InMemoryNotifications` whenever a feature
    // that publishes notifications is active: background jobs (dead-letter
    // notifications), `MultiTeam` mode (membership-change events feed the
    // client team-switch reset path), or a wrapping companion declared
    // itself a publisher via `extensions.NotificationConsumers`. Otherwise
    // the lightweight default flips to `NoNotifications` — no SSE route
    // is mounted and the channel resolves to `NoOpNotificationChannel`
    // so existing consumers (`TeamStore`, `JobScheduler`) don't crash on
    // a missing dependency. Apps that explicitly set `Notifications`
    // bypass the auto-detection. Resolution rules live in
    // `NotificationMode.resolve` so unit tests can pin them.
    let effectiveNotifications =
        NotificationMode.resolve
            config.Notifications
            config.JobScheduler
            (DeploymentConfig.hasMultiTeamSwitcher config)
            extensions.NotificationConsumers

    let serverPort =
        ConfigResolution.tryValue ConfigKeys.Names.serverPort
        |> Option.defaultWith (fun () -> string config.Port)

    // Fail fast on an out-of-range / non-numeric port. Without this the
    // raw string flows into `UseUrls($"http://<address>:{serverPort}")` and
    // Kestrel rejects it with an opaque bind-time error far from the
    // actual cause (a typo'd SERVER_PORT env var or an out-of-range
    // ServerConfig.Port). Surfacing it here names the offending value.
    match Int32.TryParse serverPort with
    | true, p when p >= 1 && p <= 65535 -> ()
    | _ ->
        failwithf
            "%s / ServerConfig.Port = %s is not a valid TCP port. Expected an integer in 1-65535 (set the %s environment variable or ServerConfig.Port to a valid port)."
            ConfigKeys.Names.serverPort
            serverPort
            ConfigKeys.Names.serverPort

    // The configured bind address: `SERVER_BIND_ADDRESS`, else
    // `ServerConfig.BindAddress`; `None` binds the loopback default. Read
    // here, beside the port, for consumers not using `fromEnv`, and failed
    // loud by name when it is not an IP literal or `localhost`.
    let bindAddress =
        ServerBinding.configuredBindAddress config (ConfigResolution.tryValue ServerBinding.BindAddressEnvVar)

    let culture = CultureInfo "en-GB"
    CultureInfo.DefaultThreadCurrentCulture <- culture
    CultureInfo.DefaultThreadCurrentUICulture <- culture

    let auth = resolveAuthProvider authProvider

    // Raw ASP.NET Core composition — previously the Saturn `application { }`
    // DSL wrapped this same `WebApplication.CreateBuilder` / `Build` /
    // `Run` sequence; with Saturn removed the composition is spelled out
    // directly. Behaviour is identical to the prior Saturn version:
    // - `url` → `builder.WebHost.UseUrls`
    // - `memory_cache` → `services.AddMemoryCache`
    // - `use_static` → `app.UseStaticFiles` with a `PhysicalFileProvider`
    // - `service_config` → direct registrations on `builder.Services`
    // - `app_config` → direct middleware calls on `app`
    // - `use_gzip` → `AddResponseCompression` + `UseResponseCompression`
    // - `use_router` → `app.UseGiraffe router`
    //
    // `ProcessProfile = WorkerOnly` silos serve no HTTP, so
    // the builder is a generic `Host.CreateApplicationBuilder()` with no
    // Kestrel listener at all (rather than a `WebApplication.CreateBuilder()`
    // bound to a non-routed port — the pre-refactor shape). Both shapes
    // expose `.Services` (`IServiceCollection`), so every DI registration
    // between this point and `.Build()` runs identically against either.
    // The tail of `compose` discriminates: `WebApplicationBuilder.Build()`
    // returns a `WebApplication` driven through `configurePipeline` +
    // `createWebHost`; `HostApplicationBuilder.Build()` returns a generic
    // `IHost` with no HTTP pipeline, returned through `createWorkerHost`
    // (whose `Invoke` raises — sibling `WebOnly` silos own the HTTP
    // surface).
    // Host builder shape per `ProcessProfile` (extracted to
    // `ComposeBootstrap.buildHostBuilder`). Exactly one of
    // `webBuilder` / `workerBuilder` is `Some`; the other is `None`.
    // `listenPlan` is where the web builder binds and which
    // setting decided it (`None` for `WorkerOnly`); the bind-address
    // preflight below reads it.
    let webBuilder, workerBuilder, listenPlan =
        buildHostBuilder config serverPort bindAddress

    // ─── Service configuration (previously Saturn's `service_config`) ─────
    let innerBlobStorage =
        blobStorage
        |> Option.defaultWith (fun () ->
            let storagePath = IO.Path.Combine(IO.Directory.GetCurrentDirectory(), "data")
            LocalFileStorage.LocalFileStorage(storagePath) :> IBlobStorage)

    // Apply the `EncryptedBlobStorage` decorator (extracted
    // to `ComposeEncryption.applyEncryptionDecorator`). Every downstream
    // consumer (DataObjectStore, EventStore, JobStore, WebhookRegistry,
    // TeamStore, PermissionStore, NotificationAddressBook, etc.) receives
    // the wrapped instance.
    // The resilience decorator is OUTERMOST: a transient fault on
    // the underlying store retries the whole operation (including the
    // encrypt/decrypt envelope). `NoResilience` (the default) returns the
    // encrypted storage un-wrapped — byte-for-byte unchanged (GP 13).
    let resolvedBlobStorage =
        applyEncryptionDecorator innerBlobStorage encryptionKeyResolver
        |> applyStorageResilience storageResilience

    // The secret-store preflight budget, chosen from the
    // SUPPLIED option before resilience wraps it: an application-supplied
    // store is network-backed and gets the cold-read budget; the SDK's file
    // store keeps the 5 s default.
    let secretStorePreflightTimeout =
        ConfigValidator.secretStorePreflightTimeout secretStore.IsSome secretStorePreflightTimeout

    // The app's own store when it supplied one, else the
    // FileSecretStore default; resilience applies to either. This single
    // binding is what every validator and internal store below receives.
    let secretStore = composeSecretStore secretStore secretResilience

    let resolvedLogger =
        logger
        |> Option.defaultWith (fun () ->
            // Pass the configured
            // log level + trace category whitelist so a deployment can
            // light up `ITraceLogger`-driven diagnostic streams without
            // recompiling. App-supplied loggers are responsible for
            // their own configuration; this is the default-impl path.
            //
            // Opt into JSON-structured output for log
            // aggregation (Elasticsearch / CloudWatch / Datadog / Loki)
            // with `TOOLUP_LOG_FORMAT=json`. Unset / anything else keeps
            // the plain `ConsoleLogger` so existing deployments stay
            // byte-identical (GP 11/13). Mirrors the existing
            // `TOOLUP_LOG_LEVEL` / `TOOLUP_TRACE_CATEGORIES` env-override
            // model for default-logger configuration.
            // Through the `ConfigResolution` seam. The
            // manifest is installed by `ConsoleLogger.fromEnv` before this
            // point precisely so the log format itself can be declared in it.
            let wantsJson =
                match ConfigResolution.tryValue ConfigKeys.Names.logFormat with
                | None -> false
                | Some s -> s.Trim().ToLowerInvariant() = "json"

            if wantsJson then
                JsonConsoleLogger.JsonConsoleLogger(
                    config.Observability.LogLevel,
                    config.Observability.TraceCategories
                )
                :> ILogger
            else
                ConsoleLogger.ConsoleLogger(config.Observability.LogLevel, config.Observability.TraceCategories)
                :> ILogger)

    // ─── The self-hosted log store ─────────────────────────────────────
    //
    // Opened here, ahead of everything that captures `resolvedLogger`, so
    // the decorator below is what the WHOLE composition writes through —
    // not only the handlers that resolve `ILogger` from DI. `NoLogStore`
    // (the default) opens nothing and returns the logger unchanged, so
    // this is two identity functions on the path a deployment that never
    // opted in takes (GP 13 / GP 11). The DI registration and the
    // retention sweep follow much later, beside the other stores.
    let composedLogStore = ComposeObservability.createLogStore config

    let resolvedLogger =
        ComposeObservability.decorateLogger composedLogStore resolvedLogger

    // ─── Declared-intent statement in the boot log ─────────────────────
    //
    // The hash of the manifest as deployed, logged through the real
    // resolved logger (an app-supplied logger sees it too, which the
    // `ConsoleLogger.fromEnv` line cannot reach). Silent when no manifest
    // is loaded, so an existing deployment's boot log is unchanged.
    //
    // The second arm is the wiring guard for this layer's principal
    // failure mode. `ConsoleLogger.fromEnv` installs the manifest before
    // `ServerConfig.fromEnv` reads a key; a composition root that builds
    // its own logger skips that, and a manifest sitting on disk would then
    // be silently ignored — declared and not applied, which is worse than
    // having no manifest at all. Discovery having never run by the time
    // compose is reached is exactly that case, so it is named here rather
    // than left to be discovered as "my setting had no effect".
    // A root that never installed its configuration through `ConfigResolver`
    // still ends a refused start (a failed preflight) with the stated code,
    // and still keeps a document check's logging off its standard output
    // from here on.
    ConfigResolver.DocumentOutput.route (Environment.GetCommandLineArgs())
    ConfigResolver.StartRefusal.arm ()

    if ConfigResolver.hasLoaded () then
        ConfigResolver.bootLine () |> Option.iter resolvedLogger.Info

        // The imported posture, logged beside the manifest
        // hash for the same reason: an app-supplied logger never saw the
        // `ConsoleLogger.fromEnv` line, and "which profile is this
        // running under" is the first question asked of a deployment
        // whose behaviour surprises someone.
        ConfigProfiles.bootLine () |> Option.iter resolvedLogger.Info
    else
        match ConfigResolver.discover (System.IO.Directory.GetCurrentDirectory()) with
        | Ok(Some path) ->
            resolvedLogger.Warn(
                sprintf
                    "A deployment configuration manifest exists at %s but was never loaded, so none of its values took effect — this composition root builds its own logger and did not call ConfigResolver.installFromCurrentDirectory () before ServerConfig.fromEnv. Call it there, or use ConsoleLogger.fromEnv (), which does it for you."
                    path
            )
        | Ok None -> ()
        | Error message -> resolvedLogger.Warn message

    // The resolved logger is later folded into `FileManagementRuntime`
    // (built and DI-registered further down in this function). The
    // post-save hook dispatch site reads it from the runtime.

    // Resolve event store per config.Stores.EventStore.
    // - InMemoryOnly: thread-safe list, lost on restart.
    // - PersistentBlobBacked: blob-backed append-only store using
    //   the registered IBlobStorage (LocalFileStorage on disk by
    //   default; Azure / S3 / GCS when the app opts in).
    // The persistent store is kept as a value: the MaintenanceApi handler
    // and the /dev/inspect index inspector hold the same instance.
    let persistentEventStore =
        match config.Stores.EventStore with
        | InMemoryOnly -> None
        | PersistentBlobBacked retention ->
            Some(PersistentEventStore.PersistentEventStore(resolvedBlobStorage, retention))

    let innerEventStore: IEventStore =
        match persistentEventStore with
        | Some store -> store :> _
        | None -> InMemoryEventStore.InMemoryEventStore() :> _

    // Webhook subsystem. Registry + delivery log
    // are blob-backed against the registered `IBlobStorage`; the
    // dispatcher is a `BackgroundService` that owns an in-process
    // retry/dead-letter state machine and the outbound `HttpClient`.
    // The dispatcher writes its own audit events
    // (`WebhookDeliveryFailed`, `WebhookSubscriptionAutoDisabled`)
    // directly to `innerEventStore` so a failing alerting webhook
    // can't cascade through the hook. `WebhookApiHandler` (subscription
    // create/update/delete) writes through the wrapped store below —
    // admins *can* alert on those.
    //
    // `FeatureMode.Disabled` (the default) skips every registration:
    // no dispatcher `BackgroundService`, no `HookedEventStore`
    // decorator wrapping `IEventStore`, no `IWebhookRegistry` /
    // `IWebhookDeliveryLog` / `IWebhookDispatcher` DI services, and
    // no admin route. The lightweight default carries zero webhook
    // overhead.
    //
    // Single-instance limitation: the queue is
    // in-process; running multiple silos with the same registry would
    // each consume the post-write hook and double-dispatch. Documented
    // in `TECHNICAL_GUIDE.md` — replacing with a durable queue is the
    // distributed migration path.
    // Audit replicator subsystem (extracted to
    // `ComposeAudit.buildAuditReplicatorSubsystem`). When `AuditSinks`
    // is non-empty, the replicator decorates the inner event store and
    // runs as a `BackgroundService`; the decorator is the innermost
    // wrap so webhook fan-out and job-notify sit outside it.
    let auditReplicatorSubsystem =
        buildAuditReplicatorSubsystem
            auditSinks
            auditReplicatorOptions
            config.AuditSamplingPolicy
            resolvedBlobStorage
            innerEventStore
            resolvedLogger

    let effectiveInnerEventStore =
        effectiveInnerEventStore innerEventStore auditReplicatorSubsystem

    // The outbound rate limiter is built at a later stage than the webhook
    // dispatcher that waits on it (the limiter needs the audit log and the
    // metrics sink, which need the event-store chain the webhook decorator
    // is part of). The dispatcher holds the slot; until the limiter's stage
    // binds it, a `Wait` passes straight through.
    let outboundRateLimiter =
        LateBound<IRateLimiter>("outbound rate limiter", NoOpRateLimiter() :> IRateLimiter)

    let rateLimiterLookup () = outboundRateLimiter.Current

    let webhookSubsystem =
        buildWebhookSubsystem
            config
            resolvedBlobStorage
            effectiveInnerEventStore
            resolvedLogger
            resolvedActivitySink
            secretStore
            rateLimiterLookup
            distributedLock

    // The job scheduler and the job-notify event-store decorator need each
    // other: the scheduler writes through the notifying store, and the
    // store forwards events to the scheduler. The decorator holds the
    // scheduler's slot and is dormant until the scheduler's stage binds it
    // (a write during composition skips the notify).
    let jobScheduler = LateBound<IJobScheduler option>("job scheduler", None)

    let jobSchedulerLookup () = jobScheduler.Current

    // One shared trigger watermark when the deployment
    // opted into event-trigger catch-up: `JobNotifyEventStore`
    // advances it after each live notify; the scheduler's startup
    // scan / periodic sweep read + flush it. `None` (the default)
    // keeps the at-most-once notify path byte-for-byte unchanged.
    let jobTriggerWatermark =
        match config.JobScheduler with
        | InProcessJobScheduler when config.EventTriggerCatchUp ->
            Some(JobTriggerWatermark.JobTriggerWatermark(resolvedBlobStorage, resolvedLogger))
        | _ -> None

    // Public `IEventStore` registered in DI — final decorator chain
    // (extracted to `ComposeJobs.applyEventStoreDecorators`):
    //   - With webhooks + job scheduler: `JobNotify -> WebhookHooked -> Inner`
    //   - With webhooks only:            `WebhookHooked -> Inner`
    //   - With job scheduler only:       `JobNotify -> Inner`
    //   - Lightweight default:           `Inner` (no decorators)
    //
    // The order here is not a style choice, and it is not
    // free-standing either: each decorator declares its intended
    // `IEventStoreDecorator.DecoratorPosition` (audit replication 100,
    // webhook dispatch 200, job notify 300 — lower is closer to the inner
    // store), and `EventStoreChainValidator` walks what was ACTUALLY
    // composed and refuses boot when the two disagree. Note the sequence
    // above is fixed by data dependency rather than by the order of these
    // lets: `buildWebhookSubsystem` (further up) takes the
    // audit-decorated store as an argument, and `applyEventStoreDecorators`
    // takes the webhook subsystem. Reordering the chain means changing
    // those arguments — at which point the validator is what tells you.
    let eventStore =
        applyEventStoreDecorators
            config
            effectiveInnerEventStore
            webhookSubsystem
            jobSchedulerLookup
            jobTriggerWatermark

    // The metrics sink depends on nothing composed after it, so it is built
    // here, before the audit log whose write-failure counter it receives,
    // and registered with the other observability services below.
    let metricsSinks =
        buildMetricsSink config companionMetricsSinks moduleMetricRegistrations resolvedLogger

    let metricsSinkLookup () = fst metricsSinks

    // Build the notification-stack substrate (extracted to
    // `ComposeNotifications.buildNotificationStack`). Pre-DI
    // construction so the transactional dispatcher and the
    // share-token store see the same `auditLog` / `configStoreInstance`
    // instances DI hands out to other consumers.
    let notificationStack =
        buildNotificationStack
            config
            effectiveNotifications
            notificationChannel
            resolvedBlobStorage
            secretStore
            eventStore
            resolvedLogger
            resolvedActivitySink
            logger
            transactionalSinks
            metricsSinkLookup

    let sseConnectionManager = notificationStack.SseConnectionManager
    let baseNotificationChannel = notificationStack.BaseNotificationChannel
    let configStoreInstance = notificationStack.ConfigStoreInstance
    let configMigrationSupport = notificationStack.ConfigMigrationSupport
    let auditLog = notificationStack.AuditLog
    // Apply the composable
    // `ShareTokenStoreDecorators` chain wrapped around the resolved
    // `IShareTokenStore`. Fold-left applies decorators outside-in so
    // the LAST `withShareTokenStoreDecorator` call wraps the others
    // (matching the docstring contract on the builder). No-op when
    // `ServerConfig.Stores.ShareTokenStore = FeatureMode.Disabled` — the
    // underlying instance is `None` so the decorator list is
    // structurally unreachable. `SurfaceCoherenceValidator`
    // warns at startup when decorators are registered but no
    // store is wired.
    let shareTokenStoreInstance =
        notificationStack.ShareTokenStoreInstance
        |> Option.map (fun inner ->
            shareTokenStoreDecorators
            |> List.fold (fun acc decorator -> decorator acc) inner)

    let transactionalDispatcher = notificationStack.TransactionalDispatcher
    let resolvedNotificationChannel = notificationStack.ResolvedNotificationChannel
    let narrativeStore = notificationStack.NarrativeStore

    // `.Services` is `IServiceCollection` on both
    // `WebApplicationBuilder` and `HostApplicationBuilder`; the rest of
    // `compose` registers against it without knowing which builder shape
    // backs it. The match is exhaustive by construction — exactly one of
    // `webBuilder` / `workerBuilder` is `Some` (the other is `None`).
    let services =
        match webBuilder, workerBuilder with
        | Some b, _ -> b.Services
        | _, Some b -> b.Services
        | None, None -> failwith "unreachable: exactly one of webBuilder / workerBuilder is constructed"

    // Memory caches + response compression + DataProtection
    // key ring (extracted to
    // `ComposeRuntimeServices.registerCachingAndDataProtection`).
    registerCachingAndDataProtection services resolvedBlobStorage resolvedLogger

    // Refuse `AllowCredentials = true` + wildcard origins here,
    // before any CORS policy is registered. `CorsConfigValidator` reports the
    // same conflict, but preflight runs at the compose tail — too late to stop
    // the silent credentials downgrade `registerCors` used to perform.
    // Skipped under the introspection startup modes: neither binds a listener,
    // and both already have their own reporting path for a bad config
    // (`--validate-config` surfaces this through the validator; `--print-config`
    // deliberately dumps configs that fail validation — see the tail below).
    if StartupModes.current () = StartupModes.NormalBoot then
        assertCorsCredentialsCompatible config resolvedLogger

    // CORS service registration (extracted to
    // `ComposeRuntimeServices.registerCors`).
    registerCors services config resolvedLogger

    // The platform HTTP client factory: the named
    // `IHttpClientFactory` client with the egress-policy handler in its
    // chain, the audit log bound to the handler's denials, and the posture
    // in force logged (extracted to
    // `ComposeRuntimeServices.registerPlatformHttpClient`).
    registerPlatformHttpClient services auditLog resolvedLogger

    // `auditLog` is constructed earlier in `compose` (above the
    // transactional dispatcher) so the dispatcher can wire
    // `IAuditLog.Record` into delivery outcomes. The original
    // location is documented inline next to that block.
    ()

    // `IDataObjectStore` + `IDataCatalog` construction
    // (extracted to `ComposeStores.buildDataObjectStoreAndCatalog`).
    let dataObjectStore, dataCatalog =
        buildDataObjectStoreAndCatalog resolvedBlobStorage resolvedLogger dataTypeRegistrations

    // Optional state-store values (extracted to
    // `ComposeStores.buildOptionalStoreValues`). Returns `None` for
    // unset modes; downstream `registerOptionalStores` skips
    // registration so DI resolution returns `null` and consumers must
    // handle absence explicitly.
    let lineageStore, resultStore, conversationStore, lineageOutbox =
        buildOptionalStoreValuesLogged resolvedLogger config eventStore dataObjectStore (Some resolvedBlobStorage)

    // Register the encryption resolver as a singleton when
    // the deployment opted in (extracted to
    // `ComposeEncryption.registerEncryptionResolver`).
    registerEncryptionResolver services encryptionKeyResolver

    // The deployment's lease primitive (resolved at the head of `compose`),
    // registered UNCONDITIONALLY so any subsystem or module resolves an
    // `IDistributedLock` without first checking whether the deployment
    // composed one. A module registering its own from
    // `ComposeExtensions.ServiceConfig` still wins for `GetRequiredService`
    // (last registration wins), but the subsystems `compose` builds eagerly
    // take the composed one, so a shared lock belongs on
    // `ServerApp.withDistributedLock`.
    //
    // GP 13 — an unused registration is one singleton and no hosted
    // service, no middleware, no allocation on any request path.
    services.AddSingleton<IDistributedLock>(distributedLock) |> ignore

    // Degraded-capability registry. Registered
    // unconditionally (best-effort sites must be able to register into it)
    // but zero-cost when empty (GP 13): the `/health` writer skips the
    // section on `IsEmpty`. The `/dev/inspect` contributor renders the
    // same set; both gated by their existing endpoint gates.
    let degradedCapabilities = DegradedCapabilities.DegradedCapabilityRegistry()

    services.AddSingleton<DegradedCapabilities.DegradedCapabilityRegistry>(degradedCapabilities)
    |> ignore

    services.AddSingleton<IDevDiagnosticsContributor>(
        DegradedCapabilities.DegradedCapabilitiesDiagnosticsContributor(degradedCapabilities)
        :> IDevDiagnosticsContributor
    )
    |> ignore

    // The "Pending Config Migrations" panel, over the SAME
    // drift tracker the decorated `IConfigStore` records into. Reads
    // two in-memory structures; renders an explanatory note rather
    // than an ambiguous empty panel when no schema declares a version.
    services.AddSingleton<IDevDiagnosticsContributor>(
        ConfigMigrationDevDiagnostics.PendingConfigMigrationsContributor(configMigrationSupport)
        :> IDevDiagnosticsContributor
    )
    |> ignore

    // The migration substrate itself, so a deployment can
    // resolve the registry (to ask a module's declared schema version)
    // or the drift tracker (to build a bespoke admin view) without
    // reaching through the store decorator.
    services.AddSingleton<ConfigMigrationRegistry.ConfigMigrationSupport>(configMigrationSupport)
    |> ignore

    // Default IAuthAuditHook over the resolved IAuditLog.
    // Every authorization-denial emission point (surface enforcement,
    // share-token validation, …) resolves this from DI and writes a
    // uniform AuthorizationDenied row; the default coalesces probing
    // bursts via its per-(route,subject) flood guard. GP 13 — the backing
    // store is the existing audit log, no new infrastructure.
    services.AddSingleton<IAuthAuditHook>(AuthAuditHook.AuthAuditHook(auditLog, resolvedLogger) :> IAuthAuditHook)
    |> ignore

    // Gap audit #1 — wire `PerScopeKeyResolver` to the cross-process
    // notification channel for multi-instance cache coherence
    // (extracted to
    // `ComposeEncryption.wirePerScopeResolverToNotificationChannel`).
    // A failed subscribe now logs `Error` and
    // registers a `crypto-shred-cache-eviction` degraded entry instead of
    // swallowing the exception silently.
    wirePerScopeResolverToNotificationChannel
        encryptionKeyResolver
        resolvedNotificationChannel
        degradedCapabilities
        resolvedLogger

    // Wire the webhook registry to the same channel so a
    // signing-secret rotation invalidates sibling instances' cached
    // secret material within the notification round-trip, instead of
    // leaving them signing with the superseded secret until restart.
    // No-op when webhooks are off (extracted to
    // `ComposeJobs.wireWebhookRegistryToNotificationChannel`).
    wireWebhookRegistryToNotificationChannel
        webhookSubsystem
        secretStore
        resolvedNotificationChannel
        degradedCapabilities
        resolvedLogger

    // Entity-store registration (extracted to
    // `ComposeStores.registerEntityStore`). When
    // `DeployPlane = SingleNodeDeployPlane`, the Tenant entity
    // registration is prepended automatically.
    registerEntityStore services config entityRegistrations

    // User-authored schema store + migration job handler
    // (extracted to `ComposeStores.registerUserSchemaStore`). No-op unless
    // `UserSchemaAuthoring = FeatureMode.Enabled`.
    registerUserSchemaStore services config

    // Entity-write outbox surface + relay drain (extracted
    // to `ComposeStores.registerEntityOutbox`). No-op unless
    // `EntityOutbox = FeatureMode.Enabled` with the entity store on.
    registerEntityOutbox services config resolvedLogger

    // Durable lineage: the lineage outbox + its relay drain
    // (`ComposeStores.registerLineageOutbox`). No-op unless
    // `LineageDurability = FeatureMode.Enabled` built an outbox.
    registerLineageOutbox services config lineageOutbox resolvedLogger

    // Time-series substrate. Conditional on
    // `ServerConfig.Stores.TimeSeriesStore`; `NoTimeSeriesStore` (default) skips
    // registration entirely; `CustomTimeSeriesStore` leaves the consumer's
    // companion singleton in place.
    registerTimeSeriesStore services config

    // The self-hosted log store's DI singleton + hourly
    // retention sweep. The store itself was opened above (the decorator
    // needed it before the logger was handed out); this is the half that
    // belongs with the other store registrations. A no-op on `NoLogStore`.
    ComposeObservability.registerLogStore services config composedLogStore resolvedLogger

    // The metrics-history flusher. Registered after the
    // time-series substrate above (it samples into whatever store that
    // registered) and a no-op on `NoMetricsHistory`.
    ComposeObservability.registerMetricsHistory services config resolvedLogger

    // The alert-rule status board behind
    // `/api/observability/alerts`. A no-op when no rule is declared.
    ComposeObservability.registerObservabilityReadback services config

    // Dataset substrate. Conditional on `ServerConfig.Stores.Datasets`;
    // `NoDatasets` (default) skips registration entirely; `BlobDatasets`
    // registers the blob-backed default lazily; `CustomDatasetStore` leaves
    // the consumer's own `IDatasetStore` singleton in place.
    registerDatasetStore services config

    // Consented-grant registry. Conditional on
    // `ServerConfig.GrantConsent`; `NoGrantConsentStore` (default) skips
    // registration entirely and the `RequiresCounterpartyApproval`
    // arm keeps refusing every grant. Registers the verifier alongside
    // (empty keyring, `TryAddSingleton`) so a composed store can never be
    // paired with no verifier at all.
    registerGrantConsentStore services config

    // Platform backup / restore coordinator. Conditional on
    // `ServerConfig.Backup`; `NoBackup` (default) registers nothing;
    // `BackupEnabled` composes the coordinator over the RAW inner storage
    // (beneath the encryption decorator, so snapshots copy ciphertext
    // as-is) + the restore-drill verifier + its readiness probe + the
    // scheduled snapshot / drill jobs the settings declare.
    registerBackupCoordinator services config innerBlobStorage encryptionKeyResolver

    // Session registry. Conditional on
    // `ServerConfig.Stores.SessionRegistry`; `NoSessionRegistry` (default) skips
    // registration entirely, so neither the revocation middleware nor the
    // ISessionApi route has a store to resolve; `BlobSessionRegistry`
    // registers the blob-backed default lazily; `CustomSessionRegistry`
    // leaves the consumer's own `ISessionRegistry` singleton in place.
    registerSessionRegistry services config
    // Service-account substrate. Conditional on
    // `ServerConfig.Stores.ServiceAccounts`; `NoServiceAccounts` (default) skips
    // registration entirely; `EnabledServiceAccounts` registers the
    // blob-backed default lazily; `CustomServiceAccountStore` leaves the
    // consumer's own `IServiceAccountStore` singleton in place.
    registerServiceAccountStore services config

    // Graph-data substrate. InMemoryGraphStore (default)
    // registers the zero-dependency in-memory IGraphStore lazily;
    // CustomGraphStore leaves an engine companion's singleton in place.
    registerGraphStore services config

    // End-user telemetry sink. FeatureMode.Disabled (default)
    // registers the NoOpTelemetrySink; FeatureMode.Enabled leaves the
    // consumer's companion sink in place.
    registerTelemetrySink services config

    // External-compute broker. FeatureMode.Disabled (default)
    // registers the NoExternalComputeDispatcher lazily, so Submit is a
    // typed not-configured refusal; FeatureMode.Enabled leaves the
    // consumer's companion dispatcher in place.
    registerExternalCompute services config

    // Column-mapping substrate (mapping-aware Data Manager). Conditional
    // on `ServerConfig.ColumnMapping`; `FeatureMode.Disabled` (default) skips
    // registration entirely.
    registerColumnMappingStore services config

    // Durable per-subject consent-state store. Conditional
    // on `ServerConfig.Stores.ConsentStateStore`; `NoConsentStateStore`
    // (default) registers nothing.
    registerConsentStateStore services config

    // The external address book. Conditional on
    // `ServerConfig.Stores.ExternalContactStore`; `FeatureMode.Disabled`
    // (default) registers nothing.
    registerExternalContactStore services config

    // Layer 3 deploy-plane substrate. Conditional on
    // `ServerConfig.DeployPlane`; `NoDeployPlane` (default) skips
    // registration entirely. `SingleNodeDeployPlane` wires
    // `IBuildOrchestrator` + `IDeployPipeline` + `ITenantFleet`
    // (extracted to `ComposeStores.registerDeployPlane`).
    // `IContainerScheduler` is consumer-supplied — the factories
    // raise at first-resolve when missing with a clear remediation
    // message.
    registerDeployPlane services config eventStore resolvedLogger

    // Usage metering substrate (extracted to
    // `ComposeRuntimeServices.registerUsageMetering`). Returns the
    // resolved `IUsageLog` so the FileManagementRuntime consumer
    // downstream picks up the same instance DI hands out. Also
    // registers `ServerConfig` singleton (Gap audit pass-2 #1) +
    // `IUserClaims` no-op default + `ITeamQuotaPolicy`
    // (no-op or factory per config) + the flusher BackgroundService
    // gated by ProcessProfile.
    let usageLogInstance =
        registerUsageMetering services config resolvedBlobStorage eventStore resolvedLogger quotaPolicyOverride

    // Compute-budget governance. `FeatureMode.Disabled` (default)
    // registers nothing and wraps nothing. `FeatureMode.Enabled` registers
    // the blob-backed store + the shared guard and replaces the already-
    // registered IExternalComputeDispatcher instance with the budget
    // decorator. Deliberately AFTER registerUsageMetering (the guard meters
    // settled cost through the resolved IUsageLog) and BEFORE
    // registerJobScheduler, so the scheduler's reconciliation
    // polls run through the decorator and settle their reservations.
    registerComputeBudget services config resolvedBlobStorage resolvedLogger usageLogInstance

    // Metrics + activity sink + locale resolver
    // (extracted to `ComposeRuntimeServices.registerMetricsAndObservability`).
    // Returns the resolved `IMetricsSink` so the outbound rate
    // limiter downstream picks up the same instance.
    let resolvedMetricsSink =
        registerMetricsAndObservability services metricsSinks resolvedActivitySink

    // Core SDK singleton registrations (extracted to
    // `ComposeRuntimeServices.registerCoreSdkSingletons`).
    // `INotificationAddressBook` defaults to
    // `BlobBackedNotificationAddressBook`; a deployment with a
    // directory-driven backend (LDAP / Okta) registers its own
    // post-`compose` and overrides it.
    registerCoreSdkSingletons
        services
        resolvedLogger
        dataTypes
        resolvedBlobStorage
        dataObjectStore
        dataCatalog
        eventStore
        auditLog
        auth
        secretStore
        sseConnectionManager
        resolvedNotificationChannel
        narrativeStore

    // Register the share-token store when enabled (extracted
    // to `ComposeNotifications.registerShareTokenStore`).
    registerShareTokenStore services shareTokenStoreInstance

    // Register the presence + soft-lock substrate when
    // `ServerConfig.Presence = FeatureMode.Enabled` (extracted to
    // `ComposeNotifications.registerPresenceSubstrate`).
    registerPresenceSubstrate services notificationStack.PresenceSubstrate

    // Register the CRDT co-editing store when
    // `ServerConfig.CrdtDocuments = EnabledCrdtDocuments` (extracted to
    // `ComposeNotifications.registerCrdtDocumentStore`).
    registerCrdtDocumentStore services notificationStack.CrdtDocumentStore

    // Outbound `IRateLimiter` registration (extracted to
    // `ComposeRuntimeServices.registerOutboundRateLimiter`). This stage
    // binds `outboundRateLimiter`, so the webhook dispatcher's per-attempt
    // `Wait` sees the configured limiter instead of the dormant pass-through.
    let rateLimiter =
        registerOutboundRateLimiter
            services
            config
            rateLimitDescriptors
            resolvedMetricsSink
            auditLog
            resolvedLogger
            outboundRateLimiter

    // SSE `IDevDiagnosticsContributor` (extracted
    // to `ComposeRuntimeServices.registerSseDevDiagnosticsContributor`).
    registerSseDevDiagnosticsContributor services config sseConnectionManager

    // The composed trace-category registry as a
    // `/dev/inspect` panel ("Trace categories").
    registerTraceCategoryDevDiagnosticsContributor services config

    // The composed decorator chain as a `/dev/inspect` panel
    // ("Event-store decorator chain"). `eventStore` is the outermost
    // link; the panel walks inward from it via `IEventStoreDecorator`.
    registerEventStoreChainDevDiagnosticsContributor services config eventStore

    // Webhook DI registrations (extracted to
    // `ComposeJobs.registerWebhookSubsystem`).
    // Pass `config` so `ServerlessHost = ServerlessHost`
    // skips the dispatcher's `IHostedService` registration while
    // keeping the DI singletons that admin routes / sibling worker
    // silos need to resolve.
    registerWebhookSubsystem services config resolvedBlobStorage webhookSubsystem

    // Transactional dispatcher hosted service (extracted to
    // `ComposeNotifications.registerTransactionalDispatcher`).
    // Pass `config` so `ServerlessHost = ServerlessHost`
    // skips the dispatcher's `IHostedService` while keeping the
    // dispatcher singleton + sink registrations for sibling silos.
    registerTransactionalDispatcher services config transactionalDispatcher transactionalSinks

    // DegradeToFile audit-spill replay drain (extracted to
    // `ComposeNotifications.registerAuditFallbackReplay`). No-op unless
    // `AuditFailurePolicy = DegradeToFile` with audit enabled.
    registerAuditFallbackReplay services config eventStore resolvedLogger

    // The remoting audit queue + its drain (extracted to
    // `ComposeRuntimeServices.registerRemotingAuditQueue`). No-op unless an
    // audit log is enabled under a non-refusing policy on a Kestrel host
    // serving HTTP.
    registerRemotingAuditQueue services config resolvedLogger

    // Audit replicator hosted service (extracted to
    // `ComposeAudit.registerAuditReplicatorHosting`).
    // Pass `config` so `ServerlessHost = ServerlessHost`
    // skips the replicator's `IHostedService` while keeping the
    // singleton + sink registrations for a sibling worker silo.
    registerAuditReplicatorHosting services config auditReplicatorSubsystem auditSinks

    // Conditional store registrations (extracted
    // to `ComposeStores.registerOptionalStores`).
    registerOptionalStores services config resultStore lineageStore conversationStore

    // Opt-in HealthStateTracker BackgroundService (extracted
    // to `ComposeRuntimeServices.registerHealthStateTracker`). Gated
    // on `config.Observability.HealthStateTracking` AND ProcessProfile matrix.
    registerHealthStateTracker services config auditLog resolvedLogger

    // Opt-in alert-rule / threshold engine BackgroundService
    // (extracted to `ComposeRuntimeServices.registerAlertRuleEngine`).
    // Gated on a non-empty `config.Observability.AlertRules` AND the ProcessProfile
    // matrix. Passes the decorated `resolvedNotificationChannel` so
    // `ViaSink` deliveries route through the transactional dispatcher.
    registerAlertRuleEngine services config resolvedNotificationChannel resolvedLogger

    // Opt-in job scheduler (extracted to
    // `ComposeJobs.registerJobScheduler`). This stage binds `jobScheduler`,
    // so writes through the notify-wrapper forward to the scheduler.
    let blobJobStore =
        match config.JobScheduler with
        | InProcessJobScheduler -> Some(JobStore.BlobJobStore(resolvedBlobStorage, eventStore))
        | NoJobScheduler
        | QuartzJobScheduler _ -> None

    let jobSchedulerInstance =
        registerJobScheduler
            services
            config
            resolvedBlobStorage
            eventStore
            resolvedNotificationChannel
            resolvedLogger
            resolvedActivitySink
            blobJobStore
            jobScheduler
            jobTriggerWatermark
            distributedLock

    // The routes are built once the stores they inspect exist.
    let routeHandlers =
        buildRouteHandlers
            config
            handlers
            dataTypes
            extensions
            transactionalSinks
            encryptionKeyResolver
            effectiveNotifications
            persistentEventStore
            blobJobStore

    // Opt-in data ingestion (extracted to
    // `ComposeJobs.registerDataIngestion`). Includes the
    // OAuth state store + cleanup service + the two OAuth-related
    // validators that are scoped to ingestion being active.
    registerDataIngestion services config resolvedBlobStorage secretStore dataObjectStore eventStore resolvedLogger

    // Opt-in module data-migration substrate (extracted to
    // `ComposeStores.registerDataMigrations`). `NoDataMigrations` (the
    // default) registers nothing and mounts no route; the startup sweep
    // is additionally gated on the process-profile matrix. Registered
    // after the ingestion block because ingestion is a primary producer
    // of the objects a migration upgrades.
    registerDataMigrations
        services
        config
        (dataTypeRegistrations |> List.map snd |> List.distinctBy _.Id)
        dataObjectStore
        resolvedBlobStorage
        eventStore
        resolvedLogger

    // Opt-in OAuth token refresher substrate (extracted to
    // `ComposeJobs.registerOAuthRefresher`). Requires
    // `JobScheduler = InProcessJobScheduler`; misconfigured pair logs a
    // Warn and silently skips registration.
    registerOAuthRefresher
        services
        config
        jobSchedulerInstance
        secretStore
        auditLog
        resolvedMetricsSink
        rateLimiter
        resolvedLogger

    // Opt-in model-fit envelope (extracted to
    // `ComposeJobs.registerModelFitting`). `FeatureMode.Enabled` indexes the
    // registered `IModelFitProvider` companions + binds the fit-run job
    // handler; requires `JobScheduler = InProcessJobScheduler` (misconfigured
    // pair logs a Warn and skips). `FeatureMode.Disabled` (default) registers
    // nothing — zero cost (GP 13).
    registerModelFitting services config jobSchedulerInstance auditLog resolvedLogger

    // Register and schedule module-/app-declared
    // `ScheduledJobDeclaration`s against the resolved scheduler. The
    // declarations were accumulated by `ServerApp.addModule` (from
    // `ServerModule.JobHandlers`) and `ServerApp.withScheduledJob`
    // (composition-root-level crons). Empty list (the default) is a
    // no-op; modules then resolve
    // `IJobScheduler` from DI themselves after `Build`. A non-empty
    // list under `NoJobScheduler` emits one `Warn` and skips.
    registerScheduledJobDeclarations jobSchedulerInstance scheduledJobDeclarations resolvedLogger

    // Notification-preference substrate: the store singleton
    // + the `_platform.notifications.digest` job on the composed scheduler
    // (extracted to `ComposeNotifications.registerNotificationPreferences`).
    // The filter itself was applied to the channel inside
    // `buildNotificationStack`. No-op unless
    // `NotificationPreferences = EnabledNotificationPreferences _`.
    registerNotificationPreferences
        services
        notificationStack.NotificationPreferences
        jobSchedulerInstance
        resolvedLogger

    // Opt-in background DSR export/erasure substrate. Gated
    // on `DataSubjectRequests = Enabled { Async = true }`; registers the
    // blob-backed `IBackgroundExportStore` + the two job handlers so
    // `RequestExportAsync` runs large-tenant Article 15 exports off the
    // HTTP thread. No-op when async DSR is not enabled.
    registerDataSubjectRequestJobs
        services
        config
        resolvedBlobStorage
        jobSchedulerInstance
        auditLog
        resolvedNotificationChannel
        resolvedLogger

    // First-party + companion health checks +
    // opt-in smoke tests (extracted to
    // `ComposeHealthSmoke.registerHealthChecks` /
    // `ComposeHealthSmoke.registerSmokeTests`).
    registerHealthChecks services resolvedBlobStorage auth eventStore healthChecks

    registerSmokeTests
        services
        config
        resolvedBlobStorage
        resolvedNotificationChannel
        eventStore
        dataObjectStore
        auditLog
        jobSchedulerInstance
        smokeTests

    // First-party config validators + the one interleaved audit-chain
    // durability health check (extracted to
    // `ComposeConfigValidators.registerFirstPartyConfigValidators`).
    // Registration order is load-bearing — preserves the inline body
    // exactly. Companion-contributed `IConfigValidator` instances run
    // last so their preflight messages follow the first-party set.
    registerFirstPartyConfigValidators
        services
        config
        resolvedBlobStorage
        secretStore
        secretStorePreflightTimeout
        auth
        auditLog
        eventStore
        encryptionKeyResolver
        configValidators

    // Refuse a deployed posture (a container, a Kubernetes pod,
    // `ReplicaCount > 1`) left listening on the loopback default, and warn
    // when loopback there was stated explicitly (a sidecar topology).
    services.AddSingleton<ConfigValidation.IConfigValidator>(
        ServerBinding.ServerBindsConfiguredAddressValidator(
            listenPlan,
            ServerBinding.deployedSignals config ServerBinding.envValue
        )
        :> ConfigValidation.IConfigValidator
    )
    |> ignore

    // Refuse TOOLUP_ACCEPT_UNSEALED_START outside a local loopback run,
    // judged on every address the listener binds, whether or not the
    // composition declares a signed start.
    services.AddSingleton<ConfigValidation.IConfigValidator>(
        ServerBinding.UnsealedStartValidator(
            listenPlan,
            ServerBinding.unsealedStartSet,
            (fun () -> ServerBinding.notLocalLoopback config)
        )
        :> ConfigValidation.IConfigValidator
    )
    |> ignore

    // First-party CSP contributors (extracted to
    // `ComposeHealthSmoke.registerFirstPartyCspContributors`).
    registerFirstPartyCspContributors services config

    // Rate-limit middleware substrates (extracted
    // to `ComposeRuntimeServices.registerRateLimitMiddleware`).
    registerRateLimitMiddleware services config

    // FileManagement runtime + eviction
    // TTL propagation (extracted to
    // `ComposeRuntimeServices.registerFileManagementRuntime`).
    registerFileManagementRuntime services config usageLogInstance resolvedLogger resolvedNotificationChannel auditLog

    // `ITeamStore` + `IPendingInviteStore` +
    // `IPermissionStore` registrations (extracted to
    // `ComposeTeamRuntime.registerTeamPermissionStores`). Returns the
    // optional `TeamStore` so downstream consumers (BootstrapTeam,
    // ComposeScopeResolver) share the same object.
    let teamStoreOpt =
        registerTeamPermissionStores
            services
            config
            resolvedBlobStorage
            resolvedNotificationChannel
            resolvedLogger
            auditLog
            pendingInviteStoreOverride

    // Platform Admin store + one-shot bootstrap from
    // `TOOLUP_INITIAL_PLATFORM_ADMIN` (extracted to
    // `ComposeAuth.registerPlatformAdminStore`).
    let platformAdminStore =
        registerPlatformAdminStore services config resolvedBlobStorage auditLog resolvedLogger distributedLock

    // Post-`PlatformAdminStore` config
    // validators (extracted to
    // `ComposeTeamRuntime.registerPostBootstrapValidators`).
    registerPostBootstrapValidators
        services
        config
        authProvider
        platformAdminStore
        moduleSurfaceDefaults
        routeSurfaceOverrides
        (List.length shareTokenStoreDecorators)

    // One-shot BootstrapTeam runtime (extracted to
    // `ComposeTeamRuntime.bootstrapTeam`; a storage fault refuses at preflight).
    bootstrapTeam services teamStoreOpt resolvedLogger auditLog

    // Runtime PlatformKnowledgeBase
    // toggle (extracted to `ComposeAuth.registerPlatformRuntimeConfig`).
    let platformRuntimeConfig =
        registerPlatformRuntimeConfig services config resolvedBlobStorage resolvedLogger

    // Dev-convenience contributor (extracted to
    // `ComposeAuth.registerPlatformAdminDevDiagnostics`).
    registerPlatformAdminDevDiagnostics services platformAdminStore platformRuntimeConfig

    // `IConfigStore` + `IModuleQueryBus` +
    // `IFeatureFlagStore` / `FlagEvaluator` registrations (extracted
    // to `ComposeStores.registerConfigQueryAndFlagStores`).
    registerConfigQueryAndFlagStores
        services
        config
        configStoreInstance
        queryHandlers
        resolvedBlobStorage
        resolvedLogger
        resolvedActivitySink

    // Opt-in tenant-lifecycle hooks + snapshot (extracted to
    // `ComposeTenantLifecycle.registerTenantLifecycle`). Gated on
    // `config.TenantLifecycle = FeatureMode.Enabled`; the default
    // `FeatureMode.Disabled` is a no-op. Hooks resolve their substrate
    // lazily from the built provider at request time, so this runs
    // before companion registrations without ordering coupling.
    ComposeTenantLifecycle.registerTenantLifecycle services config

    // Companion DI registrations (AI, future distributed task
    // companions, etc.) run before scope resolution so they can
    // depend on SDK services being present. Through
    // `ServerApp.run` this is the consumer's own `ServiceConfig` followed by
    // every contribution on the app, in the order added
    // (`ServerApp.serviceConfig`), then the platform's run-time families.
    // The notification channel DI consumers resolve is composed by factory
    // (consent and send-policy filters over the stack's channel), so it
    // exists once the container is built; the substrate hands companions a
    // channel that forwards to it from that stage on.
    let composedNotifications =
        LateBound<INotificationChannel>("composed notification channel", resolvedNotificationChannel)

    // The slot is bound inside the factory of a once-at-start unit, so the
    // DI-resolved channel is read where the container builds it, before any
    // other hosted unit starts or any request arrives.
    Hosting.register
        services
        (BackgroundUnit.create "composed-notification-channel" OnceAtStart (fun sp ->
            composedNotifications.Bind(sp.GetRequiredService<INotificationChannel>())
            Hosting.atStart ignore))
    |> ignore

    // Every stage is built: hand the substrate to the staged contributions,
    // which read it at this fixed point (`Contribution.staged`).
    Substrate.register
        {
            Config = config
            Storage = resolvedBlobStorage
            SecretStore = secretStore
            Logger = resolvedLogger
            EventStore = eventStore
            AuditLog = auditLog
            Notifications = ComposedNotificationChannel(composedNotifications)
            MetricsSink = resolvedMetricsSink
            RateLimiter = rateLimiter
            JobScheduler = jobSchedulerInstance
            ActivitySink = resolvedActivitySink
        }
        services
    |> ignore

    match extensions.ServiceConfig with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    // Provider-profile OAuth token auto-refresh +
    // the live-status probe (extracted to
    // `ComposeJobs.registerProviderOAuth`). Deliberately AFTER the
    // `extensions.ServiceConfig` hook: the `IProviderProfile`, the
    // `IProviderOAuthFlow`s and the `IProviderEntryProbe` all arrive
    // through it, and a deployment with no provider-profile store
    // registers nothing at all here (GP 13).
    registerProviderOAuth services jobSchedulerInstance secretStore auditLog resolvedLogger

    // Giraffe stock-helper DI defaults (extracted to
    // `ComposeBootstrap.registerGiraffeDefaults`) — `INegotiationConfig`
    // + `Json.ISerializer` (FableConverters-backed) + `Xml.ISerializer`,
    // so consumer handlers can use `RequestErrors.*` / `negotiate` /
    // `json` without a `Giraffe.MissingDependencyException`. Every
    // registration is `TryAdd`-semantics and this runs AFTER the
    // `extensions.ServiceConfig` hook, so a consumer-registered
    // serializer / negotiation config always wins.
    registerGiraffeDefaults services

    // Per-request scope/subject/surface DI wiring
    // (extracted to `ComposeScopeResolver.registerScopeResolution`).
    // Resolves `ISubjectResolver` /
    // `SurfaceRequirementRegistry` / `IAnonymousSessionMigrator`
    // and registers them alongside the scoped `AccessContext` factory
    // + `IHttpContextAccessor` + session.
    registerScopeResolution
        services
        config
        teamStoreOpt
        resolvedNotificationChannel
        resolvedLogger
        moduleSurfaceDefaults
        routeSurfaceOverrides
        moduleRoutePrefixes
        subjectMigratorOverride

    // Every unit of background work is registered by now — the SDK's own,
    // the consumer's and every contribution's. Admission is decided here,
    // once, against the deployment's final configuration (`Hosting.admit`),
    // so no registration site's view of the configuration decides whether
    // its unit runs.
    Hosting.admit services config |> ignore

    // Capture the `IServiceCollection` descriptors before
    // `Build()` (extracted to
    // `ComposeDevDiagnostics.buildDevDiagnosticsCapture`). The capture
    // is small (~few KB) and built unconditionally; the runtime gate at
    // `devDiagnosticsRoutes` is what keeps the report off the wire in
    // production.
    let devDiagnosticsCapture =
        buildDevDiagnosticsCapture
            config
            dataTypeRegistrations
            handlers
            extensions
            effectiveNotifications
            persistentEventStore
            blobJobStore
            services

    let devRoutes = routeHandlers.DevDiagnosticsRoutes devDiagnosticsCapture

    // Opt-in config-introspection startup modes. Each runs an
    // introspection task and `exit`s the process WITHOUT binding a listener;
    // a normal boot (no mode flag present) runs the unchanged sequence in
    // the `NormalBoot` arm below, byte-for-byte (GP 13). `exit` has type
    // `'T`, so the early-exit arms type-check as the `IServerHost`
    // result alongside `buildAndRunHost`.
    match StartupModes.current () with
    | StartupModes.PrintConfig ->
        // Print BEFORE preflight so a config that would fail validation is
        // still dumped — diagnosing a bad config is the whole point. No
        // server boot; secrets redacted via the descriptor's IsSecret flag.
        // Each key carries the layer it resolved from, `--diff` narrows the
        // dump to the deployment's stated deviations, and `--json` prints it
        // as one JSON document.
        let argv = Environment.GetCommandLineArgs()
        let diffOnly = StartupModes.diffRequested argv

        if StartupModes.jsonRequested argv then
            StartupModes.printJson (StartupModes.renderConfigReportJson diffOnly ConfigKeys.all)
        else
            StartupModes.printConfigReport resolvedLogger diffOnly ConfigKeys.all

        exit 0

    | StartupModes.ValidateConfig ->
        // The preflight over every registered `IConfigValidator` (the
        // first-party `ComposeConfigValidators` set + companion validators).
        // Calls `ConfigValidatorAggregator.validate` directly (the same call
        // `runConfigPreflight` wraps) so we hold the outcomes to print — the
        // snapshot-singleton registration `runConfigPreflight` also does is
        // moot here, since we exit before the service provider is built. On
        // success: print the per-validator summary + exit 0. On any `Error`,
        // `validate` raises `ConfigPreflightFailedException` (whose message
        // IS the failure summary) — catch it, print the summary, and exit 1
        // deterministically rather than unwinding the stack. No listener binds.
        // Under `--json` the run logs nothing per validator, and the outcomes,
        // passing or failing, are printed as one JSON document instead.
        // A setting outside its rule was withheld from the readers when the
        // configuration was installed, so the root reached this arm; each is
        // one more validator answering an error here.
        let json = StartupModes.jsonRequested (Environment.GetCommandLineArgs())

        for validator in ConfigResolver.ruleValidators () do
            services.AddSingleton<ConfigValidation.IConfigValidator>(validator) |> ignore

        try
            let outcomes =
                ConfigValidatorAggregator.validate
                    services
                    (if json then None else Some resolvedLogger)
                    config.SkipPreflight

            if json then
                StartupModes.printJson (StartupModes.renderValidationJson outcomes)
            else
                StartupModes.printValidationSummary resolvedLogger outcomes

            exit 0
        with :? ConfigValidatorAggregator.ConfigPreflightFailedException as ex ->
            if json then
                StartupModes.printJson (StartupModes.renderValidationJson ex.Outcomes)
            else
                resolvedLogger.Error(ex.Message, None)

            exit 1

    | StartupModes.VerifyDeployment ->
        // The CI-invokable deployment verification report.
        // Composes whatever evidence the deployment registered, renders
        // the typed per-section verdicts + the not-proved statements, and
        // exits with the report's own exit code: NON-zero only when a
        // COMPOSED section failed or would not answer. A bare deployment
        // reports five `NotComposed` sections and exits 0 — a CI job that
        // reddened on the absence of an optional substrate would be
        // reporting the deployment's shape as a defect, and would be
        // switched off.
        //
        // A provider is built here because the report reads registered
        // services (the evidence, the grounding mutator, the audit log)
        // and the host's own provider does not exist until
        // `buildAndRunHost`. Ordinarily a second provider is a hazard —
        // two sets of singletons — but this arm terminates the process
        // without binding a listener, so there is never a second set
        // alive alongside the first. Disposed on the way out so the
        // audited-read row's sink flushes.
        //
        // Not gated on `ServerConfig.DeploymentVerification`: that field
        // mounts the ROUTE, and a deployment is entitled to verify itself
        // in CI without exposing the report on the wire.
        try
            use provider = services.BuildServiceProvider()

            let report =
                DeploymentVerificationReport.run provider StartupModes.CliVerificationActor
                |> Async.RunSynchronously

            resolvedLogger.Info(DeploymentVerification.render report)
            Console.Out.Flush()
            exit (DeploymentVerification.exitCode report)
        with ex ->
            // The gatherers are total, so reaching here means the
            // container itself could not be built. Report it as the
            // failure it is rather than as a report nobody can trust.
            resolvedLogger.Error(sprintf "--verify-deployment could not run: %s" ex.Message, Some ex)

            Console.Out.Flush()
            exit 1

    | StartupModes.Describe ->
        // The offline door onto the deployment's self-
        // description: the inspector panel, the verification report and the
        // seam reach, as JSON, from the composition root's own process and
        // with no listener bound. A provider is built here for the reason the
        // `VerifyDeployment` arm gives, and disposed on the way out so the
        // audited-read rows flush.
        //
        // The documents are rendered through the `DescribeRenderer`
        // `ServerApp.run` registered, because the inspector types compile
        // after this file. A host composed through `compose` directly
        // registered none, and is told so rather than handed an empty
        // description it could mistake for an empty deployment.
        //
        // Exit codes: the verification report's own (non-zero only when a
        // COMPOSED section failed or would not answer) when the report is
        // among the documents, else 0; 2 for a usage error; 1 when the
        // description could not be produced at all.
        let argv = Environment.GetCommandLineArgs()

        try
            use provider = services.BuildServiceProvider()

            match provider.GetService(typeof<StartupModes.DescribeRenderer>) with
            | :? StartupModes.DescribeRenderer as renderer ->
                match
                    renderer.Render(provider, StartupModes.describeSections argv, StartupModes.describePanel argv)
                    |> Async.RunSynchronously
                with
                | Ok(json, code) ->
                    match StartupModes.describeOut argv with
                    | Some path -> IO.File.WriteAllText(path, json)
                    | None -> StartupModes.printJson json

                    exit code
                | Error usage ->
                    Console.Error.WriteLine(sprintf "--describe: %s" usage)
                    exit 2
            | _ ->
                Console.Error.WriteLine
                    "--describe: this host registered no describe renderer. The renderer is registered by ServerApp.run; a host composed through the lower-level compose entry point has no composition snapshot to describe."

                exit 1
        with ex ->
            resolvedLogger.Error(sprintf "--describe could not run: %s" ex.Message, Some ex)
            Console.Out.Flush()
            exit 1

    | StartupModes.Health ->
        // Ask the running host whether it is ready, at the address this
        // host's own settings bind (the listen plan's first URL, a wildcard
        // asked on loopback), and exit with the answer. Nothing here starts
        // a host: a process that binds no listener has no endpoint to ask,
        // and says so with the code for no answer. The probe is a platform
        // client like any other, so an installed egress policy sees it; a
        // refusal reads as no answer, with the policy's reason.
        let reading =
            match listenPlan |> Option.bind (fun plan -> List.tryHead plan.Urls) with
            | Some listen ->
                use client = PlatformHttpClient.create EgressSurface.Other
                client.Timeout <- StartupModes.HealthTimeout

                StartupModes.probeHealth client (StartupModes.readinessUrl listen)
                |> Async.RunSynchronously
            | None -> StartupModes.noListener

        if StartupModes.jsonRequested (Environment.GetCommandLineArgs()) then
            StartupModes.printJson (StartupModes.renderHealthJson reading)
        else
            resolvedLogger.Info(StartupModes.renderHealth reading)
            Console.Out.Flush()

        exit (StartupModes.healthExitCode reading)

    | StartupModes.RunOperatorTask ->
        // One contributed operator task, run against the composed services
        // with no listener bound: the door `toolup facts migrate` drives. A
        // provider is built here for the reason the `VerifyDeployment` arm
        // gives, and disposed on the way out so the task's audit rows flush.
        //
        // Exit codes: the task's own; 2 when no task of that name was
        // composed (the composed names are listed) or the flag carries no
        // name; 1 when the task raised.
        let argv = Environment.GetCommandLineArgs()

        let emit (text: string) =
            match StartupModes.operatorTaskOut argv with
            | Some path -> IO.File.WriteAllText(path, text)
            | None ->
                Console.Out.Write text
                Console.Out.Flush()

        match StartupModes.operatorTask argv with
        | None ->
            Console.Error.WriteLine "--operator-task: name the task to run (--operator-task <name> [arguments])."
            exit 2
        | Some(name, args) ->
            try
                use provider = services.BuildServiceProvider()

                let tasks = provider.GetServices<StartupModes.OperatorTask>() |> List.ofSeq

                match
                    tasks
                    |> List.tryFind (fun t -> String.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
                with
                | Some task ->
                    let text, code = task.Run(provider, args) |> Async.RunSynchronously
                    emit text
                    exit code
                | None ->
                    let composed =
                        match tasks with
                        | [] -> "none - a companion contributes its tasks when it is composed"
                        | _ ->
                            tasks
                            |> List.map (fun t -> sprintf "%s (%s)" t.Name t.Summary)
                            |> String.concat "; "

                    Console.Error.WriteLine(
                        sprintf "--operator-task: this host composed no task named '%s'. Composed: %s" name composed
                    )

                    exit 2
            with ex ->
                resolvedLogger.Error(sprintf "--operator-task %s could not run: %s" name ex.Message, Some ex)
                Console.Out.Flush()
                exit 1

    | StartupModes.NormalBoot ->
        // Companion config preflight (extracted to
        // `ComposeBootstrap.runConfigPreflight`). Runs every registered
        // `IConfigValidator` in parallel and registers the outcome
        // `PreflightSnapshot` singleton. Must run after every companion has
        // had a chance to call `services.AddSingleton<IConfigValidator>(...)`
        // and before `HealthCheckAggregator.register`.
        runConfigPreflight services config resolvedLogger

        // CSP aggregate registration (extracted to
        // `ComposeBootstrap.registerCspAggregate`). Must run after the
        // `extensions.ServiceConfig` hook (companions registered) and
        // before `builder.Build()` seals the collection.
        registerCspAggregate services config

        // Flush every registered `IHealthCheck` (first-party +
        // companion-contributed) into BCL's `AddHealthChecks` pipeline.
        // Must run after every companion has had a chance to call
        // `services.AddSingleton<IHealthCheck>(...)` and before
        // `builder.Build()` (which makes the service collection
        // immutable).
        HealthCheckAggregator.register services

        // `Build()` branch by `ProcessProfile` + post-Build
        // ConfigDrift + configurePipeline + IServerHost return (extracted
        // to `ComposeBootstrap.buildAndRunHost`). The shared `ILogger`
        // resolution assertion + `ConfigDriftDetector` invocation run on
        // both branches; the Web path drives the middleware pipeline via
        // `configurePipeline` and returns `createWebHost`; the worker
        // path skips the pipeline and returns `createWorkerHost`.
        buildAndRunHost
            config
            webBuilder
            workerBuilder
            resolvedBlobStorage
            auditLog
            resolvedLogger
            resolvedMetricsSink
            extensions
            routeHandlers.Router
            devRoutes