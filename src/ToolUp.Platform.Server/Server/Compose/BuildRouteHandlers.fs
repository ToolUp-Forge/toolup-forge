module ToolUp.Platform.Compose.BuildRouteHandlers

open Giraffe
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Infra.BlobEncryption
open ToolUp.Platform.DataSubjectRequestApi
open ToolUp.Platform.Audit.DataSubjectRequestApiHandler
open ToolUp.Platform.Files.FileManagement
open ToolUp.Platform.FileProcessor
open ToolUp.Platform.Audit.IDataExporter
open ToolUp.Platform.Compose.PlatformApiHandler
open ToolUp.Platform.Compose.PlatformSchema
open ToolUp.Platform.Compose.RemotingHelpers
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Scope.Teams
open ToolUp.Platform.Usage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Files

// ─── compose phase: route handlers ───────────────────────────────────
//
// The `router` thunk and the `devDiagnosticsRoutes` builder, returned
// for `compose` to mount once `app` is built. The block is pure list
// construction (no DI side effects); the two store-instance `ref`s are
// captured by the MaintenanceApi thunks and populated later by the
// infra/scheduler builders.
type RouteHandlers = {
    Router: HttpHandler list -> HttpHandler
    DevDiagnosticsRoutes: DevDiagnosticsHandler.DevDiagnosticsCapture -> HttpHandler list
}

// 0.5.14 — module-level resolver. Surfaces unregistered services as a
// named-type Exception instead of the generic NullReferenceException
// the F# `:?>` cast emits when boxing-then-UnboxGeneric a null. F#
// inner-let bindings can't carry explicit type parameters, so this
// lives at module scope.
let inline private requireService<'t> (ctx: HttpContext) : 't =
    match ctx.RequestServices.GetService(typeof<'t>) with
    | null ->
        failwithf
            "Required DI service '%s' is not registered. Check the consumer's \
             ServerConfig composition — the SDK auto-injects ITeamStore + \
             IShareTokenStore + IAuditLog by default, but a consumer override may \
             have removed one."
            typeof<'t>.FullName
    | svc -> svc :?> 't

/// Phase 1046 — the ONE predicate for "this deployment mounts
/// `FileManagementApi`": some composed module declares a data type. The
/// route composition below mounts the API on it, and `PlatformInfoApi`
/// advertises the same answer (`PlatformInfo.FileManagementMounted`), so
/// the client shell reads the server's decision rather than guessing it
/// from its own data-manager slot.
let fileManagementMounted (dataTypes: DataType list) : bool = not dataTypes.IsEmpty

/// The ONE predicate for "this deployment mounts the
/// notification stream": notifications are on. The route composition below
/// mounts `/api/notifications` on it, and `PlatformInfoApi` advertises the
/// same answer (`PlatformInfo.NotificationsMounted`), so a shell that holds
/// its stream for the answer never opens one on a server that serves none.
let notificationsMounted (effectiveNotifications: NotificationMode) : bool =
    match effectiveNotifications with
    | NoNotifications
    | NoNotificationsExplicit -> false
    | _ -> true

/// The ONE predicate for "the platform mounts `IPresenceApi`":
/// `ServerConfig.Presence` is on, the flag that also registers the presence
/// substrate. The route composition below mounts the API on it, and
/// `PlatformInfoApi` advertises it (`PlatformInfo.PresenceServed`), so a shell
/// that holds its heartbeat for the answer sends none to a server without it.
let presenceMounted (config: ServerConfig) : bool =
    match config.Presence with
    | FeatureMode.Enabled -> true
    | FeatureMode.Disabled -> false

let buildRouteHandlers
    (config: ServerConfig)
    (handlers: HttpHandler list)
    (dataTypes: DataType list)
    (extensions: ComposeExtensions)
    (transactionalSinks: INotificationSink list)
    (encryptionKeyResolver: IBlobEncryptionKeyResolver option)
    (effectiveNotifications: NotificationMode)
    (persistentEventStore: PersistentEventStore.PersistentEventStore option)
    (blobJobStore: JobStore.BlobJobStore option)
    : RouteHandlers =

    let fileApiMounted = fileManagementMounted dataTypes
    let streamMounted = notificationsMounted effectiveNotifications

    let fileManagementHandler =
        if fileApiMounted then
            [ makeApi FileManagement.fileManagementApi ]
        else
            []

    // Column-mapping API — mounted only when the mapping-aware Data
    // Manager substrate is enabled (`ColumnMapping = FeatureMode.Enabled`).
    // The store it resolves is registered by
    // `ComposeStores.registerColumnMappingStore` under the same flag.
    let columnMappingHandler =
        match config.ColumnMapping with
        | FeatureMode.Enabled -> [ makeApi ColumnMappingApiHandler.columnMappingApi ]
        | FeatureMode.Disabled -> []

    // Configuration API is always auto-injected; the handler itself
    // short-circuits on empty `ModuleConfigs` (ListModules returns
    // []) and on Anonymous mode (no config scope), so registering it
    // unconditionally is zero-cost when unused. The SDK's default
    // `_platform` schema is merged in here so `currencySymbol` (and
    // any future platform-level field) is visible in the admin UI
    // without every app having to declare it. When any transactional
    // sink is registered, the SDK-shipped `_platform.notification_prefs`
    // schema is merged in too so the admin UI surfaces team-wide kill
    // switches for email / SMS / push without each app re-declaring
    // the schema.
    let mergedModuleConfigs =
        let withPlatform =
            if config.IncludePlatformDefaults then
                mergePlatformSchema config.ModuleConfigs
            else
                // Opt-out path: skip the SDK-shipped _platform schema
                // prepend. Apps that opt out and supply their own
                // `_platform` entry get plain pass-through (no merge
                // with the SDK default fields).
                config.ModuleConfigs

        // Phase 5e — per-tenant branding. The four `_platform` branding
        // fields (app name / primary colour / logo / favicon) are merged
        // into the platform schema only when the deployment is team-
        // scoped. Branding is meaningless without a team to scope it to,
        // so Anonymous / Individual / AuthenticatedEphemeral deployments
        // never see the fields and pay nothing (GP 13). Defaults resolve
        // client-side from `ClientConfig`, so a team-scoped deployment
        // that sets no overrides renders byte-for-byte as before.
        let withBranding =
            if DeploymentConfig.hasTeamScope config then
                mergeBrandingSchema withPlatform
            else
                withPlatform

        let withPrefs =
            if List.isEmpty transactionalSinks then
                withBranding
            else
                mergeNotificationPrefsSchema withBranding

        // When usage metering is enabled, the admin UI surfaces the
        // per-team quota tab without requiring every app to re-declare
        // the schema. FeatureMode.Disabled deployments skip the merge so the
        // tab does not appear at all.
        match config.UsageMetering with
        | FeatureMode.Disabled -> withPrefs
        | FeatureMode.Enabled -> mergeUsageSchema withPrefs

    let configHandler = [ makeApi (ConfigHandler.configApi mergedModuleConfigs) ]

    // Feature-flag API is always auto-injected; the handler short-
    // circuits on empty `FeatureFlags` (returns an empty map) so
    // registering unconditionally is zero-cost when unused.
    let featureFlagHandler = [ makeApi (FeatureFlagHandler.featureFlagApi config.FeatureFlags) ]

    // Phase 637 — module-visibility admin API. Mounted only when the
    // deployment opted in via `ServerConfig.ModuleVisibility`; the default
    // `NoModuleVisibility` skips the route entirely, so no
    // `IModuleVisibilityStore` is resolved and the surface returns 404 —
    // which is also the honest answer, since nothing there could be
    // configured (GP 13). The candidate list handed to the handler is
    // `config.ModuleNames`, i.e. the composed module surface, so the
    // editor can never drift from what the deployment actually registers.
    let moduleVisibilityHandler: HttpHandler list =
        match config.ModuleVisibility with
        | NoModuleVisibility -> []
        | SurfacingModuleVisibility
        | EnforcedModuleVisibility -> [ makeApi (ModuleVisibilityApiHandler.moduleVisibilityApi config.ModuleNames) ]

    // Phase 528 — session-security API (active sessions, revoke one,
    // sign-out-everywhere, team-admin force-revoke). Mounted only when
    // `ServerConfig.Stores.SessionRegistry` selects a backend — which is the SAME
    // flag that registers `ISessionRegistry` into DI, so the route can
    // never resolve a null store, and the default `NoSessionRegistry`
    // mounts nothing at all (the surface 404s; GP 13).
    let sessionHandler: HttpHandler list =
        match config.Stores.SessionRegistry with
        | NoSessionRegistry -> []
        | BlobSessionRegistry _
        | CustomSessionRegistry _ -> [ makeApi SessionApiHandler.sessionApi ]

    // Webhook admin API. Mounted only when the deployment opted in via
    // `ServerConfig.Webhooks = FeatureMode.Enabled`; the lightweight
    // `FeatureMode.Disabled` default skips the route entirely so the proxy
    // surface returns 404 and no `IWebhookRegistry` is resolved.
    let webhookHandler: HttpHandler list =
        match config.Webhooks with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi WebhookApiHandler.webhookApi ]

    // Phase 7b — user-authored schema authoring API. Mounted only when
    // `ServerConfig.UserSchemaAuthoring = FeatureMode.Enabled`; the
    // default `FeatureMode.Disabled` skips the route entirely so no
    // `IUserSchemaStore` is resolved and the surface returns 404 (GP 13).
    let userSchemaHandler: HttpHandler list =
        match config.UserSchemaAuthoring with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi UserSchemaApiHandler.userSchemaApi ]

    // Presence + soft-lock API over the presence substrate. Mounted only
    // where `presenceMounted` holds, the flag that also registers
    // `IPresenceTracker` / `IEntityLockStore` into DI, so the route can never
    // resolve a null substrate, and the default `FeatureMode.Disabled` mounts
    // nothing at all (the surface 404s; GP 13). A deployment that mounts its
    // own presence API over the resolved services keeps working; what
    // `PlatformInfo.PresenceServed` says of it is `ServedModuleApis.presence`.
    let presenceHandler: HttpHandler list =
        if presenceMounted config then
            [ makeApi PresenceApiHandler.presenceApi ]
        else
            []

    // Cross-module query bus API. Auto-injected so client-side modules
    // can reach the bus without extra wiring. The server resolves
    // `AccessContext` from DI per request and forwards to the
    // in-process `IModuleQueryBus`; permission checks happen inside the
    // bus (not here) so the same `Ask` path covers both client→server
    // and server→server calls. No permission guard at the HTTP layer
    // because the bus returns `PermissionDenied` as a typed error in
    // the response body — clients branch on it without parsing a 403.
    let moduleQueryBusHandler: HttpHandler list = [
        makeApi (fun (ctx: HttpContext) ->
            let bus =
                ctx.RequestServices.GetService(typeof<IModuleQueryBus>) :?> IModuleQueryBus

            let accessContext =
                AccessContext.tryResolve ctx.RequestServices
                |> Option.defaultWith (fun () -> AccessContext.unresolved "BuildRouteHandlers")

            {
                Ask = fun request -> bus.Ask(accessContext, request)
            }
            : IModuleQueryBusApi)
    ]

    // Generic real-time notification SSE endpoint. Resolves the channel
    // and the shared `SSEConnectionManager` from DI per request so that
    // app-replaced `INotificationChannel` implementations (Redis, NATS,
    // future Orleans / Akka) plug in without touching the route.
    //
    // Skipped entirely when notifications are off (`notificationsMounted`)
    // so the lightweight default mounts no SSE endpoint, and the client is
    // told so on `PlatformInfo.NotificationsMounted`. The DI
    // registration falls through to the no-op channel (below) so
    // `TeamStore` / `JobScheduler` constructors still work even though
    // no client can subscribe.
    let notificationRoutes: HttpHandler list =
        if not streamMounted then
            []
        else
            [
                route "/api/notifications"
                >=> fun next ctx ->
                    let channel =
                        ctx.RequestServices.GetService(typeof<INotificationChannel>) :?> INotificationChannel

                    let manager =
                        ctx.RequestServices.GetService(typeof<SSEConnectionManager>) :?> SSEConnectionManager

                    // `SseAuthMode` threads through so the handler's
                    // shared scope resolution can refuse unauthenticated
                    // connects under CookieRequired instead of trusting a
                    // client-supplied ?userId=.
                    NotificationHandler.notificationHandler channel manager config.SecurityPosture.SseAuthMode next ctx
            ]

    // Dev diagnostics endpoint (`/dev/inspect`). Runtime-gated via
    // `ServerConfig.EnableDevEndpoints` (default `false`); deployments
    // that don't opt in get a clean 404 from the Giraffe terminal
    // middleware. The capture (module snapshots, service descriptor
    // list, total handler counts) is built later, after `services` is
    // fully populated but before `app = builder.Build()`.
    //
    // The Phase 9n `/dev/bundle` endpoint composes the same capture
    // (plus the audit log + event store + preflight snapshot + health
    // probes resolved per-request) into a one-shot tar archive.
    // Appended here so the same `EnableDevEndpoints` gate covers both
    // surfaces — no second runtime config flag for what is the same
    // operator workflow.
    let devDiagnosticsRoutes (capture: DevDiagnosticsHandler.DevDiagnosticsCapture) : HttpHandler list =
        if config.EnableDevEndpoints then
            DevDiagnosticsHandler.routes config capture
            @ [ DiagnosticBundleHandler.route config capture ]
            // Phase 120 — /dev/auth-denials rollup under the same gate.
            @ [ AuthDenialsDiagnosticsHandler.route ]
        else
            []

    // Encryption admin handler (POST
    // /api/_platform/encryption/destroy-scope-key/{scopeId}). Mounted
    // only when an `IBlobEncryptionKeyResolver` is registered. The
    // handler internally checks whether the resolver supports per-scope
    // destruction (only `PerScopeKeyResolver` does); other resolvers
    // return 400 with a clear message. Token-gated via
    // `TOOLUP_ADMIN_TOKEN` env var so this surface is locked down even
    // on deployments that opt into encryption.
    let encryptionAdminHandler =
        match encryptionKeyResolver with
        | Some _ -> EncryptionAdminHandler.routes
        | None -> []

    // Phase 320 — external-compute completion-callback ingress (POST
    // /_platform/external-compute/callback). Mounted only when the
    // deployment composed an external-compute backend; a deployment on
    // the `FeatureMode.Disabled` default has no such path at all and the
    // Giraffe terminal middleware answers a clean 404 (GP 13).
    //
    // Gated on the config rather than on the presence of an
    // `IExternalHandleStore`, deliberately: an opted-in deployment whose
    // blob backend cannot do conditional writes has no store, and a
    // silently-absent endpoint there would look identical to a
    // misconfigured backend URL. The handler answers 503 with the
    // remedy named instead.
    let externalComputeCallbackHandler =
        match config.ExternalCompute with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> ExternalComputeCallback.routes

    // Job API auto-injected when the scheduler is enabled.
    // `NoJobScheduler` deployments skip the route entirely; clients
    // calling the JobApi proxy on such a deployment receive a 404
    // from the Giraffe terminal middleware (the proxy surface is
    // optional, callers tolerate absence).
    let jobApiHandler: HttpHandler list =
        match config.JobScheduler with
        | NoJobScheduler -> []
        // Phase 9c.E — the Job API is written against `IJobScheduler` /
        // `IJobStore`, never against an implementation, so every mode
        // that registers those two mounts the same route.
        | InProcessJobScheduler
        | QuartzJobScheduler _ -> [ makeApi JobApiHandler.jobApi ]

    // MaintenanceApi always registered. Each method reads the
    // typed stores compose built via the thunk arguments and
    // returns a clear error when the corresponding store mode is
    // disabled. Owner/Admin gated server-side.
    let maintenanceApiHandler: HttpHandler list = [
        makeApi (
            MaintenanceApiHandler.maintenanceApi (fun () -> persistentEventStore |> Option.map _.Rebuild) (fun () ->
                blobJobStore |> Option.map _.Rebuild)
        )
    ]

    // Phase 600 — model-execution submitter API, mounted only when the
    // deployment opts in (GP 13). Mirrors the JobApi route's opt-in
    // shape — disabled deployments return 404 to the proxy surface;
    // per-substrate absence is a typed refusal inside the handler.
    let modelExecutionApiHandler: HttpHandler list =
        match config.ModelExecution with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi ModelExecutionApiHandler.modelExecutionApi ]

    // Data ingestion API auto-injected when the substrate is enabled.
    // Mirrors the JobApi route's opt-in shape — disabled deployments
    // return 404 to the proxy surface.
    let dataIngestionApiHandler: HttpHandler list =
        match config.DataIngestion with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi DataIngestionApiHandler.dataIngestionApi ]

    // Phase 10a — module data-migration admin API. Same opt-in shape:
    // a deployment on `NoDataMigrations` mounts nothing and the paths
    // 404 from the Giraffe terminal middleware. Both opted-in modes
    // mount it — `ManualDataMigrations` exists precisely so the
    // trigger is reachable while the startup sweep is not registered.
    let dataMigrationApiHandler: HttpHandler list =
        match config.DataMigrations with
        | NoDataMigrations -> []
        | EnabledDataMigrations
        | ManualDataMigrations -> [ makeApi MigrationApiHandler.dataMigrationApi ]

    // OAuth Authorization Code endpoints. Same opt-in shape as the
    // data-ingestion API; disabled deployments produce an empty handler
    // list so /api/oauth/* paths 404 from the Giraffe terminal
    // middleware. Companion `IOAuthCredentialFlow` implementations are
    // resolved per-request inside the handler by URL `{flowName}`
    // segment, so no route construction here depends on the flow
    // registration order.
    let oauthFlowRoutes: HttpHandler list =
        match config.DataIngestion with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> OAuthFlowHandler.routes

    // Phase 10g — OAuth 1.0a three-legged flow routes, gated on its own
    // opt-in mode (independent of the OAuth 2.0 / DataIngestion substrate).
    let oauth1aFlowRoutes: HttpHandler list =
        match config.OAuth1a with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> OAuth1aFlowHandler.routes

    // HealthMonitor admin API. Always auto-injected; request-scoped
    // Owner/Admin gate inside the handler short-circuits Anonymous and
    // Member-role callers, so unconditional registration is zero-cost
    // when the deployment doesn't enable the HealthMonitor sidebar
    // entry. The handler resolves the per-request `AccessContext` from
    // `HttpContext.Items` (Subject-first model), so no deployment-wide
    // mode needs to be closed over here.
    let healthMonitorApiHandler: HttpHandler list = [ makeApi HealthMonitorApiHandler.healthMonitorApi ]

    // Phase 9p.A — ServiceStatusBoard composite admin API. Always
    // auto-injected; request-scoped Platform-Admin gate inside the
    // handler short-circuits non-admin callers, so unconditional
    // registration is zero-cost when the deployment doesn't enable the
    // ServiceStatusBoard sidebar entry. The whole `ServerConfig` is
    // closed over so the handler reads the per-section mode fields
    // (`JobScheduler` / `RateLimiter` / `ConfigDriftDetection` /
    // `SmokeTest`) at compose time rather than re-resolving them per
    // request.
    let serviceStatusBoardApiHandler: HttpHandler list = [
        makeApi (ServiceStatusBoardApiHandler.serviceStatusBoardApi config)
    ]

    // Phase 177 — deployment-readiness scorecard. Opt-in: mounted only
    // when `ServerConfig.DeploymentReadiness = FeatureMode.Enabled`,
    // so an unopted deployment 404s the route and is byte-for-byte
    // unchanged (GP 13). The request-scoped Platform-Admin gate inside
    // the handler short-circuits Anonymous / non-admin callers. The whole
    // `ServerConfig` is closed over so the handler reads the per-source
    // mode fields at compose time rather than re-resolving them per
    // request.
    let deploymentReadinessApiHandler: HttpHandler list =
        match config.DeploymentReadiness with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi (DeploymentReadinessReport.deploymentReadinessApi config) ]

    // Phase 686 — deployment verification report. Same opt-in shape as
    // the readiness scorecard above, and mounted independently of it:
    // readiness asks whether the deployment can serve now, verification
    // asks whether the evidence it has already produced still holds. The
    // handler takes no `ServerConfig` because every section resolves from
    // the request's own service provider (the composed evidence, the
    // grounding mutator, the audit log) — an absent source reads as an
    // honestly `NotComposed` section rather than an error.
    let deploymentVerificationApiHandler: HttpHandler list =
        match config.DeploymentVerification with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [ makeApi DeploymentVerificationReport.deploymentVerificationApi ]

    // Usage admin route. Auto-injected unconditionally so the client
    // dashboard's `IUsageQueryApi` proxy never 404s in mode-mismatched
    // deployments. The default `ClientConfig.UsageDashboard =
    // SlotFill.Default` renders the sidebar entry in any
    // non-Anonymous mode; the default `ServerConfig.UsageMetering =
    // FeatureMode.Disabled` resolves `IUsageLog` to `NoOpUsageLog` so the
    // handler returns empty results — admin UI shows the "no usage
    // records" state until a deployment opts in to
    // `FeatureMode.Enabled`. Owner / Admin gating is enforced inside
    // the handler (`ensureReadAllowed`). Route shape:
    // `/api/_platform/usage/*` via the shared `UsageQueryApi.routeBuilder`
    // so admin clients can discover the endpoint by path alone.
    let usageQueryApiHandler: HttpHandler list = [
        Api.make (UsageQueryApiHandler.usageQueryApi, routeBuilder = UsageQueryApi.routeBuilder)
    ]

    // Phase 529 — audit-trail viewer route. Auto-injected unconditionally
    // for the same reason `usageQueryApiHandler` above is: the client
    // module's default is ON, and a proxy that 404s cannot tell the
    // operator "this deployment keeps no audit trail" from "this
    // deployment is broken". The pairing is with `ServerConfig.AuditLog`
    // — whose default `FeatureMode.Disabled` resolves `IAuditLog` to
    // `NoOpAuditLog`, so nothing is recorded — and the mode is handed to
    // the handler rather than read off DI because the handler reads the
    // event store directly (it needs the persisted envelope's `Id` and
    // `OccurredAt`, which `IAuditLog.GetAuditTrail` drops). Under
    // `FeatureMode.Disabled` it therefore short-circuits to an empty result rather
    // than surfacing residue a deployment has since switched off.
    // Owner/Admin gating and caller-scope isolation are enforced inside
    // the handler. Route shape: `/api/_platform/audit/*`.
    let auditViewApiHandler: HttpHandler list = [
        Api.make (AuditViewApiHandler.auditViewApi config.AuditLog, routeBuilder = AuditViewApi.routeBuilder)
    ]

    // Phase 171 — Home / Overview landing route. Auto-injected
    // unconditionally so the client Home module's `IHomeOverviewApi`
    // proxy never 404s; the module itself is opt-in client-side
    // (`ClientConfig.Slots.HomeModule = SlotFill.Default`), so a deployment
    // that doesn't enable it simply never calls this route (GP 13).
    // Scope + `RequiresClaim "scope"` gating is enforced by the
    // dispatcher + handler. Route shape: `/api/_platform/home/*` via
    // the shared `HomeOverviewApi.routeBuilder`.
    let homeOverviewApiHandler: HttpHandler list = [
        Api.make (HomeOverviewApiHandler.homeOverviewApi, routeBuilder = HomeOverviewApi.routeBuilder)
    ]

    // /metrics route. Mounted only when FeatureMode.Enabled.
    // FeatureMode.Disabled produces an empty list so the route does not
    // exist on the routing table; deployments without metrics enabled
    // get a clean 404 from the Giraffe terminal middleware, not an
    // empty 200 response. The handler itself resolves
    // PrometheusMetricsSink from DI per-request so route construction
    // here doesn't depend on the sink-registration block which lives
    // later in compose.
    let metricsRoutes: HttpHandler list =
        match config.Observability.MetricsEndpoint with
        | FeatureMode.Enabled -> MetricsEndpoint.routes
        | FeatureMode.Disabled -> []

    let platformAdminApiHandler: HttpHandler list = [ makeApi PlatformAdminApiHandler.platformAdminApi ]

    // 0.5.7 — IUserDirectoryApi mount. Always-on so the client typeahead
    // resolves at runtime regardless of whether a directory companion
    // is wired; the handler short-circuits to Ok [] when DI has no
    // IUserDirectory registered, so deployments without a companion pay
    // a single per-request DI miss and return an empty suggestion list.
    let userDirectoryApiHandler: HttpHandler list = [ makeApi UserDirectoryApiHandler.userDirectoryApi ]

    // Phase 936 — TeamOutputVisibilityApi mount. Always-on, like the user
    // directory above: a team-settings client resolves it in every
    // deployment, and until team output visibility is composed
    // (`FactsComposeOptions.TeamOutputVisibility`) it answers "not enabled"
    // and refuses a change. Moved here from the AI companion, which
    // mounted it only in deployments that composed the assistant.
    let teamOutputVisibilityApiHandler: HttpHandler list = [ makeApi TeamPolicyStore.teamOutputVisibilityApi ]

    // Phase 3d — ITeamInviteApi mount. Auto-injected unconditionally
    // so the client `Api.makeProxy<ITeamInviteApi>` (used by the
    // `/invite/{token}` accept page and `TeamManagerUI`'s invite UI)
    // resolves at runtime. The handler itself gates on Owner/Admin
    // for issue/revoke/list and on authenticated-not-anonymous for
    // accept; Anonymous-mode callers reach the route via the existing
    // `AuthEnforcementMiddleware` carve-out so the accept page can
    // surface a "Sign in to accept" UI when the visitor is not yet
    // authenticated. Resolves per-request: ITeamStore, IShareTokenStore,
    // IAuditLog, ServerConfig (for PublicBaseUrl) all flow through DI.
    let teamInvitationApiHandler: HttpHandler list = [
        Api.make (
            (fun (ctx: HttpContext) ->
                let shareTokenStore = requireService<IShareTokenStore> ctx
                let teamStore = requireService<ITeamStore> ctx
                let auditLog = requireService<IAuditLog> ctx

                TeamInvitationHandler.teamInvitationApi shareTokenStore teamStore auditLog config ctx),
            routeBuilder = TeamInviteApi.routeBuilder
        )
    ]

    // `GET /api/csrf-token`. Always mounted. With hardening
    // opted in it mints a token; under `NoSecurityHardening` it answers
    // `204 No Content` with no body, no cookie and no caching, which the
    // client reads as "tokens are not in use here" — no header, no
    // warning. It changes no check: `CsrfMiddleware` decides from the
    // posture alone.
    let csrfTokenRoutes: HttpHandler list =
        match config.SecurityPosture.SecurityHardening with
        | NoSecurityHardening -> [
            GET
            >=> route Csrf.TokenPath
            >=> setHttpHeader "Cache-Control" "no-store"
            >=> Successful.NO_CONTENT
          ]
        | _ -> [ Csrf.tokenRoute ]

    // Phase 133 — BFF-style server-set auth-cookie reflection endpoint
    // (`POST` / `DELETE /api/auth/session`). Mounted only when
    // `ServerConfig.SecurityPosture.AuthCookieIssuance = FeatureMode.Enabled`; the
    // default `FeatureMode.Disabled` produces an empty list so the path
    // 404s from the Giraffe terminal middleware and an existing
    // deployment is byte-for-byte unchanged (GP 11). When enabled, a
    // client on `AuthConfig.HttpOnlySession = FeatureMode.Enabled`
    // posts its freshly-acquired JWT here once; the handler validates it
    // via the registered `IAuthProvider` and reflects it into an
    // `HttpOnly; Secure; SameSite=Strict` cookie so the bearer never
    // lives in JS-readable storage.
    let authSessionRoutes: HttpHandler list =
        match config.SecurityPosture.AuthCookieIssuance with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> AuthSession.routes

    // Phase 9o — post-deploy smoke-test endpoint
    // (`GET /api/_internal/smoke`). Mounted only when
    // `ServerConfig.SmokeTest = FeatureMode.Enabled`; the default
    // `FeatureMode.Disabled` produces an empty list so the route does not
    // exist on the routing table and deployments without smoke
    // enabled get a clean 404 from the Giraffe terminal middleware.
    // The handler itself gates on `TOOLUP_SMOKE_TOKEN` so even an
    // enabled-smoke deployment is closed to anyone without the
    // deploy script's shared secret.
    let smokeTestRoutes: HttpHandler list =
        match config.SmokeTest with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> SmokeTestHandler.routes

    // Phase 59 — consent-audit endpoint. Mounted only when
    // `ServerConfig.ConsentAudit = FeatureMode.Enabled`; default
    // `FeatureMode.Disabled` produces an empty list so the path 404s and
    // client-side consent capture stays purely browser-local
    // (localStorage / CMP-host state).
    let consentAuditRoutes: HttpHandler list =
        match config.ConsentAudit with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> ConsentApiHandler.routes

    // Phase 60 — ad analytics endpoints (impression + click). Mounted
    // only when `ServerConfig.AdAnalytics = FeatureMode.Enabled`; the
    // default `FeatureMode.Disabled` produces an empty list so client-side
    // `ServerSinkAdAnalytics` posts 404 (the sink swallows the error,
    // matching its best-effort contract).
    let adAnalyticsRoutes: HttpHandler list =
        match config.AdAnalytics with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> AdAnalyticsApiHandler.routes

    // Phase 163 — end-user product-telemetry fan-out endpoint. Mounted
    // only when `ServerConfig.Observability.TelemetrySink = FeatureMode.Enabled`; the
    // default `FeatureMode.Disabled` yields an empty list, so the route does
    // not exist on the routing table and a deployment that composes no
    // analytics is byte-for-byte unchanged (GP 13). The client-side
    // `Telemetry.track` helper swallows the resulting 404, matching its
    // best-effort contract.
    let telemetryRoutes: HttpHandler list =
        TelemetryApiHandler.routesFor config.Observability.TelemetrySink

    // Phase 62 — premium claim endpoints (read + grant + revoke).
    // Always mounted — the read endpoint short-circuits to NotPremium
    // for anonymous callers, the write endpoints gate themselves on
    // Platform-Admin role inside the handler. The default
    // NoOpUserClaims impl makes the writes succeed without touching
    // any provider, so audit-trail captures operator intent even on
    // deployments that haven't wired a concrete IUserClaims.
    let premiumApiRoutes: HttpHandler list = GrantPremiumApiHandler.routes

    // Phase 61 — PlatformAdmin public-utility admin endpoints.
    // `AdUnitConfigApi` is mounted only when EntityStore is enabled
    // (the CRUD persists to `IEntityStore<AdSlotEntity>`); disabled
    // deployments 404 from the Giraffe terminal middleware so the
    // client widget's substrate-stub keeps surfacing the right
    // diagnostic. The other two endpoints always mount because their
    // substrate (`IRateLimitStore`, `IUserClaims`) ships with a
    // default in-process / no-op impl — the handlers gate themselves
    // on Platform-Admin role and degrade to empty / configurable
    // results when the deployment hasn't wired a concrete impl.
    let adUnitConfigRoutes: HttpHandler list =
        match config.Stores.EntityStore with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> AdUnitConfigApi.routes

    let rateLimitEventApiRoutes: HttpHandler list = RateLimitEventApi.routes

    let premiumUserApiRoutes: HttpHandler list = PremiumUserApi.routes

    // Phase 9w — Datadog readback endpoints (monitors / logs / metric).
    // Mounted only when `ServerConfig.Observability.DatadogReadback =
    // EnabledDatadogReadback`; the default `NoDatadogReadback` produces
    // an empty list, so a deployment that does not read from Datadog
    // carries no route at all (GP 13).
    let datadogReadbackRoutes: HttpHandler list =
        match config.Observability.DatadogReadback with
        | NoDatadogReadback -> []
        | EnabledDatadogReadback readbackConfig -> DatadogReadbackHandlers.routes readbackConfig

    // Phase 9x — self-hosted observability endpoints (sources / logs /
    // metrics / alerts). Each data route is mounted only when its own
    // source is enabled, and nothing at all when none is (GP 13) — see
    // `ObservabilityHandlers.routes`.
    let observabilityRoutes: HttpHandler list = ObservabilityHandlers.routes config

    // Phase 9h — IDataSubjectRequestApi mount. Gated on
    // `ServerConfig.DataSubjectRequests = Enabled <policy>`; the
    // default `Disabled` skips the route entirely so the proxy
    // surface returns 404 and `ClientConfig`'s auto-injection (which
    // gates on the same config field) leaves the admin module out of
    // the sidebar — Client + Server stay in sync without a runtime
    // signal flowing between them.
    //
    // Per-request construction: the registered exporter / handler
    // lists are resolved from DI per request (singletons accumulated
    // via `ServerApp.withDataExporter` / `withErasureHandler` and
    // folded into `Extensions.ServiceConfig` by `ServerApp.run`). The
    // scope is resolved from the caller's `AccessContext` via
    // `configScope` — Team / MultiTeam get their team scope,
    // Individual / AuthenticatedEphemeral get their user scope.
    // Anonymous mode has no scope, falls back to the user id (which
    // is `"anonymous"`) so the handler can still run for tests; in
    // practice an unauthenticated caller can't reach the API anyway
    // (auth middleware short-circuits first).
    //
    // The audit callback resolves `IAuditLog` from DI and writes one
    // `AuditEvent.DataSubjectRequest` row per transition, recorded
    // under the resolved scope. `IAuditLog`'s best-effort contract
    // means a sink failure cannot roll back the DSR run — the audit
    // trail and the orchestrator outcome are durable independently.
    let dataSubjectRequestApiHandler: HttpHandler list =
        match config.DataSubjectRequests with
        | DataSubjectRequestMode.Disabled -> []
        | DataSubjectRequestMode.Enabled dsrConfig ->
            // The pending erasure previews outlive the request: one holder
            // per composed server, shared by every per-request handler, so
            // a `ConfirmErasure` finds the `PreviewErasure` an earlier
            // request made (in the same scope, within its lifetime).
            let previews = DataSubjectRequestApiHandler.PendingErasurePreviews()

            [
                makeApi (fun (ctx: HttpContext) ->
                    // `IEnumerable<T>` resolution is built into MS DI — zero
                    // registered impls yields an empty enumerable, not null.
                    let exporters =
                        ctx.RequestServices.GetService(typeof<seq<IDataExporter>>) :?> seq<IDataExporter>
                        |> List.ofSeq

                    let handlers =
                        ctx.RequestServices.GetService(typeof<seq<IErasureHandler>>) :?> seq<IErasureHandler>
                        |> List.ofSeq

                    let accessContext =
                        AccessContext.tryResolve ctx.RequestServices
                        |> Option.defaultWith (fun () -> AccessContext.unresolved "BuildRouteHandlers")

                    let scopeId =
                        accessContext
                        |> AccessContext.configScope
                        |> Option.map _.ScopeId
                        |> Option.defaultValue accessContext.UserId

                    let auditLog = ctx.RequestServices.GetService(typeof<IAuditLog>) :?> IAuditLog
                    let audit = DataSubjectRequestApiHandler.auditToLog auditLog

                    // Phase 9h.A — async export deps. Wired only when the
                    // deployment opted into `Async` AND both an
                    // `IBackgroundExportStore` (registered by
                    // `ComposeJobs.registerDataSubjectRequestJobs`) and an
                    // `IJobScheduler` are composed. Absent either, the async
                    // methods return `Error`; the synchronous `RequestExport`
                    // is unaffected.
                    let asyncDeps =
                        if dsrConfig.Async then
                            match
                                ctx.RequestServices.GetService(typeof<IBackgroundExportStore>),
                                ctx.RequestServices.GetService(typeof<IJobScheduler>)
                            with
                            | (:? IBackgroundExportStore as store), (:? IJobScheduler as scheduler) ->
                                let channel =
                                    match ctx.RequestServices.GetService(typeof<INotificationChannel>) with
                                    | :? INotificationChannel as ch -> Some ch
                                    | _ -> None

                                let notify (ticket: ExportTicket) (status: ExportStatus) : Async<unit> = async {
                                    match channel with
                                    | None -> return ()
                                    | Some ch ->
                                        let json =
                                            $"{{\"ticket\":\"{ticket}\",\"status\":\"{ExportStatus.name status}\"}}"

                                        try
                                            do!
                                                ch.Publish(
                                                    scopeId,
                                                    CustomNotification(DsrNotifications.ExportProgressKey, json)
                                                )
                                        with _ ->
                                            return ()
                                }

                                // Phase 162 — optional export-envelope signer.
                                // Present when the deployment composed a
                                // `SignedExportBundle` adapter (over an
                                // `IArtefactSigner`). Absent leaves
                                // `DownloadSignedExport` returning "not enabled";
                                // the compose-time validator refuses startup on
                                // the `SignExports = true` + no-signer mismatch.
                                let signer =
                                    match ctx.RequestServices.GetService(typeof<IExportEnvelopeSigner>) with
                                    | :? IExportEnvelopeSigner as s -> Some s
                                    | _ -> None

                                Some {
                                    DataSubjectRequestApiHandler.DsrAsyncDeps.Store = store
                                    Scheduler = scheduler
                                    Notify = notify
                                    Signer = signer
                                }
                            | _ -> None
                        else
                            None

                    DataSubjectRequestApiHandler.createWithPreviews
                        previews
                        exporters
                        handlers
                        dsrConfig.Policy
                        scopeId
                        accessContext.UserId
                        accessContext
                        audit
                        asyncDeps)
            ]

    // Phase 54 — IPlatformTenantApi mount. Gated on
    // `ServerConfig.TenantLifecycle = FeatureMode.Enabled`; the
    // default `FeatureMode.Disabled` skips the route entirely so the proxy
    // surface 404s and no `ITenantLifecycle` hooks are resolved (they're
    // also absent from DI — `ComposeTenantLifecycle` gates on the same
    // field). Owner / Platform-Admin gating is enforced inside the
    // handler (`canModifyPlatformConfig`). Route shape:
    // `/api/_platform/tenants/*` via `PlatformTenantApi.routeBuilder`.
    let platformTenantApiHandler: HttpHandler list =
        match config.TenantLifecycle with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [
            Api.make (PlatformTenantApiHandler.platformTenantApi, routeBuilder = PlatformTenantApi.routeBuilder)
          ]

    // The service-account management API. Mounted only when
    // the substrate is opted in, so an unconfigured deployment gains no
    // route (GP 13). Every gate is enforced inside the handler; the error
    // handler answers its refusal of permissions the caller does not hold
    // with 403. Route shape: `/api/IServiceAccountApi/*` via
    // `ServiceAccountApi.routeBuilder`.
    let serviceAccountApiHandler: HttpHandler list =
        match config.Stores.ServiceAccounts with
        | NoServiceAccounts -> []
        | EnabledServiceAccounts
        | CustomServiceAccountStore -> [
            Api.make (
                ServiceAccountApiHandler.serviceAccountApi,
                routeBuilder = ServiceAccountApi.routeBuilder,
                errorHandler = ServiceAccountApiHandler.answerRefusal
            )
          ]

    // Phase 1107 — `IPublicationReaderApi`: a publishing team's Owner or
    // Admin grants and revokes in-platform publication readers. Mounted
    // where the deployment serves teams (a publishing scope is a team);
    // every gate is inside the handler. Route shape:
    // `/api/IPublicationReaderApi/*`.
    let publicationReaderApiHandler: HttpHandler list =
        if DeploymentConfig.hasTeamScope config then
            [
                Api.make (
                    PublicationReaderApiHandler.publicationReaderApi,
                    routeBuilder = PublicationReaderApi.routeBuilder
                )
            ]
        else
            []

    // Phase 441 — `INotificationPreferenceApi` (the surface behind the
    // built-in `NotificationPreferencesUI`). Mounted only when
    // `NotificationPreferences` is enabled, so a default deployment gains
    // no route (GP 13). The signed-in / persistent-scope / no-machine-
    // caller gate is enforced inside the handler. Route shape:
    // `/api/INotificationPreferenceApi/*` via
    // `NotificationPreferenceApi.routeBuilder`.
    let notificationPreferenceApiHandler: HttpHandler list =
        match config.NotificationPreferences with
        | NoNotificationPreferences -> []
        | EnabledNotificationPreferences _ -> [
            Api.make (
                NotificationPreferenceApiHandler.notificationPreferenceApi config,
                routeBuilder = NotificationPreferenceApi.routeBuilder
            )
          ]

    // Phase 6f.A — `IExternalContactApi` (the surface behind the
    // built-in `ExternalContactManagerUI`). Mounted only when the
    // external address book is opted in, so a default deployment gains
    // no route (GP 13). The signed-in / persistent-scope / Owner-Admin
    // gates are enforced inside the handler. Route shape:
    // `/api/IExternalContactApi/*` via `ExternalContactApi.routeBuilder`.
    let externalContactApiHandler: HttpHandler list =
        match config.Stores.ExternalContactStore with
        | FeatureMode.Disabled -> []
        | FeatureMode.Enabled -> [
            Api.make (ExternalContactApiHandler.externalContactApi, routeBuilder = ExternalContactApi.routeBuilder)
          ]

    let router (devRoutes: HttpHandler list) =
        choose (
            [
                platformInfoApiHandler config fileApiMounted streamMounted (presenceMounted config)
                teamApiHandler config
                permissionApiHandler config
                accessibilityApiHandler config
                dataCatalogApiHandler config
            ]
            @ platformAdminApiHandler
            @ userDirectoryApiHandler
            @ teamOutputVisibilityApiHandler
            @ teamInvitationApiHandler
            @ configHandler
            @ featureFlagHandler
            @ moduleVisibilityHandler
            @ sessionHandler
            @ webhookHandler
            @ userSchemaHandler
            @ presenceHandler
            @ moduleQueryBusHandler
            @ fileManagementHandler
            @ columnMappingHandler
            @ jobApiHandler
            @ maintenanceApiHandler
            @ modelExecutionApiHandler
            @ dataIngestionApiHandler
            @ dataMigrationApiHandler
            @ oauthFlowRoutes
            @ oauth1aFlowRoutes
            @ healthMonitorApiHandler
            @ serviceStatusBoardApiHandler
            @ deploymentReadinessApiHandler
            @ deploymentVerificationApiHandler
            @ usageQueryApiHandler
            @ auditViewApiHandler
            @ homeOverviewApiHandler
            @ encryptionAdminHandler
            @ externalComputeCallbackHandler
            @ metricsRoutes
            @ notificationRoutes
            @ csrfTokenRoutes
            @ authSessionRoutes
            @ smokeTestRoutes
            @ consentAuditRoutes
            @ adAnalyticsRoutes
            @ telemetryRoutes
            @ premiumApiRoutes
            @ adUnitConfigRoutes
            @ rateLimitEventApiRoutes
            @ premiumUserApiRoutes
            @ datadogReadbackRoutes
            @ observabilityRoutes
            @ dataSubjectRequestApiHandler
            @ platformTenantApiHandler
            @ serviceAccountApiHandler
            @ publicationReaderApiHandler
            @ notificationPreferenceApiHandler
            @ externalContactApiHandler
            @ devRoutes
            @ extensions.Handlers
            @ handlers
        )

    {
        Router = router
        DevDiagnosticsRoutes = devDiagnosticsRoutes
    }