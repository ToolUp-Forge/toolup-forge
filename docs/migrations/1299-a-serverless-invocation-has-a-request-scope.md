# A serverless invocation has a request scope

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## Upgrade if you run on a serverless host

If you serve a deployment through `ToolUp.Hosts.AwsLambda`, `ToolUp.Hosts.AzureFunctions` or
`ToolUp.Hosts.GoogleCloudFunctions`, upgrade to this version. Before it, those hosts did not enforce module
permissions or module grant policies (`ServerModule.withGuardedApi`, `ServerModule.withGrantPolicy`): any caller
the route's surface admitted reached every guarded module API. A handler that read the caller's
`AccessContext` could not rely on it either. Surface enforcement (`SurfaceRequirement`) did apply. Kestrel
hosting (`ServerApp.run`) was not affected in this way.

## What changes

- **`IServerHost.Invoke` runs each call in a request scope of its own.** `RequestServices` is a fresh scope of
  the app's container for the call, and the app's `IHttpContextAccessor` reads the call's context, as under
  Kestrel. A scoped service, the caller's `AccessContext` among them, is resolved for that call only and
  disposed when the call ends. When `Invoke`'s task completes, `RequestServices` holds what the caller had
  before, and the response the pipeline wrote is on the context. A call made from inside another request
  leaves that request's context and accessor alone. In a Development
  environment, where the container validates scopes, the serverless hosts now serve requests rather than
  failing to resolve a scoped service from the root provider.
- **The module gate refuses a request with no access context.** A guarded module API answers such a request
  with the gate's own 403 refusal (`Access denied to module '<name>'`), as it answers a caller the module is
  not open to. On Kestrel this reaches only a request whose auth provider faulted before the principal was
  stamped, on a route that admits anonymous callers. `GetAccessibleModules`' `ServedApis` names no module API
  for such a request, following the gate.
- **The adapters no longer set `RequestServices`.** `AwsLambdaHost.toHttpContextV2` / `V1` / `Alb` and
  `AzureFunctionHost.toHttpContext` return a context with `RequestServices` unset; the host argument is not
  read. `GoogleCloudFunctionHost.bridge` is `host.Invoke ctx`, and the framework's `RequestServices` is
  restored when it returns.
- **The caller's address on Lambda.** The HTTP API v2 and REST API v1 bridges set
  `Connection.RemoteIpAddress` from the event's source address, so a `ByIp` rate limit partitions by caller.
  An ALB event, an Azure Functions request and the Google framework's context carry no such field: there the
  caller's address is the last `X-Forwarded-For` entry, which the pipeline applies when
  `SecurityPosture.TrustForwardedHeaders` is on (the default) with no `TrustedProxyCidrs`. A deployment on
  those hosts that scopes forwarded-header trust to proxy CIDRs has no peer address to match, so its `ByIp`
  limits see one partition: key such limits `ByUserId`, or leave the trust unscoped on those hosts.

## What breaks, and the edit

**A host of your own that calls `Invoke`.** Build the context and call `Invoke`; do not set
`RequestServices` for the SDK's sake. Whatever you set is not what the pipeline sees during the call, and it is
yours again afterwards. If you placed instances in a scope of your own and expected the pipeline to resolve
them, register them in the app's container instead.

**Code that reads `RequestServices` from an adapter's context before `Invoke`.** It is now `null` there. Read
the app's services from `IServerHost.App`.

**A test that calls a guarded module API with no principal.** A test server that mounts
`ServerModule.withGuardedApi` handlers without `ScopeResolutionMiddleware`, and registers no `AccessContext`,
now gets 403 where it was served. Stamp a principal: register one for the test, for example

```fsharp skip=fragment
services.AddSingleton<AccessContext>(
    AccessContext.ofSubject ModulePermissions.Unrestricted (Subject.AuthenticatedUser "test-user")
)
|> ignore
```

or compose the scope-resolution middleware with an auth provider, as a deployment does.

## Not changed

The response callbacks (`Response.OnStarting` / `OnCompleted`) run as the host's own context runs them; this
version does not change how the adapters build or read the response. A callback the Google framework runs after
`Invoke` has returned no longer finds the app's services on `RequestServices`: one of your own that needs a
service takes it from `IServerHost.App`, or resolves it before the callback runs.
