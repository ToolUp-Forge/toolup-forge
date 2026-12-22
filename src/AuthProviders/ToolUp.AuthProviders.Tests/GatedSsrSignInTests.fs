// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.GatedSsrSignInTests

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
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.GatedSsrHarness

// Gated pages behind a real sign-in: claims mapped, a principal admitted as a
// member or a publication reader, and each class of route refusing by it.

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

let private claimMappingTestsOverProvider =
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

        testCaseAsync "a reader refused under one account reaches the page under another, clearing nothing"
        <| async {
            // Its own issuer: what the last `/authorize` carried is the issuer's state.
            use s = MockOidcServer.start MockOidcServer.MockOidcConfig.defaults

            let signInConfig =
                ToolUp.AuthProviders.OidcSsrSignIn.defaults
                    $"{s.IssuerUrl}/authorize"
                    $"{s.IssuerUrl}/token"
                    "gated-ssr-client"
                    "http://localhost/auth/callback"

            let page =
                ToolUp.AuthProviders.OidcSsrSignIn.SignInPage.defaults
                |> ToolUp.AuthProviders.OidcSsrSignIn.SignInPage.withAccountChoice "Use a different account" [
                    "prompt", "select_account"
                ]

            // Pages that name their reader, kept by a render cache.
            let api =
                { new IPublicContentApi with
                    member _.GetPage slug = async { return Map.tryFind slug pipelinePages }
                    member _.ListPages _ = async { return pipelinePages |> Map.toList |> List.map snd }

                    member this.ListPagesPublic(now, prefix) =
                        PublicContentApi.defaultListPagesPublic this now prefix

                    member _.GetCollection _ = async { return [] }

                    member _.GetPageInContext(slug, ctx) = async {
                        return
                            Map.tryFind slug pipelinePages
                            |> Option.map (fun p -> {
                                p with
                                    Title = $"{p.Title} for {ctx.UserId}"
                            })
                    }
                }

            let register (services: IServiceCollection) =
                ToolUp.AuthProviders.OidcSsrSignIn.registerWithPage page services signInConfig
                |> ignore

                services.AddSingleton<IRenderCache>(InMemoryRenderCache.create ()) |> ignore

                services.AddSingleton<RenderCacheSettings>(
                    {
                        DefaultPolicy = CachePolicy.Cache(600, false)
                    }
                )
                |> ignore

            let provider =
                ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith (new HttpClient()) None {
                    Issuer = Some s.IssuerUrl
                    Audience = None
                    KeySource = JwksDiscovery s.IssuerUrl
                    TokenLocation = BearerOrCookie AuthSession.CookieName
                    ClockSkewSeconds = None
                    AcceptedAlgorithms = None
                    PreferOidWhenPresent = None
                    ClaimMapping = Some directoryMapping
                }

            use! host =
                startHostWithApi api authenticatedSurface provider register [
                    ToolUp.AuthProviders.OidcSsrSignIn.routesWithPage page (new HttpClient()) signInConfig
                ]

            use client = host.GetTestClient()
            use idp = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))

            /// The browser's cookies: what a response sets, the next request carries.
            let jar = Collections.Generic.Dictionary<string, string>()

            let browse (path: string) = async {
                use request = new HttpRequestMessage(HttpMethod.Get, path)
                request.Headers.Add("Accept", "text/html")

                if jar.Count > 0 then
                    request.Headers.Add("Cookie", jar |> Seq.map (fun c -> $"{c.Key}={c.Value}") |> String.concat "; ")

                use! response = client.SendAsync request |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask

                match response.Headers.TryGetValues "Set-Cookie" with
                | true, set ->
                    for header in set do
                        jar[header.Substring(0, header.IndexOf '=')] <- cookieValue header
                | _ -> ()

                return int response.StatusCode, body, string response.Headers.Location
            }

            /// The address behind the link whose text is `label`.
            let link (label: string) (body: string) =
                let found =
                    Text.RegularExpressions.Regex.Match(body, $"href=\"([^\"]*)\">{label}</a>")

                Expect.isTrue found.Success $"the page offers '{label}'"
                Net.WebUtility.HtmlDecode found.Groups[1].Value

            /// Take `choice` as the directory's `subject`, back to the page asked for.
            let signInAs (subject: string) (role: string) (choice: string) = async {
                s.SetSignInIdentity(subject, [ "roles", box [| role |] ])
                let! started, _, authorize = browse choice
                Expect.equal started 302 "the choice goes to the identity provider"
                use! back = idp.GetAsync authorize |> Async.AwaitTask
                let! landed, _, target = browse (Uri(string back.Headers.Location).PathAndQuery)
                Expect.equal landed 302 "signed in"
                return authorize, target
            }

            // Cold: the page, then the choice, then the first account.
            let! cold, _, toSignIn = browse "/editors"
            Expect.equal cold 302 "sent to sign in"
            let! shown, choices, _ = browse toSignIn
            Expect.equal shown 200 "asked which account"
            Expect.isEmpty jar "with nothing sealed yet"
            let! firstAuthorize, firstTarget = signInAs "yuri" "viewer" (link "Sign in" choices)
            Expect.isFalse (firstAuthorize.Contains "prompt=") "the first choice adds nothing"
            Expect.equal firstTarget "/editors" "returned to the page"
            let firstSession = jar[AuthSession.CookieName]

            // The first account reads its own copy of a members' page, and is refused the other.
            let! _, firstMembers, _ = browse "/members"
            let! _, firstMembersAgain, _ = browse "/members"
            Expect.stringContains firstMembers "Title-members for yuri" "the first reader's page"
            Expect.equal firstMembersAgain firstMembers "from the cache"
            let! refused, refusal, location = browse "/editors"
            Expect.equal (refused, location) (403, "") "refused, not redirected"

            // The way out: the choice page again, and the other account.
            let! offered, again, _ = browse (link "Use a different account" refusal)
            Expect.equal offered 200 "the choice page, not a silent sign-in"
            let! secondAuthorize, secondTarget = signInAs "zoe" "editor" (link "Use a different account" again)
            Expect.stringEnds secondAuthorize "&prompt=select_account" "the second choice asks for an account"
            Expect.equal secondTarget "/editors" "returned to the page that refused"
            Expect.notEqual jar[AuthSession.CookieName] firstSession "the session is replaced"

            let! reached, editors, _ = browse "/editors"
            let! _, secondMembers, _ = browse "/members"
            do! host.StopAsync() |> Async.AwaitTask

            Expect.equal reached 200 "the second account reads the page"
            Expect.stringContains editors "Title-editors for zoe" "as itself"
            Expect.stringContains secondMembers "Title-members for zoe" "and none of the first reader's answers"
            Expect.isFalse (secondMembers.Contains "yuri") "kept by the cache"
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

let private publicationUnitTestsOverProvider =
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
    ]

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

let private readerRefusalAuditTestsOverProvider =
    testList "Phase 1006 — a reader's /api refusals are audited" [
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

let private inPlatformGrantTestsOverProvider =
    testList "Phase 1107 — publication readers granted inside the platform" [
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

let private refusedCredentialTestsOverProvider =
    testList "a refused credential reaches the audit trail with its reason" [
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

let tests =
    testList "GatedSsr (Phase 86)" [
        claimMappingTestsOverProvider
        directoryPipelineTests
        signInTests
        teamAdmissionTests
        publicationUnitTestsOverProvider
        readerConfinementTests
        readerRefusalAuditTestsOverProvider
        publicationPipelineTests
        inPlatformGrantTestsOverProvider
        refusedCredentialTestsOverProvider
    ]