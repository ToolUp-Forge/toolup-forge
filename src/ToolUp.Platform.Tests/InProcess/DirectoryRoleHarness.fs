// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DirectoryRoleHarness

open System
open System.Net.Http
open System.Text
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
open ToolUp.Platform.Compose.Server
open ToolUp.PublicRendering
open ToolUp.Remoting.Server
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Support

// The composed pipeline that answers a page by a directory role and an API by a
// granted one, over whichever provider signs the reader in.

// ── B — the composed pipeline ───────────────────────────────────────

/// The API record a deployment would mount. Classified by the real
/// attribute classifier, evaluated by the real evaluator.
type GuardedApi = {
    [<RequiresRole "PlatformAdmin">]
    AdminOnly: unit -> Async<int>
    [<RequiresRole "Publisher">]
    PublishReport: unit -> Async<int>
}

let internal guarded = AuthClassifier.classify typeof<GuardedApi>

let silentLogger: ILogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// `/page/<role>` answers what `AudienceGate` decides for a `ScopeGated
/// [role]` page over the request's scoped `AccessContext`; `/api/<method>`
/// answers what the classifier decides for that `GuardedApi` method over
/// the default `ForgeAuthContext` resolver. 200 admitted, 403 refused,
/// 401 when the page wants a sign-in.
let probeRoutes: HttpHandler =
    choose [
        routef "/page/%s" (fun role next ctx ->
            let access = ctx.RequestServices.GetRequiredService<AccessContext>()

            match AudienceGate.evaluate access (PageAudience.ScopeGated [ role ]) with
            | AudienceDecision.Allow -> text "page" next ctx
            | AudienceDecision.RequireAuthentication -> setStatusCode 401 next ctx
            | AudienceDecision.Forbidden -> setStatusCode 403 next ctx)
        routef "/api/%s" (fun methodName next ctx -> task {
            let! forge = ApiSeams.defaultForgeAuthContextResolver ctx |> Async.StartAsTask

            let auth =
                { new IAuthContext with
                    member _.HasRole role = forge.HasRole role
                    member _.HasClaim(claim, value) = forge.HasClaim(claim, value)
                    member _.HasTenant() = forge.HasTenant()
                    member _.IsAnonymous() = forge.IsAnonymous()
                    member _.SubjectId = forge.SubjectId
                }

            match AuthClassifier.evaluate (Map.find methodName guarded) (Some auth) with
            | AuthDecision.Allow -> return! text "api" next ctx
            | AuthDecision.Deny _ -> return! setStatusCode 403 next ctx
        })
    ]

/// The SDK's request pipeline, in the SDK's order, on an individual
/// (team-less) deployment whose auth provider is `auth`.
let startHost (auth: IAuthProvider) : Async<IHost> = async {
    let config = {
        ServerConfig.defaults with
            Surfaces = [ SurfaceProfile.individual ]
    }

    let blob = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()
    let notifications = InMemoryNotificationChannel(None) :> INotificationChannel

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
                        services.AddSingleton<ILogger>(silentLogger) |> ignore
                        services.AddSingleton<IAuthProvider>(auth) |> ignore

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
                        app.UseMiddleware<SurfaceEnforcement.SurfaceEnforcementMiddleware>() |> ignore
                        app.UseGiraffe probeRoutes)
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    return host
}

/// Status for each `(credential, path)` cell under `auth`, one host for the lot.
let statusesUnder (auth: IAuthProvider) (cells: (string * string) list) = async {
    use! host = startHost auth
    use client = host.GetTestClient()

    let! results =
        cells
        |> List.map (fun (token, path) -> async {
            use request = new HttpRequestMessage(HttpMethod.Get, path)
            request.Headers.Add("Authorization", "Bearer " + token)
            use! response = client.SendAsync request |> Async.AwaitTask
            return int response.StatusCode
        })
        |> Async.Sequential

    do! host.StopAsync() |> Async.AwaitTask
    return List.ofArray results
}