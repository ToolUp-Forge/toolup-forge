// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Reporting.HtmlPdf

open System
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open Microsoft.Playwright

// ─── What a rendered template may reach ──────────────────────────
//
// A template is HTML, and the browser that prints it would otherwise
// fetch whatever the HTML names: an `<iframe>` pointed at an internal
// address prints the internal response into the PDF its caller gets
// back. So every render runs in a context that reaches nothing by
// default. A request the page makes is aborted unless it is a `data:`
// URL or its origin is one the deployment named, script does not run
// unless the deployment turned it on, and no WebSocket or service
// worker reaches a server whatever the deployment named.

/// What a template rendered to PDF may reach beyond its own document.
/// The default reaches nothing: every request that is not a `data:` URL
/// is aborted, and the template's script does not run.
type HtmlPdfContentPolicy = {
    /// Origins a template may load assets from (`"https://assets.example.com"`,
    /// scheme and host, and a port when it is not the scheme's default).
    /// An asset that redirects is followed only to another named origin.
    /// Empty by default: a template carries its images, fonts and styles
    /// inline, as `data:` URLs and `<style>` blocks.
    AllowedAssetOrigins: string list
    /// Run the template's script. Off by default. Turning it on changes
    /// what a template can compute, never where it can reach: a request
    /// the script makes is held to `AllowedAssetOrigins` like any other.
    JavaScriptEnabled: bool
}

module HtmlPdfContentPolicy =
    /// Reach nothing, run no script.
    let defaults: HtmlPdfContentPolicy = {
        AllowedAssetOrigins = []
        JavaScriptEnabled = false
    }

    /// The canonical form of an http(s) URL's origin, `None` for any
    /// other URL.
    let internal originOf (url: string) : string option =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
            Some(uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant())
        | _ -> None

    /// The policy's allowed origins in canonical form, or the first entry
    /// that is not an http(s) origin. An entry carrying a path, query or
    /// fragment is refused rather than read as its origin, so an entry
    /// never allows more than it says.
    let internal allowedOrigins (policy: HtmlPdfContentPolicy) : Result<Set<string>, string> =
        let canonical (entry: string) =
            let trimmed = if isNull entry then "" else entry.Trim().TrimEnd '/'

            match originOf trimmed with
            | Some origin when String.Equals(origin, trimmed, StringComparison.OrdinalIgnoreCase) -> Ok origin
            | _ -> Error entry

        (Ok Set.empty, policy.AllowedAssetOrigins)
        ||> List.fold (fun acc entry ->
            match acc, canonical entry with
            | Error e, _ -> Error e
            | Ok _, Error e -> Error e
            | Ok origins, Ok origin -> Ok(Set.add origin origins))

    /// Whether the page may make a request to `url`.
    let internal permits (allowed: Set<string>) (url: string) : bool =
        if url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) then
            true
        else
            match originOf url with
            | Some origin -> allowed.Contains origin
            | None -> false

// ─── Warm-browser lifecycle ──────────────────────────────────────
//
// Per-render browser launch is seconds-class; a warm instance prints
// in milliseconds. This host launches Chromium lazily on the first
// render, reuses it across renders, closes it after an idle period,
// and relaunches transparently when the process has died (crash
// recovery) — a dead browser never surfaces as a hung Async; render
// failures flow back as exceptions the renderer lowers to
// `RenderError`. Each render gets a context of its own, so nothing one
// template leaves behind (a cookie, storage) is there for the next.

type internal BrowserHost(idleTimeout: TimeSpan, launchArgs: string list, policy: HtmlPdfContentPolicy) =
    let gate = new SemaphoreSlim(1, 1)
    let mutable session: (IPlaywright * IBrowser) option = None
    let mutable lastUsed = DateTime.UtcNow
    let mutable activeRenders = 0
    let mutable idleSweeper: Timer option = None

    let allowed =
        match HtmlPdfContentPolicy.allowedOrigins policy with
        | Ok origins -> origins
        | Error entry ->
            invalidArg
                (nameof policy)
                $"AllowedAssetOrigins entry '{entry}' is not an http(s) origin (scheme://host[:port], with no path)"

    /// Redirect hops an allowed asset may take, each to an allowed origin.
    let maxRedirects = 5

    /// The browser's only proxy: a loopback port that accepts each
    /// connection and closes it. An asset the route allows is fetched by
    /// this host (`fetchAllowed`), not the browser, so the browser itself
    /// needs no network at all; what never passes through the route —
    /// a WebSocket, a connection a resource hint opens — fails here
    /// instead of reaching a host.
    let proxySink =
        lazy
            (let sink = new TcpListener(IPAddress.Loopback, 0)
             sink.Start()

             task {
                 try
                     while true do
                         let! client = sink.AcceptTcpClientAsync()
                         client.Dispose()
                 with _ ->
                     ()
             }
             |> ignore

             $"http://127.0.0.1:{(sink.LocalEndpoint :?> IPEndPoint).Port}")

    do
        match
            launchArgs
            |> List.tryFind (fun arg ->
                [
                    "--proxy-server"
                    "--proxy-pac-url"
                    "--no-proxy-server"
                    "--proxy-bypass-list"
                ]
                |> List.exists (fun flag -> arg.StartsWith(flag, StringComparison.OrdinalIgnoreCase)))
        with
        | Some arg ->
            invalidArg
                (nameof launchArgs)
                $"LaunchArgs may not set the browser's proxy ('{arg}'): the renderer gives the browser no network of its own, and names asset origins through HtmlPdfContentPolicy.AllowedAssetOrigins"
        | None -> ()

    let closeSession () =
        match session with
        | Some(playwright, browser) ->
            session <- None

            try
                browser.CloseAsync().GetAwaiter().GetResult()
            with _ ->
                ()

            playwright.Dispose()
        | None -> ()

    let sweepIdle _ =
        // Best-effort: skip the sweep entirely if a render holds (or
        // is waiting on) the gate — the point is reclaiming a browser
        // nobody is using, never stalling a live render.
        if gate.Wait 0 then
            try
                let idle = DateTime.UtcNow - lastUsed

                if Volatile.Read &activeRenders = 0 && idle >= idleTimeout && session.IsSome then
                    closeSession ()
            finally
                gate.Release() |> ignore

    let ensureSweeper () =
        if idleSweeper.IsNone then
            let period = TimeSpan.FromSeconds(max 5.0 (idleTimeout.TotalSeconds / 4.0))
            idleSweeper <- Some(new Timer(sweepIdle, null, period, period))

    /// Resolve a connected browser, launching (or relaunching after a
    /// crash) as needed. Callers hold the gate.
    let ensureBrowser () = task {
        match session with
        | Some(_, browser) when browser.IsConnected -> return browser
        | _ ->
            // Either first use or the previous process died — discard
            // any dead session and launch fresh.
            closeSession ()
            let! playwright = Playwright.CreateAsync()

            let options =
                BrowserTypeLaunchOptions(
                    Headless = true,
                    Args = List.toArray launchArgs,
                    Proxy = Proxy(Server = proxySink.Value)
                )

            let! browser = playwright.Chromium.LaunchAsync options
            session <- Some(playwright, browser)
            ensureSweeper ()
            return browser
    }

    /// The host's own client for allowed assets. It follows no redirect
    /// by itself: `fetchAllowed` checks each hop against the policy.
    let assetClient =
        lazy (new HttpClient(new SocketsHttpHandler(AllowAutoRedirect = false), Timeout = TimeSpan.FromSeconds 30.0))

    /// Fetch an allowed asset on the page's behalf and answer the page
    /// with it. The browser has no network of its own (`proxySink`), so
    /// the host process fetches, following a redirect only while it stays
    /// on an allowed origin; the browser would follow a redirect of a
    /// continued request without asking the route again.
    let rec fetchAllowed (route: IRoute) (url: string) (hops: int) : Task = task {
        use request = new HttpRequestMessage(HttpMethod.Get, url)
        use! response = assetClient.Value.SendAsync request
        let status = int response.StatusCode

        if status >= 300 && status < 400 then
            let next =
                match response.Headers.Location with
                | null -> None
                | _ when hops >= maxRedirects -> None
                | location ->
                    let target =
                        if location.IsAbsoluteUri then
                            location
                        else
                            Uri(Uri url, location)

                    if HtmlPdfContentPolicy.permits allowed target.AbsoluteUri then
                        Some target.AbsoluteUri
                    else
                        None

            match next with
            | Some target -> do! fetchAllowed route target (hops + 1)
            | None -> do! route.AbortAsync "blockedbyclient"
        else
            let! body = response.Content.ReadAsByteArrayAsync()

            let options = RouteFulfillOptions(Status = status, BodyBytes = body)

            match response.Content.Headers.ContentType with
            | null -> ()
            | contentType -> options.ContentType <- string contentType

            do! route.FulfillAsync options
    }

    /// Answer one request the page made: a `data:` URL loads, an asset
    /// on an allowed origin is fetched (`GET` and `HEAD` only — an asset
    /// is read, never written), and everything else is aborted.
    let answer (route: IRoute) : Task =
        let request = route.Request

        if request.Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) then
            route.ContinueAsync()
        elif
            (request.Method = "GET" || request.Method = "HEAD")
            && HtmlPdfContentPolicy.permits allowed request.Url
        then
            // An asset host that cannot be reached fails that asset, as a
            // browser's own failed fetch would, never the render.
            task {
                try
                    do! fetchAllowed route request.Url 0
                with _ ->
                    do! route.AbortAsync "failed"
            }
            :> Task
        else
            route.AbortAsync "blockedbyclient"

    /// A context holding the policy: script as the policy says, no
    /// service worker, and every request checked.
    let openContext (browser: IBrowser) = task {
        let! context =
            browser.NewContextAsync(
                BrowserNewContextOptions(
                    JavaScriptEnabled = policy.JavaScriptEnabled,
                    ServiceWorkers = ServiceWorkerPolicy.Block
                )
            )

        do! context.RouteAsync((fun (_: string) -> true), answer)
        return context
    }

    /// Run `work` against a fresh page, in a fresh context, on the warm
    /// browser. The gate covers only browser acquisition; contexts are
    /// independent, so concurrent renders share the instance.
    member _.WithPage<'T>(work: IPage -> Task<'T>) : Task<'T> = task {
        do! gate.WaitAsync()

        let! browser = task {
            try
                return! ensureBrowser ()
            finally
                gate.Release() |> ignore
        }

        Interlocked.Increment &activeRenders |> ignore

        try
            let! context = openContext browser

            try
                let! page = context.NewPageAsync()
                return! work page
            finally
                context.CloseAsync().GetAwaiter().GetResult()
        finally
            Interlocked.Decrement &activeRenders |> ignore
            lastUsed <- DateTime.UtcNow
    }

    /// Simulate a browser crash (tests): close the underlying process
    /// without clearing the session, leaving a disconnected handle
    /// exactly as a real crash would.
    member internal _.KillBrowserForTests() = task {
        match session with
        | Some(_, browser) -> do! browser.CloseAsync()
        | None -> ()
    }

    member internal _.HasLiveBrowserForTests =
        match session with
        | Some(_, browser) -> browser.IsConnected
        | None -> false

    /// Close the warm browser and stop the idle sweeper. The host
    /// remains usable — the next render relaunches.
    member _.Shutdown() =
        gate.Wait()

        try
            closeSession ()

            idleSweeper |> Option.iter _.Dispose()
            idleSweeper <- None
        finally
            gate.Release() |> ignore