// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.PublicRendering.ContentPreview

open System
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Primitives
open Giraffe
open Giraffe.ViewEngine
open ToolUp.Platform
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

// ─── Shareable preview links ──────────────────────────────────────────
//
// Reuses the `IShareTokenStore` substrate (the same HMAC-signed,
// scope-bound, TTL'd tokens that gate publishable Forms surveys) to share
// an unpublished page — a Draft awaiting review, or a client-facing page
// kept off the public index — via a token-gated URL without granting full
// auth. The token's claim carries the page slug (`ResourceKind =
// "PublicPage"`, `ResourceId = slug`) and the scope it was minted in; the
// `/preview` route validates it, reads the page in that scope, and renders
// it bypassing the publish-visibility filter — never the page's audience —
// so an editor sees the draft and nobody sees a page its audience refuses.
//
// No token, an invalid / expired token, or no `IShareTokenStore`
// registered → the route declines and the request 404s like any unknown
// path. The page is never reachable without a valid signature (GP 4).

[<Literal>]
let resourceKind = "PublicPage"

/// Name of the role gate a caller must hold to MINT a preview link.
/// Wire-stable, and deliberately the same string the
/// authoring lifecycle registers its approval predicate under — minting
/// a link that bypasses the publish-visibility filter is the same
/// authority as approving a publish, so it is the same gate rather than
/// a second one an operator could forget to configure.
///
/// The name is spelled here rather than referenced because the authoring
/// companion depends on this package, not the other way round; a test
/// pins the two spellings together so they cannot drift. A deployment
/// using a different guard name calls `mintPreviewLinkWithGuard`.
[<Literal>]
let mintGuard = "content:can-approve"

/// The site-relative `/preview` path carrying `token`. The single place
/// the preview URL shape is spelled — every mint path and every doc
/// example goes through it, so there is one preview-link format to
/// match the one validation path below.
let previewPath (token: string) : string =
    sprintf "/preview?token=%s" (Uri.EscapeDataString token)

/// The one `IShareTokenStore.Issue` call behind every preview link.
/// Both `issuePreviewToken` and the role-gated mint surface route
/// through it, so a minted token is — by construction, not
/// by convention — the same token the `/preview` route already
/// validates. There is no second preview-token format.
let private issuePreviewClaim
    (store: IShareTokenStore)
    (scopeId: string)
    (slug: string)
    (issuedBy: string)
    (attributedHandle: string option)
    (ttl: TimeSpan)
    : Async<Result<ShareToken, ShareTokenError>> =
    let request: ShareTokenIssueRequest = {
        ScopeId = scopeId
        ResourceKind = resourceKind
        ResourceId = slug
        AttributedHandle = attributedHandle
        IssuedBy = issuedBy
        ExpiresAt = Some(DateTimeOffset.UtcNow + ttl)
        // `Some None` = explicitly unlimited uses within the TTL
        // (a shared preview link is reloaded many times).
        UseLimit = Some None
        RateLimit = None
    }

    store.Issue request

/// Mint a preview URL for a page slug, valid for `ttl`. The returned
/// `/preview?token=...` path serves the page — including a Draft /
/// unpublished one — gated by the signed token. The token is multi-use
/// within its TTL (a preview link is shared and reloaded).
///
/// This is the unguarded primitive: the caller has already decided the
/// mint is authorised. An admin surface should prefer `mintPreviewLink`,
/// which applies the role gate and returns a typed decline.
let issuePreviewToken
    (store: IShareTokenStore)
    (scopeId: string)
    (slug: string)
    (issuedBy: string)
    (ttl: TimeSpan)
    : Async<Result<string, ShareTokenError>> =
    async {
        match! issuePreviewClaim store scopeId slug issuedBy None ttl with
        | Ok token -> return Ok(previewPath token.Token)
        | Error e -> return Error e
    }

// ─── Role-gated minting ───────────────────────────────────────────────
//
// The admin half of the preview surface. Beside validation and the
// unguarded `issuePreviewToken` primitive, a consumer admin UI needs an
// authorised "Copy preview link" affordance that answers in typed values
// rather than exceptions.

/// Whether `access` may mint a preview link, gated on `guardName`.
///
/// Minting is an authoring authority — a preview link bypasses the
/// publish-visibility filter — so it is granted only where it is stated:
///
/// - a **platform admin** mints;
/// - otherwise the caller must HOLD the `guardName` role, exactly as a
///   page restricted to that role requires (`AudienceGate`): a module
///   permission entry of that name with at least one permission, or an
///   identity-provider role of that name. A deployment that has configured
///   no module permissions grants nobody the role, so its authenticated
///   users do not mint until one is granted;
/// - an **anonymous** caller and a **publication reader** never mint;
/// - a **share-token bearer** never mints, even though it is a resolved,
///   non-anonymous subject. A preview link that could mint further
///   preview links would let a leaked link extend its own reach
///   indefinitely and re-attribute itself; the claim's authority is to
///   READ the one resource it names (GP 4).
let canMintPreviewLinkWithGuard (guardName: string) (access: AccessContext) : bool =
    not (AccessContext.isClaimBearer access)
    && AudienceGate.evaluate access (PageAudience.ScopeGated [ guardName ]) = AudienceDecision.Allow

/// `canMintPreviewLinkWithGuard` at the standard `mintGuard`.
let canMintPreviewLink (access: AccessContext) : bool =
    canMintPreviewLinkWithGuard mintGuard access

let private validateMintRequest (access: AccessContext) (request: MintPreviewLinkRequest) =
    if String.IsNullOrWhiteSpace request.Slug then
        Error(PreviewLinkDecline.InvalidRequest "slug is required")
    elif request.Ttl <= TimeSpan.Zero then
        Error(PreviewLinkDecline.InvalidRequest "ttl must be positive")
    elif request.Ttl > MintPreviewLinkRequest.MaxTtl then
        Error(
            PreviewLinkDecline.InvalidRequest(
                sprintf "ttl exceeds the %g-day maximum for a preview link" MintPreviewLinkRequest.MaxTtl.TotalDays
            )
        )
    else
        match AccessContext.configScope access with
        | Some scope -> Ok scope.ScopeId
        | None -> Error(PreviewLinkDecline.InvalidRequest "the caller has no resolvable storage scope")

/// Mint a scope-bound preview link for an unpublished page, gated on
/// `guardName`.
///
/// The scope, the issuer and the base URL are all server-derived — the
/// request names only the slug, the lifetime, and an optional attribution
/// handle — so a caller cannot widen scope or retarget the link (GP 4).
///
/// `store = None` (no `IShareTokenStore` registered) declines with
/// `PreviewsNotEnabled` and touches nothing: the same posture the
/// `/preview` route already takes, so a deployment that never enables
/// previews is unchanged by this surface existing (GP 11 / GP 13).
let mintPreviewLinkWithGuard
    (guardName: string)
    (store: IShareTokenStore option)
    (baseUrl: string)
    (access: AccessContext)
    (request: MintPreviewLinkRequest)
    : Async<Result<PreviewLink, PreviewLinkDecline>> =
    async {
        // Authorisation first, so an unauthorised caller cannot use the
        // decline to probe whether this deployment has previews enabled.
        if not (canMintPreviewLinkWithGuard guardName access) then
            return Error PreviewLinkDecline.Unauthorised
        else
            match store with
            | None -> return Error PreviewLinkDecline.PreviewsNotEnabled
            | Some store ->
                match validateMintRequest access request with
                | Error decline -> return Error decline
                | Ok scopeId ->
                    let slug = request.Slug.Trim()

                    match! issuePreviewClaim store scopeId slug access.UserId request.AttributedHandle request.Ttl with
                    | Error e -> return Error(PreviewLinkDecline.MintFailed e)
                    | Ok token ->
                        let path = previewPath token.Token

                        return
                            Ok {
                                Url = (baseUrl |> Option.ofObj |> Option.defaultValue "").TrimEnd '/' + path
                                Path = path
                                Token = token.Token
                                TokenId = token.Claim.TokenId
                                Slug = slug
                                IssuedBy = token.Claim.IssuedBy
                                ExpiresAt = token.Claim.ExpiresAt
                            }
    }

/// `mintPreviewLinkWithGuard` at the standard `mintGuard` — the entry
/// point a consumer admin surface calls.
let mintPreviewLink
    (store: IShareTokenStore option)
    (baseUrl: string)
    (access: AccessContext)
    (request: MintPreviewLinkRequest)
    : Async<Result<PreviewLink, PreviewLinkDecline>> =
    mintPreviewLinkWithGuard mintGuard store baseUrl access request

/// `mintPreviewLink` resolving both deployment-side inputs from the live
/// request: the `IShareTokenStore` from request-scoped DI (absent → a
/// `PreviewsNotEnabled` decline, never a null-reference) and the base URL
/// from the request's own scheme / host / path base, so a minted link is
/// absolute against the origin the editor is actually browsing.
let mintPreviewLinkForRequest
    (ctx: HttpContext)
    (access: AccessContext)
    (request: MintPreviewLinkRequest)
    : Async<Result<PreviewLink, PreviewLinkDecline>> =
    let store =
        match ctx.RequestServices.GetService(typeof<IShareTokenStore>) with
        | :? IShareTokenStore as s -> Some s
        | _ -> None

    let baseUrl =
        sprintf "%s://%s%s" ctx.Request.Scheme (ctx.Request.Host.ToString()) (ctx.Request.PathBase.ToString())

    mintPreviewLink store baseUrl access request

/// The context a preview link's claim reads and is judged under: the
/// claim's own bearer, holding no module permission and no role. Its
/// storage scope is the claim's scope, so the page is read there and
/// nowhere else; and its authority is the claim's, so the page's audience
/// admits it only as far as a link may carry — a `Public` or
/// `Authenticated` page, or a `ClientGated` page of the claim's own scope.
/// A page restricted to roles or to publication readers is not previewed
/// by link: a link conveys a scope, never a role.
let private claimReader (claim: ShareTokenClaim) : AccessContext =
    AccessContext.ofSubject ModulePermissions.none (ClaimBearer claim)

/// Whether a page's audience admits the claim's reader. A client page is
/// matched against the claim's scope alone: the bearer's identity is the
/// claim's attributed handle, a value the minting caller chose, so it
/// must not satisfy a client relationship the way a principal's own id
/// does.
let private admitsClaim (claim: ShareTokenClaim) (reader: AccessContext) (audience: PageAudience) : bool =
    match audience with
    | PageAudience.ClientGated relationship -> relationship = claim.ScopeId
    | _ -> AudienceGate.evaluate reader audience = AudienceDecision.Allow

/// The `/preview?token=...` route. Validates the share token and, when it
/// grants `PublicPage` access, reads the referenced page in the claim's
/// scope and renders it bypassing the publish-visibility filter (so a
/// Draft previews) — but not the page's audience, which must admit the
/// claim (`admitsClaim`). Declines (→ 404) on a missing token, an absent
/// store or a page the claim's scope does not hold; `403` on a token that
/// doesn't grant page access or a page whose audience refuses the claim.
let previewHandler (api: IPublicContentApi) (layouts: Map<LayoutName, PublicPage -> XmlNode>) : HttpHandler =
    route "/preview"
    >=> fun _next (ctx: HttpContext) -> task {
        let token =
            match ctx.Request.Query.TryGetValue "token" with
            | true, v -> v.ToString()
            | _ -> ""

        // Resolve by pattern-match, not by `:?>`: F# interface types are
        // non-nullable, so casting the ABSENT service raises a
        // `NullReferenceException` before any null guard could see it,
        // and the "no store registered → decline" path would 500.
        let store =
            match ctx.RequestServices.GetService(typeof<IShareTokenStore>) with
            | :? IShareTokenStore as s -> Some s
            | _ -> None

        // Preview responses must never be indexed or cached, whatever the
        // outcome.
        let refuse () =
            ctx.Response.Headers["Cache-Control"] <- StringValues "no-store"
            ctx.SetStatusCode 403
            Some ctx

        match store with
        | None -> return None
        | Some _ when String.IsNullOrEmpty token -> return None
        | Some store ->
            match! store.Validate token |> Async.StartAsTask with
            | Ok claim when
                claim.ResourceKind = resourceKind
                && not (String.IsNullOrWhiteSpace claim.ScopeId)
                ->
                let reader = claimReader claim

                match! api.GetPageInContext(claim.ResourceId, reader) |> Async.StartAsTask with
                | Some page when not (admitsClaim claim reader page.Audience) -> return refuse ()
                | Some page ->
                    match PublicLayouts.resolvePage layouts page with
                    | Ok layout ->
                        let html = layout page |> RenderView.AsString.htmlDocument
                        ctx.Response.ContentType <- "text/html; charset=utf-8"
                        ctx.Response.Headers["X-Robots-Tag"] <- StringValues "noindex, nofollow"
                        ctx.Response.Headers["Cache-Control"] <- StringValues "no-store"
                        return! ctx.WriteStringAsync html
                    | Error refusal ->
                        // A refused layout previews as the typed error,
                        // never in another layout's frame.
                        ctx.SetStatusCode 500
                        return! ctx.WriteStringAsync("PublicRendering: " + LayoutRefusal.describe refusal)
                | None -> return None
            | Ok _
            | Error _ -> return refuse ()
    }