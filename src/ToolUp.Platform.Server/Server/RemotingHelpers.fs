module ToolUp.Platform.Compose.RemotingHelpers

open System
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Giraffe
open ToolUp.Platform
open ToolUp.Platform.Files.FileManagement
open ToolUp.Platform.Config
open ToolUp.Platform.Scope

/// Shared diagnostic logging for ToolUp.Remoting error handlers. Routes
/// through the DI-registered `ILogger`. `compose` validates the
/// registration once at startup and throws if missing, so this lookup
/// never sees a missing service when the request was reached through
/// the standard composition pipeline. Extracted so the plain `makeApi`
/// and the permission-guarded variant share the same diagnostic path.
let private logApiError ex (routeInfo: ToolUp.Remoting.Server.RouteInfo<HttpContext>) =
    let logger =
        ServiceProviderServiceExtensions.GetRequiredService<ILogger>(routeInfo.httpContext.RequestServices)

    logger.Error($"ToolUp.Remoting error on {routeInfo.path}", Some ex)

/// Classify ToolUp.Remoting exceptions that represent user-action errors
/// rather than server faults. Returns `Some result` when the exception
/// is recognised — the caller short-circuits with that result instead of
/// logging at `Error` with a stack trace. Today this is just the
/// "file not in session" case (user clicked Run before uploading); add
/// new cases here as more user-error classes get typed exceptions.
let private tryClassifyUserError ex (routeInfo: ToolUp.Remoting.Server.RouteInfo<HttpContext>) =
    match ex with
    | FileNotFoundInSessionException msg ->
        let logger =
            ServiceProviderServiceExtensions.GetRequiredService<ILogger>(routeInfo.httpContext.RequestServices)

        logger.Warn($"ToolUp.Remoting user error on {routeInfo.path}: {msg}")
        Some(ToolUp.Remoting.Server.ErrorResult.Propagate(ToolUp.Remoting.Server.Errors.refusal 400 msg))
    | _ -> None

/// The answer to an exception an API method raised: a classified user error
/// is propagated to the caller; anything else is a server fault, logged
/// whole through the DI `ILogger` and answered as a 500 whose envelope
/// carries nothing of the exception (`Errors.ignored`), neither its message
/// nor its type nor its stack.
let private answerFault ex (routeInfo: ToolUp.Remoting.Server.RouteInfo<HttpContext>) =
    match tryClassifyUserError ex routeInfo with
    | Some result -> result
    | None ->
        logApiError ex routeInfo
        ToolUp.Remoting.Server.ErrorResult.Ignore

/// Create a ToolUp.Remoting API handler with standard error handling
/// (`answerFault`): a user error reaches the client as an actionable
/// message, a server fault as a 500 with its detail kept in the log.
///
/// The explicit `<'impl>` type parameter is load-bearing. With an
/// un-annotated parameter (`let makeApi api = ...`) F# failed to generalise
/// `api`, monomorphising `makeApi` to the first call site's type. Every
/// `makeApi`-composed handler then shared ONE compile-time `'impl` — and thus
/// ONE `AuthClassifier.classify typeof<'impl>` map (whichever API pinned it,
/// e.g. `PlatformInfoApi`). Routing still worked (it reflects the runtime
/// record value), but the per-method auth pre-flight evaluated EVERY endpoint
/// against that single API's classifications, so every other method missed
/// and fail-closed as `Unclassified` once an auth resolver was composed
/// (`/health`, `/api/FileManagementApi/ListFiles`, … all 401'd). Annotating
/// the context-factory shape (`HttpContext -> 'impl`) forces per-call-site
/// generalisation — matching the explicitly-generic `permissionGuardedApiCore<'T>`
/// module path, which never had the bug. Every caller is already a
/// `HttpContext -> 'ApiRecord` factory.
let makeApi<'impl> (api: HttpContext -> 'impl) =
    Api.make (api, errorHandler = answerFault)

/// Module-access gate + standard error handling behind
/// `ServerModule.withGuardedApi` (the canonical module composition path;
/// the public `makePermissionGuardedApi` shim that also reached it is
/// gone). Gates a module's routes on
/// `AccessContext.canAccessModule moduleName` —
/// module-level RBAC (per-team module grants via `IPermissionStore`),
/// which is a DIFFERENT axis from the per-method authorisation
/// attributes and therefore survives their adoption.
///
/// Denials raise `UnauthorizedAccessException`; the error handler
/// answers it as a refusal (`Errors.refusal`), so the call is HTTP 403 with
/// the access-denied message as the propagated error. A request that carries
/// no access context is refused the same way: no module permission was read
/// for it. Teams with no permission config configured still see every module
/// (empty map = unrestricted — opt-in RBAC).
///
/// `moduleName` is the ToolUp module identifier (e.g. "SkuAnalysis")
/// — matches the keys used by `AccessContext.ModulePermissions` and
/// `IPermissionStore`.
let internal permissionGuardedApiCore<'T> (moduleName: string) (apiBuilder: HttpContext -> 'T) : HttpHandler =
    // The module's declared `GrantPolicy`, re-verified ON USE.
    //
    // The registry is resolved per request rather than closed over,
    // because `permissionGuardedApiCore` runs at `ServerModule.withGuardedApi`
    // time — before `compose` has built the container the registry lives
    // in. The lookup misses entirely on a deployment that declares no
    // policy (nothing is registered — GP 13), and `resolve` then answers
    // `AdminDiscretion`, for which `isGrantLive` is unconditionally true.
    // Such a deployment therefore executes one failed `GetService` and is
    // otherwise byte-for-byte a deployment without grant policies.
    let resolveRegistry (ctx: HttpContext) =
        match ctx.RequestServices.GetService(typeof<GrantPolicyGuard.ModuleGrantPolicyRegistry>) with
        | :? GrantPolicyGuard.ModuleGrantPolicyRegistry as r -> r
        | _ -> GrantPolicyGuard.ModuleGrantPolicyRegistry.empty

    /// Refuse + audit a permission entry that is present but inert. This
    /// is the control that survives a grant row written straight into the
    /// store: the write guard can be bypassed, this cannot.
    /// The decision and the audit row both come from
    /// `GrantPolicyGuard.guardDispatch`, so the pack exercises the same
    /// path a request takes rather than a re-implementation of it.
    let assertGrantLive (ctx: HttpContext) (accessCtx: AccessContext) =
        let auditLog = Background.auditLogOf ctx

        let scopeId =
            accessCtx.TeamId
            |> Option.map (TeamId >> ScopeKey.Team >> ScopeKey.container)
            |> Option.defaultValue accessCtx.UserId

        // The same control with one more arm: `RequiresCounterpartyApproval`
        // resolves through the consent registry (via the verdicts
        // `ScopeResolutionMiddleware` stamped for THIS request). Every other
        // arm delegates to `GrantPolicyGuard`, and an empty registry
        // short-circuits before anything is read, so a deployment declaring
        // no policy reads nothing, and one declaring no COUNTERPARTY policy
        // reads no consent.
        match
            GrantConsentStore.guardDispatchWithConsent
                (resolveRegistry ctx)
                (GrantPolicyGuard.grantsFromItems ctx.Items)
                (GrantConsentStore.consentVerdictsFromItems ctx.Items)
                auditLog
                scopeId
                accessCtx.UserId
                moduleName
        with
        | Ok() -> ()
        | Error payload ->
            raise (
                UnauthorizedAccessException(
                    $"Access denied to module '{moduleName}': the grant is not live under the module's declared grant policy '{payload.DeclaredPolicy}' ({payload.InertReason})."
                )
            )

    // A request with no access context (the principal was never stamped, or
    // the host resolved none) is refused like one the module is not open to.
    let guardedBuilder (ctx: HttpContext) : 'T =
        match AccessContext.tryResolve ctx.RequestServices with
        | Some accessCtx when AccessContext.canAccessModule moduleName accessCtx ->
            assertGrantLive ctx accessCtx
            apiBuilder ctx
        | _ -> raise (UnauthorizedAccessException($"Access denied to module '{moduleName}'"))

    let errorHandler (ex: exn) (routeInfo: ToolUp.Remoting.Server.RouteInfo<HttpContext>) =
        match ex with
        | :? UnauthorizedAccessException ->
            ToolUp.Remoting.Server.ErrorResult.Propagate(ToolUp.Remoting.Server.Errors.refusal 403 ex.Message)
        | _ -> answerFault ex routeInfo

    Api.make (guardedBuilder, errorHandler = errorHandler)