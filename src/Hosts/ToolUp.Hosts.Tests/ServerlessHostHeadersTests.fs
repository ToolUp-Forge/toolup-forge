// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Hosts.Tests.ServerlessHostHeadersTests

// ─── A serverless response carries what the pipeline registers for response time ──
//
// Each adapter is driven through its PUBLIC bridge against one pipeline built
// from the SDK's own response-time middleware: the security-headers floor
// (`SecurityHeadersMiddleware`, with HTTPS required, so HSTS is in the set),
// the CSP stamp (`CspMiddleware`), the request id (`RequestIdMiddleware`) and
// the framework's session middleware. Each of them stamps its header in an
// `OnStarting` callback. The routes defer work to `OnCompleted`, register a
// value with `RegisterForDispose`, override two headers themselves, and
// register a callback that throws.
//
// A second pipeline registers no callback at all; what each adapter returns
// for it is pinned byte for byte.

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Security.Claims
open System.Text
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Azure.Functions.Worker.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Amazon.Lambda.APIGatewayEvents
open Amazon.Lambda.ApplicationLoadBalancerEvents
open ToolUp.Hosts.AwsLambda
open ToolUp.Hosts.AzureFunctions
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Hosts.Tests.ServerlessRequestScopeTests

// ── what the pipeline does at response time ──────────────────────────

/// The CSP the deployment declares.
[<Literal>]
let private Csp = "default-src 'self'"

/// The request id the caller sends.
[<Literal>]
let private CallerRequestId = "caller-request-0001"

let private config = {
    ServerConfig.defaults with
        SecurityPosture = {
            ServerConfig.defaults.SecurityPosture with
                RequireHttps = true
        }
}

/// The header set the floor stamps for `config`.
let private floorHeaders =
    SecurityHeaders.effective config.SecurityPosture.RequireHttps config.SecurityPosture.SecurityHeaders

/// What ran after the response was written, and what it saw.
type private Ledger() =
    let completed = ConcurrentQueue<string>()
    let disposed = ConcurrentQueue<string>()
    member _.Complete(name: string) = completed.Enqueue name
    member _.Dispose(name: string) = disposed.Enqueue name
    member _.Completed = List.ofSeq completed
    member _.Disposed = List.ofSeq disposed

type private Disposal(ledger: Ledger, name: string) =
    interface IDisposable with
        member _.Dispose() = ledger.Dispose name

/// Every log line the app wrote, as `level: message`.
type private LogCapture() =
    let lines = ConcurrentQueue<Microsoft.Extensions.Logging.LogLevel * string>()
    member _.Lines = List.ofSeq lines

    interface ILoggerProvider with
        member _.CreateLogger _ =
            { new Microsoft.Extensions.Logging.ILogger with
                member _.BeginScope _ = null
                member _.IsEnabled _ = true

                member _.Log(level, _, state, ex, formatter) =
                    let text = formatter.Invoke(state, ex)

                    let text = if isNull ex then text else $"{text} | {ex.Message}"

                    lines.Enqueue(level, text)
            }

        member _.Dispose() = ()

/// A route that records its completion with what the response looked like
/// when the completion ran: whether the stamped headers were on it.
let private deferred (ledger: Ledger) : HttpHandler =
    fun next ctx ->
        ctx.Response.OnCompleted(fun () ->
            let stamped = ctx.Response.Headers.ContainsKey "X-Content-Type-Options"
            ledger.Complete $"deferred stamped={stamped}"
            Task.CompletedTask)

        text "deferred" next ctx

let private routes (ledger: Ledger) : HttpHandler =
    choose [
        route "/plain" >=> text "plain"
        route "/override"
        >=> setHttpHeader "X-Frame-Options" "SAMEORIGIN"
        >=> setHttpHeader "Content-Security-Policy" "default-src 'none'"
        >=> text "override"
        route "/session"
        >=> fun next ctx ->
            ctx.Session.SetString("probe", "written")
            text "session" next ctx
        route "/deferred" >=> deferred ledger
        route "/dispose"
        >=> fun next ctx ->
            ctx.Response.RegisterForDispose(new Disposal(ledger, "dispose"))
            text "dispose" next ctx
        route "/starting-throws"
        >=> fun next ctx ->
            ctx.Response.OnStarting(fun () -> raise (InvalidOperationException "a stamp that throws"))

            ctx.Response.OnCompleted(fun () ->
                ledger.Complete "after a throwing stamp"
                Task.CompletedTask)

            text "never sent" next ctx
        route "/completed-throws"
        >=> fun next ctx ->
            ctx.Response.OnCompleted(fun () ->
                ledger.Complete "registered first"
                Task.CompletedTask)

            ctx.Response.OnCompleted(fun () -> raise (InvalidOperationException "deferred work that throws"))
            text "completed-throws" next ctx
    ]

type private HeadersDeployment = {
    Host: IServerHost
    App: WebApplication
    Ledger: Ledger
    Logs: LogCapture
}

/// `stamping`: the response-time middleware above; otherwise a pipeline that
/// registers no callback.
let private deploy (stamping: bool) : HeadersDeployment =
    let ledger = Ledger()
    let logs = new LogCapture()

    let builder =
        WebApplication.CreateBuilder(WebApplicationOptions(EnvironmentName = "Production"))

    builder.Logging.ClearProviders() |> ignore
    builder.Logging.AddProvider logs |> ignore
    let services = builder.Services
    services.AddGiraffe() |> ignore

    if stamping then
        services.AddDistributedMemoryCache().AddSession() |> ignore

        services.AddSingleton<SecurityHardening.ResolvedCspPolicy>(
            {
                SecurityHardening.ResolvedCspPolicy.empty with
                    Header = Csp
            }
        )
        |> ignore

    let app = builder.Build()

    if stamping then
        app.UseMiddleware<SecurityHeadersMiddleware>(config) |> ignore
        app.UseMiddleware<CspMiddleware>() |> ignore
        app.UseMiddleware<Middleware.RequestIdMiddleware>() |> ignore
        app.UseSession() |> ignore
        app.UseGiraffe(routes ledger)
    else
        app.UseGiraffe(route "/bare" >=> text "bare")

    {
        Host = ServerHost.createWebHost app (fun () -> 0)
        App = app
        Ledger = ledger
        Logs = logs
    }

// ── the adapters ─────────────────────────────────────────────────────

/// What an adapter returned: header names lower-cased, `Set-Cookie` among
/// them wherever the adapter carries it.
type private Reply = {
    Status: int
    Headers: Map<string, string list>
    Body: string
}

let private headerMap (pairs: (string * string) seq) =
    pairs
    |> Seq.groupBy (fun (name, _) -> name.ToLowerInvariant())
    |> Seq.map (fun (name, values) -> name, values |> Seq.map snd |> List.ofSeq)
    |> Map.ofSeq

type private Bridge = {
    Name: string
    /// Whether the adapter builds its own context (and so its own response).
    BuildsContext: bool
    Attach: IServerHost -> (string -> Task<Reply>) * (unit -> unit)
}

let private requestHeaders () =
    Dictionary<string, string>(dict [ "host", "api.example.test"; "X-Request-Id", CallerRequestId ])

let private multiValue (headers: IDictionary<string, IList<string>>) =
    if isNull headers then
        Seq.empty
    else
        seq {
            for KeyValue(name, values) in headers do
                for v in values -> name, v
        }

let private lambdaV2 = {
    Name = "AWS Lambda HTTP API v2"
    BuildsContext = true
    Attach =
        fun host ->
            (fun path -> task {
                let req =
                    APIGatewayHttpApiV2ProxyRequest(
                        RawPath = path,
                        Headers = requestHeaders (),
                        RequestContext =
                            APIGatewayHttpApiV2ProxyRequest.ProxyRequestContext(
                                DomainName = "api.example.test",
                                Http = APIGatewayHttpApiV2ProxyRequest.HttpDescription(Method = "GET", Path = path)
                            )
                    )

                let! resp = AwsLambdaHost.bridgeV2 (host, req)

                let headers = [
                    for KeyValue(name, value) in resp.Headers -> name, value
                    for cookie in resp.Cookies -> "Set-Cookie", cookie
                ]

                return {
                    Status = resp.StatusCode
                    Headers = headerMap headers
                    Body = resp.Body
                }
            }),
            ignore
}

let private lambdaV1 = {
    Name = "AWS Lambda REST API v1"
    BuildsContext = true
    Attach =
        fun host ->
            (fun path -> task {
                let req =
                    APIGatewayProxyRequest(HttpMethod = "GET", Path = path, Headers = requestHeaders ())

                let! resp = AwsLambdaHost.bridgeV1 (host, req)

                return {
                    Status = resp.StatusCode
                    Headers = headerMap (multiValue resp.MultiValueHeaders)
                    Body = resp.Body
                }
            }),
            ignore
}

let private lambdaAlb = {
    Name = "AWS Lambda ALB"
    BuildsContext = true
    Attach =
        fun host ->
            (fun path -> task {
                let req =
                    ApplicationLoadBalancerRequest(HttpMethod = "GET", Path = path, Headers = requestHeaders ())

                let! resp = AwsLambdaHost.bridgeAlb (host, req)

                return {
                    Status = resp.StatusCode
                    Headers = headerMap (multiValue resp.MultiValueHeaders)
                    Body = resp.Body
                }
            }),
            ignore
}

type private GetRequestData(context, path: string) =
    inherit HttpRequestData(context)
    let headers = HttpHeadersCollection()
    do headers.Add("X-Request-Id", CallerRequestId)
    override _.Body = Stream.Null
    override _.Headers = headers
    override _.Cookies = [||] :> IReadOnlyCollection<IHttpCookie>
    override _.Url = Uri($"https://probe.azurewebsites.test{path}")
    override _.Identities = Seq.empty<ClaimsIdentity>
    override _.Method = "GET"

    override this.CreateResponse() =
        ProbeResponseData(this.FunctionContext) :> HttpResponseData

let private azure = {
    Name = "Azure Functions"
    BuildsContext = true
    Attach =
        fun host ->
            (fun path -> task {
                let req = GetRequestData(ProbeFunctionContext(), path)
                let! resp = AzureFunctionHost.bridge (host, req)
                resp.Body.Position <- 0L
                use reader = new StreamReader(resp.Body)
                let! body = reader.ReadToEndAsync()

                let headers = [
                    for pair in resp.Headers do
                        for v in pair.Value -> pair.Key, v
                ]

                return {
                    Status = int resp.StatusCode
                    Headers = headerMap headers
                    Body = body
                }
            }),
            ignore
}

let private google = {
    Name = "Google Cloud Functions"
    BuildsContext = false
    Attach =
        fun host ->
            let framework = functionsFramework host false
            framework.StartAsync().GetAwaiter().GetResult()

            (fun path -> task {
                use client = framework.GetTestClient()
                use request = new HttpRequestMessage(HttpMethod.Get, path)
                request.Headers.Add("X-Request-Id", CallerRequestId)
                use! (resp: HttpResponseMessage) = client.SendAsync request
                let! body = resp.Content.ReadAsStringAsync()

                let headers = [
                    for pair in resp.Headers do
                        for v in pair.Value -> pair.Key, v
                    for pair in resp.Content.Headers do
                        for v in pair.Value -> pair.Key, v
                ]

                return {
                    Status = int resp.StatusCode
                    Headers = headerMap headers
                    Body = body
                }
            }),
            (fun () -> framework.Dispose())
}

let private bridges = [ lambdaV2; lambdaV1; lambdaAlb; azure; google ]

// ── the cases ────────────────────────────────────────────────────────

let private through
    (bridge: Bridge)
    (stamping: bool)
    (body: HeadersDeployment -> (string -> Task<Reply>) -> Task<unit>)
    =
    task {
        let d = deploy stamping
        let send, close = bridge.Attach d.Host

        try
            do! body d send
        finally
            close ()
            (d.App :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()
    }
    |> Async.AwaitTask

let private header (reply: Reply) (name: string) =
    reply.Headers |> Map.tryFind (name.ToLowerInvariant())

let private expectHeader (label: string) (reply: Reply) (name: string) (expected: string) =
    Expect.equal (header reply name) (Some [ expected ]) $"{label}: {name}"

let private casesFor (bridge: Bridge) =
    let label = bridge.Name

    testList bridge.Name [

        testCaseAsync "the configured security headers and the CSP arrive"
        <| through bridge true (fun _ send -> task {
            let! reply = send "/plain"
            Expect.equal reply.Status 200 $"{label}: served"
            Expect.equal reply.Body "plain" $"{label}: the body"

            for KeyValue(name, value) in floorHeaders do
                expectHeader label reply name value

            Expect.isTrue (floorHeaders.ContainsKey "Strict-Transport-Security") "the configured set includes HSTS"
            expectHeader label reply "Content-Security-Policy" Csp
        })

        testCaseAsync "a header the handler set itself wins over the stamp"
        <| through bridge true (fun _ send -> task {
            let! reply = send "/override"
            expectHeader label reply "X-Frame-Options" "SAMEORIGIN"
            expectHeader label reply "Content-Security-Policy" "default-src 'none'"
            expectHeader label reply "X-Content-Type-Options" "nosniff"
        })

        testCaseAsync "the request id and correlation id headers arrive"
        <| through bridge true (fun _ send -> task {
            let! reply = send "/plain"
            expectHeader label reply "X-Request-Id" CallerRequestId
            expectHeader label reply "x-correlation-id" CallerRequestId
        })

        testCaseAsync "a session written during the request sets its cookie"
        <| through bridge true (fun _ send -> task {
            let! reply = send "/session"
            Expect.equal reply.Status 200 $"{label}: served"

            let cookies = header reply "Set-Cookie" |> Option.defaultValue []

            Expect.exists
                cookies
                (fun c -> c.StartsWith(".AspNetCore.Session=", StringComparison.Ordinal))
                $"{label}: the session cookie is set (Set-Cookie: %A{cookies})"
        })

        testCaseAsync "work deferred to OnCompleted runs once, after the response was stamped"
        <| through bridge true (fun d send -> task {
            let! reply = send "/deferred"
            Expect.equal reply.Body "deferred" $"{label}: the body"
            Expect.equal d.Ledger.Completed [ "deferred stamped=True" ] $"{label}: ran once, on the stamped response"
            let! _ = send "/plain"
            Expect.equal d.Ledger.Completed [ "deferred stamped=True" ] $"{label}: never again"
        })

        testCaseAsync "a value registered with RegisterForDispose is disposed"
        <| through bridge true (fun d send -> task {
            let! _ = send "/dispose"
            Expect.equal d.Ledger.Disposed [ "dispose" ] $"{label}: disposed once"
        })

        if bridge.BuildsContext then
            testCaseAsync "a stamp that throws answers 500, logs it, and the deferred work still runs"
            <| through bridge true (fun d send -> task {
                let! reply = send "/starting-throws"
                Expect.equal reply.Status 500 $"{label}: the response is an error"
                Expect.equal reply.Body "" $"{label}: nothing of the failed response is sent"
                Expect.equal d.Ledger.Completed [ "after a throwing stamp" ] $"{label}: the deferred work ran"

                Expect.exists
                    d.Logs.Lines
                    (fun (level, line) ->
                        level = Microsoft.Extensions.Logging.LogLevel.Error
                        && line.Contains "a stamp that throws")
                    $"{label}: the failure is logged"
            })

            testCaseAsync "deferred work that throws is logged and the rest still runs"
            <| through bridge true (fun d send -> task {
                let! reply = send "/completed-throws"
                Expect.equal reply.Status 200 $"{label}: the response is unaffected"
                Expect.equal reply.Body "completed-throws" $"{label}: the body"
                Expect.equal d.Ledger.Completed [ "registered first" ] $"{label}: the other deferred work ran"

                Expect.exists
                    d.Logs.Lines
                    (fun (level, line) ->
                        level = Microsoft.Extensions.Logging.LogLevel.Error
                        && line.Contains "deferred work that throws")
                    $"{label}: the failure is logged"
            })

            testCaseAsync "a response that registered no callback is unchanged"
            <| through bridge false (fun _ send -> task {
                let! reply = send "/bare"

                Expect.equal
                    reply
                    {
                        Status = 200
                        Headers =
                            Map.ofList [ "content-length", [ "4" ]; "content-type", [ "text/plain; charset=utf-8" ] ]
                        Body = "bare"
                    }
                    $"{label}: the response as the adapter returned it before"
            })
    ]

let tests =
    testList "ServerlessHostHeaders" [ for bridge in bridges -> casesFor bridge ]