# Migration — Phase 1320: the egress policy judges every hop, and the Web Push sink judges its endpoint

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** no public surface moves; narrowing in behaviour. A deployment whose egress policy permits the origins its
clients are redirected to, and whose push subscriptions name public push services, needs no action.

## What changes

1. **A platform client's redirects are followed by the egress handler, not below it.** A client built by
   `PlatformHttpClient.create`, `createWith` or `wrap`, or the named `IHttpClientFactory` client
   (`PlatformHttpClient.Name`), has a primary handler. If that primary follows redirects (an `HttpClientHandler` or
   `SocketsHttpHandler` with `AllowAutoRedirect = true`, the default), the egress handler switches it off at its first
   request and follows the redirects itself, up to the primary's own `MaxAutomaticRedirections`. Each hop is asked of
   the installed policy and of the route's grant as the first request is: a refused hop raises
   `EgressDeniedException`, writes an `EgressDenied` audit row naming its origin, and is never sent. Before, a
   permitted origin that answered `3xx` carried the request to any origin, internal ones included, unchecked.
2. **Hops follow the transport's own rules, with two narrowings.** `301` and `302` turn a `POST` into a `GET`, `303`
   turns anything but `GET` and `HEAD` into a `GET`, and the body goes with the method; `307` and `308` keep both. An
   https-to-http downgrade and a non-http(s) target are not followed, and a relative `Location` is resolved against
   the hop that answered it. `Authorization` is dropped on every hop. The narrowings: **a hop to another origin keeps
   only `Accept`, `Accept-Charset`, `Accept-Encoding`, `Accept-Language`, `Cache-Control`, `Pragma` and
   `User-Agent`**, so an API-key header, a cookie or a signature set on the request is not carried to the origin a
   redirect named; and **a primary configured with `Credentials` (or `UseDefaultCredentials`) is not led to another
   origin**: the `3xx` is handed back.
3. **A primary that already refuses redirects is left alone.** Its caller still sees the `3xx` and walks redirects
   itself, as the Knowledge Base URL import does, re-gating each hop against its ingestion allow-list.
4. **A following primary that has already sent a request of its own is refused.** A handler that was used outside
   the platform client before the client's first request can no longer have redirects switched off, so the client
   raises `InvalidOperationException` rather than follow redirects below the policy.
5. **The Web Push sink judges each subscription's endpoint.** Before anything is encrypted, the endpoint must be an
   absolute `https` URL whose host resolves only to public addresses (`AddressClass`, as webhook delivery uses). A
   refused endpoint is a `PermanentFailure` naming the host and the class of address, never the address; a name
   that does not resolve is a `TransientFailure`. The send runs on the platform client
   (`EgressSurface.Notification`) over `WebhookUrlValidator.deliveryHandler`, which re-classifies every address at
   connect and follows no redirect. Before, the sink posted to whatever the stored subscription named, on the
   library's own `HttpClient`, outside the egress policy.

## What a caller relies on

- **To have every redirect judged**, build the client with `PlatformHttpClient.create surface`, or
  `PlatformHttpClient.createWith surface primary` / `new HttpClient(PlatformHttpClient.wrap surface primary)` with a
  fresh primary that follows redirects (the default), or resolve the named client `PlatformHttpClient.Name` from
  `IHttpClientFactory`. All live in `ToolUp.Platform.Server` (namespace `ToolUp.Platform.Compose`). A primary built
  with `AllowAutoRedirect = false` gets the `3xx` back instead, and each request the caller then sends is judged.
- **A custom primary that follows redirects without being an `HttpClientHandler` or `SocketsHttpHandler`** (a
  hand-written `HttpMessageHandler`) is not seen by the takeover; construct it to hand redirects back.

## What a deployment does

- **An egress policy that grants an origin which redirects elsewhere** grants the redirect's target too, or the
  call is refused at that hop. The refusal and its audit row name the target's origin.
- **A vendor API that redirects across origins and expects its own header to follow** (rare) is given its final URL.
- **A Web Push deployment** needs nothing for the public push services. A deployment that declares egress grants
  for the platform component lists the push services' origins (for example `https://fcm.googleapis.com`,
  `https://updates.push.services.mozilla.com`, `https://web.push.apple.com`), which then act as its allow-list of
  push services. A subscription that names a test receiver on an internal host can no longer be delivered to.

## Rollback

Pin the previous release. There is no switch: following redirects below the policy is the defect this closes.
