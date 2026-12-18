# Serverless hosts send what the pipeline adds at response time

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## Upgrade if you run on AWS Lambda or Azure Functions

If you serve a deployment through `ToolUp.Hosts.AwsLambda` or `ToolUp.Hosts.AzureFunctions`, upgrade to this
version. Before it, a response from those hosts carried nothing the pipeline adds when the response starts, and
nothing the pipeline defers until the response is complete ever ran:

- no security headers: not the always-on floor (`X-Frame-Options`, `X-Content-Type-Options`, `Referrer-Policy`,
  and `Strict-Transport-Security` when HTTPS is required), not the `SecurityPosture.SecurityHeaders` map, and no
  `Content-Security-Policy`;
- no `X-Request-Id` or `x-correlation-id` header;
- no session cookie, so a session written during a request was not kept;
- no work registered with `Response.OnCompleted`, such as the fact-table flush and the delivery-completed record,
  and no disposal of a value given to `Response.RegisterForDispose`.

`ToolUp.Hosts.GoogleCloudFunctions` was not affected: the Functions Framework hands it a context whose response
runs these callbacks itself. Kestrel hosting (`ServerApp.run`) was not affected.

## What changes

- **`IServerHost.Invoke` runs the response callbacks for a context built by hand.** When the context's response
  feature is the one `DefaultHttpContext` builds, which drops them, `Invoke` gives it one that keeps them. When the
  pipeline returns, the `OnStarting` callbacks run, latest first, then the `OnCompleted` callbacks and the
  disposals, all before `Invoke`'s task completes and while the call's request scope is still open. A header a
  handler set itself still wins over the stamp. A context with a response feature of its own is left alone.
- **A callback that fails is logged.** One that runs at response start and throws is logged at Error, the
  callbacks that would have run after it do not run, and the response becomes an empty `500`, as Kestrel answers
  it. One that runs after the response and throws is logged at Error, and the others still run. When the pipeline
  itself throws, the `OnCompleted` callbacks run and the exception reaches the adapter, as before. The lines
  are written to the app's own logger (`WebApplication.Logger`).
- **Azure Functions passes response headers through as written.** The bridge used to fail on a valid header
  value the worker's header collection could not parse, such as the `Expires: -1` the session middleware sends
  with a new session cookie. This fix is in the host package, so take the `ToolUp.Hosts.AzureFunctions` version
  released beside this SDK version (the default when only `ToolUpSdkVersion` is pinned): with the earlier host
  package, a response that starts a session now carries that header and the bridge fails on it.

A response for which the pipeline registered no callback is unchanged, byte for byte.

## How to check

Call any route through the deployed function and read the response headers: the deployment's security headers,
its CSP and an `X-Request-Id` are there. A host of your own that calls `IServerHost.Invoke` with a
`DefaultHttpContext` gets the same behaviour without any change.

## What breaks, and the edit

**A workaround that stamped headers in the adapter.** If you added the security headers or the request id after
the bridge returned, the pipeline's values now arrive first. Remove the workaround, or keep it only for headers
the pipeline does not send.

**A host of your own that ran the callbacks itself after `Invoke`.** With a `DefaultHttpContext` they have
already run when `Invoke` returns, and nothing is left to run. Remove that step, or give the context a response
feature of your own, which `Invoke` leaves alone.
