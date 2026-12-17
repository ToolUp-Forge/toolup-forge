# ToolUp.Hosts.AzureFunctions

Azure Functions Worker host adapter for `ToolUp.Platform`. Bridges Azure Functions HTTP triggers through `IServerHost.Invoke` so a compose-built ToolUp deployment runs on Azure Functions Consumption / Premium plans without changes to its handler code.

## Status

Phase 16 reference adapter. Demonstrates the `IServerHost` seam end-to-end against Azure Functions Worker. AWS Lambda and Google Cloud Functions adapters follow the same pattern.

## Install

```xml
<PackageReference Include="ToolUp.Hosts.AzureFunctions" />
<PackageReference Include="Microsoft.Azure.Functions.Worker.Sdk" />
```

The consumer's `.fsproj` should target `net10.0` and use the Functions Worker SDK so the project produces a Functions deployment artefact (`host.json`, `local.settings.json`, etc.).

## Usage

### 1. Compose the SDK against the serverless shape

```fsharp skip=fragment
open ToolUp.Platform
open ToolUp.Platform.Compose

let config = {
    ServerConfig.defaults with
        Surfaces = Surfaces.anonymous
        ServerlessHost = ServerlessHost
        JobScheduler = NoJobScheduler
        Webhooks = FeatureMode.Disabled
        Notifications = NoNotificationsExplicit
        AuditLog = FeatureMode.Disabled
        UsageMetering = FeatureMode.Disabled
        Observability = {
            ServerConfig.defaults.Observability with
                HealthStateTracking = false
        }
}

// The Functions worker drives `Invoke` per request; do NOT call
// `ServerApp.run` (which would call `RunBlocking`).
let plan = Server.CompositionPlan.ofConfig config
let serverHost: IServerHost = Server.compose { plan with Handlers = myHandlers }
```

`ServerApp` ships no compose-only entry point: `ServerApp.run` composes and then calls `RunBlocking()`, and the `CompositionPlan` it builds on the way is not returned. The one call that returns an `IServerHost` without running it is `ToolUp.Platform.Compose.Server.compose`, which takes one `CompositionPlan` record. `Server.CompositionPlan.ofConfig` gives a plan that composes the configuration and nothing else; set `Handlers` to the deployment's Giraffe handlers, and any other registration field the deployment needs, on that record. A plan composed this way gets nothing `ServerApp.run` adds around `compose`, such as the composition-inspector route.

### 2. Register `IServerHost` in the Functions Worker host

```fsharp skip=fragment
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting

let host =
    Host
        .CreateDefaultBuilder()
        .ConfigureFunctionsWorkerDefaults()
        .ConfigureServices(fun services ->
            services.AddSingleton<IServerHost>(serverHost) |> ignore)
        .Build()

// Start the SDK host once at cold-start so any IHostedService that's
// still registered (the SDK gates everything off under
// ServerlessHost = ServerlessHost, but ASP.NET Core's internal services
// — logger factory, config root, options — still need StartAsync to run).
serverHost.Host.StartAsync(System.Threading.CancellationToken.None).Wait()

host.Run()
```

### 3. Write one catchall HTTP-trigger function

```fsharp
open Microsoft.Azure.Functions.Worker
open Microsoft.Azure.Functions.Worker.Http
open ToolUp.Hosts.AzureFunctions
open ToolUp.Platform

type CatchallFunction(host: IServerHost) =
    [<Function("Catchall")>]
    member _.Run
        ([<HttpTrigger(AuthorizationLevel.Anonymous,
                       "get", "post", "put", "delete", "patch", "options",
                       Route = "{*path}")>]
         req: HttpRequestData)
        =
        AzureFunctionHost.bridge (host, req)
```

The `{*path}` catchall forwards every request URL through `IServerHost.Invoke`. The compose-registered Giraffe router, scope resolver, auth enforcement, and module handlers all run unmodified.

## Translation contract

`AzureFunctionHost.bridge` is responsible for:

| Direction | What gets translated |
|---|---|
| `HttpRequestData` → `HttpContext` (request side) | Method, Scheme, Host, Path, QueryString, PathBase, Headers (multi-value), Body stream |
| `HttpContext` (response side) → `HttpResponseData` | StatusCode, Headers (multi-value), Body stream |

Cookies round-trip through the standard `Cookie` and `Set-Cookie` headers. The Functions runtime serialises the populated `HttpResponseData` back to the cloud invocation response.

Each call runs in a request scope of its own: `IServerHost.Invoke` gives the context a fresh scope of the app's container as `RequestServices`, and points the app's `IHttpContextAccessor` at it, as a Kestrel request does. The caller's principal, its module permissions and grants, and every other scoped service are resolved for that call only, and disposed when it ends. The bridge does not set `RequestServices` itself.

`HttpRequestData` carries no caller address, so `Connection.RemoteIpAddress` is unset: the caller's address arrives in the `X-Forwarded-For` header the platform's front end sets, which the pipeline applies when `TrustForwardedHeaders` is on (the default) with no `TrustedProxyCidrs`.

## Limitations

- **No streaming responses.** The bridge buffers the full response body in a `MemoryStream` before flushing to `HttpResponseData`. SSE endpoints (`/api/notifications`, AI streaming) won't work — pair `ServerlessHost = ServerlessHost` with `Notifications = NoNotificationsExplicit` and gate AI-streaming routes off.
- **No WebSocket support.** Functions HTTP triggers don't expose the WebSocket upgrade handshake.
- **No long-running connections.** Azure Functions enforces a per-invocation timeout (10 min default on Premium, 5 min on Consumption). Long-running compute should pair with a sibling worker silo.
- **Single-instance cache locality.** If the SDK is configured with an in-memory store (`InMemoryEventStore`, `InMemoryRateLimitStore`), each Functions instance has its own cache. Distributed deployments need cloud-backed substrate (`Azure.Storage.Blobs` for `IBlobStorage`, Redis or Azure Table Storage for rate-limit state, etc.).

## Six-rule portability audit

This package is an adapter, not a substrate interface. It does not implement any of the six portability rules directly — it consumes `IServerHost`, which is itself purely an in-process composition seam and exempt from cross-shard portability (the SDK runs in one Functions instance per invocation; there's no horizontal-scale guarantee to honour).

## License

Apache-2.0. See `LICENSE` at the repo root.
