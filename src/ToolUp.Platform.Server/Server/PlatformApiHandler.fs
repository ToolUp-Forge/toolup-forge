module ToolUp.Platform.Compose.PlatformApiHandler

open System
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Scope.PermissionStore
open ToolUp.Platform.Compose.RemotingHelpers
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope

// ─── Platform-level handlers (split from a single 14-method PlatformApi) ──
//
// Originally one `platformApiHandler` returning a `PlatformApi` record
// of 14 methods. Split per the Tidy-Up "Split PlatformApi as it grows"
// item into five sibling builders so each ToolUp.Remoting proxy has its
// own route prefix and per-concern test surface:
//
//   * `platformInfoApiHandler`   → `PlatformInfoApi`   (1 method)
//   * `teamApiHandler`           → `TeamApi`            (14 methods)
//   * `permissionApiHandler`     → `PermissionApi`      (3 methods)
//   * `accessibilityApiHandler`  → `AccessibilityApi`   (1 method)
//   * `dataCatalogApiHandler`    → `DataCatalogApi`     (1 method)
//
// Each builder lazy-resolves the DI services it needs per request, so
// per-API substrate failures cannot cascade — e.g. a deployment with
// `IPermissionStore` not registered still serves `/platformInfo` and
// `/team` cleanly. The fluent compose API auto-injects all five.

// ─── Shared audit-summary helpers (PermissionApi consumers) ─────────

/// Render a `ModulePermission list` as a stable comma-separated string
/// for the audit `Permissions` field. Empty list serialises to "" — the
/// same shape the audit payload documents as "revoked".
let private permissionToString =
    function
    | ModulePermission.Read -> "Read"
    | ModulePermission.Write -> "Write"
    | ModulePermission.Admin -> "Admin"
    | ModulePermission.SchemaOnly -> "SchemaOnly"

let private permissionsToCsv (perms: ModulePermission list) =
    perms |> List.map permissionToString |> String.concat ","

/// Audit summary for a wholesale defaults replacement. One line per
/// module: `module1=Read,Write; module2=Admin`. Stable ordering (sorted
/// by module name) so two structurally-equal defaults maps produce the
/// same audit string.
let private defaultsSummary (defaults: Map<string, ModulePermission list>) =
    defaults
    |> Map.toList
    |> List.sortBy fst
    |> List.map (fun (m, ps) -> $"{m}={permissionsToCsv ps}")
    |> String.concat "; "

// ─── Per-request DI helpers ─────────────────────────────────────────

/// The caller's principal id (`AccessContext.UserId` of the stamped
/// principal), so a service-account call is attributed to the account, never
/// to the auth provider's `"anonymous"`; `"anonymous"` where no principal was
/// stamped.
let internal resolveUserId (ctx: HttpContext) =
    AccessContext.ofItems ctx.Items
    |> Option.map _.UserId
    |> Option.defaultValue "anonymous"

let private resolveTeamStore (ctx: HttpContext) =
    match ctx.RequestServices.GetService(typeof<ITeamStore>) with
    | :? ITeamStore as ts -> Some ts
    | _ -> None

/// The directory companion backing the opt-in existence
/// proof on the direct-add membership paths. `None` for every
/// deployment that composes no `IUserDirectory`, which is the default
/// and costs nothing: the proof gate is only consulted under
/// `DirectAddIdentityProof = RequireDirectoryProof`, and that
/// combination is refused at startup preflight.
let private resolveUserDirectory (ctx: HttpContext) =
    match ctx.RequestServices.GetService(typeof<IUserDirectory>) with
    | :? IUserDirectory as d -> Some d
    | _ -> None

let private resolvePermissionStore (ctx: HttpContext) =
    match ctx.RequestServices.GetService(typeof<IPermissionStore>) with
    | :? IPermissionStore as p -> Some p
    | _ -> None

let private resolveAuditLog (ctx: HttpContext) = Background.auditLogOf ctx

/// The request's stamped principal, or the unresolved one (anonymous,
/// holding no role) where none was stamped.
let private resolvePrincipal (ctx: HttpContext) =
    AccessContext.ofItems ctx.Items
    |> Option.defaultWith (fun () -> AccessContext.unresolved "PlatformApiHandler")

/// Fire-and-forget audit emission. Audit events for team
/// CRUD / permission changes are emitted from the handler (not from
/// the store) because the actor's `userId` lives in the request
/// context. Emission failures never cascade: the write is started
/// through `Background.startAudit`, so a failing sink is a
/// Warning naming the write and never fails a primary state change or
/// the host. The warning is built from `ctx` while the request is live.
let private recordAudit (ctx: HttpContext) (auditLog: IAuditLog) : string -> AuditEvent -> unit =
    let warn =
        Background.writeFailureWarner "PlatformApiHandler" (Background.requestLogger ctx) ctx

    fun scopeId audit ->
        let what = sprintf "%s audit" (AuditEvent.eventTypeName audit)

        try
            auditLog.Record(AuditScope.shard scopeId, AuditSubject.system "PlatformApi", audit)
            |> Background.startAuditRow warn what
        with ex ->
            warn what ex

/// The typed APIs a composition serves, as the fluent root composed them:
/// each module's `ServerModule.withGuardedApi` route types and the APIs its
/// described application-level handlers serve (`DescribedHandler`), by route
/// type name, and whether any route handler the composition cannot read is
/// mounted (a module's `withHandlers`, or an extension handler or `Routes`
/// contribution appended without a description), which could serve any
/// route. Registered in DI by
/// `ServerApp`; a composition built without it registers none, and the answer
/// is then "not known".
type internal ServedModuleApis = {
    /// Each module's name, with the route type names its guarded APIs serve.
    ByModule: (string * string list) list
    /// The route type names of the APIs the composition's own described
    /// application-level handlers serve (a tier's APIs), which no module
    /// guard gates.
    AppApis: string list
    /// Whether a handler the composition cannot read is mounted.
    Opaque: bool
}

module internal ServedModuleApis =
    /// What the composition registered as served, from the request's
    /// container, or `None` where nothing was registered.
    let tryResolve (ctx: HttpContext) : ServedModuleApis option =
        match ctx.RequestServices.GetService(typeof<ServedModuleApis>) with
        | :? ServedModuleApis as served -> Some served
        | _ -> None

    /// What a caller learns: the APIs of the modules whose route guard admits
    /// it (`admits`, the guard's own predicate) and the application-level
    /// APIs, or `None` ("not known") where an opaque handler could serve a
    /// route too.
    let answerFor (admits: string -> bool) (served: ServedModuleApis) : string list option =
        if served.Opaque then
            None
        else
            (served.ByModule
             |> List.filter (fun (moduleName, _) -> admits moduleName)
             |> List.collect snd)
            @ served.AppApis
            |> List.distinct
            |> Some

    /// Whether the composition serves the API whose route type name is
    /// `apiName` through a handler of its own, as any caller may learn it:
    /// `Some true` where a described application-level handler serves it,
    /// `Some false` where nothing the composition mounts does, and `None`
    /// ("not known") where an opaque handler could serve it, or a module serves
    /// it (which only a caller that module admits may learn).
    let serves (apiName: string) (served: ServedModuleApis) : bool option =
        if served.Opaque || served.ByModule |> List.exists (snd >> List.contains apiName) then
            None
        else
            Some(List.contains apiName served.AppApis)

    /// Whether the composition that registered `served` serves the presence
    /// API (`IPresenceApi`): `Some true` where the platform mounts it
    /// (`platformMounted`), otherwise `serves` over the composition's own
    /// handlers, and `None` where no composition registered what it serves.
    let presence (platformMounted: bool) (served: ServedModuleApis option) : bool option =
        if platformMounted then
            Some true
        else
            served |> Option.bind (serves typeof<IPresenceApi>.Name)

// ─── PlatformInfoApi — mode + auth posture (1 method) ───────────────

/// Build the `PlatformInfoApi` handler. Stateless; reads `ServerConfig`,
/// the composition's mount decisions and what it registered that it serves
/// (`ServedModuleApis`).
/// Always-on; no auth gating because the client shell needs this before
/// it can decide whether to render a login affordance. Nothing it answers
/// depends on the caller.
///
/// `fileManagementMounted` is the SAME answer the route composition used
/// to decide whether to mount `FileManagementApi`
/// (`BuildRouteHandlers.fileManagementMounted`), passed in rather than
/// re-derived so the advertisement cannot disagree with the mount.
/// `notificationsMounted` is the stream's answer, and `presenceMounted` the
/// presence API's, on the same terms (`BuildRouteHandlers.notificationsMounted`,
/// `BuildRouteHandlers.presenceMounted`).
let platformInfoApiHandler
    (config: ServerConfig)
    (fileManagementMounted: bool)
    (notificationsMounted: bool)
    (presenceMounted: bool)
    =
    makeApi (fun (ctx: HttpContext) ->
        let presenceServed =
            ServedModuleApis.presence presenceMounted (ServedModuleApis.tryResolve ctx)

        {
            GetPlatformInfo =
                fun () -> async {
                    return {
                        RequiresAuth = DeploymentConfig.requiresAnyAuth config
                        FileManagementMounted = fileManagementMounted
                        NotificationsMounted = notificationsMounted
                        PresenceServed = presenceServed
                    }
                }
        })

// ─── TeamApi — team CRUD + membership + admin lifecycle (14 methods) ─

/// Build the `TeamApi` record for one request. Resolves `ITeamStore`
/// per request; returns `Error "Team management not available in this
/// mode"` when the store is unregistered (Anonymous / Individual
/// modes). Owner/Admin gating happens inside the methods that mutate
/// membership.
///
/// `CreateTeam` consults `ServerConfig.TeamCreationPolicy`:
/// under the secure-by-default `PlatformAdminOnly`, non-admin callers
/// receive `Error "Team creation requires Platform Admin"` and the
/// refusal is recorded as `TeamCreationDenied` under the `_platform`
/// scope (deployment-wide refusal trail, mirroring `PlatformAdminAssigned`
/// placement). The admin lookup short-circuits before any team id is
/// minted so the deny path is observably free of side effects.
///
/// Extracted as a separate function (rather than inlined into
/// `teamApiHandler` below the way the other API records still are)
/// so tests can construct it directly off a `DefaultHttpContext`
/// without going through ToolUp.Remoting's HTTP machinery — same
/// shape as `PlatformAdminApiHandler.platformAdminApi`.
let teamApi (config: ServerConfig) (ctx: HttpContext) : TeamApi =
    let teamStore = resolveTeamStore ctx
    let auditLog = resolveAuditLog ctx
    let principal = resolvePrincipal ctx
    let userId = principal.UserId
    let audit = recordAudit ctx auditLog

    // The platform role is the principal's: the scope middleware read it
    // once for the request. A request with no stamped principal holds none,
    // so `PlatformAdminOnly` fails closed for it.
    let isAdminAllowed () =
        match config.TeamCreationPolicy with
        | AnyAuthenticatedUser -> true
        | PlatformAdminOnly -> AccessContext.canModifyPlatformConfig principal

    // ── Directory existence proof for direct adds ───────────────────
    //
    // An opt-in. Under `RequireDirectoryProof` a supplied
    // principal id is resolved against the composed `IUserDirectory`
    // before any membership row is written; an id the directory does
    // not recognise is refused, naming the id and the requirement.
    //
    // Three properties are deliberate:
    //
    //   * **The caller's own id is exempt.** It arrives from the
    //     validated access token via `ScopeResolutionMiddleware`, so it
    //     is already proven — a directory round-trip would add latency
    //     to `CreateTeam` and could refuse a legitimate caller whose
    //     directory entry is merely stale.
    //   * **Fail closed, twice.** A missing directory refuses rather
    //     than passing through (the preflight validator makes that
    //     combination unreachable in a composed deployment, but a
    //     hand-built pipeline or `SkipPreflight` must not silently
    //     downgrade a proof requirement to nothing), and so does a
    //     substrate failure — admitting an unproven id because the
    //     provider returned a 5xx is exactly the outcome the mode was
    //     selected to prevent.
    //   * **The invite path is untouched.** Pending-by-email invites
    //     never reach here: they are consumed at sign-in, which is
    //     their existence proof.
    //
    // `ResolveUsers` is the right method rather than `SearchUsers`: it
    // is the id→entry direction, it batches, and its contract already
    // says unrecognised ids are omitted rather than raised — so an
    // absent entry is a clean "not found", not an error to interpret.
    let directory = resolveUserDirectory ctx

    /// `Ok ()` when `subjectId` may be written as a membership row;
    /// `Error msg` with an operator-legible refusal otherwise. Returns
    /// `Ok ()` immediately in the default mode, so a deployment that has
    /// not opted in pays nothing (GP 13).
    let directoryProof (subjectId: string) = async {
        match config.DirectAddIdentityProof with
        | NoIdentityProof -> return Ok()
        | RequireDirectoryProof when subjectId = userId -> return Ok()
        | RequireDirectoryProof ->
            match directory with
            | None ->
                return
                    Error
                        $"Directory existence proof is required for direct member adds (ServerConfig.DirectAddIdentityProof = RequireDirectoryProof), but no IUserDirectory companion is composed, so the id '{subjectId}' cannot be verified. Compose an IUserDirectory (e.g. ToolUp.AuthProviders.EntraDirectory) or set DirectAddIdentityProof = NoIdentityProof."
            | Some d ->
                let! resolved = d.ResolveUsers [ subjectId ]

                match resolved with
                | Ok matches when matches |> List.exists (fun u -> u.UserId = subjectId) -> return Ok()
                | Ok _ ->
                    return
                        Error
                            $"User id '{subjectId}' was not found in the directory, and this deployment requires a directory existence proof for direct member adds (ServerConfig.DirectAddIdentityProof = RequireDirectoryProof). Check the id, or invite the user by email instead."
                | Error e ->
                    return
                        Error
                            $"Directory lookup for user id '{subjectId}' failed ({e}), and this deployment requires a directory existence proof for direct member adds (ServerConfig.DirectAddIdentityProof = RequireDirectoryProof), so the membership row was not written. Retry once the directory is reachable."
    }

    /// Helper for the Add / Remove paths. Reads the caller's effective
    /// role + checks `TeamRoles.canManageRole` against the target role.
    /// Returns `Ok ()` when permitted, `Error "Insufficient permissions"`
    /// otherwise. Centralised so the three handlers share the same
    /// error string.
    let authoriseManageRole (ts: ITeamStore) (teamId: string) (targetRole: TeamRole) = async {
        match!
            TeamAuthority.require ts TeamAuthority.AdminBypass.PlatformAdminIsOwner principal (TeamId teamId) (fun r ->
                TeamRoles.canManageRole r targetRole)
        with
        | Ok _ -> return Ok()
        | Error _ -> return Error "Insufficient permissions"
    }

    // The team-create flow is shared by both `CreateTeam` (legacy —
    // caller becomes Owner) and `CreateTeamWithOwner` (Platform
    // Management UI — names an Owner explicitly). Both honour the
    // `TeamCreationPolicy` gate + emit the same audit shape; the only
    // difference is whose user id ends up on the membership row +
    // the active-team pointer.
    //
    // **Membership rows are admin-asserted, not identity
    // proof.** `ownerUserId` (here) and `memberId` (in `AddTeamMember`
    // below) are caller-supplied principal ids. They are sanitised at
    // the `ITeamStore` seam (path-traversal / reserved-scope rejection
    // via `SanitisingTeamStore`) but the SDK does NOT verify that the id
    // resolves to a real, provisioned principal — there is no
    // `IUserDirectory` lookup in the default composition. A team
    // Owner/Admin can therefore mint a membership row for any
    // syntactically-valid id, including one that no one has ever signed
    // in as. Consumers MUST treat `GetTeamMembers` output as
    // "who an admin asserted belongs to this team", not as verified
    // identity. A deployment that needs existence-proof wires an
    // `IUserDirectory`-shaped check at its own composition root (or a
    // custom `ITeamStore` decorator) and rejects unknown principals
    // before the row is written; the seam above is the natural place to
    // add it.
    let createTeamCore (name: string) (ownerUserId: string) = async {
        match teamStore with
        | Some ts ->
            // Server-side name validation. The client validates too, but the
            // Remoting API is directly callable — an empty/whitespace or
            // over-length name must not persist just because the UI was
            // bypassed.
            let trimmedName = name.Trim()

            if System.String.IsNullOrWhiteSpace trimmedName then
                return Error "Team name can't be empty"
            elif trimmedName.Length > 100 then
                return Error "Team name is too long (max 100 characters)"
            else
                let allowed = isAdminAllowed ()

                // Opt-in per-user team-creation quota (AnyAuthenticatedUser
                // only; Platform Admins exempt). Counts the teams the caller
                // already owns; a `None` quota (default) is unlimited, so this
                // resolves to `None` and the create proceeds unchanged.
                let! quotaError = async {
                    match config.TeamCreationPolicy, config.TeamCreationQuota with
                    | AnyAuthenticatedUser, Some maxTeams ->
                        let isAdmin = AccessContext.canModifyPlatformConfig principal

                        if isAdmin then
                            return None
                        else
                            let! teams = ts.GetTeamsForUser(UserId userId)

                            let! roles =
                                teams
                                |> List.map (fun t -> ts.GetMemberRole(TeamId t.TeamId, UserId userId))
                                |> Async.Parallel

                            let owned = roles |> Array.filter (fun r -> r = Some Owner) |> Array.length

                            if owned >= maxTeams then
                                return Some $"Team creation limit reached (maximum {maxTeams} teams per user)."
                            else
                                return None
                    | _ -> return None
                }

                // The named owner's existence proof. Gated on
                // the two decisions above so a caller who was never
                // permitted to name this owner reads "requires Platform
                // Admin" rather than a directory refusal, and so a denied
                // create costs no directory round-trip. Evaluated before
                // the team id is minted, so a refusal leaves no blob
                // behind. `None` in the default mode — `directoryProof`
                // short-circuits without touching the substrate.
                let! ownerProofError = async {
                    if allowed && quotaError.IsNone then
                        let! proof = directoryProof ownerUserId

                        return
                            match proof with
                            | Error e -> Some e
                            | Ok() -> None
                    else
                        return None
                }

                if not allowed then
                    audit
                        ScopeKey.PlatformContainer
                        (TeamCreationDenied {
                            UserId = UserId userId
                            AttemptedName = trimmedName
                        })

                    return Error "Team creation requires Platform Admin"
                elif quotaError.IsSome then
                    audit
                        ScopeKey.PlatformContainer
                        (TeamCreationDenied {
                            UserId = UserId userId
                            AttemptedName = trimmedName
                        })

                    return Error quotaError.Value
                elif ownerProofError.IsSome then
                    return Error ownerProofError.Value
                else
                    // Full-width GUID. The previous `[..7]` slice was 32 bits —
                    // birthday-collision-prone at SaaS scale — and the id is the
                    // data partition key, so a collision co-tenants two teams
                    // (GP 4). `CreateTeam` additionally fails closed on an
                    // existing blob.
                    let teamId = Guid.NewGuid().ToString("N")
                    let! result = ts.CreateTeam(TeamId teamId, trimmedName)

                    match result with
                    | Ok team ->
                        let! addResult = ts.AddMember(TeamId teamId, UserId ownerUserId, Owner)

                        match addResult with
                        | Ok() ->
                            // Team is whole (record + owner). Emit the creation
                            // audit only now — a half-created team must never
                            // surface a TeamCreated with no matching owner.
                            audit
                                teamId
                                (TeamCreated {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    TeamName = trimmedName
                                })

                            audit
                                teamId
                                (MemberAdded {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    AffectedUserId = UserId ownerUserId
                                    Role = TeamRoles.displayName Owner
                                })

                            // Only re-point the caller's active team when they
                            // are the new Owner. Spinning up a team for someone
                            // else (Platform Admin provisioning) shouldn't
                            // re-point the operator's active team at it — but
                            // the provisioned Owner gets the first-team-becomes-
                            // active courtesy (`ensureActiveTeam` only writes
                            // when their pointer is unset) so they don't land
                            // in the no-active-team personal scope on first
                            // sign-in.
                            if ownerUserId = userId then
                                // Best-effort like `ensureActiveTeam`
                                // (the team and its Owner are already durable),
                                // and reported through the same channel rather
                                // than discarded.
                                match! ts.SetActiveTeam(UserId userId, TeamId teamId) with
                                | Ok() -> ()
                                | Error e ->
                                    ActiveTeamPolicy.errorReporter
                                        userId
                                        (exn (sprintf "SetActiveTeam(%s, %s) refused: %s" userId teamId e))
                            else
                                do! ActiveTeamPolicy.ensureActiveTeam ts (UserId ownerUserId) (TeamId teamId)

                            return Ok team
                        | Error addErr ->
                            // Owner-membership write failed — roll back the
                            // orphan team blob and fail honestly rather than
                            // returning Ok over an owner-less, inaccessible team.
                            let! _ = ts.DeleteTeam(TeamId teamId) // best-effort-write: the owner write already failed; the caller is told so, and an orphan team blob holds no member
                            return Error addErr
                    | Error e -> return Error e
        | None -> return Error "Team management not available in this mode"
    }

    {
        CreateTeam = fun name -> createTeamCore name userId
        CreateTeamWithOwner =
            fun request -> async {
                let trimmedName = request.Name
                let ownerId = request.InitialOwnerUserId

                if System.String.IsNullOrWhiteSpace ownerId then
                    return Error "Initial owner user id can't be empty"
                else
                    return! createTeamCore trimmedName ownerId
            }
        GetMyTeams =
            fun () -> async {
                match teamStore with
                | Some ts ->
                    let! teams = ts.GetTeamsForUser(UserId userId)
                    // Archived teams are hidden from members — they can't
                    // be selected as active and shouldn't clutter the
                    // switcher. A Platform Admin restores via RestoreTeam.
                    return teams |> List.filter (fun t -> not t.Archived)
                | None -> return []
            }
        AddTeamMember =
            fun (teamId, memberId, role) -> async {
                match teamStore with
                | Some ts ->
                    // Gate against the role being assigned: Admin
                    // callers cannot assign Admin or Owner; only
                    // Owners (or Platform Admins via the bypass) can.
                    let! authorised = authoriseManageRole ts teamId role

                    match authorised with
                    | Ok() ->
                        // Existence proof for the supplied
                        // member id, after the role gate (an unauthorised
                        // caller learns nothing about the directory) and
                        // before the row is written.
                        let! proof = directoryProof memberId

                        match proof with
                        | Error proofErr -> return Error proofErr
                        | Ok() ->
                            let! result = ts.AddMember(TeamId teamId, UserId memberId, role)

                            match result with
                            | Ok() ->
                                audit
                                    teamId
                                    (MemberAdded {
                                        UserId = UserId userId
                                        TeamId = TeamId teamId
                                        AffectedUserId = UserId memberId
                                        Role = TeamRoles.displayName role
                                    })

                                // First-team-becomes-active: a member with
                                // no active-team pointer would otherwise
                                // resolve as `AuthenticatedUser` (personal
                                // scope) on every request — empty data,
                                // empty module list — with no affordance
                                // to transition. Never re-points an
                                // existing selection.
                                do! ActiveTeamPolicy.ensureActiveTeam ts (UserId memberId) (TeamId teamId)
                            | Error _ -> ()

                            return result
                    | Error e -> return Error e
                | None -> return Error "Team management not available in this mode"
            }
        ChangeMemberRole =
            fun (teamId, memberId, newRole) -> async {
                match teamStore with
                | Some ts ->
                    // Read the affected user's prior role before
                    // anything else so we can gate against BOTH the
                    // old and new roles — promoting Member → Admin
                    // and demoting Admin → Member are both Owner-only
                    // operations.
                    let! oldRoleOpt = ts.GetMemberRole(TeamId teamId, UserId memberId)
                    let! authorisedNew = authoriseManageRole ts teamId newRole

                    let! authorisedOld =
                        match oldRoleOpt with
                        | Some oldRole -> authoriseManageRole ts teamId oldRole
                        // Missing prior membership: the underlying
                        // `ChangeMemberRole` will return its own error;
                        // pre-authorise as `Ok` so we don't surface
                        // "Insufficient permissions" for what is really
                        // a "no such member" condition.
                        | None -> async { return Ok() }

                    match authorisedNew, authorisedOld with
                    | Ok(), Ok() ->
                        let! result = ts.ChangeMemberRole(TeamId teamId, UserId memberId, newRole)

                        match result, oldRoleOpt with
                        | Ok(), Some oldRole when oldRole <> newRole ->
                            audit
                                teamId
                                (MemberRoleChanged {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    AffectedUserId = UserId memberId
                                    OldRole = TeamRoles.displayName oldRole
                                    NewRole = TeamRoles.displayName newRole
                                })
                        | _ -> ()

                        return result
                    | Error e, _
                    | _, Error e -> return Error e
                | None -> return Error "Team management not available in this mode"
            }
        TransferOwnership =
            fun (teamId, newOwnerUserId) -> async {
                match teamStore with
                | None -> return Error "Team management not available in this mode"
                | Some ts ->
                    let target = newOwnerUserId.Trim()

                    // Gate on the caller's OWN team role being Owner —
                    // NOT the Platform-Admin bypass. The transfer demotes
                    // the caller (the outgoing Owner) to Admin, so "caller
                    // is Owner" is load-bearing to the operation's meaning,
                    // not just an authorisation check. Admins / Members /
                    // non-members (incl. Platform Admins with no membership
                    // row) are refused: ownership hand-over is the Owner's
                    // own act.
                    let! callerRole = ts.GetMemberRole(TeamId teamId, UserId userId)

                    match callerRole with
                    | role when role <> Some Owner -> return Error "Only the team Owner can transfer ownership"
                    | _ when System.String.IsNullOrWhiteSpace target -> return Error "New owner user id can't be empty"
                    | _ when target = userId -> return Error "You are already the Owner of this team"
                    | _ ->
                        // Target must already be a member — ownership can
                        // only move to someone on the team, never mint a new
                        // membership row.
                        let! targetRole = ts.GetMemberRole(TeamId teamId, UserId target)

                        match targetRole with
                        | None -> return Error "The new owner must be an existing member of the team"
                        | Some _ ->
                            // Promote-then-demote ordering. The membership
                            // store keeps each user's rows under their own
                            // per-user blob (two separate writes, two
                            // separate locks — a literal single write across
                            // both users isn't available at this seam), so
                            // the ordering is what guarantees the invariant:
                            // promoting the target to Owner FIRST means the
                            // team always has ≥1 Owner, and the subsequent
                            // caller demotion clears `IsLastOwner` (two Owners
                            // momentarily) so it isn't rejected as "last
                            // Owner". An interruption between the two writes
                            // leaves two Owners — recoverable — never zero.
                            let! promote = ts.ChangeMemberRole(TeamId teamId, UserId target, Owner)

                            match promote with
                            | Error e -> return Error e
                            | Ok() ->
                                let! demote = ts.ChangeMemberRole(TeamId teamId, UserId userId, Admin)

                                match demote with
                                | Error e -> return Error e
                                | Ok() ->
                                    audit
                                        teamId
                                        (TeamOwnershipTransferred {
                                            TeamId = TeamId teamId
                                            FromUserId = UserId userId
                                            ToUserId = UserId target
                                            ActorUserId = UserId userId
                                        })

                                    return Ok()
            }
        RemoveTeamMember =
            fun (teamId, memberId) -> async {
                match teamStore with
                | Some ts ->
                    // Gate against the target's CURRENT role: Admin
                    // callers cannot remove other Admins or Owners;
                    // only Owners (or Platform Admins) can.
                    let! targetRoleOpt = ts.GetMemberRole(TeamId teamId, UserId memberId)

                    let! authorised =
                        match targetRoleOpt with
                        | Some targetRole -> authoriseManageRole ts teamId targetRole
                        // No such membership — fall through to the
                        // store's own error rather than misreporting
                        // as a permissions issue.
                        | None -> async { return Ok() }

                    match authorised with
                    | Ok() ->
                        // Cache invalidation is event-driven:
                        // `TeamStore.RemoveMember` publishes
                        // `MembershipChanged` on the reserved
                        // `_platform` topic, which `DefaultSubjectResolver`
                        // subscribes to. Per-request membership re-check
                        // remains the defense-in-depth braces.
                        let! result = ts.RemoveMember(TeamId teamId, UserId memberId)

                        match result with
                        | Ok() ->
                            audit
                                teamId
                                (MemberRemoved {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    AffectedUserId = UserId memberId
                                })
                        | Error _ -> ()

                        return result
                    | Error e -> return Error e
                | None -> return Error "Team management not available in this mode"
            }
        GetTeamMembers =
            fun teamId -> async {
                match teamStore with
                | Some ts ->
                    // Leak guard: only team members can enumerate
                    // their own team's members. Non-members see an
                    // empty list (not an error — same observable
                    // shape for "no such team" and "not my team",
                    // which avoids leaking team existence).
                    let! callerRole = ts.GetMemberRole(TeamId teamId, UserId userId)

                    match callerRole with
                    | Some _ -> return! ts.GetTeamMembers(TeamId teamId)
                    | None -> return []
                | None -> return []
            }
        SetActiveTeam =
            fun teamId -> async {
                match teamStore with
                | Some ts ->
                    // Verify caller is a member of the target team
                    // before persisting. Without this check a user
                    // could point their active-team at any team id
                    // they know; the resolver's per-request
                    // membership check would deny the scope anyway,
                    // but the stored pointer would be junk. Reject
                    // eagerly — cleaner error path, no stale state.
                    let! callerRole = ts.GetMemberRole(TeamId teamId, UserId userId)

                    match callerRole with
                    | Some _ ->
                        // Reject selecting an archived team — it is no
                        // longer an accessible scope (the same reason it
                        // is filtered from GetMyTeams).
                        let! team = ts.GetTeam(TeamId teamId)

                        match team with
                        | Some t when t.Archived -> return Error "This team is archived"
                        | _ -> return! ts.SetActiveTeam(UserId userId, TeamId teamId)
                    | None -> return Error "You are not a member of this team"
                | None -> return Error "Team management not available in this mode"
            }
        GetActiveTeam =
            fun () -> async {
                match teamStore with
                | Some ts ->
                    let! active = ts.GetActiveTeam(UserId userId)
                    return active |> Option.map TeamId.value
                | None -> return None
            }
        GetTeamCreationPolicy = fun () -> async { return config.TeamCreationPolicy }
        ListAllTeams =
            fun () -> async {
                let isAdmin = AccessContext.canModifyPlatformConfig principal

                if not isAdmin then
                    return Error "Platform Admin required"
                else
                    match teamStore with
                    | None -> return Error "Team management not available in this mode"
                    | Some ts ->
                        let! teams = ts.ListTeams()

                        let! summaries =
                            teams
                            |> List.map (fun team -> async {
                                let! members = ts.GetTeamMembers(TeamId team.TeamId)

                                let ofRole role =
                                    members |> List.filter (fun m -> m.Role = role) |> List.map _.UserId

                                return {
                                    TeamId = team.TeamId
                                    Name = team.Name
                                    CreatedAt = team.CreatedAt
                                    Archived = team.Archived
                                    MemberCount = members.Length
                                    Owners = ofRole Owner
                                    Admins = ofRole Admin
                                }
                            })
                            // Bounded parallelism mirrors ITeamStore.ListTeams —
                            // keep a large team count from saturating the backend.
                            |> fun comps -> Async.Parallel(comps, maxDegreeOfParallelism = 32)

                        return Ok(summaries |> Array.toList)
            }
        ArchiveTeam =
            fun teamId -> async {
                let isAdmin = AccessContext.canModifyPlatformConfig principal

                if not isAdmin then
                    return Error "Platform Admin required"
                else
                    match teamStore with
                    | None -> return Error "Team management not available in this mode"
                    | Some ts ->
                        let! team = ts.GetTeam(TeamId teamId)
                        let! result = ts.SetArchived(TeamId teamId, true)

                        match result with
                        | Ok() ->
                            audit
                                teamId
                                (TeamArchived {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    TeamName = team |> Option.map _.Name |> Option.defaultValue teamId
                                })

                            return Ok()
                        | Error e -> return Error e
            }
        RestoreTeam =
            fun teamId -> async {
                let isAdmin = AccessContext.canModifyPlatformConfig principal

                if not isAdmin then
                    return Error "Platform Admin required"
                else
                    match teamStore with
                    | None -> return Error "Team management not available in this mode"
                    | Some ts ->
                        let! team = ts.GetTeam(TeamId teamId)
                        let! result = ts.SetArchived(TeamId teamId, false)

                        match result with
                        | Ok() ->
                            audit
                                teamId
                                (TeamRestored {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    TeamName = team |> Option.map _.Name |> Option.defaultValue teamId
                                })

                            return Ok()
                        | Error e -> return Error e
            }
        DeleteTeamHard =
            fun teamId -> async {
                let isAdmin = AccessContext.canModifyPlatformConfig principal

                if not isAdmin then
                    return Error "Platform Admin required"
                else
                    match teamStore with
                    | None -> return Error "Team management not available in this mode"
                    | Some ts ->
                        // Capture the name before the purge — once the
                        // record is gone the audit can't recover it.
                        let! team = ts.GetTeam(TeamId teamId)
                        let teamName = team |> Option.map _.Name |> Option.defaultValue teamId
                        let! result = ts.PurgeTeam(TeamId teamId)

                        match result with
                        | Ok() ->
                            audit
                                teamId
                                (TeamDeleted {
                                    UserId = UserId userId
                                    TeamId = TeamId teamId
                                    TeamName = teamName
                                })

                            return Ok()
                        | Error e -> return Error e
            }
    }

/// ToolUp.Remoting route handler wrapping `teamApi`. Route mount path is
/// derived from the `TeamApi` record's namespace by ToolUp.Remoting.
let teamApiHandler (config: ServerConfig) = makeApi (teamApi config)

// ─── PermissionApi — RBAC management (3 methods, Owner/Admin only) ──

/// Build the `PermissionApi` handler. Owner/Admin only — members
/// receive `Error "Insufficient permissions"`. Resolves both
/// `ITeamStore` (for the role check) and `IPermissionStore` (for the
/// permission read/write) per request. Audit events are emitted on
/// successful writes.
let permissionApiHandler (_config: ServerConfig) =
    makeApi (fun (ctx: HttpContext) ->
        let teamStore = resolveTeamStore ctx
        let auditLog = resolveAuditLog ctx
        let principal = resolvePrincipal ctx
        let userId = principal.UserId

        // The caller's writes go through the deployment's write chain,
        // wrapped once here for this principal.
        let permStore =
            match ctx.RequestServices.GetService(typeof<AdminMutationApproval.PermissionWrites>) with
            | :? AdminMutationApproval.PermissionWrites as writes ->
                Some(AdminMutationApproval.PermissionWrites.asPrincipal principal writes)
            | _ -> resolvePermissionStore ctx

        let audit = recordAudit ctx auditLog

        {
            GetTeamPermissions =
                fun teamId -> async {
                    match teamStore, permStore with
                    | Some ts, Some ps ->
                        match!
                            TeamAuthority.require
                                ts
                                TeamAuthority.AdminBypass.MembershipOnly
                                principal
                                (TeamId teamId)
                                TeamRoles.canManageMembers
                        with
                        | Ok _ ->
                            let! perms = ps.GetTeamPermissions(TeamId teamId)
                            return perms |> Result.mapError PermissionStoreError.describe
                        | _ -> return Error "Insufficient permissions"
                    | _ -> return Error "Team management not available in this mode"
                }

            SetMemberPermissions =
                fun (teamId, memberId, moduleName, permissions) -> async {
                    match teamStore, permStore with
                    | Some ts, Some ps ->
                        match!
                            TeamAuthority.require
                                ts
                                TeamAuthority.AdminBypass.MembershipOnly
                                principal
                                (TeamId teamId)
                                TeamRoles.canManageMembers
                        with
                        | Ok _ ->
                            let! result =
                                ps.SetMemberPermissions(TeamId teamId, UserId memberId, moduleName, permissions)

                            match result with
                            | Ok() ->
                                audit
                                    teamId
                                    (PermissionChanged {
                                        UserId = UserId userId
                                        TeamId = TeamId teamId
                                        AffectedUserId = UserId memberId
                                        ModuleName = moduleName
                                        Permissions = permissionsToCsv permissions
                                        // The chain link is
                                        // filled in by the audit log, which
                                        // is the only place that can read
                                        // the scope's current head.
                                        Chain = None
                                    })
                            | Error _ -> ()

                            return result
                        | _ -> return Error "Insufficient permissions"
                    | _ -> return Error "Team management not available in this mode"
                }

            SetTeamDefaults =
                fun (teamId, defaults) -> async {
                    match teamStore, permStore with
                    | Some ts, Some ps ->
                        match!
                            TeamAuthority.require
                                ts
                                TeamAuthority.AdminBypass.MembershipOnly
                                principal
                                (TeamId teamId)
                                TeamRoles.canManageMembers
                        with
                        | Ok _ ->
                            let! result = ps.SetTeamDefaults(TeamId teamId, defaults)

                            match result with
                            | Ok() ->
                                // Wholesale defaults replacement: one audit
                                // event per call, with `ModuleName = ""` to
                                // mark it as a defaults-map change. The
                                // payload carries a per-module summary so a
                                // reviewer can see which modules ended up
                                // with which permissions without diffing
                                // against a separate snapshot.
                                audit
                                    teamId
                                    (PermissionChanged {
                                        UserId = UserId userId
                                        TeamId = TeamId teamId
                                        AffectedUserId = UserId ""
                                        ModuleName = ""
                                        Permissions = defaultsSummary defaults
                                        Chain = None
                                    })
                            | Error _ -> ()

                            return result
                        | _ -> return Error "Insufficient permissions"
                    | _ -> return Error "Team management not available in this mode"
                }

            SetModuleExposure =
                fun (teamId, moduleName, state) -> async {
                    match teamStore, permStore with
                    | Some ts, Some ps ->
                        match!
                            TeamAuthority.require
                                ts
                                TeamAuthority.AdminBypass.MembershipOnly
                                principal
                                (TeamId teamId)
                                TeamRoles.canManageMembers
                        with
                        | Ok _ ->
                            let! result = ps.SetModuleExposure(TeamId teamId, moduleName, state)

                            match result with
                            | Ok() ->
                                // Exposure is a visibility/availability change,
                                // not a permission grant — record it on the same
                                // `PermissionChanged` audit shape with the new
                                // exposure state ("available" / "hidden" /
                                // "unavailable") in the permissions slot so a
                                // reviewer sees the decision.
                                audit
                                    teamId
                                    (PermissionChanged {
                                        UserId = UserId userId
                                        TeamId = TeamId teamId
                                        AffectedUserId = UserId ""
                                        ModuleName = moduleName
                                        Permissions = ModuleExposure.toToken state
                                        Chain = None
                                    })
                            | Error _ -> ()

                            return result
                        | _ -> return Error "Insufficient permissions"
                    | _ -> return Error "Team management not available in this mode"
                }
        })

// ─── AccessibilityApi — sidebar filter helper (1 method) ────────────

/// The pinning seam — the pure decision the `AccessibilityApi`
/// handler folds over. Extracted so the contract pack can pin the
/// four intertwined branches (Anonymous short-circuit, platform-admin
/// override, team-mode onboarding, default RBAC intersection) without
/// standing up a full `HttpContext` per case.
///
/// Branches in priority order:
///   1. Anonymous subject → every Managed module is Accessible. An
///      anonymous caller has no user identity, so
///      `AccessContext.canAccessModule` would otherwise return `false`
///      for every module (no user → no permissions), hiding the entire
///      sidebar. Keys off the caller's `AccessContext`, not a
///      deployment-wide mode, so a mixed-mode deployment serving both
///      anonymous and authenticated surfaces resolves each request on
///      its own subject.
///   2. **`isPlatformAdmin` — respects team exposure.**
///      Platform admins keep full *permission* visibility (the per-team
///      RBAC `ModulePermissions` intersection is still bypassed — an
///      admin sees every module they have rights to), but they now
///      respect the active team's **exposure** axis: a module the team
///      has marked `Hidden` or `Unavailable` (`AccessContext.ModuleExposure`,
///      via `isModuleExposed`) is filtered out of the admin's sidebar
///      too, so an operator who hides a module on a team and then views
///      that team sees the effect. When the admin has no active team,
///      `ModuleExposure` is empty (nothing loaded), so this naturally
///      degrades to the full Managed list — preserving the 0.5.3 "admin
///      without a team still sees everything" escape that keeps a teamless
///      admin from being stranded with only the SDK-built-in
///      `_sdk.platform-admin.*` group. Exposure is a navigation filter,
///      not an authorization boundary — the admin can always re-expose a
///      module via the `PermissionsAdminUI` built-in (an `_sdk.` module
///      outside `Managed`, never exposure-filtered).
///   3. `noActiveTeamInTeamMode` (team-scoped Mode with no active
///      team, NOT a platform admin) → Accessible is empty. The freshly-
///      signed-up case where every team-scoped API call would fail
///      with `NoActiveTeam`; reporting non-team modules as Accessible
///      would be confusing click-then-error UX.
///   4. Default → intersect Managed with the caller's exposure
///      (`isModuleExposed` — `Available` only) AND permission
///      (`canAccessModule`). A `Hidden` / `Unavailable` module disappears
///      regardless of permission; an empty permission map (pre-RBAC
///      default) is still unrestricted permission-wise.
let computeAccessibleModules
    (config: ServerConfig)
    (accessCtx: AccessContext)
    (noActiveTeamInTeamMode: bool)
    (isPlatformAdmin: bool)
    : AccessibleModulesResponse =
    let accessible =
        if AccessContext.isAnonymous accessCtx then
            config.ModuleNames
        elif isPlatformAdmin then
            // Branch 2 — platform admin: full permission visibility, but
            // respect the team's exposure (hidden modules stay hidden).
            config.ModuleNames
            |> List.filter (fun name -> AccessContext.isModuleExposed name accessCtx)
        elif noActiveTeamInTeamMode then
            []
        else
            config.ModuleNames
            |> List.filter (fun name ->
                AccessContext.isModuleExposed name accessCtx
                && AccessContext.canAccessModule name accessCtx)

    {
        Managed = config.ModuleNames
        Accessible = accessible
        // Resolving a profile is I/O, and this function is
        // pure by contract (it is the piece the contract pack drives
        // directly). The handler attaches the resolution with
        // `withVisibilityProfile` after awaiting it; `None` here is the
        // honest value for "nobody has asked yet", and it is also the
        // final value on every deployment leaving
        // `ServerConfig.ModuleVisibility = NoModuleVisibility` (GP 11).
        VisibilityProfile = None
        // What the composition serves is read from DI by the
        // handler (`ServedModuleApis`); `None` is "not known", the honest
        // value for a caller of this pure function.
        ServedApis = None
    }

/// Attach a resolved module-visibility profile to an accessible-modules
/// response.
///
/// A separate combinator rather than a parameter on
/// `computeAccessibleModules` for two reasons: that function is pure and
/// resolution is async, and its signature is part of the approved public
/// surface that consumers and the contract pack both call. Composing
/// keeps both properties.
///
/// **The resolution is carried, not applied to `Accessible`.** Folding it
/// in would be less code and strictly worse: the client could then no
/// longer tell an RBAC exclusion from a curation one, and the route
/// guard renders a different denial (and a different remedy) for each.
let withVisibilityProfile
    (resolution: ModuleVisibilityResolution option)
    (response: AccessibleModulesResponse)
    : AccessibleModulesResponse =
    {
        response with
            VisibilityProfile = resolution
    }

/// Build the `AccessibilityApi` handler. Read-only; reads the
/// per-request `AccessContext` populated by `ScopeResolutionMiddleware`.
/// Used by the client shell to filter its sidebar.
let accessibilityApiHandler (config: ServerConfig) =
    makeApi (fun (ctx: HttpContext) ->
        let userId = resolveUserId ctx

        {
            GetAccessibleModules =
                fun () -> async {
                    // Read the per-request AccessContext via DI, which
                    // ScopeResolutionMiddleware populates. A request with no
                    // principal (DI bypassed, or a resolution fault before
                    // the first stamp) is answered under
                    // `AccessContext.unresolved`, which grants no module, so
                    // the navigation lists none, and `ServedApis` below names
                    // none: the route guard refuses such a request.
                    let accessCtx =
                        AccessContext.tryResolve ctx.RequestServices
                        |> Option.defaultWith (fun () -> AccessContext.unresolved "PlatformApiHandler")

                    // Team-mode onboarding: a freshly-signed-up user has
                    // no active team yet. Every team-scoped API call
                    // would fail with `NoActiveTeam`, so reporting
                    // non-team modules as accessible would be a confusing
                    // click-then-error UX. Return an empty `Accessible`
                    // (but still report `Managed`) — the client hides
                    // server-managed modules the caller can't access,
                    // leaving the auto-injected TeamManager entry visible
                    // until they join or create a team. Applies to both
                    // `Team` and `MultiTeam` since both share the
                    // team-scope shape.
                    let noActiveTeamInTeamMode =
                        DeploymentConfig.hasTeamScope config && accessCtx.TeamId.IsNone

                    // Platform admins bypass the team-mode blanket-hide;
                    // the platform role is the principal's.
                    let isPlatformAdmin = AccessContext.canModifyPlatformConfig accessCtx

                    // Resolve the module-visibility profile and carry it
                    // alongside the RBAC answer, so the shell applies
                    // curation and accessibility from one response (see
                    // `AccessibleModulesResponse`). Skipped entirely on
                    // `NoModuleVisibility`, which is the default: no store
                    // is registered, no blob is read, and the field stays
                    // `None` (GP 11 + GP 13).
                    let! visibility =
                        match config.ModuleVisibility with
                        | NoModuleVisibility -> async { return None }
                        | SurfacingModuleVisibility
                        | EnforcedModuleVisibility ->
                            match ctx.RequestServices.GetService(typeof<IModuleVisibilityStore>) with
                            | :? IModuleVisibilityStore as store ->
                                ModuleVisibilityResolver.resolveFor store config.ModuleNames accessCtx
                            | _ -> async { return None }

                    let response =
                        computeAccessibleModules config accessCtx noActiveTeamInTeamMode isPlatformAdmin
                        |> withVisibilityProfile visibility

                    // The module APIs this caller may use. A
                    // signed-out caller of a deployment that requires sign-in
                    // learns none; nor does any caller of a composition that
                    // registered no answer.
                    let servedApis =
                        if DeploymentConfig.requiresAnyAuth config && AccessContext.isAnonymous accessCtx then
                            None
                        else
                            // The route guard's own predicate, on the principal
                            // the guard reads: navigation exposure is not an
                            // authorization boundary, so it does not filter.
                            let admits moduleName =
                                AccessContext.canAccessModule moduleName accessCtx

                            ServedModuleApis.tryResolve ctx
                            |> Option.bind (ServedModuleApis.answerFor admits)

                    return {
                        response with
                            ServedApis = servedApis
                    }
                }
        })

// ─── DataCatalogApi — data-type enumeration (1 method) ──────────────

/// Build the `DataCatalogApi` handler. Resolves `IDataCatalog` from DI
/// per request so a `ComposeExtensions.ServiceConfig` can swap in a
/// richer implementation without touching this handler.
let dataCatalogApiHandler (_config: ServerConfig) =
    makeApi (fun (ctx: HttpContext) -> {
        GetDataCatalog =
            fun () -> async {
                // Resolves the catalog from DI per request
                // (rather than capturing it in a closure) so a
                // `ComposeExtensions.ServiceConfig` could swap in a
                // richer implementation without touching this handler.
                let catalog = ctx.RequestServices.GetService(typeof<IDataCatalog>) :?> IDataCatalog

                // Per-team availability gate (the tri-state exposure). A data
                // type whose every producing module is `Unavailable` for the
                // caller's team is dropped from the catalog, so the
                // mapping-aware Data Manager never offers it as a target.
                // Orphan types (no producers) and types with at least one
                // available producer survive. `ModuleExposure` is empty for
                // non-team subjects, so this is a no-op outside team scope.
                let accessCtx =
                    AccessContext.tryResolve ctx.RequestServices
                    |> Option.defaultWith (fun () -> AccessContext.unresolved "PlatformApiHandler")

                let! types = catalog.ListTypes()

                let! entries =
                    types
                    |> List.map (fun info -> async {
                        let! producers = catalog.GetProducers info.Id

                        return ({ Info = info; Producers = producers }: DataManagementTypes.DataTypeCatalogEntry)
                    })
                    |> Async.Parallel

                let visible =
                    entries
                    |> Array.filter (fun entry ->
                        List.isEmpty entry.Producers
                        || entry.Producers
                           |> List.exists (fun m -> AccessContext.isModuleAvailable m accessCtx))

                return ({ Types = visible |> Array.toList }: DataManagementTypes.DataCatalogResponse)
            }
    })