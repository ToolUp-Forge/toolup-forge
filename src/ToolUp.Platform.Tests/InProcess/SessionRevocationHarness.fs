// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.SessionRevocationHarness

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
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.Support

// A host whose requests resolve a scope and then a session, and the middleware's
// cases over whichever provider it composes.

let silentLogger: ILogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let user = "zoe"

/// Answers `<scopeId>|<sessionId>` — the scope the request resolved and the
/// session the middleware derived for it (`-` when none).
let probe: HttpHandler =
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

type Fixture = {
    Host: IHost
    Client: HttpClient
    Registry: ISessionRegistry
}

/// The fixture over `provider`, with `secrets` as the request's secret store
/// (the passkey provider resolves its signing secret from it).
let startFixtureWith (provider: IAuthProvider) (secrets: ToolUp.Platform.Secrets.ISecretStore) : Fixture =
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

let stop (f: Fixture) =
    f.Client.Dispose()
    f.Host.StopAsync().GetAwaiter().GetResult()
    f.Host.Dispose()

let send (f: Fixture) (path: string) (header: string option) (cookie: string option) = task {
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
let sessionOf (body: string) =
    match body.Split '|' with
    | [| scopeId; sessionId |] -> scopeId, sessionId
    | _ -> failwithf "unexpected probe body: %s" body

let revoke (f: Fixture) (scopeId: string, sessionId: string) =
    f.Registry.Revoke(scopeId, sessionId, UserId "admin")
    |> Async.RunSynchronously
    |> function
        | Ok() -> ()
        | Error e -> failwithf "revoke failed: %A" e

let listed (f: Fixture) (scopeId: string) =
    f.Registry.ListForUser(scopeId, UserId user)
    |> Async.RunSynchronously
    |> function
        | Ok sessions -> sessions
        | Error e -> failwithf "list failed: %A" e

let withFixtureOf (start: unit -> Fixture) (body: Fixture -> Task<unit>) =
    let f = start ()

    try
        (body f).GetAwaiter().GetResult()
    finally
        stop f

let expiresTheCookie (setCookies: string list) =
    setCookies
    |> List.exists (fun c ->
        c.StartsWith(AuthSession.CookieName + "=;", StringComparison.Ordinal)
        && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))

/// The middleware over whatever provider `start` composes, which must read a
/// credential off the header and the session cookie alike.
let middlewareTests (start: unit -> Fixture) (newToken: unit -> string) =
    let withFixture body = withFixtureOf start body

    testList "SessionRevocationMiddleware reads the accepted credential" [
        testCase "a cookie sign-in records a session the list shows"
        <| fun () ->
            withFixture (fun f -> task {
                let token = newToken ()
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
                let token = newToken ()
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
                let token = newToken ()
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
                let token = newToken ()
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
                let headerToken = newToken ()
                let cookieToken = newToken ()
                let! _, cookieBody, _ = send f "/api/rest" None (Some cookieToken)
                revoke f (sessionOf cookieBody)

                let! status, body, _ = send f "/api/rest" (Some headerToken) (Some cookieToken)
                Expect.equal status HttpStatusCode.OK "a live header is honoured beside a revoked cookie"

                let! _, headerOnly, _ = send f "/api/rest" (Some headerToken) None
                Expect.equal (sessionOf body) (sessionOf headerOnly) "the session is the header's"

                revoke f (sessionOf headerOnly)
                let! status, _, setCookies = send f "/api/rest" (Some headerToken) (Some(newToken ()))
                Expect.equal status HttpStatusCode.Unauthorized "a revoked header is refused beside a live cookie"
                Expect.isEmpty setCookies "the cookie the provider did not accept is left alone"
            })

        testCase "a revoked session is refused on a page route"
        <| fun () ->
            withFixture (fun f -> task {
                let token = newToken ()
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

/// A bearer the provider accepts is a recorded session, and once revoked the
/// same bearer is refused.
let recordedAndRevocable (start: unit -> Fixture) (mint: unit -> string) () =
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