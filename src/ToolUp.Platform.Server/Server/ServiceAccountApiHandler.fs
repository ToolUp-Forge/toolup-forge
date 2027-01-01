// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Scope.ServiceAccountApiHandler

open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Remoting.Server

// ─── IServiceAccountApi handler ──────────────────────────────────────
//
// The admin surface behind `ServiceAccountUI`. Resolves
// `IServiceAccountStore`, `ITeamStore` and `AccessContext` from
// per-request DI, mirroring `WebhookApiHandler`.
//
// Three gates, applied in this order, on EVERY method, and a fourth on the
// four that put permissions into use:
//
//   1. **Not a machine caller.** A `ClaimBearer` subject is refused
//      outright — reads included. A validated service-account token
//      resolves to `ClaimBearer`, so without this a machine credential
//      could mint further credentials or widen its own account's
//      permissions, and a credential that can rewrite its own scope is
//      not scoped. This is enforced here rather than by an attribute
//      because no shipped auth attribute expresses "authenticated human
//      only" — `[<TenantScoped>]` classifies the method for the
//      remoting dispatcher and admits claim-bearers.
//
//      Share-link bearers are refused by the same rule, which is correct
//      for a different reason: a share token's authority is bounded to
//      its own resource, and account administration is not it.
//
//   2. **Scope resolved server-side.** No method takes a scope
//      parameter; the scope comes from `AccessContext.configScope`, and
//      the store refuses an account whose own `ScopeId` disagrees. A
//      caller cannot name another tenant's scope because there is
//      nowhere to name it (GP 4).
//
//   3. **Owner/Admin in team scope.** `TeamRoles.canWriteTeamConfig`,
//      the same gate `WebhookApiHandler` and `ConfigHandler` apply —
//      and applied to READS as well as writes, which is the deliberate
//      difference from those two. A token list is a map of a tenant's
//      machine integrations and their expiry dates; that is
//      administrative reconnaissance, not team-visible configuration.
//      Outside team scope (a personal deployment) the caller owns the
//      scope outright and the gate is a no-op, exactly as it is there.
//
//   4. **An account stays within the caller's own permissions.** A token
//      acts with what its account declares, so an admin restricted from a
//      module could otherwise reach it through an account. Creating an
//      account and replacing its permissions are bounded by the set the
//      call names; minting a token and re-enabling an account, by the set
//      the account already declares. `notHeldBy` states what a caller
//      holds. The whole set is bounded, not the change, so an admin who
//      cannot reach a module cannot re-declare it either; they can still
//      drop it, revoke a token, or disable the account. Minting and
//      re-enabling are decided on the account the write itself reads, where
//      the store offers `IGuardedServiceAccountStore`.
//
// Gate 4 refuses with HTTP 403: it raises `PermissionsNotHeldException`,
// which `answerRefusal`, the error handler on this API's mount, answers.
// Every other error is returned as `Result<_, string>` with an
// operator-readable message. The store's typed `ServiceAccountError` is
// mapped at the boundary rather than leaked: an admin needs "no such
// account", not a DU case name, and the token-path cases never reach this
// API at all (they belong to the middleware).

let private describe (err: ServiceAccountError) : string =
    match err with
    | ServiceAccountError.Malformed -> "The token string is not in the expected format."
    | ServiceAccountError.NotFound -> "No such token in this scope."
    | ServiceAccountError.InvalidSecret -> "The presented token secret did not match."
    | ServiceAccountError.Expired -> "That token has expired."
    | ServiceAccountError.RevokedToken -> "That token has already been revoked."
    | ServiceAccountError.AccountDisabled -> "That service account is disabled. Re-enable it before minting tokens."
    | ServiceAccountError.AccountNotFound -> "No such service account in this scope."
    | ServiceAccountError.NoPermissionsDeclared ->
        "A service account must declare at least one module permission — an empty set would grant unrestricted access."
    | ServiceAccountError.ScopeMismatch -> "No such service account in this scope."
    | ServiceAccountError.StorageFailed msg -> $"The service-account store could not complete the operation: {msg}"

/// The platform's write surfaces (`WriteGate.Surface`), read off the module
/// that declares them, so a surface added there is known here without a second
/// list to keep.
let private platformSurfaces: Set<string> =
    typeof<WriteGate.Refusal>.DeclaringType.GetNestedType(nameof WriteGate.Surface).GetFields()
    |> Array.filter _.IsLiteral
    |> Array.map (fun surface -> string (surface.GetRawConstantValue()))
    |> Set.ofArray

/// The permissions in `requested` that `access` does not hold.
///
/// A platform administrator is not bounded by a team's module permissions.
/// Anyone else holds what `AccessContext.hasPermission` says: everything in a
/// team that never configured permissions, otherwise what the team granted.
///
/// A platform write surface is not a module: a person writes through it by team
/// role, the role gate 3 has already required. Unless the caller's permissions
/// name the surface, they hold `Write` on it. Every other name is a module,
/// whatever it starts with.
let private notHeldBy
    (access: AccessContext)
    (requested: Map<string, ModulePermission list>)
    : (string * ModulePermission) list =
    let holds (moduleName: string) (permission: ModulePermission) =
        AccessContext.hasPermission moduleName permission access
        || (platformSurfaces.Contains moduleName
            && (ModulePermissions.tryFind moduleName access.ModulePermissions).IsNone
            && ModulePermission.implies ModulePermission.Write permission)

    if AccessContext.canModifyPlatformConfig access then
        []
    else
        [
            for KeyValue(moduleName, permissions) in requested do
                for permission in permissions do
                    if not (holds moduleName permission) then
                        moduleName, permission
        ]

/// Gate 4's refusal. `act` completes "You can only … permissions you hold
/// yourself"; `notHeld` is what the caller lacks. Its own type, so the mount
/// answers 403 to this refusal and never to a fault that merely looks like one.
type internal PermissionsNotHeldException(act: string, notHeld: (string * ModulePermission) list) =
    inherit
        System.Exception(
            let named =
                notHeld
                |> List.map (fun (moduleName, permission) -> $"{ModulePermission.toToken permission} on '{moduleName}'")
                |> String.concat ", "

            $"You can only {act} permissions you hold yourself. You do not hold {named}."
        )

/// The error handler this API is mounted with: gate 4's refusal is a 403
/// carrying its message, and anything else is a fault, answered 500 with
/// nothing of the exception.
let internal answerRefusal (ex: exn) (_: RouteInfo<HttpContext>) : ErrorResult =
    match ex with
    | :? PermissionsNotHeldException -> ErrorResult.Propagate(Errors.refusal StatusCodes.Status403Forbidden ex.Message)
    | _ -> ErrorResult.Ignore

/// How many times one mint or re-enable is checked and attempted while other
/// administrators keep changing the account under it.
[<Literal>]
let private MaxGuardedAttempts = 4

let serviceAccountApi (ctx: HttpContext) : IServiceAccountApi =
    let store =
        match ctx.RequestServices.GetService(typeof<IServiceAccountStore>) with
        | :? IServiceAccountStore as s -> Some s
        | _ -> None

    let accessContext =
        AccessContext.tryResolve ctx.RequestServices
        |> Option.defaultWith (fun () -> AccessContext.unresolved "ServiceAccountApiHandler")

    /// Gates 1 + 3, and the scope resolution of gate 2. Every method
    /// body runs through this, so there is exactly one place the policy
    /// is stated and no method can be added that quietly skips it.
    let authorised (f: IServiceAccountStore -> string -> Async<Result<'T, string>>) : Async<Result<'T, string>> = async {
        match store with
        | None -> return Error "Service accounts are not enabled in this deployment."
        | Some s ->
            match accessContext.Subject with
            | ClaimBearer _ ->
                // Gate 1 — the load-bearing one. See the preamble.
                return
                    Error
                        "Service accounts cannot be managed with a token credential. Sign in as a team owner or admin."
            | AnonymousSession _ -> return Error "Sign in to manage service accounts."
            | subject ->
                match AccessContext.configScope accessContext with
                | None -> return Error "Service accounts require a persistent scope. Sign in or join a team."
                | Some scope ->
                    match subject with
                    | TeamMember(_, teamId) ->
                        match ctx.RequestServices.GetService(typeof<ITeamStore>) with
                        | :? ITeamStore as teams ->
                            match!
                                TeamAuthority.require
                                    teams
                                    TeamAuthority.AdminBypass.MembershipOnly
                                    accessContext
                                    (TeamId teamId)
                                    TeamRoles.canWriteTeamConfig
                            with
                            | Ok _ -> return! f s scope.ScopeId
                            | Error refusal ->
                                return
                                    Error(TeamAuthority.describe "owners and admins" "manage service accounts" refusal)
                        | _ -> return Error "Team management is not available in this deployment."
                    | _ ->
                        // Personal / non-team scope: the caller owns the
                        // scope outright, so there is no role to check.
                        return! f s scope.ScopeId
    }

    /// Gate 4 over `permissions`.
    let requireHeld (act: string) (permissions: Map<string, ModulePermission list>) : unit =
        match notHeldBy accessContext permissions with
        | [] -> ()
        | notHeld -> raise (PermissionsNotHeldException(act, notHeld))

    /// `authorised`, then gate 4 over the permissions the call would grant.
    let authorisedToGrant
        (permissions: Map<string, ModulePermission list>)
        (f: IServiceAccountStore -> string -> Async<Result<'T, string>>)
        : Async<Result<'T, string>> =
        authorised (fun store scopeId ->
            requireHeld "grant a service account" permissions
            f store scopeId)

    /// `authorised`, then gate 4 over the permissions the account declares.
    /// `guarded` acts only while the account declares what was checked, and
    /// otherwise answers the account it found, which is checked in its turn.
    /// A store without the guarded writes is checked and then acted on with
    /// `unguarded`.
    let authorisedToUse
        (act: string)
        (accountId: string)
        (guarded:
            IGuardedServiceAccountStore
                -> string
                -> Map<string, ModulePermission list>
                -> Async<Result<Result<'T, ServiceAccount>, ServiceAccountError>>)
        (unguarded: IServiceAccountStore -> string -> Async<Result<'T, ServiceAccountError>>)
        : Async<Result<'T, string>> =
        authorised (fun store scopeId -> async {
            let rec attempt (remaining: int) (account: ServiceAccount) = async {
                requireHeld act account.Permissions

                match store with
                | :? IGuardedServiceAccountStore when remaining = 0 ->
                    return
                        Error
                            "The service account's permissions kept changing while this was being done. Nothing was changed; try again."
                | :? IGuardedServiceAccountStore as guardedStore ->
                    match! guarded guardedStore scopeId account.Permissions with
                    | Ok(Ok value) -> return Ok value
                    | Ok(Error changed) -> return! attempt (remaining - 1) changed
                    | Error e -> return Error(describe e)
                | _ ->
                    let! result = unguarded store scopeId
                    return result |> Result.mapError describe
            }

            match! store.Get(scopeId, accountId) with
            | Error e -> return Error(describe e)
            | Ok account -> return! attempt MaxGuardedAttempts account
        })

    let actor = accessContext.UserId

    let toResult (mapper: 'a -> 'b) (r: Result<'a, ServiceAccountError>) : Result<'b, string> =
        match r with
        | Ok v -> Ok(mapper v)
        | Error e -> Error(describe e)

    {
        ListAccounts =
            fun () ->
                authorised (fun store scopeId -> async {
                    let! accounts = store.List scopeId
                    return Ok accounts
                })

        CreateAccount =
            fun request ->
                authorisedToGrant request.Permissions (fun store scopeId -> async {
                    let! result =
                        store.Create {
                            DisplayName = request.DisplayName
                            ScopeId = scopeId
                            Permissions = request.Permissions
                            CreatedBy = actor
                        }

                    return toResult id result
                })

        SetAccountStatus =
            fun (accountId, status) ->
                let setStatus (store: IServiceAccountStore) scopeId =
                    store.SetStatus(scopeId, accountId, status, UserId actor)

                match status with
                | ServiceAccountStatus.Active ->
                    authorisedToUse
                        "enable a service account that declares"
                        accountId
                        (fun store scopeId declared ->
                            store.EnableIfDeclared(scopeId, accountId, declared, UserId actor))
                        setStatus
                | ServiceAccountStatus.Disabled ->
                    authorised (fun store scopeId -> async {
                        let! result = setStatus store scopeId
                        return toResult id result
                    })

        SetAccountPermissions =
            fun (accountId, permissions) ->
                authorisedToGrant permissions (fun store scopeId -> async {
                    let! result = store.SetPermissions(scopeId, accountId, permissions, UserId actor)
                    return toResult id result
                })

        ListTokens =
            fun accountId ->
                authorised (fun store scopeId -> async {
                    // Read the account first so a caller cannot use the
                    // token listing to probe which account ids exist in
                    // ANOTHER scope: the store's `ListTokens` filters by
                    // scope and would simply return `[]`, which is
                    // indistinguishable from "an account with no tokens".
                    match! store.Get(scopeId, accountId) with
                    | Error e -> return Error(describe e)
                    | Ok _ ->
                        let! tokens = store.ListTokens(scopeId, accountId)
                        return Ok(tokens |> List.map ServiceAccountTokenView.ofRecord)
                })

        MintToken =
            fun request -> async {
                let mintIn scopeId : ServiceAccountTokenMintRequest = {
                    AccountId = request.AccountId
                    ScopeId = scopeId
                    DisplayName = request.DisplayName
                    IssuedBy = actor
                    ExpiresAt = request.ExpiresAt
                }

                let! result =
                    authorisedToUse
                        "mint a token for a service account that declares"
                        request.AccountId
                        (fun store scopeId declared -> store.MintTokenIfDeclared(mintIn scopeId, declared))
                        (fun store scopeId -> store.MintToken(mintIn scopeId))

                return
                    result
                    |> Result.map (fun minted -> {
                        Secret = minted.Secret
                        Token = ServiceAccountTokenView.ofRecord minted.Record
                    })
            }

        RevokeToken =
            fun tokenId ->
                authorised (fun store scopeId -> async {
                    let! result = store.RevokeToken(scopeId, tokenId, UserId actor)
                    return toResult id result
                })
    }