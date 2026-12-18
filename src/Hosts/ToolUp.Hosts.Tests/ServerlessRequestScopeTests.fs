// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Hosts.Tests.ServerlessRequestScopeTests

// ─── A serverless invocation has a request scope ───────────────────────
//
// Each adapter (AWS Lambda HTTP API v2, REST API v1 and ALB; Azure
// Functions; Google Cloud Functions through the Functions Framework) is
// driven through its PUBLIC bridge against one composed pipeline: the real
// scope-resolution registration (the scoped `AccessContext` factory and the
// context accessor), the real `ScopeResolutionMiddleware` and surface gate,
// and three modules mounted by `ServerModule.withGuardedApi`:
//
//   - `Open`: every member may open it;
//   - `Restricted`: open to alice, not to bob;
//   - `Consent`: declares `GrantPolicy.RequiresSubjectConsent`, and no
//     caller holds a live grant.
//
// Every case runs in Production and in Development, where the container
// validates scopes. Each probe method resolves a scoped, disposable
// `InvocationProbe` from `RequestServices` and answers who it served, read
// from the scoped `AccessContext`.

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Text
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Azure.Functions.Worker
open Microsoft.Azure.Functions.Worker.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Amazon.Lambda.APIGatewayEvents
open Amazon.Lambda.ApplicationLoadBalancerEvents
open Google.Cloud.Functions.Hosting
open ToolUp.Hosts.AwsLambda
open ToolUp.Hosts.AzureFunctions
open ToolUp.Hosts.GoogleCloudFunctions
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Config
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Auth
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.PermissionStore

// ── the composed deployment ──────────────────────────────────────────

/// The header the test auth provider reads the signed-in user from.
[<Literal>]
let private UserHeader = "X-Probe-User"

let private teamId = "team-hosts"

/// A scoped, disposable service: one instance per invocation, disposed when
/// the invocation's scope is.
type InvocationProbe() =
    member val Disposed = false with get, set

    interface IDisposable with
        member this.Dispose() = this.Disposed <- true

/// Every `InvocationProbe` the container created, in creation order.
type ProbeLedger() =
    let created = ConcurrentQueue<InvocationProbe>()

    member _.Create() =
        let probe = new InvocationProbe()
        created.Enqueue probe
        probe

    member _.Created = List.ofSeq created

/// The one method each probe module serves.
type OpenProbeApi = {
    [<AllowAnonymous>]
    WhoAmI: unit -> Async<string>
}

type RestrictedProbeApi = {
    [<AllowAnonymous>]
    WhoAmI: unit -> Async<string>
}

type ConsentProbeApi = {
    [<AllowAnonymous>]
    WhoAmI: unit -> Async<string>
}

/// Who the call was served as, and from which address: `<user>|<ip>`. The
/// user is read from the scoped `AccessContext`; the scoped probe is
/// resolved too, so the invocation's scope is used on every call.
let private whoAmI (ctx: HttpContext) () = async {
    ctx.RequestServices.GetRequiredService<InvocationProbe>() |> ignore

    let user =
        match AccessContext.tryResolve ctx.RequestServices with
        | Some access -> access.UserId
        | None -> "no principal"

    let ip =
        match ctx.Connection.RemoteIpAddress with
        | null -> "no address"
        | address -> string address

    return $"{user}|{ip}"
}

let private openModule = "Open"
let private restrictedModule = "Restricted"
let private consentModule = "Consent"

let private modules = [
    ServerModule.create openModule
    |> ServerModule.withGuardedApi (fun ctx -> { OpenProbeApi.WhoAmI = whoAmI ctx })
    ServerModule.create restrictedModule
    |> ServerModule.withGuardedApi (fun ctx -> {
        RestrictedProbeApi.WhoAmI = whoAmI ctx
    })
    ServerModule.create consentModule
    |> ServerModule.withGuardedApi (fun ctx -> { ConsentProbeApi.WhoAmI = whoAmI ctx })
]

let private pathOf (moduleName: string) = $"/api/{moduleName}ProbeApi/WhoAmI"

let private silentLogger =
    { new ToolUp.Platform.ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// Reads the signed-in user from `UserHeader`; anonymous without it.
let private headerAuth: IAuthProvider =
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
        member _.IsCryptographicallyVerified = true
    }

/// Every signed-in caller is a member of the one team.
let private teamResolver =
    { new ISubjectResolver with
        member _.Resolve request = async {
            match request.User with
            | Some user when not (AuthenticatedUser.isAnonymous user) ->
                return Ok(TeamMember(user.UserId.Value, teamId))
            | _ -> return Ok(AnonymousSession "anonymous")
        }
    }

/// alice may open every module; bob is granted nothing on `Restricted`.
let private permissions =
    let granted = [ ModulePermission.Read ]

    { new IPermissionStore with
        member _.GetTeamPermissions _ = async { return Ok TeamPermissions.empty }
        member _.SetTeamPermissions(_, _) = async { return Ok() }
        member _.UpdateTeamPermissions(_, _) = async { return Ok() }

        member _.GetEffectivePermissions(user, _) = async {
            let restricted = if user = UserId "alice" then granted else []

            return
                Ok(
                    ModulePermissions.Restricted(
                        Map.ofList [ openModule, granted; restrictedModule, restricted; consentModule, granted ]
                    )
                )
        }

        member _.SetMemberPermissions(_, _, _, _) = async { return Ok() }
        member _.SetTeamDefaults(_, _) = async { return Ok() }
        member _.GetModuleExposure _ = async { return Ok Map.empty }
        member _.SetModuleExposure(_, _, _) = async { return Ok() }
    }

let private config = {
    ServerConfig.defaults with
        Surfaces = Surfaces.anonymousAndTeam
}

/// A deployment composed and wrapped the way `Server.compose` wraps it.
type private Deployment = {
    Host: IServerHost
    App: WebApplication
    Ledger: ProbeLedger
}

let private deploy (environment: string) : Deployment =
    let ledger = ProbeLedger()
    let notifications = InMemoryNotificationChannel(None) :> INotificationChannel

    let builder =
        WebApplication.CreateBuilder(WebApplicationOptions(EnvironmentName = environment))

    builder.Logging.ClearProviders() |> ignore
    let services = builder.Services
    services.AddGiraffe() |> ignore
    services.AddDistributedMemoryCache().AddMemoryCache() |> ignore
    services.AddSingleton<ToolUp.Platform.ILogger>(silentLogger) |> ignore
    services.AddSingleton<IAuthProvider>(headerAuth) |> ignore

    ComposeScopeResolver.registerScopeResolution
        services
        config
        None
        notifications
        silentLogger
        [
            for m in [ openModule; restrictedModule; consentModule ] ->
                $"/api/{m.ToLowerInvariant()}probeapi/", SurfaceRequirement.public_
        ]
        []
        []
        None

    // The last registration wins: every signed-in caller is a team member.
    services.AddSingleton<ISubjectResolver>(teamResolver) |> ignore
    services.AddSingleton<IPermissionStore>(permissions) |> ignore

    services.AddSingleton<GrantPolicyGuard.ModuleGrantPolicyRegistry>(
        GrantPolicyGuard.ModuleGrantPolicyRegistry.ofDeclarations [ consentModule, GrantPolicy.RequiresSubjectConsent ]
    )
    |> ignore

    services.AddSingleton<ProbeLedger>(ledger) |> ignore

    services.AddScoped<InvocationProbe>(fun sp -> sp.GetRequiredService<ProbeLedger>().Create())
    |> ignore

    let app = builder.Build()
    app.UseMiddleware<Middleware.ScopeResolutionMiddleware>(config) |> ignore
    app.UseMiddleware<SurfaceEnforcement.SurfaceEnforcementMiddleware>() |> ignore
    app.UseGiraffe(choose (modules |> List.collect _.Handlers))

    {
        Host = ServerHost.createWebHost app (fun () -> 0)
        App = app
        Ledger = ledger
    }

let private dispose (d: Deployment) =
    (d.App :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()

/// One call: which module, as whom, from which address.
type private Call = {
    Module: string
    User: string
    SourceIp: string
}

let private call moduleName user = {
    Module = moduleName
    User = user
    SourceIp = "198.51.100.7"
}

/// What came back: the status and the probe's answer, or the raw body.
type private Answer = { Status: int; Body: string }

/// The probe's answer as `(user, ip)`, from the wire's JSON string.
let private served (answer: Answer) =
    let text = Text.Json.JsonSerializer.Deserialize<string> answer.Body

    match text.Split '|' with
    | [| user; ip |] -> user, ip
    | _ -> failtestf "not a probe answer: %s" answer.Body

/// An adapter's public bridge attached to one deployment.
type private Sender = {
    Send: Call -> Task<Answer>
    Close: unit -> unit
}

/// An adapter, attached to a deployment and driven one call at a time.
type private Adapter = {
    Name: string
    /// Whether the adapter carries the caller's address from the event.
    CarriesSourceIp: bool
    Attach: Deployment -> Sender
}

/// A bridge that needs nothing beyond the deployment.
let private direct (send: Deployment -> Call -> Task<Answer>) (d: Deployment) = { Send = send d; Close = ignore }

// ── AWS Lambda ───────────────────────────────────────────────────────

let private lambdaHeaders (c: Call) =
    Dictionary<string, string>(
        dict [
            "content-type", "application/json"
            "host", "api.example.test"
            UserHeader, c.User
        ]
    )

let private lambdaV2 = {
    Name = "AWS Lambda HTTP API v2"
    CarriesSourceIp = true
    Attach =
        direct
        <| fun d c -> task {
            let req =
                APIGatewayHttpApiV2ProxyRequest(
                    RawPath = pathOf c.Module,
                    Headers = lambdaHeaders c,
                    Body = "[]",
                    RequestContext =
                        APIGatewayHttpApiV2ProxyRequest.ProxyRequestContext(
                            DomainName = "api.example.test",
                            Http =
                                APIGatewayHttpApiV2ProxyRequest.HttpDescription(
                                    Method = "POST",
                                    Path = pathOf c.Module,
                                    SourceIp = c.SourceIp
                                )
                        )
                )

            let! resp = AwsLambdaHost.bridgeV2 (d.Host, req)

            return {
                Status = resp.StatusCode
                Body = resp.Body
            }
        }
}

let private lambdaV1 = {
    Name = "AWS Lambda REST API v1"
    CarriesSourceIp = true
    Attach =
        direct
        <| fun d c -> task {
            let req =
                APIGatewayProxyRequest(
                    HttpMethod = "POST",
                    Path = pathOf c.Module,
                    Headers = lambdaHeaders c,
                    Body = "[]",
                    RequestContext =
                        APIGatewayProxyRequest.ProxyRequestContext(
                            Identity = APIGatewayProxyRequest.RequestIdentity(SourceIp = c.SourceIp)
                        )
                )

            let! resp = AwsLambdaHost.bridgeV1 (d.Host, req)

            return {
                Status = resp.StatusCode
                Body = resp.Body
            }
        }
}

let private lambdaAlb = {
    Name = "AWS Lambda ALB"
    CarriesSourceIp = false
    Attach =
        direct
        <| fun d c -> task {
            let req =
                ApplicationLoadBalancerRequest(
                    HttpMethod = "POST",
                    Path = pathOf c.Module,
                    Headers = lambdaHeaders c,
                    Body = "[]"
                )

            let! resp = AwsLambdaHost.bridgeAlb (d.Host, req)

            return {
                Status = resp.StatusCode
                Body = resp.Body
            }
        }
}

// ── Azure Functions ──────────────────────────────────────────────────

/// The invocation context the worker hands a trigger; the bridge reads none
/// of it.
type internal ProbeFunctionContext() =
    inherit FunctionContext()
    override _.InvocationId = "probe-invocation"
    override _.FunctionId = "probe-function"
    override _.TraceContext = null
    override _.BindingContext = null
    override _.RetryContext = null
    override val InstanceServices: IServiceProvider = null with get, set
    override _.FunctionDefinition = null
    override val Items: IDictionary<obj, obj> = Dictionary<obj, obj>() with get, set
    override _.Features = null

type internal ProbeCookies() =
    inherit HttpCookies()
    override _.Append(_: string, _: string) = ()
    override _.Append(_: IHttpCookie) = ()
    override _.CreateNew() = null

type internal ProbeResponseData(context: FunctionContext) =
    inherit HttpResponseData(context)
    override val StatusCode = HttpStatusCode.OK with get, set
    override val Headers = HttpHeadersCollection() with get, set
    override val Body: Stream = new MemoryStream() with get, set
    override _.Cookies = ProbeCookies()

type private ProbeRequestData(context: FunctionContext, c: Call) =
    inherit HttpRequestData(context)
    let headers = HttpHeadersCollection()

    do
        headers.Add("Content-Type", "application/json")
        headers.Add(UserHeader, c.User)

    override _.Body = new MemoryStream(Encoding.UTF8.GetBytes "[]") :> Stream
    override _.Headers = headers
    override _.Cookies = [||] :> IReadOnlyCollection<IHttpCookie>
    override _.Url = Uri($"https://probe.azurewebsites.test{pathOf c.Module}")
    override _.Identities = Seq.empty<ClaimsIdentity>
    override _.Method = "POST"

    override this.CreateResponse() =
        ProbeResponseData(this.FunctionContext) :> HttpResponseData

let private azure = {
    Name = "Azure Functions"
    CarriesSourceIp = false
    Attach =
        direct
        <| fun d c -> task {
            let req = ProbeRequestData(ProbeFunctionContext(), c)
            let! resp = AzureFunctionHost.bridge (d.Host, req)
            resp.Body.Position <- 0L
            use reader = new StreamReader(resp.Body)
            let! body = reader.ReadToEndAsync()

            return {
                Status = int resp.StatusCode
                Body = body
            }
        }
}

// ── Google Cloud Functions ───────────────────────────────────────────

/// The consumer's function target, as the adapter's README writes it.
type ProbeFunction(host: IServerHost) =
    inherit ServerHostFunction(host)

/// The Functions Framework hosting `ProbeFunction`, on a test server. With
/// `withAccessor` the framework's own container registers the context
/// accessor, as a consumer's `FunctionsStartup` may.
let internal functionsFramework (host: IServerHost) (withAccessor: bool) =
    Host
        .CreateDefaultBuilder()
        .ConfigureLogging(fun logging -> logging.ClearProviders() |> ignore)
        .ConfigureWebHost(fun web ->
            web
                .UseTestServer()
                .ConfigureServices(fun (_: WebHostBuilderContext) (services: IServiceCollection) ->
                    services.AddSingleton<IServerHost>(host) |> ignore

                    if withAccessor then
                        services.AddHttpContextAccessor() |> ignore

                    services.AddFunctionTarget(typeof<ProbeFunction>) |> ignore)
                .Configure(fun (context: WebHostBuilderContext) (app: IApplicationBuilder) ->
                    app.UseFunctionsFramework(context) |> ignore)
            |> ignore)
        .Build()

let private sendThroughFramework (framework: IHost) (c: Call) = task {
    use client = framework.GetTestClient()
    use request = new HttpRequestMessage(HttpMethod.Post, pathOf c.Module)
    request.Content <- new StringContent("[]", Encoding.UTF8, "application/json")
    request.Headers.Add(UserHeader, c.User)
    use! resp = client.SendAsync request
    let! body = resp.Content.ReadAsStringAsync()

    return {
        Status = int resp.StatusCode
        Body = body
    }
}

let private google withAccessor = {
    Name =
        if withAccessor then
            "Google Cloud Functions (framework registers the context accessor)"
        else
            "Google Cloud Functions"
    CarriesSourceIp = false
    Attach =
        fun d ->
            let framework = functionsFramework d.Host withAccessor
            framework.StartAsync().GetAwaiter().GetResult()

            {
                Send = sendThroughFramework framework
                Close = fun () -> framework.Dispose()
            }
}

let private adapters = [ lambdaV2; lambdaV1; lambdaAlb; azure; google false; google true ]

// ── the cases ────────────────────────────────────────────────────────

let private environments = [ "Production"; "Development" ]

/// Run `body` against a fresh deployment in `environment`.
let private withDeployment (environment: string) (body: Deployment -> Task<unit>) = task {
    let d = deploy environment

    try
        do! body d
    finally
        dispose d
}

/// Run `body` with `adapter` attached to a fresh deployment in `environment`.
let private through
    (adapter: Adapter)
    (environment: string)
    (body: Deployment -> (Call -> Task<Answer>) -> Task<unit>)
    =
    withDeployment environment (fun d -> task {
        let sender = adapter.Attach d

        try
            do! body d sender.Send
        finally
            sender.Close()
    })

let private expectServedAs (label: string) (expectedUser: string) (answer: Answer) =
    Expect.equal answer.Status 200 $"{label}: served (body: {answer.Body})"
    Expect.equal (fst (served answer)) expectedUser $"{label}: served as its own caller"

let private expectRefused (label: string) (moduleName: string) (answer: Answer) =
    Expect.equal answer.Status 403 $"{label}: refused with 403 (body: {answer.Body})"
    Expect.stringContains answer.Body $"Access denied to module '{moduleName}'" $"{label}: the module gate's refusal"

let private casesFor (adapter: Adapter) (environment: string) =
    let label = $"{adapter.Name}, {environment}"

    testList environment [

        testCaseAsync "two callers one after the other are each served as themselves"
        <| async {
            do!
                through adapter environment (fun d send -> task {
                    let! first = send (call openModule "alice")
                    let! second = send (call openModule "bob")
                    expectServedAs $"{label}, first" "alice" first
                    expectServedAs $"{label}, second" "bob" second
                })
                |> Async.AwaitTask
        }

        testCaseAsync "callers at the same time are each served as themselves"
        <| async {
            do!
                through adapter environment (fun d send -> task {
                    let users = [ for i in 1..8 -> if i % 2 = 0 then "alice" else "bob" ]
                    let! answers = users |> List.map (fun u -> send (call openModule u)) |> Task.WhenAll

                    for user, answer in List.zip users (List.ofArray answers) do
                        expectServedAs $"{label}, concurrent" user answer
                })
                |> Async.AwaitTask
        }

        testCaseAsync "a member with the module's permission is served; one without it is refused 403"
        <| async {
            do!
                through adapter environment (fun d send -> task {
                    let! alice = send (call restrictedModule "alice")
                    let! bob = send (call restrictedModule "bob")
                    expectServedAs $"{label}, permitted member" "alice" alice
                    expectRefused $"{label}, member without the permission" restrictedModule bob
                })
                |> Async.AwaitTask
        }

        testCaseAsync "a module whose grant policy finds no live grant refuses its caller 403"
        <| async {
            do!
                through adapter environment (fun d send -> task {
                    let! alice = send (call consentModule "alice")
                    expectRefused $"{label}, no live grant" consentModule alice
                })
                |> Async.AwaitTask
        }

        testCaseAsync "no scoped service outlives its invocation"
        <| async {
            do!
                through adapter environment (fun d send -> task {
                    let! first = send (call openModule "alice")
                    let! second = send (call openModule "bob")
                    expectServedAs $"{label}, first" "alice" first
                    expectServedAs $"{label}, second" "bob" second
                    let created = d.Ledger.Created
                    Expect.hasLength created 2 $"{label}: one scoped instance per invocation"

                    Expect.isTrue
                        (created |> List.forall _.Disposed)
                        $"{label}: each invocation's scoped instance is disposed when the invocation ends"
                })
                |> Async.AwaitTask
        }

        if adapter.CarriesSourceIp then
            testCaseAsync "the caller's address is the event's source address"
            <| async {
                do!
                    through adapter environment (fun d send -> task {
                        let! answer = send (call openModule "alice")
                        Expect.equal answer.Status 200 $"{label}: served (body: {answer.Body})"
                        Expect.equal (snd (served answer)) "198.51.100.7" $"{label}: Connection.RemoteIpAddress"
                    })
                    |> Async.AwaitTask
            }
    ]

// ── the seam itself: a consumer's own context through `Invoke` ──────────

/// A consumer's own context, as a host that calls `Invoke` directly builds it.
let private ownContext (c: Call) (services: IServiceProvider) =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services
    ctx.Request.Method <- "POST"
    ctx.Request.Path <- PathString(pathOf c.Module)
    ctx.Request.ContentType <- "application/json"
    ctx.Request.Headers[UserHeader] <- Microsoft.Extensions.Primitives.StringValues c.User
    ctx.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes "[]")
    ctx.Response.Body <- new MemoryStream()
    ctx

let private bodyOf (ctx: HttpContext) =
    Encoding.UTF8.GetString((ctx.Response.Body :?> MemoryStream).ToArray())

let private seamCases environment =
    testList environment [

        testCaseAsync "Invoke serves a consumer's own context and gives back what it replaced"
        <| async {
            do!
                withDeployment environment (fun d -> task {
                    let accessor = d.App.Services.GetRequiredService<IHttpContextAccessor>()

                    for supplied in
                        [
                            null
                            d.App.Services
                            ServiceCollection().BuildServiceProvider() :> IServiceProvider
                        ] do
                        let ctx = ownContext (call openModule "alice") supplied
                        do! d.Host.Invoke ctx

                        expectServedAs $"own context, {environment}" "alice" {
                            Status = ctx.Response.StatusCode
                            Body = bodyOf ctx
                        }

                        Expect.isTrue
                            (Object.ReferenceEquals(ctx.RequestServices, supplied))
                            "RequestServices is the caller's again after Invoke"

                        Expect.isNull accessor.HttpContext "the context accessor is the caller's again after Invoke"
                })
                |> Async.AwaitTask
        }

        testCaseAsync "a call made from inside another request leaves that request's context alone"
        <| async {
            do!
                withDeployment environment (fun d -> task {
                    let accessor = d.App.Services.GetRequiredService<IHttpContextAccessor>()
                    let outer = DefaultHttpContext()
                    accessor.HttpContext <- outer

                    try
                        let ctx = ownContext (call openModule "alice") null
                        do! d.Host.Invoke ctx

                        expectServedAs $"inner call, {environment}" "alice" {
                            Status = ctx.Response.StatusCode
                            Body = bodyOf ctx
                        }

                        Expect.isTrue
                            (Object.ReferenceEquals(accessor.HttpContext, outer))
                            "the outer request still reads its own context"
                    finally
                        accessor.HttpContext <- null
                })
                |> Async.AwaitTask
        }

        testCaseAsync "Google's bridge gives the framework's RequestServices back"
        <| async {
            do!
                withDeployment environment (fun d -> task {
                    let framework = ServiceCollection().BuildServiceProvider() :> IServiceProvider
                    let ctx = ownContext (call openModule "bob") framework
                    do! GoogleCloudFunctionHost.bridge (d.Host, ctx)

                    expectServedAs $"Google bridge, {environment}" "bob" {
                        Status = ctx.Response.StatusCode
                        Body = bodyOf ctx
                    }

                    Expect.isTrue
                        (Object.ReferenceEquals(ctx.RequestServices, framework))
                        "the framework's RequestServices is restored"
                })
                |> Async.AwaitTask
        }
    ]

[<Tests>]
let tests =
    testList "a serverless invocation has a request scope" [
        for adapter in adapters do
            yield testList adapter.Name [ for environment in environments -> casesFor adapter environment ]
        yield testList "IServerHost.Invoke" [ for environment in environments -> seamCases environment ]
    ]