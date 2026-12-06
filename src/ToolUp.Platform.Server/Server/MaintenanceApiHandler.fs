namespace ToolUp.Platform.Config

open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Config.TeamManagement

/// The one decision a hand-written Owner/Admin write gate makes: may this
/// caller write to the scope the request resolved for it? Every handler that
/// guards a write with the Owner/Admin rule calls `require`, and `require`
/// names every `Subject` case: adding a case to `Subject` fails to compile
/// here until the new kind has a verdict.
///
/// The verdict per subject kind, as decided on 2026-11-10: "An authenticated
/// user owns their personal scope and may write to it; a service account needs
/// a declared permission; a claim bearer is refused. The option not taken was
/// refusing everything that is not an Owner/Admin team member, which would have
/// stopped `Individual`-mode deployments writing at all. A publication reader
/// (the fifth subject kind) is refused: it has no scope to own."
///
/// - `TeamMember`: Owner or Admin of the team (`TeamRoles.canWriteTeamConfig`),
///   read from the team store by the member's own id; a platform role confers
///   nothing here.
/// - `AuthenticatedUser`: admitted; the user owns its personal scope.
/// - `ClaimBearer` carrying a service-account claim
///   (`ServiceAccountTypes.ClaimResourceKind`): admitted only when the
///   account's declared permissions grant `Write` on the gate's surface.
/// - `ClaimBearer` carrying any other claim (a share link): refused.
/// - `PublicationReader`: refused.
/// - `AnonymousSession`: admitted to its own session scope, as before; it holds
///   no persistent scope, so a handler whose store needs one refuses it where
///   it resolves the scope.
///
/// The refusal is data, and each handler renders it in its own words
/// (`describe` is the shared wording).
[<RequireQualifiedAccess>]
module WriteGate =

    /// Why `require` refused the caller.
    [<RequireQualifiedAccess>]
    type Refusal =
        /// A team member whose role on the team does not satisfy
        /// `TeamRoles.canWriteTeamConfig`.
        | InsufficientRole of TeamRole
        /// A team member the team store does not list.
        | NotAMember
        /// A team member, and the deployment composes no `ITeamStore` to read
        /// the role from.
        | TeamsUnavailable
        /// A service account whose declared permissions do not grant `Write`
        /// on the named surface.
        | PermissionNotDeclared of surface: string
        /// A claim bearer that is not a service account.
        | ClaimBearer
        /// A publication reader.
        | PublicationReader

    /// The module names a service account declares `Write` on to pass the
    /// write gate of each platform surface. A tier that guards its own surface
    /// names its own.
    module Surface =
        [<Literal>]
        let Configuration = "_platform.config"

        [<Literal>]
        let DataSources = "_platform.data_sources"

        [<Literal>]
        let DataMigrations = "_platform.data_migrations"

        [<Literal>]
        let FeatureFlags = "_platform.feature_flags"

        [<Literal>]
        let Jobs = "_platform.jobs"

        [<Literal>]
        let Maintenance = "_platform.maintenance"

        [<Literal>]
        let ModelExecution = "_platform.model_execution"

        [<Literal>]
        let ModuleVisibility = "_platform.module_visibility"

        [<Literal>]
        let UserSchemas = "_platform.user_schemas"

    /// The verdict for `access` writing through the gate of `surface`. `teams`
    /// is read only for a team member.
    let require (teams: ITeamStore option) (surface: string) (access: AccessContext) : Async<Result<unit, Refusal>> = async {
        match access.Subject with
        | TeamMember(userId, teamId) ->
            match teams with
            | None -> return Error Refusal.TeamsUnavailable
            | Some teams ->
                match! teams.GetMemberRole(TeamId teamId, UserId userId) with
                | Some role when TeamRoles.canWriteTeamConfig role -> return Ok()
                | Some role -> return Error(Refusal.InsufficientRole role)
                | None -> return Error Refusal.NotAMember
        | AuthenticatedUser _ -> return Ok()
        | ClaimBearer claim when claim.ResourceKind = ServiceAccountTypes.ClaimResourceKind ->
            if AccessContext.hasPermission surface ModulePermission.Write access then
                return Ok()
            else
                return Error(Refusal.PermissionNotDeclared surface)
        | ClaimBearer _ -> return Error Refusal.ClaimBearer
        | PublicationReader _ -> return Error Refusal.PublicationReader
        | AnonymousSession _ -> return Ok()
    }

    /// The refusal in the words the write gates use: `act` completes
    /// "Only team owners and admins can …" (for example "manage scheduled jobs").
    let describe (act: string) (refusal: Refusal) : string =
        match refusal with
        | Refusal.InsufficientRole role ->
            $"Only team owners and admins can {act}. Your role: {TeamRoles.displayName role}."
        | Refusal.NotAMember -> "You are not a member of this team."
        | Refusal.TeamsUnavailable -> "Team management is not available in this deployment."
        | Refusal.PermissionNotDeclared surface ->
            $"This service account cannot {act}: it does not declare Write on '{surface}'."
        | Refusal.ClaimBearer -> $"A shared-link credential cannot {act}. Sign in to do this."
        | Refusal.PublicationReader -> $"A publication reader cannot {act}."

    /// `require` with its refusal rendered by `describe`, for a handler whose
    /// errors are strings.
    let requireDescribed
        (teams: ITeamStore option)
        (surface: string)
        (act: string)
        (access: AccessContext)
        : Async<Result<unit, string>> =
        async {
            let! verdict = require teams surface access
            return verdict |> Result.mapError (describe act)
        }

    /// The `ITeamStore` the request's services compose, if any. A context
    /// carrying no services composes none.
    let teamsOf (ctx: HttpContext) : ITeamStore option =
        match ctx.RequestServices with
        | null -> None
        | services ->
            match services.GetService(typeof<ITeamStore>) with
            | :? ITeamStore as teams -> Some teams
            | _ -> None

/// Builds the `MaintenanceApi` ToolUp.Remoting handler, gated by
/// `WriteGate.require`. The two concrete stores (`PersistentEventStore`,
/// `BlobJobStore`) are passed in as constructor closures so this handler
/// doesn't have to reach back into DI for non-interface types — `compose`
/// already retains typed references for the `/dev/inspect` index inspectors
/// and reuses them here.
///
/// **Scope discipline.** Both rebuild operations resolve the caller's scope
/// from `AccessContext` and pass it to the store — the wire shape carries no
/// `scopeId` parameter so a client cannot ask to rebuild another team's
/// indexes.
module MaintenanceApiHandler =

    let maintenanceApi
        (eventStoreInspector: unit -> (string -> Async<int>) option)
        (jobStoreInspector: unit -> (string -> Async<int>) option)
        (ctx: HttpContext)
        : MaintenanceApi =

        let accessContext =
            AccessContext.tryResolve ctx.RequestServices
            |> Option.defaultWith (fun () -> AccessContext.unresolved "MaintenanceApiHandler")

        let scopeOpt = AccessContext.configScope accessContext

        let runRebuild (label: string) (inspector: (string -> Async<int>) option) = async {
            match inspector, scopeOpt with
            | None, _ -> return Error $"{label} is not enabled in this deployment."
            | _, None -> return Error $"{label} requires a persistent scope (sign in or join a team)."
            | Some rebuild, Some scope ->
                let! rbac =
                    WriteGate.requireDescribed
                        (WriteGate.teamsOf ctx)
                        WriteGate.Surface.Maintenance
                        "rebuild indexes"
                        accessContext

                match rbac with
                | Error msg -> return Error msg
                | Ok() ->
                    let! count = rebuild scope.ScopeId
                    return Ok count
        }

        {
            RebuildEventIndexes = fun () -> runRebuild "Persistent event store" (eventStoreInspector ())

            RebuildJobIndexes = fun () -> runRebuild "Job scheduler" (jobStoreInspector ())
        }