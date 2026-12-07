// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.SessionRevocationCookieTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Primitives
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.SessionRegistry
open ToolUp.AuthProviders
open ToolUp.AuthProviders.GitHubAuthConfig
open ToolUp.Platform.Tests.InProcess

// ─── Session revocation reads the credential the provider accepted ───
//
// The provider that validated a credential stamps it on the request
// (`AcceptedCredential`), and `SessionRevocationMiddleware` derives the
// session from that stamp alone. So a token is one session whether it rides
// the `Authorization` header or the `toolup-auth-token` cookie, a revoked one
// is refused by either, and a cookie-posture sign-in has a session to list
// and revoke. Everything server-side is real: the OIDC provider against a
// mock issuer, `ScopeResolutionMiddleware`, the middleware and the
// blob-backed registry.

let private silentLogger: ILogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private issuer =
    lazy (MockOidcServer.start MockOidcServer.MockOidcConfig.defaults)

let private user = "zoe"

/// A distinct token per call: two tokens minted in the same second for one
/// subject are otherwise byte-identical, so each carries its own `jti`.
let private mintToken () =
    issuer.Force().MintTokenFor(user, [ "jti", box (Guid.NewGuid().ToString "N") ])

let private provider () : IAuthProvider =
    let s = issuer.Force()

    OidcAuthProvider.fromConfigWith (new HttpClient()) None {
        Issuer = Some s.IssuerUrl
        Audience = None
        KeySource = JwksDiscovery s.IssuerUrl
        TokenLocation = BearerOrCookie AuthSession.CookieName
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

/// Answers `<scopeId>|<sessionId>` — the scope the request resolved and the
/// session the middleware derived for it (`-` when none).
let private probe: HttpHandler =
    fun _ ctx -> task {
        let scopeId =
            AccessContext.scopeOf ctx.Items
            |> Option.map _.ScopeId
            |> Option.defaultValue "-"

        let sessionId =
            match ctx.Items.TryGetValue(box SessionRevocation.CurrentSessionItemsKey) with
            | true, (:? string as sid) -> sid
            | _ -> "-"

        ctx.Response.StatusCode <- 200
        do! ctx.Response.WriteAsync(scopeId + "|" + sessionId)
        return Some ctx
    }

type private Fixture = {
    Host: IHost
    Client: HttpClient
    Registry: ISessionRegistry
}

/// The fixture over `provider`, with `secrets` as the request's secret store
/// (the passkey provider resolves its signing secret from it).
let private startFixtureWith (provider: IAuthProvider) (secrets: ToolUp.Platform.Secrets.ISecretStore) : Fixture =
    let config = {
        ServerConfig.defaults with
            Surfaces = [ SurfaceProfile.individual ]
            Stores = {
                ServerConfig.defaults.Stores with
                    SessionRegistry =
                        BlobSessionRegistry {
                            SessionRegistryOptions.defaults with
                                RevocationCacheSeconds = 0
                        }
            }
    }

    let notifications = InMemoryNotificationChannel(None) :> INotificationChannel
    let blob = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()

    let registry =
        BlobBackedSessionRegistry(blob, None, 30, (fun () -> DateTimeOffset.UtcNow)) :> ISessionRegistry

    let permissionStore =
        PermissionStore.PermissionStore(blob) :> PermissionStore.IPermissionStore

    let host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore
                        services.AddMemoryCache() |> ignore
                        services.AddSingleton<ILogger>(silentLogger) |> ignore
                        services.AddSingleton<IAuthProvider>(provider) |> ignore
                        services.AddSingleton<ToolUp.Platform.Secrets.ISecretStore>(secrets) |> ignore
                        services.AddSingleton<ISessionRegistry>(registry) |> ignore

                        services.AddSingleton<PermissionStore.IPermissionStore>(permissionStore)
                        |> ignore

                        ComposeScopeResolver.registerScopeResolution
                            services
                            config
                            None
                            notifications
                            silentLogger
                            []
                            []
                            []
                            None)
                    .Configure(fun (app: IApplicationBuilder) ->
                        app.UseMiddleware<Middleware.ScopeResolutionMiddleware>(config) |> ignore

                        app.UseMiddleware<SessionRevocation.SessionRevocationMiddleware>(config)
                        |> ignore

                        app.UseGiraffe(choose [ route "/api/rest" >=> probe; route "/reports" >=> probe ]))
                |> ignore)
            .Build()

    host.StartAsync().GetAwaiter().GetResult()

    {
        Host = host
        Client = host.GetTestClient()
        Registry = registry
    }

let private stop (f: Fixture) =
    f.Client.Dispose()
    f.Host.StopAsync().GetAwaiter().GetResult()
    f.Host.Dispose()

let private startFixture () =
    startFixtureWith (provider ()) (ToolUp.Platform.Testing.Fakes.standardSecretStore ())

let private send (f: Fixture) (path: string) (header: string option) (cookie: string option) = task {
    use request = new HttpRequestMessage(HttpMethod.Get, path)

    header
    |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

    cookie
    |> Option.iter (fun t -> request.Headers.Add("Cookie", AuthSession.CookieName + "=" + t))

    let! response = f.Client.SendAsync request
    let! body = response.Content.ReadAsStringAsync()

    let setCookies =
        match response.Headers.TryGetValues "Set-Cookie" with
        | true, values -> List.ofSeq values
        | _ -> []

    return response.StatusCode, body, setCookies
}

/// The `(scopeId, sessionId)` a 200 probe answered.
let private sessionOf (body: string) =
    match body.Split '|' with
    | [| scopeId; sessionId |] -> scopeId, sessionId
    | _ -> failwithf "unexpected probe body: %s" body

let private revoke (f: Fixture) (scopeId: string, sessionId: string) =
    f.Registry.Revoke(scopeId, sessionId, UserId "admin")
    |> Async.RunSynchronously
    |> function
        | Ok() -> ()
        | Error e -> failwithf "revoke failed: %A" e

let private listed (f: Fixture) (scopeId: string) =
    f.Registry.ListForUser(scopeId, UserId user)
    |> Async.RunSynchronously
    |> function
        | Ok sessions -> sessions
        | Error e -> failwithf "list failed: %A" e

let private withFixtureOf (start: unit -> Fixture) (body: Fixture -> Task<unit>) =
    let f = start ()

    try
        (body f).GetAwaiter().GetResult()
    finally
        stop f

let private withFixture body = withFixtureOf startFixture body

let private expiresTheCookie (setCookies: string list) =
    setCookies
    |> List.exists (fun c ->
        c.StartsWith(AuthSession.CookieName + "=;", StringComparison.Ordinal)
        && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))

let private middlewareTests =
    testList "SessionRevocationMiddleware reads the accepted credential" [
        testCase "a cookie sign-in records a session the list shows"
        <| fun () ->
            withFixture (fun f -> task {
                let token = mintToken ()
                let! status, body, _ = send f "/api/rest" None (Some token)
                Expect.equal status HttpStatusCode.OK "the cookie authenticates"
                let scopeId, sessionId = sessionOf body
                Expect.notEqual sessionId "-" "a cookie-carried credential derives a session"

                Expect.equal
                    (listed f scopeId |> List.map _.SessionId)
                    [ sessionId ]
                    "the cookie sign-in is in the session list"
            })

        testCase "a revoked token presented as a cookie is refused, and its cookie expired"
        <| fun () ->
            withFixture (fun f -> task {
                let token = mintToken ()
                let! _, body, _ = send f "/api/rest" None (Some token)
                revoke f (sessionOf body)
                let! status, refused, setCookies = send f "/api/rest" None (Some token)
                Expect.equal status HttpStatusCode.Unauthorized "a revoked cookie is refused"
                Expect.stringContains refused "session_revoked" "the refusal names the revocation"
                Expect.isTrue (expiresTheCookie setCookies) $"the revoked cookie is expired: %A{setCookies}"
            })

        testCase "a revoked token presented as a header is refused, and no cookie is touched"
        <| fun () ->
            withFixture (fun f -> task {
                let token = mintToken ()
                let! _, body, _ = send f "/api/rest" (Some token) None
                revoke f (sessionOf body)
                let! status, refused, setCookies = send f "/api/rest" (Some token) None
                Expect.equal status HttpStatusCode.Unauthorized "a revoked header token is refused"
                Expect.stringContains refused "session_revoked" "the refusal names the revocation"
                Expect.isEmpty setCookies "a header-carried credential expires no cookie"
            })

        testCase "one token is one session, by header or by cookie"
        <| fun () ->
            withFixture (fun f -> task {
                let token = mintToken ()
                let! _, byHeader, _ = send f "/api/rest" (Some token) None
                let! _, byCookie, _ = send f "/api/rest" None (Some token)
                Expect.equal (sessionOf byCookie) (sessionOf byHeader) "the carrier does not change the session"
                let scopeId, _ = sessionOf byHeader
                Expect.hasLength (listed f scopeId) 1 "one sign-in, one listed session"

                revoke f (sessionOf byHeader)
                let! status, _, _ = send f "/api/rest" None (Some token)
                Expect.equal status HttpStatusCode.Unauthorized "revoked by header, refused by cookie"
            })

        testCase "both present: the header the provider accepted is the session"
        <| fun () ->
            withFixture (fun f -> task {
                let headerToken = mintToken ()
                let cookieToken = mintToken ()
                let! _, cookieBody, _ = send f "/api/rest" None (Some cookieToken)
                revoke f (sessionOf cookieBody)

                let! status, body, _ = send f "/api/rest" (Some headerToken) (Some cookieToken)
                Expect.equal status HttpStatusCode.OK "a live header is honoured beside a revoked cookie"

                let! _, headerOnly, _ = send f "/api/rest" (Some headerToken) None
                Expect.equal (sessionOf body) (sessionOf headerOnly) "the session is the header's"

                revoke f (sessionOf headerOnly)
                let! status, _, setCookies = send f "/api/rest" (Some headerToken) (Some(mintToken ()))
                Expect.equal status HttpStatusCode.Unauthorized "a revoked header is refused beside a live cookie"
                Expect.isEmpty setCookies "the cookie the provider did not accept is left alone"
            })

        testCase "a revoked session is refused on a page route"
        <| fun () ->
            withFixture (fun f -> task {
                let token = mintToken ()
                let! status, body, _ = send f "/reports" None (Some token)
                Expect.equal status HttpStatusCode.OK "a page route resolves the cookie's principal"
                let scopeId, sessionId = sessionOf body
                Expect.notEqual sessionId "-" "a credential spent on a page route is a session"
                revoke f (scopeId, sessionId)
                let! status, _, setCookies = send f "/reports" None (Some token)
                Expect.equal status HttpStatusCode.Unauthorized "a revoked credential is refused on a page"
                Expect.isTrue (expiresTheCookie setCookies) "and the page response signs the browser out"
            })

        testCase "an anonymous page visitor records no session"
        <| fun () ->
            withFixture (fun f -> task {
                let! status, body, _ = send f "/reports" None None
                Expect.equal status HttpStatusCode.OK "an anonymous page loads"
                Expect.equal (snd (sessionOf body)) "-" "no credential, no session"
            })
    ]

// ─── The stamp itself ────────────────────────────────────────────────

let private jwtWith (jti: string) =
    let b64 (s: string) =
        Base64Url.encode (Text.Encoding.UTF8.GetBytes s)

    b64 """{"alg":"none"}""" + "." + b64 (sprintf """{"jti":"%s"}""" jti) + ".sig"

let private stampTests =
    testList "AcceptedCredential" [
        testCase "the stamp holds the credential's identity, never the credential"
        <| fun () ->
            let ctx = DefaultHttpContext()
            let token = "an-opaque-access-token"
            AcceptedCredential.stamp ctx.Items (SessionIdentity.accept (CredentialCarrier.Cookie "c") token)

            match AcceptedCredential.ofItems ctx.Items with
            | Some accepted ->
                Expect.isFalse (accepted.Identity.Contains token) "the raw token is not stored"
                Expect.equal accepted.Carrier (CredentialCarrier.Cookie "c") "the carrier is kept"
            | None -> failtest "nothing stamped"

        testCase "a JWT's identity is its jti"
        <| fun () -> Expect.equal (SessionIdentity.identityOf (jwtWith "tok-1")) "jti:tok-1" "jti wins"

        testCase "a session derived from the stamp is the one the raw credential derives"
        <| fun () ->
            // Session ids recorded before the stamp existed were derived from
            // the raw bearer; a revocation recorded then still bites.
            for credential in [ jwtWith "tok-1"; "an-opaque-access-token" ] do
                let ctx = DefaultHttpContext()

                AcceptedCredential.stamp
                    ctx.Items
                    (SessionIdentity.accept (CredentialCarrier.Header "Authorization") credential)

                Expect.equal
                    (SessionIdentity.ofAccepted (Subject.AuthenticatedUser "u") (AcceptedCredential.ofItems ctx.Items))
                    (Some(SessionIdentity.ofCredential "u" credential))
                    "the derivation is unchanged"
    ]

// ─── The GitHub provider stamps what it accepted ─────────────────────

[<Literal>]
let private GitHubClientId = "client-123"

/// Answers check-token for `GitHubClientId` and `GET /user`; any other token
/// (`refused-token`) is unknown to the check-token endpoint.
type private StubGitHub() =
    inherit HttpMessageHandler()

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> = task {
        let path = request.RequestUri.AbsolutePath

        let! body =
            match request.Content with
            | null -> Task.FromResult ""
            | content -> content.ReadAsStringAsync()

        let json (status: HttpStatusCode) (text: string) =
            let resp = new HttpResponseMessage(status)
            resp.Content <- new StringContent(text)
            resp

        return
            if path = sprintf "/applications/%s/token" GitHubClientId then
                if body.Contains "refused-token" then
                    json HttpStatusCode.NotFound """{"message":"Not Found"}"""
                else
                    json
                        HttpStatusCode.OK
                        (sprintf """{"app":{"client_id":"%s"},"user":{"id":583231,"login":"octocat"}}""" GitHubClientId)
            elif path.EndsWith "/user" then
                json HttpStatusCode.OK """{"id":583231,"login":"octocat","name":"The Octocat"}"""
            else
                json HttpStatusCode.NotFound """{"message":"Not Found"}"""
    }

let private gitHubProvider (location: TokenLocation) =
    let config = {
        GitHubAuthConfig.defaults with
            ClientId = GitHubClientId
            TokenLocation = location
            CacheTtlSeconds = 60
    }

    let secrets = ToolUp.Platform.Testing.Fakes.standardSecretStore ()

    secrets.SetSecret(ScopeKey.PlatformContainer, config.ClientSecretKey, "the-client-secret")
    |> Async.RunSynchronously
    |> ignore

    GitHubAuthProvider.fromConfigWith (new HttpClient(new StubGitHub())) None secrets config

let private gitHubStamp (provider: IAuthProvider) (header: string option) (cookie: string option) =
    let ctx = DefaultHttpContext()

    header
    |> Option.iter (fun t -> ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + t))

    cookie
    |> Option.iter (fun t -> ctx.Request.Headers["Cookie"] <- StringValues(AuthSession.CookieName + "=" + t))

    provider.ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
    |> Async.RunSynchronously
    |> ignore

    AcceptedCredential.ofItems ctx.Items |> Option.map _.Carrier

let private gitHubTests =
    testList "GitHub provider stamps the credential it accepted" [
        testCase "a cookie, a header, both, a cache hit, and a refusal"
        <| fun () ->
            let provider = gitHubProvider (BearerOrCookie AuthSession.CookieName)
            let cookie = Some(CredentialCarrier.Cookie AuthSession.CookieName)
            let header = Some(CredentialCarrier.Header "Authorization")
            Expect.equal (gitHubStamp provider None (Some "gho_a")) cookie "a cookie-carried token"
            Expect.equal (gitHubStamp provider None (Some "gho_a")) cookie "the same token from the cache"
            Expect.equal (gitHubStamp provider (Some "gho_b") None) header "a header-carried token"
            Expect.equal (gitHubStamp provider (Some "gho_b") (Some "gho_a")) header "the header wins when both ride"
            Expect.isNone (gitHubStamp provider None (Some "refused-token")) "a refused token stamps nothing"
    ]

// ─── The StaticJwt provider, and the passkey provider over it ────────

let private staticJwtSecret = "static-jwt-secret-at-least-32-bytes!"

/// An HS256 token for `user` under `secret`, with a `jti` of its own.
let private mintStaticJwt (secret: string) =
    let b64 (s: string) =
        Base64Url.encode (Text.Encoding.UTF8.GetBytes s)

    let exp = DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds()

    let signingInput =
        b64 """{"alg":"HS256","typ":"JWT"}"""
        + "."
        + b64 (sprintf """{"sub":"%s","jti":"%s","exp":%d}""" user (Guid.NewGuid().ToString "N") exp)

    let signature =
        Base64Url.encode (
            Infra.JwtCrypto.computeHmac (Text.Encoding.UTF8.GetBytes secret) (Text.Encoding.UTF8.GetBytes signingInput)
        )

    signingInput + "." + signature

let private staticJwtProvider () : IAuthProvider =
    StaticJwtAuthProvider.StaticJwtAuthProvider(
        {
            Secret = staticJwtSecret
            Issuer = None
            Audience = None
        }
    )

let private startStaticJwt () =
    startFixtureWith (staticJwtProvider ()) (ToolUp.Platform.Testing.Fakes.standardSecretStore ())

let private passkeyConfig =
    ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.create "example.com" "Example" [ "https://example.com" ]

let private passkeySecret = "passkey-signing-secret-at-least-32-b"

let private startPasskey () =
    let secrets = ToolUp.Platform.Testing.Fakes.standardSecretStore ()

    secrets.SetSecret(
        ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.PlatformContainer,
        ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.SigningKeySecretName,
        passkeySecret
    )
    |> Async.RunSynchronously
    |> ignore

    startFixtureWith (PasskeyAuthProvider.PasskeyAuthProvider passkeyConfig) secrets

/// What the passkey ceremony mints once an assertion verifies.
let private mintPasskey () =
    ToolUp.AuthProviders.Passkey.PasskeySessionToken.mint passkeySecret passkeyConfig {
        UserId = UserId user
        DisplayName = "Zoe"
        Email = None
    }

/// A bearer the provider accepts is a recorded session, and once revoked the
/// same bearer is refused.
let private recordedAndRevocable (start: unit -> Fixture) (mint: unit -> string) () =
    withFixtureOf start (fun f -> task {
        let token = mint ()
        let! status, body, _ = send f "/api/rest" (Some token) None
        Expect.equal status HttpStatusCode.OK "the bearer authenticates"
        let scopeId, sessionId = sessionOf body
        Expect.notEqual sessionId "-" "the accepted bearer derives a session"

        Expect.equal (listed f scopeId |> List.map _.SessionId) [ sessionId ] "the sign-in is in the session list"

        revoke f (scopeId, sessionId)
        let! status, refused, _ = send f "/api/rest" (Some token) None
        Expect.equal status HttpStatusCode.Unauthorized "the revoked bearer is refused"
        Expect.stringContains refused "session_revoked" "the refusal names the revocation"
    })

let private staticJwtTests =
    testList "StaticJwt and passkey providers stamp the credential they accepted" [
        testCase "a StaticJwt bearer is a recorded session, refused once revoked"
        <| recordedAndRevocable startStaticJwt (fun () -> mintStaticJwt staticJwtSecret)
        testCase "a passkey session token is a recorded session, refused once revoked"
        <| recordedAndRevocable startPasskey mintPasskey
        testCase "a refused StaticJwt bearer stamps nothing"
        <| fun () ->
            let ctx = DefaultHttpContext()
            let forged = mintStaticJwt "another-secret-of-thirty-two-bytes!!"
            ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + forged)

            staticJwtProvider().ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
            |> Async.RunSynchronously
            |> ignore

            Expect.isNone (AcceptedCredential.ofItems ctx.Items) "a refused bearer is not stamped"
    ]

let tests =
    testList "Phase 1293 — session revocation reads the credential the provider accepted" [
        middlewareTests
        stampTests
        gitHubTests
        staticJwtTests
    ]