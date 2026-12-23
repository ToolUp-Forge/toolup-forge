# Migration — a report template renders without reaching the network

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** `ToolUp.Reporting.HtmlPdf` (`HtmlPdfReportRenderer`, `HtmlPdfContentPolicy`).
**Affected:** a deployment that composes the HTML→PDF renderer and has templates that load anything from the
network, or that rely on script, to print.

## What changed

The renderer printed a template in a browser page that fetched whatever the HTML named and ran its script. A
template holding `<iframe src="http://169.254.169.254/...">` — or a render caller's markup in a `{{key_raw}}`
placeholder — printed the internal response into the PDF it returned.

Every render now runs in a browser context of its own, held to an `HtmlPdfContentPolicy`:

- every request the page makes is aborted unless it is a `data:` URL or its origin is named in
  `AllowedAssetOrigins`, and an allowed asset that redirects is followed only to another named origin;
- script runs only when `JavaScriptEnabled` is set, and its requests are held to the same origins; no WebSocket or
  service worker reaches a server;
- the context is closed when the PDF is printed, so nothing one render leaves behind is there for the next;
- the browser is launched behind a proxy that answers nothing, and an allowed asset is fetched by the renderer's
  host (`GET` / `HEAD` only) and handed to the page. `LaunchArgs` that set or bypass a proxy
  (`--proxy-server`, `--proxy-pac-url`, `--no-proxy-server`, `--proxy-bypass-list`) now fail composition.

`HtmlPdfReportRenderer.create ()` and `createWith config` hold templates to `HtmlPdfContentPolicy.defaults`, which
reaches nothing and runs no script. `createWithContentPolicy config policy` is new. An `AllowedAssetOrigins` entry
that is not an http(s) origin (a path, a query, another scheme) fails composition with an `ArgumentException`.

## The consumer edit

Templates with inline `<style>` blocks and `data:` images — what the `Image` placeholder emits — print exactly as
before, and need nothing.

A template that loads assets from a host prints without them. Inline them, or name their origin:

```fsharp skip=fragment
HtmlPdfReportRenderer.createWithContentPolicy
    HtmlPdfRendererConfig.defaults
    { HtmlPdfContentPolicy.defaults with AllowedAssetOrigins = [ "https://assets.example.com" ] }
```

A template that needs script to lay itself out (a client-side chart) prints without it. Set
`JavaScriptEnabled = true` on the policy; its requests are still held to the named origins.

## Who a scheduled report reaches

Unchanged, and now stated on `ReportSubscriptionApiHandler`: a subscription names user ids or an audience role,
never an address. A user id reaches someone only when the deployment's address book resolves an address for that
user at the subscription's scope; an audience is read from the deployment's directory at each send; no external
contact is ever addressed, and the email carries a pointer to the stored run (and its digest, when it names one).
