// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Scope.Teams.TeamInvitationHandler

open System
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope

// ─── Phase 3d — team-invitation handler ──────────────────────────────
//
// Constructs an `ITeamInviteApi` per request, gating each operation on
// the caller's role and threading the invite-specific claim payload
// (role + email hint) through the share-token substrate's
// `AttributedHandle` field.
//
// The share-token substrate already enforces:
//   * Signature validation
//   * Expiry / revocation / use-limit gates
//   * Per-scope persistence + listing
//
// This handler adds:
//   * `ResourceKind = "platform.team_invite"` discrimination
//   * Role + email-hint carriage via `AttributedHandle`
//   * `ITeamStore.AddMember` invocation on acceptance
//   * Audit emission for the five `TeamInvite*` lifecycle events
//   * `Owner`/`Admin` gating on issue / revoke / list
//   * `Owner`-role refusal at issue time (ownership transfer is a
//     separate Phase 5f surface, not a delegation flow)

// ─── AttributedHandle carrier ────────────────────────────────────────
//
// The role + optional email hint ride as a simple delimited string in
// the substrate's free-form `AttributedHandle` field:
//
//     "<role>|<emailHint?>"      e.g. "Member|alice@example.com"
//                                or   "Admin|"
//
// Plain-text was chosen over JSON for round-trip stability — the
// substrate's blob serialiser is `FableConverters`, which can
// interact awkwardly with JSON nested inside a `string option` field
// across the writeback-on-MarkUsed path. The simple format is
// trivially round-trippable through any serialiser.

let private serialiseAttribution (role: TeamRole) (emailHint: string option) : string =
    sprintf "%s|%s" (TeamRoles.displayName role) (emailHint |> Option.defaultValue "")

let private parseRole (s: string) : TeamRole option =
    match s with
    | "Owner" -> Some Owner
    | "Admin" -> Some Admin
    | "Member" -> Some Member
    | _ -> None

let private parseAttribution (claim: ShareTokenClaim) : Result<TeamRole * string option, string> =
    match claim.AttributedHandle with
    | None -> Error "Invitation token is missing its role attribution."
    | Some raw ->
        match raw.IndexOf('|') with
        | -1 ->
            // No pipe — treat the entire string as the role (compat
            // with future shorter serialisations).
            match parseRole raw with
            | Some role -> Ok(role, None)
            | None -> Error "Invitation token carries an unknown role value."
        | i ->
            let rolePart = raw.Substring(0, i)
            let hintPart = raw.Substring(i + 1)

            let emailHint =
                if String.IsNullOrEmpty hintPart then
                    None
                else
                    Some hintPart

            match parseRole rolePart with
            | Some role -> Ok(role, emailHint)
            | None -> Error "Invitation token carries an unknown role value."

// ─── Helpers ────────────────────────────────────────────────────────

/// The caller's `AccessContext`, or — the context of a request
/// with no resolved principal, which grants nothing.
let private resolveAccessContext (ctx: HttpContext) : AccessContext =
    AccessContext.tryResolve ctx.RequestServices
    |> Option.defaultWith (fun () -> AccessContext.unresolved "TeamInvitationHandler")

/// The deployment's pending-invite store, when one is composed. Every
/// method that reads or writes pending invites resolves it through here, so
/// an absent store is a refusal (or, for a best-effort read, no live
/// entries), never a null dereference.
let private pendingInviteStore (ctx: HttpContext) : IPendingInviteStore option =
    match ctx.RequestServices.GetService(typeof<IPendingInviteStore>) with
    | :? IPendingInviteStore as store -> Some store
    | _ -> None

let private noPendingInviteStore =
    "This deployment has no pending-invite store composed."

/// The share-token store scope a team's invitations live under. NOT its
/// audit stream key: audit rows go through `AuditScope.team`.
let private teamScopeId (teamId: string) : string =
    ScopeKey.container (ScopeKey.Team(TeamId teamId))

let private buildInviteUrl (publicBaseUrl: string option) (token: string) : Result<string, string> =
    match publicBaseUrl with
    | Some baseUrl -> Ok(sprintf "%s/invite/%s" (baseUrl.TrimEnd('/')) token)
    | None ->
        Error
            "ServerConfig.PublicBaseUrl is not configured — cannot build an invitation URL. \
             Set it to the deployment's public origin (e.g. https://app.example.com) and retry."

let private projectSummary (claim: ShareTokenClaim) : TeamInviteSummary option =
    match parseAttribution claim with
    | Error _ -> None
    | Ok(role, emailHint) ->
        let remaining =
            match claim.UseLimit with
            | Some limit -> max 0 (limit - claim.UsedCount)
            | None -> Int32.MaxValue

        Some {
            TokenId = claim.TokenId
            TeamId = claim.ResourceId
            Role = role
            InviterUserId = claim.IssuedBy
            EmailHint = emailHint
            ExpiresAt = claim.ExpiresAt.UtcDateTime
            RemainingUses = remaining
            Revoked = claim.Revoked
        }

// ─── Phase 247 — once-per-process directory-absent signal ────────────
//
// The opportunistic-email branch below silently falls through when no
// `IUserDirectory` is registered (the "operator tells the invitee out of
// band" posture). A deployment that *started* with a directory and lost
// the wiring is otherwise undiagnosable from the invite path. Emit one
// structured `Warn` the first time the skip fires per process — bounded
// to once so a busy team doesn't flood the log on every invite. The
// preflight `InviteEmailCapabilityValidator` is the primary signal; this
// is the runtime backstop for the lose-the-wiring-after-boot case.
//
// A plain `bool ref` toggled non-atomically is the lightest once-guard;
// a benign race at process start logs the Warn at most twice, which is
// acceptable for a diagnostic (no correctness dependency).
let private directoryAbsentWarned = ref false

// ─── Pending-invite consumption core ────────────────────────────────
//
// Phase 548 moved this above `teamInvitationApi` (it used to sit at the
// foot of the file) so the on-demand `CheckMyInvites` surface can call
// it — F# resolves top-down within a compilation unit, and the two
// triggers must funnel into ONE consumption function rather than two
// copies that drift. Nothing about the function itself changed.

/// Helper used by `ScopeResolutionMiddleware` (and any other
/// scope-resolution path that gets a freshly-authenticated user) to
/// drain a pending email-keyed invitation and apply it. Returns the
/// consumed entry on success so the caller can refresh in-memory
/// caches; `None` when no pending entry matches the email or the
/// match expired. Safe to call on every sign-in resolve — the default
/// `InMemoryPendingInviteStore` is bounded by its 30-second in-memory
/// cache, and the eventual `BlobPendingInviteStore` (Phase 9c half-2
/// follow-up) accepts the per-call substrate round-trip in exchange
/// for multi-instance correctness.
///
/// Phase 548 — also the core of `ITeamInviteApi.CheckMyInvites`, the
/// on-demand trigger an already-signed-in invitee can fire from the
/// no-active-team landing without waiting for the middleware's
/// session-window approximation. Both callers reach this same
/// function; it is idempotent by construction (the store consume is
/// atomic with the read, and an already-a-member caller short-circuits
/// on the `GetMemberRole` branch below), so a second trigger is a
/// no-op rather than a double-join.
///
/// On `AddMember` failure the pending entry is still consumed
/// (single-shot semantics — `TryConsumeForEmail` removes it atomically
/// with the read) but a `TeamInviteAcceptedFromPendingFailed` audit
/// event is emitted carrying the failure reason. Without this, a
/// transient store glitch would silently drop the invitation with no
/// trace; the audit row gives operators a fix-forward signal.
///
/// On store-level failure (the `IPendingInviteStore` itself returns
/// `Error` — substrate unreachable, optimistic-concurrency exhaustion
/// on the future ETag impl), this function returns `None`. The pending
/// entry is left in place for the next sign-in resolve to retry; no
/// audit emission because nothing was consumed. Callers treat this
/// as "no pending match", same as the no-entry case.
let tryConsumePendingForUser
    (pendingStore: IPendingInviteStore)
    (teamStore: ITeamStore)
    (auditLog: IAuditLog)
    (user: AuthenticatedUser)
    : Async<PendingInviteByEmail option> =
    async {
        match user.Email with
        | None -> return None
        | Some email ->
            match! pendingStore.TryConsumeForEmail email with
            | Error _ -> return None
            | Ok None -> return None
            | Ok(Some entry) ->
                // Skip if already a member — substrate state is the
                // source of truth, the pending row is a hint.
                let! existing = teamStore.GetMemberRole(TeamId entry.TeamId, user.UserId)

                match existing with
                | Some _ ->
                    // Already a member but possibly stranded with no
                    // active-team pointer (pre-fix add paths never set
                    // it). Heal on the sign-in resolve — only writes
                    // when the pointer is unset.
                    do! ActiveTeamPolicy.ensureActiveTeam teamStore (user.UserId) (TeamId entry.TeamId)
                    return Some entry
                | None ->
                    match! teamStore.AddMember(TeamId entry.TeamId, user.UserId, entry.Role) with
                    | Error reason ->
                        do!
                            auditLog.Record(
                                AuditScope.team (TeamId entry.TeamId),
                                AuditSubject.TeamAudit(user.UserId, TeamId entry.TeamId),
                                TeamInviteAcceptedFromPendingFailed {
                                    TeamId = TeamId entry.TeamId
                                    InviteeUserId = user.UserId
                                    InviteeEmail = email
                                    InviterUserId = UserId entry.InviterUserId
                                    Role = entry.Role
                                    Reason = reason
                                }
                            )
                            |> AuditRow.orRefuse

                        return Some entry
                    | Ok() ->
                        // First-team-becomes-active — same policy as
                        // the interactive accept path above.
                        do! ActiveTeamPolicy.ensureActiveTeam teamStore (user.UserId) (TeamId entry.TeamId)

                        do!
                            auditLog.Record(
                                AuditScope.team (TeamId entry.TeamId),
                                AuditSubject.TeamAudit(user.UserId, TeamId entry.TeamId),
                                TeamInviteAcceptedFromPending {
                                    TeamId = TeamId entry.TeamId
                                    InviteeUserId = user.UserId
                                    InviteeEmail = email
                                    InviterUserId = UserId entry.InviterUserId
                                    Role = entry.Role
                                }
                            )
                            |> AuditRow.orRefuse

                        return Some entry
    }

// ─── Invitation-link redemption core ────────────────────────────────

/// The invitee-facing sentence for a share-token refusal on an invitation.
let private describeInviteRefusal (err: ShareTokenError) : string =
    match err with
    | ShareTokenError.Malformed
    | ShareTokenError.InvalidSignature
    | ShareTokenError.NotFound -> "This invitation link is invalid."
    | ShareTokenError.Expired -> "This invitation has expired."
    | ShareTokenError.RevokedToken -> "This invitation has been revoked."
    | ShareTokenError.UseLimitExceeded -> "This invitation has been used."
    // Never raised by Validate or MarkUsed (the limiter gate is applied at
    // submit-time on the publishable-forms path); kept so the match stays
    // exhaustive.
    | ShareTokenError.RateLimited -> "This invitation link is invalid."
    | ShareTokenError.StorageFailed s -> sprintf "Invitation lookup failed: %s" s

/// Validate an invitation link token without redeeming it: the signature,
/// existence, expiry, revocation and use-limit gates of the share-token
/// store, then the team-invitation kind and its role attribution. Returns
/// the claim and the role it grants.
let validateInviteToken
    (shareTokenStore: IShareTokenStore)
    (token: string)
    : Async<Result<ShareTokenClaim * TeamRole, string>> =
    async {
        match! shareTokenStore.Validate token with
        | Error err -> return Error(describeInviteRefusal err)
        | Ok claim when claim.ResourceKind <> TeamInviteTypes.ResourceKind ->
            return Error "This link is not a team invitation."
        | Ok claim -> return parseAttribution claim |> Result.map (fun (role, _emailHint) -> claim, role)
    }

/// The two audit rows of a redeemed invitation.
let private recordRedemption
    (auditLog: IAuditLog)
    (subject: AuditSubject)
    (claim: ShareTokenClaim)
    (role: TeamRole)
    (invitee: UserId)
    (remainingUses: int)
    : Async<unit> =
    async {
        let teamId = TeamId claim.ResourceId

        do!
            auditLog.Record(
                AuditScope.team teamId,
                subject,
                TeamInviteAccepted {
                    TeamId = teamId
                    TokenId = claim.TokenId
                    InviteeUserId = invitee
                    InviterUserId = UserId claim.IssuedBy
                    Role = role
                }
            )
            |> AuditRow.orRefuse

        do!
            auditLog.Record(
                AuditScope.team teamId,
                subject,
                TeamInviteRedeemed {
                    TeamId = teamId
                    TokenId = claim.TokenId
                    RemainingUses = remainingUses
                }
            )
            |> AuditRow.orRefuse
    }

/// Admit `invitee` to the link's team: consume ONE use of the link first,
/// and add the member only when the consume succeeded. The store's
/// `MarkUsed` is an atomic increment, so of N redemptions racing the last
/// use exactly one proceeds, and a store that cannot consume (a refusal or
/// a storage fault) admits nobody: there is no check-then-mark fallback.
/// When the add fails after a successful consume, the use stays spent —
/// `IShareTokenStore` has no rollback, and returning a use would be a
/// second write that can itself race; a link spent without a member
/// fails closed, and the issuer re-issues.
let private admitThroughLink
    (shareTokenStore: IShareTokenStore)
    (teamStore: ITeamStore)
    (auditLog: IAuditLog)
    (subject: AuditSubject)
    (claim: ShareTokenClaim)
    (role: TeamRole)
    (invitee: UserId)
    : Async<Result<unit, string>> =
    async {
        let teamId = TeamId claim.ResourceId

        match! shareTokenStore.MarkUsed(teamScopeId claim.ResourceId, claim.TokenId) with
        | Error err -> return Error(describeInviteRefusal err)
        | Ok() ->
            match! teamStore.AddMember(teamId, invitee, role) with
            | Error msg -> return Error(sprintf "Could not add you to the team: %s" msg)
            | Ok() ->
                do! ActiveTeamPolicy.ensureActiveTeam teamStore invitee teamId

                let remaining =
                    match claim.UseLimit with
                    | Some limit -> max 0 (limit - claim.UsedCount - 1)
                    | None -> 0

                do! recordRedemption auditLog subject claim role invitee remaining
                return Ok()
    }

/// Redeem an invitation link for a principal it admits for the first time
/// (a passkey enrolment, where possession of the link is the only proof
/// the enrollee has). The token is re-validated, ONE use is consumed
/// before anything else — the store's increment is atomic, so of two
/// redemptions racing the last use exactly one proceeds — and only then
/// is `invitee` added to the team with the invited role, its first team
/// made active, and the redemption audited.
let redeemInviteForNewPrincipal
    (shareTokenStore: IShareTokenStore)
    (teamStore: ITeamStore)
    (auditLog: IAuditLog)
    (token: string)
    (invitee: UserId)
    : Async<Result<unit, string>> =
    async {
        match! validateInviteToken shareTokenStore token with
        | Error e -> return Error e
        | Ok(claim, role) ->
            return!
                admitThroughLink
                    shareTokenStore
                    teamStore
                    auditLog
                    (AuditSubject.fromSubject (Subject.AuthenticatedUser invitee.Value))
                    claim
                    role
                    invitee
    }

// ─── Per-request API construction ───────────────────────────────────

let teamInvitationApi
    (shareTokenStore: IShareTokenStore)
    (teamStore: ITeamStore)
    (auditLog: IAuditLog)
    (config: ServerConfig)
    (ctx: HttpContext)
    : ITeamInviteApi =
    let access = resolveAccessContext ctx

    {
        IssueInvite =
            fun req -> async {
                if req.Role = Owner then
                    return
                        Error
                            "Owner role cannot be granted via an invitation. \
                             Use the team ownership-transfer flow instead."
                else
                    match!
                        TeamAuthority.require
                            teamStore
                            TeamAuthority.AdminBypass.MembershipOnly
                            access
                            (TeamId req.TeamId)
                            TeamRoles.canManageMembers
                    with
                    | Error refusal ->
                        return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                    | Ok _ ->
                        let expiresIn = req.ExpiresIn |> Option.defaultValue TeamInviteTypes.DefaultExpiry
                        let expiresAt = DateTimeOffset.UtcNow.Add expiresIn

                        let maxUses =
                            req.MaxUses
                            |> Option.filter (fun n -> n > 0)
                            |> Option.defaultValue TeamInviteTypes.DefaultMaxUses

                        let issueRequest: ShareTokenIssueRequest = {
                            ScopeId = teamScopeId req.TeamId
                            ResourceKind = TeamInviteTypes.ResourceKind
                            ResourceId = req.TeamId
                            AttributedHandle = Some(serialiseAttribution req.Role req.EmailHint)
                            IssuedBy = access.UserId
                            ExpiresAt = Some expiresAt
                            UseLimit = Some(Some maxUses)
                            RateLimit = None
                        }

                        match! shareTokenStore.Issue issueRequest with
                        | Error err -> return Error(sprintf "Could not issue invitation: %A" err)
                        | Ok token ->
                            match buildInviteUrl config.PublicBaseUrl token.Token with
                            | Error msg -> return Error msg
                            | Ok url ->
                                let payload: TeamInviteIssuedPayload = {
                                    TeamId = TeamId req.TeamId
                                    TokenId = token.Claim.TokenId
                                    InviterUserId = UserId access.UserId
                                    Role = req.Role
                                    EmailHint = req.EmailHint
                                    ExpiresAt = expiresAt.UtcDateTime
                                    MaxUses = maxUses
                                }

                                do!
                                    auditLog.Record(
                                        AuditScope.team (TeamId req.TeamId),
                                        AuditSubject.fromSubject access.Subject,
                                        TeamInviteIssued payload
                                    )
                                    |> AuditRow.orRefuse

                                return
                                    Ok {
                                        InviteUrl = url
                                        TokenId = token.Claim.TokenId
                                    }
            }

        AcceptInvite =
            fun token -> async {
                if AccessContext.isAnonymous access then
                    return Error "You must sign in before accepting an invitation."
                else
                    match! validateInviteToken shareTokenStore token with
                    | Error message -> return Error message
                    | Ok(claim, role) ->
                        let teamId = claim.ResourceId
                        let invitee = UserId access.UserId

                        // Already-member is a benign success — the
                        // recipient may have followed the link a
                        // second time. Nothing is admitted, so no
                        // use is consumed and no redemption audited.
                        // Everyone else consumes a use BEFORE the add.
                        let! admitted = async {
                            match! teamStore.GetMemberRole(TeamId teamId, invitee) with
                            | Some _ ->
                                // First-team-becomes-active: heals an
                                // already-member whose pointer is unset.
                                do! ActiveTeamPolicy.ensureActiveTeam teamStore invitee (TeamId teamId)
                                return Ok()
                            | None ->
                                return!
                                    admitThroughLink
                                        shareTokenStore
                                        teamStore
                                        auditLog
                                        (AuditSubject.fromSubject access.Subject)
                                        claim
                                        role
                                        invitee
                        }

                        match admitted with
                        | Error msg -> return Error msg
                        | Ok() ->
                            let! resolvedTeamName = async {
                                match! teamStore.GetTeam(TeamId teamId) with
                                | Some info -> return info.Name
                                | None -> return teamId
                            }

                            return
                                Ok {
                                    TeamId = teamId
                                    TeamName = resolvedTeamName
                                    Role = role
                                }
            }

        RevokeInvite =
            fun tokenId -> async {
                // Resolve the team id from any outstanding claim so
                // the gate can target the right team.
                // Cheap path: try the active team first via the
                // caller's access context.
                let candidates =
                    match access.TeamId with
                    | Some t -> [ t ]
                    | None -> []

                let rec findInTeams remaining = async {
                    match remaining with
                    | [] -> return None
                    | teamId :: rest ->
                        let! list =
                            shareTokenStore.ListByResource(teamScopeId teamId, TeamInviteTypes.ResourceKind, teamId)

                        match list |> List.tryFind (fun c -> c.TokenId = tokenId) with
                        | Some claim -> return Some(teamId, claim)
                        | None -> return! findInTeams rest
                }

                let! initial = findInTeams candidates

                let! resolved = async {
                    match initial with
                    | Some _ -> return initial
                    | None ->
                        // Fall back to walking every team the
                        // caller is a member of. Bounded by the
                        // caller's own membership cardinality.
                        let! callerTeams = teamStore.GetTeamsForUser(UserId access.UserId)

                        return!
                            findInTeams (
                                callerTeams
                                |> List.map _.TeamId
                                |> List.filter (fun id -> not (List.contains id candidates))
                            )
                }

                match resolved with
                | None -> return Error "Invitation not found."
                | Some(teamId, claim) ->
                    match!
                        TeamAuthority.require
                            teamStore
                            TeamAuthority.AdminBypass.MembershipOnly
                            access
                            (TeamId teamId)
                            TeamRoles.canManageMembers
                    with
                    | Error refusal ->
                        return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                    | Ok _ ->
                        match! shareTokenStore.Revoke(teamScopeId teamId, claim.TokenId, UserId access.UserId) with
                        | Error err -> return Error(sprintf "Revoke failed: %A" err)
                        | Ok() ->
                            do!
                                auditLog.Record(
                                    AuditScope.team (TeamId teamId),
                                    AuditSubject.fromSubject access.Subject,
                                    TeamInviteRevoked {
                                        TeamId = TeamId teamId
                                        TokenId = claim.TokenId
                                        ActorUserId = UserId access.UserId
                                    }
                                )
                                |> AuditRow.orRefuse

                            return Ok()
            }

        ListPendingInvites =
            fun teamId -> async {
                match!
                    TeamAuthority.require
                        teamStore
                        TeamAuthority.AdminBypass.MembershipOnly
                        access
                        (TeamId teamId)
                        TeamRoles.canManageMembers
                with
                | Error refusal -> return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                | Ok _ ->
                    let! claims =
                        shareTokenStore.ListByResource(teamScopeId teamId, TeamInviteTypes.ResourceKind, teamId)

                    return Ok(claims |> List.choose projectSummary)
            }

        IssuePendingInviteByEmail =
            fun req -> async {
                if req.Role = Owner then
                    return
                        Error
                            "Owner role cannot be granted via a pending-by-email invitation. \
                             Use the team ownership-transfer flow instead."
                elif System.String.IsNullOrWhiteSpace req.Email then
                    return Error "Email is required for a pending-by-email invitation."
                else
                    match!
                        TeamAuthority.require
                            teamStore
                            TeamAuthority.AdminBypass.MembershipOnly
                            access
                            (TeamId req.TeamId)
                            TeamRoles.canManageMembers
                    with
                    | Error refusal ->
                        return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                    | Ok _ ->
                        let expiresIn = req.ExpiresIn |> Option.defaultValue TeamInviteTypes.DefaultExpiry
                        let expiresAt = DateTime.UtcNow.Add expiresIn

                        let pending: PendingInviteByEmail = {
                            TeamId = req.TeamId
                            Role = req.Role
                            ExpiresAt = expiresAt
                            InviterUserId = access.UserId
                            IssuedAt = DateTime.UtcNow
                        }

                        let! stored = async {
                            match pendingInviteStore ctx with
                            | None -> return Error noPendingInviteStore
                            | Some pendingStore ->
                                let! upserted = pendingStore.Upsert(req.Email, pending)
                                return upserted |> Result.mapError (sprintf "Could not store pending invite: %A")
                        }

                        match stored with
                        | Error err -> return Error err
                        | Ok() ->
                            // 0.5.8 — Diagnostic logging path. Resolve the
                            // SDK logger so each step in the post-Upsert
                            // chain emits a breadcrumb. The 0.5.7 path was
                            // 500ing somewhere between Upsert and the
                            // function-return; the logs identify which
                            // line. Logger resolution falls back to a
                            // throwaway no-op if DI hasn't wired one (test
                            // paths) so logging itself never throws.
                            let logger =
                                match ctx.RequestServices.GetService(typeof<ILogger>) with
                                | :? ILogger as l -> l
                                | _ ->
                                    // No-op fallback for test paths that bypass
                                    // compose-time DI registration. ConsoleLogger
                                    // requires LogLevel + Set<string> args; the
                                    // simpler floor is a synthetic logger that
                                    // swallows every level so logging itself
                                    // never throws.
                                    { new ILogger with
                                        member _.Debug(_: string) = ()
                                        member _.Info(_: string) = ()
                                        member _.Warn(_: string) = ()
                                        member _.Error(_: string, _: exn option) = ()
                                    }

                            let payload: TeamInviteIssuedPayload = {
                                TeamId = TeamId req.TeamId
                                // No token-id for the pending-by-email
                                // flow — the email is the "token". Use a
                                // synthetic prefix so audit consumers can
                                // tell the two flows apart at a glance.
                                TokenId = sprintf "pending:%s" (req.Email.ToLowerInvariant())
                                InviterUserId = UserId access.UserId
                                Role = req.Role
                                EmailHint = Some req.Email
                                ExpiresAt = expiresAt
                                MaxUses = 1
                            }

                            // 0.5.8 — wrap audit-log emission. The
                            // pending-invite store has already accepted
                            // the row, so the user-facing invitation is
                            // durable regardless of audit success. A refused
                            // row is logged and the invite continues —
                            // failing it would be the wrong trade.
                            logger.Info "[invite] audit Record: starting"

                            match!
                                AuditRow.emit
                                    auditLog
                                    (AuditScope.team (TeamId req.TeamId))
                                    (AuditSubject.fromSubject access.Subject)
                                    (TeamInviteIssued payload)
                            with
                            | Ok() -> logger.Info "[invite] audit Record: ok"
                            | Error e ->
                                logger.Error(
                                    sprintf "[invite] audit Record FAILED: %s" (AuditWriteError.describe e),
                                    None
                                )

                            // 0.5.7 — opportunistic invitation email.
                            // Resolves IUserDirectory from DI; when registered
                            // (e.g. ToolUp.AuthProviders.EntraDirectory with
                            // a SenderUserId), sends the invitee a branded
                            // "you've been added to <team>" email. Failure is
                            // non-fatal — the pending-invite store entry is
                            // already written, the invitee can sign in and
                            // pick up the membership without the email; the
                            // operator just has to tell them out of band.
                            // The audit row recording the invite issuance is
                            // also already durable.
                            //
                            // 0.5.8 — each step emits a breadcrumb so the
                            // App Service log identifies the failing line
                            // when the operator reports a 500.
                            logger.Info "[invite] opportunistic email: entering"

                            try
                                match ctx.RequestServices.GetService(typeof<IUserDirectory>) with
                                | :? IUserDirectory as directory ->
                                    logger.Info "[invite] IUserDirectory: resolved"

                                    // Resolve the inviter's display name from the
                                    // directory itself when possible; the invite
                                    // path doesn't otherwise carry one. A single
                                    // SearchUsers call against the inviter's own
                                    // id is cheap (one Graph round-trip) and
                                    // surfaces a friendly From-line in the email.
                                    let! inviterSummary = directory.SearchUsers(access.UserId, 1)
                                    logger.Info(sprintf "[invite] SearchUsers: %A" inviterSummary)

                                    let inviterName =
                                        match inviterSummary with
                                        | Ok(s :: _) -> s.DisplayName
                                        | _ -> None

                                    let! teamLookup = teamStore.GetTeam(TeamId req.TeamId)
                                    logger.Info(sprintf "[invite] GetTeam: %A" teamLookup)

                                    let teamName =
                                        match teamLookup with
                                        | Some t -> t.Name
                                        | None ->
                                            // Race against deletion — fall back to
                                            // the team id so the recipient still
                                            // sees a meaningful identifier rather
                                            // than a blank.
                                            req.TeamId

                                    // The SDK has no consumer-supplied app name
                                    // field on ServerConfig. Walk
                                    // TOOLUP_APP_NAME → request host header →
                                    // "ToolUp" fallback so the email's brand line
                                    // matches whatever the deployment surfaces to
                                    // its users.
                                    // Phase 698 — through the Phase-696
                                    // `ConfigResolution` seam.
                                    let appName =
                                        match ConfigResolution.tryValue ConfigKeys.Names.appName with
                                        | None ->
                                            let host = ctx.Request.Host.Value

                                            if System.String.IsNullOrWhiteSpace host then
                                                "ToolUp"
                                            else
                                                host
                                        | Some n -> n

                                    let redirectUrl =
                                        // Server has no first-class knowledge of
                                        // its public URL; walk the request's
                                        // Origin / scheme+host headers.
                                        let originHeader = ctx.Request.Headers["Origin"].ToString()

                                        if not (System.String.IsNullOrWhiteSpace originHeader) then
                                            originHeader.TrimEnd('/') + "/"
                                        else
                                            let scheme = ctx.Request.Scheme
                                            let host = ctx.Request.Host.Value
                                            sprintf "%s://%s/" scheme host

                                    let notification = {
                                        Email = req.Email
                                        TeamName = teamName
                                        InviterName = inviterName
                                        AppName = appName
                                        RedirectUrl = redirectUrl
                                        Role = req.Role
                                    }

                                    logger.Info "[invite] NotifyInvitation: calling"

                                    // Best-effort. The Error branch carries the
                                    // companion's reason (e.g. "notification
                                    // disabled: SenderUserId not set") which is
                                    // useful for log grepping but not actionable
                                    // at the API layer — the invite is durable
                                    // either way.
                                    let! notifyResult = directory.NotifyInvitation notification
                                    logger.Info(sprintf "[invite] NotifyInvitation: %A" notifyResult)
                                | _ ->
                                    // No directory companion wired — the
                                    // pre-0.5.7 "operator tells the invitee out
                                    // of band" path. The pending invite is
                                    // durable; only the email is skipped.
                                    // Phase 247 — warn once per process so a
                                    // deployment that lost its directory wiring
                                    // is diagnosable from the runtime path too,
                                    // not just preflight.
                                    if not directoryAbsentWarned.Value then
                                        directoryAbsentWarned.Value <- true

                                        logger.Warn
                                            "[invite] team invite-by-email surface invoked but no IUserDirectory companion is registered — the pending invite was recorded (the invitee auto-joins on next sign-in) but NO invitation email was sent. Wire an IUserDirectory (e.g. EntraDirectory) or set ServerConfig.RiskAcknowledgements.AcceptInviteByEmailWithoutDirectory / TOOLUP_ACCEPT_INVITE_BY_EMAIL_WITHOUT_DIRECTORY=1 to acknowledge the out-of-band-notification posture. (Logged once per process.)"
                                    else
                                        logger.Info "[invite] IUserDirectory: not registered (already warned)"
                            with ex ->
                                // Defensive — a Graph 5xx, a Network exception,
                                // a DI surprise — any of these would otherwise
                                // surface to the operator as a failed invite,
                                // which is wrong. The invite succeeded; the
                                // notification didn't. Swallow but log so
                                // the operator can diagnose.
                                logger.Error(
                                    sprintf
                                        "[invite] opportunistic email FAILED: %s | %s | inner=%s"
                                        (ex.GetType().FullName)
                                        ex.Message
                                        (if isNull ex.InnerException then
                                             "<none>"
                                         else
                                             sprintf
                                                 "%s: %s"
                                                 (ex.InnerException.GetType().FullName)
                                                 ex.InnerException.Message),
                                    Some ex
                                )

                            logger.Info "[invite] returning Ok"
                            return Ok()
            }

        ListPendingInvitesByEmail =
            fun teamId -> async {
                match!
                    TeamAuthority.require
                        teamStore
                        TeamAuthority.AdminBypass.MembershipOnly
                        access
                        (TeamId teamId)
                        TeamRoles.canManageMembers
                with
                | Error refusal -> return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                | Ok _ ->
                    match pendingInviteStore ctx with
                    | None -> return Error noPendingInviteStore
                    | Some pendingStore ->
                        match! pendingStore.ListAll() with
                        | Error err -> return Error(sprintf "Could not list pending invites: %A" err)
                        | Ok all -> return Ok(all |> List.filter (fun (_, entry) -> entry.TeamId = teamId))
            }

        RevokePendingInviteByEmail =
            fun email -> async {
                if System.String.IsNullOrWhiteSpace email then
                    return Error "Email is required."
                else
                    match pendingInviteStore ctx with
                    | None -> return Error noPendingInviteStore
                    | Some pendingStore ->
                        match! pendingStore.ListAll() with
                        | Error err -> return Error(sprintf "Could not look up pending invite: %A" err)
                        | Ok all ->
                            let normalised = email.ToLowerInvariant()

                            match all |> List.tryFind (fun (e, _) -> e = normalised) with
                            | None ->
                                // Idempotent — removing an absent entry succeeds.
                                return Ok()
                            | Some(_, entry) ->
                                match!
                                    TeamAuthority.require
                                        teamStore
                                        TeamAuthority.AdminBypass.MembershipOnly
                                        access
                                        (TeamId entry.TeamId)
                                        TeamRoles.canManageMembers
                                with
                                | Error refusal ->
                                    return
                                        Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                                | Ok _ ->
                                    // `NotFound` here is benign — racing
                                    // revokes can drain the entry between
                                    // the ListAll above and the Remove call;
                                    // collapse to success. Other errors
                                    // propagate so the caller can retry.
                                    match! pendingStore.Remove normalised with
                                    | Ok()
                                    | Error PendingInviteStoreError.NotFound ->
                                        let! recorded =
                                            AuditRow.emit
                                                auditLog
                                                (AuditScope.team (TeamId entry.TeamId))
                                                (AuditSubject.fromSubject access.Subject)
                                                (TeamInviteRevoked {
                                                    TeamId = TeamId entry.TeamId
                                                    TokenId = sprintf "pending:%s" normalised
                                                    ActorUserId = UserId access.UserId
                                                })

                                        return recorded |> Result.mapError AuditWriteError.describe
                                    | Error err -> return Error(sprintf "Could not revoke pending invite: %A" err)
            }

        // ─── Phase 547.B — recently-expired invite visibility ─────
        //
        // Reads the `TeamInviteExpired` audit trail the Phase 547.A
        // store hook writes, so the previously-silent lapse is visible
        // in the admin UI with a re-issue affordance. The window bound
        // is on the payload's `ExpiredAt` (when the invite lapsed),
        // not the row's `OccurredAt` (when a sweep noticed) — but the
        // `GetAuditTrail` date range on `OccurredAt` is still a valid
        // pre-filter, because a sweep can only record an expiry AFTER
        // it happened, so every in-window `ExpiredAt` row has an
        // in-window `OccurredAt`.
        ListRecentlyExpiredInvites =
            fun teamId -> async {
                match!
                    TeamAuthority.require
                        teamStore
                        TeamAuthority.AdminBypass.MembershipOnly
                        access
                        (TeamId teamId)
                        TeamRoles.canManageMembers
                with
                | Error refusal -> return Error(TeamAuthority.describe "owners and admins" "manage invitations" refusal)
                | Ok _ ->
                    let now = DateTime.UtcNow
                    let windowStart = now - TeamInviteTypes.ExpiredInviteWindow

                    let! trail =
                        auditLog.GetAuditTrail(
                            AuditScope.team (TeamId teamId),
                            Some(windowStart, now),
                            Some "TeamInviteExpired"
                        )

                    let expired =
                        trail
                        |> List.choose (function
                            // The scope filter already isolates the team;
                            // the TeamId check is belt-and-braces against a
                            // mis-scoped historical row.
                            | TeamInviteExpired p when p.TeamId = teamId && p.ExpiredAt >= windowStart -> Some p
                            | _ -> None)

                    // Exclude emails that hold a live pending entry again —
                    // an already-re-issued invite rendering as "Expired,
                    // re-issue?" would invite a duplicate issue. Best-effort:
                    // a store read failure, or no store composed, degrades to
                    // showing the full expired list rather than failing the
                    // whole view.
                    let! live =
                        match pendingInviteStore ctx with
                        | Some pendingStore -> pendingStore.ListAll()
                        | None -> async.Return(Ok [])

                    let liveEmails =
                        match live with
                        | Ok all ->
                            all
                            |> List.filter (fun (_, entry) -> entry.TeamId = teamId)
                            |> List.map fst
                            |> Set.ofList
                        | Error _ -> Set.empty

                    return
                        expired
                        |> List.filter (fun p -> not (Set.contains (p.InviteeEmail.ToLowerInvariant()) liveEmails))
                        // Most-recent lapse first; one row per email (a
                        // re-issued-then-lapsed-again email keeps only its
                        // latest lapse).
                        |> List.sortByDescending _.ExpiredAt
                        |> List.distinctBy (fun p -> p.InviteeEmail.ToLowerInvariant())
                        |> Ok
            }

        // ─── Phase 548 — on-demand pending-invite consumption ─────
        //
        // The middleware trigger (`ScopeResolutionMiddleware`) fires on
        // the first request of a 20-minute session window, so an
        // invitee who is ALREADY signed in when the invite lands waits
        // out the window — the folk remedy being "sign out and back
        // in". This is the same consumption, on demand. The middleware
        // path is untouched (548.C): both funnel into
        // `tryConsumePendingForUser`, which is idempotent, so the two
        // triggers racing costs nothing.
        //
        // The caller is read from `AccessContext.userOf ctx.Items`
        // — the `AuthenticatedUser` the middleware resolved from the
        // validated principal — never from an argument, which is why
        // the method takes `unit`. The `access.UserId` fallback covers
        // a host that stamped only the id; it carries `Email = None`,
        // so consumption short-circuits to `Ok None` rather than
        // matching some other user's pending entry.
        CheckMyInvites =
            fun () -> async {
                let user =
                    match AccessContext.userOf ctx.Items with
                    | Some u -> u
                    | _ -> {
                        AuthenticatedUser.anonymous with
                            UserId = UserId access.UserId
                      }

                if AuthenticatedUser.isAnonymous user || AccessContext.isAnonymous access then
                    return Error "You must sign in before checking for invitations."
                else
                    match pendingInviteStore ctx with
                    | Some pendingStore ->
                        match! tryConsumePendingForUser pendingStore teamStore auditLog user with
                        | None ->
                            // Nothing pending, an expired entry (the
                            // store hook emitted `TeamInviteExpired` on
                            // its way out), or a momentarily unreachable
                            // store. All three are "ask again later".
                            return Ok None
                        | Some entry ->
                            // `tryConsumePendingForUser` returns the
                            // entry even when the membership write
                            // failed (it consumed the single-shot row
                            // and audited the failure). Confirm the
                            // membership before reporting a join —
                            // echoing a team the caller is not in would
                            // send the client into a switch it cannot
                            // complete, and reporting `Ok None` would
                            // read as "no invitation" after the pending
                            // row had already been destroyed.
                            let! role = teamStore.GetMemberRole(TeamId entry.TeamId, user.UserId)

                            match role with
                            | None ->
                                return
                                    Error
                                        "We found an invitation for you but could not add you to the team. \
                                         Ask a team owner or admin to re-issue it."
                            | Some _ ->
                                match! teamStore.GetTeam(TeamId entry.TeamId) with
                                | Some team -> return Ok(Some team)
                                | None ->
                                    // Membership landed but the team
                                    // record did not read back (deleted
                                    // between the two calls). Rare, and
                                    // recoverable by a reload — say so
                                    // rather than reporting "nothing
                                    // pending".
                                    return
                                        Error
                                            "You were added to a team, but its details could not be loaded. \
                                             Reload the page to continue."
                    | None -> return Error(noPendingInviteStore + " There is nothing to check.")
            }
    }