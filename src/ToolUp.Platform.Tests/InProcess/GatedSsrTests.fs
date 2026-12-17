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
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let private defaultWording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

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
let private user = AccessContexts.forSubject (AuthenticatedUser "u1")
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

// ─── 3. Handler authorization pre-check ─────────────────────────────

let private layouts: Map<LayoutName, PublicPage -> XmlNode> =
    Map[(LayoutName "page", (fun (p: PublicPage) -> html [] [ body [] [ str p.Title ] ]))]

let private mkPage (slug: string) (audience: PageAudience) : PublicPage = {
    Slug = Slug slug
    Title = $"Title-{slug}"
    Description = ""
    Body = Html $"body-{slug}"
    Layout = LayoutName "page"
    Frontmatter = Map.empty
    PublishedAt = None
    Collection = None
    Status = Published
    Audience = audience
}

let private mkApi (pages: Map<string, PublicPage>) : IPublicContentApi =
    { new IPublicContentApi with
        member _.GetPage slug = async { return Map.tryFind slug pages }
        member _.ListPages _ = async { return pages |> Map.toList |> List.map snd }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }
        member _.GetPageInContext(slug, _ctx) = async { return Map.tryFind slug pages }
    }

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

let private base64Url (bytes: byte[]) =
    Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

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

/// The pages of the probe: one per audience.
let private pipelinePages =
    [
        mkPage "open" PageAudience.Public
        mkPage "members" PageAudience.Authenticated
        mkPage "editors" (PageAudience.ScopeGated [ "editor" ])
        mkPage "client-alice" (PageAudience.ClientGated "alice")
        mkPage "client-team-a" (PageAudience.ClientGated "team-a")
    ]
    |> List.map (fun p -> Slug.value p.Slug, p)
    |> Map.ofList

/// Build a host whose request pipeline is the SDK's, in the SDK's order:
/// `ScopeResolutionMiddleware` → `SurfaceEnforcementMiddleware` → routes,
/// with the SDK's own scope-resolution registrations (the `ISubjectResolver`
/// and the scoped `AccessContext` factory). The routes are an `/api/x`
/// control and the public-page catch-all.
///
/// Team data: `team-a` has members `carol` (holds `editor`), `dave` (holds
/// only `viewer`) and `erin` (no permissions configured at all). `alice`
/// and `bob` belong to no team.
let private startHostWithApi
    (api: IPublicContentApi)
    (surfaces: SurfaceProfile list)
    (auth: IAuthProvider)
    (configure: IServiceCollection -> unit)
    (extraRoutes: HttpHandler list)
    : Async<IHost> =
    async {
        let config = {
            ServerConfig.defaults with
                Surfaces = surfaces
        }

        let hasTeams = DeploymentConfig.hasTeamScope config
        let blob = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()
        let notifications = InMemoryNotificationChannel(None) :> INotificationChannel
        let teamStore = TeamManagement.TeamStore(blob, notifications, Logger.silent)

        let permissionStore =
            PermissionStore.PermissionStore(blob) :> PermissionStore.IPermissionStore

        if hasTeams then
            let teams = teamStore :> TeamManagement.ITeamStore
            let! _ = teams.CreateTeam(TeamId "team-a", "Team A")

            for userId in [ "carol"; "dave"; "erin" ] do
                let! _ = teams.AddMember(TeamId "team-a", UserId userId, TeamRole.Member)
                let! _ = teams.SetActiveTeam(UserId userId, TeamId "team-a")
                ()

            let! _ =
                permissionStore.SetMemberPermissions(
                    TeamId "team-a",
                    UserId "carol",
                    "editor",
                    [ ModulePermission.Read ]
                )

            let! _ =
                permissionStore.SetMemberPermissions(
                    TeamId "team-a",
                    UserId "dave",
                    "viewer",
                    [ ModulePermission.Read ]
                )

            ()

        let host =
            Host
                .CreateDefaultBuilder()
                .ConfigureWebHostDefaults(fun webHost ->
                    webHost
                        .UseTestServer()
                        .ConfigureServices(fun services ->
                            services.AddGiraffe() |> ignore
                            services.AddDataProtection() |> ignore
                            services.AddSingleton<ILogger>(Logger.silent) |> ignore
                            services.AddSingleton<IAuthProvider>(auth) |> ignore

                            if hasTeams then
                                services.AddSingleton<TeamManagement.ITeamStore>(teamStore) |> ignore

                            configure services

                            services.AddSingleton<PermissionStore.IPermissionStore>(permissionStore)
                            |> ignore

                            ComposeScopeResolver.registerScopeResolution
                                services
                                config
                                (if hasTeams then Some teamStore else None)
                                notifications
                                Logger.silent
                                []
                                []
                                []
                                None)
                        .Configure(fun (app: IApplicationBuilder) ->
                            app.UseMiddleware<Middleware.ScopeResolutionMiddleware>(config) |> ignore
                            app.UseMiddleware<SurfaceEnforcement.SurfaceEnforcementMiddleware>() |> ignore

                            app.UseGiraffe(
                                choose [
                                    yield! extraRoutes
                                    route "/api/x" >=> text "api"
                                    PublicPageHandler.handler api layouts
                                ]
                            ))
                    |> ignore)
                .Build()

        do! host.StartAsync() |> Async.AwaitTask
        return host
    }

let private startHostWith
    (surfaces: SurfaceProfile list)
    (auth: IAuthProvider)
    (configure: IServiceCollection -> unit)
    (extraRoutes: HttpHandler list)
    : Async<IHost> =
    startHostWithApi (mkApi pipelinePages) surfaces auth configure extraRoutes

let private startHost (surfaces: SurfaceProfile list) : Async<IHost> =
    startHostWith surfaces (authProvider ()) ignore []

/// The credential a request carries.
type private Credential =
    | NoCredential
    | GarbageBearer
    | Bearer of userId: string
    | SessionCookie of sessionId: string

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

/// The authenticated deployment of the probe, plus a team surface so a
/// principal can actually hold a role.
let private authenticatedSurface = [ SurfaceProfile.individual; SurfaceProfile.team ]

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

// ─── 6. Readers governed by the identity provider ────────────────────
//
// The directory half of gated SSR: the OIDC provider maps the token's
// role and group claims onto `AuthenticatedUser.DirectoryRoles` (`ClaimMapping`;
// page audiences only, never API roles without an allow-list),
// the `AccessContext` factory carries them as `TokenRoles`, and
// `ScopeGated` reads them beside module permissions. Layer 6a drives the
// shipped claim mapping and admission gate directly; 6b drives real RS256
// tokens from the mock issuer through the real middleware, the real
// factory and the real page handler — no injected `AccessContext`; 6c
// drives the interactive sign-in end to end.

/// An UNSIGNED token around `payload` — enough for the post-validation
/// projection, which by contract reads already-trusted bytes and performs
/// no validation of its own.
let private rawToken (payload: string) =
    let enc (s: string) = base64Url (Encoding.UTF8.GetBytes s)
    let header = enc """{"alg":"RS256","kid":"k"}"""
    header + "." + enc payload + ".sig"

let private mapWith (mapping: ClaimMapping) (payload: string) =
    let baseUser = {
        AuthenticatedUser.anonymous with
            UserId = UserId "u"
            DisplayName = "u"
    }

    ToolUp.AuthProviders.OidcAuthProvider.applyValidatedClaimMapping mapping (rawToken payload) baseUser

let private rolesOf mapping payload =
    match mapWith mapping payload with
    | Ok u -> Ok u.DirectoryRoles
    | Error(claim, _) -> Error claim

let private claimMappingTests =
    let groupsAliased = {
        ClaimMapping.directoryRoles with
            GroupAliases = Map["0b3e-finance", "finance"]
    }

    testList "Phase 987 — role and group claims (ClaimMapping)" [
        testCase "roles and groups become directory roles; a group alias renames, an unaliased id is kept"
        <| fun _ ->
            Expect.equal
                (rolesOf groupsAliased """{"roles":["editor","reader"],"groups":["0b3e-finance","77aa"]}""")
                (Ok [ "editor"; "reader"; "finance"; "77aa" ])
                "both claims, aliases applied"

        testCase "a single-string claim is one role; an absent claim is none"
        <| fun _ ->
            Expect.equal (rolesOf ClaimMapping.directoryRoles """{"roles":"editor"}""") (Ok [ "editor" ]) "string"
            Expect.equal (rolesOf ClaimMapping.directoryRoles """{"sub":"u"}""") (Ok []) "absent"

        testCase "a mapping that names no role claim maps none, whatever the token carries"
        <| fun _ ->
            let idOnly = {
                ClaimMapping.none with
                    TenantIdClaim = Some "tid"
            }

            Expect.equal (rolesOf idOnly """{"tid":"t1","roles":["editor"]}""") (Ok []) "roles ignored"

        testCase "malformed role claims fail closed, naming the claim"
        <| fun _ ->
            for payload, claim in
                [
                    """{"roles":42}""", "roles"
                    """{"roles":{"x":1}}""", "roles"
                    """{"roles":["editor",7]}""", "roles"
                    """{"roles":["editor",""]}""", "roles"
                    """{"roles":"   "}""", "roles"
                    """{"roles":null}""", "roles"
                    """{"groups":[true]}""", "groups"
                ] do
                Expect.equal (rolesOf ClaimMapping.directoryRoles payload) (Error claim) payload

        testCase "a group overage is refused, never read as 'no groups'"
        <| fun _ ->
            let payload =
                """{"roles":["editor"],"_claim_names":{"groups":"src1"},"_claim_sources":{"src1":{"endpoint":"https://graph.example/x"}}}"""

            match mapWith ClaimMapping.directoryRoles payload with
            | Error(claim, reason) ->
                Expect.equal claim "groups" "the overage claim is named"
                Expect.stringContains reason "overage" "the reason says why"
            | Ok u -> failtestf "an overage must not map; got roles %A" u.DirectoryRoles

        testCase "the overage check applies to the claim that is named, not to every claim"
        <| fun _ ->
            let rolesOnly = {
                ClaimMapping.none with
                    RolesClaim = Some "roles"
            }

            Expect.equal
                (rolesOf rolesOnly """{"roles":["editor"],"_claim_names":{"groups":"src1"}}""")
                (Ok [ "editor" ])
                "groups is not mapped here, so its overage is not this mapping's concern"

        testCase "admission — AllowedTenants admits a listed tenant and refuses others"
        <| fun _ ->
            let gate = {
                ClaimMapping.none with
                    TenantIdClaim = Some "tid"
                    AllowedTenants = [ "t-ours" ]
            }

            let admit payload =
                mapWith gate payload
                |> Result.mapError fst
                |> Result.bind (ToolUp.AuthProviders.OidcAuthProvider.applyAdmission gate >> Result.mapError id)
                |> Result.isOk

            Expect.isTrue (admit """{"tid":"t-ours"}""") "listed tenant admitted"
            Expect.isFalse (admit """{"tid":"t-theirs"}""") "other tenant refused"

        testCase "admission — AllowedTenants without TenantIdClaim refuses every principal"
        <| fun _ ->
            let gate = {
                ClaimMapping.none with
                    AllowedTenants = [ "t-ours" ]
            }

            let user = {
                AuthenticatedUser.anonymous with
                    UserId = UserId "u"
                    TenantId = None
            }

            match ToolUp.AuthProviders.OidcAuthProvider.applyAdmission gate user with
            | Error reason -> Expect.stringContains reason "TenantIdClaim" "the misconfiguration is named"
            | Ok _ -> failtest "no tenant can be read, so nobody is admitted"

        testCase "admission — RequiredRoles admits a holder of any listed role, after aliasing"
        <| fun _ ->
            let gate = {
                groupsAliased with
                    RequiredRoles = [ "finance"; "auditor" ]
            }

            let admit payload =
                match mapWith gate payload with
                | Ok u -> ToolUp.AuthProviders.OidcAuthProvider.applyAdmission gate u |> Result.isOk
                | Error _ -> false

            Expect.isTrue (admit """{"groups":["0b3e-finance"]}""") "aliased group satisfies the gate"
            Expect.isFalse (admit """{"roles":["editor"]}""") "a holder of no listed role is refused"
            Expect.isFalse (admit """{"sub":"u"}""") "a principal with no roles is refused"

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

// ─── 6b. the composed pipeline, with the mock OIDC issuer ────────────

/// One mock issuer for the whole section — Kestrel on a loopback port.
let private issuer =
    lazy (MockOidcServer.start MockOidcServer.MockOidcConfig.defaults)

let private oidcProviderWith (mapping: ClaimMapping) : IAuthProvider =
    let s = issuer.Force()

    ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith (new HttpClient()) None {
        Issuer = Some s.IssuerUrl
        Audience = None
        KeySource = JwksDiscovery s.IssuerUrl
        TokenLocation = BearerOrCookie AuthSession.CookieName
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = Some mapping
    }

let private directoryMapping = {
    ClaimMapping.directoryRoles with
        GroupAliases = Map["0b3e-finance", "finance"]
}

/// A request to `path` carrying `token` (if any) as a bearer, optionally
/// as a browser page navigation (`Accept: text/html`).
let private sendToken (client: HttpClient) (token: string option) (navigation: bool) (path: string) = async {
    use request = new HttpRequestMessage(HttpMethod.Get, path)

    token
    |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

    if navigation then
        request.Headers.Add("Accept", "text/html")

    use! response = client.SendAsync request |> Async.AwaitTask
    let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask

    let location =
        match response.Headers.Location with
        | null -> None
        | l -> Some(string l)

    return int response.StatusCode, body, location
}

let private directoryPipelineTests =
    testList "Phase 987 — directory roles through the composed pipeline" [
        testCaseAsync "no token → 401; a non-member with the matching role → 200; wrong role → 403; no role → 403"
        <| async {
            let s = issuer.Force()
            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) ignore []
            use client = host.GetTestClient()

            let token sub (claims: (string * obj) list) = Some(s.MintTokenFor(sub, claims))

            let cells = [
                // no token at all
                "no token", None, "/editors", 401
                "no token", None, "/open", 200
                // zoe: in no team, holds `editor` in the directory only
                "zoe editor", token "zoe" [ "roles", box [| "editor" |] ], "/editors", 200
                "zoe editor", token "zoe" [ "roles", box [| "editor" |] ], "/members", 200
                // yuri: signed in, wrong role
                "yuri viewer", token "yuri" [ "roles", box [| "viewer" |] ], "/editors", 403
                // erin: team member with no permissions configured, no roles
                "erin none", token "erin" [], "/editors", 403
                // a group, aliased to the role the page names
                "xavi group", token "xavi" [ "groups", box [| "0b3e-finance"; "editor" |] ], "/editors", 200
                // a malformed role claim rejects the token: 401, not a silent 403
                "wanda malformed", token "wanda" [ "roles", box 42 ], "/editors", 401
                // carol's module permission still admits her without a token role
                "carol rbac", token "carol" [], "/editors", 200
            ]

            let! results =
                cells
                |> List.map (fun (label, tok, path, expected) -> async {
                    let! status, body, _ = sendToken client tok false path
                    return label, path, expected, status, body
                })
                |> Async.Sequential

            do! host.StopAsync() |> Async.AwaitTask

            let mismatches =
                results
                |> Array.choose (fun (label, path, expected, status, _) ->
                    if status <> expected then
                        Some $"{label} GET {path}: expected {expected}, got {status}"
                    else
                        None)

            Expect.isEmpty mismatches ("mismatched: " + String.concat "; " mismatches)

            for label, path, _, status, body in results do
                if status = 401 || status = 403 then
                    Expect.isFalse
                        (body.Contains "Title-")
                        $"{label} GET {path}: a refused page carries no page content"
                elif status = 200 then
                    // The falsifier for the line above: a served page does
                    // carry the marker.
                    Expect.stringContains body "Title-" $"{label} GET {path}: a served page carries its content"
        }

        testCaseAsync "a directory role change changes access on the next token, with no change in the app"
        <| async {
            let s = issuer.Force()
            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) ignore []
            use client = host.GetTestClient()

            let! before, _, _ = sendToken client (Some(s.MintTokenFor("vic", []))) false "/editors"

            let! granted, _, _ =
                sendToken client (Some(s.MintTokenFor("vic", [ "roles", box [| "editor" |] ]))) false "/editors"

            let! removed, _, _ = sendToken client (Some(s.MintTokenFor("vic", [ "roles", box [||] ]))) false "/editors"
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (before, granted, removed) (403, 200, 403) "granted, then removed, in the directory"
        }

        testCaseAsync "with an InteractiveSignIn registered, a credential-less navigation is redirected — and only that"
        <| async {
            let s = issuer.Force()

            let register (services: IServiceCollection) =
                services.AddSingleton<InteractiveSignIn>({ SignInPath = "/auth/sign-in" })
                |> ignore

            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) register []
            use client = host.GetTestClient()

            let! navStatus, _, navLocation = sendToken client None true "/editors?tab=q3"
            let! fetchStatus, _, _ = sendToken client None false "/editors"

            let! wrongRole, _, wrongLocation =
                sendToken client (Some(s.MintTokenFor("yuri", [ "roles", box [| "viewer" |] ]))) true "/editors"

            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal navStatus 302 "a browser navigation is sent to sign in"

            Expect.equal
                navLocation
                (Some "/auth/sign-in?returnUrl=%2Feditors%3Ftab%3Dq3")
                "to the sign-in route, carrying the page and its query"

            Expect.equal fetchStatus 401 "a non-navigation request keeps the bare 401"
            Expect.equal wrongRole 403 "a signed-in principal who is refused is never redirected"
            Expect.isNone wrongLocation "no redirect on 403"
        }
    ]

// ─── 6c. interactive sign-in, end to end ─────────────────────────────

/// The value of the `name` cookie a response sets, with its attributes.
let private setCookie (response: HttpResponseMessage) (name: string) : string option =
    match response.Headers.TryGetValues "Set-Cookie" with
    | true, values -> values |> Seq.tryFind (fun v -> v.StartsWith(name + "="))
    | _ -> None

let private cookieValue (header: string) =
    let pair = header.Split(';')[0]
    pair.Substring(pair.IndexOf '=' + 1)

let private signInTests =
    testList "Phase 987 — interactive SSR sign-in (authorization code + PKCE)" [
        testCaseAsync "a link opened cold signs the reader in and returns them to the page"
        <| async {
            let s = issuer.Force()

            let signInConfig =
                ToolUp.AuthProviders.OidcSsrSignIn.defaults
                    $"{s.IssuerUrl}/authorize"
                    $"{s.IssuerUrl}/token"
                    "gated-ssr-client"
                    "http://localhost/auth/callback"

            let register (services: IServiceCollection) =
                ToolUp.AuthProviders.OidcSsrSignIn.register services signInConfig |> ignore

            let routes = [ ToolUp.AuthProviders.OidcSsrSignIn.routes (new HttpClient()) signInConfig ]

            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) register routes
            use client = host.GetTestClient()

            use idp = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))

            let get (path: string) (cookies: (string * string) list) = async {
                use request = new HttpRequestMessage(HttpMethod.Get, path)
                request.Headers.Add("Accept", "text/html")

                if not cookies.IsEmpty then
                    request.Headers.Add("Cookie", cookies |> List.map (fun (k, v) -> $"{k}={v}") |> String.concat "; ")

                let! response = client.SendAsync request |> Async.AwaitTask
                return response
            }

            // The directory says zoe holds `editor`.
            s.SetSignInIdentity("zoe", [ "roles", box [| "editor" |] ])

            // 1. the page sends a cold browser to sign in
            use! page = get "/editors" []
            Expect.equal (int page.StatusCode) 302 "redirected to sign in"
            let signInPath = string page.Headers.Location

            // 2. the sign-in route seals its state and goes to the IdP
            use! start = get signInPath []
            Expect.equal (int start.StatusCode) 302 "redirected to the IdP"
            let authorize = string start.Headers.Location
            Expect.stringStarts authorize $"{s.IssuerUrl}/authorize?" "to the authorization endpoint"
            Expect.stringContains authorize "code_challenge_method=S256" "with a PKCE challenge"

            let stateCookie =
                setCookie start ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName
                |> Option.defaultWith (fun () -> failtest "the sign-in state cookie is set")

            Expect.stringContains (stateCookie.ToLowerInvariant()) "httponly" "the state cookie is HttpOnly"

            Expect.stringContains
                (stateCookie.ToLowerInvariant())
                "samesite=lax"
                "and Lax, so the IdP's return carries it"

            // 3. the IdP authenticates and redirects back with a code
            use! fromIdp = idp.GetAsync authorize |> Async.AwaitTask
            let callback = Uri(string fromIdp.Headers.Location)
            Expect.equal callback.AbsolutePath "/auth/callback" "back to the callback"

            // 4. the callback exchanges the code and sets the session
            use! landed =
                get callback.PathAndQuery [
                    ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName, cookieValue stateCookie
                ]

            Expect.equal (int landed.StatusCode) 302 "signed in"
            Expect.equal (string landed.Headers.Location) "/editors" "returned to the page that was asked for"

            let session =
                setCookie landed AuthSession.CookieName
                |> Option.defaultWith (fun () -> failtest "the session cookie is set")

            let lower = session.ToLowerInvariant()
            Expect.stringContains lower "httponly" "the session cookie is HttpOnly"
            Expect.stringContains lower "samesite=lax" "and SameSite=Lax"

            // 5. the page is now served
            use! reread = get "/editors" [ AuthSession.CookieName, cookieValue session ]
            let! body = reread.Content.ReadAsStringAsync() |> Async.AwaitTask
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (int reread.StatusCode) 200 "the signed-in reader holds the role"
            Expect.stringContains body "Title-editors" "and receives the page"
        }

        testCaseAsync "a signed-in reader without the role lands on 403, not back in the sign-in"
        <| async {
            let s = issuer.Force()

            let signInConfig =
                ToolUp.AuthProviders.OidcSsrSignIn.defaults
                    $"{s.IssuerUrl}/authorize"
                    $"{s.IssuerUrl}/token"
                    "gated-ssr-client"
                    "http://localhost/auth/callback"

            let register (services: IServiceCollection) =
                ToolUp.AuthProviders.OidcSsrSignIn.register services signInConfig |> ignore

            let routes = [ ToolUp.AuthProviders.OidcSsrSignIn.routes (new HttpClient()) signInConfig ]
            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) register routes
            use client = host.GetTestClient()
            use idp = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))
            s.SetSignInIdentity("yuri", [ "roles", box [| "viewer" |] ])

            use! start = client.GetAsync "/auth/sign-in?returnUrl=%2Feditors" |> Async.AwaitTask

            let stateCookie =
                setCookie start ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName |> Option.get

            use! fromIdp = idp.GetAsync(string start.Headers.Location) |> Async.AwaitTask
            let callback = Uri(string fromIdp.Headers.Location)

            use callbackRequest = new HttpRequestMessage(HttpMethod.Get, callback.PathAndQuery)

            callbackRequest.Headers.Add(
                "Cookie",
                $"{ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName}={cookieValue stateCookie}"
            )

            use! landed = client.SendAsync callbackRequest |> Async.AwaitTask
            let session = setCookie landed AuthSession.CookieName |> Option.get

            use pageRequest = new HttpRequestMessage(HttpMethod.Get, "/editors")
            pageRequest.Headers.Add("Accept", "text/html")
            pageRequest.Headers.Add("Cookie", $"{AuthSession.CookieName}={cookieValue session}")
            use! page = client.SendAsync pageRequest |> Async.AwaitTask
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (int page.StatusCode) 403 "refused, and not redirected"
            Expect.isNull page.Headers.Location "no redirect"
        }

        testCaseAsync "a signed-in member no surface serves is refused, not sent back round the sign-in"
        <| async {
            let s = issuer.Force()

            let signInConfig =
                ToolUp.AuthProviders.OidcSsrSignIn.defaults
                    $"{s.IssuerUrl}/authorize"
                    $"{s.IssuerUrl}/token"
                    "gated-ssr-client"
                    "http://localhost/auth/callback"

            let register (services: IServiceCollection) =
                ToolUp.AuthProviders.OidcSsrSignIn.register services signInConfig |> ignore

            let routes = [ ToolUp.AuthProviders.OidcSsrSignIn.routes (new HttpClient()) signInConfig ]
            use! host = startHostWith Surfaces.team (oidcProviderWith directoryMapping) register routes
            use client = host.GetTestClient()
            use idp = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))
            s.SetSignInIdentity("mia", [ "roles", box [| "editor" |] ])

            let requestPage (cookie: string option) (navigation: bool) = async {
                use request = new HttpRequestMessage(HttpMethod.Get, "/editors")

                if navigation then
                    request.Headers.Add("Accept", "text/html")

                cookie
                |> Option.iter (fun c -> request.Headers.Add("Cookie", $"{AuthSession.CookieName}={c}"))

                use! response = client.SendAsync request |> Async.AwaitTask

                let location =
                    match response.Headers.Location with
                    | null -> None
                    | l -> Some(string l)

                return int response.StatusCode, location
            }

            let! cold = requestPage None true
            use! start = client.GetAsync "/auth/sign-in?returnUrl=%2Feditors" |> Async.AwaitTask

            let stateCookie =
                setCookie start ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName |> Option.get

            use! fromIdp = idp.GetAsync(string start.Headers.Location) |> Async.AwaitTask
            let callback = Uri(string fromIdp.Headers.Location)

            use callbackRequest = new HttpRequestMessage(HttpMethod.Get, callback.PathAndQuery)

            callbackRequest.Headers.Add(
                "Cookie",
                $"{ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName}={cookieValue stateCookie}"
            )

            use! landed = client.SendAsync callbackRequest |> Async.AwaitTask
            let session = setCookie landed AuthSession.CookieName |> Option.get |> cookieValue

            let! navigation = requestPage (Some session) true
            let! fetch = requestPage (Some session) false
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (fst cold) 302 "with no credential, a navigation is sent to sign in"
            Expect.equal (int landed.StatusCode) 302 "the provider admits the token, so the callback succeeds"
            Expect.equal navigation (403, None) "the navigation ends in a refusal, with no redirect"
            Expect.equal fetch (401, None) "a non-navigation request keeps the 401 it had"
        }

        testCaseAsync "a forged state, a missing state cookie and a foreign return URL are refused"
        <| async {
            let s = issuer.Force()

            let signInConfig =
                ToolUp.AuthProviders.OidcSsrSignIn.defaults
                    $"{s.IssuerUrl}/authorize"
                    $"{s.IssuerUrl}/token"
                    "gated-ssr-client"
                    "http://localhost/auth/callback"

            let routes = [ ToolUp.AuthProviders.OidcSsrSignIn.routes (new HttpClient()) signInConfig ]
            use! host = startHostWith authenticatedSurface (oidcProviderWith directoryMapping) ignore routes
            use client = host.GetTestClient()
            use idp = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))
            s.SetSignInIdentity("zoe", [ "roles", box [| "editor" |] ])

            // An open-redirect attempt is replaced by `/`.
            use! start =
                client.GetAsync "/auth/sign-in?returnUrl=%2F%2Fevil.example%2Fx"
                |> Async.AwaitTask

            let stateCookie =
                setCookie start ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName |> Option.get

            use! fromIdp = idp.GetAsync(string start.Headers.Location) |> Async.AwaitTask
            let callback = Uri(string fromIdp.Headers.Location)

            let callbackWith (pathAndQuery: string) (cookie: string option) = async {
                use request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery)

                cookie
                |> Option.iter (fun c ->
                    request.Headers.Add("Cookie", $"{ToolUp.AuthProviders.OidcSsrSignIn.StateCookieName}={c}"))

                let! response = client.SendAsync request |> Async.AwaitTask
                return response
            }

            let forged = callback.PathAndQuery.Replace("state=", "state=forged")

            use! forgedResponse = callbackWith forged (Some(cookieValue stateCookie))
            use! noCookie = callbackWith callback.PathAndQuery None
            use! good = callbackWith callback.PathAndQuery (Some(cookieValue stateCookie))
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (int forgedResponse.StatusCode) 400 "a state that does not match is refused"
            Expect.isNone (setCookie forgedResponse AuthSession.CookieName) "and sets no session"
            Expect.equal (int noCookie.StatusCode) 400 "a callback with no sealed state is refused"
            Expect.isNone (setCookie noCookie AuthSession.CookieName) "and sets no session"
            Expect.equal (int good.StatusCode) 302 "the genuine callback signs in"
            Expect.equal (string good.Headers.Location) "/" "to `/`, not to the foreign return URL"
        }
    ]

// ─── 7. A publication audience ───────────────────────────────────────
//
// Readers who are NOT app users read one publishing scope's published
// reports and nothing else. 7a pins the pure parts (admission, the
// provider's build refusal, the audience decision, the API confinement,
// the read helper's disclosure re-check and audit); 7b drives real RS256
// tokens through the composed pipeline — the OIDC provider's admission,
// the scope-resolution middleware, surface enforcement, the AccessContext
// factory and the page handler — with a narrative published in the
// publishing team's scope.

/// The publication mapping of the probe: the app's members hold `app-user`
/// (the member rule); the board group, named by its alias, reads the board
/// reports. The group's object id lives here — configuration — only.
let private publicationMapping = {
    ClaimMapping.directoryRoles with
        GroupAliases = Map["7f1c-board", "board-readers"]
        RequiredRoles = [ "app-user" ]
        PublicationReaders = [ "board-readers" ]
}

let private boardAudience: PublicationAudience = {
    Readers = [ "board-readers" ]
    PublishingScope = "team-a"
}

let private otherAudience: PublicationAudience = {
    Readers = [ "other-readers" ]
    PublishingScope = "team-b"
}

let private reportDocument (title: string) (factRef: string option) : ToolUp.Platform.Narrative.NarrativeDocument = {
    Title = title
    Subtitle = None
    Sections = [
        {
            Id = "headline"
            Heading = "Headline"
            Subheading = None
            Elements = [
                ToolUp.Platform.Narrative.Paragraph [ ToolUp.Platform.Narrative.Metric("Revenue", "1,204", factRef) ]
            ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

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

let private auditJson = JsonSerializerOptions(JsonSerializerDefaults.Web)

let private publicationRows (events: IEventStore) (scopeId: string) = async {
    let! rows = events.ReadBySource(scopeId, PublicationAudit.SourceModule)

    return
        rows
        |> List.map (fun e -> e.EventType, JsonSerializer.Deserialize<PublicationAuditRow>(e.Payload, auditJson))
}

let private publicationUnitTests =
    testList "Phase 996 — publication audience (pure)" [
        testCase "no publication audience configured: every admission is Member, exactly as before"
        <| fun _ ->
            Expect.equal AuthenticatedUser.anonymous.Admission PrincipalAdmission.Member "the default user"

            Expect.equal
                (AccessContexts.forSubject (AuthenticatedUser "u")).Admission
                PrincipalAdmission.Member
                "the default context"

            Expect.isEmpty ClaimMapping.none.PublicationReaders "no readers by default"
            Expect.isEmpty ClaimMapping.directoryRoles.PublicationReaders "nor in the directory mapping"

            // The unchanged 987 gate: a holder is a Member, a non-holder is refused.
            let gate = {
                ClaimMapping.directoryRoles with
                    RequiredRoles = [ "app-user" ]
            }

            let admit payload =
                match mapWith gate payload with
                | Ok u ->
                    ToolUp.AuthProviders.OidcAuthProvider.applyAdmission gate u
                    |> Result.map _.Admission
                | Error(claim, _) -> Error claim

            Expect.equal (admit """{"roles":["app-user"]}""") (Ok PrincipalAdmission.Member) "a holder is a member"
            Expect.isError (admit """{"groups":["7f1c-board"]}""") "a non-holder is refused, not made a reader"

        testCase "admission — the member rule first, then the publication readers, after aliasing"
        <| fun _ ->
            let admit payload =
                match mapWith publicationMapping payload with
                | Ok u ->
                    ToolUp.AuthProviders.OidcAuthProvider.applyAdmission publicationMapping u
                    |> Result.map _.Admission
                | Error(claim, _) -> Error claim

            Expect.equal (admit """{"roles":["app-user"]}""") (Ok PrincipalAdmission.Member) "a member"

            Expect.equal
                (admit """{"groups":["7f1c-board"]}""")
                (Ok PrincipalAdmission.PublicationReader)
                "a board member outside the app is a publication reader"

            Expect.equal
                (admit """{"roles":["app-user"],"groups":["7f1c-board"]}""")
                (Ok PrincipalAdmission.Member)
                "an app member who also reads the board reports stays a member"

            Expect.isError (admit """{"roles":["viewer"]}""") "neither: refused"

            let tenanted = {
                publicationMapping with
                    TenantIdClaim = Some "tid"
                    AllowedTenants = [ "t-ours" ]
            }

            let admitTenanted payload =
                match mapWith tenanted payload with
                | Ok u -> ToolUp.AuthProviders.OidcAuthProvider.applyAdmission tenanted u |> Result.isOk
                | Error _ -> false

            Expect.isFalse
                (admitTenanted """{"tid":"t-theirs","groups":["7f1c-board"]}""")
                "the tenant rule binds a reader exactly as it binds a member"

            Expect.isTrue (admitTenanted """{"tid":"t-ours","groups":["7f1c-board"]}""") "an in-tenant reader"

        testCase "a publication audience with no member rule is refused at build"
        <| fun _ ->
            let unsafeMapping = {
                publicationMapping with
                    RequiredRoles = []
            }

            match ClaimMapping.validatePublicationReaders unsafeMapping with
            | Error reason -> Expect.stringContains reason "RequiredRoles" "names the missing member rule"
            | Ok() -> failtest "every principal would be an app user"

            Expect.equal (ClaimMapping.validatePublicationReaders publicationMapping) (Ok()) "the safe mapping"
            Expect.equal (ClaimMapping.validatePublicationReaders ClaimMapping.none) (Ok()) "no audience"

            Expect.isError
                (ClaimMapping.validatePublicationReaders {
                    publicationMapping with
                        PublicationReaders = [ "board readers" ]
                })
                "a padded role name"

            Expect.throwsT<ArgumentException>
                (fun () -> oidcProviderWith unsafeMapping |> ignore)
                "the OIDC provider refuses to build over it"

            // The falsifier: the safe mapping builds.
            oidcProviderWith publicationMapping |> ignore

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

// ─── 7b. the composed pipeline ───────────────────────────────────────

/// The probe's content API: `reports/latest` is the board's publication,
/// its body the latest narrative the run published in team-a — read through
/// `PublicationRead`, as a deployment's page producer would; every other
/// slug is a fixed page.
let private publicationApi (store: INarrativeStore) (events: IEventStore) : IPublicContentApi =
    let fixedPages =
        pipelinePages
        |> Map.add "other/latest" (mkPage "other/latest" (PageAudience.Publication otherAudience))

    { new IPublicContentApi with
        member _.GetPage slug = async { return Map.tryFind slug fixedPages }
        member _.ListPages _ = async { return fixedPages |> Map.toList |> List.map snd }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }

        member _.GetPageInContext(slug, ctx) = async {
            match slug with
            | "reports/latest" ->
                let shell = mkPage slug (PageAudience.Publication boardAudience)

                match!
                    PublicationRead.latestNarrative
                        defaultWording
                        store
                        None
                        (Some events)
                        boardAudience
                        slug
                        "run:board"
                        ctx
                with
                | PublicationNarrative.Served(_, doc, _) ->
                    return
                        Some {
                            shell with
                                Title = doc.Title
                                Body = ContentBody.Narrative doc
                        }
                | _ -> return Some shell
            | _ -> return Map.tryFind slug fixedPages
        }
    }

/// A request with `token` (if any) as a bearer.
let private sendMethod (client: HttpClient) (verb: HttpMethod) (token: string option) (path: string) = async {
    use request = new HttpRequestMessage(verb, path)

    token
    |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

    use! response = client.SendAsync request |> Async.AwaitTask
    let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
    return int response.StatusCode, body
}

/// The non-publication API surface of the probe beside `/api/x`: team
/// management and the assistant.
let private appApiRoutes: HttpHandler list = [
    POST >=> route "/api/TeamApi/CreateTeam" >=> text "team created"
    POST >=> route "/api/ai/chat" >=> text "assistant"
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

/// A non-`/api`, non-page probe that reports what scope
/// resolution stashed: the subject's kind and the storage container, or
/// `none` when no scope was stashed.
let private scopeProbeRoute: HttpHandler =
    GET
    >=> route "/probe/scope"
    >=> fun next ctx ->
        let kind =
            match AccessContext.subjectOf ctx.Items with
            | Some subject -> $"%A{Subject.kind subject}"
            | _ -> "unresolved"

        let container =
            match AccessContext.scopeOf ctx.Items with
            | Some scope -> scope.Container
            | _ -> "none"

        text $"{kind}|{container}" next ctx

/// The Surfaces lists the publication scenario runs under:
/// the two the publication audience was first proven under, and every named
/// list besides.
let private publicationSurfaces: (string * SurfaceProfile list) list = [
    "individual+team", authenticatedSurface
    "anonymousAndIndividual", Surfaces.anonymousAndIndividual
    "individual", Surfaces.individual
    "team", Surfaces.team
    "multiTeam", Surfaces.multiTeam
    "anonymousAndTeam", Surfaces.anonymousAndTeam
]

/// The §7 publication scenario under one Surfaces list. The reader's cells
/// are the same under every list; the members' depend on the shapes the
/// deployment serves.
let private publicationScenario (surfacesLabel: string) (surfaces: SurfaceProfile list) =
    testCaseAsync
        $"under {surfacesLabel}: a reader reads its publication and is refused every other surface; a member outside the group is refused the publication"
    <| async {
        let s = issuer.Force()
        let store = InMemoryNarrativeStore() :> INarrativeStore
        let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore

        let! _ =
            store.PublishTagged("team-a", "Board", None, reportDocument "Board report team-a" None, [ "run:board" ])

        let register (services: IServiceCollection) =
            services.AddSingleton<IEventStore>(events) |> ignore

        let config = {
            ServerConfig.defaults with
                Surfaces = surfaces
        }

        let servesTeams = DeploymentConfig.hasTeamScope config

        let servesUsers =
            surfaces
            |> List.exists (function
                | SurfaceProfile.AuthenticatedUser _ -> true
                | _ -> false)

        use! host =
            startHostWithApi
                (publicationApi store events)
                surfaces
                (oidcProviderWith publicationMapping)
                register
                (scopeProbeRoute :: appApiRoutes)

        use client = host.GetTestClient()
        let token sub (claims: (string * obj) list) = Some(s.MintTokenFor(sub, claims))
        // rhea: in the board group, not an app user
        let rhea = token "rhea" [ "groups", box [| "7f1c-board" |] ]
        // carol: an app member of team-a (holds `editor`), outside the group
        let carol = token "carol" [ "roles", box [| "app-user" |] ]
        // mia: an app user in NO team who is also in the board group
        let mia =
            token "mia" [ "roles", box [| "app-user" |]; "groups", box [| "7f1c-board" |] ]
        // nina: neither — the deployment does not admit her at all
        let nina = token "nina" [ "roles", box [| "viewer" |] ]

        let readerCells = [
            "rhea", rhea, HttpMethod.Get, "/reports/latest", 200
            "rhea", rhea, HttpMethod.Get, "/other/latest", 403
            "rhea", rhea, HttpMethod.Get, "/members", 403
            "rhea", rhea, HttpMethod.Get, "/editors", 403
            "rhea", rhea, HttpMethod.Get, "/client-alice", 403
            "rhea", rhea, HttpMethod.Get, "/client-team-a", 403
            "rhea", rhea, HttpMethod.Get, "/open", 200
            "rhea", rhea, HttpMethod.Get, "/api/x", 403
            "rhea", rhea, HttpMethod.Post, "/api/TeamApi/CreateTeam", 403
            "rhea", rhea, HttpMethod.Post, "/api/ai/chat", 403
            "carol", carol, HttpMethod.Get, "/reports/latest", 403
            "nina", nina, HttpMethod.Get, "/reports/latest", 401
            "nobody", None, HttpMethod.Get, "/reports/latest", 401
        ]

        // carol in her team: a member of team-a, served as one.
        let teamMemberCells =
            if servesTeams then
                [
                    "carol", carol, HttpMethod.Get, "/editors", 200
                    "carol", carol, HttpMethod.Get, "/api/x", 200
                    "carol", carol, HttpMethod.Post, "/api/TeamApi/CreateTeam", 200
                    "carol", carol, HttpMethod.Post, "/api/ai/chat", 200
                ]
            else
                []

        // mia, an app MEMBER in no team: served as a user where the
        // deployment serves users; under team-only Surfaces she is NOT
        // widened by holding the reader role — she resolves
        // UnsupportedSubject, falls back to anonymous, and is challenged.
        let teamlessMemberCells =
            if servesUsers then
                [
                    "mia", mia, HttpMethod.Get, "/reports/latest", 200
                    "mia", mia, HttpMethod.Get, "/api/x", 200
                ]
            else
                [
                    "mia", mia, HttpMethod.Get, "/reports/latest", 401
                    "mia", mia, HttpMethod.Get, "/api/x", 401
                ]

        let cells = readerCells @ teamMemberCells @ teamlessMemberCells

        let! results =
            cells
            |> List.map (fun (label, tok, verb, path, expected) -> async {
                let! status, body = sendMethod client verb tok path
                return label, verb, path, expected, status, body
            })
            |> Async.Sequential

        let! _, rheaScope = sendMethod client HttpMethod.Get rhea "/probe/scope"
        let! _, miaScope = sendMethod client HttpMethod.Get mia "/probe/scope"
        let! teamRows = publicationRows events "team-a"
        let! platformRows = publicationRows events "_platform"
        do! host.StopAsync() |> Async.AwaitTask

        let mismatches =
            results
            |> Array.choose (fun (label, verb, path, expected, status, _) ->
                if status <> expected then
                    Some $"{label} {verb} {path}: expected {expected}, got {status}"
                else
                    None)

        Expect.isEmpty mismatches ("mismatched: " + String.concat "; " mismatches)

        for label, _, path, _, status, body in results do
            if path = "/reports/latest" then
                if status = 200 then
                    Expect.stringContains body "Board report team-a" $"{label}: the publishing team's narrative"
                else
                    Expect.isFalse (body.Contains "Board report") $"{label}: a refused reader sees no report"

            if label = "rhea" && path.StartsWith "/api/" then
                Expect.stringContains body "publication_reader_not_admitted" $"{path}: refused as a reader"

        // The reader is its own subject and holds no scope of its own: no
        // `user-<id>` container, no anonymous session.
        Expect.equal rheaScope "PublicationReaderKind|none" "the reader: its own subject, no scope"

        if servesUsers then
            Expect.equal miaScope "UserKind|user-mia" "a teamless member where users are served"
        else
            Expect.equal
                miaScope
                "AnonymousKind|none"
                "a teamless member under team-only Surfaces: the anonymous fallback, exactly as before"

        // Audit: every page decision on the publication under the
        // publishing scope — who, which page; the reader's refusals
        // elsewhere under `_platform`.
        let decisions =
            teamRows
            |> List.filter (fun (t, _) -> t = PublicationAudit.ServedType || t = PublicationAudit.RefusedType)
            |> List.map (fun (t, r) -> t, r.ReaderId, r.Slug)
            |> List.sort

        Expect.equal
            decisions
            (List.sort [
                yield PublicationAudit.ServedType, "rhea", "reports/latest"
                yield PublicationAudit.RefusedType, "carol", "reports/latest"
                if servesUsers then
                    yield PublicationAudit.ServedType, "mia", "reports/latest"
            ])
            "the page decisions on team-a's publication"

        Expect.isTrue
            (teamRows
             |> List.exists (fun (t, r) ->
                 t = PublicationAudit.NarrativeReadType
                 && r.ReaderId = "rhea"
                 && r.NarrativeId.IsSome))
            "the narrative read, naming the narrative"

        let platformDecisions =
            platformRows
            |> List.filter (fun (_, r) -> r.ReaderId = "rhea")
            |> List.map (fun (t, r) -> t, r.Slug)
            |> List.sort

        Expect.equal
            platformDecisions
            (List.sort [
                PublicationAudit.RefusedType, "client-alice"
                PublicationAudit.RefusedType, "client-team-a"
                PublicationAudit.RefusedType, "editors"
                PublicationAudit.RefusedType, "members"
                PublicationAudit.ServedType, "open"
            ])
            "every page decision for a reader is recorded — its refusals, and the public page it read"
    }

/// The anonymous-open `/api` routes a reader is also refused:
/// `/api/x` (open to anonymous callers on an anonymous-only deployment,
/// whose `/api/` bridge is `public_`) and the two query-param SSE routes
/// (`public_` under the default `SseAuthMode = QueryParamFallback`).
let private anonymousOpenApiRoutes: HttpHandler list = [
    GET >=> route "/api/notifications" >=> text "notification stream"
    GET >=> route "/api/ai/events" >=> text "assistant stream"
]

/// The `(stream, event)` rows an audit log has been handed so far.
let private rowsOf (audit: TestAuditLog) =
    audit.Records |> List.map (fun r -> r.StreamKey, r.Event)

let private readerConfinementTests =
    testList "Phase 1002 — a reader is refused on every /api route, and its sign-in is audited" [
        testCaseAsync
            "anonymous-open /api routes refuse a reader: the anonymous-only bridge and the query-param SSE routes"
        <| async {
            let s = issuer.Force()
            let rhea = Some(s.MintTokenFor("rhea", [ "groups", box [| "7f1c-board" |] ]))

            let probe (surfaces: SurfaceProfile list) (paths: string list) = async {
                use! host = startHostWith surfaces (oidcProviderWith publicationMapping) ignore anonymousOpenApiRoutes

                use client = host.GetTestClient()

                let! results =
                    paths
                    |> List.map (fun path -> async {
                        let! reader = sendMethod client HttpMethod.Get rhea path
                        let! anonymous = sendMethod client HttpMethod.Get None path
                        return path, reader, anonymous
                    })
                    |> Async.Sequential

                do! host.StopAsync() |> Async.AwaitTask
                return results
            }

            let! anonymousOnly = probe Surfaces.anonymous [ "/api/x"; "/api/notifications"; "/api/ai/events" ]
            let! authenticated = probe authenticatedSurface [ "/api/notifications"; "/api/ai/events" ]

            for label, results in [ "anonymous-only", anonymousOnly; "individual+team", authenticated ] do
                for path, (readerStatus, readerBody), (anonymousStatus, _) in results do
                    // The falsifier: the route IS open to an anonymous caller.
                    Expect.equal anonymousStatus 200 $"{label} {path}: open to an anonymous caller"
                    Expect.equal readerStatus 403 $"{label} {path}: a reader is refused"

                    Expect.stringContains
                        readerBody
                        "publication_reader_not_admitted"
                        $"{label} {path}: refused as a reader"
        }

        testCaseAsync "a reader's sign-in writes one PublicationReaderSignedIn row under _platform, and no member login"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()

            let register (services: IServiceCollection) =
                services.AddMemoryCache() |> ignore
                services.AddSingleton<IAuditLog>(auditLog) |> ignore

            use! host =
                startHostWith Surfaces.team (oidcProviderWith publicationMapping) register anonymousOpenApiRoutes

            use client = host.GetTestClient()
            let rhea = Some(s.MintTokenFor("rhea", [ "groups", box [| "7f1c-board" |] ]))
            let carol = Some(s.MintTokenFor("carol", [ "roles", box [| "app-user" |] ]))

            for path in [ "/open"; "/members"; "/open" ] do
                let! _ = sendMethod client HttpMethod.Get rhea path
                ()

            // The falsifier: a member's sign-in IS audited by this host.
            let! _ = sendMethod client HttpMethod.Get carol "/editors"

            // `Record` is fire-and-forget; wait (bounded) for both rows.
            let rec settle attempt = async {
                let snapshot = rowsOf auditLog

                let landed =
                    snapshot
                    |> List.exists (function
                        | _, UserLoggedIn _ -> true
                        | _ -> false)
                    && snapshot
                       |> List.exists (function
                           | _, PublicationReaderSignedIn _ -> true
                           | _ -> false)

                if landed || attempt >= 40 then
                    return snapshot
                else
                    do! Async.Sleep 50
                    return! settle (attempt + 1)
            }

            let! snapshot = settle 0
            do! host.StopAsync() |> Async.AwaitTask

            let readerRows =
                snapshot
                |> List.choose (function
                    | scopeId, PublicationReaderSignedIn p -> Some(scopeId, p)
                    | _ -> None)

            match readerRows with
            | [ scopeId, row ] ->
                Expect.equal scopeId "_platform" "recorded under _platform, never a container of its own"
                Expect.equal row.ReaderId "rhea" "the reader"
                Expect.equal row.SubjectKind "publication-reader" "the ReaderAudit kind"
                Expect.contains row.ReaderRoles "board-readers" "the reader role it was admitted with"
            | other -> failtestf "expected exactly one reader sign-in row, got %A" other

            let logins =
                snapshot
                |> List.choose (function
                    | scopeId, UserLoggedIn p -> Some(scopeId, p.UserId)
                    | _ -> None)

            Expect.equal logins [ "team-a", UserId "carol" ] "only the member's login; none for the reader"

            Expect.isFalse
                (snapshot |> List.exists (fun (scopeId, _) -> scopeId.Contains "rhea"))
                "no row under a scope of the reader's own"
        }
    ]

/// A request a reader probes the API with, carrying content in
/// the three places an audit row must never copy from: a query string, a
/// header value and a body. `multipart` declares an upload.
let private probeRequest
    (client: HttpClient)
    (token: string option)
    (verb: HttpMethod)
    (path: string)
    (multipart: bool)
    =
    async {
        use request = new HttpRequestMessage(verb, path + "?probe=s3cr3t-query")

        token
        |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

        request.Headers.Add("X-Probe", "s3cr3t-header")

        if verb = HttpMethod.Post then
            if multipart then
                let form = new MultipartFormDataContent()
                form.Add(new StringContent("s3cr3t-body"), "file", "probe.txt")
                request.Content <- form
            else
                request.Content <- new StringContent("{\"probe\":\"s3cr3t-body\"}", Encoding.UTF8, "application/json")

        use! response = client.SendAsync request |> Async.AwaitTask
        let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
        return int response.StatusCode, body
    }

/// Wait (bounded) until the recorded rows satisfy `landed` — `Record` is
/// fire-and-forget.
let private settleRows (audit: TestAuditLog) (landed: (string * AuditEvent) list -> bool) =
    let rec go attempt = async {
        let snapshot = rowsOf audit

        if landed snapshot || attempt >= 60 then
            return snapshot
        else
            do! Async.Sleep 50
            return! go (attempt + 1)
    }

    go 0

let private surfaceDenials (snapshot: (string * AuditEvent) list) =
    snapshot
    |> List.choose (function
        | scopeId, SurfaceDenied p -> Some(scopeId, p)
        | _ -> None)

let private authorizationDenials (snapshot: (string * AuditEvent) list) =
    snapshot
    |> List.choose (function
        | _, AuthorizationDenied p -> Some p
        | _ -> None)

/// The route classes a reader is refused on through the composed host, each
/// with the request that reaches it. `module` is not reachable here (the
/// probe host declares no module prefix); the classifier test covers it.
let private readerProbes: (string * HttpMethod * string * bool) list = [
    SurfaceEnforcement.ReaderRouteClass.Api, HttpMethod.Get, "/api/x", false
    SurfaceEnforcement.ReaderRouteClass.Assistant, HttpMethod.Post, "/api/ai/chat", false
    SurfaceEnforcement.ReaderRouteClass.TeamManagement, HttpMethod.Post, "/api/TeamApi/CreateTeam", false
    SurfaceEnforcement.ReaderRouteClass.Upload, HttpMethod.Post, "/api/files/put", true
    SurfaceEnforcement.ReaderRouteClass.Sse, HttpMethod.Get, "/api/notifications", false
    SurfaceEnforcement.ReaderRouteClass.AnonymousOpen, HttpMethod.Get, "/api/csrf-token", false
]

/// An `IAuditLog` whose every write throws before returning.
let private throwingAuditLog =
    { new IAuditLog with
        member _.Record(AuditScope.StreamKey _, _actor, _) = failwith "audit sink unavailable"
        member _.GetAuditTrail(AuditScope.StreamKey _, _, _) = async { return [] }
    }

/// An `IAuthAuditHook` whose write fails asynchronously.
let private failingAuthAuditHook =
    { new IAuthAuditHook with
        member _.RecordDenial _ = async { return failwith "denial trail unavailable" }
    }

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

        testCaseAsync
            "a reader refused on each route class writes one SurfaceDenied row naming the class, and no request content"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()

            let register (services: IServiceCollection) =
                services.AddMemoryCache() |> ignore
                services.AddSingleton<IAuditLog>(auditLog) |> ignore

            use! host = startHostWith authenticatedSurface (oidcProviderWith publicationMapping) register []
            use client = host.GetTestClient()
            let rhea = Some(s.MintTokenFor("rhea", [ "groups", box [| "7f1c-board" |] ]))

            for routeClass, verb, path, multipart in readerProbes do
                let! status, body = probeRequest client rhea verb path multipart
                Expect.equal status 403 $"{routeClass} {path}: refused"
                Expect.stringContains body "publication_reader_not_admitted" $"{routeClass} {path}: as a reader"

            let! snapshot =
                settleRows auditLog (fun snapshot -> (surfaceDenials snapshot).Length >= readerProbes.Length)

            do! host.StopAsync() |> Async.AwaitTask

            let denials = surfaceDenials snapshot

            Expect.equal denials.Length readerProbes.Length "exactly one SurfaceDenied row per refusal"

            for routeClass, verb, path, _ in readerProbes do
                // Matched on the route, not the exact path, so a row that
                // copied the query string is caught by the content check.
                match
                    denials
                    |> List.filter (fun (_, p) -> p.Method = verb.Method && p.Path.StartsWith path)
                with
                | [ scopeId, row ] ->
                    let json = AuditLog.serialiseAuditEvent (SurfaceDenied row)

                    Expect.isFalse (json.Contains "s3cr3t") $"{path}: no query, header or body content: {json}"
                    Expect.isFalse (json.Contains "probe=") $"{path}: no query string: {json}"
                    Expect.equal row.Path path $"{path}: the path alone"
                    Expect.equal scopeId "_platform" $"{path}: under _platform"
                    Expect.equal row.SubjectKind "publication-reader" $"{path}: the reader kind"
                    Expect.equal row.SubjectId (Some "rhea") $"{path}: the reader"
                    Expect.equal row.DenialCode "publication_reader_not_admitted" $"{path}: the code"
                    Expect.equal row.RouteClass (Some routeClass) $"{path}: the route class"
                    Expect.equal row.ReaderRoles (Some [ "board-readers" ]) $"{path}: the roles it was admitted with"
                | other -> failtestf "%s: expected one SurfaceDenied row, got %A" path other
        }

        testCaseAsync
            "repeated refusals inside the window: one row each, coalesced into one AuthorizationDenied plus a counted summary"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()
            let now = ref (DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero))

            let hook =
                ToolUp.Platform.Audit.AuthAuditHook.AuthAuditHook(
                    auditLog,
                    Logger.silent,
                    TimeSpan.FromSeconds 60.0,
                    fun () -> now.Value
                )
                :> IAuthAuditHook

            let register (services: IServiceCollection) =
                services.AddMemoryCache() |> ignore
                services.AddSingleton<IAuditLog>(auditLog) |> ignore
                services.AddSingleton<IAuthAuditHook>(hook) |> ignore

            use! host = startHostWith authenticatedSurface (oidcProviderWith publicationMapping) register []
            use client = host.GetTestClient()
            let rhea = Some(s.MintTokenFor("rhea", [ "groups", box [| "7f1c-board" |] ]))

            // Five refusals inside one window, then one after it closes.
            for _ in 1..5 do
                let! status, _ = probeRequest client rhea HttpMethod.Post "/api/ai/chat" false
                Expect.equal status 403 "refused inside the window"

            now.Value <- now.Value + TimeSpan.FromSeconds 61.0
            let! status, _ = probeRequest client rhea HttpMethod.Post "/api/ai/chat" false
            Expect.equal status 403 "refused after the window"

            let! snapshot =
                settleRows auditLog (fun snapshot ->
                    (surfaceDenials snapshot).Length >= 6
                    && (authorizationDenials snapshot |> List.sumBy _.DedupCount) >= 6)

            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal (surfaceDenials snapshot).Length 6 "every refusal writes its SurfaceDenied row"

            let coalesced = authorizationDenials snapshot

            Expect.equal
                (coalesced |> List.map _.DedupCount |> List.sort)
                [ 1; 1; 4 ]
                "the window's leading row, its counted summary of the four it suppressed, and the next window's leading row"

            for row in coalesced do
                Expect.equal row.SubjectKind "publication-reader" "the reader kind"
                Expect.equal row.SubjectId (Some "rhea") "the reader"
                Expect.equal row.Route "POST /api/ai/chat" "method and path, no query"
                Expect.equal row.ScopeId None "the reader holds no scope"
        }

        testCaseAsync "an app member's 403 writes no reader kind, class or roles"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()

            let register (services: IServiceCollection) =
                services.AddMemoryCache() |> ignore
                services.AddSingleton<IAuditLog>(auditLog) |> ignore

            use! host = startHostWith authenticatedSurface (oidcProviderWith publicationMapping) register []
            use client = host.GetTestClient()
            // A member in no team: `AddTeamMember` is `teamScoped`.
            let zoe = Some(s.MintTokenFor("zoe", [ "roles", box [| "app-user" |] ]))

            let! status, body = probeRequest client zoe HttpMethod.Post "/api/TeamApi/AddTeamMember" false
            // The falsifier: the member IS refused, so a row is written.
            Expect.equal status 403 "the member is refused"
            Expect.stringContains body "team_required" "as a member"

            let! snapshot = settleRows auditLog (fun snapshot -> not (List.isEmpty (surfaceDenials snapshot)))
            do! host.StopAsync() |> Async.AwaitTask

            match surfaceDenials snapshot with
            | [ _, row ] ->
                Expect.equal row.SubjectKind "user" "the member's kind"
                Expect.equal row.RouteClass None "no route class"
                Expect.equal row.ReaderRoles None "no reader roles"
            | other -> failtestf "expected one SurfaceDenied row, got %A" other

            Expect.isFalse
                (snapshot
                 |> List.exists (fun (_, e) -> (AuditLog.serialiseAuditEvent e).Contains "publication-reader"))
                "no row names a reader"
        }

        testCaseAsync
            "a failing audit write, synchronous or asynchronous, still refuses with the same 403 and is logged"
        <| async {
            let s = issuer.Force()
            let rhea = Some(s.MintTokenFor("rhea", [ "groups", box [| "7f1c-board" |] ]))

            // A sink that throws on `Record`, and a denial trail whose write
            // fails after it has been started.
            let arms: (string * string * (IServiceCollection -> unit)) list = [
                "synchronous",
                "SurfaceDenied audit write failed",
                fun services -> services.AddSingleton<IAuditLog>(throwingAuditLog) |> ignore
                "asynchronous",
                "AuthorizationDenied audit write failed",
                fun services ->
                    let auditLog = TestAuditLog()
                    services.AddSingleton<IAuditLog>(auditLog) |> ignore
                    services.AddSingleton<IAuthAuditHook>(failingAuthAuditHook) |> ignore
            ]

            for label, expectedWarning, arm in arms do
                let logger = Logger.recording ()

                let register (services: IServiceCollection) =
                    services.AddMemoryCache() |> ignore
                    arm services
                    services.AddSingleton<ILogger>(logger :> ILogger) |> ignore

                use! host = startHostWith authenticatedSurface (oidcProviderWith publicationMapping) register []
                use client = host.GetTestClient()

                let! status, body = probeRequest client rhea HttpMethod.Get "/api/x" false

                Expect.equal status 403 $"{label}: still refused"
                Expect.stringContains body "publication_reader_not_admitted" $"{label}: with the same code"

                let rec settle attempt = async {
                    let logged = logger.MessagesAt LogSeverity.Warn

                    if logged |> List.exists (fun w -> w.Contains expectedWarning) || attempt >= 60 then
                        return logged
                    else
                        do! Async.Sleep 50
                        return! settle (attempt + 1)
                }

                let! logged = settle 0
                do! host.StopAsync() |> Async.AwaitTask

                match logged |> List.filter (fun w -> w.Contains expectedWarning) with
                | [ warning ] ->
                    Expect.stringContains warning "GET /api/x" $"{label}: names the route"
                    Expect.isFalse (warning.Contains "s3cr3t") $"{label}: no request content"
                | other -> failtestf "%s: expected one logged audit failure, got %A" label other
        }
    ]

let private publicationPipelineTests =
    testList "Phase 996 / 1002 — a publication audience through the composed pipeline, under every Surfaces list" [
        yield!
            publicationSurfaces
            |> List.map (fun (label, surfaces) -> publicationScenario label surfaces)

        yield
            testCaseAsync "recorded posture: without a member rule, a signed-in non-member passes userOrTeam on /api"
            <| async {
                // Pre-existing, and recorded rather than changed by the publication audience: a
                // principal the issuer admits who belongs to no team resolves to
                // `AuthenticatedUser` (UserKind), which the strict default
                // `userOrTeam` requirement ADMITS. A deployment that must keep
                // such principals off its API sets a member rule
                // (`RequiredRoles`) — which a publication audience requires.
                let s = issuer.Force()

                use! host =
                    startHostWith
                        authenticatedSurface
                        (oidcProviderWith ClaimMapping.directoryRoles)
                        ignore
                        appApiRoutes

                use client = host.GetTestClient()
                let zoe = Some(s.MintTokenFor("zoe", [ "groups", box [| "7f1c-board" |] ]))
                let! apiStatus, _ = sendMethod client HttpMethod.Get zoe "/api/x"
                let! createStatus, _ = sendMethod client HttpMethod.Post zoe "/api/TeamApi/CreateTeam"
                do! host.StopAsync() |> Async.AwaitTask
                Expect.equal apiStatus 200 "a signed-in non-member reaches a default /api route"
                Expect.equal createStatus 200 "and team creation's route (its own policy is the only refusal left)"
            }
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

/// A grant store over a fresh in-memory blob storage.
let private freshGrantStore () =
    BlobPublicationReaderGrantStore(ToolUp.Platform.Testing.Fakes.standardBlobStorage (), None)
    :> IPublicationReaderGrantStore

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

        testCase "admission — a principal the member rule refuses is a reader on a grant, and refused without one"
        <| fun _ ->
            let admit granted payload =
                match mapWith publicationMapping payload with
                | Ok u ->
                    ToolUp.AuthProviders.OidcAuthProvider.applyAdmissionWithGrant granted publicationMapping u
                    |> Result.map _.Admission
                | Error(claim, _) -> Error claim

            Expect.equal
                (admit true """{"roles":["viewer"]}""")
                (Ok PrincipalAdmission.PublicationReader)
                "no app role, a grant: a publication reader"

            Expect.isError (admit false """{"roles":["viewer"]}""") "no app role, no grant: refused as today"

            Expect.equal
                (admit true """{"roles":["app-user"]}""")
                (Ok PrincipalAdmission.Member)
                "a member with a grant stays a member"

            Expect.equal
                (admit false """{"groups":["7f1c-board"]}""")
                (Ok PrincipalAdmission.PublicationReader)
                "the provider-asserted path is unchanged"

            let tenanted = {
                publicationMapping with
                    TenantIdClaim = Some "tid"
                    AllowedTenants = [ "t-ours" ]
            }

            let admitTenanted payload =
                match mapWith tenanted payload with
                | Ok u ->
                    ToolUp.AuthProviders.OidcAuthProvider.applyAdmissionWithGrant true tenanted u
                    |> Result.isOk
                | Error _ -> false

            Expect.isFalse
                (admitTenanted """{"tid":"t-theirs","roles":["viewer"]}""")
                "the tenant rule binds a grant-only reader"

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

        testCaseAsync
            "through the pipeline: a grant-only principal signs in as a reader, reads its publication only, and loses it on revocation"
        <| async {
            let s = issuer.Force()
            let narratives = InMemoryNarrativeStore() :> INarrativeStore
            let events = ToolUp.Platform.Testing.Fakes.TestEventStore() :> IEventStore

            let! _ =
                narratives.PublishTagged(
                    "team-a",
                    "Board",
                    None,
                    reportDocument "Board report team-a" None,
                    [ "run:board" ]
                )

            let store = freshGrantStore ()

            let! _ =
                store.Grant(
                    "team-a",
                    {
                        UserId = "gina"
                        Role = "board-readers"
                    },
                    "olive"
                )

            let! _ =
                store.Grant(
                    "team-a",
                    {
                        UserId = "carol"
                        Role = "board-readers"
                    },
                    "olive"
                )

            let register (services: IServiceCollection) =
                services.AddSingleton<IEventStore>(events) |> ignore
                services.AddSingleton<IPublicationReaderGrantStore>(store) |> ignore

            use! host =
                startHostWithApi
                    (publicationApi narratives events)
                    Surfaces.team
                    (oidcProviderWith publicationMapping)
                    register
                    (scopeProbeRoute :: appApiRoutes)

            use client = host.GetTestClient()
            let token sub (claims: (string * obj) list) = Some(s.MintTokenFor(sub, claims))
            // gina: no app role, no directory group — only an in-platform grant
            let gina = token "gina" [ "roles", box [| "viewer" |] ]
            // carol: an app member of team-a with a grant
            let carol = token "carol" [ "roles", box [| "app-user" |] ]

            let cells = [
                "gina", gina, HttpMethod.Get, "/reports/latest", 200
                "gina", gina, HttpMethod.Get, "/other/latest", 403
                "gina", gina, HttpMethod.Get, "/members", 403
                "gina", gina, HttpMethod.Get, "/editors", 403
                "gina", gina, HttpMethod.Get, "/open", 200
                "gina", gina, HttpMethod.Get, "/api/x", 403
                "gina", gina, HttpMethod.Post, "/api/TeamApi/CreateTeam", 403
                "carol", carol, HttpMethod.Get, "/reports/latest", 200
            ]

            let! results =
                cells
                |> List.map (fun (label, tok, verb, path, expected) -> async {
                    let! status, body = sendMethod client verb tok path
                    return label, verb, path, expected, status, body
                })
                |> Async.Sequential

            let! _ =
                store.Revoke(
                    "team-a",
                    {
                        UserId = "gina"
                        Role = "board-readers"
                    }
                )

            let! _ =
                store.Revoke(
                    "team-a",
                    {
                        UserId = "carol"
                        Role = "board-readers"
                    }
                )

            let! ginaAfter, _ = sendMethod client HttpMethod.Get gina "/reports/latest"
            let! carolAfter, _ = sendMethod client HttpMethod.Get carol "/reports/latest"
            do! host.StopAsync() |> Async.AwaitTask

            let mismatches =
                results
                |> Array.choose (fun (label, verb, path, expected, status, _) ->
                    if status <> expected then
                        Some $"{label} {verb} {path}: expected {expected}, got {status}"
                    else
                        None)

            Expect.isEmpty mismatches ("mismatched: " + String.concat "; " mismatches)

            for label, _, path, _, status, body in results do
                if path = "/reports/latest" && status = 200 then
                    Expect.stringContains body "Board report team-a" $"{label}: the publishing team's narrative"

            Expect.equal ginaAfter 401 "revoked: the grant-only principal is not admitted at its next request"
            Expect.equal carolAfter 403 "revoked: the member is refused the publication at its next request"
        }
    ]

/// A pending-invite store over a mutable map: the admission reads `ListAll`, the
/// claim `TryConsumeForEmail`.
let private invitesFor (invites: (string * DateTime) list) =
    let entries =
        System.Collections.Concurrent.ConcurrentDictionary<string, PendingInviteByEmail>()

    for email, expires in invites do
        entries[email.ToLowerInvariant()] <- {
            TeamId = "team-a"
            Role = TeamRole.Member
            ExpiresAt = expires
            InviterUserId = "carol"
            IssuedAt = DateTime.UtcNow
        }

    entries,
    { new IPendingInviteStore with
        member _.Upsert(_, _) = async { return Ok() }
        member _.Remove _ = async { return Ok() }

        member _.TryConsumeForEmail email = async {
            match entries.TryRemove(email.ToLowerInvariant()) with
            | true, entry when entry.ExpiresAt > DateTime.UtcNow -> return Ok(Some entry)
            | _ -> return Ok None
        }

        member _.ListAll() = async { return Ok [ for kv in entries -> kv.Key, kv.Value ] }
        member _.SweepExpired() = async { return Ok 0 }
    }

let private teamAdmissionTests =
    let later = DateTime.UtcNow.AddDays 7.0

    let mapping (admit: bool) = {
        directoryMapping with
            TenantIdClaim = Some "tid"
            AllowedTenants = [ "t-ours" ]
            RequiredRoles = [ "app-user" ]
            PublicationReaders = [ "report-readers" ]
            AdmitTeamMembers = admit
    }

    /// The subject a token for `subject` resolves to on a team-only deployment.
    let resolve (admit: bool) (invites: (string * DateTime) list) subject claims = async {
        let s = issuer.Force()
        let entries, store = invitesFor invites
        let auditLog = TestAuditLog()

        let register (services: IServiceCollection) =
            services.AddMemoryCache() |> ignore
            services.AddSingleton<IPendingInviteStore>(store) |> ignore
            services.AddSingleton<IAuditLog>(auditLog) |> ignore

        use! host = startHostWith Surfaces.team (oidcProviderWith (mapping admit)) register [ scopeProbeRoute ]
        use client = host.GetTestClient()
        let token = s.MintTokenFor(subject, claims)
        let! _, body, _ = sendToken client (Some token) false "/probe/scope"
        do! host.StopAsync() |> Async.AwaitTask
        return body, entries.Count
    }

    let ours (email: string) : (string * obj) list = [ "tid", box "t-ours"; "email", box email ]

    testList "Team Management admits to sign-in, under AdmitTeamMembers" [
        testCaseAsync "a team member with no directory role is admitted to their team"
        <| async {
            let! body, _ = resolve true [] "carol" (ours "carol@example.com")
            Expect.stringContains body "TeamMemberKind" "a member"
            Expect.stringContains body "team-a" "of their team"
        }

        testCaseAsync "an invited person is admitted on first sign-in, and the invite is claimed"
        <| async {
            let! body, left = resolve true [ "mia@example.com", later ] "mia" (ours "MIA@example.com")
            Expect.stringContains body "TeamMemberKind" "joined on this very request"
            Expect.equal left 0 "the invite is used"
        }

        testCaseAsync "team membership wins over a reader role"
        <| async {
            let claims = ("roles", box [| "report-readers" |]) :: ours "rhea@example.com"
            let! body, left = resolve true [ "rhea@example.com", later ] "rhea" claims
            Expect.stringContains body "TeamMemberKind" "a member, not a reader"
            Expect.equal left 0 "the invite is used"
        }

        testCaseAsync "a reader with no invite and no team stays a reader"
        <| async {
            let claims = ("roles", box [| "report-readers" |]) :: ours "gina@example.com"
            let! body, _ = resolve true [] "gina" claims
            Expect.stringContains body "PublicationReaderKind" "still confined"
        }

        testCaseAsync "no team and no invite is refused"
        <| async {
            let! body, _ = resolve true [] "nia" (ours "nia@example.com")
            Expect.isFalse (body.Contains "TeamMemberKind") "not a member"
        }

        testCaseAsync "an expired invite admits nobody"
        <| async {
            let! body, _ =
                resolve true [ "mia@example.com", DateTime.UtcNow.AddDays -1.0 ] "mia" (ours "mia@example.com")

            Expect.isFalse (body.Contains "TeamMemberKind") "refused"
        }

        testCaseAsync "the tenant rule still binds an invite"
        <| async {
            let claims: (string * obj) list = [ "tid", box "t-theirs"; "email", box "mia@example.com" ]
            let! body, left = resolve true [ "mia@example.com", later ] "mia" claims
            Expect.isFalse (body.Contains "TeamMemberKind") "refused"
            Expect.equal left 1 "and the invite is left for the right person"
        }

        testCaseAsync "with the setting off, the directory alone decides"
        <| async {
            let! member', _ = resolve false [] "carol" (ours "carol@example.com")
            let! invited, left = resolve false [ "mia@example.com", later ] "mia" (ours "mia@example.com")
            Expect.isFalse (member'.Contains "TeamMemberKind") "a team member with no role is refused"
            Expect.isFalse (invited.Contains "TeamMemberKind") "so is an invited person"
            Expect.equal left 1 "and the invite is not used"
        }

        testCase "the setting needs a tenant rule, or any tenant could present an invited email"
        <| fun _ ->
            let unbound = {
                ClaimMapping.none with
                    AdmitTeamMembers = true
            }

            Expect.isError (ClaimMapping.validateAdmitTeamMembers unbound) "refused without AllowedTenants"
            Expect.isOk (ClaimMapping.validateAdmitTeamMembers (mapping true)) "accepted with it"
    ]

// ─── a refused credential reaches the audit trail with its reason ────

let private fromBase64Url (segment: string) =
    let padded = segment.Replace('-', '+').Replace('_', '/')
    Encoding.UTF8.GetString(Convert.FromBase64String(padded + String('=', (4 - padded.Length % 4) % 4)))

/// `token` with `sub` rewritten to `spoofed`, keeping the issuer's signature:
/// a claim set the signature no longer covers.
let private spoof (token: string) (sub: string) (spoofed: string) =
    let parts = token.Split '.'
    let payload = (fromBase64Url parts[1]).Replace($"\"{sub}\"", $"\"{spoofed}\"")
    parts[0] + "." + base64Url (Encoding.UTF8.GetBytes payload) + "." + parts[2]

/// `token` naming a signing key the issuer never published.
let private rekeyed (token: string) =
    let parts = token.Split '.'

    base64Url (Encoding.UTF8.GetBytes """{"alg":"RS256","typ":"JWT","kid":"rogue-key"}""")
    + "."
    + parts[1]
    + "."
    + parts[2]

let private credentialDenials (snapshot: (string * AuditEvent) list) =
    authorizationDenials snapshot
    |> List.filter (fun p -> List.contains p.Verdict CredentialRefusal.all)

/// A host on the mock issuer whose denials go through the SDK's flood guard.
let private startRefusalHost (auditLog: TestAuditLog) (hook: IAuthAuditHook) =
    let register (services: IServiceCollection) =
        services.AddSingleton<IAuditLog>(auditLog) |> ignore
        services.AddSingleton<IAuthAuditHook>(hook) |> ignore

    startHostWith authenticatedSurface (oidcProviderWith directoryMapping) register []

let private refusalPaths = [ "/api/x"; "/members" ]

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

        testCase "every validation failure maps to a class; a missing token is not a refusal"
        <| fun _ ->
            let cases = [
                ToolUp.AuthProviders.OidcAuthProviderJwt.NoToken, None
                ToolUp.AuthProviders.OidcAuthProviderJwt.MalformedToken "detail", Some CredentialRefusal.Malformed
                ToolUp.AuthProviders.OidcAuthProviderJwt.UnsupportedAlgorithm "none",
                Some CredentialRefusal.AlgorithmRefused
                ToolUp.AuthProviders.OidcAuthProviderJwt.UnknownKid "kid", Some CredentialRefusal.UnknownKey
                ToolUp.AuthProviders.OidcAuthProviderJwt.InvalidSignature, Some CredentialRefusal.SignatureInvalid
                ToolUp.AuthProviders.OidcAuthProviderJwt.InvalidIssuer("a", "b"), Some CredentialRefusal.WrongIssuer
                ToolUp.AuthProviders.OidcAuthProviderJwt.InvalidAudience("a", "b"), Some CredentialRefusal.WrongAudience
                ToolUp.AuthProviders.OidcAuthProviderJwt.TokenExpired, Some CredentialRefusal.Expired
                ToolUp.AuthProviders.OidcAuthProviderJwt.TokenTooOld 60L, Some CredentialRefusal.TooOld
                ToolUp.AuthProviders.OidcAuthProviderJwt.TokenNotYetValid, Some CredentialRefusal.NotYetValid
                ToolUp.AuthProviders.OidcAuthProviderJwt.MissingExpiry, Some CredentialRefusal.NoExpiry
                ToolUp.AuthProviders.OidcAuthProviderJwt.JwksUnavailable "down", Some CredentialRefusal.KeysUnavailable
                ToolUp.AuthProviders.OidcAuthProviderJwt.MappedClaimUnusable("tid", "absent"),
                Some CredentialRefusal.ClaimUnusable
                ToolUp.AuthProviders.OidcAuthProviderJwt.AdmissionRefused "tenant", Some CredentialRefusal.NotAdmitted
            ]

            for error, expected in cases do
                Expect.equal (ToolUp.AuthProviders.OidcAuthProvider.refusalClass error) expected $"%A{error}"

            Expect.equal
                (cases |> List.choose snd |> List.sort)
                (CredentialRefusal.all
                 |> List.except [ CredentialRefusal.NotRecognised; CredentialRefusal.IssuerUnavailable ]
                 |> List.sort)
                "the mapping reaches every class but the two only an opaque credential's issuer can answer"

        testCaseAsync "each refused class is told apart on the API path and the page path, with no credential material"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()
            use! host = startRefusalHost auditLog (AuthAuditHook.AuthAuditHook(auditLog, Logger.silent))
            use client = host.GetTestClient()
            let valid = s.MintTokenFor("mallory", [])

            let cases = [
                CredentialRefusal.Expired, s.MintExpiredToken()
                CredentialRefusal.SignatureInvalid, spoof valid "mallory" "spoofed-admin"
                CredentialRefusal.Malformed, "not.a.token"
                CredentialRefusal.UnknownKey, rekeyed valid
            ]

            for path in refusalPaths do
                for reasonClass, token in cases do
                    let! status, _, _ = sendToken client (Some token) false path
                    Expect.equal status 401 $"{reasonClass} on {path} is refused"

                let! status, _, _ = sendToken client None false path
                Expect.equal status 401 $"no credential on {path} is refused"

            let expected = [
                for path in refusalPaths do
                    for reasonClass, _ in cases -> "GET " + path, reasonClass
            ]

            let! snapshot = settleRows auditLog (fun snapshot -> (credentialDenials snapshot).Length >= expected.Length)

            do! host.StopAsync() |> Async.AwaitTask

            let denials = authorizationDenials snapshot

            Expect.equal
                (credentialDenials snapshot
                 |> List.map (fun p -> p.Route, p.Verdict)
                 |> List.sort)
                (List.sort expected)
                $"one row per class per path; the trail holds %A{denials |> List.map (fun p -> p.Route, p.Verdict)}"

            Expect.equal
                (denials
                 |> List.filter (fun p -> not (List.contains p.Verdict CredentialRefusal.all))
                 |> List.map (fun p -> p.Route, p.Verdict))
                [ "GET /api/x", "authentication_required" ]
                "a request with no credential is the anonymous refusal it was, on the API path only"

            for p in credentialDenials snapshot do
                Expect.equal p.SubjectKind "anonymous" $"{p.Verdict}: the refused principal is anonymous"
                Expect.isNone p.SubjectId $"{p.Verdict}: no unverified subject"
                Expect.stringContains p.Reason p.Verdict $"{p.Verdict}: the reason names the class"

            let trail =
                snapshot
                |> List.map (fun (_, e) -> AuditLog.serialiseAuditEvent e)
                |> String.concat "\n"

            for reasonClass, token in cases do
                for part in token.Split '.' |> Array.filter (fun p -> p.Length > 8) do
                    Expect.isFalse (trail.Contains part) $"{reasonClass}: no part of the token reaches the trail"

            Expect.isFalse (trail.Contains "spoofed-admin") "the subject a forged token asserts is never recorded"
            Expect.isFalse (trail.Contains "mallory") "nor the subject of the token it was forged from"
            Expect.isFalse (trail.Contains "rogue-key") "nor the key id a token named"
        }

        testCaseAsync "a flood of refused credentials is bounded: one leading row per route and class, the rest counted"
        <| async {
            let s = issuer.Force()
            let auditLog = TestAuditLog()
            let hook = AuthAuditHook.AuthAuditHook(auditLog, Logger.silent)
            use! host = startRefusalHost auditLog hook
            use client = host.GetTestClient()
            let expired = s.MintExpiredToken()
            let forged = spoof (s.MintTokenFor("mallory", [])) "mallory" "spoofed-admin"
            let probes = 25

            // Interleaved, so each class arrives inside the other's window.
            for _ in 1..probes do
                for path in refusalPaths do
                    let! _ = sendToken client (Some expired) false path
                    let! _ = sendToken client (Some forged) false path
                    ()

            let expected = [
                for path in refusalPaths do
                    for reasonClass in [ CredentialRefusal.Expired; CredentialRefusal.SignatureInvalid ] ->
                        "GET " + path, reasonClass
            ]

            let! leading = settleRows auditLog (fun snapshot -> (credentialDenials snapshot).Length >= expected.Length)

            Expect.equal
                (credentialDenials leading
                 |> List.map (fun p -> p.Route, p.Verdict, p.DedupCount)
                 |> List.sort)
                (expected |> List.map (fun (route, verdict) -> route, verdict, 1) |> List.sort)
                "inside the window, one leading row per route and class, and no more"

            do! hook.FlushPending()

            let! flushed =
                settleRows auditLog (fun snapshot -> (credentialDenials snapshot).Length >= 2 * expected.Length)

            do! host.StopAsync() |> Async.AwaitTask

            let rows = credentialDenials flushed
            Expect.equal rows.Length (2 * expected.Length) "a leading row and one summary per route and class"

            let totals =
                rows
                |> List.groupBy (fun p -> p.Route, p.Verdict)
                |> List.map (fun (key, group) -> key, group |> List.sumBy _.DedupCount)
                |> List.sort

            Expect.equal
                totals
                (expected |> List.map (fun key -> key, probes) |> List.sort)
                "every refusal is counted, under its own class"
        }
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

let tests =
    testList "GatedSsr (Phase 86)" [
        parseTests
        gateTests
        handlerTests
        exclusionTests
        pipelineTests
        claimMappingTests
        directoryPipelineTests
        signInTests
        teamAdmissionTests
        publicationUnitTests
        publicationReaderSubjectTests
        readerConfinementTests
        readerRefusalAuditTests
        publicationPipelineTests
        inPlatformGrantTests
        refusedCredentialTests
        applicationUserReaderTests
    ]