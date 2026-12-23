namespace ToolUp.Platform.Compose

open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Usage
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.Teams
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Audit.Consent

open System
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.BlobEncryption
open ToolUp.Platform.FileProcessor
open ToolUp.Platform.Audit.IDataExporter
open ToolUp.Platform.Providers
open ToolUp.Platform.Scope.PermissionStore
open ToolUp.Platform.Compose.RemotingHelpers
open ToolUp.Platform.Infra.TransientFault
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Usage
open ToolUp.Platform.VectorisationTypes
open ToolUp.Platform.Compose.Server

// ─── ServerModule — per-module contribution bundle ───────────────────
//
// Each server-side module exposes a single `serverModule : ServerModule`
// value that consolidates everything the module contributes: its HTTP
// handlers (typically one ToolUp.Remoting api + permission guard),
// declared `DataType`s, optional RAG `VectorisationHandler`s, and an
// optional team-editable `ModuleConfigSchema`. The composition root
// lists these and `ServerApp.addModule` fans each record into the right
// collection.

/// A server module's full contribution to the application.
type ServerModule = {
    /// Unique module identifier — must match the client `ClientModule.Definition.Id`.
    /// Used as the permission key `withGuardedApi` gates on and populated
    /// into `ServerConfig.ModuleNames` for RBAC / sidebar enumeration.
    Name: string
    Handlers: HttpHandler list
    DataTypes: DataType list
    VectorisationHandlers: VectorisationHandler list
    ConfigSchema: ModuleConfigSchema option
    /// Forward migration steps for this module's persisted
    /// config documents, one per `V_n` → `V_(n+1)` hop. Default `[]`.
    ///
    /// Fanned into `ServerConfig.ConfigMigrations` at `addModule` time
    /// and applied lazily on read: a document stamped below the
    /// schema's declared `SchemaVersion` is upgraded through this chain
    /// and written back before the module ever sees it. Declare via
    /// `ServerModule.withConfigMigration`, in the same commit that
    /// bumps `ModuleConfigSchema.SchemaVersion`.
    ConfigMigrations: IConfigMigrator list
    /// Handlers this module exposes to the cross-module query bus.
    /// Accumulated across every registered `ServerModule`
    /// at `compose` time and handed to `InMemoryModuleQueryBus`.
    /// Modules that don't expose queries leave the list empty.
    QueryHandlers: ModuleQueryHandler list
    /// AI tools this module exposes to the agent loop. Each entry pairs
    /// an `AIToolDefinition` (metadata: name, description, parameter
    /// schema; declared in the module's `Server.fs` next to the routine
    /// being exposed) with an `HttpContext -> string -> Async<string>`
    /// executor (the runtime wiring that parses the JSON args, calls
    /// the module's pure routine, and returns a serialised JSON
    /// result). `composeWithAI` aggregates these across every
    /// registered module and registers them with the `AIToolRegistry`.
    /// Modules that don't expose tools leave the list empty.
    AITools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list
    /// Module-scoped metric declarations. Each
    /// `MetricDefinition` is auto-namespaced to
    /// `toolup.{moduleName}.{name}` at `addModule` time (the module
    /// declares the post-namespace name only; the `toolup.` prefix is
    /// reserved for the SDK and a module declaring it is rejected at
    /// sink construction). `compose` folds these into the in-process
    /// `PrometheusMetricsSink` alongside the SDK standard metrics.
    /// Modules that emit no custom metrics leave the list empty.
    MetricDefinitions: Metrics.MetricDefinition list
    /// Per-route latency ceilings for this module's endpoints. Each
    /// entry is a case-insensitive route-prefix → `TimeSpan` pair that
    /// `RequestTimingMiddleware` consults instead of the global
    /// `ServerConfig.Observability.SlowRequestThreshold`. Modules whose handlers have
    /// a happy-path latency genuinely above the 1s default (e.g. AI
    /// inference, large uploads, multi-stage ingestion) declare their
    /// own ceilings here rather than forcing the composition root to
    /// hardcode SDK route strings. `addModule` merges per-module
    /// overrides into the aggregate `ServerConfig.Observability.SlowRequestThresholdOverrides`
    /// at `run` time. Empty (the default) — modules without
    /// latency-sensitive endpoints leave it empty.
    SlowRequestThresholdOverrides: Map<string, TimeSpan>
    /// Module-level default for the
    /// `SurfaceEnforcementMiddleware` matrix. Applied to every route
    /// prefix this module declares via `RoutePrefixes`. Defaults to
    /// `SurfaceRequirement.userOrTeam` (the strict global fallback per
    /// design §3.0 OQ6); modules serving anonymous public surfaces
    /// declare `withDefaultSurfaceRequirement SurfaceRequirement.public_`
    /// (or another admit set) explicitly. The default is opt-in only —
    /// modules that declare no `RoutePrefixes` are not entered into the
    /// `SurfaceRequirementRegistry.ModulePrefixes`, so behaviour stays
    /// byte-identical for modules predating B.3. Per-endpoint
    /// overrides live on `RouteSurfaceRequirements`.
    DefaultSurfaceRequirement: SurfaceRequirement
    /// Route prefixes this module owns. Used by
    /// `addModule` to register the module's `DefaultSurfaceRequirement`
    /// against each prefix in the `SurfaceRequirementRegistry`.
    /// Empty by default; modules that publish a `RouteSurfaceRequirements`
    /// exact override do NOT need to also declare a prefix here.
    /// Case-insensitive `StartsWith`-style matching at resolution time
    /// (per `SurfaceRequirementRegistry.resolve`). Common shapes:
    /// `[ "/api/forms/admin/" ]` for an admin sub-tree;
    /// `[ "/api/forms/public/" ]` for a public-submit sub-tree
    /// (typically paired with `DefaultSurfaceRequirement =
    /// SurfaceRequirement.claimBearerOnly`).
    RoutePrefixes: string list
    /// Exact `(method, path)` → `SurfaceRequirement`
    /// overrides for this module. Win over any matching `RoutePrefixes`
    /// default at resolution time. Use for one-off public endpoints
    /// inside an otherwise-authenticated module (e.g. a single
    /// `claimBearerOnly` POST on a `userOrTeam` admin module). Method
    /// is normalised to upper-case and path to lower-case in the
    /// registry — declarations match regardless of the casing used here.
    RouteSurfaceRequirements: ((string * string) * SurfaceRequirement) list
    /// Exact `(method, path)` → `RouteEffectDeclaration` for
    /// this module: the effect envelope host-capability invocations made
    /// while the route runs are held to, and the egress grant its outbound
    /// calls are. Keyed and normalised exactly as `RouteSurfaceRequirements`
    /// is. `addModule` wraps a module's handlers only when this is
    /// non-empty, so a module declaring nothing is byte-for-byte unchanged
    /// (GP 11). Declare with `ServerModule.withRouteEffect`.
    RouteEffects: ((string * string) * RouteEffectDeclaration) list
    /// Compose-time declarations of recurring / event-driven
    /// background jobs this module owns. Each entry pairs an
    /// `IJobHandler` with a `Trigger`; `addModule` accumulates them onto
    /// `ServerApp.ScheduledJobs` and `ComposeJobs.registerScheduledJobDeclarations`
    /// applies the `RegisterHandler` + per-scope `Schedule` against the
    /// resolved `IJobScheduler` after the singleton is built. Empty
    /// list (the default) is the pre-9b.B behaviour: a module wanting a
    /// cron job had to resolve `IJobScheduler` from the built
    /// `IServiceProvider` itself, with no app-level handle. When the
    /// deployment is on `ServerConfig.JobScheduler = NoJobScheduler`,
    /// declarations log a single `Warn` and skip registration — a module
    /// declaring jobs in an unscheduled deployment is a config mismatch,
    /// not a crash.
    JobHandlers: ScheduledJobDeclaration list
    /// Optional opt-in module-binding stamp this module
    /// presents to the `addModule` gate. `None` (the default) is an
    /// unstamped module: it loads unchanged unless a deployment-level
    /// policy requires stamps. A `Some` stamp must verify under a
    /// configured `IModuleBindingVerifier`'s trust anchors, else the
    /// module is dropped. Populated by a deploy-time stamper; forge only
    /// reads it here.
    BindingStamp: ModuleBindingStamp option
    /// Optional explicit stable `ComponentId` for this
    /// module. `None` (the default) derives the id from `Name` at first
    /// registration (`ComponentId.ofModule Name`, GP 11) — byte-for-byte
    /// unchanged for a module that declares nothing. `Some id` (set via
    /// `ServerModule.withComponentId`) makes the id independent of the
    /// display `Name`, so renaming `Name` does not churn the identity
    /// telemetry / introspection surfaces correlate against. Either way
    /// the resolved id is accumulated onto `ServerApp` and checked for
    /// uniqueness at compose time.
    ComponentId: ComponentId option
    /// Grounding **metric** declarations: the business
    /// quantities this module computes (a KPI vocabulary), declared the
    /// way `DataType`s are. Distinct from the observability
    /// `MetricDefinitions` above (Prometheus counters) — a
    /// `MetricDefinition` here carries a unit, direction-of-better,
    /// staleness policy, and optional producing-operation link.
    /// `addModule` fans these into the app-level registry with
    /// duplicate-id rejection (a metric id declared by two modules fails
    /// compose). Empty (the default) — a module that computes no
    /// registered quantities composes byte-for-byte as before (GP 13).
    Metrics: Fuaran.Facts.MetricDefinition list
    /// Grounding **subject** declarations: the entity
    /// hierarchies this module computes its metrics over (product
    /// hierarchy, geography, org chart). Same fan-in + duplicate-id
    /// rejection as `Metrics`. Empty by default (GP 13).
    Subjects: Fuaran.Facts.SubjectDefinition list
    /// What this module's declared subjects MEAN: a description per
    /// subject and per level, keyed by subject id, beside the declarations
    /// they describe. `addModule` fans these into the app; the composed
    /// metric registry carries them (`IDescribesSubjects`) and refuses, at
    /// compose, one naming a subject or level no module declares. Empty (the
    /// default) — the composition is byte-for-byte unchanged (GP 13).
    /// Register via `ServerModule.describeSubjects`.
    SubjectDescriptions: Grounding.SubjectDescription list
    /// The module's own declared precondition on being
    /// granted to anyone. `AdminDiscretion` (the default) is byte-for-byte
    /// today: no registry is composed, no grant records are loaded, and
    /// the dispatch gate short-circuits (GP 11 / GP 13). Set it with
    /// `ServerModule.withGrantPolicy`, which admits only a NARROWING —
    /// composition may tighten a module's policy, never loosen it (D15).
    ///
    /// The declaration is keyed by this record's `Name`, which is also
    /// the RBAC key `withGuardedApi` hands the dispatch gate and the key
    /// `AccessContext.ModulePermissions` uses — one axis, not two, so a
    /// policy cannot drift away from the module it governs.
    GrantPolicy: GrantPolicy
    /// Whether this module's data is reachable from the
    /// cross-module AI surface (`_platform.ai.*`).
    /// `None` — nothing declared — is the safer-by-default
    /// `ModuleAIExposure.NotQueryable`: the module is reported
    /// `queryable: false`, its data types are filtered out of
    /// `list_data_types`, and every reach tool refuses it with
    /// `UnqueryableModule`. Set it with `ServerModule.withAIExposure`,
    /// which admits only a NARROWING — composition may revoke a
    /// module's AI-queryability, never confer it (the D15 rule, applied
    /// to this axis).
    ///
    /// An OPTION rather than a plain `NotQueryable` because the author's
    /// first declaration must be admitted and would otherwise be
    /// indistinguishable from a loosening. Keyed by this record's
    /// `Name`, the same axis the grant gate and
    /// `AccessContext.ModulePermissions` use.
    ///
    /// Orthogonal to `GrantPolicy` above: that governs whether a
    /// SUBJECT's grant is live, this whether the module is on the AI
    /// surface for anyone. Both are consulted, in that order, at every
    /// `_platform.ai.*` site.
    AIExposure: ModuleAIExposure option
    /// The notification categories this module publishes
    /// under (GP 9: modules declare, the SDK never enumerates). Fanned
    /// into `ServerConfig.NotificationCategories` by `addModule`; inert
    /// unless `ServerConfig.NotificationPreferences` is enabled, in which
    /// case they are the rows of the preference matrix and the ids the
    /// send-path filter resolves. Declare via
    /// `ServerModule.withNotificationCategories`.
    NotificationCategories: NotificationCategory list
    /// The **fact tables** this module declares as part of its
    /// output contract: one row per subject at one level of a registered
    /// hierarchy, one column per registered metric, refreshed as one run
    /// through `IFactTableWriter`. The module names the table's logical
    /// identity; the composition binds where it lives
    /// (`ServerApp.bindFactTables`). `addModule` fans these into the
    /// app-level table registry; the compose-time preflight checks them.
    /// Empty (the default) — a module that declares no table composes
    /// byte-for-byte as before (GP 13). Declare via
    /// `ServerModule.declareFactTables`.
    FactTables: Grounding.FactTableDefinition list
    /// What this module's declared tables are FOR: a description per table
    /// and per column, keyed by table id, beside the declarations they
    /// describe. `addModule` fans these into the app; the composed table
    /// registry carries them (`IDescribesFactTables`) and refuses, at
    /// compose, one naming a table or column no module declares. Empty (the
    /// default) — the composition is byte-for-byte unchanged (GP 13).
    /// Register via `ServerModule.describeFactTables`.
    FactTableDescriptions: Grounding.FactTableDescription list
    /// The dataset model this module declares over its fact tables:
    /// the tables it models, the relations a pipeline may
    /// join along and its measures with the metrics they publish. `addModule`
    /// fans it into the app; the facts companion's `DatasetModelRegistry`
    /// checks it at compose. `None` (the default) — the composition is
    /// byte-for-byte unchanged (GP 13). Declare via
    /// `ServerModule.declareDatasetModel`.
    DatasetModel: Grounding.DatasetModelDeclaration option
    /// The views this module declares over its modelled tables:
    /// named, versioned pipelines with typed parameters and
    /// described result columns, checked against the module's model at
    /// compose (`ViewRegistry`). Empty (the default) — nothing changes.
    /// Declare via `ServerModule.declareViews`.
    Views: Grounding.FactViewDefinition list
    /// The work this module runs once a DELIVERY has
    /// completed: every table one request or one ingestion job attempt
    /// ingested has settled. `addModule` registers each with the app
    /// (`ServerApp.withDeliveryCompleted`). Empty (the default) — a module
    /// that registers none composes byte-for-byte as before (GP 13).
    /// Register via `ServerModule.withDeliveryCompleted`.
    DeliveryCompletedHooks: DeliveryCompleted.DeliveryCompletedHook list
    /// The field classifications this module declares for its
    /// entities. `addModule` fans them into the app; the compose chain folds
    /// them into the registered `IFieldClassifier` and the `IEgressGate` over
    /// it. Empty (the default) — a module that declares none composes
    /// byte-for-byte as before (GP 13). Declare via
    /// `ServerModule.withClassifications`.
    Classifications: FieldClassification list
    /// The API record types this module's guarded routes serve, recorded by
    /// `withGuardedApi`, and the methods among them that narrow the classified
    /// fields of their own response (`withNarrowedResponses`). The compose
    /// chain refuses a method that returns a declared field the
    /// classification policy does not admit on a route response, unless it
    /// narrows. Under the default policy, which admits every field on a route
    /// response, nothing is refused.
    ClassifiedRoutes: ClassifiedRoutes
}

module ServerModule =
    let create (name: string) : ServerModule = {
        Name = name
        Handlers = []
        DataTypes = []
        VectorisationHandlers = []
        ConfigSchema = None
        ConfigMigrations = []
        QueryHandlers = []
        AITools = []
        MetricDefinitions = []
        SlowRequestThresholdOverrides = Map.empty
        DefaultSurfaceRequirement = SurfaceRequirement.userOrTeam
        RoutePrefixes = []
        RouteSurfaceRequirements = []
        RouteEffects = []
        JobHandlers = []
        BindingStamp = None
        ComponentId = None
        Metrics = []
        Subjects = []
        SubjectDescriptions = []
        GrantPolicy = GrantPolicy.AdminDiscretion
        AIExposure = None
        NotificationCategories = []
        FactTables = []
        FactTableDescriptions = []
        DatasetModel = None
        Views = []
        DeliveryCompletedHooks = []
        Classifications = []
        ClassifiedRoutes = ClassifiedRoutes.empty
    }

    /// Declare the classifications of this module's entity
    /// fields. **Adds** to the module's list, so a generated declaration and
    /// an authored one can both call it. The declaration is all a module
    /// needs: the compose chain registers the classifier and the egress gate,
    /// and a `Pii` field no longer reaches a model through the module's tools
    /// or `_platform.ai.*`. See `docs/platform/classification.md`.
    ///
    /// ```fsharp
    /// ServerModule.create "Orders"
    /// |> ServerModule.withClassifications [
    ///     FieldClassification.create "Order" "CustomerEmail" Pii
    /// ]
    /// ```
    let withClassifications (classifications: FieldClassification list) (m: ServerModule) : ServerModule = {
        m with
            Classifications = m.Classifications @ classifications
    }

    /// Declare that these methods of the module's guarded API narrow the
    /// classified fields of their own response: the handler holds the type,
    /// resolves `IEgressGate` and decides each field for the caller before it
    /// answers. **Adds** to the module's list. A method that returns a declared
    /// field the classification policy does not admit on a route response, and
    /// is not named here, refuses the composition; a name no guarded API of the
    /// module has refuses it too. See `docs/platform/classification.md`.
    ///
    /// ```fsharp
    /// ServerModule.create "Orders"
    /// |> ServerModule.withClassifications (FieldClassification.attach<Order> [ "CustomerEmail", Pii ])
    /// |> ServerModule.withNarrowedResponses [ "getOrder" ]
    /// |> ServerModule.withGuardedApi ordersApi
    /// ```
    let withNarrowedResponses (methods: string list) (m: ServerModule) : ServerModule = {
        m with
            ClassifiedRoutes = {
                m.ClassifiedRoutes with
                    Narrowed = m.ClassifiedRoutes.Narrowed @ methods
            }
    }

    /// Declare the module's grant policy: the precondition
    /// that must hold before the module may be granted to anyone.
    ///
    /// **Narrowing-only (D15).** Calling this twice is legal and composes
    /// by tightening; a call that would LOOSEN an already-declared policy
    /// fails at compose time, naming the module and both policies. Two
    /// `RequiresCounterpartyApproval` declarations naming different
    /// parties are incomparable — neither narrows the other — and are
    /// likewise refused rather than silently resolved in favour of
    /// whichever call ran last.
    ///
    /// Failing here rather than at first request is deliberate: a policy
    /// silently weakened at composition is exactly the accidental
    /// exposure the phase exists to prevent, and a composition root is
    /// the last place it can be caught for free.
    ///
    /// ```fsharp
    /// ServerModule.create "PartnerBenchmarks"
    /// |> ServerModule.withGrantPolicy GrantPolicy.RequiresSubjectConsent
    /// |> ServerModule.withGuardedApi partnerBenchmarksApi
    /// ```
    let withGrantPolicy (policy: GrantPolicy) (m: ServerModule) : ServerModule =
        match GrantPolicy.tighten m.Name m.GrantPolicy policy with
        | Ok tightened -> { m with GrantPolicy = tightened }
        | Error refusal -> failwith (GrantRefusal.describe refusal)

    /// Declare whether this module's data is reachable from
    /// the cross-module AI surface (`_platform.ai.*`).
    ///
    /// **Opt-in, default off.** A module that never calls this is
    /// invisible to the AI tool family: `list_accessible_modules` still
    /// names it (so the model can see it exists and re-plan) but marks
    /// it `queryable: false`; `list_data_types` drops its data types;
    /// `query_module` / `query_entity` / `list_results` /
    /// `get_latest_result` refuse it with `UnqueryableModule` — a
    /// diagnosis deliberately distinct from `PermissionDenied`, because
    /// the remedy is a deployment change, not a grant.
    ///
    /// **Narrowing-only, like `withGrantPolicy`.** A second call may
    /// take a module from `Queryable` to `NotQueryable`; the reverse
    /// fails at compose time, naming the module. A composition root can
    /// revoke what a module author opted in to, never the other way
    /// round.
    ///
    /// Opting in widens no authority: RBAC (`canAccessModule` /
    /// `hasPermission`) and the grant gate are both still
    /// applied on top, at every one of those sites.
    ///
    /// ```fsharp
    /// ServerModule.create "MoodJournal"
    /// |> ServerModule.withAIExposure ModuleAIExposure.Queryable
    /// |> ServerModule.withGuardedApi moodJournalApi
    /// ```
    let withAIExposure (exposure: ModuleAIExposure) (m: ServerModule) : ServerModule =
        match ModuleAIExposure.tighten m.Name m.AIExposure exposure with
        | Ok narrowed -> { m with AIExposure = Some narrowed }
        | Error message -> failwith message

    /// Attach a permission-guarded ToolUp.Remoting api factory. Uses the
    /// module's `Name` as the RBAC key, so callers never duplicate it.
    /// **Adds** one handler to the module's handler list.
    ///
    /// The module-access gate (`canAccessModule`) is
    /// module-level RBAC and survives per-method attribute adoption;
    /// the wrapped record's METHODS must each carry an authorisation
    /// attribute or the startup classifier refuses to start (default-on).
    /// The record's type is recorded on `ClassifiedRoutes`, so the compose
    /// chain can check what its methods return against the classification
    /// policy.
    let withGuardedApi<'T> (apiBuilder: HttpContext -> 'T) (m: ServerModule) : ServerModule = {
        m with
            Handlers = m.Handlers @ [ RemotingHelpers.permissionGuardedApiCore m.Name apiBuilder ]
            ClassifiedRoutes = {
                m.ClassifiedRoutes with
                    Apis = m.ClassifiedRoutes.Apis @ [ typeof<'T> ]
            }
    }

    /// Attach un-guarded handlers (advanced — normally prefer `withGuardedApi`).
    /// **Adds** to the module's handler list, despite the `with` prefix.
    let withHandlers (handlers: HttpHandler list) (m: ServerModule) : ServerModule = {
        m with
            Handlers = m.Handlers @ handlers
    }

    /// Register the data types this module ingests. **Sets** the module's
    /// data-type list: a second call, or a call after `addDataTypes`,
    /// REPLACES every type registered before it. Use `addDataTypes` when
    /// more than one party registers types into one module (a generated
    /// module plus an authored addition).
    let withDataTypes (dts: DataType list) (m: ServerModule) : ServerModule = { m with DataTypes = dts }

    /// Register more data types on this module. **Adds** to
    /// the module's data-type list, keeping every type registered before
    /// it; `withDataTypes` is the replacing twin. Appending is all it
    /// does — it de-duplicates nothing, so a type registered by both
    /// parties is registered twice.
    ///
    /// ```fsharp
    /// ServerModule.create "Trading"
    /// |> ServerModule.withDataTypes generatedTypes
    /// |> ServerModule.addDataTypes [ authoredType ]
    /// ```
    let addDataTypes (dts: DataType list) (m: ServerModule) : ServerModule = { m with DataTypes = m.DataTypes @ dts }

    /// Declare the notification categories this module
    /// publishes under. **Adds** (appends), so a module may declare in several
    /// steps; a category id must be unique across the deployment and
    /// pass `NotificationCategory.isValidId`, and `Suppressible = false`
    /// marks the transactional / security class a user cannot mute,
    /// digest or defer. Publish under a category with
    /// `NotificationCategoryScope.publish`. Inert unless
    /// `ServerConfig.NotificationPreferences` is enabled (GP 13).
    let withNotificationCategories (categories: NotificationCategory list) (m: ServerModule) : ServerModule =
        for category in categories do
            if not (NotificationCategory.isValidId category.Id) then
                invalidArg
                    "categories"
                    $"Notification category id '{category.Id}' on module '{m.Name}' is invalid: lower-case letters, digits, '.', '-' and '_' only, no leading or trailing dot."

        {
            m with
                NotificationCategories = m.NotificationCategories @ categories
        }

    /// Register the vectorisation handlers that make this module's data
    /// types retrievable. **Sets** the module's handler list: a second
    /// call, or a call after `addVectorisation`, REPLACES every handler
    /// registered before it. `addVectorisation` is the appending twin.
    let withVectorisation (vhs: VectorisationHandler list) (m: ServerModule) : ServerModule = {
        m with
            VectorisationHandlers = vhs
    }

    /// Register more vectorisation handlers on this module.
    /// **Adds** to the module's handler list, keeping every handler
    /// registered before it; `withVectorisation` is the replacing twin.
    let addVectorisation (vhs: VectorisationHandler list) (m: ServerModule) : ServerModule = {
        m with
            VectorisationHandlers = m.VectorisationHandlers @ vhs
    }

    /// Declare the module's team-editable config schema. **Sets** the one
    /// schema; a later call replaces it.
    let withConfig (schema: ModuleConfigSchema) (m: ServerModule) : ServerModule = { m with ConfigSchema = Some schema }

    /// Register one forward config-schema migration step.
    /// **Adds** (appends), so a module accumulates
    /// its chain by calling this once per hop, oldest first by
    /// convention though order does not matter: the chain is resolved
    /// by `FromVersion`, not by registration order.
    ///
    /// The migrator's `ModuleKey` is NOT taken from `m.Name` — it is
    /// read off the migrator, so a deployment can also migrate a
    /// reserved `_platform*` config key that no `ServerModule` owns
    /// (via `ServerConfig.ConfigMigrations` directly). A migrator whose
    /// `ModuleKey` does not match any declared schema is inert rather
    /// than an error: the target version of an unknown key is the
    /// implicit floor, so no chain is ever resolved for it.
    ///
    /// ```fsharp
    /// ServerModule.create "Assistant"
    /// |> ServerModule.withConfig (
    ///     ModuleConfigSchema.ofFields [ modelField ]
    ///     |> ModuleConfigSchema.withSchemaVersion 2)
    /// |> ServerModule.withConfigMigration renameModelIdToModel
    /// ```
    let withConfigMigration (migrator: IConfigMigrator) (m: ServerModule) : ServerModule = {
        m with
            ConfigMigrations = m.ConfigMigrations @ [ migrator ]
    }

    /// Register several forward config-schema migration steps at once.
    /// **Adds**: equivalent to folding `withConfigMigration` over the list.
    let withConfigMigrations (migrators: IConfigMigrator list) (m: ServerModule) : ServerModule = {
        m with
            ConfigMigrations = m.ConfigMigrations @ migrators
    }

    /// Expose one or more cross-module query handlers. Use
    /// `ModuleQueryHandler.typed` to keep request and
    /// response types strongly typed at the registration site. The
    /// module's `Name` becomes the routing key — callers ask for
    /// `("ThisModule", QueryKey)`. **Adds** to the module's query-handler
    /// list (unlike the client tier's `ClientModule.withQueryHandlers`,
    /// which sets it).
    let withQueryHandlers (handlers: ModuleQueryHandler list) (m: ServerModule) : ServerModule = {
        m with
            QueryHandlers = m.QueryHandlers @ handlers
    }

    /// Answer a cross-module query declared as a `ModuleQueryContract`
    /// — the recommended shape. The contract carries the
    /// query key and both payload codecs as one value shared with every
    /// caller, so the key and the payload shape stop being two strings
    /// that must agree by hand: `handle` is typed against the contract's
    /// `'Req` / `'Resp`, and a caller using
    /// `ModuleQueryBus.askContract` against the same value cannot drift
    /// from it without a compile error.
    ///
    /// **No new registration shape.** The contract lowers immediately
    /// onto the existing `QueryHandlers` list
    /// (`ModuleQueryContract.handler`), so the registry, the
    /// duplicate rejection, `ModuleSurface` and the bus's tracing spans
    /// see exactly what `withQueryHandlers` produces (GP 11). Stringly
    /// registrations and contract registrations coexist on one module:
    /// this **adds** one handler to the list.
    ///
    /// The module's `Name` must equal the contract's `TargetModule` —
    /// the bus routes on the registering module's name, so a mismatch
    /// would register under a key no caller of the contract asks for.
    /// That is rejected here, at compose time, rather than surfacing as
    /// `NoHandler` at request time.
    let withQueryContract
        (contract: ModuleQueryContract<'Req, 'Resp>)
        (handle: ModuleQueryContext -> 'Req -> Async<'Resp>)
        (m: ServerModule)
        : ServerModule =
        ModuleQueryContract.ensureTargetMatches m.Name contract

        {
            m with
                QueryHandlers = m.QueryHandlers @ [ ModuleQueryContract.handler contract handle ]
        }

    /// Expose one or more AI tools the agent loop can invoke. Each
    /// entry pairs metadata (declared near the routine being exposed)
    /// with an executor (the wiring that calls the routine with parsed
    /// args). `composeWithAI` aggregates tools across every registered
    /// module — apps no longer maintain a separate `AITools.fs`. A
    /// duplicate `Name` across modules raises a clear startup error.
    /// Helpers under `ToolUp.AI.ToolHelpers` (`requireString`,
    /// `requireDecimal`, `fableSerialize`, etc.) handle the recurring
    /// argument-extraction and serialisation boilerplate. **Adds** to the
    /// module's tool list.
    let withAITools
        (tools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list)
        (m: ServerModule)
        : ServerModule =
        { m with AITools = m.AITools @ tools }

    /// Declare one or more module-scoped metrics. Each
    /// `MetricDefinition` is auto-namespaced to
    /// `toolup.{moduleName}.{name}` at `addModule` time (the module's
    /// `Name` is the namespace segment), so the module declares the
    /// post-namespace name only (`"jobs.processed"`, not
    /// `"toolup.mymod.jobs.processed"`). Declaring a name that already
    /// starts with the reserved `toolup.` prefix is rejected when the
    /// sink is constructed. Modules emit against the namespaced name by
    /// resolving `IMetricsSink` from DI. No-op unless the deployment
    /// opts into `ServerConfig.Observability.MetricsEndpoint = FeatureMode.Enabled`.
    /// **Adds** to the module's metric list.
    let withMetrics (defs: Metrics.MetricDefinition list) (m: ServerModule) : ServerModule = {
        m with
            MetricDefinitions = m.MetricDefinitions @ defs
    }

    /// Declare one or more grounding **metrics** (business
    /// quantities this module computes: a KPI vocabulary). Fanned into
    /// the app-level `IMetricRegistry` at compose; a metric id declared
    /// by two modules fails compose with a naming-both-modules
    /// diagnostic. Distinct from `withMetrics` (observability / Prometheus
    /// signals). Optional — a module that declares none composes
    /// unchanged (GP 13). **Adds** to the module's metric declarations.
    let declareMetrics (defs: Fuaran.Facts.MetricDefinition list) (m: ServerModule) : ServerModule = {
        m with
            Metrics = m.Metrics @ defs
    }

    /// Declare one or more grounding **subject** hierarchies
    /// (the entity dimensions this module computes its metrics over).
    /// Same fan-in + duplicate-id rejection as `declareMetrics`; **adds**.
    let declareSubjects (defs: Fuaran.Facts.SubjectDefinition list) (m: ServerModule) : ServerModule = {
        m with
            Subjects = m.Subjects @ defs
    }

    /// Describe declared subject hierarchies: what each subject is and how
    /// its levels nest, and what any level holds — prose, never a figure
    /// (see `SubjectDescription`). **Adds**, composing left to right beside
    /// `declareSubjects`. A description naming a subject no module declares,
    /// or a level its subject does not carry, is refused at compose, naming
    /// the module, the subject and the level; so is a subject or a level
    /// described twice. Optional — a module that describes nothing composes
    /// byte-for-byte unchanged (GP 13).
    let describeSubjects (descriptions: Grounding.SubjectDescription list) (m: ServerModule) : ServerModule = {
        m with
            SubjectDescriptions = m.SubjectDescriptions @ descriptions
    }

    /// Declare one or more **fact tables** this module
    /// produces: the population output it states as part of its contract,
    /// written through `IFactTableWriter` in one audited run per refresh.
    /// **Adds**, composing left to right beside `declareMetrics` / `declareSubjects`.
    /// Each column must be a registered metric and the hierarchy/level a
    /// registered subject level — checked at compose, together with
    /// duplicate table ids across modules and `Required` tables the
    /// composition binds no store for. Optional — a module that declares
    /// none composes byte-for-byte unchanged (GP 13).
    let declareFactTables (defs: Grounding.FactTableDefinition list) (m: ServerModule) : ServerModule = {
        m with
            FactTables = m.FactTables @ defs
    }

    /// Describe declared fact tables: what each table is for and how its
    /// rows are derived, and what any of its columns holds — prose, never a
    /// figure (see `FactTableDescription`). **Adds**, composing left to
    /// right beside `declareFactTables`. A description naming a table no
    /// module declares, or a column its table does not carry, is refused at
    /// compose, naming the module, the table and the column; so is a table
    /// or a column described twice. Optional — a module that describes
    /// nothing composes byte-for-byte unchanged (GP 13).
    let describeFactTables (descriptions: Grounding.FactTableDescription list) (m: ServerModule) : ServerModule = {
        m with
            FactTableDescriptions = m.FactTableDescriptions @ descriptions
    }

    /// Declare the dataset model this module states over its fact tables:
    /// the tables it models (each one it declares, each
    /// described), the relations a pipeline may join along and its measures
    /// with the registered metrics they publish. The model's tables, columns
    /// and descriptions are the fact tables' own, so nothing is restated. A
    /// module declares one model: a second call **replaces** the first. It
    /// is checked at compose by the facts companion
    /// (`DatasetModelRegistry.register`), which refuses it by name.
    let declareDatasetModel (model: Grounding.DatasetModelDeclaration) (m: ServerModule) : ServerModule = {
        m with
            DatasetModel = Some model
    }

    /// Declare views over this module's modelled tables: each a
    /// named, versioned `Fuaran.Compute` pipeline with typed parameters and
    /// described result columns. **Adds**. Each is checked at compose against
    /// the module's model (`ViewRegistry.register`), and a view reading a
    /// column the model does not name, or joining along a relation it does
    /// not declare, is refused by name.
    let declareViews (views: Grounding.FactViewDefinition list) (m: ServerModule) : ServerModule = {
        m with
            Views = m.Views @ views
    }

    /// Declare a per-route latency ceiling for one of this module's
    /// endpoints. `routePrefix` is matched case-insensitively as a
    /// prefix by `RequestTimingMiddleware`; the longest prefix match
    /// wins, falling back to the global `ServerConfig.Observability.SlowRequestThreshold`.
    ///
    /// Use this when a happy-path response time is genuinely above the
    /// 1s default (AI inference, large uploads, multi-stage ingestion) —
    /// without an override, every successful call logs a
    /// `[WRN] slow request:` and drowns real latency-regression signal.
    /// Set the ceiling tighter than the observed p99 so a real
    /// regression still surfaces.
    ///
    /// **Adds** one override to the module's map; a repeated
    /// `routePrefix` replaces that prefix's earlier ceiling.
    ///
    /// Example:
    /// ```
    /// ServerModule.create "ChannelAnalysis"
    /// |> ServerModule.withSlowRequestThreshold "/api/ChannelAnalysisApi/GenerateInsight" (TimeSpan.FromSeconds 5.0)
    /// |> ServerModule.withGuardedApi channelAnalysisApi
    /// ```
    let withSlowRequestThreshold (routePrefix: string) (threshold: TimeSpan) (m: ServerModule) : ServerModule = {
        m with
            SlowRequestThresholdOverrides = m.SlowRequestThresholdOverrides |> Map.add routePrefix threshold
    }

    /// Declare the module's default
    /// `SurfaceRequirement`. Applied (by `addModule`) to every prefix
    /// the module declares via `withRoutePrefix`. Use the named smart
    /// constructors on `SurfaceRequirement` (`public_`, `authenticated`,
    /// `userOrTeam`, `teamScoped`, `anonymousOnly`, `claimBearerOnly`)
    /// or compose a custom admit set.
    ///
    /// **Sets**: calling this multiple times keeps the last value — the module
    /// has a single module-level default, not a stack. Per-endpoint
    /// overrides live on `withRouteSurfaceRequirement`.
    let withDefaultSurfaceRequirement (requirement: SurfaceRequirement) (m: ServerModule) : ServerModule = {
        m with
            DefaultSurfaceRequirement = requirement
    }

    /// Register one route prefix this module
    /// owns. The module's `DefaultSurfaceRequirement` is applied to
    /// every request whose path matches the prefix
    /// (case-insensitive `StartsWith`). Longest-prefix wins at
    /// resolution time, so a module declaring `/api/forms/` does not
    /// shadow another module declaring `/api/forms/admin/`.
    ///
    /// Modules that publish only `withRouteSurfaceRequirement`-style
    /// exact overrides need not declare a prefix here; the global
    /// fail-closed default (`SurfaceRequirement.userOrTeam`) applies
    /// to non-overridden routes. **Adds** to the module's prefix list.
    let withRoutePrefix (prefix: string) (m: ServerModule) : ServerModule = {
        m with
            RoutePrefixes = m.RoutePrefixes @ [ prefix ]
    }

    /// Declare an exact-match
    /// `SurfaceRequirement` override for one `(method, path)` pair.
    /// Wins over any matching `RoutePrefixes` default at resolution
    /// time. Method is normalised to upper-case and path to lower-case
    /// inside the registry; the declared values may use any casing.
    ///
    /// Use for a single public endpoint inside an otherwise-gated
    /// module — e.g. the Forms public-submit handler declares
    /// `withRouteSurfaceRequirement "POST" "/api/forms/public/submit"
    /// SurfaceRequirement.claimBearerOnly` while the module's
    /// `DefaultSurfaceRequirement` stays `userOrTeam` for its admin
    /// routes. **Adds** to the module's override list.
    let withRouteSurfaceRequirement
        (httpMethod: string)
        (path: string)
        (requirement: SurfaceRequirement)
        (m: ServerModule)
        : ServerModule =
        {
            m with
                RouteSurfaceRequirements = m.RouteSurfaceRequirements @ [ (httpMethod, path), requirement ]
        }

    /// Declare what one `(method, path)` route of this module
    /// may do: an effect envelope (a host-capability invocation beyond it
    /// is refused by the effect gate, with a `Pure` envelope refusing
    /// every invocation and every outbound call) and/or an egress grant
    /// (an outbound call through a platform client to any other origin is
    /// refused). Containment holds what the route reaches THROUGH THE
    /// PLATFORM — the registry `HostCapabilityRegistry.create` builds and
    /// the egress-policed clients — and nothing it reaches around them.
    /// **Adds** to the module's declaration list; at resolution a later
    /// declaration of the same route replaces an earlier one.
    let withRouteEffect
        (httpMethod: string)
        (path: string)
        (declaration: RouteEffectDeclaration)
        (m: ServerModule)
        : ServerModule =
        {
            m with
                RouteEffects = m.RouteEffects @ [ (httpMethod, path), declaration ]
        }

    /// Declare a recurring / event-driven background job
    /// this module owns. The SDK's compose pipeline registers `handler`
    /// against `IJobScheduler` under `handlerName` and schedules a
    /// `JobDefinition` with the given `trigger` for the default scope
    /// (`"_platform"`) — no post-`Build` resolution of `IJobScheduler`
    /// required. The tupled signature matches the canonical example:
    /// `ServerModule.withJobHandler ("overdue-scan", handler, CronTrigger "0 8 * * *")`.
    ///
    /// Uses `JobPrecision.Minute` (the in-process default's only
    /// supported precision), empty payload, default retry policy, and
    /// an auto-built per-scope idempotency key with a one-year TTL so
    /// restart re-registration is a no-op. Modules needing per-tenant
    /// fan-out across multiple scopes, a custom retry policy, or a
    /// non-empty payload use `withScheduledJob` with a fully-formed
    /// `ScheduledJobDeclaration` instead.
    ///
    /// When `ServerConfig.JobScheduler = NoJobScheduler`, declarations
    /// emit a single startup `Warn` and skip registration — a module
    /// declaring jobs in an unscheduled deployment is a config mismatch,
    /// not a crash. **Adds** to the module's job list.
    let withJobHandler (handlerName: string, handler: IJobHandler, trigger: Trigger) (m: ServerModule) : ServerModule =
        let declaration = ScheduledJobDeclaration.create handlerName handler trigger

        {
            m with
                JobHandlers = m.JobHandlers @ [ declaration ]
        }

    /// Declare a background job with full control over
    /// every `JobRegistration` knob (`Scopes`, `Payload`, `RetryPolicy`,
    /// `ShardKey`, `Precision`, `Idempotency`, `Tags`). Construct via
    /// `ScheduledJobDeclaration.create` + the fluent `with*` helpers;
    /// see `withJobHandler` for the common tupled shorthand. **Adds** to
    /// the module's job list.
    let withScheduledJob (declaration: ScheduledJobDeclaration) (m: ServerModule) : ServerModule = {
        m with
            JobHandlers = m.JobHandlers @ [ declaration ]
    }

    /// Run `callback` once each delivery completes: after the
    /// response of a request that ingested data, or after an ingestion job
    /// attempt (a declared scheduled pull, a watched location's poll, a
    /// queued refresh) returns. It receives the application's services and
    /// the delivery — every table's run, committed or failed — under the
    /// scope the platform resolved for it, so post-delivery work needs no
    /// route of its own. A throwing callback is logged and audited under
    /// `name` and never reaches the delivery. **Adds** to the module's
    /// hook list. See
    /// `docs/platform/modules.md#delivery-completed-hooks`.
    ///
    /// ```fsharp
    /// ServerModule.create "Trading"
    /// |> ServerModule.withDeliveryCompleted ("briefing", fun services delivery -> async {
    ///     if DeliveryCompleted.Delivery.isComplete delivery then
    ///         do! enqueueBriefing services delivery.Scope })
    /// ```
    let withDeliveryCompleted
        (name: string, callback: DeliveryCompleted.DeliveryCompletedCallback)
        (m: ServerModule)
        : ServerModule =
        {
            m with
                DeliveryCompletedHooks =
                    m.DeliveryCompletedHooks
                    @ [
                        {
                            DeliveryCompleted.DeliveryCompletedHook.Name = name
                            DeliveryCompleted.DeliveryCompletedHook.Callback = callback
                        }
                    ]
        }

    /// Attach an opt-in module-binding stamp. The stamp is
    /// checked at `addModule` time against the deployment's configured
    /// `IModuleBindingVerifier` (see `ServerApp.withModuleBindingVerifier`):
    /// a stamp that verifies under a trust anchor loads the module, an
    /// unverifiable stamp drops it. Modules without a stamp leave this
    /// `None` and are unaffected.
    let withBindingStamp (stamp: ModuleBindingStamp) (m: ServerModule) : ServerModule = {
        m with
            BindingStamp = Some stamp
    }

    /// Declare an explicit stable `ComponentId` for this
    /// module. `declaredId` is a bare token (e.g. `"orders-service"`); it
    /// is namespaced under the `module:` slot via `ComponentId.ofModule`,
    /// so the resolved id is independent of the module's display `Name`.
    /// Declaring an explicit id lets a deployment rename the sidebar /
    /// header `Name` without churning the identity that telemetry
    /// correlation, hot-reload, and config-diffing key against. Omitting
    /// the call leaves the id name-derived (GP 11) — byte-for-byte
    /// unchanged. A duplicate resolved id across modules fails at compose
    /// time (`ServerApp.run`) with a readable error.
    let withComponentId (declaredId: string) (m: ServerModule) : ServerModule = {
        m with
            ComponentId = Some(ComponentId.ofModule declaredId)
    }

// ─── Module-load startup observability ───────────────────────────────
//
// `addModule` resolves each module to exactly one outcome. The outcome is
// accumulated by value on `ServerApp` during the (pure) composition pass
// and emitted through `app.Logger` at `run` — a logger is reliably set by
// then, whereas at `addModule` time the composition order does not
// guarantee one. Quiet by default (GP 13): a normally-registered module
// logs at `Debug`, so a stock deployment (nothing filtered, no binding
// gate) prints nothing at the default `Info` level; only a *drop*
// (`ModuleFiltered` / `ModuleBindingRejected`) raises an `Info`/`Warn`.

/// How `addModule` resolved a single module. Machine-readable — a test
/// asserts on the accumulated `(moduleId, outcome)` list directly rather
/// than scraping log text.
type ModuleLoadOutcome =
    /// Passed the name filter and the binding gate (no gate active, or a
    /// stamp that verified) → registered.
    | ModuleRegistered
    /// Dropped by `ModuleFilter`; carries the active filter string.
    | ModuleFiltered of filter: string
    /// A binding verifier was configured, the module carried no stamp, and
    /// the verifier admitted it under its unbound policy.
    | ModuleUnboundAllowed
    /// Dropped by the binding gate; carries the neutral rejection reason
    /// (from the `BindingOutcome`).
    | ModuleBindingRejected of reason: string

// ─── What a builder writes into the configuration ─────────────────────
//
// A builder that appends to, or sets one field of, `ServerConfig` records
// the write as an override instead of editing `ServerApp.Config` in place.
// `run` folds the overrides onto the consumer's `Config` ONCE, in the
// order they were added, so `withConfig` (which sets `Config` and nothing
// else) can sit on either side of `addModules` / `withAlertRule` / … and
// the composed application is the same (finding B10: a trailing
// `withConfig` used to discard every one of them).

/// One write a builder makes to the deployment's
/// `ServerConfig`: the field it writes (for diagnostics and the order
/// tests) and the edit. `ServerApp.effectiveConfig` applies the edits in
/// the order they were added, after the consumer's `withConfig` value.
[<NoEquality; NoComparison>]
type ConfigOverride = {
    /// What wrote it: the `ServerConfig` field a builder sets or appends
    /// to (`nameof`), or `module:<name>` for a module's declarations.
    Field: string
    Apply: ServerConfig -> ServerConfig
}

// ─── ServerApp — record form of the `compose` arguments ──────────────
//
// `ServerApp` is a drop-in replacement for calling `compose` positionally.
// Fields default to `None`/empty; override only what's needed. `addModule`
// fans a `ServerModule`'s contributions into the right collections, so
// the composition root lists modules and lets the wiring follow.

/// Record form of the `compose` arguments.
type ServerApp = {
    Config: ServerConfig
    Handlers: HttpHandler list
    DataTypes: DataType list
    VectorisationHandlers: VectorisationHandler list
    Auth: IAuthProvider option
    Logger: ILogger option
    Storage: IBlobStorage option
    Notifications: INotificationChannel option
    Extensions: ComposeExtensions
    /// Accumulated from each `addModule` call. Populated into
    /// `ServerConfig.ModuleNames` at `run` time.
    ModuleNames: string list
    /// Accumulated from each `addModule` call that carries a schema.
    /// Populated into `ServerConfig.ModuleConfigs` at `run` time using
    /// the module's `Name` as the `ModuleConfigEntry.ModuleKey`.
    ModuleConfigs: ModuleConfigEntry list
    /// Accumulated `(moduleName, handler) list` across every registered
    /// `ServerModule`, handed to `InMemoryModuleQueryBus` at
    /// `run` time to build the cross-module query registry.
    QueryHandlerRegistrations: (string * ModuleQueryHandler) list
    /// Accumulated `(moduleName, DataType) list` across every
    /// registered `ServerModule`, handed to `DataCatalog`
    /// at `run` time so admin UIs and AI tools can enumerate
    /// available data types and their producer modules.
    DataTypeRegistrations: (string * DataType) list
    /// Accumulated AI tool registrations across every `ServerModule`.
    /// Each entry pairs an `AIToolDefinition` with its executor;
    /// `composeWithAI` reads this list (instead of taking a separate
    /// tools parameter) and registers them with the `AIToolRegistry`.
    /// Empty when no module exposes AI tools.
    AITools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list
    /// Transactional notification sinks. Apps register
    /// adapters for email / SMS / push via
    /// `ServerApp.withTransactionalSink`; `compose` validates that
    /// at most one sink is registered per `Kind`. Empty list (the
    /// default) skips the transactional dispatcher and leaves the
    /// notification channel un-decorated, so deployments without
    /// out-of-band delivery pay zero runtime cost.
    TransactionalSinks: INotificationSink list
    /// Companion-contributed health probes. Apps add one
    /// per backend (Redis multiplexer, AI provider key resolution,
    /// vector store load state, etc.) via
    /// `ServerApp.withHealthCheck`. The SDK aggregator (run near
    /// end-of-compose) feeds every registered probe into BCL's
    /// `MapHealthChecks` pipeline. Empty list = only the three
    /// first-party probes (storage, auth, event store) participate.
    HealthChecks: HealthChecks.IHealthCheck list
    /// Companion-contributed startup config validators.
    /// Apps add one per remote dependency (OIDC issuer, Redis,
    /// SMTP, etc.) via `ServerApp.withConfigValidator`. The SDK
    /// aggregator (run near end-of-compose) walks every registered
    /// validator and aborts startup with a single-line error if any
    /// returns `Error`. Empty list = only the two first-party
    /// validators (blob-storage round-trip, secret-store sentinel)
    /// participate.
    ConfigValidators: ConfigValidation.IConfigValidator list
    /// Optional encryption-key resolver. When `Some`, the
    /// registered `IBlobStorage` is wrapped with `EncryptedBlobStorage`
    /// so every Upload / Download passes through AES-GCM envelope
    /// encryption transparently. The resolver chooses the security
    /// model: `SingleKeyResolver` (platform-wide), `PerScopeKeyResolver`
    /// (per-tenant, with crypto-shred), or a custom impl. `None` (the
    /// default) leaves the storage layer un-decorated — deployments
    /// without app-level envelope encryption pay zero runtime cost.
    EncryptionKeyResolver: IBlobEncryptionKeyResolver option
    /// Entity-type registrations. Each closure receives the
    /// shared `EntityRegistry` and calls `Register<'T>(registration)`
    /// on it. The closure pattern preserves `'T` per registration
    /// without exposing erasure to consumers — they call
    /// `ServerApp.withEntity<'T>(reg)` and the closure carries the
    /// type witness through to compose time. Empty list = no entity
    /// types declared; only meaningful when
    /// `ServerConfig.Stores.EntityStore = FeatureMode.Enabled`.
    EntityRegistrations: (EntityStore.EntityRegistry -> unit) list
    /// Module-contributed seed / fixture packs. Apps (or
    /// modules) register a deterministic `ISeedPack` via
    /// `ServerApp.withSeedPack`; `run` folds each into DI as an
    /// `ISeedPack` singleton, and `SeedDataLoader` applies them once per
    /// `Name@Version` at end-of-compose when `ServerConfig.SeedData` is
    /// enabled. Empty list (the default) registers nothing — a
    /// composition with no packs pays zero runtime cost (GP 13). Only
    /// meaningful when `SeedData = EnabledSeedData | ForcedSeedData`;
    /// `NoSeedData` never resolves the list.
    SeedPacks: ISeedPack list
    /// Optional override for the per-team compute quota
    /// policy. When `None` (default), `compose` registers the SDK
    /// default — `BlobBackedTeamQuotaPolicy` reading from the reserved
    /// `_platform.usage` config schema when `UsageMetering =
    /// FeatureMode.Enabled`, or `NoOpTeamQuotaPolicy` when
    /// `FeatureMode.Disabled`. Deployments needing custom logic (e.g. a
    /// SaaS billing provider that gates by subscription tier rather
    /// than fixed thresholds) supply their own `ITeamQuotaPolicy`
    /// here.
    QuotaPolicy: ITeamQuotaPolicy option
    /// Optional canonical platform-wide BYOK
    /// provider-profile store. The AI assistant is its first real
    /// caller. When `Some`,
    /// `run` registers it as the `IProviderProfile` DI singleton so any
    /// BYOK consumer (the AI assistant via `AIOptions`, a rental
    /// gateway, any future app) resolves "which provider / which key"
    /// without depending on the AI assistant companion. `None` (the
    /// default) registers nothing — GP 13 zero footprint; deployments
    /// with no BYOK surface pay no runtime cost. The AI path supplies
    /// this via `AIOptions.create` / `RagOptions.create` (a required
    /// dependency there); non-AI BYOK consumers opt in via
    /// `ServerApp.withProviderProfile`.
    ProviderProfile: IProviderProfile option
    /// Companion-contributed metrics sinks. Each companion
    /// (OpenTelemetry exporter at `src/Metrics/OpenTelemetry/`, a
    /// future StatsD push companion, etc.) registers its sink via
    /// `ServerApp.withMetricsSink`; `compose` wraps the in-process
    /// `PrometheusMetricsSink` plus every companion sink in a
    /// `FanOutMetricsSink` so a single `Increment` call dispatches to
    /// every registered sink. Empty list = only the in-process
    /// Prometheus default participates. Only meaningful when
    /// `ServerConfig.Observability.MetricsEndpoint = FeatureMode.Enabled`;
    /// `FeatureMode.Disabled` ignores the list.
    MetricsSinks: Metrics.IMetricsSink list
    /// Audit-log external-export sinks. Apps register one
    /// per destination (Splunk HEC, Datadog Logs, S3 Object Lock
    /// archive, custom SIEM endpoint) via `ServerApp.withAuditSink`;
    /// `compose` rejects duplicate `Name`s with a fatal startup error.
    /// Empty list (the default) skips the audit replicator entirely —
    /// no `AuditReplicationHookedEventStore` decorator, no
    /// `AuditReplicator` `BackgroundService`, no cursor blobs. The
    /// lightweight default carries zero replication overhead;
    /// regulated-sector deployments needing SOC 2 / HIPAA / GDPR
    /// Article 30 / SOX-compliant audit log replication add sinks here.
    AuditSinks: IAuditSink list
    /// Optional override for the audit replicator's
    /// retry / batching / catch-up tuning. When `None` (default),
    /// `compose` registers `AuditReplicatorOptions.defaults`.
    /// Deployments running multiple sinks with conflicting latency /
    /// throughput needs override per deployment.
    AuditReplicator: AuditReplicatorOptions option
    /// Module-scoped metric registrations accumulated from
    /// each `addModule` call whose `ServerModule` declared metrics via
    /// `ServerModule.withMetrics`. Each entry carries `Module = Some
    /// moduleName` so the sink auto-namespaces it to
    /// `toolup.{moduleName}.{name}`. `compose` folds this list into the
    /// in-process `PrometheusMetricsSink` alongside
    /// `Metrics.StandardMetrics.registrations`. Empty (the default) =
    /// only the SDK standard metrics are registered.
    MetricRegistrations: Metrics.MetricRegistration list
    /// Accumulated grounding **metric** registrations across
    /// every registered `ServerModule` that declared metrics via
    /// `ServerModule.declareMetrics`. Each entry pairs the module name
    /// with a `MetricDefinition`; `run` folds them into an
    /// `IMetricRegistry` DI singleton, rejecting a metric id declared by
    /// two modules. Empty (the default) — no registry singleton is
    /// registered, so composition is byte-for-byte the pre-519 graph
    /// (GP 13). Distinct from `MetricRegistrations` (observability).
    RegisteredMetrics: Grounding.MetricRegistration list
    /// Accumulated grounding **subject** registrations, the
    /// hierarchy twin of `RegisteredMetrics`.
    RegisteredSubjects: Grounding.SubjectRegistration list
    /// Accumulated subject descriptions across every registered
    /// `ServerModule` (`ServerModule.describeSubjects`), each paired with
    /// its describing module. Empty (the default) — nothing changes.
    RegisteredSubjectDescriptions: Grounding.SubjectDescriptionRegistration list
    /// Accumulated **fact-table** declarations across every
    /// registered `ServerModule` (`ServerModule.declareFactTables`), each
    /// paired with its declaring module. Empty (the default) — no table
    /// registry is composed and no fact-table preflight is registered, so
    /// the composition is byte-for-byte the pre-887 graph (GP 13).
    RegisteredFactTables: Grounding.FactTableRegistration list
    /// Accumulated fact-table descriptions across every registered
    /// `ServerModule` (`ServerModule.describeFactTables`), each paired with
    /// its describing module. Empty (the default) — nothing changes.
    RegisteredFactTableDescriptions: Grounding.FactTableDescriptionRegistration list
    /// Accumulated dataset models across every registered `ServerModule`
    /// (`ServerModule.declareDatasetModel`), each paired with its declaring
    /// module. Empty (the default) — nothing changes.
    RegisteredDatasetModels: Grounding.DatasetModelRegistration list
    /// Accumulated views across every registered `ServerModule`
    /// (`ServerModule.declareViews`), each paired with its declaring module.
    /// Empty (the default) — nothing changes.
    RegisteredViews: Grounding.FactViewRegistration list
    /// Where the composition binds declared tables
    /// (`ServerApp.bindFactTables`). The physical half of the logical
    /// declaration: a `Required` table no binding covers refuses to start.
    FactTableBindings: Grounding.FactTableBinding list
    /// The composition-declared disclosure purposes (the
    /// "declared why" facet), accumulated by the facts companion's
    /// purpose compose and projected into the manifest beside the 526
    /// grounding entries. Empty (the default) — a purpose-free
    /// composition is byte-for-byte unchanged (GP 13).
    RegisteredPurposes: RegisteredPurpose list
    /// Optional distributed-tracing sink. `None` (default)
    /// registers `NoOpActivitySink` so every instrumented seam in the
    /// pipeline (`ScopeResolutionMiddleware`, `JobScheduler.dispatchOne`,
    /// `WebhookDispatcher.runDelivery`, `TransactionalDispatcher
    /// .runDelivery`, `IModuleQueryBus.Ask`) sees a non-null sink and
    /// elides at zero cost — no `ActivitySource`, no span allocations,
    /// no listener thread. Deployments wanting OTel-compatible
    /// distributed tracing (OTLP / Datadog APM / Honeycomb / Jaeger /
    /// Application Insights) wire `OtelActivitySink.create ()` from
    /// the `ToolUp.Platform.Metrics.OpenTelemetry` companion. Only
    /// one sink supported per deployment; multi-sink fan-out is not
    /// implemented because the OpenTelemetry SDK already supports
    /// multiple exporters per `TracerProvider`.
    ActivitySink: IActivitySink option
    /// Compose-time outbound rate-limit declarations. Each
    /// companion that issues calls to a quota-bearing upstream provider
    /// (data-source connector, AI provider, transactional sink,
    /// webhook dispatcher) registers one `RateLimitDescriptor` via
    /// `ServerApp.withRateLimitDescriptor`; `compose` feeds the
    /// accumulated list into the registered `IRateLimiter` at
    /// construction so `Wait` calls know which window to apply for
    /// each `RateLimitKey.Provider`. Empty list (the default) =
    /// `IRateLimiter` admits every call regardless of `RateLimiter`
    /// mode (a registered descriptor is required to actually gate
    /// emission sites). Only meaningful when
    /// `ServerConfig.RateLimiter = FeatureMode.Enabled`;
    /// `FeatureMode.Disabled` ignores the list and resolves to a pass-through.
    RateLimitDescriptors: RateLimitDescriptor list
    /// Companion-contributed post-deploy smoke tests. Apps
    /// add one per backend whose end-to-end integration needs deploy-
    /// time verification via `ServerApp.withSmokeTest`. The SDK
    /// dispatcher (`SmokeTestHandler`) feeds every registered probe
    /// — first-party plus companion — into the parallel run at
    /// `GET /api/_internal/smoke`. Empty list = only the SDK's first-
    /// party probes participate (blob storage, notification channel,
    /// job scheduler, event store, data-object store, audit log)
    /// when `ServerConfig.SmokeTest = FeatureMode.Enabled`.
    SmokeTests: SmokeTests.ISmokeTest list
    /// DSR data exporters. Each per-store exporter
    /// (`EventStoreErasureHandler.exporter`,
    /// `DataObjectStoreErasureHandler.exporter`, etc.) is added via
    /// `ServerApp.withDataExporter`. The IDataSubjectRequestApi mount
    /// resolves the list per-request from DI; `compose` folds it into
    /// `Extensions.ServiceConfig` so consumers don't need to touch
    /// the DI seam directly. Empty list = the
    /// `IDataSubjectRequestApi.RequestExport` call returns a zero-
    /// segment archive even when `DataSubjectRequests = Enabled _` —
    /// apps that enable the substrate without registering exporters
    /// have wiring drift, not a substrate bug.
    DataExporters: IDataExporter list
    /// DSR erasure handlers. Same shape as `DataExporters`:
    /// `ServerApp.withErasureHandler` accumulates per-store handlers;
    /// `compose` folds them into `Extensions.ServiceConfig`; the route
    /// handler resolves the list per-request. Empty list = preview
    /// returns an empty per-handler map and confirm reports zero
    /// records affected.
    ErasureHandlers: IErasureHandler list
    /// OAuth Authorization-Code credential flows (`IOAuthCredentialFlow`).
    /// Same shape as `DataExporters` / `ErasureHandlers`:
    /// `ServerApp.withOAuthFlow` accumulates one flow per upstream
    /// provider; `compose` folds each into `Extensions.ServiceConfig`
    /// as `AddSingleton<IOAuthCredentialFlow>`; the substrate's
    /// `/api/oauth/{flowName}/*` handlers resolve the matching flow
    /// per-request by `Name` (via `OAuthFlowHandler.findFlow`). Empty
    /// list = no flow registered, so every `/api/oauth/*` path 404s even
    /// under `DataIngestion = FeatureMode.Enabled` — a deployment that
    /// enables data-ingestion without registering a flow has wiring
    /// drift, not a substrate bug (mirrors the DataExporters gating note).
    OAuthCredentialFlows: IOAuthCredentialFlow list
    /// Registered OAuth 1.0a flows (one per 1.0a provider).
    /// `run` folds each into DI as an `IOAuth1aFlow` singleton so the
    /// `/api/oauth1a/{flowName}/*` handlers resolve it by `Name`. Empty
    /// (the default) registers nothing (GP 13); only meaningful when
    /// `ServerConfig.OAuth1a = FeatureMode.Enabled`.
    OAuth1aFlows: IOAuth1aFlow list
    /// Optional override for the email-keyed pending-invitation
    /// store (`IPendingInviteStore`). When `None` (default), `compose`
    /// registers `InMemoryPendingInviteStore` over the resolved
    /// `IBlobStorage` — the single-instance blob+lock+cache impl —
    /// for a single replica, and the
    /// ETag-based `BlobPendingInviteStore` (over the
    /// `IConditionalBlobStorage` seam) for `ReplicaCount > 1` when the
    /// resolved storage supports conditional writes. An optional
    /// `RedisPendingInviteCache` decorator may also bind here for
    /// cross-process cache invalidation under high read load. The
    /// interface is registered unconditionally so the team-invitation
    /// handler resolves it from DI without mode-conditional fallback.
    PendingInviteStore: IPendingInviteStore option
    /// Optional anonymous→user migration hook
    /// invoked on the first authenticated request that follows an
    /// anonymous session in the same browser. When `None` (default),
    /// `compose` registers `NoOpAnonymousSessionMigrator` so the
    /// trigger-detection path in the middleware (deferred — lands in
    /// the C.1 continuation) can read the singleton uniformly without
    /// a None-branch. Deployments wanting guest-data migration
    /// implement `IAnonymousSessionMigrator` and wire via
    /// `ServerApp.withSubjectMigrator`; compose multiple per-module
    /// migrators with `AnonymousSessionMigrator.compose`.
    SubjectMigrator: IAnonymousSessionMigrator option
    /// Composable decorator chain wrapped
    /// around the registered `IShareTokenStore` (when one is wired).
    /// Each entry is a function that takes the inner store and returns
    /// a wrapped store; entries apply outside-in so the last
    /// `withShareTokenStoreDecorator` call wraps the others. Empty list
    /// (the default) leaves the registered store un-decorated. The
    /// canonical first consumer is the `RevokeOnIssuerRemoved`
    /// companion — additional decorators (per-
    /// token rate-limit, audit replication, etc.) compose via this
    /// list without restructuring the substrate registration.
    ShareTokenStoreDecorators: (IShareTokenStore -> IShareTokenStore) list
    /// Accumulated module-level surface defaults.
    /// `(routePrefix, requirement)` pairs derived from each
    /// `ServerModule.RoutePrefixes × DefaultSurfaceRequirement` at
    /// `addModule` time. Folded into the per-process
    /// `SurfaceRequirementRegistry.ModulePrefixes` at `compose` time
    /// (see `SurfaceRequirementRegistry.merge`). Empty list (the
    /// default) leaves the registry's `ModulePrefixes` populated solely
    /// by `fromServerConfig`'s bridge — the pre-B.3 behaviour.
    ModuleSurfaceDefaults: (string * SurfaceRequirement) list
    /// Accumulated per-route exact-match
    /// `SurfaceRequirement` overrides. `((method, path), requirement)`
    /// triples accumulated from each `ServerModule.RouteSurfaceRequirements`
    /// at `addModule` time. Folded into the per-process
    /// `SurfaceRequirementRegistry.Exact` map at `compose` time.
    RouteSurfaceOverrides: ((string * string) * SurfaceRequirement) list
    /// Accumulated `(moduleId, routePrefix)` attribution.
    /// The SAME `ServerModule.RoutePrefixes` declarations
    /// `ModuleSurfaceDefaults` reads, paired with the module's `Name`
    /// instead of its `SurfaceRequirement` — because opt-in
    /// module-visibility route hardening has to answer "which module owns
    /// this path", and `ModuleSurfaceDefaults` has already thrown the
    /// module identity away by the time it reaches the registry.
    /// Consumed only when `ServerConfig.ModuleVisibility =
    /// EnforcedModuleVisibility`; accumulated unconditionally because it
    /// costs one list append per module and the alternative is a
    /// compose-order dependency on when the knob is read.
    ModuleRoutePrefixes: (string * string) list
    /// Accumulated scheduled-job declarations. Sourced from
    /// each `ServerModule.JobHandlers` at `addModule` time and from
    /// direct `withScheduledJob` calls on the app (for composition-root-
    /// owned crons that aren't tied to a single module). `compose`
    /// passes the list to `ComposeJobs.registerScheduledJobDeclarations`
    /// after the `IJobScheduler` singleton is built; each declaration
    /// is registered + scheduled per scope (or `["_platform"]` when
    /// `Scopes` is empty). Empty list (the default) is a no-op — the
    /// pre-9b.B behaviour, where modules wanting a cron resolved
    /// `IJobScheduler` from the built `IServiceProvider` themselves.
    ScheduledJobs: ScheduledJobDeclaration list
    /// 0.5.7 — optional directory-lookup substrate. When `Some`,
    /// `compose` registers the impl as the `IUserDirectory` DI
    /// singleton so `UserDirectoryApiHandler` can resolve it
    /// per-request and the SDK's `UserDirectoryTypeahead.userTypeahead` typeahead
    /// returns matching directory entries. `None` (default) leaves the
    /// substrate unregistered — the handler short-circuits every
    /// `SearchUsers` call to `Ok []` and the typeahead UI degrades to
    /// a plain text input. Wired via `ServerApp.withUserDirectory`
    /// (typically with `EntraDirectory.fromManagedIdentity` from the
    /// `ToolUp.AuthProviders.EntraDirectory` companion).
    UserDirectory: IUserDirectory option
    /// Dotted-name of every companion-set composition that
    /// opts into the duplicate-guard. Currently only
    /// `"ToolUp.Forms"` (see `FormsCompose.composeForms`). A second
    /// `withForms` on the same pipeline sees its own marker already
    /// present and fails fast via
    /// `ServerApp.ensureCompanionNotAlreadyComposed` instead of
    /// cascading into the duplicate-entity-registration /
    /// double-mounted-route failures the pre-Phase-1h shape would have
    /// produced at first request. Other companions (AI / RAG /
    /// Scheduling / Asset / PublicRendering) still rely on their
    /// existing duplicate-detection paths (metric-sink construction /
    /// DI-singleton replace / route-double-mount); they may opt in to
    /// the same marker convention in a follow-up by calling
    /// `ensureCompanionNotAlreadyComposed` at entry and
    /// `withCompanionMarker` before returning.
    ComposedCompanions: string list
    /// Optional opt-in module-binding verifier. When `Some`,
    /// `addModule` consults it as a second gate after the module-name
    /// filter: a module presenting a `BindingStamp` is dropped unless the
    /// stamp verifies under one of the verifier's trust anchors, and a
    /// stamped module is fail-closed (dropped) even when this is `None`.
    /// `None` (the default) with unstamped modules is byte-identical to
    /// the pre-165 pipeline (GP 13). Wired via
    /// `ServerApp.withModuleBindingVerifier` (e.g.
    /// `DefaultModuleBindingVerifier.create` from `ToolUp.ArtefactSigning`).
    ModuleBindingVerifier: IModuleBindingVerifier option
    /// Opt-in transient-fault resilience for the resolved
    /// `IBlobStorage`. `NoResilience` (the default) resolves to the bare
    /// storage — no decorator in the hot path, byte-for-byte unchanged
    /// (GP 13). `WithResiliencePolicy policy` wraps it in
    /// `ResilientBlobStorage` so every method retries transient faults /
    /// trips the breaker / honours the per-call timeout per the policy
    /// record (GP 12 rule 3, retry-as-data). Wired via
    /// `ServerApp.withStorageResilience`.
    StorageResilience: ResilienceMode
    /// Opt-in transient-fault resilience for the resolved
    /// `ISecretStore`. Same shape as `StorageResilience`; `NoResilience`
    /// (the default) leaves the secret store un-decorated. Wired via
    /// `ServerApp.withSecretResilience`.
    SecretResilience: ResilienceMode
    /// The application's own `ISecretStore` (a KMS-backed
    /// companion, or whatever `SecretStore.fromEnv` selected). `None` (the
    /// default) composes the raw `FileSecretStore`, unchanged. When set,
    /// it is the ONE store every preflight validator and internal store
    /// receives, after `SecretResilience` is applied. Wired via
    /// `ServerApp.withSecretStore`.
    SecretStore: Secrets.ISecretStore option
    /// The composition root's override of the secret-store
    /// preflight timeout. `None` (the default) lets the store's kind choose:
    /// a supplied store gets `IConfigValidator.remoteSecretStoreTimeout`, the
    /// SDK's file store keeps `IConfigValidator.defaultTimeout`. Wired via
    /// `ServerApp.withSecretStorePreflightTimeout`.
    SecretStorePreflightTimeout: TimeSpan option
    /// The deployment's cross-instance lease primitive, resolved before any
    /// subsystem is composed so the job scheduler, the webhook dispatcher
    /// and the platform-admin store all take it. `None` (the default) is the
    /// in-process lock. Wired via `ServerApp.withDistributedLock`.
    DistributedLock: IDistributedLock option
    /// Per-module load outcome, accumulated in `addModule`
    /// order and emitted through `Logger` at `run`. Empty until the first
    /// `addModule`; a stock deployment accumulates only `ModuleRegistered`
    /// entries that log at `Debug` (silent at the default level — GP 13).
    ModuleLoadOutcomes: (string * ModuleLoadOutcome) list
    /// Resolved `(moduleName, ComponentId)` for every
    /// registered module, accumulated in `addModule` order. The id is the
    /// module's explicit `ComponentId` when declared (via
    /// `ServerModule.withComponentId`), else the name-derived default
    /// (`ComponentId.ofModule Name`). `run` checks this set for
    /// uniqueness at compose time — a duplicate resolved id is a
    /// compose-time failure, not a runtime surprise. Empty until the
    /// first `addModule`.
    ModuleComponentIds: (string * ComponentId) list
    /// Accumulated `(moduleName, declaredGrantPolicy)` pairs,
    /// one per registered `ServerModule`. Projected at `run` time into a
    /// `ModuleGrantPolicyRegistry`, which is registered in DI **only when
    /// at least one module declares something other than
    /// `AdminDiscretion`** — so a deployment that declares no policy
    /// composes no registry, wraps no store, loads no grant records, and
    /// is byte-for-byte its pre-551 self (GP 11 / GP 13).
    ///
    /// Accumulated in the same fold that appends `ModuleNames`, which is
    /// what makes the registry's keys a subset of the composed module set
    /// by construction rather than by convention.
    ModuleGrantPolicies: (string * GrantPolicy) list
    /// Accumulated `(moduleName, declaredAIExposure)` pairs
    /// for the modules that DECLARED one, in registration order. A module
    /// that declared nothing contributes no entry — undeclared and
    /// `NotQueryable` are the same thing, so the absence carries the
    /// default rather than a row saying so. Projected at `run` time into
    /// a `ModuleAIExposureRegistry`, registered in DI only when at least
    /// one module opted IN; with no registration the `_platform.ai.*`
    /// gate reads every module as not queryable, which is the
    /// safer-by-default behaviour the phase exists to establish.
    ///
    /// Accumulated in the same fold that appends `ModuleNames`, so the
    /// registry's keys are a subset of the composed module set by
    /// construction — and the orphan check at `run` asserts it anyway,
    /// because a drift here fails SILENTLY (a module the author opted in
    /// would simply stay invisible).
    ModuleAIExposures: (string * ModuleAIExposure) list
    /// Each module's declared field classifications, keyed by
    /// the module's `Name` and accumulated by `addModule`. `serviceConfig`
    /// folds them into the registered `IFieldClassifier`.
    ModuleClassifications: (string * FieldClassification list) list
    /// The deployment's `EgressPolicy` for the registered
    /// `IEgressGate`. `None` is `EgressGate.declaredDefaultPolicy`, never
    /// "no gate". Set via `ServerApp.withClassificationEgressPolicy`.
    ClassificationEgressPolicy: EgressPolicy option
    /// Each module's routes: its typed routes, the methods it declares
    /// narrow, and how many handlers the compose chain cannot read. What
    /// `serviceConfig` checks against the classification policy. Accumulated
    /// by `addModule` from `ServerModule.ClassifiedRoutes` and `Handlers`.
    ModuleClassifiedRoutes: ModuleRoutes list
    /// How grant-event notices to affected principals are
    /// rendered and delivered. `None` means the shipped defaults, NOT
    /// "no notices": the notice loop is the point of the phase, and a
    /// deployment that declared a `GrantPolicy` and assumed the notice
    /// came with it would otherwise get silence. What `None` costs is
    /// still nothing in an `AdminDiscretion`-only deployment — the
    /// observer is composed alongside the write guard, on the same
    /// non-empty-registry condition (GP 13).
    ///
    /// Set it with `ServerApp.withGrantNotifications`, whose one
    /// genuinely deployment-specific job is the `PartyRef` resolver: a
    /// party reference is an opaque deployment string (GP 9), so absent
    /// a resolver the declared-party leg reaches nobody.
    GrantNotifications: GrantNotification.GrantNotificationSettings option
    /// The opt-in model-execution compose leg. `Some` registers
    /// `IModelRegistry` (and optionally the scorer / executor policy /
    /// registration observers) into the DI graph; `None` — the
    /// default — appends no registration at all, so a deployment that does
    /// not compose the leg is byte-for-byte what it was (GP 13).
    ///
    /// Until this existed no forge compose path registered an
    /// `IModelRegistry`, so a deployment mounting `ModelExecutionApi` had
    /// to hand-register one and learned that from its first request.
    /// `ModelExecutionDepsValidator` now names the gap at startup.
    ///
    /// Set it with `ServerApp.withModelExecution`.
    ModelExecutionCompose: ComposeModelExecution.ModelExecutionComposeOptions option
    /// The team output-visibility declaration (default level and
    /// allowed set), recorded by `FactsComposeOptions.TeamOutputVisibility` so
    /// `compositionManifest` can project it. `None` — the default — means
    /// team output visibility is not composed, and the manifest carries no
    /// knob for it (byte-identical to before this field).
    TeamOutputVisibility: TeamOutputVisibilitySettings option
    /// What companions and builders add to the deployment, as
    /// data, in the order they were added. `run` folds the list through
    /// `ServiceConfig.append` after the consumer's `Extensions.ServiceConfig`,
    /// so a later `withExtensions` (which sets that record) no longer
    /// discards a companion's registrations. Add to it with
    /// `ServerApp.addContribution` or `ServerApp.addServiceConfig`; read
    /// what `run` will apply with `ServerApp.serviceConfig`.
    Contributions: Contribution list
    /// The writes builders made to `ServerConfig`, in the
    /// order made. Folded onto `Config` once, by `effectiveConfig`, so a
    /// `withConfig` on either side of them keeps them.
    Overrides: ConfigOverride list
    /// The companions composed onto the deployment, in the order added:
    /// each is applied once, by `resolve`, to the deployment as every
    /// builder left it, so a companion sees the final configuration, the
    /// final module set and every builder's work whichever side of them it
    /// was added. A companion is `ServerApp -> ServerApp`; it never wraps
    /// the record.
    Companions: CompanionTier list
    /// The audit-event kinds companions and modules declare, each through
    /// its own `AuditEventFamily` (`withAuditEvents`). `run` composes them
    /// with the platform's kinds into the `AuditEventRegistry` and refuses
    /// a kind two registrants declare.
    AuditEventRegistrations: AuditEventRegistration list
}

/// One companion composed onto a deployment: its identity, and what it
/// adds — applied by `ServerApp.resolve` to the finished deployment.
and [<NoEquality; NoComparison>] CompanionTier = {
    Owner: ComponentId
    Apply: ServerApp -> ServerApp
}

module ServerApp =
    let empty: ServerApp = {
        Config = ServerConfig.defaults
        Handlers = []
        DataTypes = []
        VectorisationHandlers = []
        Auth = None
        Logger = None
        Storage = None
        Notifications = None
        Extensions = ComposeExtensions.empty
        ModuleNames = []
        ModuleConfigs = []
        QueryHandlerRegistrations = []
        DataTypeRegistrations = []
        AITools = []
        TransactionalSinks = []
        HealthChecks = []
        ConfigValidators = []
        EncryptionKeyResolver = None
        EntityRegistrations = []
        SeedPacks = []
        MetricsSinks = []
        QuotaPolicy = None
        ProviderProfile = None
        AuditSinks = []
        AuditReplicator = None
        MetricRegistrations = []
        RegisteredMetrics = []
        RegisteredSubjects = []
        RegisteredSubjectDescriptions = []
        RegisteredFactTables = []
        RegisteredFactTableDescriptions = []
        RegisteredDatasetModels = []
        RegisteredViews = []
        FactTableBindings = []
        RegisteredPurposes = []
        ActivitySink = None
        RateLimitDescriptors = []
        SmokeTests = []
        DataExporters = []
        ErasureHandlers = []
        OAuthCredentialFlows = []
        OAuth1aFlows = []
        PendingInviteStore = None
        SubjectMigrator = None
        ShareTokenStoreDecorators = []
        ModuleSurfaceDefaults = []
        RouteSurfaceOverrides = []
        ModuleRoutePrefixes = []
        ScheduledJobs = []
        UserDirectory = None
        ComposedCompanions = []
        ModuleBindingVerifier = None
        StorageResilience = NoResilience
        SecretResilience = NoResilience
        SecretStore = None
        SecretStorePreflightTimeout = None
        DistributedLock = None
        ModuleLoadOutcomes = []
        ModuleComponentIds = []
        ModuleGrantPolicies = []
        ModuleAIExposures = []
        ModuleClassifications = []
        ClassificationEgressPolicy = None
        ModuleClassifiedRoutes = []
        GrantNotifications = None
        ModelExecutionCompose = None
        TeamOutputVisibility = None
        Contributions = []
        Overrides = []
        Companions = []
        AuditEventRegistrations = []
    }

    /// **Sets** the companion `owner` composes: `apply` runs once, when the
    /// deployment is resolved, over the deployment as the builders left it.
    /// A second call with the same `owner` replaces the first in place.
    let withCompanion (owner: ComponentId) (apply: ServerApp -> ServerApp) (app: ServerApp) : ServerApp =
        let tier = { Owner = owner; Apply = apply }

        {
            app with
                Companions =
                    if app.Companions |> List.exists (fun t -> t.Owner = owner) then
                        app.Companions |> List.map (fun t -> if t.Owner = owner then tier else t)
                    else
                        app.Companions @ [ tier ]
        }

    /// The deployment with every companion applied, in the order added, to
    /// the deployment as the builders left it. A companion that composes
    /// another is applied after it. Resolving a resolved deployment changes
    /// nothing; `run`, `serviceConfig`, `effectiveConfig` and the manifest
    /// all read the resolved deployment.
    let rec resolve (app: ServerApp) : ServerApp =
        match app.Companions with
        | [] -> app
        | tiers ->
            tiers
            |> List.fold (fun acc tier -> tier.Apply acc) { app with Companions = [] }
            |> resolve

    /// **adds** a contribution. Contributions are applied by
    /// `run` in the order they were added, after the consumer's
    /// `Extensions.ServiceConfig`; a later `withExtensions` keeps them. A
    /// companion root contributes under its own `ComponentId`
    /// (`Contribution.service owner register`).
    let addContribution (contribution: Contribution) (app: ServerApp) : ServerApp = {
        app with
            Contributions = app.Contributions @ [ contribution ]
    }

    /// **adds** a write to `ServerConfig`: `apply` runs on the
    /// consumer's `Config` when `run` composes, after every override added
    /// before it. `field` names what it writes (see `ConfigOverride`). The
    /// platform's set-one-field and append builders are written with it, so
    /// a later `withConfig` keeps what they wrote.
    let addOverride (field: string) (apply: ServerConfig -> ServerConfig) (app: ServerApp) : ServerApp = {
        app with
            Overrides = app.Overrides @ [ { Field = field; Apply = apply } ]
    }

    /// The `ServerConfig` `run` composes: the consumer's
    /// `Config` with every override folded on in the order added, then the
    /// module names and config schemas `addModule` accumulated. Read a
    /// builder's write back through this, never off `app.Config` — which
    /// holds only what `withConfig` set.
    let effectiveConfig (app: ServerApp) : ServerConfig =
        let app = resolve app
        let config = app.Overrides |> List.fold (fun config o -> o.Apply config) app.Config

        {
            config with
                ModuleNames =
                    if config.ModuleNames.IsEmpty then
                        app.ModuleNames
                    else
                        config.ModuleNames
                ModuleConfigs = config.ModuleConfigs @ app.ModuleConfigs
        }

    /// The contributions in the order `run` applies them:
    /// every provider of a seam before every contribution that requires it,
    /// the order added otherwise (`ContributionPlan.order`). An unmet
    /// requirement or a cycle refuses the composition, naming both ends.
    let contributionPlan (app: ServerApp) : Contribution list =
        let app = resolve app

        match ContributionPlan.order app.Contributions with
        | Ok plan -> plan
        | Error refusal -> failwith (ContributionRefusal.describe refusal)

    /// The reserved owner of a registration added through `addServiceConfig`:
    /// the deployment's own composition (the reserved `_deployment` scope).
    let private deploymentOwner: ComponentId = ComponentId.ofModule "_deployment"

    /// **adds** DI registrations: `register` runs after every
    /// registration added before it, in the order added, and survives a
    /// later `withExtensions` (the builder that **sets** the whole
    /// `ComposeExtensions` record). The registrations are owned by the
    /// deployment itself; a companion that has an identity of its own uses
    /// `addContribution (Contribution.service owner register)`.
    let addServiceConfig (register: IServiceCollection -> IServiceCollection) (app: ServerApp) : ServerApp =
        addContribution (Contribution.service deploymentOwner register) app

    /// The platform's own builders contribute under the platform's
    /// reserved identity (`_platform`, the id `EventTopology` and
    /// `EgressPolicy` already attribute platform-owned work to).
    let private addPlatformServices (register: IServiceCollection -> IServiceCollection) (app: ServerApp) =
        addContribution (Contribution.service EgressPolicy.platformComponent register) app

    /// What the classification seam registers. `TryAdd`, and
    /// after every host registration, so a host that registered its own
    /// `IFieldClassifier` or `IEgressGate` keeps it; the gate is registered
    /// over whichever classifier stands, and the registered `IEntityStore` is
    /// wrapped in `ClassifiedWriteGuard` over it, so a write carrying the
    /// redaction placeholder in a classified field is refused. A composition
    /// with neither a declaration nor a host classifier registers nothing
    /// (GP 13).
    let private classificationServices
        (registry: ModuleClassificationRegistry)
        (policy: EgressPolicy option)
        (unkeptClaims: string list)
        (services: IServiceCollection)
        : IServiceCollection =
        if not (ModuleClassificationRegistry.isEmpty registry) then
            services.AddSingleton<ModuleClassificationRegistry>(registry) |> ignore

            Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<IFieldClassifier>(
                services,
                DefaultFieldClassifier.create (ModuleClassificationRegistry.classifications registry)
            )

        // What the policy implies and the seam cannot deliver reaches the
        // operator as a preflight warning, never as silence.
        if not (List.isEmpty unkeptClaims) then
            services.AddSingleton<ConfigValidation.IConfigValidator>(
                { new ConfigValidation.IConfigValidator with
                    member _.Name = "classification-route-reach"
                    member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

                    member _.Validate() = async {
                        return ConfigValidation.ValidationResult.Warning(String.Join(" ", unkeptClaims))
                    }
                  interface ConfigValidation.IStructuralClassValidator
                }
            )
            |> ignore

        if services |> Seq.exists (fun d -> d.ServiceType = typeof<IFieldClassifier>) then
            Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<IEgressGate>(
                services,
                fun (sp: IServiceProvider) ->
                    EgressGate.make
                        (sp.GetRequiredService<IFieldClassifier>())
                        (defaultArg policy EgressGate.declaredDefaultPolicy)
                        (sp.GetRequiredService<IAuditLog>())
            )

            match ServiceComposition.captureDescriptor<IEntityStore.IEntityStore> services with
            | Some store ->
                services.Remove store.Descriptor |> ignore

                // Re-registered at the lifetime the inner store declared, through
                // the registration forms the containment analyzer recognises.
                let guard (classifier: IFieldClassifier) (sp: IServiceProvider) : IEntityStore.IEntityStore =
                    ClassifiedWriteGuard(classifier, store.Resolve sp)

                match store.Descriptor.Lifetime with
                | ServiceLifetime.Scoped ->
                    services.AddScoped<IEntityStore.IEntityStore>(
                        Func<IServiceProvider, IEntityStore.IEntityStore>(fun sp ->
                            guard (sp.GetRequiredService<IFieldClassifier>()) sp)
                    )
                    |> ignore
                | ServiceLifetime.Transient ->
                    services.AddTransient<IEntityStore.IEntityStore>(
                        Func<IServiceProvider, IEntityStore.IEntityStore>(fun sp ->
                            guard (sp.GetRequiredService<IFieldClassifier>()) sp)
                    )
                    |> ignore
                | _ ->
                    services.AddSingleton<IEntityStore.IEntityStore>(
                        Func<IServiceProvider, IEntityStore.IEntityStore>(fun sp ->
                            guard (sp.GetRequiredService<IFieldClassifier>()) sp)
                    )
                    |> ignore
            | None -> ()

        services

    /// The DI registrations `run` applies at the fixed point
    /// after the SDK's own: the consumer's `Extensions.ServiceConfig`, then
    /// every contribution's, in the order added. `None` when there are
    /// none. This is what a test that builds a provider from a composed
    /// app applies (reading `Extensions.ServiceConfig` alone misses every
    /// contribution).
    let serviceConfig (app: ServerApp) : (IServiceCollection -> IServiceCollection) option =
        let app = resolve app

        contributionPlan app
        |> List.fold
            (fun acc contribution ->
                match contribution.Kind with
                | Service register -> ServiceConfig.append register acc
                | Hosted unit -> ServiceConfig.append (fun services -> Hosting.register services unit) acc
                | Staged register ->
                    ServiceConfig.append (fun services -> register (Substrate.find services) services) acc
                | Routes _
                | DescribedRoutes _
                | Validator _
                | Middleware _ -> acc)
            app.Extensions.ServiceConfig
        |> fun registered ->
            let classified =
                ModuleClassificationRegistry.ofDeclarations app.ModuleClassifications

            match ModuleClassificationRegistry.conflicts classified with
            | [] -> ()
            | fields ->
                failwith
                    $"""Field classification declared differently by two declarations: {String.Join(", ", fields)}. A field carries one classification; resolving this by composition order could weaken it."""

            let policy =
                defaultArg app.ClassificationEgressPolicy EgressGate.declaredDefaultPolicy

            let declared = ModuleClassificationRegistry.classifications classified

            match ClassifiedRoutes.refusals policy declared app.ModuleClassifiedRoutes with
            | [] -> ()
            | refusals ->
                ServiceComposition.refuse (
                    CompositionRefusal.InvalidDeclaration("ServerModule.withGuardedApi", String.Join(" ", refusals))
                )

            if Option.isNone registered && ModuleClassificationRegistry.isEmpty classified then
                registered
            else
                ServiceConfig.append
                    (classificationServices
                        classified
                        app.ClassificationEgressPolicy
                        (ClassifiedRoutes.unkeptClaims policy declared app.ModuleClassifiedRoutes))
                    registered

    /// The typed APIs `app` serves, from each module's recorded routes and
    /// the described entries of `extensions` (`composedExtensions app`), and
    /// whether a route handler it cannot read is mounted: a module's
    /// `withHandlers` (`UnreadHandlers`), an extension handler or `Routes`
    /// contribution appended without a description, or a handler appended to
    /// `ServerApp.Handlers` itself. `run` registers it for the
    /// accessible-modules answer, so what that answer names is what the
    /// composition mounted.
    let internal servedModuleApis
        (app: ServerApp)
        (extensions: ComposeExtensions)
        : PlatformApiHandler.ServedModuleApis =
        let routes = app.ModuleClassifiedRoutes

        // `addModule` appends each module's handlers one for one, so an entry
        // beyond the modules' own, other than forge's build-identity route, is
        // one the deployment appended to the record's field.
        let appendedDirectly =
            let fromModules =
                routes |> List.sumBy (fun r -> r.Routes.Apis.Length + r.UnreadHandlers)

            let mountedOnApp =
                app.Handlers
                |> List.filter (fun h -> not (obj.ReferenceEquals(h, DevDiagnosticsHandler.buildIdentityRoute)))

            mountedOnApp.Length > fromModules

        let isDescribed (handler: HttpHandler) =
            extensions.Described
            |> List.exists (fun described -> obj.ReferenceEquals(described.Handler, handler))

        let mounted (described: DescribedHandler) =
            extensions.Handlers
            |> List.exists (fun handler -> obj.ReferenceEquals(described.Handler, handler))

        {
            ByModule = routes |> List.map (fun r -> r.Module, r.Routes.Apis |> List.map _.Name)
            AppApis =
                extensions.Described
                |> List.filter mounted
                |> List.collect (fun described -> described.Apis |> List.map _.Name)
                |> List.distinct
            Opaque =
                appendedDirectly
                || not (List.forall isDescribed extensions.Handlers)
                || routes |> List.exists (fun r -> r.UnreadHandlers > 0)
        }

    /// The `ComposeExtensions` `run` hands `compose`: the
    /// consumer's record with the plan's DI registrations (`serviceConfig`),
    /// routes and middleware appended after the consumer's own, in plan
    /// order. A later `withExtensions` therefore never discards what a
    /// builder or companion contributed.
    let composedExtensions (app: ServerApp) : ComposeExtensions =
        let app = resolve app
        let plan = contributionPlan app

        let pick (choose: ContributionKind -> 'T list) =
            plan |> List.collect (fun contribution -> choose contribution.Kind)

        {
            app.Extensions with
                ServiceConfig = serviceConfig app
                Handlers =
                    app.Extensions.Handlers
                    @ pick (function
                        | Routes handlers -> handlers
                        | DescribedRoutes described -> described |> List.map _.Handler
                        | _ -> [])
                Described =
                    app.Extensions.Described
                    @ pick (function
                        | DescribedRoutes described -> described
                        | _ -> [])
                PreMiddleware =
                    app.Extensions.PreMiddleware
                    @ pick (function
                        | Middleware(MiddlewarePosition.Pre, thunk) -> [ thunk ]
                        | _ -> [])
                PostMiddleware =
                    app.Extensions.PostMiddleware
                    @ pick (function
                        | Middleware(MiddlewarePosition.Post, thunk) -> [ thunk ]
                        | _ -> [])
        }

    /// The preflight validators `run` hands `compose`: the
    /// deployment's own (`withConfigValidator`), then every `Validator`
    /// contribution in plan order.
    let composedValidators (app: ServerApp) : ConfigValidation.IConfigValidator list =
        let app = resolve app

        app.ConfigValidators
        @ (contributionPlan app
           |> List.choose (fun contribution ->
               match contribution.Kind with
               | Validator check -> Some check
               | _ -> None))

    /// Compose the model-execution leg: register
    /// `IModelRegistry` (and optionally the `IModelScorer`, the
    /// executor policy, and registration observers) so the
    /// `ModelExecutionApi` face resolves them instead of refusing with
    /// `SubstrateDisabled` on the first request.
    ///
    /// Absent by default (GP 13) — a composition that never calls this
    /// appends no registration and is byte-for-byte unchanged.
    ///
    /// ```fsharp
    /// ServerApp.empty
    /// |> ServerApp.withConfig { ServerConfig.defaults with ModelExecution = FeatureMode.Enabled }
    /// |> ServerApp.withModelExecution ComposeModelExecution.ModelExecutionComposeOptions.defaults
    /// ```
    ///
    /// The defaults build the blob-backed `BlobModelRegistry` over the
    /// `IDataObjectStore` + `IAuditLog` forge already composed, emitting
    /// the artifact → dataset-version lineage edge when an `ILineageStore`
    /// is present. `ModelExecutionComposeOptions.withRegistry` /
    /// `withScorer` / `withPolicy` / `withObserver` override each leg.
    /// **Sets** the value; a later call replaces it.
    let withModelExecution (options: ComposeModelExecution.ModelExecutionComposeOptions) (app: ServerApp) : ServerApp = {
        app with
            ModelExecutionCompose = Some options
    }

    /// Tune the grant-event notice fan-out: supply the
    /// deployment's `PartyRef` → user-id resolution, override the
    /// per-audience message shapes, or switch a delivery leg off.
    ///
    /// ```fsharp
    /// ServerApp.empty
    /// |> ServerApp.withGrantNotifications (
    ///        GrantNotification.GrantNotificationSettings.defaults
    ///        |> GrantNotification.GrantNotificationSettings.withPartyResolver (fun party ->
    ///            match PartyRef.value party with
    ///            | "dpo" -> [ "compliance@example.test" ]
    ///            | _ -> []))
    /// ```
    /// **Sets** the value; a later call replaces it.
    let withGrantNotifications (settings: GrantNotification.GrantNotificationSettings) (app: ServerApp) = {
        app with
            GrantNotifications = Some settings
    }

    /// Companion-conflict validator. Companion compose seams
    /// that opt into the marker convention call this at entry to refuse
    /// re-emitting onto a `ServerApp` that already carries the same
    /// companion's marker. `companionName` is the dotted package name
    /// (e.g. `"ToolUp.Forms"`); the marker also appears on
    /// `ComposedCompanions` after a successful emit so the validator
    /// catches the second call.
    ///
    /// On conflict, raises a clear single-line diagnostic naming the
    /// companion and the canonical resolution paths. Today only
    /// `FormsCompose.composeForms` calls this; the existing cascading
    /// failures (duplicate-metric-name at sink construction,
    /// duplicate-entity-registration at compose, double-mounted route
    /// at first request) remain the backstop for any companion that
    /// hasn't opted in.
    let ensureCompanionNotAlreadyComposed (companionName: string) (app: ServerApp) : unit =
        if List.contains companionName app.ComposedCompanions then
            failwithf
                "%s: companion already composed on this ServerApp pipeline. The same companion cannot be stacked twice (each call re-registers its DI services, re-appends its metric declarations, and re-mounts its routes — the cascading failures land at sink construction or first request). Combine all your %s configuration in a single call (e.g. one withForms invocation that builds up every schema/workflow/action), or rebuild the pipeline from ServerApp.empty."
                companionName
                companionName

    /// **add** a companion marker to `ComposedCompanions`
    /// after a successful compose emit. Paired with
    /// `ensureCompanionNotAlreadyComposed` at the top of the same
    /// compose seam.
    /// **Adds** the marker to `ComposedCompanions`.
    let withCompanionMarker (companionName: string) (app: ServerApp) : ServerApp = {
        app with
            ComposedCompanions = app.ComposedCompanions @ [ companionName ]
    }

    /// **Adds** data sources read from their named settings at start and seeded into the config store (`DataSourceFromSettings`).
    let withDataSourcesFromSettings (sources: DataSourceFromSettings list) (app: ServerApp) : ServerApp =
        addServiceConfig (DataSourceFromSettings.register sources) app

    /// **Adds** reference datasets declared as data, verified now and readable through `IReferenceData` (`ReferenceData`).
    let withReferenceData (datasets: ReferenceDataset list) (app: ServerApp) : ServerApp =
        addServiceConfig (ReferenceData.register datasets) app

    /// **Sets** the consumer's `ServerConfig`, replacing any earlier
    /// `withConfig` value. The builders that append to it
    /// (`withAlertRule`, `withNotificationCategory`, `withPeerRoutePrefix`,
    /// `addModule`, …) or set one field of it (`withSeedData`,
    /// `withSecurityHardening`, …) record overrides that `run` folds onto
    /// this value (`effectiveConfig`), so they survive it on either side.
    let withConfig (c: ServerConfig) (app: ServerApp) : ServerApp = { app with Config = c }
    /// **Sets** the value; a later call replaces it.
    let withAuth (a: IAuthProvider) (app: ServerApp) : ServerApp = { app with Auth = Some a }

    /// Select the durable per-subject consent-state store
    /// mode. `EntityBackedConsentStateStore` registers the durable store
    /// over `IEntityStore` (requires `EntityStore = FeatureMode.Enabled`;
    /// the compose path registers the `ConsentRecord` entity type
    /// automatically). Default `NoConsentStateStore` registers nothing
    /// (GP 13). Sugar over a `Config` update so the consent store reads
    /// the same as every other fluent opt-in.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withConsentStateStore (mode: ConsentStateStoreMode) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.Stores.ConsentStateStore) (fun config -> {
            config with
                Stores = {
                    config.Stores with
                        ConsentStateStore = mode
                }
        })

    /// Register a deterministic seed / fixture pack. Modules
    /// contribute their own demo/fixture data (GP 9); `run` folds each
    /// pack into DI and `SeedDataLoader` applies them once per
    /// `Name@Version` at end-of-compose, gated on `ServerConfig.SeedData`.
    /// Registering a pack is inert until the mode is enabled — a pack on
    /// a `NoSeedData` composition is never resolved (GP 13). **Adds**
    /// (append-only), so several modules each add their own.
    let withSeedPack (pack: ISeedPack) (app: ServerApp) : ServerApp = {
        app with
            SeedPacks = app.SeedPacks @ [ pack ]
    }

    /// Register a companion's or a module's audit-event kinds, from its
    /// compose step. **Adds**: each registrant adds its own family; `run`
    /// refuses the composition when two registrants declare one kind.
    let withAuditEvents (registration: AuditEventRegistration) (app: ServerApp) : ServerApp = {
        app with
            AuditEventRegistrations = app.AuditEventRegistrations @ [ registration ]
    }

    /// Set the seed-data mode (`NoSeedData` default /
    /// `EnabledSeedData` / `ForcedSeedData`). Sugar over
    /// `{ Config with SeedData = mode }`. `EnabledSeedData` refuses
    /// startup on a Team / multi-team shape; `ForcedSeedData` overrides
    /// that refusal deliberately.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withSeedData (mode: SeedDataMode) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.SeedData) (fun config -> { config with SeedData = mode })

    /// Opt into the module-binding gate. Once a verifier is
    /// configured, `addModule` drops any module whose `BindingStamp` does
    /// not verify under one of the verifier's trust anchors. Compose with
    /// `DefaultModuleBindingVerifier.create anchors` from
    /// `ToolUp.ArtefactSigning`, or any custom `IModuleBindingVerifier`.
    /// **Sets** the value; a later call replaces it.
    let withModuleBindingVerifier (verifier: IModuleBindingVerifier) (app: ServerApp) : ServerApp = {
        app with
            ModuleBindingVerifier = Some verifier
    }

    /// **Sets** the value; a later call replaces it.
    let withLogger (l: ILogger) (app: ServerApp) : ServerApp = { app with Logger = Some l }
    /// **Sets** the value; a later call replaces it.
    let withStorage (s: IBlobStorage) (app: ServerApp) : ServerApp = { app with Storage = Some s }

    /// Register a path prefix as a peer-bearer-auth route.
    /// `PeerBearerAuthMiddleware` validates `Authorization: Bearer
    /// <token>` against `ISecretStore.GetSecret("_platform",
    /// $"peers/{peerName}/bearer")` for every request matching one of
    /// these prefixes, using the `X-Peer-Name` header to identify the
    /// caller. On success the middleware stamps `HttpContext.Items
    /// ["PeerName"]` so the handler can partition state per caller;
    /// on mismatch the response is 401 before the handler runs.
    ///
    /// Peer routes are exempt from `AuthEnforcementMiddleware`'s user-
    /// auth check — the bearer IS the authentication. Companions
    /// register their peer-shaped handler prefixes via this builder.
    ///
    /// The federation tier's richer `IPeerAuthProvider` (JWT, delegated
    /// assertions, capability handshake) coexists on different
    /// prefixes — a deployment can register `withPeerRoutePrefix
    /// "/api/peer/echo"` for the bearer flavour and the federation
    /// substrate at `/api/peer/federated/` at the same time.
    ///
    /// **Adds** to `ServerConfig.MultiInstance.PeerRoutePrefixes`.
    let withPeerRoutePrefix (prefix: string) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.MultiInstance.PeerRoutePrefixes) (fun config -> {
            config with
                MultiInstance = {
                    config.MultiInstance with
                        PeerRoutePrefixes = config.MultiInstance.PeerRoutePrefixes @ [ prefix ]
                }
        })

    /// **Sets** the value; a later call replaces it.
    let withNotifications (n: INotificationChannel) (app: ServerApp) : ServerApp = { app with Notifications = Some n }

    /// 0.5.7 — register a directory-lookup companion. The impl is
    /// registered as the `IUserDirectory` DI singleton at compose
    /// time so `UserDirectoryApiHandler.userDirectoryApi` can resolve
    /// it per-request from `HttpContext.RequestServices`. The SDK's
    /// `TeamManagerUI` invite-form typeahead surfaces the substrate's
    /// matches to the operator typing into the "Invite a member"
    /// field. Without a directory companion, every `SearchUsers`
    /// call short-circuits to `Ok []` and the typeahead degrades to
    /// a plain text input (the operator still types the full email
    /// and the existing invite-by-email flow accepts it). Typical
    /// companion: `ToolUp.AuthProviders.EntraDirectory` —
    /// `EntraDirectory.fromManagedIdentity` reads the App Service
    /// managed identity to call Microsoft Graph's `/users` endpoint.
    /// **Sets** the value; a later call replaces it.
    let withUserDirectory (directory: IUserDirectory) (app: ServerApp) : ServerApp = {
        app with
            UserDirectory = Some directory
    }

    /// Register an out-of-band transactional notification
    /// sink (email / SMS / push). Each sink advertises a `Kind`
    /// matching one of `NotificationKind.SinkKind` constants;
    /// duplicate-`Kind` registrations are caught at compose time and
    /// fail the deployment. Sinks themselves come from
    /// `src/NotificationChannels/<Family>/<Vendor>/` companion
    /// packages — `withTransactionalSink (SmtpNotificationSink.create
    /// secretStore logger)`.
    ///
    /// Registering any sink causes `compose` to:
    ///   * wrap the `INotificationChannel` with
    ///     `DispatchingNotificationChannel` so transactional kinds
    ///     bypass the wire transport;
    ///   * register the SDK-shipped `_platform.notification_prefs`
    ///     schema so admins see the kill-switch tab;
    ///   * host `TransactionalDispatcher` as `IHostedService`.
    ///
    /// Apps without transactional delivery omit this call entirely
    /// — zero runtime cost. **Adds** to the app's sink list.
    let withTransactionalSink (sink: INotificationSink) (app: ServerApp) : ServerApp = {
        app with
            TransactionalSinks = app.TransactionalSinks @ [ sink ]
    }

    /// Register a declarative alert rule. Each rule watches a
    /// metric (`IMetricsSink` accumulator) or a health probe
    /// (`IHealthCheck`) and delivers a notification when its
    /// `ThresholdCondition` holds for `ForDuration`. Registering any rule
    /// causes `compose` to host the `AlertRuleEngine` `BackgroundService`
    /// (subject to the `ProcessProfile` gate — `AllInOne` / `WorkerOnly`
    /// run it, `WebOnly` / `DispatcherOnly` / `ServerlessHost` skip). Apps
    /// without alerting omit the call entirely — zero runtime cost (GP 13).
    /// Rule `Name`s must be unique within a deployment (the engine keys its
    /// per-rule breach window on the name). **Adds** to
    /// `ServerConfig.Observability.AlertRules`.
    let withAlertRule (rule: AlertRule) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.Observability.AlertRules) (fun config -> {
            config with
                Observability = {
                    config.Observability with
                        AlertRules = config.Observability.AlertRules @ [ rule ]
                }
        })

    /// Register several alert rules at once. **Adds** to any
    /// already registered; see `withAlertRule` for the hosting contract.
    let withAlertRules (rules: AlertRule list) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.Observability.AlertRules) (fun config -> {
            config with
                Observability = {
                    config.Observability with
                        AlertRules = config.Observability.AlertRules @ rules
                }
        })

    /// Declare a notification category at the composition
    /// root (an app-level category no single module owns, e.g. a
    /// non-suppressible `security.password-reset`). Same validation and
    /// the same inert-until-enabled rule as
    /// `ServerModule.withNotificationCategories`. **Adds** to
    /// `ServerConfig.NotificationCategories`.
    let withNotificationCategory (category: NotificationCategory) (app: ServerApp) : ServerApp =
        if not (NotificationCategory.isValidId category.Id) then
            invalidArg
                "category"
                $"Notification category id '{category.Id}' is invalid: lower-case letters, digits, '.', '-' and '_' only, no leading or trailing dot."

        app
        |> addOverride (nameof ServerConfig.defaults.NotificationCategories) (fun config -> {
            config with
                NotificationCategories = config.NotificationCategories @ [ category ]
        })

    /// Declare several app-level notification categories at
    /// once; **adds**, like `withNotificationCategory`.
    let withNotificationCategories (categories: NotificationCategory list) (app: ServerApp) : ServerApp =
        categories |> List.fold (fun a c -> withNotificationCategory c a) app

    /// Register an audit-log external-export sink (Splunk
    /// HEC, Datadog Logs, S3 Object Lock archive, custom SIEM
    /// endpoint). Each sink advertises a deployment-unique `Name`;
    /// duplicate-`Name` registrations are caught at compose time and
    /// fail the deployment (mirrors the duplicate-kind rejection
    /// on `INotificationSink`). Sinks themselves come from
    /// `src/AuditSinks/<Vendor>/` companion packages —
    /// `withAuditSink (S3ArchiveAuditSink.create blobStorage logger)`.
    ///
    /// Registering any sink causes `compose` to:
    ///   * wrap the inner `IEventStore` with
    ///     `AuditReplicationHookedEventStore` so audit events flow
    ///     into the replicator's per-sink bounded channels;
    ///   * host `AuditReplicator` as `IHostedService`;
    ///   * register every sink as an `IAuditSink` DI singleton (for
    ///     test / diagnostic visibility — the live dispatch path
    ///     holds them via constructor capture in `AuditReplicator`).
    ///
    /// Apps without external audit replication omit this call entirely
    /// — zero runtime cost. **Adds** to the app's sink list.
    let withAuditSink (sink: IAuditSink) (app: ServerApp) : ServerApp = {
        app with
            AuditSinks = app.AuditSinks @ [ sink ]
    }

    /// The `EgressPolicy` of the `IEgressGate` the classification
    /// seam registers, in place of `EgressGate.declaredDefaultPolicy`.
    /// **Sets** the value; a later call replaces it.
    let withClassificationEgressPolicy (policy: EgressPolicy) (app: ServerApp) : ServerApp = {
        app with
            ClassificationEgressPolicy = Some policy
    }

    /// Override the default audit replicator tuning
    /// (`AuditReplicatorOptions.defaults`). Deployments wanting larger
    /// batches, longer linger, faster catch-up sweeps, or tighter
    /// retry budgets supply their own `AuditReplicatorOptions` here.
    /// `None` (the default) uses the SDK defaults — see
    /// `AuditReplicatorOptions.defaults` for the trade-offs.
    /// **Sets** the value; a later call replaces it.
    let withAuditReplicatorOptions (options: AuditReplicatorOptions) (app: ServerApp) : ServerApp = {
        app with
            AuditReplicator = Some options
    }

    /// Register a companion-contributed metrics sink
    /// alongside the in-process Prometheus default. Each companion
    /// exposes its `IMetricsSink` instance via a small constructor
    /// (`OtelMetricsSink.create logger`, etc.) — the deployment wires
    /// it into `ServerApp` so `compose` can fold every registered
    /// sink into a `FanOutMetricsSink` that dispatches every emission
    /// to all wrapped sinks. Apps that only want the in-process
    /// Prometheus default omit this call entirely. The list is
    /// ignored when `ServerConfig.Observability.MetricsEndpoint = FeatureMode.Disabled`
    /// — emission sites resolve `IMetricsSink` to `NoOpMetricsSink`
    /// regardless of registered companion sinks, so the deployment
    /// must opt in to metrics through `MetricsEndpoint =
    /// FeatureMode.Enabled` first. **Adds** to the app's sink list.
    let withMetricsSink (sink: Metrics.IMetricsSink) (app: ServerApp) : ServerApp = {
        app with
            MetricsSinks = app.MetricsSinks @ [ sink ]
    }

    /// Register companion-contributed `MetricRegistration`s
    /// alongside the module-scoped path (`ServerModule.withMetrics`). A
    /// first-party SDK companion (e.g. `ToolUp.AI` declaring latency
    /// histograms, `ToolUp.RAG` declaring retrieval counters) uses this
    /// to pre-register its `toolup.*`-prefixed metrics so the in-process
    /// `PrometheusMetricsSink` allocates the series at compose time and
    /// emissions flow rather than silently drop. Module-author metrics
    /// continue to use `ServerModule.withMetrics` (auto-namespaced
    /// to `toolup.{moduleName}.{name}`); companion metrics already
    /// carry the literal `toolup.*` name and bypass the namespace
    /// rewrite via `Module = None`. Idempotent across multiple calls —
    /// the same registration appearing twice fails fast at
    /// `PrometheusMetricsSink` construction with a clear duplicate-name
    /// error, so call once at compose-time per companion. **Adds** to the
    /// app's registration list.
    let withMetricRegistrations (regs: Metrics.MetricRegistration list) (app: ServerApp) : ServerApp = {
        app with
            MetricRegistrations = app.MetricRegistrations @ regs
    }

    /// Bind declared fact tables to a store: the physical half
    /// of a module's logical table declaration. A companion that supplies
    /// an `IFactTableWriter` calls this for the tables it serves (the facts
    /// companion's `FactsComposeOptions.FactTableWriter` binds every declared table). The
    /// compose-time preflight refuses to start a composition with a
    /// `Required` table no binding covers, naming the table. **Adds**:
    /// bindings accumulate; for one table an explicit `BindFactTable` wins over a
    /// `BindAllFactTables`, and the last of a kind wins.
    let bindFactTables (binding: Grounding.FactTableBinding) (app: ServerApp) : ServerApp = {
        app with
            FactTableBindings = app.FactTableBindings @ [ binding ]
    }

    /// Accumulate composition-declared disclosure purposes
    /// for the manifest projection. Called by the facts companion's
    /// purpose compose (which owns the typed taxonomy + the gate
    /// enforcement); the platform carries only the generic, readable
    /// declaration (GP 1). **Adds** — append-only across calls.
    let withRegisteredPurposes (purposes: RegisteredPurpose list) (app: ServerApp) : ServerApp = {
        app with
            RegisteredPurposes = app.RegisteredPurposes @ purposes
    }

    /// Register a distributed-tracing sink (peer to
    /// `withMetricsSink`). Each companion exposes its `IActivitySink`
    /// instance via a small constructor (`OtelActivitySink.create ()`
    /// from the `ToolUp.Platform.Metrics.OpenTelemetry` companion) —
    /// the deployment wires it into `ServerApp` so the SDK pipeline
    /// (`ScopeResolutionMiddleware`, `JobScheduler.dispatchOne`,
    /// `WebhookDispatcher.runDelivery`, `TransactionalDispatcher
    /// .runDelivery`, `IModuleQueryBus.Ask`) emits W3C-Trace-Context-
    /// compatible spans through the registered sink. Apps that don't
    /// want distributed tracing omit this call entirely; the SDK
    /// default `NoOpActivitySink` elides every emission at zero cost.
    /// Calling `withActivitySink` twice overrides the prior sink —
    /// only one tracing sink supported per deployment.
    /// **Sets** the value; a later call replaces it.
    let withActivitySink (sink: IActivitySink) (app: ServerApp) : ServerApp = { app with ActivitySink = Some sink }

    /// Declare an outbound rate-limit window for one
    /// upstream provider. Each companion that issues calls to a
    /// quota-bearing service (data-source connector, AI provider,
    /// transactional sink, webhook dispatcher) registers one
    /// `RateLimitDescriptor` naming its provider, the short-window
    /// `(count, duration)` pair, an optional long-window quota
    /// (typically a daily ceiling), and a fairness mode that decides
    /// whether the window is per-tenant (`PerScope`) or shared across
    /// the deployment (`PerProvider`).
    ///
    /// Descriptors are looked up by `Provider` at emission time —
    /// callers `do! ctx.RateLimiter.Wait(key)` before every outbound
    /// HTTP / SDK call, and the limiter applies the descriptor whose
    /// `Provider` matches `key.Provider`. Unregistered providers
    /// admit immediately (the SDK fails open on missing
    /// declarations rather than failing closed on every outbound
    /// call). Only meaningful when
    /// `ServerConfig.RateLimiter = FeatureMode.Enabled`;
    /// `FeatureMode.Disabled` (the default) ignores the registered
    /// descriptors and resolves `IRateLimiter` to `NoOpRateLimiter`.
    ///
    /// Calling twice with the same `Provider` keeps the last
    /// descriptor — the limiter constructs its lookup as a `Map`
    /// keyed by provider, so a later registration overrides an
    /// earlier one. Companion packages should expose one descriptor
    /// per upstream they consume; consumer apps pairing with a
    /// quota-bearing provider call `withRateLimitDescriptor` once
    /// per provider at compose time. **Adds** to the app's descriptor list.
    let withRateLimitDescriptor (descriptor: RateLimitDescriptor) (app: ServerApp) : ServerApp = {
        app with
            RateLimitDescriptors = app.RateLimitDescriptors @ [ descriptor ]
    }

    /// Register a companion-contributed health probe.
    /// Each companion exposes its `IHealthCheck` instance via a small
    /// constructor (`RedisNotificationChannelHealth.create
    /// multiplexer`, `ClaudeAIProviderHealth.create secretStore`, etc.)
    /// — the consumer wires it into `ServerApp` so the SDK aggregator
    /// can pick it up at end-of-compose. Probes are auto-tagged with
    /// their `Kind` so `/health` (Liveness only) and `/ready` (both
    /// kinds) partition correctly. Apps that don't register a probe
    /// for a given subsystem pay nothing — the empty list flows
    /// through compose as a no-op. **Adds** to the app's probe list.
    let withHealthCheck (check: HealthChecks.IHealthCheck) (app: ServerApp) : ServerApp = {
        app with
            HealthChecks = app.HealthChecks @ [ check ]
    }

    /// Mount the production-safe `GET /version` route: the
    /// entry assembly's version and the commit its informational version
    /// carries (`{ "version": ..., "commit": ... }`, `commit` omitted when
    /// the build carried none), `no-store`, and nothing else. **Off by
    /// default**, so no deployment starts disclosing its commit without
    /// asking; independent of `ServerConfig.EnableDevEndpoints`, whose
    /// `/dev/version` lists every loaded assembly and stays dev-only. A
    /// deploy check polls the route until `commit` equals the one it
    /// deployed. Also registers the path with the SPA fallback so a
    /// deployment serving a client bundle answers it from the server
    /// rather than with the shell. Idempotent.
    /// **Adds** the route and its registration (idempotent); the registration is a platform contribution, so a later `withExtensions` keeps it.
    let withBuildIdentity (app: ServerApp) : ServerApp =
        if
            app.Handlers
            |> List.exists (fun h -> obj.ReferenceEquals(h, DevDiagnosticsHandler.buildIdentityRoute))
        then
            app
        else
            let register (s: IServiceCollection) =
                s.AddSingleton<SpaFallbackExcludedPath>({ Path = "/version" })

            {
                app with
                    Handlers = app.Handlers @ [ DevDiagnosticsHandler.buildIdentityRoute ]
            }
            |> addPlatformServices register

    /// Register a companion-contributed post-deploy smoke
    /// test. Each companion exposes its `ISmokeTest` instance via a
    /// small constructor (`RedisNotificationChannelSmoke.create
    /// multiplexer`, `S3StorageSmoke.create client`, etc.) — the
    /// consumer wires it into `ServerApp` so the SDK dispatcher at
    /// `GET /api/_internal/smoke` runs it alongside the first-party
    /// probes. Smoke tests register against the reserved sentinel
    /// scope `"_smoke"` and clean up after themselves. Apps that
    /// don't register a smoke for a given subsystem pay nothing —
    /// the empty list flows through compose as a no-op when
    /// `SmokeTest = FeatureMode.Disabled`. **Adds** to the app's smoke-test list.
    let withSmokeTest (test: SmokeTests.ISmokeTest) (app: ServerApp) : ServerApp = {
        app with
            SmokeTests = app.SmokeTests @ [ test ]
    }

    /// Register a data-subject-request exporter. Each
    /// per-store implementation (`EventStoreErasureHandler.exporter`,
    /// `DataObjectStoreErasureHandler.exporter`,
    /// `ConversationExporter.exporter`, etc.) contributes one
    /// `ExportSegment` per `RequestExport` call; the orchestrator
    /// concatenates segments alphabetically by exporter `Name` for
    /// deterministic byte output. Apps that don't opt into
    /// `ServerConfig.DataSubjectRequests = Enabled _` can still
    /// accumulate exporters — the registration is inert until the
    /// route is mounted, so calling this in a shared composition
    /// helper doesn't force the DSR substrate on at the same time.
    /// Mirrors `withAuditSink` / `withMetricsSink` / `withSmokeTest`
    /// shape: **adds** (append-only accumulation), DI registration deferred to
    /// `run`. Multi-registration is the design — every store gets its
    /// own exporter.
    let withDataExporter (exporter: IDataExporter) (app: ServerApp) : ServerApp = {
        app with
            DataExporters = app.DataExporters @ [ exporter ]
    }

    /// Register a data-subject-request erasure handler.
    /// Each per-store implementation
    /// (`EventStoreErasureHandler.erasureHandler`,
    /// `DataObjectStoreErasureHandler.erasureHandler`, etc.)
    /// contributes one `ErasureSummary` per `PreviewErasure` /
    /// `ConfirmErasure` call. The orchestrator runs handlers
    /// alphabetically by `Name`; deployments that need a specific
    /// ordering register handlers with sort-aware names (`01-events`,
    /// `02-data`, `99-audit`). Multi-registration is the design —
    /// every store gets its own handler. Mirrors `withDataExporter`
    /// in shape and gating behaviour. **Adds** to the app's handler list.
    let withErasureHandler (handler: IErasureHandler) (app: ServerApp) : ServerApp = {
        app with
            ErasureHandlers = app.ErasureHandlers @ [ handler ]
    }

    /// Register an OAuth Authorization-Code credential flow
    /// (`IOAuthCredentialFlow`) — e.g. the GitHub App flow from
    /// `ToolUp.DataSources.GitHub`. Each provider contributes one flow,
    /// dispatched by its `Name` in the `/api/oauth/{flowName}/*` routes;
    /// multi-registration is the design (one flow per upstream provider).
    /// `compose` folds each into DI so `OAuthFlowHandler.findFlow`
    /// resolves it per-request. Routes only mount under
    /// `DataIngestion = FeatureMode.Enabled`. Mirrors `withDataExporter`
    /// / `withErasureHandler` in shape and gating behaviour. **Adds** to
    /// the app's flow list.
    let withOAuthFlow (flow: IOAuthCredentialFlow) (app: ServerApp) : ServerApp = {
        app with
            OAuthCredentialFlows = app.OAuthCredentialFlows @ [ flow ]
    }

    /// Register an OAuth 1.0a flow (one per 1.0a provider).
    /// `run` folds it into DI; the `/api/oauth1a/{name}/*` routes (mounted
    /// when `ServerConfig.OAuth1a = FeatureMode.Enabled`) resolve it by `Name`.
    /// **Adds** (append-only), so several providers each add their own.
    let withOAuth1aFlow (flow: IOAuth1aFlow) (app: ServerApp) : ServerApp = {
        app with
            OAuth1aFlows = app.OAuth1aFlows @ [ flow ]
    }

    /// Register a companion-contributed startup config
    /// validator. Each companion exposes its `IConfigValidator`
    /// instance via a small constructor (`OidcAuthValidator.tryFromEnv`,
    /// `RedisValidator.create multiplexer`,
    /// `SmtpNotificationSinkValidator.fromEnv`, etc.) — the consumer
    /// wires it into `ServerApp` so the SDK aggregator can run it at
    /// end-of-compose, before HTTP binds. Validators that return
    /// `Error` abort startup with a `ConfigPreflightFailedException`;
    /// `Warning`s log + continue. Apps that don't register a validator
    /// for a given subsystem pay nothing — the empty list flows
    /// through compose as a no-op. **Adds** to the app's validator list.
    let withConfigValidator (validator: ConfigValidation.IConfigValidator) (app: ServerApp) : ServerApp = {
        app with
            ConfigValidators = app.ConfigValidators @ [ validator ]
    }

    /// Set the HTTP-surface hardening mode. Shorthand for
    /// `{ app with Config.SecurityHardening = mode }`. `NoSecurityHardening`
    /// (the default) leaves `CspMiddleware` / `CsrfMiddleware` inert and
    /// `/api/csrf-token` answers 204 (tokens not in use); `DefaultSecurityHardening` /
    /// `StrictSecurityHardening` opt the deployment in. The aggregated
    /// CSP reflects whatever `ICspContributor`s are registered, so a
    /// deployment that adds an AI / OIDC companion gets the right
    /// `connect-src` automatically.
    let withSecurityHardening (mode: SecurityHardeningMode) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.SecurityPosture.SecurityHardening) (fun config -> {
            config with
                SecurityPosture = {
                    config.SecurityPosture with
                        SecurityHardening = mode
                }
        })

    /// Register a CSP contributor so its required origins
    /// are folded into the aggregated `Content-Security-Policy` at
    /// compose time. Threads the singleton registration through the
    /// shared `ComposeExtensions.ServiceConfig` (the same seam
    /// companions use directly), so the AI and RAG companions see
    /// it on either side of them. Use for a
    /// CDN-delivered bundle host (`AgGridCdnCspContributor`), a hosted
    /// embed origin, or any deployment-specific origin the first-party
    /// defaults don't cover. **Adds** one registration to the
    /// `ServiceConfig` chain, so contributors accumulate.
    let withCspContributor (contributor: ICspContributor) (app: ServerApp) : ServerApp =
        let register (s: IServiceCollection) =
            s.AddSingleton<ICspContributor>(contributor)

        app |> addPlatformServices register

    /// Opt into a CSP source mode so the aggregated
    /// `Content-Security-Policy` can cover the deployment's own SSR-emitted
    /// inline `<script>` / `<style>` without `'unsafe-inline'`:
    ///
    ///   * `SecurityHardening.NonceCsp` — a per-request random nonce in
    ///     `script-src` / `style-src`, read by layouts via
    ///     `Csp.requestNonce` to stamp inline `<script nonce="…">`. For
    ///     DYNAMIC responses; not cache-safe (see the nonce↔cache
    ///     validator — pair it with `withRenderCache` and startup warns).
    ///   * `SecurityHardening.HashCsp inlineScripts` — `'sha256-…'` source
    ///     hashes over the declared inline-script bodies. Byte-stable
    ///     header, so it survives render-cache hits + `304`s. For CACHED /
    ///     DETERMINISTIC responses.
    ///
    /// Threads the singleton registration through the shared
    /// `ComposeExtensions.ServiceConfig` (like `withCspContributor`), so
    /// `aggregate` reads it and the AI and RAG companions see it.
    /// Only meaningful alongside `withSecurityHardening` (the source mode
    /// shapes the hardening CSP that `CspMiddleware` stamps). Omitting this
    /// call leaves the resolved header byte-for-byte pre-156 (GP 11).
    /// **Adds** a registration (a platform contribution, kept by a later `withExtensions`); the last mode added wins on resolve.
    let withCspSourceMode (mode: SecurityHardening.CspSourceMode) (app: ServerApp) : ServerApp =
        let register (s: IServiceCollection) =
            s.AddSingleton<SecurityHardening.CspSourceMode>(mode)

        app |> addPlatformServices register

    /// Opt into AES-GCM envelope encryption for the
    /// registered `IBlobStorage`. The resolver determines the
    /// security model:
    ///
    ///   * `SingleKeyResolver` — platform-wide single key. One
    ///     cryptographic boundary across all tenants.
    ///   * `PerScopeKeyResolver` — per-tenant keys with crypto-shred
    ///     via `DestroyKey`. Use for multi-tenant deployments hosting
    ///     independent practices, agencies, or businesses on one
    ///     instance.
    ///   * Custom — any `IBlobEncryptionKeyResolver` impl. KMS-backed
    ///     resolvers (AWS KMS / Azure Key Vault / GCP KMS) ship in
    ///     their own sub-companions.
    ///
    /// Apps without app-level envelope encryption omit this call —
    /// the registered `IBlobStorage` is used un-decorated (relying
    /// on cloud-provider at-rest encryption only).
    ///
    /// Calling this multiple times keeps the last resolver. Stacking
    /// encryption layers is not supported in v1.
    /// **Sets** the value; a later call replaces it.
    let withEncryptedBlobStorage (resolver: IBlobEncryptionKeyResolver) (app: ServerApp) : ServerApp = {
        app with
            EncryptionKeyResolver = Some resolver
    }

    /// Opt the resolved `IBlobStorage` into transient-fault
    /// resilience. The resolved storage (after any envelope-encryption
    /// decorator) is wrapped with `ResilientBlobStorage policy`, so every
    /// method retries genuinely-transient thrown faults / trips the
    /// breaker / honours the per-call timeout per the `TransientFaultPolicy`
    /// record. Deterministic `Result.Error` outcomes are values, not
    /// exceptions, so they are never retried. Omitting this call leaves
    /// the storage layer un-decorated and byte-for-byte unchanged (GP 13).
    /// Calling it multiple times keeps the last policy.
    /// **Sets** the value; a later call replaces it.
    let withStorageResilience (policy: TransientFaultPolicy) (app: ServerApp) : ServerApp = {
        app with
            StorageResilience = WithResiliencePolicy policy
    }

    /// Opt the resolved `ISecretStore` into transient-fault
    /// resilience. Same shape as `withStorageResilience`; the secret store
    /// is wrapped with `ResilientSecretStore policy`. Omitting this call
    /// leaves the secret store un-decorated (GP 13).
    /// **Sets** the value; a later call replaces it.
    let withSecretResilience (policy: TransientFaultPolicy) (app: ServerApp) : ServerApp = {
        app with
            SecretResilience = WithResiliencePolicy policy
    }

    /// Supply the deployment's `ISecretStore`. The supplied
    /// store replaces the SDK's `FileSecretStore` default EVERYWHERE the
    /// platform reads or writes a secret: the preflight validators, the
    /// webhook / notification / OAuth / provider-OAuth / data-ingestion
    /// stores, and the DI-registered `ISecretStore`. `withSecretResilience`
    /// still applies, wrapping the supplied store (the wrapper forwards the
    /// store's declared at-rest posture).
    ///
    /// This is the one route; the platform never reads
    /// `TOOLUP_SECRET_STORE` itself. To select a store from the environment,
    /// pipe `SecretStore.fromEnv logger resolvers` in here. When the
    /// environment names one backend and the app supplies another, the
    /// supplied store is the store composed, and the at-rest preflight
    /// judges what IT declares.
    ///
    /// The secret-store preflight validators trust the supplied store's
    /// DECLARED posture (`ISecretStoreAtRestPosture`): a store declaring
    /// `EncryptsAtRest` is taken at its word, so a custom store must
    /// declare it only when it is true. Calling this multiple times keeps
    /// the last store. Omitting it leaves the default byte-for-byte
    /// unchanged.
    /// **Sets** the value; a later call replaces it.
    let withSecretStore (store: Secrets.ISecretStore) (app: ServerApp) : ServerApp = {
        app with
            SecretStore = Some store
    }

    /// Override the secret-store preflight timeout. Not needed
    /// to boot on a cloud secret store: a store supplied through
    /// `withSecretStore` already gets `IConfigValidator.remoteSecretStoreTimeout`,
    /// sized for a cold managed-identity read, and the SDK's file store keeps
    /// `IConfigValidator.defaultTimeout`. Use it when a deployment's measured
    /// cold read needs a different bound — a tighter one to fail fast, or the
    /// full preflight budget. The preflight aggregator clamps any value above
    /// its overall ten-second budget. Calling this multiple times keeps the
    /// last value; a zero or negative timeout is refused, because it would
    /// refuse every boot.
    /// **Sets** the value; a later call replaces it.
    let withSecretStorePreflightTimeout (timeout: TimeSpan) (app: ServerApp) : ServerApp =
        if timeout <= TimeSpan.Zero then
            invalidArg (nameof timeout) (sprintf "the secret-store preflight timeout must be positive (got %O)" timeout)

        {
            app with
                SecretStorePreflightTimeout = Some timeout
        }

    /// Compose the deployment's cross-instance lease primitive — a shared
    /// lock such as `RedisDistributedLock`, or any `IDistributedLock` over a
    /// store every replica reaches. `compose` resolves it before it builds
    /// the job scheduler, the webhook dispatcher and the platform-admin
    /// store, so the scheduler's cron tick is an election across replicas
    /// and `ReplicaCount > 1` no longer pins the in-process scheduler
    /// (`JobSchedulerInstanceValidator`); it is also the `IDistributedLock`
    /// DI hands out. Not calling this keeps the in-process lock, which is
    /// correct for one instance and excludes nothing across replicas.
    /// **Sets** the lock; a later call replaces it.
    let withDistributedLock (distributedLock: IDistributedLock) (app: ServerApp) : ServerApp = {
        app with
            DistributedLock = Some distributedLock
    }

    /// Override the SDK default per-team compute quota
    /// policy. Deployments supply a custom `ITeamQuotaPolicy` to plug
    /// in a SaaS-billing-aware policy, a per-tier subscription gate, or
    /// a custom rate-limit shape; the SDK's `BlobBackedTeamQuotaPolicy`
    /// reads simple ceilings from the `_platform.usage` config schema
    /// and is sufficient for most deployments. Calling this multiple
    /// times keeps the last policy.
    /// **Sets** the value; a later call replaces it.
    let withQuotaPolicy (policy: ITeamQuotaPolicy) (app: ServerApp) : ServerApp = { app with QuotaPolicy = Some policy }

    /// Register the canonical platform-wide BYOK
    /// `IProviderProfile` store. The AI assistant is its first real
    /// caller (the AI assistant resolves providers through this
    /// store instead of the removed `IUserAIConfigStore` shim). When
    /// set, `run` registers the instance as the `IProviderProfile` DI
    /// singleton so any in-process BYOK consumer resolves it.
    ///
    /// The AI path supplies this through `AIOptions.create` /
    /// `RagOptions.create` (a required dependency there, mirrored back
    /// onto this field by their `run`), so AI apps need not call this
    /// directly. Non-AI BYOK consumers (a rental gateway, a future app
    /// reading provider profiles without the AI assistant companion)
    /// opt in here. Calling this multiple times keeps the last store.
    /// Omit it entirely and `compose` registers nothing — GP 13 zero
    /// footprint for deployments with no BYOK surface.
    /// **Sets** the value; a later call replaces it.
    let withProviderProfile (store: IProviderProfile) (app: ServerApp) : ServerApp = {
        app with
            ProviderProfile = Some store
    }

    /// Register an entity type with the typed entity store.
    /// Each call captures the typed `EntityRegistration<'T>` in a
    /// closure that runs at compose time against the shared
    /// `EntityRegistry`. Compose-time evaluation means modules can
    /// register their entity types without seeing the registry
    /// directly.
    ///
    /// Requires `ServerConfig.Stores.EntityStore = FeatureMode.Enabled` to be
    /// set; otherwise the registrations are accumulated but never
    /// flushed. (No runtime warning — silent for ergonomic reasons,
    /// since modules call this at module-load time before the
    /// deployment knows which mode it's running in.) **Adds** to the
    /// app's registration list.
    let withEntity<'T> (registration: EntityTypes.EntityRegistration<'T>) (app: ServerApp) : ServerApp = {
        app with
            EntityRegistrations =
                app.EntityRegistrations
                @ [ (fun registry -> registry.Register<'T>(registration)) ]
    }

    /// Opt into the entity→graph projection bridge. Flips
    /// `ServerConfig.EntityGraphProjection = FeatureMode.Enabled`,
    /// the flag the `ToolUp.Graph.Projection` bridge's
    /// `EntityGraphProjectionCompose.wire` reads to decide whether to run.
    /// Requires `ServerConfig.Stores.EntityStore = FeatureMode.Enabled` + an `IGraphStore` (the default
    /// suffices). Like a graph *engine* companion, the concrete bridge lives
    /// in its own package and is wired by the deployment (it references
    /// `IEntityStore`, so the SDK cannot reference it back without a cycle);
    /// this seam is the `ServerConfig` opt-in that gates that wiring. When
    /// not called, no projection runs and the entity store is byte-identical
    /// (GP 13).
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withEntityGraphProjection (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.EntityGraphProjection) (fun config -> {
            config with
                EntityGraphProjection = FeatureMode.Enabled
        })

    /// **Sets** the consumer's `ComposeExtensions` record, replacing any
    /// earlier `withExtensions` value. The builders that add routes,
    /// middleware or registrations (`withPreMiddleware`,
    /// `withPostMiddleware`, `withRemotingBatching`, `withCspContributor`,
    /// `withDeliveryCompleted`, …) add contributions instead, which `run`
    /// appends after this record's own (`composedExtensions`), so they
    /// survive it on either side.
    let withExtensions (e: ComposeExtensions) (app: ServerApp) : ServerApp = { app with Extensions = e }

    /// Composition seam. **Adds** an `IApplicationBuilder`
    /// thunk that `compose` applies at the **pre** position — after
    /// CORS / security headers, before `ScopeResolutionMiddleware` /
    /// `AuthEnforcementMiddleware`. Use for IP allowlists, custom
    /// auth-precondition rejection, request-shape sanitisation, or
    /// any concern that should short-circuit before the SDK resolves
    /// the caller's scope. Thunks are applied in registration order;
    /// each must return the (potentially modified) builder.
    let withPreMiddleware (f: IApplicationBuilder -> IApplicationBuilder) (app: ServerApp) : ServerApp =
        addContribution (Contribution.middleware deploymentOwner MiddlewarePosition.Pre f) app

    /// Serve the remoting batch route (`POST /api/_batch`), so
    /// a client that calls `RemoteBatching.enable RemoteBatching.DefaultRoute`
    /// sends same-tick calls as one request. Composed at the pre-middleware
    /// seam: every element then runs through scope resolution, surface
    /// enforcement, the rate limiters and the remoting dispatcher on a
    /// request of its own, and through the CSRF middleware too (it sits
    /// ahead of the seam, so it is re-applied per element here — an
    /// element is never admitted on the envelope's CSRF exemption). Not
    /// calling it serves nothing (GP 13). See `RemotingBatch`.
    /// **Adds** one pre-middleware thunk (through `withPreMiddleware`).
    let withRemotingBatching (app: ServerApp) : ServerApp =
        app
        |> withPreMiddleware (fun builder ->
            let services = builder.ApplicationServices
            let config = services.GetRequiredService<ServerConfig>()

            let registry =
                services.GetRequiredService<ToolUp.Platform.Scope.SurfaceEnforcement.SurfaceRequirementRegistry>()

            let csrfPerElement (next: RequestDelegate) : RequestDelegate =
                let csrf = CsrfMiddleware(next, config, registry)
                RequestDelegate(fun ctx -> csrf.InvokeAsync ctx :> System.Threading.Tasks.Task)

            ToolUp.Remoting.Giraffe.RemotingBatch.useBatching
                {
                    ToolUp.Remoting.Giraffe.RemotingBatch.defaults with
                        ElementPipeline = csrfPerElement
                }
                builder)

    /// Composition seam. **Adds** an `IApplicationBuilder`
    /// thunk that `compose` applies at the **post** position — AFTER
    /// `app.UseGiraffe router`, so consumers can register fallback
    /// handlers (custom 404 / catch-all rewrites / debug-only routes)
    /// that only fire when no Giraffe handler matched. Thunks are
    /// applied in registration order.
    let withPostMiddleware (f: IApplicationBuilder -> IApplicationBuilder) (app: ServerApp) : ServerApp =
        addContribution (Contribution.middleware deploymentOwner MiddlewarePosition.Post f) app

    /// Register a custom `IPendingInviteStore` implementation.
    /// When omitted, `compose` auto-selects: `InMemoryPendingInviteStore`
    /// over the resolved `IBlobStorage` — the single-instance blob+lock+
    /// cache impl — for one replica, and
    /// the ETag-based `BlobPendingInviteStore` for `ReplicaCount > 1`
    /// when that storage implements `IConditionalBlobStorage`. Supply a
    /// store here to override the selection either way — e.g. a
    /// `BlobPendingInviteStore` with a custom retry budget, or a
    /// decorated one. Calling this multiple times keeps the last store.
    /// **Sets** the value; a later call replaces it.
    let withPendingInviteStore (store: IPendingInviteStore) (app: ServerApp) : ServerApp = {
        app with
            PendingInviteStore = Some store
    }

    /// Register an anonymous→user session
    /// migrator invoked on the first authenticated request that
    /// follows an anonymous session in the same browser. When
    /// omitted, `compose` registers `NoOpAnonymousSessionMigrator` so
    /// the trigger-detection path in the middleware (deferred —
    /// lands in the C.1 continuation) reads the singleton uniformly.
    /// Compose multiple per-module migrators (Forms `FormDraftMigrator`,
    /// AI `ConversationDraftMigrator`, etc.) with
    /// `AnonymousSessionMigrator.compose` before calling this. Calling
    /// `withSubjectMigrator` multiple times keeps the last migrator —
    /// merge upstream of the call site instead.
    /// **Sets** the value; a later call replaces it.
    let withSubjectMigrator (migrator: IAnonymousSessionMigrator) (app: ServerApp) : ServerApp = {
        app with
            SubjectMigrator = Some migrator
    }

    /// Wrap the registered
    /// `IShareTokenStore` with a decorator that returns a new store.
    /// **Adds**: every call appends to the chain; decorators apply
    /// outside-in so the LAST `withShareTokenStoreDecorator` call
    /// wraps the others. The canonical first consumer is the
    /// `RevokeOnIssuerRemoved` companion;
    /// further decorators (per-token rate-limit, audit replication,
    /// per-claim retention policies) compose via this list without
    /// restructuring the substrate registration.
    ///
    /// No-op when `ServerConfig.Stores.ShareTokenStore = FeatureMode.Disabled`
    /// — the underlying store is `None` so the decorators are never
    /// applied. `SurfaceCoherenceValidator` (Stream B.2) warns at
    /// startup when decorators are registered but no `ClaimBearer`
    /// surface exists.
    let withShareTokenStoreDecorator (decorator: IShareTokenStore -> IShareTokenStore) (app: ServerApp) : ServerApp = {
        app with
            ShareTokenStoreDecorators = app.ShareTokenStoreDecorators @ [ decorator ]
    }

    /// Declare a composition-root-owned background job
    /// (one not tied to a single module). Same shape as
    /// `ServerModule.withJobHandler` — the SDK's compose pipeline
    /// registers `handler` against `IJobScheduler` under `handlerName`
    /// and schedules a `JobDefinition` with the given `trigger` for
    /// the default scope (`"_platform"`).
    ///
    /// Uses `JobPrecision.Minute`, empty payload, default retry, and
    /// an auto-built per-scope idempotency key with a one-year TTL.
    /// Use `withScheduledJob` (full `ScheduledJobDeclaration`) when
    /// the job needs a non-empty payload, custom retry policy, or
    /// per-tenant fan-out across multiple scopes.
    ///
    /// When `ServerConfig.JobScheduler = NoJobScheduler`, declarations
    /// log a single `Warn` and skip — declaring jobs in an unscheduled
    /// deployment is a config mismatch, not a crash. **Adds** to the app's
    /// job list.
    let withJobHandler (handlerName: string, handler: IJobHandler, trigger: Trigger) (app: ServerApp) : ServerApp =
        let declaration = ScheduledJobDeclaration.create handlerName handler trigger

        {
            app with
                ScheduledJobs = app.ScheduledJobs @ [ declaration ]
        }

    /// Declare a composition-root-owned background job
    /// with full control over every `JobRegistration` knob (`Scopes`,
    /// `Payload`, `RetryPolicy`, `ShardKey`, `Precision`, `Idempotency`,
    /// `Tags`). Construct via `ScheduledJobDeclaration.create` + the
    /// fluent `with*` helpers; see `withJobHandler` for the common
    /// tupled shorthand. **Adds** to the app's job list.
    let withScheduledJob (declaration: ScheduledJobDeclaration) (app: ServerApp) : ServerApp = {
        app with
            ScheduledJobs = app.ScheduledJobs @ [ declaration ]
    }

    /// The key the delivery middleware marks the application
    /// builder with, so it is mounted once however many hooks register.
    let private deliveryMiddlewareMounted = "ToolUp.DeliveryCompleted.Mounted"

    /// A request as a delivery: the runs it ingests are
    /// delivered after its response is written, under the scope the platform
    /// resolved for it (read at completion, after scope resolution ran). A
    /// request already inside a delivery (a batch element) adds to it.
    let internal deliveryRequest (ctx: HttpContext) (next: Func<Threading.Tasks.Task>) : Threading.Tasks.Task =
        match DeliveryCompleted.DeliveryScope.current () with
        | Some _ -> next.Invoke()
        | None ->
            let collector =
                DeliveryCompleted.DeliveryCollector(
                    DeliveryCompleted.DeliveryOrigin.Request(ctx.Request.Method, string ctx.Request.Path)
                )

            ctx.Response.OnCompleted(fun () ->
                Async.StartAsTask(
                    DeliveryCompleted.complete collector (StorageScopeResolver.ScopeResolution.forRequest ctx)
                )
                :> Threading.Tasks.Task)

            task {
                use _ = DeliveryCompleted.DeliveryScope.push collector
                do! next.Invoke()
            }

    /// Run `callback` once each delivery completes: after the
    /// response of a request that ingested data, or after an ingestion job
    /// attempt (a declared scheduled pull, a watched location's poll, a
    /// queued refresh) returns — every table of it settled, committed or
    /// failed. It runs under the scope the platform resolved for the
    /// delivery (never a minted one) and is handed the application's
    /// services. A throwing callback is logged and audited as
    /// `DeliveryCallbackFailed` under `name`; the response, the job result
    /// and every other callback are unaffected. A module registers through
    /// `ServerModule.withDeliveryCompleted`; not calling either registers
    /// nothing and mounts nothing (GP 13). **Adds** one hook; the
    /// delivery middleware is mounted once however many register.
    let withDeliveryCompleted
        (name: string, callback: DeliveryCompleted.DeliveryCompletedCallback)
        (app: ServerApp)
        : ServerApp =
        let hook: DeliveryCompleted.DeliveryCompletedHook = { Name = name; Callback = callback }

        let register (s: IServiceCollection) =
            s.AddSingleton<DeliveryCompleted.DeliveryCompletedHook>(hook)

        let mount (builder: IApplicationBuilder) =
            if builder.Properties.ContainsKey deliveryMiddlewareMounted then
                builder
            else
                builder.Properties[deliveryMiddlewareMounted] <- box true
                builder.Use(Func<HttpContext, Func<Threading.Tasks.Task>, Threading.Tasks.Task>(deliveryRequest))

        app
        |> addContribution (Contribution.middleware EgressPolicy.platformComponent MiddlewarePosition.Pre mount)
        |> addPlatformServices register

    /// Opt into back-fill of `OnEvent`-triggered jobs on
    /// detected scheduler tick drift. Default: off. When enabled, a
    /// detected drift (`now - expectedTickTime > 60s` on wake-up) re-
    /// fires each Active `OnEvent`-triggered job once after recording
    /// the `JobSchedulerTickMissed` audit. Cron jobs are NOT
    /// back-filled regardless — cron semantics expect "fire on the
    /// boundary" and re-firing a `*/5 * * * *` rollup three times after
    /// a 15-minute pause would conflate three roll-up windows.
    ///
    /// Operators opt in when their `OnEvent` work is safely re-entrant
    /// (idempotent inserts, dedup'd upserts, advisory side effects).
    /// Non-idempotent work should stay opt-out and either rely on
    /// upstream event redelivery or accept the missed dispatches as a
    /// trade-off for at-most-once semantics.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withBackfillMissedTicks (enabled: bool) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.BackfillMissedTicks) (fun config -> {
            config with
                BackfillMissedTicks = enabled
        })

    /// Opt into the event-trigger catch-up watermark.
    /// Default: off (`OnEvent` triggering stays at-most-once). When
    /// enabled alongside `JobScheduler = InProcessJobScheduler`, the
    /// scheduler persists a per-scope trigger cursor and replays — on
    /// startup and on a periodic sweep — the actual events whose
    /// `OnEvent` triggers the in-memory notify hook never dispatched
    /// (crash window, compose-window writes). Semantics become
    /// at-least-once: the startup overlap window and cursor-flush lag
    /// re-fire a bounded window of already-dispatched triggers, so
    /// handlers must be re-entrant — the same bar
    /// `withBackfillMissedTicks` sets, but replaying real events
    /// (each with its true `eventType` + `eventId`) rather than
    /// blind-re-firing every `OnEvent` job.
    let withEventTriggerCatchUp (enabled: bool) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.EventTriggerCatchUp) (fun config -> {
            config with
                EventTriggerCatchUp = enabled
        })

    /// Select what an audit-write failure does beyond the
    /// audit-write failure counter. Default `LogAndContinue` (prior behaviour —
    /// the action completes, the record is lost, the loss is counted
    /// + logged). Compliance-grade deployments opt into
    /// `RefuseAction` (the action fails with "audit unavailable"
    /// rather than committing un-audited) or `DegradeToFile` (the
    /// record spills to a bounded local directory —
    /// `withAuditFallbackDirectory`, default `audit-fallback/` under
    /// the working directory — and the replay service re-ingests it
    /// once the store recovers). Only consulted when
    /// `AuditLog = FeatureMode.Enabled`.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withAuditFailurePolicy (policy: AuditFailurePolicy) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.AuditFailurePolicy) (fun config -> {
            config with
                AuditFailurePolicy = policy
        })

    /// Override the `DegradeToFile` spill root (default:
    /// `audit-fallback/` under the process working directory).
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withAuditFallbackDirectory (directory: string) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.AuditFallbackDirectory) (fun config -> {
            config with
                AuditFallbackDirectory = Some directory
        })

    /// Opt into the entity-write outbox. Default: off.
    /// When enabled (requires
    /// `EntityStore = FeatureMode.Enabled`),
    /// `OutboxEntityStore.SaveWithEvents` durably couples an entity
    /// save to the `IEventStore` events it implies: a write-ahead
    /// intent stages the events atomically before the save, and the
    /// relay drain publishes them once the save is version-witnessed
    /// as committed (at-least-once; never-committed saves are
    /// discarded unpublished). Resolve `OutboxEntityStore` from DI
    /// for mutations whose events must not be lost.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withEntityOutbox (enabled: bool) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.Stores.EntityOutbox) (fun config -> {
            config with
                Stores = {
                    config.Stores with
                        EntityOutbox =
                            if enabled then
                                FeatureMode.Enabled
                            else
                                FeatureMode.Disabled
                }
        })

    /// Opt into durable lineage. Default: off, where a
    /// lineage link the store fails to record is logged with everything
    /// needed to re-record it by hand, and dropped. When
    /// enabled (requires `Lineage = FeatureMode.Enabled` and a result
    /// store), a result save's links are staged in the lineage outbox
    /// (the outbox's write-ahead shape) and the relay retries them —
    /// at least once, deduplicated by link id — until each is recorded or
    /// becomes a durable dead letter readable from the DI-registered
    /// `ResultStore.LineageOutbox`. Independent of `withEntityOutbox`; the
    /// two relays share the `EntityOutboxRelaySubsystem` gate, so a
    /// process profile that skips that subsystem skips both.
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withDurableLineage (enabled: bool) (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.LineageDurability) (fun config -> {
            config with
                LineageDurability =
                    if enabled then
                        FeatureMode.Enabled
                    else
                        FeatureMode.Disabled
        })

    /// Opt into the deployment-readiness scorecard. Flips
    /// `ServerConfig.DeploymentReadiness` to `FeatureMode.Enabled` so
    /// `compose` mounts the Platform-Admin-gated `IDeploymentReadinessApi`
    /// read that consolidates the `IConfigValidator` / `ISmokeTest` /
    /// `ConfigDrift` / `IHealthCheck` signals into one go/no-go verdict.
    /// Pure projection over signals that already exist — no new gate, no
    /// new control-plane behaviour. A deployment that never calls this
    /// stays `FeatureMode.Disabled` and is byte-for-byte unchanged (GP 13).
    /// **Sets** one `ServerConfig` field; a later call replaces it.
    let withDeploymentReadiness (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.DeploymentReadiness) (fun config -> {
            config with
                DeploymentReadiness = FeatureMode.Enabled
        })

    /// Register the holder the boot observation of the
    /// hardening baseline is kept in, so `run` probes the composed pipeline
    /// and the verification report renders what it found. `TryAdd`, so the
    /// route and a declared policy share one holder.
    let private registerHostingBaselineRecord (app: ServerApp) : ServerApp =
        let register (services: IServiceCollection) =
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<
                HostingBaselineRecord
             >(
                services,
                HostingBaselineRecord()
            )

            services

        app |> addPlatformServices register

    /// Mount the Platform-Admin-gated deployment
    /// verification report. Flips `ServerConfig.DeploymentVerification`
    /// to `FeatureMode.Enabled` so `compose` mounts
    /// `IDeploymentVerificationApi`, the one read that composes the boot
    /// verification verdict, the grounding-envelope continuity walk, the
    /// audit-ledger walk, the certificate issuance log and the
    /// answer-verification provenance join into a single artefact with a
    /// typed verdict per section.
    ///
    /// **This mounts the route; it supplies no evidence.** Every section
    /// reads `NotComposed` until the deployment registers what it holds
    /// with `withDeploymentVerificationEvidence` — which is the honest
    /// state for a deployment that composed none of those substrates, and
    /// exactly what the report should say about it. A deployment that
    /// never calls this stays `FeatureMode.Disabled` and is
    /// byte-for-byte unchanged (GP 11 / GP 13).
    ///
    /// The `--verify-deployment` CI entry point does NOT require this
    /// call: it needs no route, so a deployment can run the report in CI
    /// without exposing it on the wire at all.
    ///
    /// Mounting the route also asks `run` to observe the
    /// hardening baseline on the composed pipeline before it serves (two
    /// probe requests through the pipeline, at boot only), so the report's
    /// hardening-baseline section has something to say. Informational: with
    /// no `withHostingBaselinePolicy` it refuses nothing.
    /// **Sets** `ServerConfig.DeploymentVerification` and **adds** the baseline-record registration (a platform contribution).
    let withDeploymentVerification (app: ServerApp) : ServerApp =
        app
        |> addOverride (nameof ServerConfig.defaults.DeploymentVerification) (fun config -> {
            config with
                DeploymentVerification = FeatureMode.Enabled
        })
        |> registerHostingBaselineRecord

    /// Register the evidence the deployment verification
    /// report composes.
    ///
    /// **The composition root is the only place that can supply this, and
    /// that is structural rather than inconvenient.** The boot verdict is
    /// a value the boot check deliberately registers nowhere, and the audit
    /// ledger, certificate issuance log and answer-verification join all
    /// live in packages DOWNSTREAM of `ToolUp.Platform.Server` — so the
    /// report cannot reach any of them by reference without inverting the
    /// dependency graph (GP 1). The root closes over what it built and
    /// hands over a thunk per section.
    ///
    /// Build the value with `DeploymentVerificationEvidence.create`,
    /// passing `None` for every source this deployment does not hold; the
    /// corresponding section then reads `NotComposed` with a reason
    /// naming what would have to be composed:
    ///
    /// ```fsharp
    /// let! bootVerdict = ServerApp.verifyComposition bootOptions app
    ///
    /// let evidence =
    ///     DeploymentVerificationEvidence.create
    ///         (Some(ServerApp.bootSealEvidence bootVerdict))
    ///         None                  // filled in from the container, below
    ///         (Some ledgerWalk)     // closes over settings + storage + head verifier
    ///         (Some issuanceRead)   // closes over the integrity-gated issuance log
    ///         None                  // no answer-verification join composed
    ///
    /// app
    /// |> ServerApp.withDeploymentVerificationEvidence evidence
    /// |> ServerApp.withDeploymentVerification
    /// |> ServerApp.run
    /// ```
    ///
    /// **The grounding-continuity member is derived here, not supplied.**
    /// It is the one section whose substrate IS in the container — the
    /// `IGroundingEnvelopeMutator` — so this registers a factory
    /// that resolves it and walks continuity at report time. Passing
    /// `Some` for that member overrides the derivation, which is what a
    /// test wants and a composition root does not. A deployment that
    /// composed no seal resolves nothing and the section reads
    /// `NotComposed`, with no action required of the root.
    ///
    /// **The remoting-decoder member is derived too, from the
    /// records this process actually served.** `Api.make` records every
    /// mount, so a root that supplies no facet gets the served set
    /// classified against the registry under `CompositionProfile.Standard`
    /// — coverage as a ratio, with the platform's own records declaring
    /// corpus coverage. A root under the verified profile supplies its
    /// own (`DeploymentVerificationEvidence.withRemotingDecoders`), as it
    /// must: that profile's refusal is the root's act, and the report
    /// should carry the facet the refusal was judged on.
    /// **Adds** a registration (a platform contribution, kept by a later `withExtensions`).
    let withDeploymentVerificationEvidence (evidence: IDeploymentVerificationEvidence) (app: ServerApp) : ServerApp =
        let register (services: IServiceCollection) =
            services.AddSingleton<IDeploymentVerificationEvidence>(
                Func<IServiceProvider, IDeploymentVerificationEvidence>(fun sp ->
                    let evidence =
                        match DeploymentVerificationEvidence.remotingDecodersOf evidence with
                        | Some _ -> evidence
                        | None ->
                            RemotingDecoderFacet.inspectServedPlatform CompositionProfile.Standard
                            |> RemotingDecoderFacet.toIntegrity
                            |> Some
                            |> fun derived -> DeploymentVerificationEvidence.withRemotingDecoders derived evidence

                    match evidence.GroundingContinuity with
                    | Some _ -> evidence
                    | None ->
                        let derived =
                            match sp.GetService(typeof<IGroundingEnvelopeMutator>) with
                            | :? IGroundingEnvelopeMutator as mutator ->
                                let declarations = mutator.Current.Declarations |> List.length

                                match mutator.Continuity() with
                                | GroundingContinuityVerdict.Continuous(steps, digest) ->
                                    Some(GroundingContinuous(mutator.Seal, declarations, steps, digest))
                                | GroundingContinuityVerdict.Diverged _ as diverged ->
                                    Some(
                                        GroundingDiverged(
                                            mutator.Seal,
                                            declarations,
                                            GroundingContinuityVerdict.describe diverged
                                        )
                                    )
                            | _ -> None

                        DeploymentVerificationEvidence.withGroundingContinuity derived evidence)
            )

        app |> addPlatformServices register

    /// Declare the hardening-baseline floor this deployment is
    /// judged against.
    ///
    /// `run` observes the baseline on the composed pipeline after `compose`
    /// returns and before it serves — a probe through the pipeline for the
    /// header, CORS and forwarded-scheme controls, the container for the
    /// rest — and judges it against `policy`. Under
    /// `CompositionProfile.Verified`, a control the floor names that was
    /// observed off refuses the start with
    /// `CompositionProfileRefusal.HostingBaselineBelowFloor`; under
    /// `Standard` the floor only marks the report's rows (GP 11). The config
    /// preflight runs inside `compose`, so its refusals win first.
    ///
    /// ```fsharp
    /// app
    /// |> ServerApp.withHostingBaselinePolicy (
    ///     HostingBaselinePolicy.verified [ HostingControl.StrictTransportSecurity; HostingControl.ContentSecurityPolicy ]
    /// )
    /// |> ServerApp.run
    /// ```
    /// **Adds** a registration (a platform contribution, kept by a later `withExtensions`); the last policy added wins on resolve.
    let withHostingBaselinePolicy (policy: HostingBaselinePolicy) (app: ServerApp) : ServerApp =
        let register (services: IServiceCollection) =
            services.AddSingleton<HostingBaselinePolicy>(policy) |> ignore
            services

        app |> addPlatformServices register |> registerHostingBaselineRecord

    /// Map a boot verification outcome onto the report's
    /// tier-neutral `BootSealIntegrity`.
    ///
    /// **Takes the `Result` whole, and both arms carry a verdict.**
    /// `Error` means the policy refused the start, not that the check
    /// produced nothing — a report that dropped the refused arm would
    /// omit its single most important section precisely when it matters
    /// most. `RefusedStart` rides through, so the section can say whether
    /// the deployment stopped or is serving under log-and-serve.
    let bootSealEvidence (outcome: Result<BootVerificationResult, BootVerificationResult>) : BootSealIntegrity =
        let result =
            match outcome with
            | Ok r -> r
            | Error r -> r

        let profile = CompositionProfile.label result.Profile
        let policy = BootVerificationPolicy.label result.Policy

        match result.Verdict with
        | BootVerificationVerdict.Verified ->
            BootSealVerified(profile, policy, BootVerificationVerdict.describe result.Verdict, result.Level)
        | BootVerificationVerdict.VerifiedUnrecorded _ ->
            // Affirmative, and carried as its own case. See
            // `BootSealVerifiedUnrecorded`: rendering it as a plain
            // verification here would restate one tier up the blind spot
            // the verdict was split to surface.
            BootSealVerifiedUnrecorded(
                profile,
                policy,
                BootVerificationVerdict.describe result.Verdict,
                BootVerificationVerdict.findings result.Verdict,
                result.Level
            )
        | BootVerificationVerdict.Unsealed reason -> BootSealUnsealed(profile, policy, reason)
        | BootVerificationVerdict.VerificationFailed _
        | BootVerificationVerdict.Drifted _
        // A retired deployment is a REJECTION in this
        // report's vocabulary, not a second affirmative case: the verdict
        // already refused the start under every policy, and the section's
        // job here is to carry that refusal and its reason. The verdict's
        // own `describe` / `findings` name the retirement, so nothing is
        // lost by not giving it a fourth tier-neutral case.
        | BootVerificationVerdict.Retired _
        // Below the declared verification-level floor is a
        // rejection too; its finding names the level and the floor.
        | BootVerificationVerdict.BelowVerificationFloor _ ->
            BootSealRejected(
                profile,
                policy,
                BootVerificationVerdict.describe result.Verdict,
                BootVerificationVerdict.findings result.Verdict,
                result.RefusedStart
            )

    /// Compose the data-object orphan-blob sweep. Registers the
    /// policy as a DI singleton and, when it can actually reclaim
    /// something, schedules the `platform.data-object-orphan-sweep` job on
    /// the composed `IJobScheduler` for each scope in `policy.Scopes`.
    ///
    /// **Why an orphan sweep exists at all.** `IDataObjectStore.Save`
    /// writes the content blob first and the metadata blob second — it
    /// must, because the metadata names a hash that has to already exist.
    /// A process killed between the two writes leaves
    /// `objects/_content/{hash}.data` with nothing referencing it, and
    /// nothing ever reclaims it: the in-band orphan GC only runs on
    /// `Delete` / `Evict` / `Erase`, and the object whose save died was
    /// never created. Storage cost accrues, and — because subject erasure
    /// walks *metadata* — that content is invisible to an erasure pass.
    ///
    /// **`policy.Scopes` is explicit, and deliberately so.**
    /// `IBlobStorage` has no cross-container enumeration and the SDK does
    /// not enumerate tenants (see `ScheduledJobDeclaration.Scopes`), so
    /// the sweep cannot discover the containers it should visit. Pass the
    /// deployment's own scope list — typically `ITeamStore` results plus
    /// any `_platform` container in use. An empty list schedules nothing,
    /// which is honest: silently defaulting to `_platform` would look
    /// composed while sweeping a container that holds no data objects.
    ///
    /// **`DataObjectOrphanSweepPolicy.disabled` registers nothing but the
    /// acknowledgement.** An inert policy short-circuits before any hosted
    /// service or scheduler entry is created, so a deployment that never
    /// calls this — or calls it with `disabled` — is byte-for-byte its
    /// pre-7c self (GP 11 / GP 13). The registration still silences the
    /// `data-object-orphan-sweep` preflight warning, which is exactly what
    /// composing `disabled` means.
    ///
    /// Registration is deferred to `IHostedService.StartAsync` via
    /// `DeferredScheduledJobDeclaration`: the handler resolves
    /// `IBlobStorage` / `IAuditLog` / `ILogger` from the built provider on
    /// every run, so nothing is captured at compose time and the handler
    /// stays stateless between invocations (GP 12 rule 4).
    /// **Adds** a registration (a platform contribution, kept by a later `withExtensions`).
    let withDataObjectOrphanSweep
        (policy: DataObjectOrphanSweep.DataObjectOrphanSweepPolicy)
        (app: ServerApp)
        : ServerApp =
        let withPolicy =
            app
            |> addPlatformServices (fun s -> s.AddSingleton<DataObjectOrphanSweep.DataObjectOrphanSweepPolicy>(policy))

        if DataObjectOrphanSweep.DataObjectOrphanSweepPolicy.isInert policy then
            withPolicy
        else
            // A hosted contribution, once at start: the sweep runs as a
            // scheduler job, placed by the scheduler's own unit. It runs
            // under each listed tenant scope, so it is declared protected:
            // the job API stops it for a platform administrator only.
            withPolicy
            |> addPlatformServices (JobApiHandler.declareProtected DataObjectOrphanSweep.SweepHandlerName)
            |> addContribution (
                Contribution.hosted
                    EgressPolicy.platformComponent
                    (Hosting.deferredJobs "data-object-orphan-sweep" [
                        DeferredScheduledJobDeclaration.create (fun provider ->
                            ScheduledJobDeclaration.create
                                DataObjectOrphanSweep.SweepHandlerName
                                (DataObjectOrphanSweep.DataObjectOrphanSweepJobHandler(provider, policy) :> IJobHandler)
                                (Trigger.CronTrigger policy.Schedule)
                            |> ScheduledJobDeclaration.withScopes policy.Scopes)
                    ])
            )

    /// Fan a `ServerModule`'s contributions into the app's accumulating lists.
    /// Honours `app.Config.ModuleFilter` — modules whose name doesn't match
    /// are skipped silently, so `withConfig` should run before `addModules`
    /// (the documented pipeline order).
    /// Append a module-load outcome to the startup-observability
    /// accumulator (emitted through `Logger` at `run`).
    let private recordOutcome (moduleId: string) (outcome: ModuleLoadOutcome) (app: ServerApp) : ServerApp = {
        app with
            ModuleLoadOutcomes = app.ModuleLoadOutcomes @ [ moduleId, outcome ]
    }

    /// Register the route-effect refusal observer a module
    /// with declared routes needs, unless the composition registered its
    /// own: the boot refusal row through the composition's
    /// `IAuditLog`, under the standard profile's label. A verified
    /// composition registers a `RouteEffectObserver` over
    /// `VerifiedCompositionProfile.auditingObserver` so the row names its
    /// profile. The refusal itself stands either way. A module declaring no
    /// route effect registers nothing.
    let private withRouteEffectObserver (m: ServerModule) (app: ServerApp) : ServerApp =
        if m.RouteEffects |> List.exists (snd >> RouteEffectDeclaration.isDeclared) then
            let register (services: IServiceCollection) =
                Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<RouteEffectObserver>(
                    services,
                    fun provider ->
                        match provider.GetService(typeof<IAuditLog>) with
                        | :? IAuditLog as auditLog ->
                            RouteEffectObserver(
                                VerifiedCompositionProfile.auditingObserver
                                    auditLog
                                    EgressEnforcement.Scope
                                    CompositionProfile.Standard
                            )
                        | _ -> RouteEffectObserver ignore
                )

                services

            app |> addPlatformServices register
        else
            app

    /// Register the module's declared routes as verification
    /// report evidence (`DeclaredRouteEffects`, one registration per module),
    /// so the trust-boundaries section can name them and the report can
    /// narrow its decision-point statement to the routes that are not. A
    /// module declaring no route effect registers nothing.
    let private withDeclaredRouteEffects (owner: ComponentId) (m: ServerModule) (app: ServerApp) : ServerApp =
        let routes =
            m.RouteEffects
            |> List.filter (snd >> RouteEffectDeclaration.isDeclared)
            |> List.map (fun ((httpMethod, path), declaration) ->
                let methodKey, pathKey = RouteEffectContainment.routeKey httpMethod path

                {
                    RouteOwner = owner
                    RouteKey = methodKey + " " + pathKey
                    RouteEnvelope =
                        declaration.EffectEnvelope
                        |> Option.map VerifiedCompositionProfile.renderCapability
                    RouteEgress =
                        RouteEffectDeclaration.effectiveEgress declaration
                        |> Option.map EgressGrant.render
                })

        if List.isEmpty routes then
            app
        else
            let register (services: IServiceCollection) =
                services.AddSingleton<DeclaredRouteEffects>(DeclaredRouteEffects routes)
                |> ignore

                services

            app |> addPlatformServices register

    /// **Adds** the module's contributions to every accumulating list.
    let addModule (m: ServerModule) (app: ServerApp) : ServerApp =
        if not (ModuleFilter.matches app.Config.ModuleFilter m.Name) then
            // A name-filtered module is dropped, but the drop is
            // now observable: record the active filter so "why didn't my
            // module load?" is answerable from the startup log.
            let activeFilter = app.Config.ModuleFilter |> Option.defaultValue "(none)"
            recordOutcome m.Name (ModuleFiltered activeFilter) app
        else
            // Opt-in module-binding gate, the second check after
            // the name filter. The common case (no verifier configured AND
            // no stamp present) is a single cheap match arm → byte-identical
            // to the pre-165 pipeline (GP 13). A present stamp fails closed
            // even when no verifier is configured: a stamped module is
            // self-protecting on any deployment lacking the matching anchor.
            let bindingOutcome =
                match app.ModuleBindingVerifier, m.BindingStamp with
                | None, None -> Allowed
                | Some verifier, stamp -> verifier.Verify(m.Name, stamp)
                | None, Some _ ->
                    Rejected
                        "module presents a binding stamp but this deployment has no module-binding verifier configured"

            let bindingRejected =
                match bindingOutcome with
                | Rejected _ -> true
                | Allowed -> false

            // Drop a module that failed the binding gate. The drop
            // records its neutral reason for the startup log.
            if bindingRejected then
                let reason =
                    match bindingOutcome with
                    | Rejected r -> r
                    | Allowed -> "" // unreachable — bindingRejected implies Rejected

                recordOutcome m.Name (ModuleBindingRejected reason) app
            else

                // Registered vs. unbound-allowed. A configured
                // verifier admitting an unstamped module is the distinct
                // "unbound-allowed" outcome; everything else loading is a
                // plain "registered".
                let loadOutcome =
                    match app.ModuleBindingVerifier, m.BindingStamp with
                    | Some _, None -> ModuleUnboundAllowed
                    | _ -> ModuleRegistered

                let moduleConfigs =
                    match m.ConfigSchema with
                    | None -> app.ModuleConfigs
                    | Some schema ->
                        app.ModuleConfigs
                        @ [
                            {
                                ModuleKey = m.Name
                                DisplayName = m.Name
                                Schema = schema
                            }
                        ]

                let queryRegistrations = m.QueryHandlers |> List.map (fun h -> m.Name, h)
                let dataTypeRegistrations = m.DataTypes |> List.map (fun dt -> m.Name, dt)

                // Fan the module's grounding metric / subject
                // declarations into app-level registration lists, each
                // tagged with the declaring module so the registry can
                // answer `MetricsByModule` and the duplicate-id diagnostic
                // can name the producer. A module declaring neither
                // contributes empty lists (byte-identical, GP 13).
                let metricRegistryRegistrations: Grounding.MetricRegistration list =
                    m.Metrics
                    |> List.map (fun d -> {
                        Grounding.MetricRegistration.Module = m.Name
                        Definition = d
                    })

                let subjectRegistryRegistrations: Grounding.SubjectRegistration list =
                    m.Subjects
                    |> List.map (fun d -> {
                        Grounding.SubjectRegistration.Module = m.Name
                        Definition = d
                    })

                let subjectDescriptionRegistrations: Grounding.SubjectDescriptionRegistration list =
                    m.SubjectDescriptions
                    |> List.map (fun d -> {
                        Grounding.SubjectDescriptionRegistration.Module = m.Name
                        Description = d
                    })

                // The module's fact-table declarations, tagged
                // with the declaring module the same way. Empty for a
                // module that declares none (byte-identical, GP 13).
                let factTableRegistrations: Grounding.FactTableRegistration list =
                    m.FactTables
                    |> List.map (fun d -> {
                        Grounding.FactTableRegistration.Module = m.Name
                        Definition = d
                    })

                let factTableDescriptionRegistrations: Grounding.FactTableDescriptionRegistration list =
                    m.FactTableDescriptions
                    |> List.map (fun d -> {
                        Grounding.FactTableDescriptionRegistration.Module = m.Name
                        Description = d
                    })

                let datasetModelRegistrations: Grounding.DatasetModelRegistration list =
                    m.DatasetModel
                    |> Option.map (fun model -> {
                        Grounding.DatasetModelRegistration.Module = m.Name
                        Grounding.DatasetModelRegistration.Model = model
                    })
                    |> Option.toList

                let viewRegistrations: Grounding.FactViewRegistration list =
                    m.Views
                    |> List.map (fun v -> {
                        Grounding.FactViewRegistration.Module = m.Name
                        View = v
                    })

                // Permit the `component_id` correlation
                // dimension on every module metric's tag allowlist so
                // per-component telemetry can be keyed by the stable
                // ComponentId across a display-name rename. Additive: the
                // allowlist merely *accepts* the id when an emission carries
                // it (via `Metrics.ComponentCorrelation.withComponentId`);
                // rendered output stays byte-identical until then (GP 11),
                // and no id dimension is allocated on the hot path when
                // unused (GP 13).
                let metricRegistrations: Metrics.MetricRegistration list =
                    m.MetricDefinitions
                    |> List.map (fun d -> {
                        Module = Some m.Name
                        Definition = Metrics.ComponentCorrelation.permitComponentIdDimension d
                    })

                // Fan a module's surface-requirement
                // declarations into the app-level accumulators. A module
                // with no `RoutePrefixes` contributes nothing to the
                // `ModulePrefixes` registry (its `DefaultSurfaceRequirement`
                // value is moot without a prefix to apply it to), so
                // pre-B.3 modules — which declare neither field — stay
                // byte-identical: `app.ModuleSurfaceDefaults` and
                // `app.RouteSurfaceOverrides` accumulate empty contributions.
                let surfaceDefaultsForModule =
                    m.RoutePrefixes |> List.map (fun prefix -> prefix, m.DefaultSurfaceRequirement)

                // Resolve the module's stable ComponentId
                // (explicit when declared, else name-derived) and
                // accumulate it for the compose-time uniqueness check in
                // `run`. A module that declares nothing resolves to
                // `ComponentId.ofModule Name`, byte-for-byte the pre-279
                // identity (GP 11).
                let resolvedComponentId =
                    m.ComponentId |> Option.defaultValue (ComponentId.ofModule m.Name)

                // Apply the module's declared resource envelope
                // at the two seams whose owning component is only knowable
                // HERE: its job declarations gain a concurrency gate, and
                // its route prefixes gain a per-component requests-per-minute
                // `RouteLimit` the rate-limit middleware already enforces.
                // Both return their input UNCHANGED (same reference / empty
                // list) when the component declares no envelope, so a
                // deployment with `ResourceEnvelopes = Map.empty` — the
                // default — composes byte-for-byte its pre-437 self
                // (GP 11 / GP 13). The job gate reads the envelopes from
                // `app.Config` here, so declare them on the `ServerConfig`
                // before adding modules (the canonical `withConfig` |>
                // `addModules` order); the route limits are computed in the
                // module's override, against the configuration `run` folds.
                let gatedJobHandlers =
                    ResourceEnvelopeEnforcement.gateDeclarations
                        None
                        app.Logger
                        app.Config.ResourceEnvelopes
                        resolvedComponentId
                        m.JobHandlers

                // The module's route handlers and AI tools run
                // under the seam-aware service provider, keyed by the id
                // resolved above. Built here, once per module, because this
                // is the one place the code and its owner are known
                // together; each wrapper is a passthrough until a
                // composition registers an enforcing `SeamConfinement`.
                //
                // Inside that, each route the module declared
                // an effect for runs under its declaration. A module that
                // declared none gets its handler list back unchanged.
                let confinedHandlers =
                    m.Handlers
                    |> RouteEffectContainment.containHandlers resolvedComponentId m.RouteEffects
                    |> SeamAwareServiceProvider.confineHandlers resolvedComponentId

                let confinedTools =
                    SeamAwareServiceProvider.confineTools resolvedComponentId m.AITools

                // The module's writes to `ServerConfig`, as one
                // override folded onto the consumer's `Config` by `run`, so a
                // `withConfig` after `addModule` keeps them.
                let moduleConfigOverride: ConfigOverride = {
                    Field = "module:" + m.Name
                    Apply =
                        fun config -> {
                            config with
                                Observability = {
                                    config.Observability with
                                        SlowRequestThresholdOverrides =
                                            m.SlowRequestThresholdOverrides
                                            |> Map.fold
                                                (fun acc k v -> Map.add k v acc)
                                                config.Observability.SlowRequestThresholdOverrides
                                }
                                // Fan the module's declared
                                // config-schema migration steps onto the
                                // app-level set the compose-time registry
                                // is built from. A module declaring none
                                // contributes the empty list, so a
                                // pre-10b module composes byte-identically
                                // (GP 11).
                                ConfigMigrations = config.ConfigMigrations @ m.ConfigMigrations
                                NotificationCategories = config.NotificationCategories @ m.NotificationCategories
                                // Append-only; the empty list
                                // when no envelope declares a request rate.
                                RateLimits =
                                    config.RateLimits
                                    @ ResourceEnvelopeEnforcement.routeLimitsFor
                                        config.RateLimits
                                        config.ResourceEnvelopes
                                        resolvedComponentId
                                        m.RoutePrefixes
                        }
                }

                {
                    app with
                        Handlers = app.Handlers @ confinedHandlers
                        DataTypes = app.DataTypes @ m.DataTypes
                        VectorisationHandlers = app.VectorisationHandlers @ m.VectorisationHandlers
                        ModuleNames = app.ModuleNames @ [ m.Name ]
                        ModuleConfigs = moduleConfigs
                        QueryHandlerRegistrations = app.QueryHandlerRegistrations @ queryRegistrations
                        DataTypeRegistrations = app.DataTypeRegistrations @ dataTypeRegistrations
                        AITools = app.AITools @ confinedTools
                        MetricRegistrations = app.MetricRegistrations @ metricRegistrations
                        RegisteredMetrics = app.RegisteredMetrics @ metricRegistryRegistrations
                        RegisteredSubjects = app.RegisteredSubjects @ subjectRegistryRegistrations
                        RegisteredSubjectDescriptions =
                            app.RegisteredSubjectDescriptions @ subjectDescriptionRegistrations
                        RegisteredFactTables = app.RegisteredFactTables @ factTableRegistrations
                        RegisteredFactTableDescriptions =
                            app.RegisteredFactTableDescriptions @ factTableDescriptionRegistrations
                        RegisteredDatasetModels = app.RegisteredDatasetModels @ datasetModelRegistrations
                        RegisteredViews = app.RegisteredViews @ viewRegistrations
                        ModuleSurfaceDefaults = app.ModuleSurfaceDefaults @ surfaceDefaultsForModule
                        RouteSurfaceOverrides = app.RouteSurfaceOverrides @ m.RouteSurfaceRequirements
                        // The same declarations, keyed by
                        // module id, so route hardening can attribute a
                        // path to the module a profile has an opinion
                        // about. A module declaring no `RoutePrefixes`
                        // contributes nothing and is unreachable by
                        // hardening — stated on `EnforcedModuleVisibility`
                        // rather than silently discovered.
                        ModuleRoutePrefixes =
                            app.ModuleRoutePrefixes
                            @ (m.RoutePrefixes |> List.map (fun prefix -> m.Name, prefix))
                        // Fan module-level job declarations
                        // onto the app's accumulator. Modules pre-9b.B
                        // declare no `JobHandlers`, so their contribution
                        // is the empty list and behaviour stays byte-
                        // identical.
                        // Gated where a budget is declared,
                        // the same reference otherwise.
                        ScheduledJobs = app.ScheduledJobs @ gatedJobHandlers
                        // Record the load outcome (registered /
                        // unbound-allowed) for the startup log.
                        ModuleLoadOutcomes = app.ModuleLoadOutcomes @ [ m.Name, loadOutcome ]
                        // Accumulate the resolved stable id for
                        // the compose-time uniqueness check in `run`.
                        ModuleComponentIds = app.ModuleComponentIds @ [ m.Name, resolvedComponentId ]
                        // The module's declared grant policy,
                        // keyed by the SAME `m.Name` this fold appends to
                        // `ModuleNames` and that `withGuardedApi` handed
                        // the dispatch gate. One naming axis, so a policy
                        // cannot drift away from its module.
                        ModuleGrantPolicies = app.ModuleGrantPolicies @ [ m.Name, m.GrantPolicy ]
                        // The module's declared AI exposure,
                        // on the same naming axis, and only when it
                        // DECLARED one: an undeclared module contributes
                        // nothing, because absence already means
                        // `NotQueryable` everywhere the registry is read.
                        ModuleAIExposures =
                            match m.AIExposure with
                            | Some exposure -> app.ModuleAIExposures @ [ m.Name, exposure ]
                            | None -> app.ModuleAIExposures
                        // On the same naming axis.
                        ModuleClassifications =
                            match m.Classifications with
                            | [] -> app.ModuleClassifications
                            | declared -> app.ModuleClassifications @ [ m.Name, declared ]
                        ModuleClassifiedRoutes =
                            if List.isEmpty m.Handlers && m.ClassifiedRoutes = ClassifiedRoutes.empty then
                                app.ModuleClassifiedRoutes
                            else
                                app.ModuleClassifiedRoutes
                                @ [
                                    {
                                        Module = m.Name
                                        Routes = m.ClassifiedRoutes
                                        UnreadHandlers = max 0 (m.Handlers.Length - m.ClassifiedRoutes.Apis.Length)
                                    }
                                ]
                        Overrides = app.Overrides @ [ moduleConfigOverride ]
                }
                |> withRouteEffectObserver m
                |> withDeclaredRouteEffects resolvedComponentId m
                // The module's delivery-completed hooks.
                |> fun composed ->
                    m.DeliveryCompletedHooks
                    |> List.fold (fun a hook -> withDeliveryCompleted (hook.Name, hook.Callback) a) composed

    /// **Adds** each module in order, as `addModule` does.
    let addModules (modules: ServerModule list) (app: ServerApp) : ServerApp =
        modules |> List.fold (fun a m -> addModule m a) app

    /// Project the live composition registry into a read-only,
    /// machine-readable `CompositionManifest`: every registered module,
    /// companion slot, datatype, and tool by its stable
    /// `ComponentId`, plus the config knobs that shaped composition.
    ///
    /// Derived entirely from the accumulators `addModule` and the `with*`
    /// builders populate on this record — the same live registry the
    /// config-drift detector snapshots — never a separately-declared list,
    /// so the manifest cannot drift from what was actually composed.
    ///
    /// Pure + on demand: a deployment that never calls this builds no
    /// manifest and pays nothing (GP 13); an app that adds the call is
    /// byte-for-byte unchanged until it does (GP 11). Companion slots are
    /// enumerated from the substrate the consumer explicitly composed onto
    /// the record — single-impl optionals contribute one slot entry when
    /// populated; multi-impl lists contribute one entry per impl, keyed by
    /// the impl's own sub-id (sink `Name` / `Kind`), never its position.
    let compositionManifest (app: ServerApp) : CompositionManifest =
        let app = resolve app
        let modules = app.ModuleComponentIds |> List.map CompositionManifest.moduleEntry

        let dataTypes =
            app.DataTypeRegistrations
            |> List.map (fun (_, dt) -> CompositionManifest.dataTypeEntry dt.Id)
            |> List.distinct

        let tools =
            app.AITools
            |> List.map (fun (def, _) -> CompositionManifest.toolEntry def.Name)
            |> List.distinct

        let companionSlots = [
            match app.Auth with
            | Some _ -> CompositionManifest.companionSlotEntry "IAuthProvider"
            | None -> ()
            match app.Storage with
            | Some _ -> CompositionManifest.companionSlotEntry "IBlobStorage"
            | None -> ()
            match app.Notifications with
            | Some _ -> CompositionManifest.companionSlotEntry "INotificationChannel"
            | None -> ()
            match app.ProviderProfile with
            | Some _ -> CompositionManifest.companionSlotEntry "IProviderProfile"
            | None -> ()
            match app.UserDirectory with
            | Some _ -> CompositionManifest.companionSlotEntry "IUserDirectory"
            | None -> ()

            for sink in app.AuditSinks do
                CompositionManifest.companionImplEntry "IAuditSink" sink.Name
            for sink in app.TransactionalSinks do
                CompositionManifest.companionImplEntry
                    "INotificationSink"
                    (NotificationKind.SinkKind.toWireString sink.Kind)
            for check in app.HealthChecks do
                CompositionManifest.companionImplEntry "IHealthCheck" check.Name
            for validator in composedValidators app do
                CompositionManifest.companionImplEntry "IConfigValidator" validator.Name
            for smoke in app.SmokeTests do
                CompositionManifest.companionImplEntry "ISmokeTest" smoke.Name
        ]

        // The `ServerConfig` switches that change *what* gets composed.
        // String-rendered DU case names — a stable, human-readable summary
        // for drift detection / dashboards without duplicating the config.
        let configKnobs = [
            CompositionManifest.knob "ProcessProfile" (string app.Config.MultiInstance.ProcessProfile)
            CompositionManifest.featureKnob "ConfigDriftDetection" app.Config.ConfigDriftDetection
            // The two payload-capable unions render their case
            // name only (`CompositionManifest.caseKnob`), never their `%A`.
            CompositionManifest.caseKnob "JobScheduler" app.Config.JobScheduler
            CompositionManifest.featureKnob "EntityStore" app.Config.Stores.EntityStore
            CompositionManifest.featureKnob "UsageMetering" app.Config.UsageMetering
            CompositionManifest.featureKnob "MetricsEndpoint" app.Config.Observability.MetricsEndpoint
            CompositionManifest.featureKnob "RateLimiter" app.Config.RateLimiter
            CompositionManifest.featureKnob "SmokeTest" app.Config.SmokeTest
            CompositionManifest.caseKnob "DataSubjectRequests" app.Config.DataSubjectRequests
            CompositionManifest.featureKnob "PeerSubstrate" app.Config.MultiInstance.PeerSubstrate
            // The resolved grounding fact-store kind.
            CompositionManifest.featureKnob "FactStore" app.Config.Stores.FactStore
        ]

        // Registered grounding metrics / subjects, keyed by
        // `ComponentId.forMetric` / `forSubject`, deduplicated. Empty when no
        // module declared any (grounding-free composition unchanged).
        let metricEntries =
            app.RegisteredMetrics
            |> List.map (fun r -> CompositionManifest.metricEntry r.Definition.Id)
            |> List.distinct

        let subjectEntries =
            app.RegisteredSubjects
            |> List.map (fun r -> CompositionManifest.subjectEntry r.Definition.Id)
            |> List.distinct

        // Composition-declared disclosure purposes beside the
        // grounding entries, plus the per-surface allowed sets as
        // `DisclosurePurposes.<Surface>` knobs — the whole purpose regime
        // is readable from the manifest before any data flows. Empty when
        // no taxonomy is declared (purpose-free composition unchanged).
        let purposeEntries =
            app.RegisteredPurposes
            |> List.map CompositionManifest.purposeEntry
            |> List.distinct

        let purposeKnobs =
            app.RegisteredPurposes
            |> List.collect (fun p -> p.AllowedSurfaces |> List.map (fun s -> s, p.PurposeId))
            |> List.groupBy fst
            |> List.sortBy fst
            |> List.map (fun (surfaceName, pairs) ->
                CompositionManifest.knob
                    (sprintf "DisclosurePurposes.%s" surfaceName)
                    (pairs |> List.map snd |> List.distinct |> String.concat ", "))

        // The team output-visibility declaration, as
        // `TeamOutputVisibility.<Default|Allowed>` knobs; none when it is not
        // composed.
        let teamOutputVisibilityKnobs =
            app.TeamOutputVisibility
            |> Option.map CompositionManifest.teamOutputVisibilityKnobs
            |> Option.defaultValue []

        CompositionManifest.build
            modules
            companionSlots
            dataTypes
            tools
            (configKnobs @ purposeKnobs @ teamOutputVisibilityKnobs)
        |> CompositionManifest.withGrounding metricEntries subjectEntries
        |> CompositionManifest.withPurposes purposeEntries
        // The canonical-method selector each metric declared.
        // The one grounding declaration that changes what an already
        // enumerated metric MEANS, and the one the manifest was silent
        // about: `metricEntry` records the id and nothing else, so two
        // boots either side of a canonical flip compared equal. Derived by
        // `CompositionManifest.canonicalMethodsOf` — the single derivation
        // the grounding envelope reads back out of the manifest rather
        // than computing a second time.
        |> CompositionManifest.withCanonicalMethods (CompositionManifest.canonicalMethodsOf app.RegisteredMetrics)
        // Which composed tools are live-interface tools, from
        // the same definitions `tools` above names, through the predicate
        // the tool-aware RAG framing uses. Not sealed.
        |> CompositionManifest.withLiveInterfaceTools (
            CompositionManifest.liveInterfaceToolsOf (app.AITools |> List.map fst)
        )
        // The ordered contribution plan `run` applies, projected to data so
        // the boot seal covers what each contributor registers and in what
        // order.
        |> CompositionManifest.withPlan (CompositionManifest.planOf (contributionPlan app))
        // The configuration the deployment states, one entry per key the
        // registry marks seal-relevant, read through the resolution seam the
        // readers use. The knobs above are what the code composed; this is
        // what the operator set.
        |> CompositionManifest.withConfigKeys (
            ConfigKeys.ConfigKeySeal.project ConfigResolution.tryValue ConfigKeys.keys
            |> List.map (fun (key, rendering) -> CompositionManifest.knob key rendering)
        )
        // The HTTP pipeline's mounted stages, in order: a stage whose `When`
        // changes moves the seal. A silo that mounts no HTTP pipeline records
        // none.
        |> CompositionManifest.withPipeline (
            if ProcessProfileGate.shouldRegisterHttpPipeline app.Config then
                ConfigurePipeline.mounted app.Config |> List.map _.Name
            else
                []
        )

    /// Run the boot verification preflight over the composition
    /// THIS app derived, and decide whether it may serve.
    ///
    /// The one line a composition root adds between building its app and
    /// running it. `Ok` means serve; `Error` means the profile's policy
    /// refused the start, and carries the verdict so the operator can read
    /// why. Both arms have already recorded the verdict through the audit
    /// seam.
    ///
    /// Deliberately a function rather than a field on `ServerApp` or a knob
    /// on `ServerConfig`: either would retype a record every consumer builds,
    /// for a feature no existing consumer configures. An app that never calls
    /// this derives no manifest, runs no verification, and behaves exactly as
    /// it did before this surface existed (GP 11 / GP 13).
    let verifyComposition
        (options: BootVerificationOptions)
        (app: ServerApp)
        : Async<Result<BootVerificationResult, BootVerificationResult>> =
        BootVerificationPreflight.run options (compositionManifest app)

    /// The composition facts the fact-table preflight
    /// (`FactTablePreflight`) checks: every declared table, the metric and
    /// subject registrations its columns and level resolve against, the
    /// composition's bindings, and the descriptions, dataset models and views
    /// declared over the tables. Pure and on demand.
    let factTableComposition (app: ServerApp) : FactTableComposition = {
        Tables = app.RegisteredFactTables
        Metrics = app.RegisteredMetrics
        Subjects = app.RegisteredSubjects
        Bindings = app.FactTableBindings
        Descriptions = app.RegisteredFactTableDescriptions
        DatasetModels = app.RegisteredDatasetModels
        Views = app.RegisteredViews
    }

    /// The `IMetricRegistry` `run` registers: the declared metrics and
    /// subjects and the subject descriptions (`IDescribesSubjects`). `None`
    /// when no module declares or describes anything, so nothing is
    /// registered (GP 13). Raises at compose on a metric or subject id two
    /// modules declare, and on a description naming a subject or level no
    /// module declares, naming the module, the subject and the level.
    let metricRegistry (app: ServerApp) : Grounding.IMetricRegistry option =
        if
            List.isEmpty app.RegisteredMetrics
            && List.isEmpty app.RegisteredSubjects
            && List.isEmpty app.RegisteredSubjectDescriptions
        then
            None
        else
            Some(
                Grounding.MetricRegistry.buildDescribed
                    app.RegisteredMetrics
                    app.RegisteredSubjects
                    app.RegisteredSubjectDescriptions
            )

    /// The `IFactTableRegistry` `run` registers: the declared tables, their
    /// bindings and their descriptions (`IDescribesFactTables`) — what every
    /// browse read and fact tool resolves. `None` when no module declares or
    /// describes a table, so nothing is registered (GP 13). Raises at
    /// compose on a description naming a table or column no module declares,
    /// naming the module, the table and the column.
    let factTableRegistry (app: ServerApp) : Grounding.IFactTableRegistry option =
        if
            List.isEmpty app.RegisteredFactTables
            && List.isEmpty app.RegisteredFactTableDescriptions
        then
            None
        else
            Some(
                Grounding.FactTableRegistry.buildDescribed
                    app.RegisteredFactTables
                    app.FactTableBindings
                    app.RegisteredFactTableDescriptions
            )

    /// Project the live registry into the reference edges the
    /// composition rules read but the `CompositionManifest` cannot carry.
    ///
    /// The manifest is keyed by `ComponentId`, and that keying *collapses*
    /// exactly what the module-graph rules are about: two modules
    /// registering a data type under one `TypeName` resolve to one
    /// `ComponentId` and one manifest entry (the projector above even
    /// `List.distinct`s them), so the collision is invisible where it
    /// matters most. These are the pre-collapse registration edges,
    /// attributed to their declaring module wherever the accumulator
    /// carries the attribution.
    ///
    /// Pure and on demand, like the manifest — a deployment that never
    /// composes the validator builds none of this (GP 13).
    let compositionReferences (app: ServerApp) : CompositionReferences = {
        ToolSources =
            app.AITools
            |> List.map (fun (definition, _) -> definition.Name, definition.SourceModule)
        PinnedVocabularyPacks = app.Config.PinnedVocabularyPacks
        DataSchemas = app.Config.DeclaredDataSchemas
        ModuleGraph = {
            QueryHandlerKeys =
                app.QueryHandlerRegistrations
                |> List.map (fun (moduleName, handler) -> {
                    DeclaringModule = moduleName
                    RegisteredKey = handler.QueryKey
                })
            DataTypeNames =
                app.DataTypeRegistrations
                |> List.map (fun (moduleName, dataType) -> {
                    DeclaringModule = moduleName
                    RegisteredKey = dataType.Id
                })
            // The one enumerable data-type need a server registration
            // declares by NAME: a vectorisation handler names the
            // `DataType.Id` whose processed payloads it indexes, and
            // never fires unless that type is registered. `NeedingModule`
            // is empty because the accumulator is flat — `addModule` fans
            // each module's `VectorisationHandlers` onto one unattributed
            // list and `VectorisationHandler` carries no owner field — so
            // the honest value is "unattributed" rather than a guess; the
            // defect message enumerates the registered types instead.
            DataNeeds =
                app.VectorisationHandlers
                |> List.map (fun handler -> {
                    NeedingModule = ""
                    NeedField = "VectorisationHandlers"
                    NeededDataType = handler.DataTypeId
                })
                |> List.distinct
            ExpectedModules = app.Config.ExpectedModules
        }
    }

    /// Resolve a composed module's stable `ComponentId`
    /// from its display name (the label its audit events carry as
    /// `SourceModule`, and the dimension its metrics namespace under). This
    /// is the correlation join for the audit + telemetry paths: declare an
    /// explicit id via `ServerModule.withComponentId`, rename the display
    /// `Name` freely, and this still resolves the same id, so a component's
    /// audit trail and metric series correlate across the rename. A module
    /// that declares no explicit id resolves to `ComponentId.ofModule Name`
    /// (byte-for-byte the pre-283 identity, GP 11) — to survive a rename it
    /// must declare an explicit id. `None` when no module of that name is
    /// composed (a reserved `_platform.*` source, or an unregistered name).
    let componentIdForModule (moduleName: string) (app: ServerApp) : ComponentId option =
        app.ModuleComponentIds
        |> List.tryPick (fun (n, id) -> if n = moduleName then Some id else None)

    /// Assemble the final `ServerConfig` (merging accumulated module names and
    /// configs) and invoke the underlying `compose`. Returns the process exit
    /// code — `0` for graceful shutdown. Suitable as the body of an `[<EntryPoint>]`.
    let run (app: ServerApp) : int =
        // Every companion is applied first, to the deployment as the
        // builders left it; everything below reads the resolved deployment.
        let app = resolve app

        // Fail fast on a duplicate module ComponentId before
        // anything binds. Identity collisions break every introspection /
        // telemetry-correlation surface that keys on the id, so they are a
        // compose-time error, not a runtime surprise. A pre-279 app whose
        // module ids are all distinct (the universal case — the id is the
        // permission / sidebar key) passes silently (GP 11).
        ComponentId.ensureUnique "module composition" (app.ModuleComponentIds |> List.map snd)

        // Emit the accumulated module-load outcomes through the
        // startup logger. Registered / unbound-allowed log at Debug (silent
        // at the default Info level — GP 13); a name-filter drop logs Info,
        // a binding rejection logs Warn, so a "missing module" is visible.
        app.Logger
        |> Option.iter (fun logger ->
            for moduleId, outcome in app.ModuleLoadOutcomes do
                match outcome with
                | ModuleRegistered -> logger.Debug(sprintf "module-load: %s registered" moduleId)
                | ModuleUnboundAllowed -> logger.Debug(sprintf "module-load: %s unbound-allowed" moduleId)
                | ModuleFiltered filter -> logger.Info(sprintf "module-load: %s filtered (filter: %s)" moduleId filter)
                | ModuleBindingRejected reason ->
                    logger.Warn(sprintf "module-load: %s binding-rejected: %s" moduleId reason))

        // Metric/subject registration audit. Emit the composed
        // grounding registry (ids + producing modules) through the startup
        // logger so a deploy-over-deploy change in what the app can be
        // planned against is visible in diagnostics (GP 6 at compose time).
        // Silent when nothing is registered — a composition that declares
        // no grounding vocabulary logs nothing (GP 13).
        app.Logger
        |> Option.iter (fun logger ->
            if
                not (List.isEmpty app.RegisteredMetrics)
                || not (List.isEmpty app.RegisteredSubjects)
            then
                let metricIds =
                    app.RegisteredMetrics |> List.map (fun r -> r.Definition.Id) |> List.distinct

                let subjectIds =
                    app.RegisteredSubjects |> List.map (fun r -> r.Definition.Id) |> List.distinct

                logger.Info(
                    sprintf
                        "metric-registry: %d metric(s) [%s], %d subject(s) [%s] registered"
                        metricIds.Length
                        (String.concat ", " metricIds)
                        subjectIds.Length
                        (String.concat ", " subjectIds)
                ))

        // The declared fact tables, logged beside the registry
        // for the same reason. Silent when none is declared (GP 13).
        app.Logger
        |> Option.iter (fun logger ->
            if not (List.isEmpty app.RegisteredFactTables) then
                let tableIds =
                    app.RegisteredFactTables |> List.map (fun r -> r.Definition.Id) |> List.distinct

                logger.Info(
                    sprintf "fact-tables: %d table(s) declared [%s]" tableIds.Length (String.concat ", " tableIds)
                ))

        // The builders' and modules' overrides fold onto the
        // consumer's `Config` here, once, whichever side of `withConfig`
        // they were written.
        let config = effectiveConfig app

        // When a canonical BYOK provider-profile store is
        // registered (via `withProviderProfile`, or mirrored from
        // `AIOptions.create` / `RagOptions.create`), fold its
        // `IProviderProfile` DI singleton into the extension's
        // `ServiceConfig` so in-process consumers resolve it. `None`
        // leaves `Extensions` untouched — zero footprint (GP 13).
        // The starting point is the consumer's
        // `Extensions` with the contribution plan appended after its own
        // registrations, routes and middleware (`composedExtensions`); the
        // platform's run-time families below append after them, so the
        // descriptor order is the pre-1052 one.
        let contributed = composedExtensions app

        let withProviderProfileService =
            match app.ProviderProfile with
            | None -> contributed
            | Some store -> {
                contributed with
                    // Mount the `IProviderProfileApi`
                    // transport on the SAME gate that registers the
                    // store, which is the shape every other optional
                    // route in `BuildRouteHandlers` uses: the flag
                    // that mounts the route is the flag that
                    // registers what it resolves, so the handler can
                    // never meet a null store and a deployment with
                    // no BYOK surface mounts nothing at all (GP 13).
                    // A consumer embedding `ProviderProfileUI` needs
                    // no second composition call — supplying the
                    // store IS the composition act.
                    Handlers = contributed.Handlers @ ProviderProfileApiHandler.routeHandlers (Some store)
                    ServiceConfig =
                        contributed.ServiceConfig
                        |> ServiceConfig.append (fun s -> s.AddSingleton<IProviderProfile>(store))
              }

        // DSR exporters / erasure handlers. Folded as
        // `services.AddSingleton<IDataExporter>(exp)` per registered
        // entry so `IDataSubjectRequestApiHandler` resolves
        // `seq<IDataExporter>` / `seq<IErasureHandler>` from
        // `HttpContext.RequestServices` per request — the
        // multi-implementation DI pattern ASP.NET Core ships out of
        // the box. Empty lists leave `Extensions` untouched; the route
        // mount itself is gated separately on
        // `ServerConfig.DataSubjectRequests = Enabled _` so a
        // deployment that registers exporters without enabling the
        // substrate pays only the DI-registration cost (~tens of
        // bytes per impl) and the route never reaches them.
        let registrations =
            let withExporters =
                app.DataExporters
                |> List.fold
                    (fun acc exp -> acc |> ServiceConfig.append (fun s -> s.AddSingleton<IDataExporter>(exp)))
                    withProviderProfileService.ServiceConfig

            let withErasureHandlers =
                app.ErasureHandlers
                |> List.fold
                    (fun acc h -> acc |> ServiceConfig.append (fun s -> s.AddSingleton<IErasureHandler>(h)))
                    withExporters

            // Fold each registered OAuth credential flow into DI so the
            // substrate's `/api/oauth/{flowName}/*` handlers can resolve
            // it per-request by `Name`. Empty list appends nothing (GP 13).
            let withOAuthFlows =
                app.OAuthCredentialFlows
                |> List.fold
                    (fun acc flow ->
                        acc
                        |> ServiceConfig.append (fun s -> s.AddSingleton<IOAuthCredentialFlow>(flow)))
                    withErasureHandlers

            // Fold each registered OAuth 1.0a flow into DI so the
            // `/api/oauth1a/{flowName}/*` handlers resolve it per-request by
            // `Name`. Empty list appends nothing — byte-for-byte the pre-10g
            // graph (GP 13).
            let withOAuth1aFlows =
                app.OAuth1aFlows
                |> List.fold
                    (fun acc flow -> acc |> ServiceConfig.append (fun s -> s.AddSingleton<IOAuth1aFlow>(flow)))
                    withOAuthFlows

            // 0.5.7 — fold the optional `IUserDirectory` companion into
            // the DI graph. When `None`, no registration is appended —
            // `UserDirectoryApiHandler.resolveDirectory` reads `None`
            // from DI and short-circuits every `SearchUsers` call to
            // `Ok []`. When `Some`, the companion is registered as a
            // singleton; the handler resolves it lazily per request.
            let withUserDirectory =
                match app.UserDirectory with
                | None -> withOAuth1aFlows
                | Some directory ->
                    withOAuth1aFlows
                    |> ServiceConfig.append (fun s -> s.AddSingleton<IUserDirectory>(directory))

            // Build the grounding metric & subject registry
            // from the accumulated module declarations and fold
            // `IMetricRegistry` into DI (`metricRegistry`, which rejects a
            // duplicate metric/subject id declared by two modules with a
            // naming-both-modules diagnostic, and a subject description of
            // nothing: fail-fast at compose). A composition that registered
            // nothing appends no registration and constructs no registry —
            // byte-for-byte the pre-519 graph (GP 13).
            let withMetricRegistry =
                match metricRegistry app with
                | None -> withUserDirectory
                | Some registry ->
                    withUserDirectory
                    |> ServiceConfig.append (fun s -> s.AddSingleton<Grounding.IMetricRegistry>(registry))

            // Fold the declared fact tables and their descriptions into an
            // `IFactTableRegistry` singleton (`factTableRegistry`, which
            // refuses a description of nothing) and register the
            // compose-time fact-table preflight (duplicate ids, unregistered
            // metrics, unknown subject levels, `Required` tables bound to no
            // store, a metric with two homes). A composition that declares
            // and describes no table appends nothing (GP 13).
            let withFactTableRegistry =
                match factTableRegistry app with
                | None -> withMetricRegistry
                | Some tables ->
                    let withRegistry =
                        withMetricRegistry
                        |> ServiceConfig.append (fun s -> s.AddSingleton<Grounding.IFactTableRegistry>(tables))

                    withRegistry
                    |> ServiceConfig.append (FactTablePreflight.serviceRegistration (factTableComposition app))

            // Fold each registered seed pack into DI as an
            // `ISeedPack` singleton so `SeedDataLoader` (invoked from
            // `ComposeBootstrap.buildAndRunHost` after the container is built)
            // resolves `seq<ISeedPack>` and applies them. Empty list appends
            // nothing — byte-for-byte the pre-447 graph (GP 13).
            let withSeedPacks =
                app.SeedPacks
                |> List.fold
                    (fun acc pack -> acc |> ServiceConfig.append (fun s -> s.AddSingleton<ISeedPack>(pack)))
                    withFactTableRegistry

            // Project the accumulated module grant-policy
            // declarations into the `ModuleGrantPolicyRegistry` DI reads.
            //
            // Registered ONLY when a module declares something stricter
            // than `AdminDiscretion`. That is the whole of the GP 13
            // story: with no registration the `IPermissionStore` factory
            // returns the undecorated store, `ScopeResolutionMiddleware`
            // performs no extra read, and the dispatch gate resolves
            // `AdminDiscretion` for every module — so a deployment that
            // declares nothing pays nothing and behaves identically.
            //
            // The orphan check is belt-and-braces: the registry is folded
            // from the same `ServerModule` records that produce
            // `ModuleNames`, so a key outside that set is impossible
            // today. It is asserted anyway because the failure it guards
            // against is SILENT — an earlier release shipped a `SourceModule`
            // matched against permission-map keys and a naming drift
            // there stopped enforcement without any symptom. A structural
            // guarantee nobody checks is one refactor from being a
            // convention.
            // The composed audit-event registry: the platform's kinds and
            // every companion's, one registrant per kind. A kind declared
            // twice refuses the composition here, naming both registrants.
            let withAuditEventRegistry =
                match
                    AuditEventRegistry.build (
                        ToolUp.Platform.Audit.AuditLog.platformAuditRegistration
                        :: AuditEventFamily.registration ToolUp.Platform.Infra.DataSourceQueryAudit.family
                        :: AuditEventFamily.registration ToolUp.Platform.Infra.ModelLineAudit.family
                        :: app.AuditEventRegistrations
                    )
                with
                | Ok registry ->
                    withSeedPacks
                    |> ServiceConfig.append (fun s -> s.AddSingleton<AuditEventRegistry>(registry))
                | Error error -> failwith (AuditEventRegistry.describeError error)

            let withGrantPolicies =
                let registry =
                    GrantPolicyGuard.ModuleGrantPolicyRegistry.ofDeclarations app.ModuleGrantPolicies

                if GrantPolicyGuard.ModuleGrantPolicyRegistry.isEmpty registry then
                    withAuditEventRegistry
                else
                    match GrantPolicyGuard.ModuleGrantPolicyRegistry.orphans registry app.ModuleNames with
                    | [] ->
                        withAuditEventRegistry
                        |> ServiceConfig.append (fun s ->
                            s.AddSingleton<GrantPolicyGuard.ModuleGrantPolicyRegistry>(registry))
                    | orphans ->
                        failwith
                            $"""Grant-policy registry names module(s) that are not registered: {String.Join(", ", orphans)}. A declared GrantPolicy must be keyed by a composed module's Name, or the policy silently stops being enforced."""

            // Project the accumulated AI-exposure
            // declarations into the `ModuleAIExposureRegistry` the
            // `_platform.ai.*` gate reads.
            //
            // Registered ONLY when at least one module opted IN. The
            // asymmetry with the grant registry above is deliberate and is
            // the safer-by-default rule made structural: an absent grant
            // registry means "no policy declared ⇒ every grant is live",
            // whereas an absent exposure registry means "nobody opted in ⇒
            // nothing is queryable". Both readings are the conservative
            // one for their own question, and both cost one failed
            // `GetService` when nothing is declared.
            //
            // Same belt-and-braces orphan check, for the same reason and a
            // sharper one: this failure is silent in the direction that
            // matters LEAST visibly — a module whose author opted in would
            // simply never appear to the model, with no refusal, no audit
            // row and nothing to grep.
            let withAIExposures =
                let registry = ModuleAIExposureRegistry.ofDeclarations app.ModuleAIExposures

                if ModuleAIExposureRegistry.isEmpty registry then
                    withGrantPolicies
                else
                    match ModuleAIExposureRegistry.orphans registry app.ModuleNames with
                    | [] ->
                        withGrantPolicies
                        |> ServiceConfig.append (fun s -> s.AddSingleton<ModuleAIExposureRegistry>(registry))
                    | orphans ->
                        failwith
                            $"""AI-exposure registry names module(s) that are not registered: {String.Join(", ", orphans)}. A declared ModuleAIExposure must be keyed by a composed module's Name, or the module stays invisible to the _platform.ai.* tools with no diagnostic anywhere."""

            // The grant-notice settings the observer reads.
            // Registered only when a deployment supplied them AND a policy
            // is declared: with no registration the observer falls back to
            // `GrantNotificationSettings.defaults`, and with no registry it
            // is never constructed at all, so an unpolicied deployment
            // carries neither the singleton nor the observer (GP 13).
            let withGrantNotificationSettings =
                match app.GrantNotifications with
                | Some settings when not (List.isEmpty app.ModuleGrantPolicies) ->
                    withAIExposures
                    |> ServiceConfig.append (fun s ->
                        s.AddSingleton<GrantNotification.GrantNotificationSettings>(settings))
                | _ -> withAIExposures

            // The opt-in model-execution leg. `None` (the
            // default) appends no registration, so a composition that does
            // not call `withModelExecution` produces byte-for-byte the
            // pre-728 graph (GP 13). `Some` lands the registry — and
            // whatever else the options declared — through the same
            // `ServiceConfig` hook every other leg on this record uses,
            // which is why `compose`'s positional parameter list is
            // untouched. It runs before the preflight aggregator, so
            // `ModelExecutionDepsValidator` sees the registration and stays
            // silent for a deployment that composed it.
            let withModelExecutionLeg =
                match app.ModelExecutionCompose with
                | None -> withGrantNotificationSettings
                | Some options ->
                    withGrantNotificationSettings
                    |> ServiceConfig.append (fun s ->
                        ComposeModelExecution.register options s
                        s)

            // Fold the composition well-formedness validator into
            // the preflight set. Built here (not in `compose`) because
            // the manifest projector + the AITools accumulator live on this
            // record, one compile-unit after `compose`; the `serviceRegistration`
            // closure lands the validator into `services` via the same
            // `extensions.ServiceConfig` hook `compose` invokes before the
            // aggregator runs, so it is checked under both NormalBoot and the
            // ValidateConfig dry-run. The manifest + tool→module reference edges
            // are derived from the live registry, so it validates exactly what
            // was composed (duplicate ComponentId, companion-slot legality,
            // orphaned tool references). Non-security-class — `SkipPreflight`
            // bypasses it, and a well-formed app passes silently (GP 11).
            // The pinned data-vocabulary packs + declared
            // data-type schemas ride the same reference set, so the
            // vocabulary rules check exactly what the deployment pinned.
            // Both default empty (GP 11 / GP 13), so a deployment that pins
            // no pack is byte-for-byte unchanged.
            // The module-graph registration edges ride the same
            // reference set (see `compositionReferences`), so the four
            // module-graph rules check exactly what was registered rather
            // than the `ComponentId`-collapsed manifest projection.
            // The composition inspector reads the SAME manifest
            // and reference set, so both are bound once here rather than
            // projected twice off the same record.
            let inspectedManifest = compositionManifest app
            let inspectedReferences = compositionReferences app

            let withCompositionValidator =
                withModelExecutionLeg
                |> ServiceConfig.append (CompositionValidator.serviceRegistration inspectedManifest inspectedReferences)

            // Register the composition-inspector snapshot for
            // `CompositionInspectorHandler` to serve. Registered HERE, beside
            // the validator above, for the same reason: the
            // manifest projector lives on this record, one compile unit after
            // `compose`, so the composition root cannot reach it.
            //
            // A LAZY singleton factory, deliberately (GP 13): the projection
            // and the rule evaluation happen on first resolve, so a deployment
            // whose operators never open the inspector — or which sets
            // `ClientConfig.Slots.CompositionInspector = SlotFill.Empty` —
            // pays only the registration. The factory closes over the manifest
            // and reference set the validator already retains, never over
            // `app`, so nothing new is held for the process lifetime. The
            // capture timestamp IS read eagerly: it names the boot the snapshot
            // describes, not the page load that materialised it.
            let inspectorCapturedAtUtc = DateTime.UtcNow

            withCompositionValidator
            |> ServiceConfig.append (fun services ->
                services.AddSingleton<CompositionInspectorHandler.CompositionInspectorSnapshot>(
                    Func<IServiceProvider, CompositionInspectorHandler.CompositionInspectorSnapshot>(fun _ ->
                        CompositionInspectorHandler.CompositionInspectorSnapshot.ofComposition
                            inspectedManifest
                            inspectedReferences
                            inspectorCapturedAtUtc)
                )
                |> ignore

                // The `--describe` startup mode's renderer, beside
                // the snapshot it reads, for the same compile-order reason.
                services.AddSingleton<StartupModes.DescribeRenderer>(ReflectionTools.describeRenderer)
                |> ignore

                // The readiness report's live-interface posture
                // for a deployment without RAG, read from the manifest bound
                // above (never re-projected per request); a RAG composition's
                // own summary wins in either registration order.
                DeploymentReadinessReport.registerManifestLiveInterface
                    (CompositionManifest.liveInterfaceTools inspectedManifest)
                    services)

        // The APIs the composition serves, for the accessible-modules
        // answer: the modules' and the described app-level handlers' (the
        // provider-profile routes added below them are the platform's own).
        let served = servedModuleApis app contributed

        let extensions = {
            withProviderProfileService with
                ServiceConfig =
                    registrations
                    |> ServiceConfig.append (fun s -> s.AddSingleton<PlatformApiHandler.ServedModuleApis>(served))
        }

        // Mount the composition-inspector route.
        //
        // Appended to the handler list rather than added in
        // `BuildRouteHandlers` beside every other admin surface, because the
        // composition types the handler projects compile AFTER the composition
        // root — see the handler's file header. This is an append-only use of
        // an existing seam: `compose`'s signature is untouched, and a
        // deployment composed through `compose` directly (rather than this
        // fluent root) mounts no inspector route, which is correct — it
        // registers no snapshot either.
        //
        // Mounted unconditionally, as `usageQueryApiHandler` and
        // `auditViewApiHandler` are: a proxy that 404s cannot tell an operator
        // "this deployment exposes no inspector" from "this deployment is
        // broken". `ClientConfig.Slots.CompositionInspector = SlotFill.Empty`
        // removes the module and every call it would make.
        let handlersWithCompositionInspector =
            app.Handlers
            @ [
                Api.make (
                    CompositionInspectorHandler.compositionInspectorApi,
                    routeBuilder = CompositionInspectorApi.routeBuilder
                )
            ]

        // `compose` returns `IServerHost`. Kestrel default
        // chains `RunBlocking()` to preserve `int` exit code semantics.
        let host =
            compose {
                Handlers = handlersWithCompositionInspector
                DataTypes = app.DataTypes
                Config = config
                AuthProvider = app.Auth
                Extensions = extensions
                Logger = app.Logger
                BlobStorage = app.Storage
                NotificationChannel = app.Notifications
                QueryHandlers = app.QueryHandlerRegistrations
                DataTypeRegistrations = app.DataTypeRegistrations
                TransactionalSinks = app.TransactionalSinks
                HealthChecks = app.HealthChecks
                ConfigValidators = (composedValidators app)
                EncryptionKeyResolver = app.EncryptionKeyResolver
                EntityRegistrations = app.EntityRegistrations
                QuotaPolicyOverride = app.QuotaPolicy
                CompanionMetricsSinks = app.MetricsSinks
                AuditSinks = app.AuditSinks
                AuditReplicatorOptions = app.AuditReplicator
                ModuleMetricRegistrations = app.MetricRegistrations
                ActivitySinkOverride = app.ActivitySink
                RateLimitDescriptors = app.RateLimitDescriptors
                SmokeTests = app.SmokeTests
                PendingInviteStoreOverride = app.PendingInviteStore
                SubjectMigratorOverride = app.SubjectMigrator
                ShareTokenStoreDecorators = app.ShareTokenStoreDecorators
                ModuleSurfaceDefaults = app.ModuleSurfaceDefaults
                RouteSurfaceOverrides = app.RouteSurfaceOverrides
                ModuleRoutePrefixes = app.ModuleRoutePrefixes
                ScheduledJobDeclarations = app.ScheduledJobs
                StorageResilience = app.StorageResilience
                SecretResilience = app.SecretResilience
                SecretStore = app.SecretStore
                SecretStorePreflightTimeout = app.SecretStorePreflightTimeout
                DistributedLockOverride = app.DistributedLock
                Contributions = contributionPlan app
            }

        // The remoting decode edge's coverage, one boot line:
        // how many of the API records this process mounted (every
        // `Api.make`, platform and module alike, has run by now) decode
        // through the closed algebra in the client. Logged under the
        // standard profile's stance; a verified root judges the facet
        // itself, before this, and refuses on a served record with no
        // decoder. Silent when nothing was mounted (GP 13).
        // The platform's own decoders are registered here too, so the
        // facet reads what the CLIENT decodes: `Remoting.withBinarySerialization`
        // registers exactly this set in the browser, and the SDK's test
        // pack verified every one against the reflection reader before
        // it was committed. Idempotent, and a root that registered them
        // itself (or through `registerAllVerified`) is unaffected.
        ToolUp.Remoting.PlatformDecoders.registerAll ()

        // And the platform's own ARGUMENT decoders and RESPONSE encoders, on
        // the JSON wire, for the server's own edges: the argument seam and
        // the response writer consult `Codecs` before System.Text.Json.
        ToolUp.Remoting.Json.PlatformJsonDecoders.registerAll ()
        ToolUp.Remoting.Json.PlatformJsonEncoders.registerAll ()

        app.Logger
        |> Option.iter (fun logger ->
            let facet = RemotingDecoderFacet.inspectServedPlatform CompositionProfile.Standard

            if not (List.isEmpty facet.FacetBindings) then
                logger.Info(RemotingDecoderFacet.describe facet)

                logger.Info(
                    RemotingDecoderFacet.describeArguments (
                        RemotingDecoderFacet.inspectServedArguments CompositionProfile.Standard
                    )
                )

                logger.Info(
                    RemotingDecoderFacet.describeCodecs
                        ToolUp.Remoting.DecodePolicy.ReflectionFallback
                        (RemotingDecoderFacet.inspectCodecs ())
                ))

        // The hardening baseline, observed on the composed
        // pipeline after composition and before serving. A no-op unless the
        // verification route is mounted or a policy is declared (GP 13);
        // throws the boot refusal when a verified floor is not met.
        HostingBaseline.atBoot host config |> ignore

        host.RunBlocking()