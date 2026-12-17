// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.GuardedApiNoPrincipalTests

// ─── A guarded module API refuses a request that carries no principal ───
//
// `ScopeResolutionMiddleware` observes a fault that lands before its first
// per-request read (the auth provider cannot be resolved, or throws when
// asked for the user) and lets the request continue with NO principal
// stamped. The surface gate then judges it as a fresh anonymous session, so
// on a deployment that admits anonymous callers to a module's routes the
// request reaches the module's guarded API. The module gate must refuse it
// (403, the gate's own refusal), never serve it unchecked: a request with no
// principal has had no module permission read for it.
//
// Driven through the real request pipeline: the real middleware, the real
// surface gate, the real scoped `AccessContext` factory and the module's
// routes as `ServerModule.withGuardedApi` mounts them. The controls: an
// ordinary anonymous caller of the same deployment, and a signed-in user the
// module is open to, are both still served. A module that declares a grant
// policy refuses the faulted request too, as it refuses its ordinary callers.

open System
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

/// One method a caller of any kind may call, once past the module gate. It
/// answers who it served: the principal's subject, or "no principal".
type NoPrincipalProbeApi = {
    [<AllowAnonymous>]
    Answer: unit -> Async<string>
}

let private probeApi (ctx: HttpContext) : NoPrincipalProbeApi = {
    Answer =
        fun () -> async {
            return
                match AccessContext.tryResolve ctx.RequestServices with
                | Some access ->
                    match access.Subject with
                    | AuthenticatedUser userId -> $"served user {userId}"
                    | AnonymousSession _ -> "served an anonymous session"
                    | other -> $"served {other}"
                | None -> "served with no principal"
        }
}

let private moduleName = "NoPrincipalProbe"
let private answerPath = "/api/NoPrincipalProbeApi/Answer"

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// The header the test provider reads a signed-in user from.
[<Literal>]
let private UserHeader = "X-Probe-User"

/// How the deployment's auth provider behaves.
type private Provider =
    /// Reads `UserHeader`: a user when present, anonymous otherwise.
    | Ordinary
    /// The container cannot build it: resolving it throws.
    | ThrowsWhenResolved
    /// It resolves, and throws when asked for the user.
    | ThrowsForUser

let private ordinaryProvider: IAuthProvider =
    let userOf (rc: RequestContext) =
        let ctx = RequestContext.value rc :?> HttpContext

        match ctx.Request.Headers.TryGetValue UserHeader with
        | true, v when v.Count > 0 && not (String.IsNullOrEmpty v[0]) -> {
            AuthenticatedUser.anonymous with
                UserId = UserId v[0]
                DisplayName = v[0]
          }
        | _ -> AuthenticatedUser.anonymous

    { new IAuthProvider with
        member _.GetUser rc = async { return userOf rc }
        member _.ValidateRequest rc = async { return Ok(userOf rc) }
        member _.IsCryptographicallyVerified = false
    }

let private throwingProvider: IAuthProvider =
    { new IAuthProvider with
        member _.GetUser _ = async { return raise (InvalidOperationException "the identity provider is unreachable") }

        member _.ValidateRequest _ = async {
            return raise (InvalidOperationException "the identity provider is unreachable")
        }

        member _.IsCryptographicallyVerified = false
    }

/// A deployment with a public landing and per-user persistence whose probe
/// module declares its routes open to anonymous callers.
let private config = {
    ServerConfig.defaults with
        Surfaces = Surfaces.anonymousAndIndividual
}

/// POST the probe's one method through the SDK's request pipeline, in the
/// SDK's order. `user` is sent as the signed-in user when given; with
/// `consent` the module declares `GrantPolicy.RequiresSubjectConsent`.
let private callWith (consent: bool) (provider: Provider) (user: string option) = async {
    let guarded = ServerModule.create moduleName |> ServerModule.withGuardedApi probeApi

    let notifications = InMemoryNotificationChannel(None) :> INotificationChannel

    use host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore
                        services.AddSingleton<ILogger>(silentLogger) |> ignore

                        if consent then
                            services.AddSingleton<GrantPolicyGuard.ModuleGrantPolicyRegistry>(
                                GrantPolicyGuard.ModuleGrantPolicyRegistry.ofDeclarations [
                                    moduleName, GrantPolicy.RequiresSubjectConsent
                                ]
                            )
                            |> ignore

                        match provider with
                        | Ordinary -> services.AddSingleton<IAuthProvider>(ordinaryProvider) |> ignore
                        | ThrowsForUser -> services.AddSingleton<IAuthProvider>(throwingProvider) |> ignore
                        | ThrowsWhenResolved ->
                            services.AddScoped<IAuthProvider>(fun _ ->
                                raise (InvalidOperationException "the auth provider cannot be built"))
                            |> ignore

                        ComposeScopeResolver.registerScopeResolution
                            services
                            config
                            None
                            notifications
                            silentLogger
                            [ "/api/noprincipalprobeapi/", SurfaceRequirement.public_ ]
                            []
                            []
                            None)
                    .Configure(fun (app: IApplicationBuilder) ->
                        app.UseMiddleware<Middleware.ScopeResolutionMiddleware>(config) |> ignore
                        app.UseMiddleware<SurfaceEnforcement.SurfaceEnforcementMiddleware>() |> ignore
                        app.UseGiraffe(choose guarded.Handlers))
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    use client = host.GetTestClient()
    use request = new HttpRequestMessage(HttpMethod.Post, answerPath)
    request.Content <- new StringContent("[]", Encoding.UTF8, "application/json")
    user |> Option.iter (fun u -> request.Headers.Add(UserHeader, u))
    use! resp = client.SendAsync request |> Async.AwaitTask
    let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
    do! host.StopAsync() |> Async.AwaitTask
    return resp.StatusCode, body
}

let private call = callWith false

/// The propagated error the client reads: `{ error, ignored, handled }`.
let private propagatedError (body: string) =
    use doc = JsonDocument.Parse body
    doc.RootElement.GetProperty("error").GetString()

[<Tests>]
let tests =
    testList "a guarded module API refuses a request with no principal" [

        testAsync "an auth provider that cannot be resolved: the guarded call is refused, not served" {
            let! status, body = call ThrowsWhenResolved None

            Expect.equal
                status
                HttpStatusCode.Forbidden
                $"a request with no principal is refused with 403, not served: {body}"

            Expect.equal
                (propagatedError body)
                $"Access denied to module '{moduleName}'"
                "the module gate's own refusal"
        }

        testAsync "an auth provider that throws for the user: the guarded call is refused, not served" {
            let! status, body = call ThrowsForUser None

            Expect.equal
                status
                HttpStatusCode.Forbidden
                $"a request with no principal is refused with 403, not served: {body}"

            Expect.equal
                (propagatedError body)
                $"Access denied to module '{moduleName}'"
                "the module gate's own refusal"
        }

        testAsync "control: an ordinary anonymous caller of the same deployment is served" {
            let! status, body = call Ordinary None
            Expect.equal status HttpStatusCode.OK "an anonymous caller the route admits is answered"
            Expect.stringContains body "served an anonymous session" "under its own principal"
        }

        testAsync "control: a signed-in user the module is open to is served" {
            let! status, body = call Ordinary (Some "probe-user")
            Expect.equal status HttpStatusCode.OK "a permitted user is answered"
            Expect.stringContains body "served user probe-user" "as the signed-in user"
        }

        testAsync "a module with a grant policy refuses the faulted request as it refuses its callers with no grant" {
            for provider in [ ThrowsWhenResolved; ThrowsForUser ] do
                let! status, body = callWith true provider None

                Expect.equal
                    status
                    HttpStatusCode.Forbidden
                    $"{provider}: a request with no principal is refused, not served: {body}"

            for user in [ None; Some "probe-user" ] do
                let! status, body = callWith true Ordinary user
                Expect.equal status HttpStatusCode.Forbidden $"{user}: no live grant, refused: {body}"
        }
    ]