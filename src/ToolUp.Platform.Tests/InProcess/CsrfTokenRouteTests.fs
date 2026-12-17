// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.CsrfTokenRouteTests

// ─── The token endpoint says when tokens are not in use ──────────────
//
// `GET /api/csrf-token` is mounted in every posture. Without security
// hardening it answers `204 No Content` with no body and no cookie, so the
// client can tell "tokens are not in use here" from "the endpoint failed"
// and warns only for the second. With hardening it mints a token as before,
// and answers 503 when it cannot.
//
// Pinned through the REAL composed router (`BuildRouteHandlers`) behind the
// real `CsrfMiddleware`, in both postures: a test of the handler alone would
// pass unchanged if the router stopped mounting it. The answer changes no
// check, so the same host also shows a hardened deployment still refusing a
// state-changing call that carries no token.

open System.Net
open System.Net.Http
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
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.SurfaceEnforcement

let private configWith (hardening: SecurityHardeningMode) : ServerConfig = {
    ServerConfig.defaults with
        Surfaces = Surfaces.individual
        SecurityPosture = {
            ServerConfig.defaults.SecurityPosture with
                SecurityHardening = hardening
        }
}

/// What a request saw: its status, body, `Set-Cookie` and `Cache-Control`.
type private Answer = {
    Status: HttpStatusCode
    Body: string
    SetCookie: string list
    CacheControl: string
}

/// One request against a fresh host serving the composed router over
/// `config`, behind `CsrfMiddleware` as `ServerApp` places it.
let private send (config: ServerConfig) (dataProtection: bool) (request: unit -> HttpRequestMessage) = async {
    let built =
        BuildRouteHandlers.buildRouteHandlers config [] [] ComposeExtensions.empty [] None NoNotifications None None

    let registry = SurfaceRequirementRegistry.fromServerConfig config

    use host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore

                        if dataProtection then
                            services.AddDataProtection() |> ignore)
                    .Configure(fun (app: IApplicationBuilder) ->
                        app
                            .Use(fun (next: RequestDelegate) ->
                                RequestDelegate(fun ctx ->
                                    CsrfMiddleware(next, config, registry).InvokeAsync ctx :> Task))
                            .UseGiraffe(choose [ built.Router [] ]))
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    use client = host.GetTestClient()
    use! resp = client.SendAsync(request ()) |> Async.AwaitTask
    let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask

    let setCookie =
        match resp.Headers.TryGetValues "Set-Cookie" with
        | true, values -> List.ofSeq values
        | _ -> []

    let cacheControl =
        match resp.Headers.CacheControl with
        | null -> ""
        | cc -> cc.ToString()

    do! host.StopAsync() |> Async.AwaitTask

    return {
        Status = resp.StatusCode
        Body = body
        SetCookie = setCookie
        CacheControl = cacheControl
    }
}

let private getToken () =
    new HttpRequestMessage(HttpMethod.Get, Csrf.TokenPath)

let private postWithoutToken () =
    new HttpRequestMessage(HttpMethod.Post, "/api/Foo/Bar", Content = new StringContent("[]"))

[<Tests>]
let tests =
    testList "the token endpoint says when tokens are not in use" [

        testCaseAsync "without hardening it answers 204: no body, no cookie, not cached"
        <| async {
            let! answer = send (configWith NoSecurityHardening) true getToken

            Expect.equal answer.Status HttpStatusCode.NoContent "mounted, and says tokens are not in use"
            Expect.equal answer.Body "" "no body"
            Expect.isEmpty answer.SetCookie "no cookie"
            Expect.stringContains answer.CacheControl "no-store" "not cached"
        }

        testCaseAsync "with hardening it mints a token and sets the cookie, as before"
        <| async {
            let! answer = send (configWith DefaultSecurityHardening) true getToken

            Expect.equal answer.Status HttpStatusCode.OK "a token"
            Expect.stringContains answer.Body "\"Token\":\"" "the token in the body"

            Expect.exists answer.SetCookie (fun c -> c.StartsWith(Csrf.CookieName + "=")) "the double-submit cookie"

            Expect.stringContains answer.CacheControl "no-store" "not cached"
        }

        testCaseAsync "with hardening and no DataProtection it answers 503, as before"
        <| async {
            let! answer = send (configWith DefaultSecurityHardening) false getToken

            Expect.equal answer.Status HttpStatusCode.ServiceUnavailable "cannot mint"
            Expect.stringContains answer.Body "csrf_unavailable" "says why"
        }

        testCaseAsync "with hardening a state-changing call without a token is still refused"
        <| async {
            let! answer = send (configWith DefaultSecurityHardening) true postWithoutToken

            Expect.equal answer.Status HttpStatusCode.Forbidden "the check is unchanged"
            Expect.stringContains answer.Body "csrf_validation_failed" "refused by the token check"
        }

        testCaseAsync "without hardening a state-changing call is not checked, as before"
        <| async {
            let! answer = send (configWith NoSecurityHardening) true postWithoutToken

            Expect.notEqual answer.Status HttpStatusCode.Forbidden "no token check without hardening"
        }
    ]