module ToolUp.Platform.Tests.InProcess.GatedSsrTests

open System
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open Giraffe.ViewEngine
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra.EntityStore
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.PublicRendering
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.InProcess.GatedSsrHarness

// ─── Gated / tenant-scoped / audience-targeted SSR ───────────────────
//
// Four layers:
//   1. PageAudience.parse (frontmatter → audience).
//   2. AudienceGate.evaluate matrix (the security-critical pure decision)
//      — anon / authenticated / role-gated / client-gated × allowed /
//      denied, plus the platform-admin bypass.
//   3. PublicPageHandler authorization pre-check over a DefaultHttpContext
//      (401 anon / 403 wrong-role / 200 right-role / 200 public).
//   4. Gated exclusion from the sitemap + cross-tenant isolation through
//      PublicContentApiImpl's scope-keyed overlay (GP 4).
//   5. The audience through the composed request pipeline:
//      real credentials, the real `ScopeResolutionMiddleware`, the real
//      `AccessContext` factory and the real page handler, on an
//      authenticated, an anonymous and a mixed deployment. Layers 2 and 3
//      inject a resolved `AccessContext`, so they cannot see whether the
//      pipeline resolves one for a page route; this layer can.

// ─── AccessContext fixtures ─────────────────────────────────────────

let private anon = AccessContexts.forSubject (AnonymousSession "s1")

let private teamA = AccessContexts.forSubject (TeamMember("u1", "team-a"))

/// An authenticated user whose RBAC is configured (non-empty) but lacks
/// the gating role — the "viewer without the role → 403" case.
let private userNoEditor = {
    user with
        ModulePermissions = ModulePermissions.Restricted(Map["viewer", [ ModulePermission.Read ]])
}

/// An authenticated user who holds the gating role.
let private userEditor = {
    user with
        ModulePermissions = ModulePermissions.Restricted(Map["editor", [ ModulePermission.Write ]])
}

let private platformAdmin = {
    user with
        PlatformRole = Some PlatformRole.PlatformAdmin
}

// ─── 1. PageAudience.parse ──────────────────────────────────────────

let private parseTests =
    testList "PageAudience.parse" [
        testCase "absent / empty / public → Public"
        <| fun _ ->
            Expect.equal (PageAudience.parse None) PageAudience.Public "absent"
            Expect.equal (PageAudience.parse (Some "")) PageAudience.Public "empty"
            Expect.equal (PageAudience.parse (Some "public")) PageAudience.Public "public"

        testCase "authenticated → Authenticated"
        <| fun _ -> Expect.equal (PageAudience.parse (Some "authenticated")) PageAudience.Authenticated "authenticated"

        testCase "scope:editor,admin → ScopeGated [editor; admin]"
        <| fun _ ->
            Expect.equal
                (PageAudience.parse (Some "scope:editor, admin"))
                (PageAudience.ScopeGated [ "editor"; "admin" ])
                "comma list trimmed"

        testCase "client:acme → ClientGated acme"
        <| fun _ ->
            Expect.equal
                (PageAudience.parse (Some "client:acme"))
                (PageAudience.ClientGated "acme")
                "client relationship"

        testCase "unrecognised value → Public (fail-open, GP 11)"
        <| fun _ -> Expect.equal (PageAudience.parse (Some "garblexyz")) PageAudience.Public "typo degrades to Public"
    ]

// ─── 2. AudienceGate.evaluate matrix ────────────────────────────────

let private gateTests =
    testList "AudienceGate.evaluate" [
        testCase "Public → Allow for anyone (incl. anonymous)"
        <| fun _ ->
            Expect.equal (AudienceGate.evaluate anon PageAudience.Public) AudienceDecision.Allow "anon public"
            Expect.equal (AudienceGate.evaluate user PageAudience.Public) AudienceDecision.Allow "user public"

        testCase "Authenticated → 401 for anon, Allow for a principal"
        <| fun _ ->
            Expect.equal
                (AudienceGate.evaluate anon PageAudience.Authenticated)
                AudienceDecision.RequireAuthentication
                "anon → require auth"

            Expect.equal (AudienceGate.evaluate user PageAudience.Authenticated) AudienceDecision.Allow "user → allow"

        testCase "ScopeGated → 401 anon, 403 wrong-role, Allow right-role"
        <| fun _ ->
            let gated = PageAudience.ScopeGated [ "editor" ]
            Expect.equal (AudienceGate.evaluate anon gated) AudienceDecision.RequireAuthentication "anon → 401"

            Expect.equal
                (AudienceGate.evaluate userNoEditor gated)
                AudienceDecision.Forbidden
                "configured-but-no-role → 403"

            Expect.equal (AudienceGate.evaluate userEditor gated) AudienceDecision.Allow "holds role → allow"

        testCase "ScopeGated — a principal with no configured permissions holds no role (Phase 989)"
        <| fun _ ->
            // Empty ModulePermissions means "unrestricted" for MODULE access
            // (GP 11), and still does: canAccessModule is unchanged. A page
            // that names its roles is restricted by its author, and a
            // principal granted no permissions holds none of them.
            Expect.equal
                (AudienceGate.evaluate user (PageAudience.ScopeGated [ "editor" ]))
                AudienceDecision.Forbidden
                "empty ModulePermissions holds no role"

            Expect.isTrue (AccessContext.canAccessModule "editor" user) "module access keeps the GP 11 reading"

        testCase "ScopeGated — a role entry with no permissions is not held"
        <| fun _ ->
            let revoked = {
                user with
                    ModulePermissions = ModulePermissions.Restricted(Map["editor", []])
            }

            Expect.equal
                (AudienceGate.evaluate revoked (PageAudience.ScopeGated [ "editor" ]))
                AudienceDecision.Forbidden
                "a revoked role entry grants nothing"

        testCase "ScopeGated [] gates to any-authenticated"
        <| fun _ ->
            Expect.equal
                (AudienceGate.evaluate anon (PageAudience.ScopeGated []))
                AudienceDecision.RequireAuthentication
                "anon → 401"

            Expect.equal
                (AudienceGate.evaluate userNoEditor (PageAudience.ScopeGated []))
                AudienceDecision.Allow
                "any authenticated principal allowed when no roles named"

        testCase "platform admin bypasses ScopeGated and ClientGated"
        <| fun _ ->
            Expect.equal
                (AudienceGate.evaluate platformAdmin (PageAudience.ScopeGated [ "editor" ]))
                AudienceDecision.Allow
                "admin bypass on ScopeGated"

            Expect.equal
                (AudienceGate.evaluate platformAdmin (PageAudience.ClientGated "acme"))
                AudienceDecision.Allow
                "admin bypass on ClientGated"

        testCase "ClientGated → Allow only when relationship matches a principal scope (GP 4)"
        <| fun _ ->
            // teamA's scopes include "team-a" (team id). A page for client
            // "team-a" is visible to it; "other-client" is not.
            Expect.equal
                (AudienceGate.evaluate teamA (PageAudience.ClientGated "team-a"))
                AudienceDecision.Allow
                "own scope → allow"

            Expect.equal
                (AudienceGate.evaluate teamA (PageAudience.ClientGated "other-client"))
                AudienceDecision.Forbidden
                "another client's page → 403"

            Expect.equal
                (AudienceGate.evaluate anon (PageAudience.ClientGated "team-a"))
                AudienceDecision.RequireAuthentication
                "anon → 401"

        testCase "ClientGated — an individual user matches only its own scope"
        <| fun _ ->
            Expect.equal (AudienceGate.evaluate user (PageAudience.ClientGated "u1")) AudienceDecision.Allow "own"

            Expect.equal
                (AudienceGate.evaluate user (PageAudience.ClientGated "u2"))
                AudienceDecision.Forbidden
                "another user's relationship → 403"
    ]

/// Run the page handler over a DefaultHttpContext with `ctx` injected as
/// the resolved AccessContext, returning the status code. No render cache
/// is composed (the audience gate is independent of the render cache).
let private runStatus (accessContext: AccessContext) (page: PublicPage) : int =
    let api = mkApi (Map[Slug.value page.Slug, page])
    let services = ServiceCollection()
    services.AddSingleton<AccessContext>(accessContext) |> ignore
    let provider = services.BuildServiceProvider()
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- provider
    ctx.Request.Path <- PathString("/" + Slug.value page.Slug)
    ctx.Response.Body <- new MemoryStream()
    let finalFunc: HttpFunc = fun c -> Task.FromResult(Some c)

    (PublicPageHandler.handler api layouts finalFunc ctx).GetAwaiter().GetResult()
    |> ignore

    ctx.Response.StatusCode

let private handlerTests =
    testList "PublicPageHandler — Phase 86 authorization pre-check" [
        testCase "Public page → 200 anonymously"
        <| fun _ -> Expect.equal (runStatus anon (mkPage "p" PageAudience.Public)) 200 "public served to anon"

        testCase "Authenticated page → 401 anon, 200 signed-in"
        <| fun _ ->
            Expect.equal (runStatus anon (mkPage "a" PageAudience.Authenticated)) 401 "anon → 401"
            Expect.equal (runStatus user (mkPage "a" PageAudience.Authenticated)) 200 "user → 200"

        testCase "ScopeGated [editor] → 403 without role, 200 with role"
        <| fun _ ->
            let page = mkPage "g" (PageAudience.ScopeGated [ "editor" ])
            Expect.equal (runStatus userNoEditor page) 403 "no role → 403"
            Expect.equal (runStatus userEditor page) 200 "with role → 200"

        testCase "ClientGated → 403 for a non-matching principal, 200 for the owner"
        <| fun _ ->
            Expect.equal (runStatus teamA (mkPage "c" (PageAudience.ClientGated "team-a"))) 200 "owner → 200"
            Expect.equal (runStatus teamA (mkPage "c" (PageAudience.ClientGated "rival"))) 403 "non-owner → 403"
    ]

// ─── 4. Gated exclusion + cross-tenant isolation ────────────────────

/// Run the page handler for `accessContext`, with `signedIn` saying whether the
/// request carried an accepted credential: the status, the headers in name order
/// and the body.
let private runRefusal
    (accessContext: AccessContext)
    (signedIn: bool)
    (register: IServiceCollection -> unit)
    (verb: string)
    (accept: string)
    (page: PublicPage)
    =
    let services = ServiceCollection()
    services.AddSingleton<AccessContext>(accessContext) |> ignore
    register services
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services.BuildServiceProvider()
    ctx.Request.Method <- verb
    ctx.Request.Path <- PathString("/" + Slug.value page.Slug)
    ctx.Request.QueryString <- QueryString "?tab=q3"
    ctx.Request.Headers.Accept <- accept

    if signedIn then
        AccessContexts.stampUser ctx.Items {
            AuthenticatedUser.anonymous with
                UserId = UserId "u1"
        }

    use body = new MemoryStream()
    ctx.Response.Body <- body

    (PublicPageHandler.handler (mkApi (Map[Slug.value page.Slug, page])) layouts (fun c -> Task.FromResult(Some c)) ctx)
        .GetAwaiter()
        .GetResult()
    |> ignore

    let headers =
        ctx.Response.Headers
        |> Seq.map (fun h -> $"{h.Key}: {h.Value}")
        |> Seq.sort
        |> String.concat "\n"

    ctx.Response.StatusCode, headers, Encoding.UTF8.GetString(body.ToArray())

/// What a signed-in reader who is refused a page is answered with, with and
/// without the refusal page of a sign-in that offers a choice of account.
let private refusalPageTests =
    let browser = "text/html,application/xhtml+xml"
    let editors = mkPage "editors" (PageAudience.ScopeGated [ "editor" ])

    let signIn (services: IServiceCollection) =
        services.AddSingleton<InteractiveSignIn>({ SignInPath = "/auth/sign-in" })
        |> ignore

    let withRefusal (services: IServiceCollection) =
        signIn services

        services.AddSingleton<InteractiveSignInRefusal>(
            InteractiveSignInRefusal.create (fun returnUrl -> $"<a href=\"/choose?for={returnUrl}\">other</a>")
        )
        |> ignore

    let bareHeaders (length: int) =
        $"Cache-Control: private, no-store\nContent-Length: {length}\nVary: Cookie, Authorization\nX-Robots-Tag: noindex"

    testList "PublicPageHandler — a signed-in reader who is refused" [
        testCase "without the refusal page, a 403 keeps its bytes for a navigation and for any other request"
        <| fun _ ->
            for register in [ ignore; signIn ] do
                for verb, accept in [ "GET", browser; "GET", "application/json"; "POST", browser ] do
                    Expect.equal
                        (runRefusal userNoEditor true register verb accept editors)
                        (403, bareHeaders 9, "Forbidden")
                        $"{verb} {accept}"

        testCase "with it, a navigation is answered 403 with the page, and never redirected"
        <| fun _ ->
            let page = "<a href=\"/choose?for=/editors?tab=q3\">other</a>"

            for verb, written in [ "GET", page; "HEAD", "" ] do
                let status, headers, body =
                    runRefusal userNoEditor true withRefusal verb browser editors

                Expect.equal status 403 "still a refusal"
                Expect.equal body written "the page, for this address"
                Expect.stringContains headers $"Content-Length: {page.Length}" "whose length a HEAD states"
                Expect.stringContains headers "Content-Type: text/html; charset=utf-8" "HTML"
                Expect.stringContains headers "Cache-Control: private, no-store" "kept by no cache"
                Expect.stringContains headers "X-Robots-Tag: noindex" "not indexed"
                Expect.isFalse (headers.Contains "Location") "no redirect, so no loop"

        testCase "with it, any other request keeps the bare 403"
        <| fun _ ->
            for verb, accept in [ "GET", "application/json"; "GET", ""; "POST", browser ] do
                Expect.equal
                    (runRefusal userNoEditor true withRefusal verb accept editors)
                    (403, bareHeaders 9, "Forbidden")
                    $"{verb} {accept}"

        testCase "a signed-in principal the deployment serves no subject for gets the page too"
        <| fun _ ->
            let sentence = "This account is signed in but has no access to this page."

            Expect.equal
                (runRefusal anon true signIn "GET" browser editors)
                (403, bareHeaders sentence.Length, sentence)
                "without the refusal page, today's sentence"

            let status, _, body = runRefusal anon true withRefusal "GET" browser editors
            Expect.equal status 403 "a refusal"
            Expect.stringContains body "/choose?for=/editors" "with the way out"

        testCase "a reader with no credential is still sent to sign in, and a reader admitted is served"
        <| fun _ ->
            let status, headers, _ = runRefusal anon false withRefusal "GET" browser editors
            Expect.equal status 302 "to the sign-in"
            Expect.stringContains headers "Location: /auth/sign-in?returnUrl=%2Feditors%3Ftab%3Dq3" "with the page"

            let served, _, body = runRefusal userEditor true withRefusal "GET" browser editors
            Expect.equal served 200 "admitted"
            Expect.stringContains body "Title-editors" "the page itself"
    ]

let private exclusionTests =
    testList "Phase 86 — gated exclusion + tenant isolation" [
        testCase "SitemapGenerator excludes non-Public pages"
        <| fun _ ->
            let pub = mkPage "open" PageAudience.Public
            let gated = mkPage "secret" PageAudience.Authenticated
            let xml = SitemapGenerator.generate "https://example.com" [ pub; gated ]
            Expect.stringContains xml "https://example.com/open" "public slug present"
            Expect.isFalse (xml.Contains "secret") "gated slug never leaks to the sitemap"

        testCaseAsync "cross-tenant isolation — team A's scoped page is invisible to team B (GP 4)"
        <| async {
            // A real blob-backed entity store; save a PublicPageEntity under
            // team A's scope and confirm only a team-A principal resolves it.
            use tempDir = TempDir.create "gated-ssr"
            let blob = LocalFileStorage.LocalFileStorage(tempDir.Path) :> IBlobStorage
            let dos = DataObjectStore(blob) :> IDataObjectStore
            let registry = EntityRegistry()
            registry.Register<PublicPageEntity>(PublicPageEntity.registration)
            let store = BlobEntityStore(dos, blob, registry, (NoOpAuditLog())) :> IEntityStore

            let teamScopedPage = {
                mkPage "dashboard" (PageAudience.ScopeGated []) with
                    Title = "Team A Dashboard"
            }

            let! _ =
                store.Save<PublicPageEntity>(
                    "team-a",
                    EntityTypes.EntityPrincipal.ofPrincipal "tester",
                    PublicPageEntity.fromPage teamScopedPage
                )

            // Empty markdown root → no file pages; the only resolution path
            // is the scope-keyed overlay tier.
            let logger = ConsoleLogger.ConsoleLogger() :> ILogger

            let loader =
                new MarkdownContentLoader(ContentRoot tempDir.Path, logger, hotReload = false)

            let api = PublicContentApiImpl.create loader (Some store) []

            let ctxA = AccessContexts.forSubject (TeamMember("u1", "team-a"))
            let ctxB = AccessContexts.forSubject (TeamMember("u2", "team-b"))

            let! seenByA = api.GetPageInContext("dashboard", ctxA)
            let! seenByB = api.GetPageInContext("dashboard", ctxB)
            let! seenByAnon = api.GetPageInContext("dashboard", AccessContexts.forSubject (AnonymousSession "x"))

            Expect.isSome seenByA "team A resolves its own scoped page"
            Expect.equal (seenByA |> Option.map _.Title) (Some "Team A Dashboard") "correct page body"
            Expect.isNone seenByB "team B cannot read team A's scoped page"
            Expect.isNone seenByAnon "anonymous never reaches the tenant-scoped tier"
        }
    ]

// ─── 5. The audience through the composed pipeline ──────────────────

let private jwtSecret = "gated-ssr-pipeline-test-secret-0123456789abcdef"

/// An HS256 token for `sub`, valid for an hour — what a real issuer hands
/// the client. Verified by the real `StaticJwtAuthProvider`.
let private mintToken (sub: string) =
    let header = base64Url (Encoding.UTF8.GetBytes """{"alg":"HS256","typ":"JWT"}""")

    let payload =
        dict [
            "sub", box sub
            "exp", box (DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds())
        ]
        |> JsonSerializer.Serialize
        |> Encoding.UTF8.GetBytes
        |> base64Url

    use hmac = new HMACSHA256(Encoding.UTF8.GetBytes jwtSecret)
    let signature = hmac.ComputeHash(Encoding.UTF8.GetBytes $"{header}.{payload}")
    $"{header}.{payload}.{base64Url signature}"

/// The session cookie the cookie arm of the test provider reads.
let private sessionCookie = "gated-ssr-session"

/// Server-side session table for the cookie arm: an opaque id maps to a
/// user, as a session-cookie provider's store does.
let private sessions = Map["sess-alice", "alice"]

/// Bearer credentials go to the real `StaticJwtAuthProvider`; a session
/// cookie is looked up in `sessions`. So the pipeline is exercised with
/// both kinds of credential a provider reads.
let private authProvider () : IAuthProvider =
    let jwt =
        StaticJwtAuthProvider.StaticJwtAuthProvider(
            {
                Secret = jwtSecret
                Issuer = None
                Audience = None
            }
        )
        :> IAuthProvider

    let fromCookie (rc: RequestContext) =
        let http = RequestContext.value rc :?> HttpContext

        match http.Request.Cookies.TryGetValue sessionCookie with
        | true, id -> sessions |> Map.tryFind id
        | _ -> None

    let userOf userId = {
        AuthenticatedUser.anonymous with
            UserId = userId
            DisplayName = userId.Value
    }

    { new IAuthProvider with
        member _.GetUser rc =
            match fromCookie rc with
            | Some userId -> async { return userOf (UserId userId) }
            | None -> jwt.GetUser rc

        member _.ValidateRequest rc =
            match fromCookie rc with
            | Some userId -> async { return Ok(userOf (UserId userId)) }
            | None -> jwt.ValidateRequest rc

        member _.IsCryptographicallyVerified = true
    }

let private startHost (surfaces: SurfaceProfile list) : Async<IHost> =
    startHostWith surfaces (authProvider ()) ignore []

let private send (client: HttpClient) (credential: Credential) (path: string) = async {
    use request = new HttpRequestMessage(HttpMethod.Get, path)

    match credential with
    | NoCredential -> ()
    | GarbageBearer -> request.Headers.Add("Authorization", "Bearer not.a.token")
    | Bearer userId -> request.Headers.Add("Authorization", "Bearer " + mintToken userId)
    | SessionCookie id -> request.Headers.Add("Cookie", $"{sessionCookie}={id}")

    use! response = client.SendAsync request |> Async.AwaitTask
    let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
    return int response.StatusCode, body
}

/// Run every `(credential, path, expected status)` cell against one host
/// and fail with the whole list of mismatches, so a red run shows the
/// table rather than its first wrong cell. A refused page must not carry
/// the page body.
let private expectCells (surfaces: SurfaceProfile list) (cells: (Credential * string * int) list) = async {
    use! host = startHost surfaces
    use client = host.GetTestClient()

    let! results =
        cells
        |> List.map (fun (credential, path, expected) -> async {
            let! status, body = send client credential path
            return credential, path, expected, status, body
        })
        |> Async.Sequential

    do! host.StopAsync() |> Async.AwaitTask

    let mismatches =
        results
        |> Array.choose (fun (credential, path, expected, status, _) ->
            if status <> expected then
                Some $"%A{credential} GET {path}: expected {expected}, got {status}"
            else
                None)

    Expect.isEmpty
        mismatches
        ("every cell returns the status its audience implies — mismatched: "
         + String.concat "; " mismatches)

    for credential, path, _, status, body in results do
        if status = 401 || status = 403 then
            // The layout renders the page's TITLE (`Title-<slug>`),
            // not its body, so the marker a refused response must not carry is
            // the title: a `body-` check could never fail.
            Expect.isFalse (body.Contains "Title-") $"%A{credential} GET {path}: a refused page carries no page content"
}

let private pipelineTests =
    testList "Phase 989 — gated pages through the composed pipeline" [
        testCaseAsync "authenticated deployment — no credentials and a garbage token are refused"
        <| expectCells authenticatedSurface [
            for credential in [ NoCredential; GarbageBearer ] do
                credential, "/open", 200
                credential, "/members", 401
                credential, "/editors", 401
                credential, "/client-alice", 401
                credential, "/client-team-a", 401
                credential, "/api/x", 401
        ]

        testCaseAsync "authenticated deployment — a valid token is read on page routes"
        <| expectCells authenticatedSurface [
            // alice: signed in, no team, no role.
            Bearer "alice", "/open", 200
            Bearer "alice", "/members", 200
            Bearer "alice", "/editors", 403
            Bearer "alice", "/client-alice", 200
            Bearer "alice", "/client-team-a", 403
            // bob: another individual — alice's client page is not his.
            Bearer "bob", "/client-alice", 403
            // carol: team-a member holding `editor`.
            Bearer "carol", "/members", 200
            Bearer "carol", "/editors", 200
            Bearer "carol", "/client-team-a", 200
            Bearer "carol", "/client-alice", 403
            // dave: configured permissions, but not `editor`.
            Bearer "dave", "/editors", 403
            // erin: no permissions configured at all — holds no role.
            Bearer "erin", "/members", 200
            Bearer "erin", "/editors", 403
        ]

        testCaseAsync "authenticated deployment — a session cookie is read on page routes"
        <| expectCells authenticatedSurface [
            SessionCookie "sess-alice", "/members", 200
            SessionCookie "sess-alice", "/client-alice", 200
            SessionCookie "sess-alice", "/editors", 403
            SessionCookie "sess-unknown", "/members", 401
        ]

        testCaseAsync "anonymous deployment — gated pages are refused, public pages served"
        <| expectCells Surfaces.anonymous [
            // The deployment admits no authenticated subject, so even a
            // valid credential resolves to an anonymous session: every
            // gated page is 401, for every credential.
            for credential in [ NoCredential; GarbageBearer; Bearer "alice"; SessionCookie "sess-alice" ] do
                credential, "/open", 200
                credential, "/members", 401
                credential, "/editors", 401
                credential, "/client-alice", 401
        ]

        testCaseAsync "mixed anonymous + individual deployment — the principal decides"
        <| expectCells [ SurfaceProfile.anonymous; SurfaceProfile.individual ] [
            for credential in [ NoCredential; GarbageBearer ] do
                credential, "/open", 200
                credential, "/members", 401
                credential, "/editors", 401
                credential, "/client-alice", 401

            Bearer "alice", "/members", 200
            Bearer "alice", "/editors", 403
            Bearer "alice", "/client-alice", 200
            Bearer "bob", "/client-alice", 403
        ]

        testCaseAsync "a public page served to an anonymous visitor sets no cookie"
        <| async {
            use! host = startHost [ SurfaceProfile.anonymous; SurfaceProfile.individual ]
            use client = host.GetTestClient()
            use! page = client.GetAsync "/open" |> Async.AwaitTask
            Expect.equal (int page.StatusCode) 200 "served"

            Expect.isFalse
                (page.Headers.Contains "Set-Cookie")
                "a page route issues no anonymous session cookie, so the page stays cacheable"

            // The falsifier: the same host DOES bind an anonymous API caller,
            // so the assertion above is about the page route, not about a
            // host that can never issue the cookie.
            use! api = client.GetAsync "/api/x" |> Async.AwaitTask
            Expect.isTrue (api.Headers.Contains "Set-Cookie") "an anonymous API caller is bound to its session"

            do! host.StopAsync() |> Async.AwaitTask
        }
    ]

let private claimMappingTests =
    let groupsAliased = {
        ClaimMapping.directoryRoles with
            GroupAliases = Map["0b3e-finance", "finance"]
    }

    testList "Phase 987 — role and group claims (ClaimMapping)" [
        testCase "TokenRoles ride only on a signed-in human principal"
        <| fun _ ->
            let roles = [ "editor"; "editor"; "reader" ]

            Expect.equal
                (AccessContext.tokenRolesFor (AuthenticatedUser "u") roles)
                [ "editor"; "reader" ]
                "authenticated user, de-duplicated"

            Expect.equal (AccessContext.tokenRolesFor (TeamMember("u", "t")) roles) [ "editor"; "reader" ] "team member"
            Expect.equal (AccessContext.tokenRolesFor (AnonymousSession "s") roles) [] "anonymous session"

        testCase "a token role admits a ScopeGated page and grants no module permission"
        <| fun _ ->
            let directoryEditor = { user with TokenRoles = [ "editor" ] }

            Expect.equal
                (AudienceGate.evaluate directoryEditor (PageAudience.ScopeGated [ "editor" ]))
                AudienceDecision.Allow
                "the directory role satisfies the page"

            Expect.equal
                (AudienceGate.evaluate directoryEditor (PageAudience.ScopeGated [ "finance" ]))
                AudienceDecision.Forbidden
                "a role the principal does not hold is refused"

            Expect.equal
                (AudienceGate.evaluate { user with TokenRoles = [ "Editor" ] } (PageAudience.ScopeGated [ "editor" ]))
                AudienceDecision.Forbidden
                "roles compare exactly, as the IdP issued them"

            // The module-RBAC reading is untouched: an empty permission map is
            // still unrestricted for modules (GP 11), and a token role adds no
            // permission entry.
            Expect.equal
                directoryEditor.ModulePermissions
                ModulePermissions.Unrestricted
                "no module permission was granted"
    ]

/// A fact disclosure gate denying exactly `denied`, recording every check it
/// is asked to make, as the citation gate a composition holding it and no
/// fact tier judges with: Facts by it, every other kind unjudged.
let private disclosureDenying
    (denied: Set<string>)
    (checks: ResizeArray<string * VectorKnowledgeTypes.FactEgressSurface>)
    =
    let verdicts (scopeId: string) (surface: VectorKnowledgeTypes.FactEgressSurface) (ids: string list) =
        checks.Add((scopeId, surface))

        ids
        |> List.map (fun id ->
            id,
            (if Set.contains id denied then
                 VectorKnowledgeTypes.FactNotDisclosable "Restricted:board-only"
             else
                 VectorKnowledgeTypes.FactDisclosable))
        |> Map.ofList

    CitationDisclosure.ofFactGate
        { new VectorKnowledgeTypes.IFactDisclosureGate with
            member _.Check(scope: ResolvedScope, _principal: string, surface, ids) = async {
                return verdicts scope.ScopeId surface ids
            }
        }

let private publicationReader = {
    AccessContexts.forSubject (AuthenticatedUser "rhea") with
        TokenRoles = [ "board-readers" ]
        Admission = PrincipalAdmission.PublicationReader
}

/// Expect `outcome` to serve `title` with exactly `withheld` withheld and
/// named: each value replaced by the marker naming its policy, the
/// "Withheld values" note appended, and the stated figure never served.
let private expectServedWithheld (outcome: PublicationNarrative) (title: string) withheld (why: string) =
    match outcome with
    | PublicationNarrative.Served(_, doc, named) ->
        let text = sprintf "%A" doc
        Expect.equal doc.Title title $"{why}: the narrative is served"
        Expect.equal named withheld $"{why}: each withheld citation named with its verdict"

        for _, verdict in withheld do
            Expect.stringContains
                text
                (ToolUp.Platform.Narrative.NarrativeFacts.notDisclosableMarker (CitationDisclosure.markerRef verdict))
                $"{why}: the marker names the policy"

        Expect.stringContains text "Withheld values" $"{why}: the note is appended"
        Expect.isFalse (text.Contains "1,204") $"{why}: never the value"
    | other -> failtestf "%s: expected Served, got %A" why other

let private publicationUnitTests =
    testList "Phase 996 — publication audience (pure)" [
        testCase "PageAudience.parse — publication:<scope>:<readers>, fail-closed when incomplete"
        <| fun _ ->
            Expect.equal
                (PageAudience.parse (Some "publication:team-a:board-readers, auditors"))
                (PageAudience.Publication {
                    PublishingScope = "team-a"
                    Readers = [ "board-readers"; "auditors" ]
                })
                "scope, then readers"

            Expect.equal
                (PageAudience.parse (Some "publication:team-a"))
                (PageAudience.Publication {
                    PublishingScope = "team-a"
                    Readers = []
                })
                "no readers: a publication nobody may read"

            Expect.equal (PageAudience.token (PageAudience.Publication boardAudience)) "publication" "token"

        testCase "AudienceGate — Publication admits its readers and nobody else"
        <| fun _ ->
            let page = PageAudience.Publication boardAudience

            Expect.equal (AudienceGate.evaluate anon page) AudienceDecision.RequireAuthentication "anonymous: 401"
            Expect.equal (AudienceGate.evaluate publicationReader page) AudienceDecision.Allow "a reader in the group"

            let memberOutside = {
                AccessContexts.forSubject (TeamMember("carol", "team-a")) with
                    ModulePermissions = ModulePermissions.Restricted(Map[("editor", [ ModulePermission.Read ])])
                    TokenRoles = [ "app-user" ]
            }

            Expect.equal
                (AudienceGate.evaluate memberOutside page)
                AudienceDecision.Forbidden
                "an app member of the publishing team, outside the group: 403"

            let admin = {
                memberOutside with
                    PlatformRole = Some PlatformRole.PlatformAdmin
            }

            Expect.equal (AudienceGate.evaluate admin page) AudienceDecision.Forbidden "no platform-admin bypass"

            Expect.equal
                (AudienceGate.evaluate publicationReader (PageAudience.Publication otherAudience))
                AudienceDecision.Forbidden
                "another team's publication: 403"

            Expect.equal
                (AudienceGate.evaluate
                    publicationReader
                    (PageAudience.Publication {
                        boardAudience with
                            PublishingScope = " "
                    }))
                AudienceDecision.Forbidden
                "a publication naming no scope admits nobody"

        testCase "AudienceGate — a publication reader is confined to its publications"
        <| fun _ ->
            for audience in
                [
                    PageAudience.Authenticated
                    PageAudience.ScopeGated []
                    PageAudience.ScopeGated [ "board-readers" ]
                    PageAudience.ClientGated "rhea"
                ] do
                Expect.equal
                    (AudienceGate.evaluate publicationReader audience)
                    AudienceDecision.Forbidden
                    $"%A{audience}: 403"

            Expect.equal (AudienceGate.evaluate publicationReader PageAudience.Public) AudienceDecision.Allow "public"

            // The falsifier: the same principal as a member reads them.
            let asMember = {
                publicationReader with
                    Admission = PrincipalAdmission.Member
            }

            Expect.equal (AudienceGate.evaluate asMember PageAudience.Authenticated) AudienceDecision.Allow "member"

            Expect.equal
                (AudienceGate.evaluate asMember (PageAudience.ScopeGated [ "board-readers" ]))
                AudienceDecision.Allow
                "a member holding the role"

        testCase "SurfaceEnforcement — a reader is refused every route an anonymous caller is"
        <| fun _ ->
            let subject = AuthenticatedUser "rhea"

            for requirement in
                [
                    SurfaceRequirement.userOrTeam
                    SurfaceRequirement.teamScoped
                    SurfaceRequirement.authenticated
                ] do
                Expect.equal
                    (SurfaceEnforcement.SurfaceEnforcement.evaluateAdmitted
                        subject
                        PrincipalAdmission.PublicationReader
                        requirement)
                    (SurfaceEnforcement.Reject(403, "publication_reader_not_admitted", None))
                    $"%A{requirement}"

                Expect.equal
                    (SurfaceEnforcement.SurfaceEnforcement.evaluateAdmitted
                        subject
                        PrincipalAdmission.Member
                        requirement)
                    (SurfaceEnforcement.SurfaceEnforcement.evaluate subject requirement)
                    "a member is evaluated exactly as before"

            // A route that admits anonymous callers refuses a
            // reader too: its subject holds no scope, and such a handler
            // would derive one from the reader's id.
            for requirement in [ SurfaceRequirement.public_; SurfaceRequirement.anonymousOnly ] do
                Expect.equal
                    (SurfaceEnforcement.SurfaceEnforcement.evaluateAdmitted
                        subject
                        PrincipalAdmission.PublicationReader
                        requirement)
                    (SurfaceEnforcement.Reject(403, "publication_reader_not_admitted", None))
                    $"%A{requirement}: refused"

            // The reader SUBJECT is a reader even with no
            // admission stashed: the subject is the authority.
            for requirement in [ SurfaceRequirement.public_; SurfaceRequirement.userOrTeam ] do
                Expect.equal
                    (SurfaceEnforcement.SurfaceEnforcement.evaluateAdmitted
                        (Subject.PublicationReader "rhea")
                        PrincipalAdmission.Member
                        requirement)
                    (SurfaceEnforcement.Reject(403, "publication_reader_not_admitted", None))
                    $"%A{requirement}: a reader subject is refused"

        testCaseAsync
            "PublicationRead — reads the PUBLISHING scope, audits the read, serves a now-denied fact withheld and named"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore
            let checks = ResizeArray()

            let! _ =
                store.PublishTagged(
                    "team-a",
                    "Board",
                    None,
                    reportDocument "Board report team-a" (Some "fact-rev"),
                    [ "run:board" ]
                )

            // A narrative in the READER's own scope must never be the one read.
            let! _ = store.PublishTagged("rhea", "Board", None, reportDocument "Rhea own" None, [ "run:board" ])

            let read gate access =
                PublicationRead.latestNarrative
                    defaultWording
                    store
                    gate
                    (Some events)
                    boardAudience
                    "reports/latest"
                    "run:board"
                    access

            match!
                read (Some(disclosureDenying Set.empty checks, Some(TestScope.resolved "team-a"))) publicationReader
            with
            | PublicationNarrative.Served(_, doc, withheld) ->
                Expect.equal doc.Title "Board report team-a" "the publishing scope's"
                Expect.isEmpty withheld "nothing withheld"
                Expect.stringContains (sprintf "%A" doc) "1,204" "the cleared figure is served"
                Expect.isFalse ((sprintf "%A" doc).Contains "Withheld values") "and no note is appended"
            | other -> failtestf "expected Served, got %A" other

            Expect.equal
                (List.ofSeq checks)
                [ "team-a", VectorKnowledgeTypes.FactNarrativePublication ]
                "disclosure re-checked at the publication surface, in the publishing scope"

            let! denied =
                read
                    (Some(disclosureDenying (Set [ "fact-rev" ]) checks, Some(TestScope.resolved "team-a")))
                    publicationReader

            expectServedWithheld
                denied
                "Board report team-a"
                [ "fact-rev", CitationVerdict.Withheld "Restricted:board-only" ]
                "a fact the gate denies"

            let carol = {
                AccessContexts.forSubject (TeamMember("carol", "team-a")) with
                    TokenRoles = [ "app-user" ]
            }

            match! read None carol with
            | PublicationNarrative.Refused AudienceDecision.Forbidden -> ()
            | other -> failtestf "an app member outside the group reads nothing, got %A" other

            let! rows = publicationRows events "team-a"

            let summary =
                rows
                |> List.map (fun (t, r) -> t, r.ReaderId, r.PublishingScope, r.Slug, r.Outcome)
                |> List.sort

            Expect.equal
                summary
                (List.sort [
                    PublicationAudit.NarrativeReadType, "rhea", "team-a", "reports/latest", "read"
                    PublicationAudit.WithheldType, "rhea", "team-a", "reports/latest", "withheld"
                ])
                "every read audited under the publishing scope, with the reader and the page"

            let withheld =
                rows |> List.find (fun (t, _) -> t = PublicationAudit.WithheldType) |> snd

            let detail = Option.defaultValue "" withheld.Detail
            Expect.isSome withheld.NarrativeId "names the narrative"
            Expect.stringContains detail "fact-rev" "names the fact"
            Expect.isFalse (detail.Contains "1,204") "never the value"
        }

        testCaseAsync
            "PublicationRead by id — serves the stored narrative of the run, re-checks disclosure, audits every outcome"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore
            let checks = ResizeArray()

            let! older =
                store.PublishTagged("team-a", "Board", None, reportDocument "Older report" None, [ "run:board" ])

            let! cited =
                store.PublishTagged(
                    "team-a",
                    "Board",
                    None,
                    reportDocument "Board report team-a" (Some "fact-rev"),
                    [ "run:board" ]
                )

            let read gate id access =
                PublicationRead.narrativeById
                    defaultWording
                    store
                    gate
                    (Some events)
                    boardAudience
                    ("reports/" + id)
                    "run:board"
                    id
                    access

            let allowing =
                Some(disclosureDenying Set.empty checks, Some(TestScope.resolved "team-a"))

            match! read allowing (string older) publicationReader with
            | PublicationNarrative.Served(id, doc, _) ->
                Expect.equal id older "the narrative stored under the id"
                Expect.equal doc.Title "Older report" "not the latest: the one the id names"
            | other -> failtestf "expected Served, got %A" other

            match! read allowing (string cited) publicationReader with
            | PublicationNarrative.Served(_, doc, withheld) ->
                Expect.equal doc.Title "Board report team-a" "served"
                Expect.isEmpty withheld "every citation cleared: nothing withheld"
            | other -> failtestf "expected Served, got %A" other

            Expect.equal
                (List.ofSeq checks)
                [ "team-a", VectorKnowledgeTypes.FactNarrativePublication ]
                "disclosure re-checked at the publication surface, in the publishing scope"

            let! denied =
                read
                    (Some(disclosureDenying (Set [ "fact-rev" ]) checks, Some(TestScope.resolved "team-a")))
                    (string cited)
                    publicationReader

            expectServedWithheld
                denied
                "Board report team-a"
                [ "fact-rev", CitationVerdict.Withheld "Restricted:board-only" ]
                "a fact the gate denies, by id"

            let! ungated = read None (string cited) publicationReader

            expectServedWithheld
                ungated
                "Board report team-a"
                [ "fact-rev", CitationVerdict.Withheld PublicationRead.NoDisclosureGateRef ]
                "no gate composed, by id"

            match! read allowing (string (Guid.NewGuid())) publicationReader with
            | PublicationNarrative.NothingPublished -> ()
            | other -> failtestf "an id naming nothing, got %A" other

            match! read allowing "not-an-id" publicationReader with
            | PublicationNarrative.NothingPublished -> ()
            | other -> failtestf "an id not well-formed, got %A" other

            let carol = {
                AccessContexts.forSubject (TeamMember("carol", "team-a")) with
                    TokenRoles = [ "app-user" ]
            }

            match! read None (string older) carol with
            | PublicationNarrative.Refused AudienceDecision.Forbidden -> ()
            | other -> failtestf "an app member outside the group reads nothing, got %A" other

            let! rows = publicationRows events "team-a"

            Expect.equal
                (rows
                 |> List.map (fun (t, r) -> t, r.ReaderId, r.Outcome)
                 |> List.countBy id
                 |> List.sort)
                (List.sort [
                    (PublicationAudit.NarrativeReadType, "rhea", "read"), 2
                    (PublicationAudit.WithheldType, "rhea", "withheld"), 2
                    (PublicationAudit.NarrativeReadType, "rhea", "nothing-published"), 2
                ])
                "every outcome but the refusal audited under the publishing scope"

            Expect.contains
                (rows |> List.map (fun (_, r) -> r.Slug, r.NarrativeId))
                ("reports/" + string older, Some(string older))
                "the row names the page and the narrative"
        }

        testCaseAsync
            "PublicationRead by id — an id stored in another scope, the reader's own included, is nothing published"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore
            let! own = store.PublishTagged("rhea", "Board", None, reportDocument "Rhea own" None, [ "run:board" ])
            let! otherTeam = store.PublishTagged("team-b", "Board", None, reportDocument "Team b" None, [ "run:board" ])

            for case, id in [ "the reader's own scope", own; "another publishing scope", otherTeam ] do
                match!
                    PublicationRead.narrativeById
                        defaultWording
                        store
                        None
                        (Some events)
                        boardAudience
                        "reports/by-id"
                        "run:board"
                        (string id)
                        publicationReader
                with
                | PublicationNarrative.NothingPublished -> ()
                | other -> failtestf "%s: expected NothingPublished, got %A" case other

            let! rows = publicationRows events "team-a"

            Expect.equal
                (rows |> List.map (fun (_, r) -> r.Outcome, r.NarrativeId))
                [ "nothing-published", None; "nothing-published", None ]
                "each audited as nothing published, naming no narrative"
        }

        testCaseAsync "PublicationRead by id — an id of another run in the publishing scope is nothing published"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let! weekly = store.PublishTagged("team-a", "Board", None, reportDocument "Weekly" None, [ "run:weekly" ])

            match!
                PublicationRead.narrativeById
                    defaultWording
                    store
                    None
                    None
                    boardAudience
                    "reports/by-id"
                    "run:board"
                    (string weekly)
                    publicationReader
            with
            | PublicationNarrative.NothingPublished -> ()
            | other -> failtestf "expected NothingPublished, got %A" other
        }

        testCaseAsync "PublicationRead by id — over composed services, as the latest read is"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore
            let! stored = store.PublishTagged("team-a", "Board", None, reportDocument "Stored" None, [ "run:board" ])
            let services = ServiceCollection()
            services.AddSingleton<INarrativeStore>(store) |> ignore
            services.AddSingleton<IEventStore>(events) |> ignore
            use provider = services.BuildServiceProvider()

            match!
                PublicationRead.narrativeByIdIn
                    provider
                    None
                    boardAudience
                    "reports/by-id"
                    "run:board"
                    (string stored)
                    publicationReader
                    None
            with
            | PublicationNarrative.Served(_, doc, _) -> Expect.equal doc.Title "Stored" "the stored narrative"
            | other -> failtestf "expected Served, got %A" other

            use empty = (ServiceCollection()).BuildServiceProvider()

            match!
                PublicationRead.narrativeByIdIn
                    empty
                    None
                    boardAudience
                    "reports/by-id"
                    "run:board"
                    (string stored)
                    publicationReader
                    None
            with
            | PublicationNarrative.NothingPublished -> ()
            | other -> failtestf "no store composed, got %A" other

            let! rows = publicationRows events "team-a"
            Expect.equal (rows |> List.map (fun (_, r) -> r.Outcome)) [ "read" ] "the composed read is audited"
        }
    ]

/// The reader subject in isolation: no scope, no module
/// authority, its admission and roles carried for the page gate.
let private publicationReaderSubjectTests =
    testList "Phase 1002 — the PublicationReader subject holds no scope" [
        testCase "no storage scope under any Surfaces list; fromSubject refuses to invent one"
        <| fun _ ->
            let reader = Subject.PublicationReader "rhea"

            for surfaces in
                [
                    Surfaces.individual
                    Surfaces.anonymousAndIndividual
                    Surfaces.team
                    Surfaces.multiTeam
                    Surfaces.anonymousAndTeam
                ] do
                let config = {
                    ServerConfig.defaults with
                        Surfaces = surfaces
                }

                Expect.isNone
                    (Middleware.StorageScopeDerivation.tryFromSubject None config reader)
                    $"%A{surfaces}: no container for the reader"

                Expect.throwsT<System.ArgumentException>
                    (fun () -> Middleware.StorageScopeDerivation.fromSubject None config reader |> ignore)
                    $"%A{surfaces}: fromSubject refuses"

            // The falsifier: the same id as a member under individual
            // Surfaces gets `user-<id>`.
            let individual = {
                ServerConfig.defaults with
                    Surfaces = Surfaces.individual
            }

            Expect.equal
                (Middleware.StorageScopeDerivation.tryFromSubject None individual (AuthenticatedUser "rhea")
                 |> Option.map _.Container)
                (Some "user-rhea")
                "a member gets its own container"

        testCase "the access context: reader admission and roles carried; no module, config or flag scope"
        <| fun _ ->
            let reader = Subject.PublicationReader "rhea"

            let ctx = {
                AccessContexts.forSubject reader with
                    TokenRoles = AccessContext.tokenRolesFor reader [ "board-readers" ]
                    Admission = AccessContext.admissionFor reader PrincipalAdmission.Member
            }

            Expect.isTrue (AccessContext.isPublicationReader ctx) "the subject makes it a reader"
            Expect.equal ctx.TokenRoles [ "board-readers" ] "its roles ride for the page gate"
            Expect.isFalse (AccessContext.canAccessModule "reports" ctx) "no module, empty map or not"
            Expect.isFalse (AccessContext.hasPermission "reports" ModulePermission.Read ctx) "no permission"
            Expect.isNone (AccessContext.configScope ctx) "no config scope"
            Expect.isNone (AccessContext.flagScope ctx) "no flag scope"
            Expect.isFalse (AccessContext.isAnonymous ctx) "never anonymous"
            Expect.isFalse (AccessContext.inTeamScope ctx) "never a team member"

            Expect.equal
                (AudienceGate.evaluate ctx (PageAudience.Publication boardAudience))
                AudienceDecision.Allow
                "the page gate admits it to its publication"

            Expect.equal
                (AudienceGate.evaluate ctx PageAudience.Authenticated)
                AudienceDecision.Forbidden
                "and nothing else"
    ]

let private readerRefusalAuditTests =
    testList "Phase 1006 — a reader's /api refusals are audited" [
        testCase "the route classifier: each class, most specific first"
        <| fun _ ->
            let registry =
                SurfaceEnforcement.SurfaceRequirementRegistry.fromServerConfig {
                    ServerConfig.defaults with
                        Surfaces = authenticatedSurface
                }
                |> SurfaceEnforcement.SurfaceRequirementRegistry.merge [
                    "/api/reports/", SurfaceRequirement.userOrTeam
                ] []

            let classify = SurfaceEnforcement.ReaderRouteClass.classify registry

            let cases = [
                "GET", "/api/notifications", null, SurfaceEnforcement.ReaderRouteClass.Sse
                "GET", "/api/ai/events", null, SurfaceEnforcement.ReaderRouteClass.Sse
                "POST", "/api/ai/events", null, SurfaceEnforcement.ReaderRouteClass.Assistant
                "POST",
                "/api/reports/upload",
                "multipart/form-data; boundary=x",
                SurfaceEnforcement.ReaderRouteClass.Upload
                "POST", "/api/ai/chat", "application/json", SurfaceEnforcement.ReaderRouteClass.Assistant
                "POST", "/api/TeamApi/AddTeamMember", null, SurfaceEnforcement.ReaderRouteClass.TeamManagement
                "GET", "/api/csrf-token", null, SurfaceEnforcement.ReaderRouteClass.AnonymousOpen
                "POST", "/api/reports/Run", null, SurfaceEnforcement.ReaderRouteClass.Module
                "GET", "/api/x", null, SurfaceEnforcement.ReaderRouteClass.Api
            ]

            for httpMethod, path, contentType, expected in cases do
                Expect.equal (classify httpMethod path contentType) expected $"{httpMethod} {path}"

            // The anonymous-only `/api/` bridge makes every other route open.
            let anonymousOnly =
                SurfaceEnforcement.SurfaceRequirementRegistry.fromServerConfig {
                    ServerConfig.defaults with
                        Surfaces = Surfaces.anonymous
                }

            Expect.equal
                (SurfaceEnforcement.ReaderRouteClass.classify anonymousOnly "GET" "/api/x" null)
                SurfaceEnforcement.ReaderRouteClass.AnonymousOpen
                "the anonymous-only bridge"

        testCase
            "codec: a non-reader SurfaceDenied row is byte-identical to its pre-1006 form, and a legacy row decodes"
        <| fun _ ->
            let row = {
                Method = "POST"
                Path = "/api/TeamApi/AddTeamMember"
                SubjectKind = "user"
                SubjectId = Some "zoe"
                DenialCode = "team_required"
                Hint = Some "select_team"
                CorrelationId = None
                OccurredAt = DateTimeOffset(2026, 10, 17, 0, 0, 0, TimeSpan.Zero)
                RouteClass = None
                ReaderRoles = None
            }

            let legacy =
                "{\"Method\":\"POST\",\"Path\":\"/api/TeamApi/AddTeamMember\",\"SubjectKind\":\"user\",\"SubjectId\":\"zoe\",\"DenialCode\":\"team_required\",\"Hint\":\"select_team\",\"CorrelationId\":null,\"OccurredAt\":\"2026-10-17T00:00:00+00:00\"}"

            Expect.equal (AuditLog.serialiseAuditEvent (SurfaceDenied row)) legacy "no reader fields on a member's row"

            Expect.equal
                (AuditLog.tryDecodeAuditEvent "SurfaceDenied" legacy)
                (Ok(SurfaceDenied row))
                "a pre-1006 row decodes with both fields absent"

            let reader = {
                row with
                    SubjectKind = "publication-reader"
                    SubjectId = Some "rhea"
                    DenialCode = "publication_reader_not_admitted"
                    Hint = None
                    RouteClass = Some SurfaceEnforcement.ReaderRouteClass.TeamManagement
                    ReaderRoles = Some [ "board-readers" ]
            }

            let readerJson = AuditLog.serialiseAuditEvent (SurfaceDenied reader)

            Expect.stringContains readerJson "\"RouteClass\":\"team-management\"" "the reader's class"
            Expect.stringContains readerJson "\"ReaderRoles\":[\"board-readers\"]" "the reader's roles"

            Expect.equal
                (AuditLog.tryDecodeAuditEvent "SurfaceDenied" readerJson)
                (Ok(SurfaceDenied reader))
                "the reader row round-trips"
    ]

// ─── Publication readers granted inside the platform ─────────────────

let private boardGrant: PublicationReaderGrant = {
    PublishingScope = "team-a"
    Role = "board-readers"
}

/// A principal admitted on an in-platform grant alone: no asserted role.
let private grantOnlyReader = {
    AccessContexts.forSubject (AuthenticatedUser "gina") with
        Admission = PrincipalAdmission.PublicationReader
        PublicationGrants = [ boardGrant ]
}

/// A role source that declares `roles` for `team-a` only.
let private rolesFor (roles: string list) =
    { new IPublicationReaderRoleSource with
        member _.DeclaredRoles scope = async { return (if scope = "team-a" then roles else []) }
    }

let private inPlatformGrantTests =
    testList "Phase 1107 — publication readers granted inside the platform" [
        testCase "AudienceGate — the Publication arm admits an asserted role OR a grant of it, and nothing else"
        <| fun _ ->
            let page = PageAudience.Publication boardAudience
            let signedIn = AccessContexts.forSubject (AuthenticatedUser "gina")

            let cases = [
                "grant only",
                {
                    signedIn with
                        PublicationGrants = [ boardGrant ]
                },
                AudienceDecision.Allow
                "asserted only",
                {
                    signedIn with
                        TokenRoles = [ "board-readers" ]
                },
                AudienceDecision.Allow
                "both",
                {
                    signedIn with
                        TokenRoles = [ "board-readers" ]
                        PublicationGrants = [ boardGrant ]
                },
                AudienceDecision.Allow
                "neither", signedIn, AudienceDecision.Forbidden
                "a grant of another role",
                {
                    signedIn with
                        PublicationGrants = [
                            {
                                boardGrant with
                                    Role = "other-readers"
                            }
                        ]
                },
                AudienceDecision.Forbidden
                "the role granted in another scope",
                {
                    signedIn with
                        PublicationGrants = [
                            {
                                boardGrant with
                                    PublishingScope = "team-b"
                            }
                        ]
                },
                AudienceDecision.Forbidden
                "grant revoked (the next request carries none)",
                { signedIn with PublicationGrants = [] },
                AudienceDecision.Forbidden
            ]

            for label, ctx, expected in cases do
                Expect.equal (AudienceGate.evaluate ctx page) expected label

            // Every existing refusal still refuses: a member of the publishing
            // team with module permissions who is also the platform admin.
            let teamMember = {
                AccessContexts.forSubject (TeamMember("carol", "team-a")) with
                    ModulePermissions = ModulePermissions.Restricted(Map[("editor", [ ModulePermission.Read ])])
                    PlatformRole = Some PlatformRole.PlatformAdmin
            }

            Expect.equal (AudienceGate.evaluate teamMember page) AudienceDecision.Forbidden "no team / admin bypass"
            Expect.equal (AudienceGate.evaluate anon page) AudienceDecision.RequireAuthentication "anonymous: 401"

        testCase "AudienceGate — a grant is read by the Publication arm only, and a grant-only reader is confined"
        <| fun _ ->
            for audience in
                [
                    PageAudience.Authenticated
                    PageAudience.ScopeGated []
                    PageAudience.ScopeGated [ "board-readers" ]
                    PageAudience.ClientGated "gina"
                    PageAudience.Publication otherAudience
                ] do
                Expect.equal
                    (AudienceGate.evaluate grantOnlyReader audience)
                    AudienceDecision.Forbidden
                    $"%A{audience}: 403"

            Expect.equal (AudienceGate.evaluate grantOnlyReader PageAudience.Public) AudienceDecision.Allow "public"

            Expect.equal
                (AudienceGate.evaluate grantOnlyReader (PageAudience.Publication boardAudience))
                AudienceDecision.Allow
                "its own publication"

            // A member whose only connection to `board-readers` is a grant does
            // not hold that role for a ScopeGated page: the grant widens nothing
            // but the publication.
            let memberWithGrant = {
                AccessContexts.forSubject (AuthenticatedUser "gina") with
                    ModulePermissions = ModulePermissions.Restricted(Map[("viewer", [ ModulePermission.Read ])])
                    PublicationGrants = [ boardGrant ]
            }

            Expect.equal
                (AudienceGate.evaluate memberWithGrant (PageAudience.ScopeGated [ "board-readers" ]))
                AudienceDecision.Forbidden
                "a grant is not a ScopeGated role"

        testCaseAsync "the grant store — one scope, one role, one principal; idempotent; ids round-trip"
        <| async {
            let store = freshGrantStore ()

            let entry = {
                UserId = "gina@corp/x"
                Role = "board-readers"
            }

            let other = {
                PublishingScope = "team-b"
                Role = "other-readers"
            }

            let! r1 = store.Grant("team-a", entry, "olive")
            let! r2 = store.Grant("team-a", entry, "olive")
            let! _ = store.Grant("team-b", { entry with Role = "other-readers" }, "olive")
            Expect.isOk r1 "granted"
            Expect.isOk r2 "idempotent"

            let! grants = store.GrantsFor(UserId "gina@corp/x")

            Expect.equal
                (grants |> List.sortBy _.PublishingScope)
                [ boardGrant; other ]
                "every grant the principal holds, across scopes"

            let! none = store.GrantsFor(UserId "gina@corp")
            Expect.isEmpty none "a prefix of the user id holds nothing"

            let! listed = store.ListScope "team-a"
            Expect.equal listed [ entry ] "the scope's grants"

            let! wildcard = store.Grant("team-a", { entry with Role = "*" }, "olive")
            Expect.isError wildcard "a wildcard role is refused"
            let! blank = store.Grant("team-a", { entry with UserId = " " }, "olive")
            Expect.isError blank "a blank principal is refused"

            let! _ = store.Revoke("team-a", entry)
            let! after = store.GrantsFor(UserId "gina@corp/x")
            Expect.equal after [ other ] "revoked in team-a only"
        }

        testCaseAsync
            "the admin API — Owner or Admin of the publishing team only, declared roles only, every change audited"
        <| async {
            let blob = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()
            let notifications = InMemoryNotificationChannel(None) :> INotificationChannel

            let teams =
                TeamManagement.TeamStore(blob, notifications, Logger.silent) :> TeamManagement.ITeamStore

            let! _ = teams.CreateTeam(TeamId "team-a", "Team A")
            let! _ = teams.AddMember(TeamId "team-a", UserId "olive", TeamRole.Owner)
            let! _ = teams.AddMember(TeamId "team-a", UserId "mo", TeamRole.Member)
            let store = freshGrantStore ()
            let auditLog = TestAuditLog()

            let apiFor (subject: Subject) (platformAdmin: bool) =
                let services = ServiceCollection()

                services.AddSingleton<AccessContext>(
                    {
                        AccessContexts.forSubject subject with
                            PlatformRole =
                                (if platformAdmin then
                                     Some PlatformRole.PlatformAdmin
                                 else
                                     None)
                    }
                )
                |> ignore

                services.AddSingleton<TeamManagement.ITeamStore>(teams) |> ignore
                services.AddSingleton<IPublicationReaderGrantStore>(store) |> ignore

                services.AddSingleton<IPublicationReaderRoleSource>(rolesFor [ "board-readers" ])
                |> ignore

                services.AddSingleton<IAuditLog>(auditLog) |> ignore
                let ctx = DefaultHttpContext()
                ctx.RequestServices <- services.BuildServiceProvider()
                PublicationReaderApiHandler.publicationReaderApi ctx

            let owner = apiFor (TeamMember("olive", "team-a")) false

            let entry = {
                UserId = "gina"
                Role = "board-readers"
            }

            let! granted = owner.GrantReader entry
            Expect.isOk granted "the owner grants a declared role"

            let! undeclared = owner.GrantReader { entry with Role = "other-readers" }
            Expect.isError undeclared "a role no publication of the team declares is refused"

            let! byEmail =
                owner.GrantReader {
                    entry with
                        UserId = "gina@example.com"
                }

            Expect.isError byEmail "an address is refused where sign-in ids are not addresses"

            match! owner.ListReaders() with
            | Ok r ->
                Expect.equal r.PublishingScope "team-a" "the active team"
                Expect.equal r.DeclaredRoles [ "board-readers" ] "declared roles"
                Expect.equal r.Readers [ entry ] "the grant"
            | Error e -> failtest e

            let! byMember = (apiFor (TeamMember("mo", "team-a")) false).GrantReader entry
            Expect.isError byMember "a plain member is refused"

            let! byAdminOutside = (apiFor (AuthenticatedUser "root") true).GrantReader entry
            Expect.isError byAdminOutside "the platform admin outside the team is refused"

            let! byReader = (apiFor (PublicationReader "gina") false).ListReaders()
            Expect.isError byReader "a reader is refused"

            let! revoked = owner.RevokeReader entry
            Expect.isOk revoked "revoked"
            let! held = store.GrantsFor(UserId "gina")
            Expect.isEmpty held "the grant is gone"

            let audited =
                rowsOf auditLog
                |> Seq.choose (fun (scope, evt) ->
                    match evt with
                    | PublicationReaderGranted p -> Some(scope, "granted", p.ActorId, p.ReaderId, p.Role)
                    | PublicationReaderRevoked p -> Some(scope, "revoked", p.ActorId, p.ReaderId, p.Role)
                    | _ -> None)
                |> Seq.toList

            Expect.equal
                audited
                [
                    "team-a", "granted", "olive", "gina", "board-readers"
                    "team-a", "revoked", "olive", "gina", "board-readers"
                ]
                "one row per change, under the publishing scope; refusals record nothing"
        }
    ]

let private refusedCredentialTests =
    testList "a refused credential reaches the audit trail with its reason" [
        testCase "only a member of the vocabulary is read back off a request"
        <| fun _ ->
            let items =
                Collections.Generic.Dictionary<obj, obj>() :> Collections.Generic.IDictionary<obj, obj>

            Expect.isNone (CredentialRefusal.ofItems items) "nothing stamped"

            for reasonClass in CredentialRefusal.all do
                CredentialRefusal.stamp items reasonClass
                Expect.equal (CredentialRefusal.ofItems items) (Some reasonClass) reasonClass

            CredentialRefusal.stamp items "eyJhbGciOiJSUzI1NiJ9.payload.signature"
            Expect.isNone (CredentialRefusal.ofItems items) "a stamped token is never read back as a class"

            Expect.equal
                (List.distinct CredentialRefusal.all).Length
                CredentialRefusal.all.Length
                "every class is distinct"
    ]

// ── an application user who also reads a publication ──
let private applicationUserReaderTests =
    testList "an application user who also reads a publication" [
        testCase
            "holding the reader role, from the identity provider or by a grant, a user reads the page and keeps its access"
        <| fun _ ->
            let page = PageAudience.Publication boardAudience
            let user = AccessContexts.forSubject (TeamMember("gina", "team-a"))

            for label, reader in
                [
                    "the role from the identity provider",
                    {
                        user with
                            TokenRoles = [ "board-readers" ]
                    }
                    "the role granted for the scope",
                    {
                        user with
                            PublicationGrants = [ boardGrant ]
                    }
                ] do
                Expect.isFalse (AccessContext.isPublicationReader reader) $"{label}: still a user"

                Expect.equal
                    (AudienceGate.evaluate reader page)
                    AudienceDecision.Allow
                    $"{label}: reads the publication"

                for audience in [ PageAudience.Authenticated; PageAudience.ScopeGated [] ] do
                    Expect.equal
                        (AudienceGate.evaluate reader audience)
                        AudienceDecision.Allow
                        $"{label}: keeps %A{audience}"

            Expect.equal (AudienceGate.evaluate user page) AudienceDecision.Forbidden "a user without the role: 403"

            Expect.equal
                (AudienceGate.evaluate user PageAudience.Authenticated)
                AudienceDecision.Allow
                "and keeps its access"

            let readerOnly = {
                AccessContexts.forSubject (AuthenticatedUser "rhea") with
                    TokenRoles = [ "board-readers" ]
                    Admission = PrincipalAdmission.PublicationReader
            }

            Expect.equal
                (AudienceGate.evaluate readerOnly page)
                AudienceDecision.Allow
                "a reader who is not a user reads it"

            for audience in [ PageAudience.Authenticated; PageAudience.ScopeGated [] ] do
                Expect.equal
                    (AudienceGate.evaluate readerOnly audience)
                    AudienceDecision.Forbidden
                    $"a reader who is not a user stays confined from %A{audience}"
    ]

/// A reader and a member, as any provider may answer them.
let private publicationPeople = [
    {
        FakeSignIn.person "rhea" with
            DirectoryRoles = [ "board-readers" ]
            Admission = PrincipalAdmission.PublicationReader
    }
    FakeSignIn.person "alice"
]

let private admittedReaderTests =
    testList "a publication reader, whichever provider admitted it" [
        testCaseAsync "it reads its publication and is refused every other page and route"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore

            let! _ =
                store.PublishTagged("team-a", "Board", None, reportDocument "Board report team-a" None, [ "run:board" ])

            use! host =
                startHostWithApi
                    (publicationApi store events)
                    authenticatedSurface
                    (FakeSignIn.provider publicationPeople)
                    (fun services -> services.AddSingleton<IEventStore>(events) |> ignore)
                    (scopeProbeRoute :: appApiRoutes)

            use client = host.GetTestClient()

            let status verb who path = async {
                let! status, _ = sendMethod client verb (Some(FakeSignIn.tokenFor who)) path
                return $"{who} {path}", status
            }

            let! got =
                Async.Sequential [
                    status HttpMethod.Get "rhea" "/reports/latest"
                    status HttpMethod.Get "rhea" "/other/latest"
                    status HttpMethod.Get "rhea" "/members"
                    status HttpMethod.Get "rhea" "/open"
                    status HttpMethod.Get "rhea" "/api/x"
                    status HttpMethod.Post "rhea" "/api/ai/chat"
                    status HttpMethod.Get "alice" "/reports/latest"
                    status HttpMethod.Get "alice" "/members"
                    status HttpMethod.Get "alice" "/api/x"
                ]

            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal
                (List.ofArray got)
                [
                    "rhea /reports/latest", 200
                    "rhea /other/latest", 403
                    "rhea /members", 403
                    "rhea /open", 200
                    "rhea /api/x", 403
                    "rhea /api/ai/chat", 403
                    "alice /reports/latest", 403
                    "alice /members", 200
                    "alice /api/x", 200
                ]
                "the reader is confined to its publication; the member is not a reader"
        }

        testCaseAsync "an /api route open to an anonymous caller refuses it"
        <| async {
            use! host =
                startHostWith Surfaces.anonymous (FakeSignIn.provider publicationPeople) ignore anonymousOpenApiRoutes

            use client = host.GetTestClient()

            for path in [ "/api/x"; "/api/notifications"; "/api/ai/events" ] do
                let! readerStatus, body = sendMethod client HttpMethod.Get (Some(FakeSignIn.tokenFor "rhea")) path
                let! anonymousStatus, _ = sendMethod client HttpMethod.Get None path
                Expect.equal anonymousStatus 200 $"{path}: open to an anonymous caller"
                Expect.equal readerStatus 403 $"{path}: a reader is refused"
                Expect.stringContains body "publication_reader_not_admitted" $"{path}: refused as a reader"

            do! host.StopAsync() |> Async.AwaitTask
        }
    ]

let tests =
    testList "GatedSsr (Phase 86)" [
        parseTests
        gateTests
        handlerTests
        refusalPageTests
        exclusionTests
        pipelineTests
        claimMappingTests
        publicationUnitTests
        publicationReaderSubjectTests
        admittedReaderTests
        readerRefusalAuditTests
        inPlatformGrantTests
        refusedCredentialTests
        applicationUserReaderTests
    ]